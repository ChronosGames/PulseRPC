using System.Buffers;

namespace PulseRPC.Shared.Buffers;

internal sealed class BoundedBufferWriter : IBufferWriter<byte>, IDisposable
{
    private readonly BufferBudget? _budget;
    private readonly int _capacityCeiling;
    private readonly int _prefixLength;
    private readonly ArrayPool<byte>? _pool;
    private int _maxBufferCapacity;
    private int _limit;
    private OwnedBuffer? _buffer;
    private bool _disposed;

    public int WrittenCount { get; private set; }
    public int Capacity => _buffer?.Capacity ?? 0;
    private int PayloadCapacity => _buffer == null ? 0 : _buffer.Capacity - _prefixLength;
    public ReadOnlyMemory<byte> WrittenMemory => _buffer == null
        ? ReadOnlyMemory<byte>.Empty : _buffer.Memory.Slice(_prefixLength, WrittenCount);
    public Span<byte> WrittenSpan => _buffer == null
        ? Span<byte>.Empty : _buffer.Memory.Span.Slice(_prefixLength, WrittenCount);

    public BoundedBufferWriter(int maxCapacity, BufferBudget? budget = null, int? maxBufferCapacity = null,
        int prefixLength = 0, ArrayPool<byte>? pool = null)
    {
        if (maxCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(maxCapacity));
        _maxBufferCapacity = maxBufferCapacity ?? maxCapacity;
        if (_maxBufferCapacity < maxCapacity) throw new ArgumentOutOfRangeException(nameof(maxBufferCapacity));
        _capacityCeiling = _maxBufferCapacity;
        _limit = maxCapacity;
        _budget = budget;
        if (prefixLength < 0 || prefixLength > int.MaxValue - _maxBufferCapacity)
            throw new ArgumentOutOfRangeException(nameof(prefixLength));
        _prefixLength = prefixLength;
        _pool = pool;
    }

    public void ResetLimit(int limit, int? maxBufferCapacity = null)
    {
        ThrowIfDisposed();
        var physicalLimit = maxBufferCapacity ?? _maxBufferCapacity;
        if (physicalLimit <= 0 || physicalLimit > _capacityCeiling)
            throw new ArgumentOutOfRangeException(nameof(maxBufferCapacity));
        if (limit < WrittenCount || limit <= 0 || limit > physicalLimit)
            throw new ArgumentOutOfRangeException(nameof(limit));
        _maxBufferCapacity = physicalLimit;
        _limit = limit;
    }

    public void Advance(int count)
    {
        ThrowIfDisposed();
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count > _limit - WrittenCount) throw new BufferLimitExceededException();
        if (count > Math.Min(PayloadCapacity, _maxBufferCapacity) - WrittenCount) throw new ArgumentOutOfRangeException(nameof(count));
        WrittenCount += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        ThrowIfDisposed();
        if (sizeHint < 0) throw new ArgumentOutOfRangeException(nameof(sizeHint));
        sizeHint = Math.Max(1, sizeHint);
        // MemoryPack may request worst-case UTF-8 space and Advance fewer actual bytes.
        // Logical wire size and physical scratch capacity are deliberately distinct.
        if (sizeHint > _maxBufferCapacity - WrittenCount) throw new BufferLimitExceededException();
        if (sizeHint > PayloadCapacity - WrittenCount)
        {
            var capacity = (int)Math.Min(_maxBufferCapacity,
                Math.Max((long)WrittenCount + sizeHint, Math.Max(256L, 2L * PayloadCapacity)));
            var replacement = OwnedBuffer.Rent(checked(capacity + _prefixLength), _budget, _pool);
            try { WrittenMemory.CopyTo(replacement.Memory.Slice(_prefixLength)); }
            catch { replacement.Dispose(); throw; }
            var previous = _buffer;
            _buffer = replacement;
            previous?.Dispose();
        }
        return _buffer!.Memory.Slice(_prefixLength + WrittenCount, Math.Min(PayloadCapacity, _maxBufferCapacity) - WrittenCount);
    }

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public void Clear()
    {
        ThrowIfDisposed();
        WrittenSpan.Clear();
        WrittenCount = 0;
    }

    // Capacity stays charged to the same budget until the new owner finishes actual I/O.
    public OwnedBuffer DetachBuffer()
    {
        ThrowIfDisposed();
        var buffer = _buffer ?? throw new InvalidOperationException("Writer has no buffer to transfer.");
        _buffer = null;
        WrittenCount = 0;
        return buffer;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(BoundedBufferWriter));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _buffer?.Dispose();
        _buffer = null;
        WrittenCount = 0;
    }
}
