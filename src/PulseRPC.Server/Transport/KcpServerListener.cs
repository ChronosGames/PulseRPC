using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Shared;
using PulseRPC.Shared.Kcp;
using PulseRPC.Shared.Security;
namespace PulseRPC.Server.Transport;

/// <summary>
/// KCP服务端连接 - 重构版本，使用组合模式
/// </summary>
public class KcpServerTransport : IServerTransport
{
    private readonly string _id;
    private readonly Socket _sharedSocket;
    private readonly IPEndPoint _remoteEndpoint;
    private readonly KcpCore _kcp;
    private readonly KcpTransportOptions _options;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private readonly DateTime _connectedAt;
    private DateTime _lastActivityAt;

    private PulseRPC.Shared.ConnectionState _state = PulseRPC.Shared.ConnectionState.Connected;
    private Task? _updateTask;
    private bool _disposed;
    private readonly System.Diagnostics.Stopwatch _stopwatch = System.Diagnostics.Stopwatch.StartNew();
    private readonly object _sendSync = new();
    private readonly SemaphoreSlim _receiveReady = new(0, 1);
    private readonly TransportWireSession _wireSession;
    private KcpServerListener? _listener;
    internal byte[] HandshakeConfirmation { get; }

    public string Id => _id;
    public TransportType Type => TransportType.KCP;
    public bool IsConnected => _state == PulseRPC.Shared.ConnectionState.Connected;
    PulseRPC.Shared.ConnectionState ITransport.State => _state;
    public EndPoint LocalEndPoint => _sharedSocket.LocalEndPoint!;
    public EndPoint RemoteEndPoint => _remoteEndpoint;
    public DateTime ConnectedAt => _connectedAt;
    public DateTime LastActiveTime => _lastActivityAt;
    internal uint ConversationId { get; }

    public event EventHandler<TransportStateEventArgs>? StateChanged;
    public event EventHandler<TransportDataEventArgs>? DataReceived;

    /// <summary>
    /// 创建KCP服务端连接
    /// </summary>
    public KcpServerTransport(
        string id,
        Socket sharedSocket,
        IPEndPoint remoteEndpoint,
        uint conv,
        KcpTransportOptions? options = null,
        ILogger? logger = null)
        : this(
            id,
            sharedSocket,
            remoteEndpoint,
            conv,
            CreatePlainSession(options),
            Array.Empty<byte>(),
            options,
            logger)
    {
        if (options is { UseCompression: true } or { UseEncryption: true })
            throw new InvalidOperationException("启用 KCP wire 变换时必须通过 KcpServerListener 完成能力协商。");
    }

    internal KcpServerTransport(
        string id,
        Socket sharedSocket,
        IPEndPoint remoteEndpoint,
        uint conv,
        TransportWireSession wireSession,
        byte[] handshakeConfirmation,
        KcpTransportOptions? options = null,
        ILogger? logger = null,
        KcpServerListener? listener = null)
    {
        _id = id;
        _sharedSocket = sharedSocket;
        _remoteEndpoint = remoteEndpoint;
        _options = options ?? new KcpTransportOptions();
        if (_options.SendQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "KCP SendQueueCapacity must be positive.");
        ConversationId = conv;
        _logger = logger ?? NullLogger.Instance;
        _connectedAt = DateTime.UtcNow;
        _lastActivityAt = DateTime.UtcNow;
        _wireSession = wireSession;
        _listener = listener;
        HandshakeConfirmation = handshakeConfirmation;

        // 创建KCP实例
        _kcp = new KcpCore(conv, OnKcpOutput, _logger);

        // 配置KCP
        _kcp.NoDelay(_options.NoDelay ? 1 : 0, _options.Interval, _options.Resend, _options.DisableFlowControl);
        _kcp.SetWindowSize(_options.SendWindow, _options.RecvWindow);
        _kcp.SetMtu(1400);
        _kcp.SetSendQueueCapacity(_options.SendQueueCapacity);

        _logger.LogInformation("创建KCP服务端连接: {ConnectionId} 从 {RemoteEndPoint}",
            _id, remoteEndpoint);
    }

    private static TransportWireSession CreatePlainSession(KcpTransportOptions? options)
    {
        var effectiveOptions = options ?? new KcpTransportOptions();
        TransportWireNegotiator.ValidateOptions(effectiveOptions);
        return TransportWireSession.Create(
            effectiveOptions,
            PulseRPC.Abstractions.Transport.Security.TransportWireCapabilities.None,
            effectiveOptions.CompressionThreshold,
            0,
            Array.Empty<byte>(),
            Array.Empty<byte>(),
            isClient: false);
    }

    /// <summary>
    /// 启动连接（延迟启动模式）
    /// </summary>
    public void Start()
    {
        if (_updateTask != null || _disposed)
            return;

        // 启动KCP更新循环
        _updateTask = KcpUpdateLoopAsync(_cts.Token);

        _logger.LogInformation("启动KCP连接更新循环: {ConnectionId}", _id);
    }

    /// <summary>
    /// 发送数据
    /// </summary>
    public virtual Task<bool> SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(false);

        if (!IsConnected || _disposed)
        {
            _logger.LogWarning("KCP连接 {ConnectionId} 无法发送数据: IsConnected={IsConnected}, Disposed={Disposed}",
                _id, IsConnected, _disposed);
            return Task.FromResult(false);
        }

        if (data.IsEmpty || data.Length > _options.MaxPacketSize)
        {
            _logger.LogWarning(
                "KCP连接 {ConnectionId} 拒绝发送无效大小的数据: Size={Size}, MaxPacketSize={MaxPacketSize}",
                _id, data.Length, _options.MaxPacketSize);
            return Task.FromResult(false);
        }

        try
        {
            _logger.LogDebug("KCP连接 {ConnectionId} 发送数据: {Size} bytes", _id, data.Length);

            int result;
            lock (_sendSync)
            {
                var payload = _wireSession.Encode(data.Span);
                var wireData = new byte[payload.Data.Length + 1];
                wireData[0] = payload.Flags;
                payload.Data.CopyTo(wireData, 1);
                result = _kcp.Send(wireData);
            }

            // 立即更新KCP状态以确保数据及时发送
            if (result == 0)
            {
                uint currentTime = GetCurrentTimeMs();
                _kcp.FlushPendingSend(currentTime);
                _lastActivityAt = DateTime.UtcNow; // 更新活动时间
                _logger.LogDebug("KCP连接 {ConnectionId} 数据已发送到KCP协议栈并更新", _id);
            }
            else
            {
                _logger.LogWarning("KCP连接 {ConnectionId} 发送数据到KCP协议栈失败: result={Result}", _id, result);
            }

            return Task.FromResult(result == 0);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "KCP发送数据失败: {ConnectionId}", _id);
            return Task.FromResult(false);
        }
    }

    /// <summary>
    /// KCP输出回调
    /// </summary>
    private void OnKcpOutput(byte[] buffer, int size)
    {
        try
        {
            if (!_disposed && _state == PulseRPC.Shared.ConnectionState.Connected)
            {
                _sharedSocket.SendTo(buffer, 0, size, SocketFlags.None, _remoteEndpoint);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "KCP输出异常: {ConnectionId}", _id);
        }
    }

    /// <summary>
    /// KCP更新循环
    /// </summary>
    private async Task KcpUpdateLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            uint nextUpdateTime = 0;

            _logger.LogDebug("KCP更新循环已启动: {ConnectionId}", _id);

            while (!cancellationToken.IsCancellationRequested && _state == PulseRPC.Shared.ConnectionState.Connected && !_disposed)
            {
                try
                {
                    uint currentTime = GetCurrentTimeMs();

                    if (currentTime >= nextUpdateTime)
                    {
                        // 更新KCP
                        _kcp.Update(currentTime);
                        nextUpdateTime = _kcp.Check(currentTime);
                    }

                    // 输入完整消息时唤醒此唯一 worker，不在共享 UDP 接收线程交付回调。
                    ProcessKcpReceive();
                    if (_kcp.PeekSize() > 0) continue;

                    // 等待下次更新
                    int sleepTime = (int)(nextUpdateTime - currentTime);
                    if (sleepTime > 0)
                    {
                        await _receiveReady.WaitAsync(Math.Min(sleepTime, 5), cancellationToken);
                    }
                    else
                    {
                        await _receiveReady.WaitAsync(1, cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // 正常取消，退出循环
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "KCP更新循环内部异常: {ConnectionId}", _id);

                    // 短暂延迟后继续，避免忙等待
                    try
                    {
                        await Task.Delay(100, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消
            _logger.LogDebug("KCP更新循环正常取消: {ConnectionId}", _id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "KCP更新循环异常: {ConnectionId}", _id);
            ChangeState(PulseRPC.Shared.ConnectionState.Disconnected, $"KCP异常: {ex.Message}", ex);
        }
        finally
        {
            _logger.LogDebug("KCP更新循环已结束: {ConnectionId}", _id);
        }
    }

    /// <summary>
    /// 处理KCP接收数据
    /// </summary>
    private void ProcessKcpReceive()
    {
        try
        {
            int receiveAttempts = 0;
            const int maxReceiveAttempts = 10; // 防止无限循环

            while (receiveAttempts < maxReceiveAttempts)
            {
                var messageSize = _kcp.PeekSize();
                if (messageSize <= 0)
                    break;

                var maxWirePacketSize = _wireSession.HasTransforms
                    ? checked(_options.MaxPacketSize + TransportWireSession.MaxEnvelopeOverhead + 1)
                    : checked(_options.MaxPacketSize + 1);
                if (messageSize > maxWirePacketSize)
                {
                    _logger.LogError(
                        "[KCP应用层] {ConnectionId} 拒绝接收超限消息: Size={Size}, MaxPacketSize={MaxPacketSize}",
                        _id, messageSize, maxWirePacketSize);
                    ChangeState(PulseRPC.Shared.ConnectionState.Disconnected,
                        $"接收消息大小 {messageSize} 超过限制 {_options.MaxPacketSize}");
                    break;
                }

                receiveAttempts++;
                var receivedData = new byte[messageSize];
                var size = _kcp.Recv(receivedData);
                if (size <= 0)
                    break;

                if (size < 2)
                    throw new InvalidDataException("KCP wire v3 业务帧过短。");
                var flags = receivedData[0];
                if ((flags & ~(TransportWireSession.CompressedFlag | TransportWireSession.EncryptedFlag)) != 0)
                    throw new InvalidDataException($"KCP wire v3 未知帧标志 0x{flags:X2}。");
                var decoded = _wireSession.Decode(receivedData.AsSpan(1, size - 1), flags);
                _lastActivityAt = DateTime.UtcNow; // 更新活动时间
                DataReceived?.Invoke(this, new TransportDataEventArgs(decoded));
            }

        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[KCP应用层] {ConnectionId} 处理KCP接收数据异常", _id);
            ChangeState(PulseRPC.Shared.ConnectionState.Disconnected, "KCP wire 帧验证失败", ex);
        }
    }

    /// <summary>
    /// 处理接收到的UDP数据
    /// </summary>
    public void ProcessReceivedData(byte[] buffer, int size)
    {
        try
        {
            if (!_disposed && _state == PulseRPC.Shared.ConnectionState.Connected)
            {
                _kcp.Input(new Span<byte>(buffer, 0, size));
                if (_kcp.PeekSize() > 0 && _receiveReady.CurrentCount == 0)
                {
                    try { _receiveReady.Release(); }
                    catch (SemaphoreFullException) { }
                    catch (ObjectDisposedException) when (_disposed) { }
                }
            }
            else
            {
                _logger.LogWarning("[KCP协议栈] {ConnectionId} 状态异常，忽略UDP数据: Disposed={Disposed}, State={State}",
                    _id, _disposed, _state);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[KCP协议栈] {ConnectionId} 处理UDP数据异常", _id);
            ChangeState(PulseRPC.Shared.ConnectionState.Disconnected, $"处理数据异常: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// 获取当前时间戳（毫秒）
    /// </summary>
    private uint GetCurrentTimeMs()
    {
        return (uint)_stopwatch.ElapsedMilliseconds;
    }

    /// <summary>
    /// 更改连接状态
    /// </summary>
    private void ChangeState(PulseRPC.Shared.ConnectionState newState, string? reason = null, Exception? exception = null)
    {
        var oldState = _state;
        if (oldState == newState)
            return;

        _state = newState;

        _logger.LogInformation("KCP连接状态变更: {ConnectionId} {OldState} -> {NewState} ({Reason})",
            _id, oldState, newState, reason ?? "未指定原因");

        try
        {
            if (StateChanged is { } handler)
            {
                var args = new TransportStateEventArgs(_id, oldState, newState, reason, exception);
                if (_listener is { } listener) listener.InvokeTransportStateChanged(this, handler, args);
                else handler(this, args);
            }
        }
        finally
        {
            if (newState == PulseRPC.Shared.ConnectionState.Disconnected)
                _listener = null;
        }
    }

    /// <summary>
    /// 关闭连接
    /// </summary>
    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (_state is PulseRPC.Shared.ConnectionState.Disconnected or PulseRPC.Shared.ConnectionState.Disconnecting || _disposed)
            return;

        ChangeState(PulseRPC.Shared.ConnectionState.Disconnecting);

        try
        {
            // 取消更新循环
            _cts.Cancel();

            // 发送断开连接包
            try
            {
                byte[] disconnectData = BitConverter.GetBytes(0xFFFFFFFF);
                _sharedSocket.SendTo(disconnectData, _remoteEndpoint);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "发送断开连接包失败: {ConnectionId}", _id);
            }

            // 等待更新任务完成
            if (_updateTask != null)
            {
                try
                {
                    await _updateTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                }
                catch (TimeoutException)
                {
                    _logger.LogWarning("等待KCP更新任务完成超时: {ConnectionId}", _id);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "等待KCP更新任务完成异常: {ConnectionId}", _id);
                }
            }

            // 更新状态
            ChangeState(PulseRPC.Shared.ConnectionState.Disconnected);

            _logger.LogInformation("已关闭KCP客户端连接: {ConnectionId}", _id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "关闭KCP客户端连接异常: {ConnectionId}", _id);
            ChangeState(PulseRPC.Shared.ConnectionState.Disconnected, $"关闭异常: {ex.Message}", ex);
            throw;
        }
    }

    /// <summary>
    /// 释放资源
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        try
        {
            // 取消更新循环
            _cts.Cancel();

            // 释放KCP资源
            _kcp?.Dispose();

            // CloseAsync 已等待 worker；直接 Dispose 时也必须等 worker 退出后才释放通知。
            if (_updateTask is { IsCompleted: false } updateTask)
            {
                _ = updateTask.ContinueWith(_ => _receiveReady.Dispose(),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            else
            {
                _receiveReady.Dispose();
            }

            // 释放其他资源
            _cts.Dispose();
            _stopwatch.Stop();
            _wireSession.Dispose();

            _logger.LogDebug("已释放KCP连接资源: {ConnectionId}", _id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "释放KCP连接资源异常: {ConnectionId}", _id);
        }
        finally
        {
            // 通道超时等直接 Dispose 路径也必须让监听器释放连接与会话 ID。
            ChangeState(PulseRPC.Shared.ConnectionState.Disconnected, "连接已释放");
        }
    }
}

/// <summary>
/// KCP服务端监听器
/// </summary>
public class KcpServerListener : IServerListener
{
    private const int MaximumSynchronousReceiveBatch = 64;
    [ThreadStatic] private static KcpServerListener? _processingListener;
    private readonly Socket _socket;
    private readonly KcpTransportOptions _options;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private Task? _listenTask;
    private volatile bool _isListening;
    private readonly int _port;
    private readonly IPAddress _listenAddress;
    private readonly ConcurrentDictionary<string, KcpServerTransport> _connections = new();
    private readonly ConcurrentDictionary<uint, string> _conversationOwners = new();
    private readonly ConcurrentDictionary<Task, byte> _connectionCloseTasks = new();
    private readonly object _lifecycleLock = new();
    private Task? _failureStopTask;
    private Task? _stopTask;
    private Task? _disposeTask;
    private readonly Func<Socket, Memory<byte>, EndPoint, CancellationToken, ValueTask<SocketReceiveFromResult>>? _receiveAsync;

    public string Name => "KCP";
    public TransportType Type => TransportType.KCP;
    public EndPoint LocalEndPoint => _socket.LocalEndPoint!;
    public bool IsListening => _isListening;

    public event System.EventHandler<ServerConnectionEventArgs>? ConnectionAccepted;

    public KcpServerListener(int port, KcpTransportOptions? options = null, ILogger? logger = null)
        : this(port, options, logger, IPAddress.Any)
    {
    }

    internal KcpServerListener(int port, KcpTransportOptions? options, ILogger? logger, IPAddress listenAddress,
        Func<Socket, Memory<byte>, EndPoint, CancellationToken, ValueTask<SocketReceiveFromResult>>? receiveAsync = null)
    {
        ArgumentNullException.ThrowIfNull(listenAddress);
        if (listenAddress.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("KCP listeners currently require an IPv4 address.", nameof(listenAddress));
        _listenAddress = listenAddress;
        _port = port;
        _options = options ?? new KcpTransportOptions();
        if (_options.SendQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "KCP SendQueueCapacity must be positive.");
        _logger = logger ?? NullLogger.Instance;
        _receiveAsync = receiveAsync;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    }

    /// <summary>
    /// 启动监听
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_lifecycleLock)
        {
            if (_isListening)
                return Task.CompletedTask;

            _isListening = true;
            try
            {
                // 绑定端口
                _socket.Bind(new IPEndPoint(_listenAddress, _port));

                // 启动监听任务
                _listenTask = ListenAsync(_cts.Token);

                _logger.LogInformation("KCP服务器监听已启动，端口: {Port}", _port);
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                _isListening = false;
                _logger.LogError(ex, "启动KCP监听失败，端口: {Port}", _port);
                throw;
            }
        }
    }

    /// <summary>
    /// 停止监听
    /// </summary>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_lifecycleLock)
        {
            if (_stopTask is not null) return _stopTask;
            if (!_isListening) return Task.CompletedTask;
            _isListening = false;
            return _stopTask = StopCoreAsync(cancellationToken);
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        // 在生命周期锁内先发布共享任务，之后才允许状态事件重入 Stop/Dispose。
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        _logger.LogInformation("正在停止KCP服务器监听，端口: {Port}", _port);

        // 取消监听任务
        _cts.Cancel();

        // 关闭Socket
        try
        {
            _socket.Close();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "关闭监听Socket时发生异常");
        }

        // 等待监听任务完成
        try
        {
            if (_listenTask != null)
                await _listenTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 忽略取消异常
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "等待监听任务完成时发生异常");
        }

        // 关闭所有连接
        var connectionList = _connections.Values.ToList();
        foreach (var connection in connectionList)
        {
            try
            {
                await connection.CloseAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "关闭KCP连接时发生异常: {ConnectionId}", connection.Id);
            }
            finally
            {
                connection.Dispose();
            }
        }

        _connections.Clear();
        _conversationOwners.Clear();

        while (true)
        {
            var closeTasks = _connectionCloseTasks.Keys.ToArray();
            if (closeTasks.Length == 0)
            {
                break;
            }

            await Task.WhenAll(closeTasks).ConfigureAwait(false);
            foreach (var closeTask in closeTasks)
            {
                _connectionCloseTasks.TryRemove(closeTask, out _);
            }
        }

        _logger.LogInformation("KCP服务器监听已停止，端口: {Port}", _port);
    }

    /// <summary>
    /// 单个接收循环按顺序消费 UDP 数据，同步完成也不会递归重入。
    /// </summary>
    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        // 发布监听任务后再接收；不捕获调用 StartAsync 的同步上下文。
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var buffer = new byte[4096];
        EndPoint remoteEndpoint = new IPEndPoint(IPAddress.Any, 0);
        var batch = 0;
        _logger.LogDebug("KCP监听循环已启动，端口: {Port}", _port);
        try
        {
            while (_isListening && !cancellationToken.IsCancellationRequested)
            {
                // 积压报文或连续的同步 UDP 错误不能独占线程池线程。
                if (++batch == MaximumSynchronousReceiveBatch)
                {
                    batch = 0;
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    if (!_isListening || cancellationToken.IsCancellationRequested) break;
                }

                SocketReceiveFromResult received;
                try
                {
                    var receive = _receiveAsync is null
                        ? _socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, remoteEndpoint, cancellationToken)
                        : _receiveAsync(_socket, buffer, remoteEndpoint, cancellationToken);
                    if (!receive.IsCompleted) batch = 0;
                    received = await receive.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or
                    SocketError.ConnectionAborted or SocketError.MessageSize)
                {
                    // 共享 UDP 的对端重置或单个超长报文不应终止其他连接的接收。
                    _logger.LogWarning(ex, "[UDP接收] 忽略UDP接收错误，继续监听");
                    continue;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[UDP接收] 无法继续UDP接收，停止监听");
                    // 只发起关闭；StopAsync 会在本循环返回后完成 join 和连接清理。
                    ScheduleFailureStop();
                    break;
                }

                if (!_isListening || cancellationToken.IsCancellationRequested) break;
                var previousListener = _processingListener;
                try
                {
                    _processingListener = this;
                    ProcessDatagram(buffer, received.ReceivedBytes, received.RemoteEndPoint);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[UDP接收] KCP数据处理异常");
                }
                finally
                {
                    _processingListener = previousListener;
                }
            }
        }
        finally
        {
            _logger.LogDebug("KCP监听循环已结束");
        }
    }

    private void ProcessDatagram(byte[] buffer, int recvSize, EndPoint remoteEp)
    {
        _logger.LogDebug("[UDP接收] 收到UDP数据包: From={RemoteEndpoint}, Size={Size} bytes, Data=[{DataHex}]",
            remoteEp, recvSize, Convert.ToHexString(buffer, 0, Math.Min(recvSize, 32)));

        if (recvSize >= 4)
        {
            // 获取远程端点
            var clientEp = (IPEndPoint)remoteEp;
            string clientId = $"{clientEp.Address}:{clientEp.Port}";

            _logger.LogDebug("[UDP接收] 处理客户端数据: ClientId={ClientId}, Size={Size}", clientId, recvSize);

            // 检查是否是断开连接包
            if (recvSize == 4 && BitConverter.ToUInt32(buffer, 0) == 0xFFFFFFFF)
            {
                _logger.LogInformation("[UDP接收] 收到断开连接包: ClientId={ClientId}", clientId);
                // 处理断开连接
                HandleClientDisconnection(clientId);
            }
            else
            {
                // 提取会话ID
                uint conv = BitConverter.ToUInt32(buffer, 0);
                _logger.LogDebug("[UDP接收] 解析会话ID: ClientId={ClientId}, Conv={Conv}", clientId, conv);

                // 查找或创建连接
                if (!_connections.TryGetValue(clientId, out var connection))
                {
                    if (KcpWireHandshake.TryParseRequest(
                            buffer.AsSpan(0, recvSize),
                            out var handshakeConv,
                            out var extensions) &&
                        handshakeConv == conv)
                    {
                        _logger.LogInformation("[UDP接收] 收到新的握手包: ClientId={ClientId}, Conv={Conv}", clientId, conv);
                        HandleNewHandshake(clientId, clientEp, conv, extensions);
                    }
                    else
                    {
                        _logger.LogWarning("[UDP接收] 收到未知连接的非握手数据包，忽略: ClientId={ClientId}, Size={Size}, Conv={Conv}",
                            clientId, recvSize, conv);
                    }
                }
                else
                {
                    if (KcpWireHandshake.TryParseRequest(
                            buffer.AsSpan(0, recvSize),
                            out var handshakeConv,
                            out var extensions))
                    {
                        if (handshakeConv == connection.ConversationId)
                            SendHandshakeConfirmation(clientEp, connection.HandshakeConfirmation);
                        else
                            HandleNewHandshake(clientId, clientEp, handshakeConv, extensions);
                    }
                    else
                    {
                        _logger.LogDebug("[UDP接收] 转发数据到现有连接: ClientId={ClientId}, Size={Size}, Conv={Conv}",
                            clientId, recvSize, conv);
                        try
                        {
                            connection.ProcessReceivedData(buffer, recvSize);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "[UDP接收] 处理KCP连接数据异常: ClientId={ClientId}", clientId);
                            HandleClientDisconnection(clientId);
                        }
                    }
                }
            }
        }
        else
        {
            _logger.LogWarning("[UDP接收] 收到过短的UDP数据包: From={RemoteEndpoint}, Size={Size} bytes", remoteEp, recvSize);
        }
    }

    /// <summary>
    /// 处理新的握手请求
    /// </summary>
    private void HandleNewHandshake(string clientId, IPEndPoint clientEp, uint conv, string extensions)
    {
        TransportWireSession? pendingSession = null;
        KcpServerTransport? candidate = null;
        var published = false;
        try
        {
            _logger.LogDebug("收到KCP握手包: ClientId={ClientId}, Conv={Conv}, RemoteEndpoint={RemoteEndpoint}",
                clientId, conv, clientEp);

            if (!TransportWireNegotiator.TryAcceptServerOffer(
                    _options,
                    extensions,
                    out var responseExtensions,
                    out var wireSession,
                    out var reason))
            {
                var rejection = KcpWireHandshake.CreateResponse(conv, false, reason, null);
                SendHandshakeConfirmation(clientEp, rejection);
                _logger.LogWarning(
                    "拒绝 KCP wire v3 能力协商: ClientId={ClientId}, Conv={Conv}, Reason={Reason}",
                    clientId,
                    conv,
                    reason);
                return;
            }
            pendingSession = wireSession;

            if (_conversationOwners.TryGetValue(conv, out var existingOwner)
                && !string.Equals(existingOwner, clientId, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "拒绝未认证的KCP端点迁移: Conv={Conv}, ExistingClient={ExistingClient}, ReboundClient={ReboundClient}",
                    conv,
                    existingOwner,
                    clientId);
                return;
            }

            if (!_conversationOwners.TryAdd(conv, clientId))
            {
                _logger.LogDebug("KCP会话已存在，忽略重复握手: Conv={Conv}, ClientId={ClientId}", conv, clientId);
                return;
            }

            // 创建新连接
            var confirmation = KcpWireHandshake.CreateResponse(conv, true, null, responseExtensions);
            var connection = new KcpServerTransport(
                clientId,
                _socket,
                clientEp,
                conv,
                wireSession!,
                confirmation,
                _options,
                _logger,
                this);
            candidate = connection;
            pendingSession = null;

            // 同一 UDP 端点的新会话必须先完成协商和所有权检查，才能替换旧会话。
            // Dispose 不发送无会话标识的断开包，避免迟到关闭误伤 replacement。
            if (_connections.TryGetValue(clientId, out var previous)) previous.Dispose();

            if (_connections.TryAdd(clientId, connection))
            {
                published = true;
                // 订阅连接事件
                connection.StateChanged += OnConnectionStateChanged;

                // 启动连接（延迟启动模式）
                connection.Start();

                // 发送握手确认包
                try
                {
                    SendHandshakeConfirmation(clientEp, confirmation);

                    // 触发连接接受事件
                    ConnectionAccepted?.Invoke(this, new ServerConnectionEventArgs(connection));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "发送KCP握手确认失败: ClientId={ClientId}, Conv={Conv}", clientId, conv);
                    HandleClientDisconnection(clientId);
                }
            }
            else
            {
                // 连接已存在，处理重复握手包
                _conversationOwners.TryRemove(conv, out _);
                connection.Dispose();
                _logger.LogDebug("KCP连接已存在，丢弃重复握手包: ClientId={ClientId}", clientId);
            }
        }
        catch (Exception ex)
        {
            if (_conversationOwners.TryGetValue(conv, out var owner)
                && string.Equals(owner, clientId, StringComparison.Ordinal))
            {
                _conversationOwners.TryRemove(conv, out _);
            }
            _logger.LogError(ex, "处理KCP握手异常: ClientId={ClientId}, Conv={Conv}", clientId, conv);
        }
        finally
        {
            pendingSession?.Dispose();
            if (!published) candidate?.Dispose();
        }
    }

    private void SendHandshakeConfirmation(IPEndPoint clientEndpoint, byte[] confirmation)
    {
        var sentBytes = _socket.SendTo(confirmation, clientEndpoint);
        _logger.LogDebug(
            "已发送KCP wire v{Version}握手确认: Remote={RemoteEndpoint}, Bytes={Bytes}",
            ProtocolConstants.CurrentProtocolVersion,
            clientEndpoint,
            sentBytes);
    }

    /// <summary>
    /// 处理客户端断开连接
    /// </summary>
    private void HandleClientDisconnection(string clientId)
    {
        try
        {
            if (_connections.TryRemove(clientId, out var connection))
            {
                if (_conversationOwners.TryGetValue(connection.ConversationId, out var owner)
                    && string.Equals(owner, clientId, StringComparison.Ordinal))
                {
                    _conversationOwners.TryRemove(connection.ConversationId, out _);
                }
                connection.StateChanged -= OnConnectionStateChanged;

                _logger.LogDebug("移除KCP连接: {ClientId}", clientId);

                var closeTask = CloseRemovedConnectionAsync(clientId, connection);
                if (!closeTask.IsCompleted)
                {
                    _connectionCloseTasks.TryAdd(closeTask, 0);
                    _ = closeTask.ContinueWith(completedTask =>
                    {
                        _connectionCloseTasks.TryRemove(completedTask, out _);
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "处理客户端断开连接异常: {ClientId}", clientId);
        }
    }

    private void ScheduleFailureStop()
    {
        lock (_lifecycleLock)
        {
            if (_failureStopTask is null || _failureStopTask.IsCompleted)
            {
                _failureStopTask = StopAsync();
            }
        }
    }

    private async Task CloseRemovedConnectionAsync(string clientId, KcpServerTransport connection)
    {
        try
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "关闭KCP连接时发生异常: {ClientId}", clientId);
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// 连接状态变化处理
    /// </summary>
    private void OnConnectionStateChanged(object? sender, TransportStateEventArgs e)
    {
        if (e.CurrentState == PulseRPC.Shared.ConnectionState.Disconnected)
        {
            var connection = (KcpServerTransport)sender!;
            HandleClientDisconnection(connection.Id);
        }
    }

    internal void InvokeTransportStateChanged(KcpServerTransport transport,
        EventHandler<TransportStateEventArgs> handler, TransportStateEventArgs args)
    {
        // CloseAsync 的 await 前后都在实际同步事件边界标记；不把标记流入用户 Task。
        var previous = _processingListener;
        try
        {
            _processingListener = this;
            handler(transport, args);
        }
        finally
        {
            _processingListener = previous;
        }
    }

    /// <summary>
    /// 释放资源
    /// </summary>
    public void Dispose()
    {
        Task disposeTask;
        lock (_lifecycleLock)
        {
            disposeTask = _disposeTask ??= DisposeCoreAsync();
        }
        // 接收或关闭状态回调不能等待包含自身的任务；标记只覆盖同步调用，
        // 不跨 await。外部 Dispose 仍等待同一清理任务。
        if (!ReferenceEquals(_processingListener, this))
            disposeTask.GetAwaiter().GetResult();
    }

    private async Task DisposeCoreAsync()
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            await StopAsync().ConfigureAwait(false);
            Task? failureStopTask;
            lock (_lifecycleLock)
            {
                failureStopTask = _failureStopTask;
            }
            if (failureStopTask is not null)
                await failureStopTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "释放KCP监听器资源异常");
        }
        finally
        {
            try
            {
                _socket?.Dispose();
                _cts.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "释放底层资源异常");
            }
        }
    }
}
