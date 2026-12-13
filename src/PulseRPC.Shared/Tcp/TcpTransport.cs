using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Shared.Security;
using PulseRPC.Diagnostics;
using PulseRPC.Shared.Buffers;

namespace PulseRPC.Shared.Tcp;

// Synchronous, single-consumer handoff. Set owner to null only after another lifetime
// has taken responsibility; otherwise the transport releases it when the callback returns.
internal delegate void OwnedTransportDataHandler(ReadOnlyMemory<byte> data, ref IMemoryOwner<byte>? owner);

/// <summary>
/// 传输层消息头结构（用于大包拆解）
/// 格式: [Magic:2][Length:4][MessageId:2][Flags:2] = 10 bytes
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public readonly struct FrameHeader
{
    public readonly ushort Magic;      // 协议魔数 0x5052 ('PR')
    public readonly int Length;        // 消息体长度
    public readonly ushort MessageId;  // 消息ID
    public readonly ushort Flags;      // 消息标志

    public const int Size = 10; // 2 + 4 + 2 + 2

    // 标志位定义
    public const ushort FlagNone = 0x0000;
    public const ushort FlagLargePacket = 0x0001;
    public const ushort FlagCompressed = 0x0002;
    public const ushort FlagChunked = 0x0004;
    public const ushort FlagEndOfChunk = 0x0008;
    public const ushort FlagEncrypted = 0x0010;

    public FrameHeader(int length, ushort messageId)
        : this(length, messageId, FlagNone)
    {
    }

    public FrameHeader(int length, ushort messageId, ushort flags)
        : this(ProtocolConstants.ProtocolMagic, length, messageId, flags)
    {
    }

    public FrameHeader(ushort magic, int length, ushort messageId, ushort flags)
    {
        Magic = magic;
        Length = length;
        MessageId = messageId;
        Flags = flags;
    }

    public bool IsValid => Magic == ProtocolConstants.ProtocolMagic;
    public bool IsHandshake => MessageId == ProtocolConstants.HandshakeMessageId;
    public bool IsLargePacket => (Flags & FlagLargePacket) != 0;
    public bool IsChunked => (Flags & FlagChunked) != 0;
    public bool IsEndOfChunk => (Flags & FlagEndOfChunk) != 0;
    public bool IsCompressed => (Flags & FlagCompressed) != 0;
    public bool IsEncrypted => (Flags & FlagEncrypted) != 0;
}

/// <summary>
/// 块传输头
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public readonly struct ChunkHeader
{
    public readonly int ChunkId;        // 块ID
    public readonly int ChunkIndex;     // 块索引
    public readonly int TotalChunks;    // 总块数
    public readonly int ChunkSize;      // 本块大小

    public const int Size = 16;

    public ChunkHeader(int chunkId, int chunkIndex, int totalChunks, int chunkSize)
    {
        ChunkId = chunkId;
        ChunkIndex = chunkIndex;
        TotalChunks = totalChunks;
        ChunkSize = chunkSize;
    }
}

/// <summary>
/// 发送项 - 封装一个完整帧（单帧收发，不再有应用层分片）。
/// 使用 readonly struct 避免堆分配。
/// </summary>
/// <remarks>
/// 缓冲区布局为「头部预留区 + 消息体」：
/// <c>Buffer[0 .. FrameHeader.Size)</c> 预留给帧头（由发送循环写入），
/// <c>Buffer[FrameHeader.Size .. FrameHeader.Size + BodyLength)</c> 为消息体。
/// 发送时一次性写出 <c>Buffer[0 .. FrameHeader.Size + BodyLength)</c>，
/// 避免头/体两次写入产生的额外 TCP 分段。
/// </remarks>
/// <summary>
/// 发送帧的完成信号与写出状态机。发送循环写出前用 <see cref="TryBeginWrite"/> 占用；
/// 调用方取消时用 <see cref="OnCallerCancelled"/> 决定「跳过本帧」还是「退役连接」，二者经 CAS 互斥。
/// 派生自 TaskCompletionSource 以复用每帧既有的一次分配。
/// </summary>
internal sealed class TcpSendSignal : TaskCompletionSource<bool>
{
    private const int StatePending = 0;   // 已入队，写出未开始，未取消
    private const int StateWriting = 1;   // 发送循环已占用，正在/即将写出
    private const int StateCancelled = 2; // 写出开始前被调用方取消，发送循环应跳过
    private const int StateCompleted = 3; // 写入及缓冲归还完成，迟到取消不能退役连接

    private readonly TcpTransport _owner;
    private int _state;

    public TcpSendSignal(TcpTransport owner)
        : base(TaskCreationOptions.RunContinuationsAsynchronously)
        => _owner = owner;

    /// <summary>发送循环写出前调用：占用成功（未被取消）返回 true；已被取消返回 false，应跳过本帧且不退役连接。</summary>
    public bool TryBeginWrite()
        => Interlocked.CompareExchange(ref _state, StateWriting, StatePending) == StatePending;

    public void Complete(bool sent)
    {
        Interlocked.Exchange(ref _state, StateCompleted);
        TrySetResult(sent);
    }

    /// <summary>
    /// 调用方取消回调（仅为可跳过的明文帧注册）。
    /// 写出尚未开始：标记跳过并就地以 false 完成本帧（缓冲仍由发送循环归还），连接保持可用。
    /// 写出已开始：退役整条连接——半帧必须收尾，与 CancelledWriteIgnoringToken 契约一致。
    /// </summary>
    public void OnCallerCancelled()
    {
        var prior = Interlocked.CompareExchange(ref _state, StateCancelled, StatePending);
        if (prior == StatePending)
            TrySetResult(false);
        else if (prior == StateWriting &&
            Interlocked.CompareExchange(ref _state, StateCancelled, StateWriting) == StateWriting)
            _owner.AbortPendingSends();
    }
}

internal readonly struct TcpSendItem
{
    /// <summary>池化缓冲区（含头部预留区 + 消息体）。</summary>
    public readonly byte[] Buffer;
    /// <summary>消息体长度（不含头部）。</summary>
    public readonly int BodyLength;
    /// <summary>帧头 MessageId（业务消息为 0，握手为特殊值）。</summary>
    public readonly ushort MessageId;
    /// <summary>帧头标志位。</summary>
    public readonly ushort Flags;
    /// <summary>发送期限（Stopwatch 时间戳）；0 表示无期限。</summary>
    public readonly long Deadline;
    private readonly OwnedBuffer _owner;
    private readonly SemaphoreSlim _slots;
    private readonly TcpSendSignal _signal;

    public Task<bool> Completion => _signal.Task;

    public TcpSendItem(
        OwnedBuffer owner,
        int bodyLength,
        SemaphoreSlim slots,
        TcpSendSignal signal,
        ushort messageId = 0,
        ushort flags = FrameHeader.FlagNone,
        long deadline = 0)
    {
        Buffer = owner.Array;
        BodyLength = bodyLength;
        MessageId = messageId;
        Flags = flags;
        Deadline = deadline;
        _owner = owner;
        _slots = slots;
        _signal = signal;
    }

    /// <summary>发送循环写出前占用：返回 false 表示本帧已被调用方取消且写出未开始，应跳过。</summary>
    public bool TryBeginWrite() => _signal.TryBeginWrite();

    /// <summary>
    /// 归还缓冲区到池
    /// </summary>
    public void ReturnBuffer()
    {
        bool released;
        try { released = _owner.TryDispose(); }
        catch
        {
            // Only the first disposal can reach the underlying pool and throw.
            _slots.Release();
            throw;
        }
        if (released) _slots.Release();
    }

    public void Complete(bool sent) => _signal.Complete(sent);
}

/// <summary>
/// TCP传输基类，提供TCP连接的基础功能
/// 使用发送队列替代发送锁，支持高并发发送
/// </summary>
public abstract class TcpTransport : ITransport
{
    protected readonly TcpTransportOptions _options;
    protected readonly ILogger _logger;
    protected readonly byte[] _receiveBuffer;
    protected readonly LargePacketHandler _packetHandler;
    protected readonly byte[] _headerBuffer; // 可重用的头部缓冲区（仅发送任务使用）

    // 发送队列（替代 _sendLock）
    private readonly Channel<TcpSendItem> _sendQueue;
    private readonly ArrayPool<byte> _sendBufferPool;
    private readonly SemaphoreSlim _sendSlots;
    private int _sendWaiters;
    internal BufferBudget SendMemoryBudget { get; private set; }
    internal BufferBudget ReceiveMemoryBudget { get; private set; }
    internal int MaxSendPacketSize => _options.MaxSendPacketSize ?? _options.MaxPacketSize;
    private Task? _sendTask;
    private int _sendAborted;
    private int _sendAbortNotified;
    // 发送期限由时间戳表达：无竞争的发送不建 CTS/定时器，写入超时由发送循环持有的唯一定时器实施。
    private CancellationTokenSource? _writeTimeout;
    // 加密帧的序号在编码时分配、对端严格按序号校验：并发发送者的「编码 → 入队」必须是同一原子段，
    // 否则后编码的帧先入队会被对端判为乱序而断开整条连接。只在加密会话上使用，入队后立即释放。
    // 与 _sendSlots 一样不 Dispose：不触碰 AvailableWaitHandle 就没有 OS 句柄，也不与正在 Release 的持有者竞态。
    private readonly SemaphoreSlim _encodeOrder = new(1, 1);
    private readonly IRuntimeQueueMetricsRegistration _sendQueueMetrics;

    protected Socket? _socket;
    protected NetworkStream? _stream;
    protected ConnectionState _state;
    protected CancellationTokenSource _cts;
    protected Task? _receiveTask;
    protected readonly object _stateLock = new object();
    protected long _totalBytesSent;
    protected long _totalBytesReceived;
    protected bool _disposed;
    protected bool _handshakeCompleted;
    private TransportWireOffer _wireOffer;
    private TransportWireSession? _wireSession;

    public abstract string Id { get; }
    public TransportType Type => TransportType.TCP;
    public bool IsConnected => _state == ConnectionState.Connected && _socket?.Connected == true;
    public ConnectionState State => _state;

    public EndPoint LocalEndPoint => _socket?.LocalEndPoint!;
    public EndPoint RemoteEndPoint => _socket?.RemoteEndPoint!;

    public long TotalBytesSent => Interlocked.Read(ref _totalBytesSent);
    public long TotalBytesReceived => Interlocked.Read(ref _totalBytesReceived);

    public event EventHandler<TransportStateEventArgs>? StateChanged;
    public event EventHandler<TransportDataEventArgs>? DataReceived;
    internal OwnedTransportDataHandler? OwnedDataReceived { get; set; }
    internal Action? ReceiveActivity { get; set; }

    protected TcpTransport()
        : this(null, null, ArrayPool<byte>.Shared)
    {
    }

    protected TcpTransport(TcpTransportOptions? options)
        : this(options, null, ArrayPool<byte>.Shared)
    {
    }

    protected TcpTransport(TcpTransportOptions? options, ILogger? logger)
        : this(options, logger, ArrayPool<byte>.Shared)
    {
    }

    protected TcpTransport(
        TcpTransportOptions? options,
        ILogger? logger,
        ArrayPool<byte> sendBufferPool)
    {
        _options = options ?? new TcpTransportOptions();
        if (_options.SendTimeout <= TimeSpan.Zero || _options.SendTimeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(options), "TCP SendTimeout must be positive and at most Int32.MaxValue milliseconds.");
        TransportWireNegotiator.ValidateOptions(_options);
        _logger = logger ?? NullLogger.Instance;
        _sendBufferPool = sendBufferPool ?? throw new ArgumentNullException(nameof(sendBufferPool));
        _receiveBuffer = new byte[_options.ReceiveBufferSize ?? _options.RecvBufferSize];
        SendMemoryBudget = new BufferBudget(_options.MaxBufferedSendBytes);
        ReceiveMemoryBudget = new BufferBudget(_options.MaxBufferedReceiveBytes);
        _sendSlots = new SemaphoreSlim(checked(_options.SendQueueCapacity + 1));
        _headerBuffer = new byte[FrameHeader.Size + ChunkHeader.Size]; // 预分配可重用缓冲区（仅发送任务使用）
        _packetHandler = new LargePacketHandler(
            bufferPool: null,
            maxConcurrentPackets: 64,
            maxPacketSize: _options.MaxPacketSize);
        _cts = new CancellationTokenSource();

        // 初始化发送队列
        _sendQueue = Channel.CreateBounded<TcpSendItem>(new BoundedChannelOptions(_options.SendQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,   // 单线程发送
            SingleWriter = false,  // 多线程入队
            AllowSynchronousContinuations = false
        });
        _sendQueueMetrics = RuntimeQueueMetrics.Register(
            "transport.tcp.send",
            $"{GetType().Name}:{Guid.NewGuid():N}",
            _options.SendQueueCapacity,
            () => _sendQueue.Reader.Count);
    }

    internal void ConfigureMemoryBudgets(BufferBudget send, BufferBudget receive)
    {
        SendMemoryBudget = send;
        ReceiveMemoryBudget = receive;
    }

    /// <summary>
    /// 启动发送任务（子类在连接建立后调用）
    /// </summary>
    protected void StartSendTask()
    {
        if (_sendTask is { IsCompleted: false })
        {
            return;
        }

        _sendTask = Task.Run(SendLoopAsync);
    }

    /// <summary>
    /// 发送数据 - 使用有界发送队列实现并发背压，并等待底层写入完成
    /// </summary>
    public virtual Task<bool> SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        => SendCoreAsync(data, null, MaxSendPacketSize, cancellationToken);

    // timeout：调用方自己的发送期限；与 SendTimeout 取较小值后作为本帧的期限，调用方无需再包一层 CTS。
    internal Task<bool> SendSerializedAsync(Action<BoundedBufferWriter> serialize, int maxPacketSize,
        CancellationToken cancellationToken = default, TimeSpan? timeout = null)
        => SendCoreAsync(default, serialize, Math.Min(maxPacketSize, MaxSendPacketSize), cancellationToken, timeout);

    private async Task<bool> SendCoreAsync(ReadOnlyMemory<byte> data, Action<BoundedBufferWriter>? serialize,
        int maximumSize, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        if (cancellationToken.IsCancellationRequested || !IsConnected || _stream == null)
        {
            return false;
        }

        var limit = timeout is { } own && own < _options.SendTimeout ? own : _options.SendTimeout;
        var deadline = Stopwatch.GetTimestamp() + (long)(limit.TotalSeconds * Stopwatch.Frequency);

        // 单包最大尺寸上限校验：拒绝超大消息，避免接收端因超限而断开连接
        if (maximumSize <= 0 || (serialize == null && (data.Length <= 0 || data.Length > maximumSize)))
        {
            _logger.LogError(
                "发送数据长度非法: {Length} 字节 (允许范围 1..{Max})，已拒绝发送",
                data.Length, _options.MaxSendPacketSize ?? _options.MaxPacketSize);
            return false;
        }

        // Direct writes are retained for the pre-sender path; handshake frames use their
        // separate protocol writer and are not constrained by a small business limit.
        if (_sendTask == null && serialize == null)
            return await SendDirectAsync(data, cancellationToken, limit);

        OwnedBuffer? buffer = null;
        BoundedBufferWriter? serialized = null;
        // 只有需要等待（准入或入队）时才把期限落到定时器上；无竞争路径没有 CTS。
        CancellationTokenSource? waitCancellation = null;
        var acquiredSlot = false;
        var transferred = false;
        var orderHeld = false;
        try
        {
            acquiredSlot = _sendSlots.Wait(0);
            if (!acquiredSlot)
            {
                // Admission precedes transforms and frame rental. Also bound lightweight
                // waiters, rather than moving an unbounded queue into SemaphoreSlim.
                if (Interlocked.Increment(ref _sendWaiters) > _options.SendQueueCapacity)
                {
                    Interlocked.Decrement(ref _sendWaiters);
                    return false;
                }
                try
                {
                    // User MemoryPack formatters retain the caller's context even when
                    // serialization has to wait for bounded send admission.
                    await _sendSlots.WaitAsync(WaitToken(ref waitCancellation, cancellationToken, deadline))
                        .ConfigureAwait(serialize != null);
                    acquiredSlot = true;
                }
                finally { Interlocked.Decrement(ref _sendWaiters); }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (serialize != null)
            {
                var scratchLimit = (int)Math.Min(int.MaxValue - FrameHeader.Size, 3L * maximumSize + 256);
                serialized = new BoundedBufferWriter(maximumSize, SendMemoryBudget, scratchLimit,
                    prefixLength: FrameHeader.Size, pool: _sendBufferPool);
                serialize(serialized);
                data = serialized.WrittenMemory;
                if (data.IsEmpty) return false;
                cancellationToken.ThrowIfCancellationRequested();
                // Normally the handshake has already started the single sender. Preserve
                // the pre-sender behavior for internal callers without starting a second writer.
                if (_sendTask == null)
                    return await SendDirectAsync(data, cancellationToken, limit).ConfigureAwait(false);
            }
            // 统一以单帧发送：传输层不再做应用层分片。
            // 租用「头部预留区 + 消息体」缓冲，消息体拷贝至头部之后，
            // 由单线程发送任务写入帧头并一次性写出（header+body 合并）。
            var session = _wireSession;
            var transformed = session?.HasTransforms == true;
            // 序列化已在上面完成；加密会话从编码到入队持有顺序段，写出仍由队列流水。
            if (transformed && session!.RequiresEncryption)
            {
                if (!_encodeOrder.Wait(0))
                    await _encodeOrder.WaitAsync(WaitToken(ref waitCancellation, cancellationToken, deadline)).ConfigureAwait(false);
                orderHeld = true;
            }
            // 取消检查必须早于 Encode：加密帧一旦编码即占用序号，此后再丢弃会在对端造成序号空洞。
            // 因此「编码 → 入队」原子段之前是最后一次可无代价放弃的点。
            cancellationToken.ThrowIfCancellationRequested();
            using var wirePayload = transformed
                ? session!.Encode(data.Span, SendMemoryBudget)
                : default;
            var bodyLength = transformed ? wirePayload.Data.Length : data.Length;
            if (serialized != null && !transformed)
                buffer = serialized.DetachBuffer();
            else
            {
                buffer = OwnedBuffer.Rent(checked(FrameHeader.Size + bodyLength), SendMemoryBudget, _sendBufferPool);
                if (transformed)
                    wirePayload.Data.CopyTo(buffer.Array, FrameHeader.Size);
                else
                    data.Span.CopyTo(buffer.Array.AsSpan(FrameHeader.Size));
            }
            serialized?.Dispose();
            serialized = null;
            var frameFlags = transformed ? ToFrameFlags(wirePayload.Flags) : FrameHeader.FlagNone;
            wirePayload.Dispose();
            // 明文帧在写出开始前可被取消跳过；已 Encode 的变换帧（加密/压缩）视作承诺写出，不注册跳过回调。
            var skippable = !transformed;
            var signal = new TcpSendSignal(this);
            var item = new TcpSendItem(buffer, bodyLength, _sendSlots, signal, flags: frameFlags,
                deadline: deadline);

            // 尝试同步入队（避免异步开销）
            if (_sendQueue.Writer.TryWrite(item))
            {
                buffer = null;
                transferred = true;
                _sendQueueMetrics.Observe();
            }
            else
            {
                // 队列满时异步等待。只有成功入队后才转移缓冲区所有权。
                _sendQueueMetrics.Observe();
                var waitStart = Stopwatch.GetTimestamp();
                await _sendQueue.Writer.WriteAsync(item, WaitToken(ref waitCancellation, cancellationToken, deadline)).ConfigureAwait(false);
                _sendQueueMetrics.RecordEnqueueWait(TimeSpan.FromSeconds(
                    (double)(Stopwatch.GetTimestamp() - waitStart) / Stopwatch.Frequency));
                buffer = null;
                transferred = true;
            }
            if (orderHeld)
            {
                orderHeld = false;
                _encodeOrder.Release();
            }

            // true 表示底层 NetworkStream 写入已完成，而不只是进入发送队列。
            // 调用方取消只作用于本帧：写出未开始则跳过（连接保持），写出已开始才退役连接，
            // 由 TcpSendSignal 的 CAS 状态机裁决（见 OnCallerCancelled / TryBeginWrite）。
            // 变换帧不注册回调——一旦入队即承诺写出，取消仅影响本调用的返回值。
            // 期限本身由发送循环按帧实施（见 SendFrameInternalAsync），这里不再需要定时器。
            // Register 而非 UnsafeRegister：netstandard2.1（Unity）目标没有后者，回调不依赖执行上下文。
            using var abort = cancellationToken.CanBeCanceled && skippable
                ? cancellationToken.Register(static state => ((TcpSendSignal)state!).OnCallerCancelled(), signal)
                : default;
            return await item.Completion.ConfigureAwait(false) && !cancellationToken.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (BufferBudgetExceededException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "发送数据入队失败");
            return false;
        }
        finally
        {
            try
            {
                try { serialized?.Dispose(); }
                finally { buffer?.Dispose(); }
            }
            catch (Exception ex) { LogBufferCleanupFailure(ex); }
            finally
            {
                if (orderHeld) _encodeOrder.Release();
                if (acquiredSlot && !transferred) _sendSlots.Release();
            }
            waitCancellation?.Dispose();
            if (Volatile.Read(ref _sendAborted) != 0 && Interlocked.Exchange(ref _sendAbortNotified, 1) == 0)
                ChangeState(ConnectionState.Disconnected, "TCP send was cancelled or failed");
        }
    }

    /// <summary>等待准入或入队的令牌：调用方取消、连接关闭或期限到达之一即取消；按需创建一次。</summary>
    private CancellationToken WaitToken(ref CancellationTokenSource? waitCancellation,
        CancellationToken cancellationToken, long deadline)
    {
        if (waitCancellation is null)
        {
            waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            waitCancellation.CancelAfter(RemainingUntil(deadline));
        }
        return waitCancellation.Token;
    }

    private static TimeSpan RemainingUntil(long deadline)
    {
        var remaining = deadline - Stopwatch.GetTimestamp();
        return remaining <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(remaining / (double)Stopwatch.Frequency);
    }

    internal void AbortPendingSends()
    {
        if (Interlocked.Exchange(ref _sendAborted, 1) != 0) return;
        _sendQueue.Writer.TryComplete();
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
        finally
        {
            // Socket close also interrupts platform writes that have not observed cancellation.
            _socket?.Dispose();
        }
    }

    /// <summary>
    /// 直接发送（握手阶段使用，发送任务启动前）
    /// </summary>
    private async Task<bool> SendDirectAsync(ReadOnlyMemory<byte> data, CancellationToken callerToken, TimeSpan limit)
    {
        if (callerToken.IsCancellationRequested || _stream == null) return false;
        // 握手阶段没有发送循环，期限由本次调用自己的定时器实施。
        using var sendCancellation = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _cts.Token);
        sendCancellation.CancelAfter(limit);
        var cancellationToken = sendCancellation.Token;
        using var abort = cancellationToken.Register(AbortPendingSends);

        try
        {
            if (_wireSession?.HasTransforms != true)
            {
                var plainHeader = new FrameHeader(data.Length, 0, FrameHeader.FlagNone);
                var plainSuccess = await AsyncSpanHelper.SendSmallPacketAsync(
                    _stream, _headerBuffer, data, plainHeader, cancellationToken);
                plainSuccess &= !cancellationToken.IsCancellationRequested;
                if (plainSuccess)
                    Interlocked.Add(ref _totalBytesSent, FrameHeader.Size + data.Length);
                else
                {
                    AbortPendingSends();
                    ChangeState(ConnectionState.Disconnected, "TCP direct send failed");
                }
                return plainSuccess;
            }

            using var wirePayload = _wireSession.Encode(data.Span, SendMemoryBudget);
            var header = new FrameHeader(wirePayload.Data.Length, 0, ToFrameFlags(wirePayload.Flags));
            var success = await AsyncSpanHelper.SendSmallPacketAsync(
                _stream, _headerBuffer, wirePayload.Data, header, cancellationToken);
            success &= !cancellationToken.IsCancellationRequested;

            if (success)
            {
                Interlocked.Add(ref _totalBytesSent, FrameHeader.Size + wirePayload.Data.Length);
            }
            else
            {
                AbortPendingSends();
                ChangeState(ConnectionState.Disconnected, "TCP direct send failed");
            }
            return success;
        }
        catch (BufferBudgetExceededException)
        {
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _cts.IsCancellationRequested)
        {
            AbortPendingSends();
            ChangeState(ConnectionState.Disconnected, "TCP direct send was cancelled");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "直接发送数据失败");
            AbortPendingSends();
            ChangeState(ConnectionState.Disconnected, "TCP direct send failed", ex);
            return false;
        }
    }

    /// <summary>
    /// 发送循环 - 单线程顺序发送（保证 TCP 字节流顺序）
    /// </summary>
    private async Task SendLoopAsync()
    {
        _logger.LogDebug("发送任务启动");

        try
        {
            while (!_cts.Token.IsCancellationRequested)
            {
                TcpSendItem item;
                try
                {
                    item = await _sendQueue.Reader.ReadAsync(_cts.Token).ConfigureAwait(false);
                    _sendQueueMetrics.Observe();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ChannelClosedException)
                {
                    break;
                }

                // Coalesce only frames already waiting; never delay a lone frame to fill a batch.
                if (item.BodyLength <= 8192 - 2 * FrameHeader.Size &&
                    _sendQueue.Reader.TryPeek(out var next) &&
                    next.BodyLength <= 8192 - 2 * FrameHeader.Size - item.BodyLength &&
                    _sendQueue.Reader.TryRead(out next))
                {
                    _sendQueueMetrics.Observe();
                    await SendCoalescedFramesAsync(item, next).ConfigureAwait(false);
                    continue;
                }

                var sent = false;
                try
                {
                    sent = await SendFrameInternalAsync(item).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "发送数据失败");
                }
                finally
                {
                    // 归还缓冲区
                    CompleteSendItem(item, sent);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "发送循环异常退出");
        }
        finally
        {
            while (_sendQueue.Reader.TryRead(out var pendingItem))
            {
                CompleteSendItem(pendingItem, false);
            }
        }

        _logger.LogDebug("发送任务停止");
    }

    private void CompleteSendItem(TcpSendItem item, bool sent)
    {
        try { item.ReturnBuffer(); }
        catch (Exception ex) { LogBufferCleanupFailure(ex); }
        finally { item.Complete(sent); }
    }

    private async Task SendCoalescedFramesAsync(TcpSendItem first, TcpSendItem second)
    {
        OwnedBuffer? batch = null;
        var firstOwned = true;
        var firstSent = false;
        var secondSent = false;
        try
        {
            var length = 2L * FrameHeader.Size + first.BodyLength + second.BodyLength;
            // Dispose can drain the channel concurrently after its bounded join. Recheck the
            // actual second frame, and fall back if either its size or the memory budget disallows a batch.
            if (length <= 8192)
            {
                try { batch = OwnedBuffer.Rent((int)length, SendMemoryBudget, _sendBufferPool); }
                catch (BufferBudgetExceededException) { }
                catch (Exception ex)
                {
                    // Optional coalescing must not fail accepted frames when a custom pool throws.
                    try { _logger.LogWarning(ex, "TCP 合并缓冲不可用，改为逐帧发送"); }
                    catch { }
                }
            }
            if (batch == null)
            {
                firstSent = await SendFrameInternalAsync(first).ConfigureAwait(false);
                firstOwned = false;
                CompleteSendItem(first, firstSent);
                if (!_cts.IsCancellationRequested)
                    secondSent = await SendFrameInternalAsync(second).ConfigureAwait(false);
                return;
            }

            CheckSendDeadline(first.Deadline);
            CheckSendDeadline(second.Deadline);
            var writeFirst = first.TryBeginWrite();
            var writeSecond = second.TryBeginWrite();
            var count = 0;
            if (writeFirst) count = AppendSendFrame(first, batch.Array, count);
            if (writeSecond) count = AppendSendFrame(second, batch.Array, count);
            if (count == 0) return;
            var deadline = !writeFirst ? second.Deadline : !writeSecond ? first.Deadline :
                first.Deadline == 0 ? second.Deadline : second.Deadline == 0 ? first.Deadline :
                Math.Min(first.Deadline, second.Deadline);
            await WriteQueuedBufferAsync(batch.Memory.Slice(0, count), deadline).ConfigureAwait(false);
            firstSent = writeFirst;
            secondSent = writeSecond;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "发送帧数据失败");
            AbortPendingSends();
        }
        finally
        {
            try { batch?.Dispose(); }
            catch (Exception ex) { LogBufferCleanupFailure(ex); }
            if (firstOwned) CompleteSendItem(first, firstSent);
            CompleteSendItem(second, secondSent);
        }
    }

    private static int AppendSendFrame(TcpSendItem item, byte[] target, int offset)
    {
        AsyncSpanHelper.WriteFrameHeaderSync(target.AsSpan(offset, FrameHeader.Size),
            new FrameHeader(item.BodyLength, item.MessageId, item.Flags));
        item.Buffer.AsSpan(FrameHeader.Size, item.BodyLength).CopyTo(target.AsSpan(offset + FrameHeader.Size));
        return offset + FrameHeader.Size + item.BodyLength;
    }

    private static void CheckSendDeadline(long deadline)
    {
        if (deadline != 0 && RemainingUntil(deadline) == TimeSpan.Zero)
            throw new TimeoutException("TCP 发送在写入前已超过 SendTimeout。");
    }

    private async Task WriteQueuedBufferAsync(ReadOnlyMemory<byte> buffer, long deadline)
    {
        var writeTimeout = _writeTimeout ??= CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var write = _stream!.WriteAsync(buffer, writeTimeout.Token);
        if (write.IsCompleted)
            await write.ConfigureAwait(false);
        else
        {
            writeTimeout.CancelAfter(deadline == 0 ? Timeout.InfiniteTimeSpan : RemainingUntil(deadline));
            await write.ConfigureAwait(false);
            writeTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        Interlocked.Add(ref _totalBytesSent, buffer.Length);
    }

    private void LogBufferCleanupFailure(Exception exception)
    {
        try { _logger.LogError(exception, "TCP 发送缓冲归还失败"); }
        catch { }
    }

    /// <summary>
    /// 内部发送单帧（由发送任务调用，无锁）。
    /// 缓冲区已按「头部预留区 + 消息体」布局，此处写入帧头后一次性写出整帧。
    /// </summary>
    private async Task<bool> SendFrameInternalAsync(TcpSendItem item)
    {
        if (_stream == null) return false;

        try
        {
            // 期限按入队顺序实施：排队中已过期的帧按写入超时退役整条连接
            // （帧可能已部分写出，连接级语义与之前的按帧定时器一致）。
            CheckSendDeadline(item.Deadline);
            // 调用方在本帧写出前取消：占用失败即跳过本帧（由 CompleteSendItem 以 false 收尾），不退役连接——
            // 一条节点连接复用多个 RPC，单次超时不应拖垮其余在途帧。占用成功后进入写出阶段，
            // 此后调用方取消只经连接级退役处理（见 TcpSendSignal.OnCallerCancelled）。
            if (!item.TryBeginWrite())
                return false;

            var header = new FrameHeader(item.BodyLength, item.MessageId, item.Flags);

            // 将帧头写入缓冲区头部预留区（同步、无分配）
            AsyncSpanHelper.WriteFrameHeaderSync(
                item.Buffer.AsSpan(0, FrameHeader.Size), header);

            var totalLength = FrameHeader.Size + item.BodyLength;

            // 一次性写出整帧（header+body 合并，减少 TCP 分段；不再逐包 Flush）。
            // 同步完成的写入无需启动定时器；真正挂起时才按本帧剩余期限计时。
            await WriteQueuedBufferAsync(new ReadOnlyMemory<byte>(item.Buffer, 0, totalLength), item.Deadline)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "发送帧数据失败");
            AbortPendingSends();
            return false;
        }
    }

    /// <summary>
    /// 接收循环 - 使用优化的分片处理器
    /// </summary>
    protected async Task ReceiveLoopAsync()
    {
        try
        {
            var headerBuffer = new byte[FrameHeader.Size];
            using var bodyCancellation = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);

            while (!_cts.IsCancellationRequested && IsConnected)
            {
                // 读取消息头
                var headerRead = await _stream!.ReadAsync(headerBuffer.AsMemory(), _cts.Token).ConfigureAwait(false);
                if (headerRead == 0 || headerRead < FrameHeader.Size &&
                    !await ReadExactBytesAsync(headerBuffer, headerRead, FrameHeader.Size - headerRead))
                {
                    break;
                }

                var header = AsyncSpanHelper.ReadFrameHeaderSync(headerBuffer.AsSpan());

                // 验证魔数
                if (!header.IsValid)
                {
                    var remoteEndpoint = _socket?.RemoteEndPoint?.ToString() ?? "Unknown";
                    _logger.LogWarning(
                        "收到无效的协议魔数: 0x{Magic:X4} (期望: 0x{Expected:X4}) 来自 {RemoteEndpoint}，可能是协议不匹配或探针连接，断开连接",
                        header.Magic, ProtocolConstants.ProtocolMagic, remoteEndpoint);
                    break;  // 断开连接
                }

                // 验证长度：以单包最大尺寸上限为界，允许大消息以单帧收发
                var maxWirePacketSize = header.IsHandshake
                    ? _options.MaxPacketSize
                    : (_wireSession?.HasTransforms == true
                        ? (long)(_options.MaxReceivePacketSize ?? _options.MaxPacketSize) + TransportWireSession.MaxEnvelopeOverhead
                        : _options.MaxReceivePacketSize ?? _options.MaxPacketSize);
                if (header.Length <= 0 || header.Length > maxWirePacketSize)
                {
                    var remoteEndpoint = _socket?.RemoteEndPoint?.ToString() ?? "Unknown";
                    _logger.LogWarning(
                        "收到无效的消息长度: {Length} (允许上限 {Max}) 来自 {RemoteEndpoint}，断开连接",
                        header.Length, maxWirePacketSize, remoteEndpoint);
                    break;  // 断开连接
                }

                // 发送端已统一使用单帧协议，不再生成 legacy chunk 帧。继续解析该格式会让
                // 未受信任的 TotalChunks/ChunkSize 进入分片状态分配，因此默认 fail closed。
                if (header.IsChunked)
                {
                    var remoteEndpoint = _socket?.RemoteEndPoint?.ToString() ?? "Unknown";
                    _logger.LogWarning(
                        "收到已停用的 TCP 分片帧，拒绝连接: Length={Length}, RemoteEndpoint={RemoteEndpoint}",
                        header.Length,
                        remoteEndpoint);
                    break;
                }

                var ownedReceiver = header.IsHandshake ? null : OwnedDataReceived;
                OwnedBuffer? receiveOwner = null;
                IMemoryOwner<byte>? deliveredOwner = null;
                var bodyTimerStarted = false;
                // Legacy events own GC memory. The internal path instead keeps its capacity
                // reservation with the owner through asynchronous dispatch/typed decoding.
                if (ownedReceiver == null && !ReceiveMemoryBudget.TryReserve(header.Length)) break;
                try
                {
                    if (ownedReceiver != null)
                        receiveOwner = OwnedBuffer.Rent(header.Length, ReceiveMemoryBudget, ArrayPool<byte>.Shared);
                    var bodyDeadline = Stopwatch.GetTimestamp() +
                        (long)(_options.ReceiveBodyTimeout.TotalSeconds * Stopwatch.Frequency);
                    // 读取消息内容
                    // 变换连接复用原块；明文事件继续独立拥有交付的数据。
                    var messageBuffer = receiveOwner?.Array ?? (_wireSession?.HasTransforms == true && header.Length <= _receiveBuffer.Length
                        ? _receiveBuffer : new byte[header.Length]);
                    var ownsMessageBuffer = !ReferenceEquals(messageBuffer, _receiveBuffer);

                    // 完整帧通常已在 socket 中；仅异步等待或分片接收才需要启动期限计时器。
                    var bodyRead = _stream!.ReadAsync(messageBuffer.AsMemory(0, header.Length), bodyCancellation.Token);
                    if (!bodyRead.IsCompleted)
                    {
                        bodyCancellation.CancelAfter(RemainingUntil(bodyDeadline));
                        bodyTimerStarted = true;
                    }
                    var received = await bodyRead.ConfigureAwait(false);
                    if (received == 0) break;
                    if (received < header.Length)
                    {
                        if (!bodyTimerStarted)
                        {
                            bodyCancellation.CancelAfter(RemainingUntil(bodyDeadline));
                            bodyTimerStarted = true;
                        }
                        if (!await ReadExactBytesAsync(messageBuffer, received, header.Length - received, bodyCancellation.Token))
                            break;
                    }
                    if (bodyTimerStarted)
                    {
                        bodyCancellation.CancelAfter(Timeout.InfiniteTimeSpan);
                        bodyTimerStarted = false;
                    }

                    Interlocked.Add(ref _totalBytesReceived, FrameHeader.Size + header.Length);

                    // 检查是否为握手消息
                    if (header.IsHandshake)
                    {
                        if (header.IsCompressed || header.IsEncrypted)
                        {
                            _logger.LogWarning("握手帧不得压缩或加密，断开连接");
                            break;
                        }
                        await HandleHandshakeMessageAsync(header, new ReadOnlyMemory<byte>(messageBuffer, 0, header.Length));
                        continue;
                    }

                    // 如果握手未完成，拒绝处理业务消息
                    if (!_handshakeCompleted)
                    {
                        _logger.LogWarning("收到业务消息但握手未完成，断开连接");
                        break;
                    }

                    const ushort allowedBusinessFlags =
                        FrameHeader.FlagCompressed | FrameHeader.FlagEncrypted | FrameHeader.FlagLargePacket;
                    if ((header.Flags & ~allowedBusinessFlags) != 0)
                    {
                        _logger.LogWarning("收到未知 TCP 业务帧标志: 0x{Flags:X4}", header.Flags);
                        break;
                    }

                    byte[]? decoded = null;
                    var decodedLength = header.Length;
                    try
                    {
                        if (_wireSession?.HasTransforms == true)
                        {
                            if (ownedReceiver != null)
                                deliveredOwner = _wireSession.DecodeOwned(
                                    new ReadOnlySpan<byte>(messageBuffer, 0, header.Length),
                                    ToWireFlags(header), out decodedLength, ReceiveMemoryBudget, ArrayPool<byte>.Shared);
                            else
                                decoded = _wireSession.Decode(
                                    new ReadOnlySpan<byte>(messageBuffer, 0, header.Length),
                                    ToWireFlags(header), ReceiveMemoryBudget);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
                    {
                        _logger.LogWarning(ex, "TCP wire 帧验证失败，断开连接");
                        break;
                    }

                    if (_wireSession?.HasTransforms != true && (header.IsCompressed || header.IsEncrypted))
                    {
                        _logger.LogWarning("未协商 wire 变换却收到变换帧，断开连接");
                        break;
                    }

                    ReceiveActivity?.Invoke();
                    if (ownedReceiver != null)
                    {
                        if (deliveredOwner == null)
                        {
                            deliveredOwner = receiveOwner;
                            receiveOwner = null;
                        }
                        else
                        {
                            receiveOwner?.Dispose();
                            receiveOwner = null;
                        }
                        var data = deliveredOwner!.Memory.Slice(0, decodedLength);
                        var handler = DataReceived;
                        // Snapshot BEFORE handing off: the internal consumer may release
                        // the buffer synchronously and another connection may rent it.
                        var snapshot = handler == null ? null : new TransportDataEventArgs(data);
                        ownedReceiver(data, ref deliveredOwner);
                        if (snapshot != null) handler!(this, snapshot);
                    }
                    else
                    {
                        var eventArgs = decoded != null
                            ? new TransportDataEventArgs(decoded, decoded.Length)
                            : ownsMessageBuffer
                                ? new TransportDataEventArgs(messageBuffer, header.Length)
                                : new TransportDataEventArgs(new ReadOnlyMemory<byte>(messageBuffer, 0, header.Length));
                        DataReceived?.Invoke(this, eventArgs);
                    }
                }
                finally
                {
                    if (bodyTimerStarted) bodyCancellation.CancelAfter(Timeout.InfiniteTimeSpan);
                    try { deliveredOwner?.Dispose(); }
                    finally
                    {
                        receiveOwner?.Dispose();
                        if (ownedReceiver == null) ReceiveMemoryBudget.Release(header.Length);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception ex) when (ex is SocketException || ex is IOException)
        {
            if (!_cts.IsCancellationRequested)
            {
                ChangeState(ConnectionState.Disconnected, $"连接断开: {ex.Message}", ex);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "接收循环异常");
            ChangeState(ConnectionState.Disconnected, $"接收异常: {ex.Message}", ex);
        }
        finally
        {
            // EOF、非法帧长度/魔数等分支会正常 break；它们同样表示该字节流不能继续复用。
            // 必须发布断线状态，让服务端移除 channel、节点客户端失败所有 pending 请求。
            if (!_cts.IsCancellationRequested)
            {
                _socket?.Dispose();
                if (_state == ConnectionState.Connected)
                    ChangeState(ConnectionState.Disconnected, "TCP 接收循环已结束。");
            }
        }
    }

    /// <summary>
    /// 处理分片消息 - 使用优化的处理器
    /// </summary>
    private Task ProcessChunkedMessageAsync(FrameHeader header, ReadOnlyMemory<byte> data)
    {
        try
        {
            if (data.Length < ChunkHeader.Size)
            {
                _logger.LogWarning("分片数据太小，无法包含块头");
                return Task.CompletedTask;
            }

            // 读取块头
            var chunkHeader = AsyncSpanHelper.ReadChunkHeaderSync(data.Span[..ChunkHeader.Size]);
            var chunkData = data[ChunkHeader.Size..];

            // 验证块大小
            if (chunkData.Length != chunkHeader.ChunkSize)
            {
                _logger.LogWarning("分块大小不匹配: 期望 {Expected}, 实际 {Actual}", chunkHeader.ChunkSize, chunkData.Length);
                return Task.CompletedTask;
            }

            // 使用优化的分片处理器
            if (_packetHandler.ProcessChunk(chunkHeader, chunkData.Span, out var completeData))
            {
                // 大包重组完成，触发数据接收事件
                DataReceived?.Invoke(this, new TransportDataEventArgs(completeData));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "处理分片消息异常");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 处理握手消息 - 由子类实现
    /// </summary>
    protected virtual Task HandleHandshakeMessageAsync(FrameHeader header, ReadOnlyMemory<byte> data)
    {
        // 默认实现：忽略握手消息（用于不需要握手的场景）
        _handshakeCompleted = true;
        return Task.CompletedTask;
    }

    /// <summary>
    /// 发送握手请求
    /// </summary>
    protected async Task<bool> SendHandshakeRequestAsync(string clientName, CancellationToken cancellationToken = default)
    {
        try
        {
            _wireOffer = TransportWireNegotiator.CreateClientOffer(_options);
            var handshake = new HandshakeMessage(
                ProtocolConstants.CurrentProtocolVersion,
                clientName,
                TransportWireNegotiator.SerializeOffer(_wireOffer));
            var handshakeData = handshake.ToBytes();

            var header = new FrameHeader(
                handshakeData.Length,
                ProtocolConstants.HandshakeMessageId,
                ProtocolConstants.HandshakeRequestFlag);

            await SendMessageAsync(header, handshakeData, cancellationToken);
            _logger.LogDebug("已发送握手请求: ClientName={ClientName}, ProtocolVersion={Version}",
                clientName, ProtocolConstants.CurrentProtocolVersion);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "发送握手请求失败");
            return false;
        }
    }

    /// <summary>
    /// 发送握手响应
    /// </summary>
    protected Task SendHandshakeResponseAsync(
        bool accepted,
        string? reason = null,
        CancellationToken cancellationToken = default)
        => SendHandshakeResponseWithExtensionsAsync(accepted, reason, "{}", cancellationToken);

    internal async Task SendHandshakeResponseWithExtensionsAsync(
        bool accepted,
        string? reason,
        string? extensions,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = HandshakeResponse.WithExtensions(
                accepted,
                ProtocolConstants.CurrentProtocolVersion,
                reason,
                extensions);
            var responseData = response.ToBytes();

            var header = new FrameHeader(
                responseData.Length,
                ProtocolConstants.HandshakeMessageId,
                ProtocolConstants.HandshakeResponseFlag);

            await SendMessageAsync(header, responseData, cancellationToken);
            _logger.LogDebug("已发送握手响应: Accepted={Accepted}, Reason={Reason}", accepted, reason ?? "N/A");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "发送握手响应失败");
        }
    }

    /// <summary>服务端验证客户端 wire v3 能力并创建会话。</summary>
    internal bool TryAcceptWireHandshake(string extensions, out string responseExtensions, out string? reason)
    {
        var accepted = TransportWireNegotiator.TryAcceptServerOffer(
            _options, extensions, out responseExtensions, out var session, out reason);
        if (accepted)
        {
            _wireSession?.Dispose();
            _wireSession = session;
        }
        return accepted;
    }

    /// <summary>客户端验证服务端选择，拒绝能力降级并创建会话。</summary>
    internal bool TryCompleteWireHandshake(string extensions, out string? reason)
    {
        var accepted = TransportWireNegotiator.TryCompleteClient(
            _options, _wireOffer, extensions, out var session, out reason);
        if (accepted)
        {
            _wireSession?.Dispose();
            _wireSession = session;
        }
        return accepted;
    }

    /// <summary>清除上一次连接固定的 wire 会话。</summary>
    internal void ResetWireHandshake()
    {
        _wireSession?.Dispose();
        _wireSession = null;
    }

    internal bool TryEncodeWirePayload(ReadOnlySpan<byte> data, out TransportWirePayload payload)
    {
        if (_wireSession?.HasTransforms == true)
        {
            payload = _wireSession.Encode(data, SendMemoryBudget);
            return true;
        }

        payload = default;
        return false;
    }

    internal static ushort ToFrameFlags(byte wireFlags)
    {
        ushort flags = FrameHeader.FlagNone;
        if ((wireFlags & TransportWireSession.CompressedFlag) != 0)
            flags |= FrameHeader.FlagCompressed;
        if ((wireFlags & TransportWireSession.EncryptedFlag) != 0)
            flags |= FrameHeader.FlagEncrypted;
        return flags;
    }

    private static byte ToWireFlags(FrameHeader header)
    {
        byte flags = 0;
        if (header.IsCompressed)
            flags |= TransportWireSession.CompressedFlag;
        if (header.IsEncrypted)
            flags |= TransportWireSession.EncryptedFlag;
        return flags;
    }

    /// <summary>
    /// 发送消息（带消息头）- 用于握手等控制消息
    /// 注意：在发送任务启动前，直接发送；启动后，入队发送
    /// </summary>
    private async Task SendMessageAsync(FrameHeader header, byte[] data, CancellationToken cancellationToken = default)
    {
        if (_stream == null)
            throw new InvalidOperationException("Stream is not available");

        // 如果发送任务尚未启动（握手阶段），直接发送
        if (_sendTask == null)
        {
            await SendMessageDirectAsync(header, data, cancellationToken);
            return;
        }

        // 发送任务已启动，通过队列发送，并等待底层写入完成。
        // 按「头部预留区 + 消息体」布局：消息体拷贝至头部之后，
        // 帧头（含 MessageId/Flags）由发送循环统一写入。
        OwnedBuffer? buffer = null;
        await _sendSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        var transferred = false;
        try
        {
            buffer = OwnedBuffer.Rent(checked(FrameHeader.Size + data.Length), SendMemoryBudget, _sendBufferPool);
            data.CopyTo(buffer.Array, FrameHeader.Size);

            var item = new TcpSendItem(
                buffer,
                data.Length,
                _sendSlots,
                new TcpSendSignal(this),
                header.MessageId,
                header.Flags);

            // 尝试同步入队
            if (!_sendQueue.Writer.TryWrite(item))
            {
                await _sendQueue.Writer.WriteAsync(item, cancellationToken).ConfigureAwait(false);
            }

            buffer = null;
            transferred = true;
            if (!await item.Completion.ConfigureAwait(false))
            {
                throw new IOException("TCP 控制帧写入失败。");
            }
        }
        finally
        {
            try { buffer?.Dispose(); }
            catch (Exception ex) { LogBufferCleanupFailure(ex); }
            finally { if (!transferred) _sendSlots.Release(); }
        }
    }

    /// <summary>
    /// 直接发送消息（握手阶段使用，发送任务启动前）
    /// </summary>
    private async Task SendMessageDirectAsync(FrameHeader header, byte[] data, CancellationToken cancellationToken)
    {
        // 发送消息头
        var headerBytes = new byte[FrameHeader.Size];
        AsyncSpanHelper.WriteFrameHeaderSync(headerBytes, header);
        await _stream!.WriteAsync(headerBytes, 0, FrameHeader.Size, cancellationToken);

        // 发送消息体
        await _stream.WriteAsync(data, 0, data.Length, cancellationToken);
        await _stream.FlushAsync(cancellationToken);

        Interlocked.Add(ref _totalBytesSent, FrameHeader.Size + data.Length);
    }

    /// <summary>
    /// 启动清理任务
    /// </summary>
    protected void StartCleanupTask()
    {
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(1), _cts.Token);
                    _packetHandler.CleanupExpiredPackets(TimeSpan.FromMinutes(5));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "清理过期包异常");
                }
            }
        }, _cts.Token);
    }

    /// <summary>
    /// 读取指定字节数
    /// </summary>
    protected Task<bool> ReadExactBytesAsync(byte[] buffer, int offset, int count)
        => ReadExactBytesAsync(buffer, offset, count, _cts.Token);

    private async Task<bool> ReadExactBytesAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        if (_stream == null)
        {
            return false;
        }

        var totalRead = 0;
        while (totalRead < count)
        {
            var read = await _stream.ReadAsync(buffer.AsMemory(offset + totalRead, count - totalRead), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                return false; // 连接关闭
            }

            totalRead += read;
        }

        return true;
    }


    /// <summary>
    /// 更改连接状态
    /// </summary>
    protected void ChangeState(ConnectionState newState, string? reason = null, Exception? exception = null)
    {
        var oldState = _state;
        if (oldState == newState)
            return;

        _state = newState;

        _logger.LogInformation("传输状态变更: {OldState} -> {NewState} ({Reason})", oldState, newState, reason ?? "未指定原因");

        StateChanged?.Invoke(this, new TransportStateEventArgs(this.Id, oldState, newState, reason, exception));
    }

    /// <summary>
    /// 释放资源
    /// </summary>
    public virtual void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        // 标记发送队列完成，停止发送任务
        _sendQueue.Writer.TryComplete();

        _cts.Cancel();

        try
        {
            // 等待发送任务完成
            if (_sendTask != null)
            {
                try
                {
                    _sendTask.Wait(TimeSpan.FromSeconds(5));
                }
                catch (AggregateException)
                {
                    // 忽略任务取消异常
                }
            }

            while (_sendQueue.Reader.TryRead(out var pendingItem))
            {
                CompleteSendItem(pendingItem, false);
            }

            _stream?.Dispose();
            _socket?.Dispose();
            _packetHandler?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "关闭资源异常");
        }

        _writeTimeout?.Dispose();
        _cts.Dispose();
        _wireSession?.Dispose();
        _sendQueueMetrics.Dispose();
    }
}
