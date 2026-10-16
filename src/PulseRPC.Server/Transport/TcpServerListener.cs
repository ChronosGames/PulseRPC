using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Shared;
using PulseRPC.Shared.Buffers;
using PulseRPC.Shared.Security;
using PulseRPC.Shared.Tcp;
using ConnectionState = PulseRPC.Shared.ConnectionState;

namespace PulseRPC.Server.Transport;

/// <summary>
/// TCP服务端连接
/// </summary>
public class TcpServerTransport : TcpTransport, IServerTransport
{
    private readonly string _id;
    private readonly DateTime _connectedAt;
    private DateTime _lastActivityAt;
    private int _receiveStarted;
    private Task? _delayedCloseTask;

    public override string Id => _id;

    /// <summary>
    /// 使用已连接的Socket创建服务端连接
    /// </summary>
    public TcpServerTransport(string id, Socket socket, TcpTransportOptions? options = null,
        ILogger? logger = null)
        : base(options, logger)
    {
        _id = id;
        _connectedAt = DateTime.UtcNow;
        _lastActivityAt = DateTime.UtcNow;

        // 替换Socket
        _socket?.Dispose();
        _socket = socket;
        _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, _options.KeepAlive);
        _socket.LingerState = _options.EnableLinger
            ? new LingerOption(true, _options.LingerTime)
            : new LingerOption(false, 0);

        // 创建网络流
        _stream = new NetworkStream(socket, true);

        // 设置状态
        _state = ConnectionState.Connected;

        // 订阅基类事件并转发到ITransportConnection事件
        this.StateChanged += OnBaseStateChanged;
        ReceiveActivity = OnBaseDataReceived;

        _logger.LogInformation("接受客户端连接: {ConnectionId} 从 {RemoteEndPoint}", _id, socket.RemoteEndPoint);
    }

    /// <summary>
    /// 在 PulseServer 已同步注册 channel 与消息处理器后启动收包，避免首帧落入尚未就绪的连接。
    /// </summary>
    internal void StartReceiving()
    {
        if (Interlocked.Exchange(ref _receiveStarted, 1) != 0)
        {
            return;
        }

        if (_state != ConnectionState.Connected)
        {
            return;
        }

        _receiveTask = ReceiveLoopAsync();
    }

    /// <summary>
    /// 处理基类状态变化事件
    /// </summary>
    private void OnBaseStateChanged(object? sender, TransportStateEventArgs e)
    {
        ChangeState(e.CurrentState, e.Reason, e.Exception);
    }

    /// <summary>
    /// 处理基类数据接收事件
    /// </summary>
    private void OnBaseDataReceived()
    {
        // 更新最后活动时间
        _lastActivityAt = DateTime.UtcNow;
    }

    /// <summary>
    /// 发送数据时也要更新活动时间
    /// </summary>
    public override async Task<bool> SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var result = await base.SendAsync(data, cancellationToken);
        if (result)
        {
            _lastActivityAt = DateTime.UtcNow;
        }
        return result;
    }

    internal new async Task<bool> SendSerializedAsync(Action<BoundedBufferWriter> serialize, int maxPacketSize,
        CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        var result = await base.SendSerializedAsync(serialize, maxPacketSize, cancellationToken, timeout).ConfigureAwait(false);
        if (result) _lastActivityAt = DateTime.UtcNow;
        return result;
    }

    /// <summary>
    /// 处理握手消息
    /// </summary>
    protected override async Task HandleHandshakeMessageAsync(FrameHeader header, ReadOnlyMemory<byte> data)
    {
        try
        {
            // 检查是否为握手请求
            if (header.Flags == ProtocolConstants.HandshakeRequestFlag)
            {
                // 解析握手请求
                var handshake = HandshakeMessage.FromBytes(data.Span);

                _logger.LogInformation(
                    "收到握手请求: ClientName={ClientName}, ProtocolVersion={Version}, ConnectionId={ConnectionId}",
                    handshake.ClientName, handshake.ProtocolVersion, _id);

                // 验证协议版本
                bool accepted = handshake.ProtocolVersion >= ProtocolConstants.MinSupportedProtocolVersion &&
                                handshake.ProtocolVersion <= ProtocolConstants.CurrentProtocolVersion;

                string? reason = null;
                string responseExtensions = "{}";
                if (!accepted)
                {
                    reason = $"不支持的协议版本 {handshake.ProtocolVersion}，支持的版本范围: " +
                             $"{ProtocolConstants.MinSupportedProtocolVersion}-{ProtocolConstants.CurrentProtocolVersion}";
                    _logger.LogWarning(reason + $", ConnectionId={_id}");
                }
                else
                {
                    accepted = TryAcceptWireHandshake(
                        handshake.Extensions,
                        out responseExtensions,
                        out reason);
                    if (!accepted)
                        _logger.LogWarning("wire v3 协商失败: {Reason}, ConnectionId={ConnectionId}", reason, _id);
                }

                // 发送握手响应
                await SendHandshakeResponseWithExtensionsAsync(accepted, reason, responseExtensions);

                if (accepted)
                {
                    _handshakeCompleted = true;

                    // 握手完成后启动发送任务（高并发发送优化）
                    StartSendTask();

                    _logger.LogInformation("握手成功: ConnectionId={ConnectionId}, ClientName={ClientName}",
                        _id, handshake.ClientName);
                }
                else
                {
                    // 握手失败，延迟断开连接以确保响应发送成功
                    _delayedCloseTask = CloseAfterHandshakeRejectionAsync();
                }
            }
            else if (header.Flags == ProtocolConstants.HandshakeResponseFlag)
            {
                _logger.LogWarning("服务端不应该收到握手响应，ConnectionId={ConnectionId}", _id);
            }
            else
            {
                _logger.LogWarning("未知的握手消息类型: Flags=0x{Flags:X4}, ConnectionId={ConnectionId}",
                    header.Flags, _id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "处理握手消息异常, ConnectionId={ConnectionId}", _id);
            await CloseAsync();
        }
    }

    private async Task CloseAfterHandshakeRejectionAsync()
    {
        try
        {
            await Task.Delay(100, _cts.Token).ConfigureAwait(false);
            await CloseAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// 关闭连接
    /// </summary>
    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (_state == ConnectionState.Disconnected)
            return Task.CompletedTask;

        try
        {
            ChangeState(ConnectionState.Disconnecting);

            // 关闭Socket
            if (_socket?.Connected == true)
            {
                _socket.Shutdown(SocketShutdown.Both);
                _socket.Close();
            }

            ChangeState(ConnectionState.Disconnected);
            _logger.LogInformation("客户端连接已关闭: {ConnectionId}", _id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "关闭连接异常: {ConnectionId}", _id);
            ChangeState(ConnectionState.Disconnected, $"关闭异常: {ex.Message}", ex);
        }

        return Task.CompletedTask;
    }

    public override void Dispose()
    {
        base.Dispose();
        _delayedCloseTask?.GetAwaiter().GetResult();
    }
}

/// <summary>
/// TCP服务端监听器
/// </summary>
public class TcpServerListener : IServerListener
{
    private readonly TcpListener _listener;
    private readonly Func<TcpListener, CancellationToken, ValueTask<TcpClient>> _accept;
    private readonly TcpTransportOptions _options;
    private readonly BufferBudget _sendBudget;
    private readonly BufferBudget _receiveBudget;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private Task? _acceptTask;
    private bool _isListening;
    private readonly int _port;

    public string Name => "TCP";
    public TransportType Type => TransportType.TCP;
    public EndPoint LocalEndPoint => _listener.LocalEndpoint;
    public bool IsListening => _isListening;

    public event EventHandler<ServerConnectionEventArgs>? ConnectionAccepted;

    public TcpServerListener(int port, TcpTransportOptions? options = null, ILogger? logger = null)
        : this(port, options, logger, IPAddress.Any)
    {
    }

    internal TcpServerListener(int port, TcpTransportOptions? options, ILogger? logger, IPAddress listenAddress)
        : this(port, options, logger, listenAddress, null)
    {
    }

    internal TcpServerListener(int port, TcpTransportOptions? options, ILogger? logger, IPAddress listenAddress,
        Func<TcpListener, CancellationToken, ValueTask<TcpClient>>? accept)
    {
        _port = port;
        _options = options ?? new TcpTransportOptions();
        TransportWireNegotiator.ValidateOptions(_options);
        _sendBudget = new BufferBudget(_options.MaxBufferedSendBytes);
        _receiveBudget = new BufferBudget(_options.MaxBufferedReceiveBytes);
        _logger = logger ?? NullLogger.Instance;
        _listener = new TcpListener(listenAddress ?? throw new ArgumentNullException(nameof(listenAddress)), port);
        _accept = accept ?? ((listener, token) => listener.AcceptTcpClientAsync(token));
    }

    /// <summary>
    /// 启动监听
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_isListening)
            return Task.CompletedTask;

        _isListening = true;

        try
        {
            // 启动监听
            _listener.Start();

            // 启动接受连接任务
            _acceptTask = AcceptConnectionsAsync(_cts.Token);

            _logger.LogInformation("TCP服务器监听已启动，端口: {Port}", _port);

            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            _isListening = false;
            _logger.LogError(ex, "启动TCP监听失败，端口: {Port}", _port);
            throw;
        }
    }

    /// <summary>
    /// 停止监听
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!_isListening)
            return;

        _isListening = false;

        // 取消接受连接任务
        await _cts.CancelAsync();

        // 停止监听
        _listener.Stop();

        // 等待接受连接任务完成
        try
        {
            if (_acceptTask != null)
                await _acceptTask;
        }
        catch (OperationCanceledException)
        {
            // 忽略取消异常
        }

        _logger.LogInformation("TCP服务器监听已停止，端口: {Port}", _port);
    }

    /// <summary>
    /// 接受连接循环
    /// </summary>
    private async Task AcceptConnectionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // 接受新连接
                TcpClient tcpClient;
                try
                {
                    tcpClient = await _accept(_listener, cancellationToken);
                }
                catch (SocketException exception) when (!cancellationToken.IsCancellationRequested &&
                    exception.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
                {
                    // 尚未接受的客户端中止连接，不应终止整个监听循环。
                    continue;
                }

                // 设置TCP选项
                tcpClient.NoDelay = _options.NoDelay;
                tcpClient.ReceiveBufferSize = _options.RecvBufferSize;
                tcpClient.SendBufferSize = _options.SendBufferSize;

                // 生成连接ID
                var connectionId = Guid.NewGuid().ToString("N");

                // 创建服务端连接
                var connection = new TcpServerTransport(connectionId, tcpClient.Client, _options, _logger);
                connection.ConfigureMemoryBudgets(_sendBudget, _receiveBudget);

                // 触发连接接受事件
                ConnectionAccepted?.Invoke(this, new ServerConnectionEventArgs(connection));

                // ConnectionAccepted 处理器必须先把 transport 挂入 ServerTransportChannel/MessageEngine，
                // 然后才允许底层循环读取握手或业务首帧。
                connection.StartReceiving();
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "接受TCP连接异常");
        }
    }

    /// <summary>
    /// 释放资源
    /// </summary>
    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        _cts.Dispose();
    }
}
