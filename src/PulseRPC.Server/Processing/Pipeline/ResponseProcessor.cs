using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MemoryPack;
using PulseRPC.Messaging;
using PulseRPC.Serialization;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Processing.Engine;
using PulseRPC.Server.Transport;
using PulseRPC.Diagnostics;
using PulseRPC.Shared.Buffers;
using PulseRPC.Shared.Tcp;

namespace PulseRPC.Server.Processing.Pipeline;

public static class ResponseSerializerRegistry
{
    private static readonly Lock _lock = new();
    private static IResponseSerializerRegistry[] _registries = Array.Empty<IResponseSerializerRegistry>();
    private static readonly IResponseSerializerRegistry _compositeRegistry = new CompositeResponseSerializerRegistry();

    public static IResponseSerializerRegistry? Instance;

    public static void Register(IResponseSerializerRegistry instance)
    {
        ArgumentNullException.ThrowIfNull(instance);

        using (_lock.EnterScope())
        {
            if (Array.IndexOf(_registries, instance) >= 0)
            {
                return;
            }

            var protocolIds = new HashSet<ushort>();
            foreach (var serializer in instance.EnumerateSerializers())
            {
                if (!protocolIds.Add(serializer.ProtocolId) || ContainsProtocolId(serializer.ProtocolId))
                {
                    throw new InvalidOperationException(
                        $"Response serializer protocol ID 0x{serializer.ProtocolId:X4} is registered by multiple assemblies.");
                }
            }

            var snapshot = new IResponseSerializerRegistry[_registries.Length + 1];
            _registries.CopyTo(snapshot, 0);
            snapshot[^1] = instance;
            Volatile.Write(ref _registries, snapshot);
            Instance = _compositeRegistry;
        }
    }

    internal static void Clear()
    {
        using (_lock.EnterScope())
        {
            Volatile.Write(ref _registries, Array.Empty<IResponseSerializerRegistry>());
            Instance = null;
        }
    }

    private static bool ContainsProtocolId(ushort protocolId)
    {
        foreach (var registry in _registries)
        {
            foreach (var serializer in registry.EnumerateSerializers())
            {
                if (serializer.ProtocolId == protocolId)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IResponseSerializerRegistry[] GetSnapshot()
        => Volatile.Read(ref _registries);

    private sealed class CompositeResponseSerializerRegistry : IResponseSerializerRegistry
    {
        public bool TryGetSerializer(
            ushort protocolId,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IResponseSerializer? serializer)
        {
            foreach (var registry in GetSnapshot())
            {
                if (registry.TryGetSerializer(protocolId, out serializer))
                {
                    return true;
                }
            }

            serializer = null;
            return false;
        }

        public ReadOnlySpan<IResponseSerializer> EnumerateSerializers()
        {
            var serializers = new List<IResponseSerializer>();
            foreach (var registry in GetSnapshot())
            {
                serializers.AddRange(registry.EnumerateSerializers());
            }

            return serializers.ToArray();
        }
    }
}

/// <summary>
/// 高性能响应处理器接口
/// </summary>
public interface IResponseProcessor : IDisposable
{
    /// <summary>
    /// 启动响应处理器
    /// </summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 停止响应处理器
    /// </summary>
    Task StopAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 处理消息处理结果
    /// </summary>
    ValueTask ProcessMessageResultAsync(MessageProcessedEventArgs eventArgs);

    /// <summary>
    /// 立即尝试提交响应，不创建等待者。队列已满或不支持此能力时返回 false。
    /// 消息引擎在过载响应无法提交时会关闭对应连接。
    /// </summary>
    bool TryProcessMessageResult(MessageProcessedEventArgs eventArgs) => false;
}

/// <summary>
/// 高性能响应处理器实现
/// 负责序列化响应和发送给客户端
/// 符合三层抽象架构，使用会话管理器发送响应
/// </summary>
internal sealed class ResponseProcessor : IResponseProcessor
{
    private readonly IServerChannelManager _sessionManager;
    private readonly ISerializerProvider _serializerProvider;
    private readonly ILogger<ResponseProcessor> _logger;
    private readonly ResponseProcessorSettings _options;
    private readonly BufferBudget _serializationBudget;

    // 高性能通道用于响应处理
    private readonly ResponseQueue _responses;
    private readonly IRuntimeQueueMetricsRegistration _queueMetrics;

    // 序列化器缓存
    private readonly ConcurrentDictionary<string, ISerializer> _serializerCache = new();

    // 生成的响应序列化器注册表（优先使用，零拷贝路径）
    private readonly IResponseSerializerRegistry? _responseSerializerRegistry;
    private readonly IServiceRoutingTable? _routingTable;

    // 处理任务
    private Task[]? _processingTasks;
    private int _activeSends;
    private TaskCompletionSource? _sendsDrained;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly object _lifecycleLock = new();
     private Task? _startTask;
     private Task? _stopTask;
     private Task? _disposeTask;
     private int _disposeState;

    // 性能统计（使用线程本地计数器以减少原子操作开销）
    private long _totalResponsesSent;
    private long _totalResponseErrors;
    private long _totalSerializationTime;

    // 响应发送的最大缓冲区大小限制（防止内存无限增长）
    private const int MaxResponseBufferSize = 1024 * 1024; // 1MB
    private const int MaxSerializationBufferSize = 3 * MaxResponseBufferSize + 256;
    private const int MaxRetainedSerializationBufferSize = 64 * 1024;

    // 线程本地指标（避免原子操作开销）
    [ThreadStatic]
    private static ProcessorMetrics? t_localMetrics;

    // 所有线程的指标集合（用于聚合）
    private readonly ConcurrentBag<ProcessorMetrics> _allMetrics = new();

    public ResponseProcessor(
        IServerChannelManager sessionManager,
        ISerializerProvider? serializerProvider = null,
        ResponseProcessorSettings? options = null,
        ILogger<ResponseProcessor>? logger = null,
        IResponseSerializerRegistry? responseSerializerRegistry = null,
        IServiceRoutingTable? routingTable = null)
    {
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _serializerProvider = serializerProvider ?? PulseRPCSerializerProvider.Instance;
        _options = options ?? new ResponseProcessorSettings();
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ResponseProcessor>.Instance;
        _responseSerializerRegistry = responseSerializerRegistry;
        _routingTable = routingTable ?? ServiceRoutingTableRegistry.Instance;

         ArgumentOutOfRangeException.ThrowIfLessThan(_options.ProcessorThreadCount, 1);
         ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.SendTimeout, TimeSpan.Zero);
         _serializationBudget = new BufferBudget(2L * _options.ProcessorThreadCount * MaxSerializationBufferSize);
         _responses = new ResponseQueue(_options.ChannelCapacity, _options.MaxConcurrentMessagesPerConnection);
         _queueMetrics = RuntimeQueueMetrics.Register(
             "pipeline.response", Guid.NewGuid().ToString("N"),
             _options.ChannelCapacity, () => _responses.Count);
     }

     public Task StartAsync(CancellationToken cancellationToken = default)
     {
         lock (_lifecycleLock)
         {
             ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
             if (_stopTask is not null)
             {
                 return Task.FromException(new InvalidOperationException("ResponseProcessor cannot be restarted after stop."));
             }

             _startTask ??= StartCoreAsync(cancellationToken);
             return _startTask;
         }
     }

     private async Task StartCoreAsync(CancellationToken cancellationToken)
     {
         await Task.Yield();
         cancellationToken.ThrowIfCancellationRequested();
         _logger.LogInformation("启动高性能响应处理器，处理器线程数: {ProcessorCount}", _options.ProcessorThreadCount);

         ValidateResponseSerializers();

         // 预热响应序列化器（减少运行时查找开销）
         if (_responseSerializerRegistry != null)
         {
             var serializers = _responseSerializerRegistry.EnumerateSerializers();
             _logger.LogInformation("预热响应序列化器: {Count} 个", serializers.Length);
         }

         // Fixed CPU pumps prepare packets; socket waits retain only their lane and response budget.
         _processingTasks = new Task[Math.Max(2, _options.ProcessorThreadCount)];

         for (var i = 0; i < _processingTasks.Length; i++)
         {
             var processorId = i;
             // The caller token controls whether Start succeeds, not worker scheduling. Using it
             // as Task.Run's scheduling token can create canceled worker tasks that never execute
             // their cleanup path when Stop races with Start.
             _processingTasks[i] = Task.Run(
                 async () => await ProcessResponseTasksAsync(processorId, _shutdownCts.Token),
                 CancellationToken.None);
         }

         _logger.LogInformation("响应处理器启动完成");
     }

     private void ValidateResponseSerializers()
     {
         if (_routingTable is null)
         {
             return;
         }

         var protocolIds = _routingTable.EnumerateProtocolIds();
         if (protocolIds.IsEmpty)
         {
             return;
         }

         if (_responseSerializerRegistry is null)
         {
             throw new InvalidOperationException("IResponseSerializerRegistry 未注册，无法启动响应处理器。");
         }

         List<ushort>? missingProtocolIds = null;
         foreach (var protocolId in protocolIds)
         {
             if (!_responseSerializerRegistry.TryGetSerializer(protocolId, out _))
             {
                 missingProtocolIds ??= new List<ushort>();
                 missingProtocolIds.Add(protocolId);
             }
         }

         if (missingProtocolIds is { Count: > 0 })
         {
             var missing = string.Join(", ", missingProtocolIds.Select(id => $"0x{id:X4}"));
             throw new InvalidOperationException($"响应序列化器注册表不完整，缺少协议号: {missing}");
         }
     }

     public Task StopAsync(CancellationToken cancellationToken = default)
     {
         lock (_lifecycleLock)
         {
             _stopTask ??= StopCoreAsync(cancellationToken);
             return _stopTask;
         }
     }

     private async Task StopCoreAsync(CancellationToken cancellationToken)
     {
         await Task.Yield();
         _ = cancellationToken;
         SafeLog(() => _logger.LogInformation("停止响应处理器"));

         // 标记写入完成（安全关闭通道）
         _responses.Complete();

         // 取消所有处理任务
         try
         {
             await _shutdownCts.CancelAsync().ConfigureAwait(false);
         }
         catch (Exception ex)
         {
             SafeLog(() => _logger.LogError(ex, "取消响应处理器时回调失败"));
         }

         Task? startTask;
         lock (_lifecycleLock)
         {
             startTask = _startTask;
         }

         if (startTask is not null)
         {
             try
             {
                 await startTask.ConfigureAwait(false);
             }
             catch
             {
                 // Start failure is observed by its caller; stop still releases the queue registration.
             }
         }

         try
         {
              // Join preparation first so no new send can start while waiting for owned packets.
              if (_processingTasks != null)
              {
                  try
                  {
                      await Task.WhenAll(_processingTasks).ConfigureAwait(false);
                 }
                 catch (Exception ex)
                  {
                      SafeLog(() => _logger.LogError(ex, "响应处理器 worker 异常退出"));
                  }
                  finally
                  {
                      _processingTasks = null;
                  }
              }
              // No pump can increment now. Publishing before the zero check covers the last-send race.
              var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
              Volatile.Write(ref _sendsDrained, drained);
              if (Volatile.Read(ref _activeSends) == 0) drained.TrySetResult();
              await drained.Task.ConfigureAwait(false);
         }
         finally
         {
             // Cancellation intentionally abandons queued responses; drain them so results and
             // exception graphs are not retained for the lifetime of the DI provider.
             _responses.Clear();

             AggregateMetrics();
             _queueMetrics.Dispose();
         }

         SafeLog(() => _logger.LogInformation(
             "响应处理器停止完成，总响应数: {TotalResponses}, 错误数: {TotalErrors}",
             _totalResponsesSent,
             _totalResponseErrors));
     }

     private static void SafeLog(Action logAction)
     {
         try
         {
             logAction();
         }
         catch
         {
             // Worker, queue and metrics cleanup must not depend on a logger provider.
         }
     }

     /// <summary>
     /// 处理消息结果 - 高性能入口点（快速路径同步化）
     /// </summary>
     [MethodImpl(MethodImplOptions.AggressiveInlining)]
     public ValueTask ProcessMessageResultAsync(MessageProcessedEventArgs eventArgs)
     {
         if (eventArgs.CallContext.MessageType == MessageType.OneWay)
             return ValueTask.CompletedTask;
         var task = CreateResponseTask(eventArgs);
         if (TryDirectSend(task) || TryWriteResponse(task)) return ValueTask.CompletedTask;
         return ProcessMessageResultSlowPathAsync(task);
     }

     public bool TryProcessMessageResult(MessageProcessedEventArgs eventArgs)
     {
         if (eventArgs.CallContext.MessageType == MessageType.OneWay) return true;
         var task = CreateResponseTask(eventArgs);
         return TryDirectSend(task) || TryWriteResponse(task);
     }

     // 热路径：TCP 且 CanSendSerialized 时，worker 占用每连接名额后直接发送，绕过「入队 → 泵 ReadAsync → GetChannel」一跳。
     // 直送目标优先用请求捕获的 ExpectedChannel，避免对非直送响应触发 GetChannel（保持泵路径既有的校验与副作用）；
     // ExpectedChannel 缺失时回退到当前连接查找。非 TCP、generation 不匹配、名额已满或连接关闭中则返回 false，
     // 由调用方退回发送队列交给泵（或丢弃）。
     private bool TryDirectSend(ResponseTask task)
     {
         // 串行连接让泵发送，及时释放消息 worker 处理下一条请求；多路复用连接才在 worker 直送。
         if (_options.MaxConcurrentMessagesPerConnection == 1) return false;
         if ((task.ExpectedChannel ?? _sessionManager.GetChannel(task.ConnectionId))
             is not ServerTransportChannel { CanSendSerialized: true } channel)
             return false;
         // 已捕获 generation 的，校验它仍是当前连接；不匹配则交回泵按既有语义统计并丢弃。
         if (task.ExpectedChannel is not null && !ReferenceEquals(_sessionManager.GetChannel(task.ConnectionId), channel))
             return false;

         // 先登记在飞计数再占名额：占用失败则回退，保证关闭排空永远观察得到正在尝试的直送。
         Interlocked.Increment(ref _activeSends);
         if (!_responses.TryBeginDirectSend(task, out var key))
         {
             DecrementActiveSends();
             return false;
         }
         var maximumSize = channel.Transport is TcpTransport tcp
             ? Math.Min(MaxResponseBufferSize, tcp.MaxSendPacketSize)
             : MaxResponseBufferSize;
         SendPreparedResponse(task, DirectSendProcessorId, Stopwatch.GetTimestamp(), channel, null, maximumSize, key);
         return true;
     }

     private void DecrementActiveSends()
     {
         if (Interlocked.Decrement(ref _activeSends) == 0)
             Volatile.Read(ref _sendsDrained)?.TrySetResult();
     }

     private const int DirectSendProcessorId = -1;

     private bool TryWriteResponse(ResponseTask task)
     {
         if (!_responses.TryWrite(task)) return false;
         _queueMetrics.Observe();
         return true;
     }

     private static ResponseTask CreateResponseTask(MessageProcessedEventArgs eventArgs)
     {
         var callContext = eventArgs.CallContext;
        return new ResponseTask(
            callContext.ConnectionId,
            callContext.MessageId,
            callContext.ServiceName,
            callContext.MethodName,
            callContext.ProtocolId,
            eventArgs.Result,
            eventArgs.Success,
            eventArgs.Exception,
            DateTime.UtcNow,
            callContext.ExpectedChannel);

     }

     /// <summary>
     /// 获取线程本地指标 - 避免原子操作开销
     /// </summary>
     [MethodImpl(MethodImplOptions.AggressiveInlining)]
     private ProcessorMetrics GetLocalMetrics()
     {
         if (t_localMetrics != null)
         {
             return t_localMetrics;
         }

         t_localMetrics = new ProcessorMetrics();
         _allMetrics.Add(t_localMetrics);
         return t_localMetrics;
     }

     /// <summary>
     /// 聚合所有线程的指标
     /// </summary>
     private void AggregateMetrics()
     {
         var totalSent = 0L;
         var totalErrors = 0L;
         var totalTime = 0L;

         foreach (var metrics in _allMetrics)
         {
             totalSent += metrics.ResponsesSent;
             totalErrors += metrics.ResponseErrors;
             totalTime += metrics.TotalSerializationTime;
         }

         _totalResponsesSent = totalSent;
         _totalResponseErrors = totalErrors;
         _totalSerializationTime = totalTime;
     }

     /// <summary>
     /// 处理消息结果的慢速路径 - 当通道满时使用
     /// </summary>
     private async ValueTask ProcessMessageResultSlowPathAsync(ResponseTask responseTask)
     {
         _queueMetrics.Observe();
         var waitStart = Stopwatch.GetTimestamp();
         // WaitToWrite does not reserve capacity. WriteAsync retries competing writers
         // instead of silently losing a response when another writer takes the slot.
         await _responses.WriteAsync(responseTask, _shutdownCts.Token).ConfigureAwait(false);
         _queueMetrics.RecordEnqueueWait(Stopwatch.GetElapsedTime(waitStart));
     }

     /// <summary>
     /// 按连接轮转准备响应，等待 socket 不占用 CPU pump。
     /// </summary>
     private async Task ProcessResponseTasksAsync(int processorId, CancellationToken cancellationToken)
     {
         _logger.LogDebug("响应处理器 #{ProcessorId} 启动", processorId);
         var serializationBuffer = new BoundedBufferWriter(MaxResponseBufferSize, _serializationBudget, MaxSerializationBufferSize);

         try
         {
             while (!cancellationToken.IsCancellationRequested)
             {
                 var (response, key) = await _responses.ReadAsync(cancellationToken).ConfigureAwait(false);
                 _queueMetrics.Observe();
                 Interlocked.Increment(ref _activeSends);
                 try { PrepareAndSendResponse(response, processorId, serializationBuffer, key); }
                 finally
                 {
                     // TCP owns its final frame; other transports receive a separate packet copy.
                     if (serializationBuffer.Capacity > MaxRetainedSerializationBufferSize)
                     {
                         serializationBuffer.Dispose();
                         serializationBuffer = new BoundedBufferWriter(MaxResponseBufferSize, _serializationBudget, MaxSerializationBufferSize);
                     }
                     else
                         serializationBuffer.Clear();
                     response = default; key = null!;
                 }
             }
         }
         catch (OperationCanceledException)
         {
             // 正常关闭
         }
         catch (ChannelClosedException)
         {
         }
         catch (Exception ex)
         {
             _logger.LogError(ex, "响应处理器 #{ProcessorId} 发生异常", processorId);
         }
         finally { serializationBuffer.Dispose(); }

         _logger.LogDebug("响应处理器 #{ProcessorId} 停止", processorId);
      }

     /// <summary>
     /// 处理单个响应任务
     /// </summary>
     private void PrepareAndSendResponse(ResponseTask responseTask, int processorId, BoundedBufferWriter serializationBuffer, object key)
     {
         var startTime = Stopwatch.GetTimestamp();
         IMemoryOwner<byte>? packetBuffer = null;
         IServerChannel? session = null;
         var sendStarted = false;

         try
         {
             var current = _sessionManager.GetChannel(responseTask.ConnectionId);
             if (current is null || (responseTask.ExpectedChannel is not null &&
                 !ReferenceEquals(current, responseTask.ExpectedChannel)))
             {
                 GetLocalMetrics().ResponseErrors++;
                 return;
             }
             // Capture the validated generation before invoking application serializers.
             session = current;
             var maximumSize = session is ServerTransportChannel { Transport: TcpTransport tcp }
                 ? Math.Min(MaxResponseBufferSize, tcp.MaxSendPacketSize)
                 : MaxResponseBufferSize;
             if (session is ServerTransportChannel { CanSendSerialized: true })
             {
                 sendStarted = true;
                 SendPreparedResponse(responseTask, processorId, startTime, session, null, maximumSize, key);
                 return;
             }
             WriteResponsePacket(responseTask, serializationBuffer, maximumSize);
             var bytesWritten = serializationBuffer.WrittenCount;
             packetBuffer = MemoryPool<byte>.Shared.Rent(bytesWritten);
             serializationBuffer.WrittenMemory.CopyTo(packetBuffer.Memory);
             sendStarted = true;
             SendPreparedResponse(responseTask, processorId, startTime, session, packetBuffer, bytesWritten, key);
         }
         catch (Exception ex)
         {
             GetLocalMetrics().ResponseErrors++;
             // If even the bounded error cannot be prepared, fail pending RPCs through
             // the captured connection; a replacement with the same ID must stay alive.
             try { session?.Dispose(); }
             catch { }
             try
             {
                 _logger.LogError(ex, "响应准备失败: 连接={ConnectionId}, 消息ID={MessageId}, 处理器={ProcessorId}",
                     responseTask.ConnectionId, responseTask.MessageId, processorId);
             }
             catch { }
         }
         finally
         {
             if (!sendStarted)
             {
                 try { packetBuffer?.Dispose(); }
                 finally { CompleteActiveSend(key); }
             }
         }
     }

     private void SendPreparedResponse(ResponseTask responseTask, int processorId, long startTime,
         IServerChannel session, IMemoryOwner<byte>? packetBuffer, int bytesWritten, object key)
     {
         CancellationTokenSource? timeout = null;
         Task<bool> send;
         try
         {
             if (packetBuffer == null)
                 send = SendSerializedResponseAsync((ServerTransportChannel)session, responseTask, bytesWritten);
             else
             {
                 timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
                 timeout.CancelAfter(_options.SendTimeout);
                 send = session.SendAsync(packetBuffer.Memory[..bytesWritten], timeout.Token);
             }
         }
         catch (Exception ex)
         {
             send = Task.FromException<bool>(ex);
         }

         if (send.IsCompleted)
             FinishResponse(send, responseTask, processorId, startTime, session, packetBuffer, timeout, key);
         else
             _ = AwaitResponseAsync(send, responseTask, processorId, startTime, session, packetBuffer, timeout, key);
     }

     private async Task AwaitResponseAsync(Task<bool> send, ResponseTask responseTask, int processorId, long startTime,
         IServerChannel session, IMemoryOwner<byte>? packetBuffer, CancellationTokenSource? timeout, object key)
     {
         await ((Task)send).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
         FinishResponse(send, responseTask, processorId, startTime, session, packetBuffer, timeout, key);
     }

     private void FinishResponse(Task<bool> send, ResponseTask responseTask, int processorId, long startTime,
         IServerChannel session, IMemoryOwner<byte>? packetBuffer, CancellationTokenSource? timeout, object key)
     {
         try
         {
             using var ownedPacket = packetBuffer;
             using var sendCancellation = timeout;
             var sent = false;
             try
             {
                 // 两条路径都只在实际发送完成后取结果并归还缓冲。
                 sent = send.GetAwaiter().GetResult() &&
                     !(timeout is { IsCancellationRequested: true } && !_shutdownCts.IsCancellationRequested);
             }
             finally
             {
                 if (!sent) session.Dispose();
             }
             if (_logger.IsEnabled(LogLevel.Debug))
                 _logger.LogDebug("[响应发送] 连接={ConnectionId}, 消息ID={MessageId}", responseTask.ConnectionId, responseTask.MessageId);

             if (sent)
             {
                 // 使用线程本地计数器（避免原子操作开销）
                 var metrics = GetLocalMetrics();
                 metrics.ResponsesSent++;

                 var processingTime = (Stopwatch.GetTimestamp() - startTime) * 1000 / Stopwatch.Frequency;
                 metrics.TotalSerializationTime += processingTime;

                 if (_logger.IsEnabled(LogLevel.Trace))
                     _logger.LogTrace("响应发送成功: 会话={SessionId}, 消息ID={MessageId}, 耗时={ProcessingTime}ms", responseTask.ConnectionId, responseTask.MessageId, processingTime);
             }
             else
             {
                 // 使用线程本地计数器（避免原子操作开销）
                 var metrics = GetLocalMetrics();
                 metrics.ResponseErrors++;

                 _logger.LogWarning("响应发送失败: 会话={SessionId}, 消息ID={MessageId}", responseTask.ConnectionId, responseTask.MessageId);
             }
         }
         catch (Exception ex)
         {
             // 使用线程本地计数器（避免原子操作开销）
             var metrics = GetLocalMetrics();
             metrics.ResponseErrors++;

             try
             {
                 _logger.LogError(ex, "响应处理失败: 连接={ConnectionId}, 消息ID={MessageId}, 处理器={ProcessorId}",
                     responseTask.ConnectionId,
                     responseTask.MessageId,
                     processorId);
             }
             catch { }
         }
         finally { CompleteActiveSend(key); }
    }

     // 内置 TCP 自带发送期限：把响应期限交给它合并成一个定时器，超时与失败都以 false 返回。
     private Task<bool> SendSerializedResponseAsync(ServerTransportChannel session, ResponseTask responseTask,
         int maximumSize)
         => session.SendSerializedAsync(writer => WriteResponsePacket(responseTask, writer, maximumSize),
             maximumSize, _shutdownCts.Token, _options.SendTimeout);

     private void WriteResponsePacket(ResponseTask responseTask, BoundedBufferWriter writer, int maximumSize)
     {
         writer.ResetLimit(maximumSize, checked(3 * maximumSize + 256));
         var header = new MessageHeader(MessageType.Response, string.Empty, string.Empty)
         {
             MessageId = responseTask.MessageId,
             ProtocolId = responseTask.ProtocolId,
             Flags = MessageFlags.None
         };
         WriteResponseHeader(header, writer);
         try
         {
             if (responseTask.Success && (responseTask.Result != null || responseTask.ProtocolId != 0))
             {
                 try { SerializeResponse(responseTask.Result, responseTask.ProtocolId, writer); }
                 catch (Exception ex) when (ex is not BufferLimitExceededException)
                 {
                     WriteErrorPacket(header,
                         new InvalidOperationException($"响应序列化失败: ProtocolId=0x{responseTask.ProtocolId:X4}", ex), writer);
                 }
             }
             else if (!responseTask.Success && responseTask.Exception != null)
                 WriteErrorPacket(header, responseTask.Exception, writer);
         }
         catch (BufferLimitExceededException)
         {
             // The fallback contains no original result, exception message or stack.
             WriteErrorPacket(header,
                 new PulseRemoteException("Response exceeds the maximum permitted size.", "RESPONSE_TOO_LARGE"), writer);
         }
     }

     private void WriteErrorPacket(MessageHeader header, Exception exception, BoundedBufferWriter writer)
     {
         writer.Clear();
         header.Type = MessageType.Error;
         header.Flags = MessageFlags.Error;
         WriteResponseHeader(header, writer);
         SerializeErrorResponse(exception, writer);
     }

     // 先预留 4 字节长度，再把头直接序列化进最终缓冲，最后回填长度。
     private static void WriteResponseHeader(MessageHeader header, BoundedBufferWriter writer)
     {
         var start = writer.WrittenCount;
         writer.GetSpan(sizeof(int));
         writer.Advance(sizeof(int));
         MemoryPackSerializer.Serialize(writer, header);
         BinaryPrimitives.WriteInt32LittleEndian(writer.WrittenSpan[start..], writer.WrittenCount - start - sizeof(int));
     }

     private void CompleteActiveSend(object key)
     {
         try { _responses.CompleteSend(key); }
         catch (Exception ex)
         {
             try { _logger.LogError(ex, "响应连接队列释放失败"); }
             catch { }
         }
         finally
         {
             DecrementActiveSends();
         }
     }

   /// <summary>
   /// 序列化成功响应
   /// </summary>
   private void SerializeResponse(object? result, ushort protocolId, BoundedBufferWriter buffer)
   {
       if (protocolId == 0)
       {
           throw new ArgumentException("响应消息缺少 ProtocolId。");
       }

       if (_responseSerializerRegistry is null ||
           !_responseSerializerRegistry.TryGetSerializer(protocolId, out var protocolSerializer))
       {
           throw new ArgumentException($"未找到响应序列化器: ProtocolId=0x{protocolId:X4}");
       }

       if (result is null && protocolSerializer is not INullResponseSerializer)
       {
           // 既有自定义/void serializer 未声明 typed-null 能力时保持空 payload，
           // 避免升级后首次把 null 传入其非空调用契约。
           return;
       }

       protocolSerializer.Serialize(result!, buffer);
   }

    /// <summary>
    /// 序列化错误响应
    /// </summary>
    /// <remarks>
    /// 使用与反向 Ask（服务端→客户端）错误回传路径相同的共享契约 <see cref="PulseRPC.Messaging.ErrorResponse"/>
    /// （见 <see cref="ServerTransportChannel"/> 与客户端 <c>TransportChannel.ProcessError</c>），
    /// 确保正向 RPC（客户端→服务端）的 <see cref="MessageType.Error"/> 响应能被客户端正确解析并转换为异常，
    /// 而不是让等待中的请求一直超时（见 §11 回归发现：两个方向此前各用一套互不兼容的错误负载类型）。
    /// </remarks>
    private void SerializeErrorResponse(Exception exception, BoundedBufferWriter buffer)
    {
        string? errorDetails;
        if (exception is PulseRemoteException remote)
        {
            // Remote details are opaque and may already contain a stack or sensitive data.
            // Do not forward them through a boundary that disables detailed errors.
            errorDetails = _options.IncludeStackTrace ? remote.ErrorDetails : null;
        }
        else
        {
            errorDetails = exception.GetType().FullName;
            if (_options.IncludeStackTrace && !string.IsNullOrEmpty(exception.StackTrace))
            {
                errorDetails = $"{errorDetails}\n{exception.StackTrace}";
            }
        }

        var errorResponse = PulseRPC.Messaging.ErrorResponse.Create(
            GetErrorCode(exception),
            exception.Message,
            errorDetails);

        // 序列化错误响应
        var serializer = GetCachedSerializer("__error__");
        serializer.Serialize(buffer, errorResponse);

    }

     /// <summary>
     /// 获取缓存的序列化器
     /// </summary>
     [MethodImpl(MethodImplOptions.AggressiveInlining)]
     private ISerializer GetCachedSerializer(string cacheKey)
     {
         return _serializerCache.GetOrAdd(cacheKey, static (key, provider) => provider.Create(MethodType.Unary, null), _serializerProvider);
     }

     /// <summary>
     /// 获取错误代码
     /// </summary>
     private static string GetErrorCode(Exception exception)
     {
         return exception switch
         {
             PulseRemoteException remote => remote.ErrorCode ?? "REMOTE_ERROR",
             ActorLeaseFencingException => "ACTOR_LEASE_FENCED",
             RpcAdmissionException => "SERVER_BUSY",
             ArgumentNullException => "NULL_ARGUMENT",
             ArgumentException => "INVALID_ARGUMENT",
             InvalidOperationException => "INVALID_OPERATION",
             NotImplementedException => "NOT_IMPLEMENTED",
             TimeoutException => "TIMEOUT",
             UnauthorizedAccessException => "UNAUTHORIZED",
             _ => "INTERNAL_ERROR"
         };
     }

     public void Dispose()
     {
         Task disposeTask;
         lock (_lifecycleLock)
         {
             if (_disposeTask is null)
             {
                 Volatile.Write(ref _disposeState, 1);
                 _disposeTask = DisposeCoreAsync();
             }

             disposeTask = _disposeTask;
         }

         disposeTask.GetAwaiter().GetResult();
     }

     private async Task DisposeCoreAsync()
     {
         // Ensure _disposeTask is published before Stop can invoke external cancellation callbacks.
         await Task.Yield();
         try
         {
             await StopAsync().ConfigureAwait(false);
         }
         finally
         {
             _shutdownCts.Dispose();
             _serializerCache.Clear();
         }
     }
}

/// <summary>
/// 线程本地性能指标（避免原子操作开销）
/// </summary>
internal sealed class ProcessorMetrics
{
    public long ResponsesSent;
    public long ResponseErrors;
    public long TotalSerializationTime;
}

/// <summary>
/// 响应任务结构
/// </summary>
internal readonly struct ResponseTask
{
    public readonly string ConnectionId;
    public readonly Guid MessageId;
    public readonly string ServiceName;
    public readonly string MethodName;
    public readonly ushort ProtocolId;
    public readonly object? Result;
    public readonly bool Success;
    public readonly Exception? Exception;
    public readonly DateTime ResponseTime;
    public readonly IServerChannel? ExpectedChannel;

    public ResponseTask(
        string connectionId,
        Guid messageId,
        string serviceName,
        string methodName,
        ushort protocolId,
        object? result,
        bool success,
        Exception? exception,
        DateTime responseTime,
        IServerChannel? expectedChannel = null)
    {
        ConnectionId = connectionId;
        MessageId = messageId;
        ServiceName = serviceName;
        MethodName = methodName;
        ProtocolId = protocolId;
        Result = result;
        Success = success;
        Exception = exception;
        ResponseTime = responseTime;
        ExpectedChannel = expectedChannel;
    }
}

internal sealed class ResponseProcessorSettings
{
    public int ProcessorThreadCount { get; set; } = Math.Max(1, Environment.ProcessorCount / 2);
    public int ChannelCapacity { get; set; } = 50000;
    public bool IncludeStackTrace { get; set; }
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 每连接允许同时在飞的响应发送数（= 服务端 MaxConcurrentMessagesPerConnection）。
    /// 网关玩家连接保持 1（等价于单活跃发送者）；节点多路复用连接调大以允许响应流水。
    /// </summary>
    public int MaxConcurrentMessagesPerConnection { get; set; } = 1;
}
