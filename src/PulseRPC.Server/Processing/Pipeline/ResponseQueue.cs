using System.Threading.Channels;

namespace PulseRPC.Server.Processing.Pipeline;

/// <summary>Bounded queued and active responses; a connection owns at most one active sender.</summary>
internal sealed class ResponseQueue
{
    private sealed class Lane(object key)
    {
        internal readonly object Key = key;
        internal readonly Queue<ResponseTask> Pending = new();
        internal bool Active;
    }

    private readonly object _gate = new();
    private readonly Dictionary<object, Lane> _lanes = new();
    private readonly Channel<Lane> _ready;
    private readonly int _capacity;
    private readonly int _laneCapacity;
    private TaskCompletionSource? _capacityChanged;
    private bool _completed;
    private int _count;

    internal ResponseQueue(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
        _laneCapacity = Math.Min(64, Math.Max(1, capacity / 2));
        _ready = Channel.CreateBounded<Lane>(capacity);
    }

    internal int Count => Volatile.Read(ref _count);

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
            if (lane.Pending.Count + (lane.Active ? 1 : 0) >= _laneCapacity) return false;
        }
        else
            _lanes.Add(key, lane = new Lane(key));
        lane.Pending.Enqueue(response);
        _count++;
        if (!lane.Active && lane.Pending.Count == 1)
            _ready.Writer.TryWrite(lane);
        return true;
    }

    internal async ValueTask<(ResponseTask Response, object Key)> ReadAsync(CancellationToken token)
    {
        var lane = await _ready.Reader.ReadAsync(token).ConfigureAwait(false);
        lock (_gate)
        {
            lane.Active = true;
            var response = lane.Pending.Dequeue();
            return (response, lane.Key);
        }
    }

    internal void CompleteSend(object key)
    {
        lock (_gate)
        {
            var lane = _lanes[key];
            lane.Active = false;
            _count--;
            if (lane.Pending.Count == 0)
                _lanes.Remove(key);
            else if (!_completed)
                _ready.Writer.TryWrite(lane);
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
