using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using MemoryPack;
using Microsoft.Extensions.Logging;
using PulseRPC.Clustering;
using PulseRPC.Messaging;
using PulseRPC.Shared;
using PulseRPC.Shared.Buffers;
using PulseRPC.Shared.Tcp;

namespace PulseRPC.Server.Clustering;

/// <summary>节点 TCP 线路保护的部署模式。</summary>
public enum NodeTransportSecurityMode
{
    /// <summary>尚未声明线路保护；节点传输会拒绝启动。</summary>
    Unspecified = 0,

    /// <summary>节点端口由外部 mTLS service mesh、sidecar 或 TLS 终止层保护。</summary>
    ExternalMutualTls = 1,

    /// <summary>仅本机测试允许明文 TCP；不得用于生产。</summary>
    InsecureDevelopment = 2,
}

/// <summary>
/// 节点 TCP 传输的连接参数。
/// </summary>
public sealed class TcpNodeTransportOptions
{
    /// <summary>
    /// 节点线路保护模式。必须显式设置；生产只能使用 <see cref="NodeTransportSecurityMode.ExternalMutualTls"/>。
    /// </summary>
    public NodeTransportSecurityMode SecurityMode { get; set; }

    /// <summary>TCP 建连与底层握手超时。默认 10 秒。</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>单次节点 RPC 的默认等待超时。默认 30 秒。</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>单帧最大字节数。默认 4 MiB。</summary>
    public int MaxFrameSize { get; set; } = 4 * 1024 * 1024;

    /// <summary>发送的原始消息体字节数上限；必须为正值，未设置时沿用 MaxFrameSize。</summary>
    public int? MaxSendPacketSize { get; set; }

    /// <summary>接收的原始消息体字节数上限；必须为正值，未设置时沿用 MaxFrameSize。</summary>
    public int? MaxReceivePacketSize { get; set; }

    /// <summary>每连接托管读取缓冲区字节数；必须为正值，未设置时沿用 RecvBufferSize，不改变 socket 缓冲区。</summary>
    public int? ReceiveBufferSize { get; set; }

    /// <summary>同一节点 transport 的出站连接共享的活跃发送容量上限；默认 0 不另设字节限制，不含闲置缓存、业务对象及用户持有内存。</summary>
    public long MaxBufferedSendBytes { get; set; }

    /// <summary>同一节点 transport 的出站连接共享的组帧及解码活跃容量上限；默认 0 不另设字节限制，不含移交后的内存。</summary>
    public long MaxBufferedReceiveBytes { get; set; }

    /// <summary>完整合法帧头到正文完成的绝对期限；必须为正值，默认 30 秒，不限制空闲连接。</summary>
    public TimeSpan ReceiveBodyTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>每条节点连接的有界发送队列容量。默认 4096。</summary>
    public int SendQueueCapacity { get; set; } = 4096;

    /// <summary>一次建连失败后，同目标节点再次拨号前的最短冷却时间。默认 250ms。</summary>
    public TimeSpan ReconnectBackoff { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>是否禁用 Nagle 算法。默认启用低延迟模式。</summary>
    public bool NoDelay { get; set; } = true;

    /// <summary>Socket receive buffer request in bytes; default 8192 preserves existing behavior.</summary>
    public int RecvBufferSize { get; set; } = 8192;

    /// <summary>Socket send buffer request in bytes; default 8192 preserves existing behavior.</summary>
    public int SendBufferSize { get; set; } = 8192;

    /// <summary>
    /// 建连成功后必须协商出的能力。默认要求当前生产节点 wire 的全部安全能力。
    /// </summary>
    public NodeTransportCapabilities RequiredCapabilities { get; set; } =
        NodeWireProtocol.SupportedCapabilities;
}

/// <summary>
/// 仅供 <see cref="TcpNodeTransport"/> 使用的 PulseRPC TCP 客户端连接。
/// </summary>
internal sealed class TcpNodeClient : TcpTransport
{
    private readonly string _id;
    private readonly TimeSpan _connectTimeout;
    private readonly Channel<byte> _writePermit = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        // 完成当前写入不能同步执行下一位写入者，否则其工作会拖住当前调用的完成和名额归还。
        AllowSynchronousContinuations = false,
    });
    private int _availableWriteSlots;
    private readonly TaskCompletionSource<bool> _handshakeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _lifecycleGate = new();
    private readonly CancellationToken _connectionToken;
    private readonly TaskCompletionSource _closeCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _receiveObserverTask;
    private Task? _cancelTask;
    private int _activeOperations;
    private bool _stopCompleted;
    private bool _cleanupStarted;
    private int _clientDisposed;

    public TcpNodeClient(
        string id,
        TcpTransportOptions options,
        TimeSpan connectTimeout,
        ILogger logger)
        : base(options, logger)
    {
        _id = id;
        _connectTimeout = connectTimeout;
        _availableWriteSlots = options.SendQueueCapacity;
        _connectionToken = _cts.Token;
        _writePermit.Writer.TryWrite(0);
    }

    public override string Id => _id;

    public async Task ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        if (!TryEnterOperation())
        {
            throw new ObjectDisposedException(nameof(TcpNodeClient));
        }

        try
        {
            await ConnectCoreAsync(host, port, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitOperation();
        }
    }

    private async Task ConnectCoreAsync(string host, int port, CancellationToken cancellationToken)
    {
        if (IsConnected && _handshakeCompleted)
        {
            return;
        }

        ChangeState(ConnectionState.Connecting);
        _connectionToken.ThrowIfCancellationRequested();

        using var timeoutCts = new CancellationTokenSource(_connectTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts.Token,
            _connectionToken);

        try
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = _options.NoDelay,
                ReceiveBufferSize = _options.RecvBufferSize,
                SendBufferSize = _options.SendBufferSize,
            };
            lock (_lifecycleGate)
            {
                if (_clientDisposed == 0)
                    _socket = socket;
            }
            if (!ReferenceEquals(_socket, socket))
            {
                socket.Dispose();
                _connectionToken.ThrowIfCancellationRequested();
                throw new ObjectDisposedException(nameof(TcpNodeClient));
            }
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, _options.KeepAlive);

            await socket.ConnectAsync(host, port, linkedCts.Token).ConfigureAwait(false);
            _connectionToken.ThrowIfCancellationRequested();
            _stream = new NetworkStream(socket, ownsSocket: true);
            ChangeState(ConnectionState.Connected);
            _connectionToken.ThrowIfCancellationRequested();

            _receiveTask = ReceiveLoopAsync();
            _receiveObserverTask = ObserveReceiveLoopAsync(_receiveTask);

            if (!await SendHandshakeRequestAsync($"PulseRPC-Node-{_id}", linkedCts.Token).ConfigureAwait(false))
            {
                throw new IOException("发送 PulseRPC 节点传输握手失败。");
            }

            var accepted = await _handshakeCompletion.Task.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            if (!accepted)
            {
                throw new IOException("远端拒绝 PulseRPC 节点传输握手。");
            }

            // 节点连接使用下面的确认写路径；不能使用 TcpTransport 的“仅入队即成功”发送队列。
        }
        catch (OperationCanceledException ex)
            when (ex.CancellationToken == linkedCts.Token)
        {
            // 先捕获本层令牌，再顺序分类；不能让并发取消落在两个互斥 filter 的状态读取之间。
            Exception failure = ex;
            if (cancellationToken.IsCancellationRequested)
            {
                failure = new OperationCanceledException(ex.Message, ex, cancellationToken);
            }
            else if (timeoutCts.IsCancellationRequested && !_connectionToken.IsCancellationRequested)
            {
                failure = new TimeoutException(
                    $"连接节点 {host}:{port} 在 {_connectTimeout} 内未完成 TCP/握手。",
                    ex);
            }

            ChangeState(ConnectionState.Failed, failure.Message, failure);
            Dispose();
            if (ReferenceEquals(failure, ex))
                throw;
            throw failure;
        }
        catch (Exception ex)
        {
            ChangeState(ConnectionState.Failed, ex.Message, ex);
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// 节点数据面只有在完整帧真正写入 NetworkStream 后才报告成功。并发写等待数由
    /// SendQueueCapacity 限制；容量耗尽时 fail fast，避免无界缓冲与“入队成功但写失败”静默丢包。
    /// SendTimeout 覆盖等锁与写入；已开始写入的超时会关闭整条连接，原写操作结束后才归还帧缓冲。
    /// </summary>
    public override async Task<bool> SendAsync(
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken = default)
    {
        try { return await SendCoreAsync(data, null, cancellationToken).ConfigureAwait(false); }
        catch (PulseRPC.Server.Processing.RpcAdmissionException) { return false; }
    }

    internal Task<bool> SendNodeFrameAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        => SendCoreAsync(data, null, cancellationToken);

    internal Task<bool> SendSerializedNodeFrameAsync(Action<BoundedBufferWriter, BufferBudget> serialize,
        CancellationToken cancellationToken, TimeSpan requestTimeout = default)
        => SendCoreAsync(default, serialize, cancellationToken, requestTimeout);

    private async Task<bool> SendCoreAsync(ReadOnlyMemory<byte> data,
        Action<BoundedBufferWriter, BufferBudget>? serialize, CancellationToken cancellationToken,
        TimeSpan requestTimeout = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryEnterOperation())
        {
            return false;
        }

        try
        {
            if (!IsConnected || _stream is null || _connectionToken.IsCancellationRequested)
            {
                return false;
            }
            var maximumSize = _options.MaxSendPacketSize ?? _options.MaxPacketSize;
            if (serialize is null && (data.Length <= 0 || data.Length > maximumSize))
                throw new PulseRPC.Server.Processing.RpcAdmissionException("节点发送帧大小超过本地允许范围。");

            if (!TryAcquireWriteSlot())
            {
                throw new PulseRPC.Server.Processing.RpcAdmissionException("节点连接的最大并发写入数已达到上限。");
            }

            try
            {
                var started = Stopwatch.GetTimestamp();
                // 序列化在写锁外完成：写入名额已限制同时存在的帧数，锁内只保留顺序敏感的
                // 线路变换（加密帧序号必须与写入顺序一致）和真正的写入。
                using var serialized = serialize is null ? null : Serialize(serialize, maximumSize);
                if (serialized is not null)
                {
                    data = serialized.WrittenMemory;
                    if (data.IsEmpty) return false;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (!await AcquireWriteLockAsync(started, cancellationToken, requestTimeout).ConfigureAwait(false))
                    return false;
                var writeStarted = false;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_connectionToken.IsCancellationRequested || !IsConnected || _stream is not { } stream)
                    {
                        return false;
                    }

                    var transformed = TryEncodeWirePayload(data.Span, out var wirePayload);
                    using var payloadOwner = wirePayload;
                    var bodyLength = transformed ? wirePayload.Data.Length : data.Length;
                    using var frame = serialized is not null && !transformed
                        ? serialized.DetachBuffer()
                        : OwnedBuffer.Rent(checked(FrameHeader.Size + bodyLength), SendMemoryBudget, ArrayPool<byte>.Shared);
                    var buffer = frame.Array;
                    var header = buffer.AsSpan(0, FrameHeader.Size);
                    BinaryPrimitives.WriteUInt16LittleEndian(header, ProtocolConstants.ProtocolMagic);
                    BinaryPrimitives.WriteInt32LittleEndian(header[2..], bodyLength);
                    BinaryPrimitives.WriteUInt16LittleEndian(header[6..], 0);
                    BinaryPrimitives.WriteUInt16LittleEndian(
                        header[8..],
                        transformed ? ToFrameFlags(wirePayload.Flags) : FrameHeader.FlagNone);
                    if (transformed)
                        wirePayload.Data.CopyTo(buffer, FrameHeader.Size);
                    else if (serialized is null)
                        data.Span.CopyTo(buffer.AsSpan(FrameHeader.Size));
                    serialized?.Dispose();
                    payloadOwner.Dispose();

                    // 一旦取得写锁，不再用单个调用者的取消令牌中断半帧写入；连接级 Dispose
                    // 仍可通过 _cts 终止写操作。RPC 可结束外层等待，帧仍保留到实际写入结束。
                    var remaining = GetRemainingSendTime(started);
                    if (remaining <= TimeSpan.Zero)
                        throw new TimeoutException("节点 TCP 发送在写入前已超过 SendTimeout。");
                    try
                    {
                        writeStarted = true;
                        var write = stream.WriteAsync(
                            new ReadOnlyMemory<byte>(buffer, 0, FrameHeader.Size + bodyLength),
                            _connectionToken);
                        if (write.IsCompleted)
                            await write.ConfigureAwait(false);
                        else
                            await WaitForWriteAsync(write.AsTask(), remaining).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex)
                        when (ex.CancellationToken == _connectionToken && _connectionToken.IsCancellationRequested)
                    {
                        // 连接关闭中止的是整条线路的写入，不是单次 RPC 的业务取消。
                        throw new NodeConnectionWriteAbortedException(ex);
                    }
                    catch (Exception ex) when (stream.GetType() == typeof(NetworkStream) &&
                        (ex.GetType() == typeof(ObjectDisposedException) ||
                         ex.GetType() == typeof(IOException) && ex.InnerException?.GetType() == typeof(ObjectDisposedException)))
                    {
                        // 接收循环可能先关闭 socket；真实网络写入的释放异常不依赖取消令牌已生效。
                        // 数据准备和派生流不在此来源契约内，不能凭对象名或异常文本推断连接关闭。
                        throw new NodeConnectionWriteAbortedException(ex);
                    }
                    Interlocked.Add(ref _totalBytesSent, FrameHeader.Size + bodyLength);
                    return true;
                }
                // Input memory/formatters can throw the same exception types as I/O.
                // Only a failure after entering the actual stream write retires this peer.
                catch (Exception ex) when (writeStarted && (ex is IOException or SocketException))
                {
                    ChangeState(ConnectionState.Failed, $"节点 TCP 写入失败：{ex.Message}", ex);
                    throw;
                }
                finally
                {
                    _writePermit.Writer.TryWrite(0);
                }
            }
            catch (Exception ex) when (ex is BufferBudgetExceededException or BufferLimitExceededException)
            {
                throw new PulseRPC.Server.Processing.RpcAdmissionException("节点发送帧超过本地缓冲容量或消息大小上限。");
            }
            finally
            {
                ReleaseWriteSlot();
            }
        }
        finally
        {
            ExitOperation();
        }
    }

    // 写入名额只做立即准入，不承载等待者；持有到原写操作和帧清理真正结束。
    private bool TryAcquireWriteSlot()
    {
        while (true)
        {
            var available = Volatile.Read(ref _availableWriteSlots);
            if (available == 0) return false;
            if (Interlocked.CompareExchange(ref _availableWriteSlots, available - 1, available) == available)
                return true;
        }
    }

    private void ReleaseWriteSlot() => Interlocked.Increment(ref _availableWriteSlots);

    private BoundedBufferWriter Serialize(Action<BoundedBufferWriter, BufferBudget> serialize, int maximumSize)
    {
        var scratchLimit = (int)Math.Min(int.MaxValue - FrameHeader.Size, 3L * maximumSize + 256);
        var writer = new BoundedBufferWriter(maximumSize, SendMemoryBudget, scratchLimit, FrameHeader.Size, ArrayPool<byte>.Shared);
        try
        {
            serialize(writer, SendMemoryBudget);
            return writer;
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    private async ValueTask<bool> AcquireWriteLockAsync(long started, CancellationToken callerToken,
        TimeSpan requestTimeout)
    {
        if (_writePermit.Reader.TryRead(out _))
            return true;

        // 只有竞争路径才创建链接 CTS 和计时器；取消必须作用于真正的锁等待，不能只取消外层观察。
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _connectionToken);
        var remaining = GetRemainingSendTime(started);
        if (remaining <= TimeSpan.Zero)
            throw new TimeoutException("等待节点 TCP 写锁超过 SendTimeout。");
        // Ask 的请求期限在进入发送前已经启动，覆盖等锁阶段；更晚的发送计时器无需重复启动。
        // 真正开始写入后仍由独立 SendTimeout 控制，不能用 RPC 取消提前归还帧。
        if (requestTimeout <= TimeSpan.Zero || requestTimeout > _options.SendTimeout)
            waitCts.CancelAfter(remaining);
        try
        {
            await _writePermit.Reader.ReadAsync(waitCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == waitCts.Token)
        {
            if (callerToken.IsCancellationRequested)
                throw new OperationCanceledException(ex.Message, ex, callerToken);
            if (_connectionToken.IsCancellationRequested)
                return false;
            throw new TimeoutException("等待节点 TCP 写锁超过 SendTimeout。", ex);
        }
    }

    private TimeSpan GetRemainingSendTime(long started)
        => _options.SendTimeout - Stopwatch.GetElapsedTime(started);

    private async Task WaitForWriteAsync(Task write, TimeSpan remaining)
    {
        try
        {
            await write.WaitAsync(remaining).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 计时器与真实 I/O 可同时完成。无论哪方先被观察，都不能遗漏原写任务的异常。
            if (write.IsCompleted)
            {
                await write.ConfigureAwait(false);
                throw;
            }
            Dispose();
            Exception? writeFailure = null;
            try
            {
                // 网络写仍持有帧内存；即使超时，也必须等真实 I/O 终结才能交还缓冲。
                await write.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                writeFailure = ex;
            }
            throw new TimeoutException("节点 TCP 写入超过 SendTimeout，连接已关闭。", writeFailure);
        }
    }

    protected override Task HandleHandshakeMessageAsync(FrameHeader header, ReadOnlyMemory<byte> data)
    {
        try
        {
            if (header.Flags != ProtocolConstants.HandshakeResponseFlag)
            {
                _handshakeCompletion.TrySetException(
                    new IOException($"收到未知节点握手帧 Flags=0x{header.Flags:X4}。"));
                return Task.CompletedTask;
            }

            var response = HandshakeResponse.FromBytes(data.Span);
            var accepted = response.Accepted &&
                           response.ServerProtocolVersion == ProtocolConstants.CurrentProtocolVersion &&
                           TryCompleteWireHandshake(response.Extensions, out _);
            _handshakeCompleted = accepted;
            _handshakeCompletion.TrySetResult(accepted);
        }
        catch (Exception ex)
        {
            _handshakeCompletion.TrySetException(ex);
        }

        return Task.CompletedTask;
    }

    private async Task ObserveReceiveLoopAsync(Task receiveTask)
    {
        try
        {
            await receiveTask.ConfigureAwait(false);
        }
        catch
        {
            // ReceiveLoopAsync 已负责记录异常；这里只负责补齐状态。
        }
        finally
        {
            if (Volatile.Read(ref _clientDisposed) == 0 && State == ConnectionState.Connected)
            {
                ChangeState(ConnectionState.Disconnected, "远端关闭节点连接。");
            }
        }
    }

    private bool TryEnterOperation()
    {
        lock (_lifecycleGate)
        {
            if (_clientDisposed != 0)
                return false;
            _activeOperations++;
            return true;
        }
    }

    private void ExitOperation()
    {
        bool cleanup;
        lock (_lifecycleGate)
        {
            _activeOperations--;
            cleanup = TryStartCleanup();
        }
        if (cleanup)
            _ = FinishCloseAsync();
    }

    // 仅在 _lifecycleGate 内调用。只有最后一个已接纳操作退出后才允许最终释放资源。
    private bool TryStartCleanup()
    {
        if (!_stopCompleted || _activeOperations != 0 || _cleanupStarted)
            return false;
        _cleanupStarted = true;
        return true;
    }

    /// <summary>停止接纳并中止连接；不在接收/发送回调中同步等待自身。最终回收由 CloseAsync 确认。</summary>
    public override void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (_clientDisposed != 0)
                return;
            Volatile.Write(ref _clientDisposed, 1);
        }

        _cancelTask = _cts.CancelAsync();
        _socket?.Dispose();
        bool cleanup;
        lock (_lifecycleGate)
        {
            _stopCompleted = true;
            cleanup = TryStartCleanup();
        }
        if (cleanup)
            _ = FinishCloseAsync();
    }

    internal Task CloseAsync()
    {
        Dispose();
        return _closeCompletion.Task;
    }

    internal Task CloseCompletion => _closeCompletion.Task;

    private async Task FinishCloseAsync()
    {
        List<Exception>? failures = null;
        try
        {
            await _cancelTask!.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (failures ??= new()).Add(ex);
        }
        try
        {
            if (_receiveObserverTask is { } receive)
                await receive.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (failures ??= new()).Add(ex);
        }
        try
        {
            base.Dispose();
            _writePermit.Writer.TryComplete();
        }
        catch (Exception ex)
        {
            (failures ??= new()).Add(ex);
        }

        if (failures is null)
            _closeCompletion.TrySetResult();
        else
        {
            // 同步 Dispose 的调用者可能不等待 CloseAsync；关闭错误也必须留在日志中。
            try
            {
                _logger.LogError(new AggregateException(failures), "节点 TCP 连接关闭清理失败：{ConnectionId}", Id);
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
            _closeCompletion.TrySetException(failures);
            _ = _closeCompletion.Task.Exception; // Dispose-only 路径也观察故障，后续 await 仍可取得它。
        }
    }
}

/// <summary>
/// 一条已完成底层握手的节点连接，负责并发请求关联与断线清理。
/// </summary>
internal sealed class TcpNodeTransportConnection : IDisposable
{
    private readonly TcpNodeClient _transport;
    private readonly TimeSpan _requestTimeout;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _requestSlots;
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<ReadOnlyMemory<byte>>> _pending = new();
    private IOException? _closeReason;
    private int _disposed;

    public TcpNodeTransportConnection(
        TcpNodeClient transport,
        TimeSpan requestTimeout,
        int maxPendingRequests,
        ILogger logger)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _requestTimeout = requestTimeout;
        if (maxPendingRequests <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPendingRequests));
        }

        _requestSlots = new SemaphoreSlim(maxPendingRequests, maxPendingRequests);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _transport.DataReceived += OnDataReceived;
        _transport.StateChanged += OnStateChanged;
    }

    public bool IsConnected => Volatile.Read(ref _closeReason) is null && _transport.IsConnected;

    public async ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        ValidateOutboundFrame(frame, requireResponse: false);

        if (!await _transport.SendNodeFrameAsync(frame, cancellationToken).ConfigureAwait(false))
        {
            throw Volatile.Read(ref _closeReason)
                ?? new IOException("节点帧未能写入 TCP 连接（连接已关闭或有界写队列已满）。");
        }
    }

    internal async ValueTask SendSerializedFrameAsync(Action<BoundedBufferWriter, BufferBudget> serialize,
        CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        if (!await _transport.SendSerializedNodeFrameAsync(serialize, cancellationToken).ConfigureAwait(false))
            throw Volatile.Read(ref _closeReason)
                ?? new IOException("节点帧未能写入 TCP 连接（连接已关闭或有界写队列已满）。");
    }

    public async ValueTask<ReadOnlyMemory<byte>> AskFrameAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        var header = ValidateOutboundFrame(frame, requireResponse: true);
        return await AskCoreAsync(header, frame, null, cancellationToken).ConfigureAwait(false);
    }

    internal ValueTask<ReadOnlyMemory<byte>> AskSerializedFrameAsync(MessageHeader header,
        Action<BoundedBufferWriter, BufferBudget> serialize, CancellationToken cancellationToken)
    {
        ThrowIfClosed();
        return AskCoreAsync(ReadOnlyEnvelopeHeader.FromHeader(header), default, serialize, cancellationToken);
    }

    private async ValueTask<ReadOnlyMemory<byte>> AskCoreAsync(ReadOnlyEnvelopeHeader header,
        ReadOnlyMemory<byte> frame, Action<BoundedBufferWriter, BufferBudget>? serialize,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_requestSlots.Wait(0))
        {
            throw new PulseRPC.Server.Processing.RpcAdmissionException("节点连接的最大并发请求数已达到上限。");
        }

        try
        {
            var completion = new TaskCompletionSource<ReadOnlyMemory<byte>>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            if (!_pending.TryAdd(header.MessageId, completion))
            {
                throw new InvalidOperationException($"节点请求 MessageId '{header.MessageId}' 已在等待响应。");
            }

            try
            {
                // 关闭可能已遍历完旧 pending 集合；登记后必须再次检查，不能遗留迟到的请求。
                ThrowIfClosed();
                using var timeoutCts = _requestTimeout > TimeSpan.Zero
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                    : null;
                timeoutCts?.CancelAfter(_requestTimeout);
                var effectiveToken = timeoutCts?.Token ?? cancellationToken;
                // 直接取消已有的响应信号，避免每个请求再创建一个 WaitAsync 代理任务。
                using var cancelResponse = effectiveToken.UnsafeRegister(static (state, token) =>
                    ((TaskCompletionSource<ReadOnlyMemory<byte>>)state!).TrySetCanceled(token), completion);

                try
                {
                    var send = serialize is null
                        ? CopyAndSendFrameAsync(frame, effectiveToken)
                        : _transport.SendSerializedNodeFrameAsync(serialize, effectiveToken, _requestTimeout);
                    bool sent;
                    try
                    {
                        // The caller's deadline bounds the RPC wait, including sending.
                        // An active write still owns its frame and connection-level deadline.
                        sent = await send.WaitAsync(effectiveToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        _ = ObserveSendCompletionAsync(send);
                        throw;
                    }
                    if (!sent)
                    {
                        throw Volatile.Read(ref _closeReason)
                            ?? new IOException("节点请求未能写入 TCP 连接（连接已关闭或有界写队列已满）。");
                    }

                    return await completion.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                    when (timeoutCts is not null && ex.CancellationToken == effectiveToken)
                {
                    var deadlineCancelled = timeoutCts.IsCancellationRequested;
                    if (cancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException(ex.Message, ex, cancellationToken);
                    if (deadlineCancelled)
                        throw new TimeoutException(
                            $"节点请求 MessageId '{header.MessageId}' 在 {_requestTimeout} 内未收到响应。",
                            ex);
                    throw;
                }
            }
            finally
            {
                _pending.TryRemove(header.MessageId, out _);
            }
        }
        finally
        {
            _requestSlots.Release();
        }
    }

    private static ReadOnlyEnvelopeHeader ValidateOutboundFrame(
        ReadOnlyMemory<byte> frame,
        bool requireResponse)
    {
        if (!EnvelopeRelay.TryReadHeader(frame, out var header, out _))
        {
            throw new ArgumentException("节点传输只接受合法的 PulseRPC 完整协议帧。", nameof(frame));
        }

        if (header.MessageId == Guid.Empty)
        {
            throw new ArgumentException("节点协议帧必须包含非空 MessageId。", nameof(frame));
        }

        if (requireResponse && header.Type is not MessageType.Request and not MessageType.ReverseRequest)
        {
            throw new ArgumentException("AskFrameAsync 只接受请求类型的节点协议帧。", nameof(frame));
        }

        return header;
    }

    private Task<bool> CopyAndSendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        // Serialization copies borrowed input before the first write-lock wait, so
        // an early RPC timeout cannot leave the transport reading caller-owned data.
        => _transport.SendSerializedNodeFrameAsync((writer, _) =>
        {
            var destination = writer.GetSpan(frame.Length);
            frame.Span.CopyTo(destination);
            writer.Advance(frame.Length);
        }, cancellationToken, _requestTimeout);

    private static async Task ObserveSendCompletionAsync(Task<bool> send)
    {
        // The transport retains the write slot and frame until actual I/O ends;
        // observe a late failure even after this RPC has stopped waiting.
        try { await send.ConfigureAwait(false); }
        catch { }
    }

    private void OnDataReceived(object? sender, TransportDataEventArgs eventArgs)
    {
        if (!EnvelopeRelay.TryReadHeader(eventArgs.Data, out var header, out var payload))
        {
            _logger.LogWarning("节点连接收到损坏的 PulseRPC 响应帧，已丢弃。");
            return;
        }

        if (header.Type is not MessageType.Response and not MessageType.Error)
        {
            _logger.LogWarning(
                "节点出站连接收到非响应帧 Type={MessageType}, MessageId={MessageId}，已丢弃。",
                header.Type,
                header.MessageId);
            return;
        }

        if (!_pending.TryGetValue(header.MessageId, out var completion))
        {
            _logger.LogDebug("节点连接收到已超时或未知响应 MessageId={MessageId}。", header.MessageId);
            return;
        }

        if (header.Type == MessageType.Error)
        {
            try
            {
                var error = MemoryPackSerializer.Deserialize<ErrorResponse>(payload.Span)
                    ?? throw new InvalidDataException("远端节点返回了空错误响应。");
                completion.TrySetException(new PulseRemoteException(
                    error.ErrorMessage, error.ErrorCode, error.ErrorDetails));
            }
            catch (Exception ex)
            {
                completion.TrySetException(new InvalidOperationException("远端节点返回了无法解析的错误响应。", ex));
            }

            return;
        }

        completion.TrySetResult(payload);
    }

    private void OnStateChanged(object? sender, TransportStateEventArgs eventArgs)
    {
        if (eventArgs.CurrentState is ConnectionState.Disconnected or ConnectionState.Failed)
        {
            FailPending(SetCloseReason(new IOException(
                $"节点 TCP 连接已断开：{eventArgs.Reason ?? eventArgs.CurrentState.ToString()}",
                eventArgs.Exception)));
        }
    }

    private void FailPending(Exception exception)
    {
        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out var completion))
            {
                if (completion.TrySetException(exception))
                {
                    // 写入可能先失败，使调用者不再等待此响应任务；仍须观察退休产生的内部异常。
                    _ = completion.Task.Exception;
                }
            }
        }
    }

    private IOException SetCloseReason(IOException exception)
        => Interlocked.CompareExchange(ref _closeReason, exception, null) ?? exception;

    private void ThrowIfClosed()
    {
        if (Volatile.Read(ref _closeReason) is { } exception)
        {
            throw exception;
        }
    }

    public void Dispose()
    {
        // 首个连接故障不能被后续 Dispose 替换；只在正常退休时补充网络关闭原因。
        var exception = Volatile.Read(ref _closeReason)
            ?? SetCloseReason(new IOException("节点 TCP 连接代际已关闭。"));
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _transport.DataReceived -= OnDataReceived;
        _transport.StateChanged -= OnStateChanged;
        FailPending(exception);
        _transport.Dispose();
    }

    internal Task CloseAsync()
    {
        Dispose();
        return _transport.CloseAsync();
    }

    internal Task CloseCompletion => _transport.CloseCompletion;
}
