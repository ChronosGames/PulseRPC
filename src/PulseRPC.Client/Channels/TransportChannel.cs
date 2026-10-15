using PulseRPC.Abstractions.Channels;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Channels;
using PulseRPC.Messaging;
using PulseRPC.Serialization;
using PulseRPC.Shared;
using PulseRPC.Client.Transport;
using PulseRPC.Diagnostics;

namespace PulseRPC.Client.Channels;

#pragma warning disable CS0618 // Internal compatibility channel consumes the legacy options DTO.

/// <summary>
/// 优化的传输通道 - 减少热路径内存分配
/// </summary>
internal class TransportChannel : TransportChannelBase, IHubAddressedClientChannel, IAsyncEventClientChannel
{
    private readonly IClientTransport _transport;
    private readonly TcpClientTransport? _ownedTcpTransport;
    private readonly ISerializerProvider _serializerProvider;
    private readonly TransportChannelOptions _options;
    private readonly object _syncRoot = new object();
    private readonly ILogger<TransportChannel> _logger;
    private readonly Channel<NetworkMessage> _messageQueue;
    private readonly Channel<NetworkMessage> _controlQueue;
    private readonly IRuntimeQueueMetricsRegistration _messageQueueMetrics;
    private readonly Task[] _messageProcessingTasks;
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();
    private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
    private readonly ConcurrentDictionary<Guid, Task> _cancelSendTasks = new();
    private DateTime _lastHeartbeatTime;
    private Task? _heartbeatTask;
    private bool _disposed;
    private bool _abortiveDisposeRequested;

    // ============================================================================
    // 零拷贝优化组件
    // ============================================================================

    // 三层响应管理器（替代 _pendingRequests）
    private readonly ResponseContextManager _responseManager;

    // 优化: 预分配的缓冲区和线程本地存储
    private static readonly ThreadLocal<byte[]> ThreadLocalTempBuffer =
        new(() => new byte[8192]);

    // 优化: 预分配的消息头池
    private readonly UnityCompatibleObjectPool<MessageHeader> _messageHeaderPool;
    private readonly UnityCompatibleObjectPool<ArrayBufferWriter<byte>> _bufferWriterPool;
    private const int MaxRetainedWriterCapacity = 64 * 1024;
    private const int MaxRetainedWriterBytes = 256 * 1024;

    // === TransportChannelBase 抽象成员实现 ===

    /// <inheritdoc />
    public override string ConnectionId => Descriptor.Id;

    /// <inheritdoc />
    public override bool IsConnected => _transport.IsConnected;

    /// <inheritdoc />
    public override EndPoint? RemoteEndPoint => _transport.RemoteEndPoint;

    /// <inheritdoc />
    public override EndPoint? LocalEndPoint => _transport.LocalEndPoint;

    /// <inheritdoc />
    public override DateTime ConnectedAt => Statistics.ConnectedAt ?? DateTime.UtcNow;

    /// <inheritdoc />
    public override DateTime LastActivityAt => Statistics.LastActiveAt;

    /// <inheritdoc />
    public override Task<bool> SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        return _transport.SendAsync(data, cancellationToken);
    }

    // === IClientChannel 实现（向后兼容）===

    public string Id => ConnectionId;

    // IClientChannel properties that integrate IConnection functionality
    public ConnectionDescriptor Descriptor { get; private set; }
    public ExtendedConnectionState State => _transport.State.ToExtended();
    public ConnectionStatistics Statistics { get; private set; }
    public Dictionary<string, string> Tags => Descriptor?.Tags ?? new Dictionary<string, string>();

    public event EventHandler<TransportStateEventArgs>? ConnectionStateChanged;

    // Backward compatibility - keep old event for existing code
    public event EventHandler<ConnectionStateChangedEventArgs>? LegacyConnectionStateChanged;

    public TransportChannel(
        IClientTransport transport,
        ISerializerProvider serializerProvider,
        TransportChannelOptions? options = null,
        ILogger<TransportChannel>? logger = null)
    {
        _transport = transport;
        // A derived transport may override SendAsync or publish its own receive events.
        _ownedTcpTransport = transport.GetType() == typeof(TcpClientTransport) ? (TcpClientTransport)transport : null;
        _serializerProvider = serializerProvider;
        _options = options ?? new TransportChannelOptions();
        _logger = logger ?? NullLogger<TransportChannel>.Instance;

        // Initialize IConnection integration properties
        Descriptor = new ConnectionDescriptor
        {
            Id = transport.Id,
            Name = transport.Id,
            Transport = transport.Type,
            Strategy = ConnectionStrategy.Session
        };
        Statistics = new ConnectionStatistics
        {
            ConnectionId = transport.Id,
            CreatedAt = DateTime.UtcNow
        };

        // 初始化对象池
        _messageHeaderPool = new UnityCompatibleObjectPool<MessageHeader>(() => new MessageHeader(), ResetMessageHeader, 32);
        _bufferWriterPool = new UnityCompatibleObjectPool<ArrayBufferWriter<byte>>(
            () => new ArrayBufferWriter<byte>(4096), ResetBufferWriter, 32,
            writer => writer.Capacity, MaxRetainedWriterCapacity, MaxRetainedWriterBytes);

        // 初始化零拷贝组件
        _responseManager = new ResponseContextManager(shardCount: 16, defaultTimeout: _options.DefaultTimeout);

        _messageQueue = Channel.CreateBounded<NetworkMessage>(new BoundedChannelOptions(_options.MessageQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait
        });
        _controlQueue = Channel.CreateBounded<NetworkMessage>(16);
        _messageQueueMetrics = RuntimeQueueMetrics.Register(
            "client.channel.receive",
            transport.Id,
            _options.MessageQueueCapacity,
            () => _messageQueue.Reader.Count);

        _messageProcessingTasks = new Task[_options.MessageProcessingConcurrency + 1];
        for (var i = 0; i < _options.MessageProcessingConcurrency; i++)
        {
            _messageProcessingTasks[i] = Task.Run(() => ProcessMessageQueueAsync(_messageQueue.Reader));
        }
        _messageProcessingTasks[_options.MessageProcessingConcurrency] =
            Task.Run(() => ProcessMessageQueueAsync(_controlQueue.Reader));

        if (_ownedTcpTransport != null)
            _ownedTcpTransport.OwnedDataReceived = OnOwnedTransportDataReceived;
        else
            _transport.DataReceived += OnTransportDataReceived;
        _transport.StateChanged += OnTransportStateChanged;

        if (_options.HeartbeatInterval > TimeSpan.Zero)
        {
            _heartbeatTask = Task.Run(SendHeartbeatAsync);
        }
    }

    public Task ConnectAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        if (_disposed || _cts.IsCancellationRequested)
            throw new InvalidOperationException("The channel is closed. Create a new channel and register receivers again.");
        return _transport.ConnectAsync(host, port, cancellationToken);
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        return _transport.DisconnectAsync(cancellationToken);
    }

    /// <summary>
    /// 优化的序列化方法 - 减少内存拷贝
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SerializeMessage<T>(IBufferWriter<byte> writer, MessageHeader header, T? payload)
    {
        var serializer = _serializerProvider.Create(MethodType.Unary, null);

        // 使用临时缓冲区进行序列化，避免多次分配
        var tempBuffer = ThreadLocalTempBuffer.Value!;

        // 序列化头部到临时缓冲区
        var headerSpan = SerializeToSpan(serializer, header, tempBuffer.AsSpan(0, 1024));

        // 序列化载荷到临时缓冲区
        ReadOnlySpan<byte> payloadSpan = default;
        if (payload != null)
        {
            payloadSpan = SerializeToSpan(serializer, payload, tempBuffer.AsSpan(1024));
            // Console.WriteLine removed for performance
        }

        // 计算总大小并一次性写入
        var totalSize = sizeof(int) + headerSpan.Length + payloadSpan.Length;
        var targetSpan = writer.GetSpan(totalSize); // 只取需要的部分

        // Console.WriteLine($"TotalSize={totalSize}, HeaderSize={headerSpan.Length}, PayloadSize={payloadSpan.Length}");

        // 直接打包到目标缓冲区
        PackMessage(targetSpan, headerSpan, payloadSpan);
        // Console.WriteLine(
        //     $"[消息封装] {Id} 消息包2: Size={totalSize} bytes, TargetSpanLength={targetSpan.Length}, Data=[{BitConverter.ToString(targetSpan[..Math.Min(totalSize, 128)].ToArray()).Replace("-", "")}]");
        writer.Advance(totalSize);

        // Console.WriteLine($"TotalSize={totalSize}, HeaderSize={headerSpan.Length}, PayloadSize={payloadSpan.Length}, TargetSpanLength={targetSpan.Length}");
    }

    /// <summary>
    /// 序列化到指定的Span，避免额外分配
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> SerializeToSpan<T>(ISerializer serializer, T data, Span<byte> targetBuffer)
    {
        // 使用临时的ArrayBufferWriter进行序列化
        var bufferWriter = new SpanBufferWriterAdapter(targetBuffer.Length);
        serializer.Serialize(bufferWriter, in data);

        // 将序列化的数据复制到目标Span
        var serializedData = bufferWriter.WrittenSpan;
        if (serializedData.Length > targetBuffer.Length)
        {
            throw new InvalidOperationException($"Serialized data ({serializedData.Length} bytes) exceeds target buffer size ({targetBuffer.Length} bytes)");
        }

        serializedData.CopyTo(targetBuffer);
        // Console.WriteLine removed for performance

        return targetBuffer[..serializedData.Length];
    }

    /// <summary>
    /// 优化的消息打包 - 使用unsafe代码提升性能
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PackMessage(Span<byte> destination, ReadOnlySpan<byte> headerSpan, ReadOnlySpan<byte> payloadSpan)
    {
        var headerSize = headerSpan.Length;
        var offset = 0;

        // 写入消息头长度 (Little Endian) - 优化版本
        BinaryPrimitives.WriteInt32LittleEndian(destination, headerSize);
        offset += sizeof(int);

        // 使用高性能拷贝
        headerSpan.CopyTo(destination[offset..]);
        offset += headerSize;

        if (payloadSpan.Length > 0)
        {
            payloadSpan.CopyTo(destination[offset..]);
        }
    }

    private async Task ProcessMessageQueueAsync(ChannelReader<NetworkMessage> reader)
    {
        try
        {
            while (!_cts.Token.IsCancellationRequested)
            {
                try
                {
                    var message = await reader.ReadAsync(_cts.Token);
                    _messageQueueMetrics.Observe();
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    timeoutCts.CancelAfter(_options.MessageProcessingTimeout);

                    try
                    {
                        await ProcessMessageAsync(message, timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
                    {
                        if (_logger.IsEnabled(LogLevel.Warning))
                        {
                            _logger.LogWarning("消息处理超时: Type={MessageType}, MessageId={MessageId}",
                                message.Header.Type, message.Header.MessageId);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "处理消息队列时发生异常");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "消息处理任务异常退出");
        }
    }

    private async Task SendHeartbeatAsync()
    {
        try
        {
            while (!_cts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_options.HeartbeatInterval, _cts.Token);

                    if (!IsConnected)
                        continue;

                    var now = DateTime.UtcNow;
                    if (now - _lastHeartbeatTime < _options.HeartbeatInterval)
                        continue;

                    await SendPingAsync(_cts.Token);
                    _lastHeartbeatTime = now;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "发送心跳时发生异常");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "心跳任务异常退出");
        }
    }

    private async ValueTask SendPingAsync(CancellationToken cancellationToken)
    {
        var header = _messageHeaderPool.Get();
        try
        {
            header.Type = MessageType.Ping;
            header.MessageId = Guid.NewGuid();
            header.ServiceName = string.Empty;
            header.MethodName = string.Empty;

            var bufferWriter = _bufferWriterPool.Get();
            try
            {
                bufferWriter.Clear();
                SerializeMessage<object>(bufferWriter, header, null);

                // BUGFIX: 复制数据以避免缓冲区被复用
                var data = bufferWriter.WrittenMemory.ToArray();
                await _transport.SendAsync(data, cancellationToken);
            }
            finally
            {
                _bufferWriterPool.Return(bufferWriter);
            }
        }
        finally
        {
            _messageHeaderPool.Return(header);
        }
    }

    private void OnTransportDataReceived(object? sender, TransportDataEventArgs e)
    {
        IMemoryOwner<byte>? owner = null;
        ProcessReceivedData(e.Data, ownsTransportBuffer: false, ref owner);
    }

    private void OnOwnedTransportDataReceived(ReadOnlyMemory<byte> data, ref IMemoryOwner<byte>? owner)
        => ProcessReceivedData(data, ownsTransportBuffer: true, ref owner);

    private void ProcessReceivedData(ReadOnlyMemory<byte> data, bool ownsTransportBuffer, ref IMemoryOwner<byte>? owner)
    {
        try
        {
            if (_disposed || _cts.IsCancellationRequested) return;
            if (data.Length < 4)
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning("收到的消息太短，无法包含头部长度");
                }
                return;
            }

            // 优化: 直接从Memory读取，避免ToArray分配
            var headerLength = BinaryPrimitives.ReadInt32LittleEndian(data.Span[..4]);

            if (headerLength <= 0 || headerLength > data.Length - 4)
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning("收到无效的消息头长度: {HeaderLength}, 数据总长度: {DataLength}",
                        headerLength, data.Length);
                }
                return;
            }

            // 优化: 直接使用Memory切片，避免ToArray
            var headerMemory = data.Slice(4, headerLength);
            var header = _serializerProvider.Create(MethodType.Unary, null)
                .Deserialize<Messaging.MessageHeader>(new ReadOnlySequence<byte>(headerMemory));

            if (header.WireVersion != ProtocolConstants.MessageHeaderWireVersion)
            {
                _logger.LogWarning(
                    "拒绝 MessageHeader wire version {ActualVersion}，当前仅支持 {ExpectedVersion}",
                    header.WireVersion,
                    ProtocolConstants.MessageHeaderWireVersion);
                return;
            }

            var bodyStartIndex = 4 + headerLength;
            var bodyLength = data.Length - bodyStartIndex;

            // 事件参数已拥有稳定内存；切片在异步处理期间保留同一缓冲区，无需再复制消息体。
            var message = new NetworkMessage(header, data.Slice(bodyStartIndex, bodyLength));

            // Pending completions must not wait for a callback that is itself awaiting an RPC.
            if (header.Type == MessageType.Response)
            {
                ProcessResponse(message, ownsTransportBuffer, ref owner);
                return;
            }
            if (header.Type == MessageType.Error)
            {
                ProcessError(message);
                return;
            }
            if (header.Type == MessageType.Pong) return;
            // Public raw callbacks can retain their input after returning. Keep that contract
            // while typed RPC responses transfer their owner to the awaiting call above.
            if (ownsTransportBuffer)
                message = new NetworkMessage(header, message.BodyMemory.ToArray());
            if (header.Type == MessageType.Ping)
            {
                // Heartbeats must progress while game callbacks await work; excess probes
                // may be dropped without losing application messages.
                _controlQueue.Writer.TryWrite(message);
                return;
            }

            if (!_messageQueue.Writer.TryWrite(message))
            {
                _messageQueueMetrics.RecordRejectedEnqueue();
                _logger.LogWarning("接收队列已满，终止连接: Type={MessageType}, MessageId={MessageId}",
                    message.Header.Type, message.Header.MessageId);
                _responseManager.FailAll(new IOException("Receiver queue capacity exceeded; reconnect and resynchronize state."));
                try { _cts.Cancel(); }
                finally
                {
                    if (_transport is IAbortableClientTransport abortable) abortable.Abort();
                    else _transport.Dispose();
                }
            }
            else
            {
                _messageQueueMetrics.Observe();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "处理接收数据失败");
        }
    }

    private void OnTransportStateChanged(object? sender, TransportStateEventArgs e)
    {
        try
        {
            // Update Statistics
            if (e.CurrentState == ConnectionState.Connected)
            {
                Statistics.ConnectedAt = DateTime.UtcNow;
            }
            Statistics.LastActiveAt = DateTime.UtcNow;

            // Fire the new event with the correct signature
            ConnectionStateChanged?.Invoke(this, e);

            // Fire legacy event for backward compatibility
            var legacyEventArgs = new ConnectionStateChangedEventArgs
            {
                ConnectionId = e.ConnectionId,
                PreviousState = e.PreviousState.ToExtended(),
                CurrentState = e.CurrentState.ToExtended(),
                Reason = e.Reason,
                Exception = e.Exception,
            };
            LegacyConnectionStateChanged?.Invoke(this, legacyEventArgs);

            if (e.CurrentState == ConnectionState.Disconnected)
            {
                _responseManager.FailAll(new IOException("连接已断开，挂起请求被中止。"));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "处理状态变化时发生异常");
        }
    }

    private async Task ProcessMessageAsync(NetworkMessage message, CancellationToken cancellationToken)
    {
        try
        {
            switch (message.Header.Type)
            {
                case MessageType.Response:
                    ProcessResponse(message);
                    break;
                case MessageType.Error:
                    ProcessError(message);
                    break;
                case MessageType.Event:
                    await ProcessEventAsync(message, cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.ReverseRequest:
                    await ProcessReverseRequestAsync(message, cancellationToken).ConfigureAwait(false);
                    break;
                case MessageType.Ping:
                    await ProcessPingAsync(message, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    if (_logger.IsEnabled(LogLevel.Warning))
                    {
                        _logger.LogWarning("收到未支持的消息类型: {Type}, MessageId={MessageId}",
                            message.Header.Type, message.Header.MessageId);
                    }
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "处理消息时发生异常: Type={MessageType}, MessageId={MessageId}",
                message.Header.Type, message.Header.MessageId);
        }
    }

    private void ProcessResponse(NetworkMessage message)
    {
        IMemoryOwner<byte>? owner = null;
        ProcessResponse(message, ownsTransportBuffer: false, ref owner);
    }

    private void ProcessResponse(NetworkMessage message, bool ownsTransportBuffer, ref IMemoryOwner<byte>? owner)
    {
        // 统一使用 ResponseContextManager 处理响应
        var completed = ownsTransportBuffer
            ? _responseManager.TryCompleteOwned(message.Header.MessageId, message.GetBody(), ref owner)
            : _responseManager.TryComplete(message.Header.MessageId, message.GetBody());
        if (!completed)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning("收到未匹配的响应: MessageId={MessageId}", message.Header.MessageId);
            }
        }
    }

    /// <summary>
    /// 处理正向 RPC 的错误响应（服务端 Hub 方法执行异常时以 <see cref="MessageType.Error"/> 回传）。
    /// </summary>
    private void ProcessError(NetworkMessage message)
    {
        var errorMessage = "远程调用失败。";
        string? errorCode = null;
        string? errorDetails = null;

        try
        {
            if (!message.BodyMemory.IsEmpty)
            {
                var error = MemoryPack.MemoryPackSerializer.Deserialize<ErrorResponse>(message.BodyMemory.Span);
                if (error != null)
                {
                    errorCode = string.IsNullOrEmpty(error.ErrorCode) ? null : error.ErrorCode;
                    errorDetails = error.ErrorDetails;
                    if (!string.IsNullOrEmpty(error.ErrorMessage))
                    {
                        errorMessage = error.ErrorMessage;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "解析错误响应失败: MessageId={MessageId}", message.Header.MessageId);
        }

        if (!_responseManager.TrySetException(message.Header.MessageId,
                new PulseRemoteException(errorMessage, errorCode, errorDetails)))
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning("收到未匹配的错误响应: MessageId={MessageId}", message.Header.MessageId);
            }
        }
    }

    private async Task ProcessEventAsync(NetworkMessage message, CancellationToken cancellationToken)
    {
        // 仅协议号路径
        if (message.Header.ProtocolId == 0)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning("收到无协议号的事件: MessageId={MessageId}", message.Header.MessageId);
            }
            return;
        }

        // 无锁读取：ConcurrentDictionary + ImmutableArray
        if (!_protocolIdEventHandlers.TryGetValue(message.Header.ProtocolId, out var handlers))
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning("收到未注册的事件: ProtocolId=0x{Id:X4}", message.Header.ProtocolId);
            }
            return;
        }

        // ImmutableArray 是值类型，无需额外复制
        foreach (var handler in handlers)
        {
            try
            {
                await handler(message.GetBody(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "事件处理异常: ProtocolId=0x{Id:X4}", message.Header.ProtocolId);
            }
        }
    }

    private async Task ProcessPingAsync(NetworkMessage message, CancellationToken cancellationToken)
    {
        try
        {
            var header = _messageHeaderPool.Get();
            try
            {
                header.Type = MessageType.Pong;
                header.MessageId = message.Header.MessageId;
                header.ServiceName = string.Empty;
                header.MethodName = string.Empty;

                var bufferWriter = _bufferWriterPool.Get();
                try
                {
                    bufferWriter.Clear();
                    SerializeMessage<object>(bufferWriter, header, null);

                    // BUGFIX: 复制数据以避免缓冲区被复用
                    var data = bufferWriter.WrittenMemory.ToArray();
                    if (!await _transport.SendAsync(data, cancellationToken).ConfigureAwait(false))
                    {
                        throw new IOException("Pong 帧未完成写入。");
                    }
                }
                finally
                {
                    _bufferWriterPool.Return(bufferWriter);
                }
            }
            finally
            {
                _messageHeaderPool.Return(header);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "发送Pong响应失败");
        }
    }

    // ============================================================================
    // 基于协议号的方法 (高性能路径 - 推荐使用)
    // ============================================================================

    /// <summary>
    /// [Request/Response] 发送请求并等待响应 - 使用协议号（零拷贝路径）
    /// 源生成器专用：使用协议号替代方法名，性能更优
    /// </summary>
    /// <param name="protocolId">协议号（由源生成器生成）</param>
    /// <param name="serializedRequest">已通过 MemoryPack 序列化的请求载荷</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>原始响应字节流（待反序列化）</returns>
    [Obsolete("Hub-less raw calls cannot target strict generated routes. Use IHubAddressedClientChannel.InvokeHubRawAsync instead.", false)]
    public ValueTask<ReadOnlyMemory<byte>> InvokeRawAsync(
        ushort protocolId,
        ReadOnlyMemory<byte> serializedRequest,
        CancellationToken cancellationToken = default)
        => InvokeRawCoreAsync(string.Empty, protocolId, serializedRequest, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<ReadOnlyMemory<byte>> InvokeHubRawAsync(
        string hub,
        ushort protocolId,
        ReadOnlyMemory<byte> serializedRequest,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(hub))
        {
            throw new ArgumentException("Canonical Hub 不能为空或空白。", nameof(hub));
        }

        return InvokeRawCoreAsync(hub, protocolId, serializedRequest, cancellationToken);
    }

    internal async ValueTask<TResponse> InvokeTypedAsync<TRequest, TResponse>(
        string hub, ushort protocolId, TRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        requestCts.Token.ThrowIfCancellationRequested();
        if (_options.DefaultTimeout > TimeSpan.Zero) requestCts.CancelAfter(_options.DefaultTimeout);

        var messageId = Guid.NewGuid();
        var context = new TypedResponseContext
        {
            MessageId = messageId,
            EnqueueTimestamp = Stopwatch.GetTimestamp()
        };
        _responseManager.Register(context);
        context.CancellationRegistration = cancellationToken.Register(() =>
        {
            _responseManager.TryCancel(messageId, new OperationCanceledException(cancellationToken), disposeRegistration: false);
            TrackCancelSend(messageId);
        });

        OwnedResponse response;
        try
        {
            var header = new MessageHeader
            {
                Type = MessageType.Request,
                MessageId = messageId,
                ProtocolId = protocolId,
                ServiceName = hub,
                MethodName = string.Empty,
                Flags = MessageFlags.RequireResponse,
                Timestamp = DateTimeOffset.UtcNow.Ticks,
                TimeoutMs = _options.DefaultTimeout > TimeSpan.Zero
                    ? (int)Math.Clamp(_options.DefaultTimeout.TotalMilliseconds, 0, int.MaxValue) : 0
            };
            try
            {
                if (!await SendTypedMessageAsync(header, request, requestCts.Token))
                {
                    requestCts.Token.ThrowIfCancellationRequested();
                    throw new IOException("RPC request was rejected by the transport.");
                }
            }
            finally { request = default!; }
            response = await context.Task;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_cts.IsCancellationRequested && requestCts.IsCancellationRequested)
        {
            var error = new TimeoutException("RPC deadline expired while sending the request.");
            _responseManager.TrySetException(messageId, error);
            await context.ReleaseResponseAsync();
            throw error;
        }
        catch (Exception exception)
        {
            _responseManager.TrySetException(messageId, exception);
            await context.ReleaseResponseAsync();
            throw;
        }
        using (response)
            return MemoryPack.MemoryPackSerializer.Deserialize<TResponse>(response.Payload.Span)!;
    }

    internal async ValueTask SendTypedCommandAsync<TRequest>(
        string hub, ushort protocolId, TRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _cts.Token.ThrowIfCancellationRequested();
        var header = new MessageHeader
        {
            Type = MessageType.OneWay,
            MessageId = Guid.NewGuid(),
            ProtocolId = protocolId,
            ServiceName = hub,
            MethodName = string.Empty,
            Flags = MessageFlags.None,
            Timestamp = DateTimeOffset.UtcNow.Ticks
        };
        if (!await SendTypedMessageAsync(header, request, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("RPC command was rejected by the transport.");
        }
    }

    private async Task<bool> SendTypedMessageAsync<TRequest>(
        MessageHeader header, TRequest request, CancellationToken cancellationToken)
    {
        if (_ownedTcpTransport != null)
        {
            return await _ownedTcpTransport.SendSerializedAsync(writer =>
            {
                writer.GetSpan(4);
                writer.Advance(4);
                MemoryPack.MemoryPackSerializer.Serialize(writer, header);
                BinaryPrimitives.WriteInt32LittleEndian(writer.WrittenSpan, writer.WrittenCount - 4);
                MemoryPack.MemoryPackSerializer.Serialize(writer, request);
            }, _ownedTcpTransport.MaxSendPacketSize, cancellationToken).ConfigureAwait(false);
        }

        var buffer = _bufferWriterPool.Get();
        try
        {
            var headerBytes = MemoryPack.MemoryPackSerializer.Serialize(header);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.GetSpan(4), headerBytes.Length);
            buffer.Advance(4);
            buffer.Write(headerBytes);
            MemoryPack.MemoryPackSerializer.Serialize(buffer, request);
            return await _transport.SendAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        }
        finally { _bufferWriterPool.Return(buffer); }
    }

    private async ValueTask<ReadOnlyMemory<byte>> InvokeRawCoreAsync(
        string hub,
        ushort protocolId,
        ReadOnlyMemory<byte> serializedRequest,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        requestCts.Token.ThrowIfCancellationRequested();
        if (_options.DefaultTimeout > TimeSpan.Zero)
            requestCts.CancelAfter(_options.DefaultTimeout);

        var messageId = Guid.NewGuid();

        // Step 1: 创建响应上下文
        var tcs = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new ResponseContext
        {
            MessageId = messageId,
            Tcs = tcs,
            EnqueueTimestamp = Stopwatch.GetTimestamp()
        };

        _responseManager.Register(context);

        context.CancellationRegistration = cancellationToken.Register(() =>
        {
            _responseManager.TryCancel(messageId, new OperationCanceledException(cancellationToken), disposeRegistration: false);
            TrackCancelSend(messageId);
        });

        try
        {
            // Step 2: 构建消息包（零拷贝）
            var messageBuffer = _bufferWriterPool.Get();
            try
            {
                // 写入消息头 - 使用协议号
                var header = new MessageHeader
                {
                    Type = MessageType.Request,
                    MessageId = messageId,
                    ProtocolId = protocolId,
                    ServiceName = hub,
                    MethodName = string.Empty,   // 协议号模式下无需方法名
                    Flags = MessageFlags.RequireResponse,
                    Timestamp = DateTimeOffset.UtcNow.Ticks,
                    // Deadline 传播：告知服务端本次请求愿意等待的相对时长（毫秒）。
                    // 服务端据此在本地单调时钟上强制 Deadline（见 MessageHeader.TimeoutMs 说明）。
                    TimeoutMs = _options.DefaultTimeout > TimeSpan.Zero
                        ? (int)Math.Clamp(_options.DefaultTimeout.TotalMilliseconds, 0, int.MaxValue)
                        : 0
                };

                var headerBytes = MemoryPack.MemoryPackSerializer.Serialize(header);
                BinaryPrimitives.WriteInt32LittleEndian(messageBuffer.GetSpan(4), headerBytes.Length);
                messageBuffer.Advance(4);
                messageBuffer.Write(headerBytes);

                // 写入载荷
                messageBuffer.Write(serializedRequest.Span);

                // Step 3: 直接交给传输层发送（传输层内部有单写者发送队列并做单帧写出）。
                // SendAsync 在返回前已同步将数据拷入其自有池化缓冲，故此后可安全归还 messageBuffer。
                if (!await _transport.SendAsync(messageBuffer.WrittenMemory, requestCts.Token).ConfigureAwait(false))
                {
                    requestCts.Token.ThrowIfCancellationRequested();
                    throw new IOException("RPC request was rejected by the transport.");
                }
            }
            finally
            {
                _bufferWriterPool.Return(messageBuffer);
            }

            // Step 4: 等待响应
            return await tcs.Task;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_cts.IsCancellationRequested && requestCts.IsCancellationRequested)
        {
            var error = new TimeoutException("RPC deadline expired while sending the request.");
            _responseManager.TrySetException(messageId, error);
            throw error;
        }
        catch
        {
            _responseManager.TrySetException(messageId, new InvalidOperationException("Request failed"));
            throw;
        }
    }

    private async Task SendCancelAsync(Guid messageId)
    {
        if (_disposed || !_transport.IsConnected)
        {
            return;
        }

        var header = _messageHeaderPool.Get();
        try
        {
            header.Type = MessageType.Cancel;
            header.MessageId = messageId;
            header.ServiceName = string.Empty;
            header.MethodName = string.Empty;
            header.ProtocolId = 0;
            header.Flags = MessageFlags.None;
            header.Timestamp = DateTimeOffset.UtcNow.Ticks;

            var bufferWriter = _bufferWriterPool.Get();
            try
            {
                bufferWriter.Clear();
                SerializeMessage<object>(bufferWriter, header, null);
                var data = bufferWriter.WrittenMemory.ToArray();
                await _transport.SendAsync(data, CancellationToken.None);
            }
            finally
            {
                _bufferWriterPool.Return(bufferWriter);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "发送取消帧失败: MessageId={MessageId}", messageId);
        }
        finally
        {
            _messageHeaderPool.Return(header);
        }
    }

    private void TrackCancelSend(Guid messageId)
    {
        if (_disposed)
        {
            return;
        }

        var task = SendCancelAsync(messageId);
        _cancelSendTasks[messageId] = task;
        task.GetAwaiter().OnCompleted(() =>
        {
            _cancelSendTasks.TryRemove(messageId, out _);
        });
    }

    /// <summary>
    /// [Command/OneWay] 发送命令不等待响应 - 使用协议号（零拷贝路径）
    /// 源生成器专用：使用协议号替代方法名，性能更优
    /// </summary>
    /// <param name="protocolId">协议号（由源生成器生成）</param>
    /// <param name="serializedCommand">已通过 MemoryPack 序列化的命令载荷</param>
    /// <param name="cancellationToken">取消令牌</param>
    [Obsolete("Hub-less raw commands cannot target strict generated routes. Use IHubAddressedClientChannel.SendHubCommandAsync instead.", false)]
    public ValueTask SendCommandAsync(
        ushort protocolId,
        ReadOnlyMemory<byte> serializedCommand,
        CancellationToken cancellationToken = default)
        => SendCommandCoreAsync(string.Empty, protocolId, serializedCommand, cancellationToken);

    /// <inheritdoc/>
    public ValueTask SendHubCommandAsync(
        string hub,
        ushort protocolId,
        ReadOnlyMemory<byte> serializedCommand,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(hub))
        {
            throw new ArgumentException("Canonical Hub 不能为空或空白。", nameof(hub));
        }

        return SendCommandCoreAsync(hub, protocolId, serializedCommand, cancellationToken);
    }

    private async ValueTask SendCommandCoreAsync(
        string hub,
        ushort protocolId,
        ReadOnlyMemory<byte> serializedCommand,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _cts.Token.ThrowIfCancellationRequested();
        // Command/OneWay 消息无需等待响应
        var messageBuffer = _bufferWriterPool.Get();
        try
        {
            var header = new MessageHeader
            {
                Type = MessageType.OneWay,
                MessageId = Guid.NewGuid(),
                ProtocolId = protocolId,
                ServiceName = hub,
                MethodName = string.Empty,   // 协议号模式下无需方法名
                Flags = MessageFlags.None,
                Timestamp = DateTimeOffset.UtcNow.Ticks
            };

            var headerBytes = MemoryPack.MemoryPackSerializer.Serialize(header);
            BinaryPrimitives.WriteInt32LittleEndian(messageBuffer.GetSpan(4), headerBytes.Length);
            messageBuffer.Advance(4);
            messageBuffer.Write(headerBytes);
            messageBuffer.Write(serializedCommand.Span);

            // 直接交给传输层发送（传输层内部有单写者发送队列）。
            if (!await _transport.SendAsync(messageBuffer.WrittenMemory, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new IOException("RPC command was rejected by the transport.");
            }
        }
        finally
        {
            _bufferWriterPool.Return(messageBuffer);
        }
    }

    // 基于协议号的事件处理器字典（protocolId -> 不可变委托数组）
    // 使用 ConcurrentDictionary + ImmutableArray 实现无锁读取
    private readonly ConcurrentDictionary<ushort, ImmutableArray<Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>>> _protocolIdEventHandlers = new();

    /// <summary>
    /// [Server Sent Event] 注册事件接收处理器 - 使用协议号（零拷贝路径）
    /// 源生成器专用：使用协议号替代事件名，性能更优
    /// 使用 CAS 操作实现无锁注册
    /// </summary>
    /// <param name="protocolId">协议号（由源生成器生成）</param>
    /// <param name="deserializeAndInvoke">反序列化+调用委托（由源生成器生成）</param>
    /// <returns>订阅令牌，用于取消订阅</returns>
    public ISubscriptionToken RegisterEventHandler(
        ushort protocolId,
        Action<ReadOnlyMemory<byte>> deserializeAndInvoke)
    {
        if (deserializeAndInvoke is null) throw new ArgumentNullException(nameof(deserializeAndInvoke));
        return RegisterAsyncEventHandler(protocolId, (data, _) =>
        {
            deserializeAndInvoke(data);
            return default;
        });
    }

    public ISubscriptionToken RegisterAsyncEventHandler(
        ushort protocolId,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> deserializeAndInvoke)
    {
        if (deserializeAndInvoke is null) throw new ArgumentNullException(nameof(deserializeAndInvoke));
        // 使用 CAS 操作无锁更新 ImmutableArray
        _protocolIdEventHandlers.AddOrUpdate(
            protocolId,
            // 添加新条目
            _ => ImmutableArray.Create(deserializeAndInvoke),
            // 更新现有条目：创建新的 ImmutableArray 包含新处理器
            (_, existing) => existing.Add(deserializeAndInvoke));

        var subscriptionId = Guid.NewGuid();
        return new SubscriptionToken(
            subscriptionId,
            $"Protocol:{protocolId:X4}",  // 使用协议号的十六进制表示作为标识
            typeof(ReadOnlyMemory<byte>),
            () => UnsubscribeProtocolIdEvent(protocolId, deserializeAndInvoke));
    }

    // ============================================================================
    // [P-4] 服务端→客户端反向 Ask（Reverse Ask）
    // ============================================================================

    // 基于协议号的反向请求处理器字典（protocolId -> 处理器），1:1 语义
    private readonly ConcurrentDictionary<ushort, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>> _requestHandlers = new();

    /// <summary>
    /// [Server→Client Reverse Ask] 注册反向请求处理器 - 使用协议号（零拷贝路径）
    /// </summary>
    public ISubscriptionToken RegisterRequestHandler(
        ushort protocolId,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>> handler)
    {
        if (handler == null) throw new ArgumentNullException(nameof(handler));

        if (!_requestHandlers.TryAdd(protocolId, handler))
        {
            throw new InvalidOperationException(
                $"协议号 0x{protocolId:X4} 已注册反向请求处理器；反向 Ask 为 1:1 语义，不支持重复注册。");
        }

        var subscriptionId = Guid.NewGuid();
        return new SubscriptionToken(
            subscriptionId,
            $"ReverseRequest:{protocolId:X4}",
            typeof(ReadOnlyMemory<byte>),
            () => _requestHandlers.TryRemove(protocolId, out _));
    }

    /// <summary>
    /// 处理服务端发起的反向请求：调用已注册处理器，并以 Response/Error 回传应答。
    /// </summary>
    private async Task ProcessReverseRequestAsync(NetworkMessage message, CancellationToken cancellationToken)
    {
        var messageId = message.Header.MessageId;
        var protocolId = message.Header.ProtocolId;

        try
        {
            if (protocolId == 0 || !_requestHandlers.TryGetValue(protocolId, out var handler))
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning("收到未注册的反向请求: ProtocolId=0x{Id:X4}, MessageId={MessageId}", protocolId, messageId);
                }

                var notFound = ErrorResponse.Create(
                    "REVERSE_HANDLER_NOT_FOUND",
                    $"客户端未注册协议号 0x{protocolId:X4} 的反向请求处理器。");
                await SendReverseReplyAsync(
                    messageId,
                    MessageType.Error,
                    MemoryPack.MemoryPackSerializer.Serialize(notFound),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                var result = await handler(message.GetBody(), cancellationToken).ConfigureAwait(false);
                await SendReverseReplyAsync(messageId, MessageType.Response, result, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "反向请求处理异常: ProtocolId=0x{Id:X4}, MessageId={MessageId}", protocolId, messageId);
                var error = ErrorResponse.Create(ex.GetType().Name, ex.Message);
                await SendReverseReplyAsync(
                    messageId,
                    MessageType.Error,
                    MemoryPack.MemoryPackSerializer.Serialize(error),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "处理反向请求失败（无法回传应答）: ProtocolId=0x{Id:X4}, MessageId={MessageId}", protocolId, messageId);
        }
    }

    /// <summary>
    /// 构建并发送反向请求的应答帧（Response 成功 / Error 失败），回显 MessageId。
    /// </summary>
    private async ValueTask SendReverseReplyAsync(
        Guid messageId,
        MessageType type,
        ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken)
    {
        var messageBuffer = _bufferWriterPool.Get();
        try
        {
            messageBuffer.Clear();

            var header = new MessageHeader
            {
                Type = type,
                MessageId = messageId,
                ProtocolId = 0,
                ServiceName = string.Empty,
                MethodName = string.Empty,
                Flags = type == MessageType.Error ? MessageFlags.Error : MessageFlags.None,
                Timestamp = DateTimeOffset.UtcNow.Ticks
            };

            var headerBytes = MemoryPack.MemoryPackSerializer.Serialize(header);
            BinaryPrimitives.WriteInt32LittleEndian(messageBuffer.GetSpan(4), headerBytes.Length);
            messageBuffer.Advance(4);
            messageBuffer.Write(headerBytes);

            if (!body.IsEmpty)
            {
                messageBuffer.Write(body.Span);
            }

            // BUGFIX: 复制数据以避免缓冲区被复用
            var data = messageBuffer.WrittenMemory.ToArray();
            if (!await _transport.SendAsync(data, cancellationToken).ConfigureAwait(false))
            {
                throw new IOException("反向请求应答帧未完成写入。");
            }
        }
        finally
        {
            _bufferWriterPool.Return(messageBuffer);
        }
    }

    /// <summary>
    /// 取消订阅基于协议号的事件（无锁实现）
    /// </summary>
    private void UnsubscribeProtocolIdEvent(ushort protocolId, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> handler)
    {
        // 使用 CAS 操作无锁更新
        while (_protocolIdEventHandlers.TryGetValue(protocolId, out var existing))
        {
            var newHandlers = existing.Remove(handler);

            if (newHandlers.IsEmpty)
            {
                // 移除空条目（使用 TryUpdate 配合空数组检查，兼容 netstandard2.1）
                if (_protocolIdEventHandlers.TryRemove(protocolId, out _))
                {
                    break;
                }
            }
            else
            {
                // 更新为新数组
                if (_protocolIdEventHandlers.TryUpdate(protocolId, newHandlers, existing))
                {
                    break;
                }
            }
            // CAS 失败，重试
        }
    }

    /// <summary>
    /// 租借序列化缓冲区 - 支持零拷贝序列化
    /// </summary>
    public IBufferWriter<byte> RentSerializationBuffer(int estimatedSize = 256)
    {
        var writer = _bufferWriterPool.Get();
        writer.Clear();
        return writer;
    }

    /// <summary>
    /// 归还序列化缓冲区到对象池
    /// </summary>
    public void ReturnSerializationBuffer(IBufferWriter<byte> buffer)
    {
        if (buffer is ArrayBufferWriter<byte> abw)
        {
            _bufferWriterPool.Return(abw);
        }
    }

    internal void Abort()
    {
        _abortiveDisposeRequested = true;
        base.Dispose();
    }

    public new void Dispose() => base.Dispose();

    protected override void Dispose(bool disposing)
    {
        if (!disposing || _disposed)
        {
            base.Dispose(disposing);
            return;
        }

        _disposed = true;
        _bufferWriterPool.Close();

        try
        {
            // 取消订阅事件处理程序，防止内存泄漏
            if (_ownedTcpTransport != null)
                _ownedTcpTransport.OwnedDataReceived = null;
            else
                _transport.DataReceived -= OnTransportDataReceived;
            _transport.StateChanged -= OnTransportStateChanged;

            if (_abortiveDisposeRequested && _transport is IAbortableClientTransport abortableTransport)
            {
                abortableTransport.Abort();
            }

            _cts.Cancel();
            _messageQueue.Writer.Complete();
            _controlQueue.Writer.Complete();
            Task.WaitAll(_messageProcessingTasks, TimeSpan.FromSeconds(5));
            _heartbeatTask?.Wait(TimeSpan.FromSeconds(5));
            Task.WhenAll(_cancelSendTasks.Values).GetAwaiter().GetResult();
            _sendLock.Dispose();
            _cts.Dispose();

            // 释放零拷贝组件
            _responseManager?.Dispose();
            _messageQueueMetrics.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "释放资源时发生异常");
        }
        finally
        {
            _transport.Dispose();
            base.Dispose(disposing);
        }
    }

    // Unity兼容的重置方法
    private static void ResetMessageHeader(MessageHeader header)
    {
        header.WireVersion = ProtocolConstants.MessageHeaderWireVersion;
        header.Type = default;
        header.MessageId = default;
        header.ServiceName = string.Empty;
        header.MethodName = string.Empty;
    }

    private static void ResetBufferWriter(ArrayBufferWriter<byte> writer)
    {
        writer.Clear();
    }
}
#pragma warning restore CS0618

/// <summary>
/// 适配器类，使用 ArrayBufferWriter 来兼容 <c>IBufferWriter&lt;byte&gt;</c>
/// 注意：此类创建自己的缓冲区，序列化完成后需要将数据复制到目标Span
/// </summary>
public class SpanBufferWriterAdapter : IBufferWriter<byte>
{
    private readonly ArrayBufferWriter<byte> _writer;

    public SpanBufferWriterAdapter(int initialCapacity)
    {
        _writer = new ArrayBufferWriter<byte>(initialCapacity);
    }

    public int WrittenCount => _writer.WrittenCount;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        return _writer.GetMemory(sizeHint);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        return _writer.GetSpan(sizeHint);
    }

    public void Advance(int count)
    {
        _writer.Advance(count);
    }

    public ReadOnlySpan<byte> WrittenSpan => _writer.WrittenSpan;

    public void Clear()
    {
        _writer.Clear();
    }
}

/// <summary>
/// Unity兼容的对象池实现
/// </summary>
public class UnityCompatibleObjectPool<T> where T : class
{
    private readonly Func<T> _createFunc;
    private readonly Action<T> _resetAction;
    private readonly ConcurrentQueue<T> _objects;
    private readonly int _maxCapacity;
    private readonly Func<T, int>? _retainedSize;
    private readonly int _maxRetainedObjectSize;
    private readonly long _maxRetainedBytes;
    private int _currentCount;
    private long _retainedBytes;
    private bool _closed;

    public UnityCompatibleObjectPool(Func<T> createFunc, Action<T> resetAction, int maxCapacity = 32)
        : this(createFunc, resetAction, maxCapacity, null, int.MaxValue, long.MaxValue)
    {
    }

    internal UnityCompatibleObjectPool(Func<T> createFunc, Action<T> resetAction, int maxCapacity,
        Func<T, int>? retainedSize, int maxRetainedObjectSize, long maxRetainedBytes)
    {
        _createFunc = createFunc;
        _resetAction = resetAction;
        _maxCapacity = maxCapacity;
        _objects = new ConcurrentQueue<T>();
        _currentCount = 0;
        _retainedSize = retainedSize;
        _maxRetainedObjectSize = maxRetainedObjectSize;
        _maxRetainedBytes = maxRetainedBytes;
    }

    public T Get()
    {
        lock (_objects)
        {
            if (_objects.TryDequeue(out var item))
            {
                _currentCount--;
                _retainedBytes -= _retainedSize?.Invoke(item) ?? 0;
                return item;
            }
        }

        return _createFunc();
    }

    public void Return(T item)
    {
        try
        {
            var size = _retainedSize?.Invoke(item) ?? 0;
            if (size < 0 || size > _maxRetainedObjectSize) return;
            _resetAction(item);

            lock (_objects)
            {
                if (_closed || _currentCount >= _maxCapacity || size > _maxRetainedBytes - _retainedBytes)
                    return;
                _objects.Enqueue(item);
                _currentCount++;
                _retainedBytes += size;
            }
        }
        catch
        {
            // 重置失败时忽略该对象
        }
    }

    internal void Close()
    {
        lock (_objects)
        {
            _closed = true;
            _objects.Clear();
            _currentCount = 0;
            _retainedBytes = 0;
        }
    }
}
