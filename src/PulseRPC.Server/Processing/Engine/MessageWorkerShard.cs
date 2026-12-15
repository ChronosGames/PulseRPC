using System.Diagnostics;
using Microsoft.Extensions.Logging;
using PulseRPC.Diagnostics;
using PulseRPC.Server.Processing.Memory;
using PulseRPC.Shared;

namespace PulseRPC.Server.Processing.Engine;

/// <summary>Bounded ingress with round-robin connection lanes and bounded execution.</summary>
internal sealed class MessageWorkerShard : IAsyncDisposable
{
    private enum ShardState { Running, Stopping, Stopped }

    private sealed class ConnectionLane
    {
        internal readonly object Key;
        internal readonly Queue<MessageSlot> Pending = new();
        internal int Active;
        internal long Bytes;
        internal bool Ready;
        internal ConnectionLane(object key) => Key = key;
    }

    private sealed class Execution(MessageWorkerShard shard, MessageSlot slot, ConnectionLane lane)
        : IThreadPoolWorkItem
    {
        private MessageSlot _slot = slot;
        private ConnectionLane? _lane = lane;

        public void Execute()
        {
            // Admission/completion may run in a caller's context. Every handler starts in the shard context.
            if (shard._executionContext is { } context)
                ExecutionContext.Run(context, static state => ((Execution)state!).Start(), this);
            else Start();
        }

        private void Start()
        {
            var ownedSlot = _slot;
            var ownedLane = _lane!;
            _slot = default;
            _lane = null;
            _ = shard.ProcessSlotAsync(ownedSlot, ownedLane);
        }
    }

    private readonly string _shardId;
    private readonly int _capacity;
    private readonly int _maxConcurrency;
    private readonly int _maxConcurrencyPerConnection;
    private readonly int _maxQueuedPerConnection;
    private readonly long _maxBytes;
    private readonly long _maxBytesPerConnection;
    private readonly Action<MessageSlot, Exception>? _rejectionHandler;
    private readonly Func<MessageSlot, CancellationToken, ValueTask> _messageHandler;
    private readonly Action<MessageSlot> _messageFinalizer;
    private readonly ILogger _logger;
    private readonly IRuntimeQueueMetricsRegistration _queueMetrics;
    private readonly Dictionary<object, ConnectionLane> _lanes = new();
    private readonly Queue<ConnectionLane> _ready = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _lifecycleLock = new();
    private readonly ExecutionContext? _executionContext;
    private readonly TaskCompletionSource _executionsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _disposeTask;
    private volatile ShardState _state;
    private int _queued;
    private int _inFlight;
    private long _pendingBytes;
    private long _processed;
    private long _dropped;

    public MessageWorkerShard(string shardId, int capacity,
        Func<MessageSlot, CancellationToken, ValueTask> messageHandler,
        Action<MessageSlot> messageFinalizer, ILogger logger,
        int maxConcurrency = 1, int maxConcurrencyPerConnection = 1,
        int maxQueuedPerConnection = 0, long maxPendingBytes = 0,
        long maxPendingBytesPerConnection = 0, Action<MessageSlot, Exception>? rejectionHandler = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shardId);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrencyPerConnection, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(maxQueuedPerConnection);
        ArgumentOutOfRangeException.ThrowIfNegative(maxPendingBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(maxPendingBytesPerConnection);
        _shardId = shardId;
        _capacity = capacity;
        _maxConcurrency = maxConcurrency;
        _maxConcurrencyPerConnection = Math.Min(maxConcurrencyPerConnection, maxConcurrency);
        _maxQueuedPerConnection = maxQueuedPerConnection;
        _maxBytes = maxPendingBytes;
        _maxBytesPerConnection = maxPendingBytesPerConnection;
        _rejectionHandler = rejectionHandler;
        _messageHandler = messageHandler ?? throw new ArgumentNullException(nameof(messageHandler));
        _messageFinalizer = messageFinalizer ?? throw new ArgumentNullException(nameof(messageFinalizer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _queueMetrics = RuntimeQueueMetrics.Register("message-engine.shard", shardId, capacity, () => QueueDepth);
        _executionContext = ExecutionContext.Capture();
    }

    public string ShardId => _shardId;
    public int Capacity => _capacity;
    public int QueueDepth => Volatile.Read(ref _queued);
    public double Utilization => (double)QueueDepth / _capacity;
    public bool IsRunning => _state == ShardState.Running;
    public long ProcessedCount => Interlocked.Read(ref _processed);
    public long DroppedCount => Interlocked.Read(ref _dropped);
    public CancellationToken ShutdownToken => _shutdown.Token;
    internal int InFlightCount => Volatile.Read(ref _inFlight);
    internal long PendingBytes => Interlocked.Read(ref _pendingBytes);

    public bool TryEnqueue(MessageSlot slot)
    {
        lock (_lifecycleLock)
        {
            if (_state != ShardState.Running) return false;
            object key = slot.ConnectionLease ?? (object?)slot.ConnectionId ?? string.Empty;
            _lanes.TryGetValue(key, out var lane);
            var bytes = slot.Payload.Length;
            if (_queued >= _capacity ||
                (_maxQueuedPerConnection > 0 && lane?.Pending.Count >= _maxQueuedPerConnection) ||
                (_maxBytes > 0 && bytes > _maxBytes - _pendingBytes) ||
                (_maxBytesPerConnection > 0 && bytes > _maxBytesPerConnection - (lane?.Bytes ?? 0)))
            {
                _queueMetrics.RecordRejectedEnqueue();
                return false;
            }
            // Physical connection generations must never share a lane with replacements.
            if (lane is null)
                _lanes.Add(key, lane = new ConnectionLane(key));
            lane.Pending.Enqueue(slot);
            lane.Bytes += bytes;
            _pendingBytes += bytes;
            _queued++;
            MakeReady(lane);
            _queueMetrics.Observe();
            ScheduleReady();
            return true;
        }
    }

    // All queue, lane and lifecycle transitions take place under _lifecycleLock.
    private void MakeReady(ConnectionLane lane)
    {
        if (_state == ShardState.Running && !lane.Ready && lane.Pending.Count > 0 && lane.Active < _maxConcurrencyPerConnection)
        {
            lane.Ready = true;
            _ready.Enqueue(lane);
        }
    }

    private void ScheduleReady()
    {
        while (_state == ShardState.Running && _inFlight < _maxConcurrency && _ready.Count > 0)
        {
            var lane = _ready.Dequeue();
            lane.Ready = false;
            var slot = lane.Pending.Dequeue();
            _queued--;
            _inFlight++;
            lane.Active++;
            MakeReady(lane);
            _queueMetrics.Observe();
            // Reserve ownership before publishing; no user code runs on the admitting thread.
            ThreadPool.UnsafeQueueUserWorkItem(new Execution(this, slot, lane), preferLocal: false);
        }
    }

    private void CompleteExecution(ConnectionLane lane, int bytes)
    {
        lock (_lifecycleLock)
        {
            _inFlight--;
            lane.Active--;
            lane.Bytes -= bytes;
            _pendingBytes -= bytes;
            if (lane.Active == 0 && lane.Pending.Count == 0) _lanes.Remove(lane.Key);
            else MakeReady(lane);
            ScheduleReady();
            if (_state == ShardState.Stopping && _inFlight == 0) _executionsDrained.TrySetResult();
        }
    }

    private void DropBacklog()
    {
        List<MessageSlot> dropped;
        lock (_lifecycleLock)
        {
            dropped = new List<MessageSlot>(_queued);
            foreach (var lane in _lanes.Values)
            {
                while (lane.Pending.TryDequeue(out var slot))
                {
                    lane.Bytes -= slot.Payload.Length;
                    _pendingBytes -= slot.Payload.Length;
                    dropped.Add(slot);
                }
                lane.Ready = false;
            }
            _ready.Clear();
            _queued = 0;
            foreach (var key in _lanes.Where(pair => pair.Value.Active == 0).Select(pair => pair.Key).ToArray())
                _lanes.Remove(key);
            _queueMetrics.Observe();
        }
        foreach (var slot in dropped)
        {
            Interlocked.Increment(ref _dropped);
            FinalizeSlot(slot);
        }
    }

    private Task ProcessSlotAsync(MessageSlot slot, ConnectionLane lane)
    {
        CancellationTokenSource? deadlineCts = null;
        var handlerToken = CancellationToken.None;
        var pending = false;

        try
        {
            handlerToken = slot.ConnectionLease?.CancellationToken ?? _shutdown.Token;
            if (_state != ShardState.Running || slot.ConnectionLease is { IsActive: false }
                || handlerToken.IsCancellationRequested)
            {
                Interlocked.Increment(ref _dropped);
                return Task.CompletedTask;
            }

            var timeoutMs = slot.Header?.TimeoutMs ?? 0;
            if (timeoutMs > 0)
            {
                var remainingMs = timeoutMs - Stopwatch.GetElapsedTime(slot.EnqueueTime).TotalMilliseconds;
                if (remainingMs <= 0)
                {
                    Interlocked.Increment(ref _dropped);
                    _rejectionHandler?.Invoke(slot, new TimeoutException("Request deadline expired while queued."));
                    return Task.CompletedTask;
                }

                deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(handlerToken);
                deadlineCts.CancelAfter(TimeSpan.FromMilliseconds(remainingMs));
                handlerToken = deadlineCts.Token;
            }

            var handling = _messageHandler(slot, handlerToken);
            if (!handling.IsCompletedSuccessfully)
            {
                pending = true;
                return AwaitHandlerAsync(handling, slot, lane, handlerToken, deadlineCts);
            }
            handling.GetAwaiter().GetResult();
            Interlocked.Increment(ref _processed);
        }
        catch (Exception ex) { RecordFailure(slot, handlerToken, ex); }
        finally
        {
            if (!pending) FinishSlot(slot, lane, deadlineCts);
        }
        return Task.CompletedTask;
    }

    private async Task AwaitHandlerAsync(ValueTask handling, MessageSlot slot, ConnectionLane lane,
        CancellationToken handlerToken, CancellationTokenSource? deadlineCts)
    {
        try
        {
            await handling.ConfigureAwait(false);
            Interlocked.Increment(ref _processed);
        }
        catch (Exception ex) { RecordFailure(slot, handlerToken, ex); }
        finally { FinishSlot(slot, lane, deadlineCts); }
    }

    private void RecordFailure(MessageSlot slot, CancellationToken handlerToken, Exception ex)
    {
        Interlocked.Increment(ref _dropped);
        if (ex is OperationCanceledException && handlerToken.IsCancellationRequested) return;
        try
        {
            _logger.LogWarning(ex,
                "消息 shard 处理失败: ShardId={ShardId}, MessageId={MessageId}",
                _shardId,
                slot.MessageId);
        }
        catch { }
    }

    private void FinishSlot(MessageSlot slot, ConnectionLane lane, CancellationTokenSource? deadlineCts)
    {
        deadlineCts?.Dispose();
        FinalizeSlot(slot);
        CompleteExecution(lane, slot.Payload.Length);
    }

    private void FinalizeSlot(MessageSlot slot)
    {
        try
        {
            slot.PayloadOwner?.Dispose();
        }
        catch (Exception ex)
        {
            try
            {
                _logger.LogError(ex,
                    "归还消息载荷失败: ShardId={ShardId}, MessageId={MessageId}",
                    _shardId,
                    slot.MessageId);
            }
            catch { }
        }

        try
        {
            _messageFinalizer(slot);
        }
        catch (Exception ex)
        {
            try
            {
                _logger.LogError(ex,
                    "执行消息终结清理失败: ShardId={ShardId}, MessageId={MessageId}",
                    _shardId,
                    slot.MessageId);
            }
            catch { }
        }

        try
        {
            slot.ConnectionLease?.Release();
        }
        catch (Exception ex)
        {
            try
            {
                _logger.LogError(ex,
                    "释放连接消息租约失败: ShardId={ShardId}, MessageId={MessageId}",
                    _shardId,
                    slot.MessageId);
            }
            catch { }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifecycleLock)
        {
            if (_disposeTask == null)
            {
                _state = ShardState.Stopping;
                if (_inFlight == 0) _executionsDrained.TrySetResult();
                _disposeTask = DisposeCoreAsync();
            }

            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        // Publish the shared disposal task before invoking finalizers or cancellation callbacks.
        await Task.Yield();
        try
        {
            var cancellation = _shutdown.CancelAsync();
            // A cancellation callback can depend on queued payload cleanup, so do not await it first.
            DropBacklog();
            await cancellation.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SafeLog(() => _logger.LogError(
                ex,
                "取消消息 shard 时回调异常: ShardId={ShardId}",
                _shardId));
        }

        await _executionsDrained.Task.ConfigureAwait(false);
        _queueMetrics.Dispose();
        _shutdown.Dispose();
        _state = ShardState.Stopped;
    }

    private static void SafeLog(Action logAction)
    {
        try
        {
            logAction();
        }
        catch
        {
            // Payload, lease, worker and queue cleanup must not depend on a logger provider.
        }
    }
}
