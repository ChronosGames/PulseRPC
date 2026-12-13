using System.Threading.Channels;

namespace PulseRPC.Server.Processing.Pipeline;

/// <summary>
/// Bounded queued and in-flight responses. Each connection (lane) may keep up to
/// <c>perConnectionLimit</c> sends in flight concurrently (= MaxConcurrentMessagesPerConnection):
/// a gateway player connection stays at 1 (single active sender), a node multiplexing connection
/// pipelines. Multiplexed TCP responses can be sent directly by the worker after reserving a slot
/// (<see cref="TryBeginDirectSend"/>); the pump drains serial connections, non-TCP channels and overflow.
/// </summary>
internal sealed class ResponseQueue
{
    private sealed class Lane(object key)
    {
        internal readonly object Key = key;
        internal Queue<ResponseTask>? Pending;
        internal int PendingCount => Pending?.Count ?? 0;
        // 在飞发送数（worker 直送 + 泵），受 _perConnectionLimit 约束。
        internal int InFlight;
        // 已写入 _ready、等待泵领取的待发帧数。不变量：ReadyTokens <= Pending.Count 且 InFlight + ReadyTokens <= _perConnectionLimit。
        internal int ReadyTokens;
    }

    private readonly object _gate = new();
    private readonly Dictionary<object, Lane> _lanes = new();
    private readonly Channel<Lane> _ready;
    private readonly int _capacity;
    private readonly int _laneCapacity;
    private readonly int _perConnectionLimit;
    private TaskCompletionSource? _capacityChanged;
    private bool _completed;
    private int _count;

    internal ResponseQueue(int capacity, int perConnectionLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(perConnectionLimit, 1);
        _capacity = capacity;
        _laneCapacity = Math.Min(64, Math.Max(1, capacity / 2));
        // 每连接在飞上限不超过车道容量，保证排队背压仍然生效。
        _perConnectionLimit = Math.Min(perConnectionLimit, _laneCapacity);
        _ready = Channel.CreateBounded<Lane>(capacity);
    }

    internal int Count => Volatile.Read(ref _count);

    /// <summary>
    /// Worker 直送：当该连接没有排队积压且名额未满时，占用一个每连接名额并返回 true。
    /// 调用方负责在发送结束后调用 <see cref="CompleteSend"/> 归还名额。
    /// </summary>
    internal bool TryBeginDirectSend(ResponseTask response, out object key)
    {
        lock (_gate)
        {
            key = response.ExpectedChannel ?? (object)response.ConnectionId;
            if (_completed || _count == _capacity) return false;
            if (_lanes.TryGetValue(key, out var lane))
            {
                // 有排队积压（Pending）则不抢在其前面直送；名额已满则等现有发送完成。
                if (lane.PendingCount > 0 || lane.InFlight >= _perConnectionLimit)
                    return false;
            }
            else
                _lanes.Add(key, lane = new Lane(key));
            lane.InFlight++;
            _count++;
            return true;
        }
    }

    internal bool TryWrite(ResponseTask response)
    {
        lock (_gate) return Publish(response);
    }

    internal async ValueTask WriteAsync(ResponseTask response, CancellationToken token)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_completed) throw new ChannelClosedException();
                if (Publish(response)) return;
                _capacityChanged ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                changed = _capacityChanged.Task;
            }
            await changed.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private bool Publish(ResponseTask response)
    {
        // The caller holds _gate: reserve global and connection capacity together.
        if (_completed || _count == _capacity) return false;
        object key = response.ExpectedChannel ?? (object)response.ConnectionId;
        if (_lanes.TryGetValue(key, out var lane))
        {
            if (lane.PendingCount + lane.InFlight >= _laneCapacity) return false;
        }
        else
            _lanes.Add(key, lane = new Lane(key));
        (lane.Pending ??= new Queue<ResponseTask>()).Enqueue(response);
        _count++;
        Schedule(lane);
        return true;
    }

    // 在名额与待发允许的范围内，把 lane 写入 _ready 供泵领取（可生成多个令牌以支持多路复用）。
    private void Schedule(Lane lane)
    {
        while (lane.ReadyTokens < lane.PendingCount && lane.InFlight + lane.ReadyTokens < _perConnectionLimit)
        {
            if (!_ready.Writer.TryWrite(lane)) break;
            lane.ReadyTokens++;
        }
    }

    internal async ValueTask<(ResponseTask Response, object Key)> ReadAsync(CancellationToken token)
    {
        var lane = await _ready.Reader.ReadAsync(token).ConfigureAwait(false);
        lock (_gate)
        {
            lane.ReadyTokens--;
            lane.InFlight++;
            var response = lane.Pending!.Dequeue();
            return (response, lane.Key);
        }
    }

    internal void CompleteSend(object key)
    {
        lock (_gate)
        {
            var lane = _lanes[key];
            lane.InFlight--;
            _count--;
            if (lane.PendingCount == 0 && lane.InFlight == 0 && lane.ReadyTokens == 0)
                _lanes.Remove(key);
            else if (!_completed)
                Schedule(lane);
            NotifyCapacityChanged();
        }
    }

    internal void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            _ready.Writer.TryComplete();
            NotifyCapacityChanged();
        }
    }

    // Called only after every sender has finished.
    internal void Clear()
    {
        lock (_gate)
        {
            while (_ready.Reader.TryRead(out _)) { }
            _lanes.Clear();
            _count = 0;
            NotifyCapacityChanged();
        }
    }

    private void NotifyCapacityChanged()
    {
        _capacityChanged?.TrySetResult();
        _capacityChanged = null;
    }
}
