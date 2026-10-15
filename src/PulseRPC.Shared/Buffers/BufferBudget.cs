using System.Buffers;

namespace PulseRPC.Shared.Buffers;

// Runtime-owned active capacity, not payload length or a process-wide pool.
internal sealed class BufferBudget
{
    private long _usedBytes;
    public long Limit { get; }
    public long UsedBytes => Interlocked.Read(ref _usedBytes);

    public BufferBudget(long limit)
    {
        if (limit < 0) throw new ArgumentOutOfRangeException(nameof(limit));
        Limit = limit;
    }

    public bool TryReserve(int capacity)
    {
        if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        while (true)
        {
            var used = UsedBytes;
            if (capacity > (Limit == 0 ? long.MaxValue : Limit) - used) return false;
            if (Interlocked.CompareExchange(ref _usedBytes, used + capacity, used) == used) return true;
        }
    }

    public void Release(int capacity) => Interlocked.Add(ref _usedBytes, -capacity);
}

internal sealed class BufferBudgetExceededException : InvalidOperationException
{
    public BufferBudgetExceededException() : base("Active buffer capacity budget exhausted.") { }
}

internal sealed class BufferLimitExceededException : InvalidOperationException
{
    public BufferLimitExceededException() : base("Serialized message exceeds its size limit.") { }
}

// Exactly one owner releases capacity after the last consumer (including actual I/O) finishes.
internal sealed class OwnedBuffer : IMemoryOwner<byte>
{
    private byte[]? _array;
    private readonly BufferBudget? _budget;
    private readonly ArrayPool<byte>? _pool;
    public byte[] Array => _array ?? throw new ObjectDisposedException(nameof(OwnedBuffer));
    public Memory<byte> Memory => Array;
    public int Capacity => Array.Length;

    private OwnedBuffer(byte[] array, BufferBudget? budget, ArrayPool<byte>? pool)
    {
        _array = array;
        _budget = budget;
        _pool = pool;
    }

    public static OwnedBuffer Rent(int length, BufferBudget? budget = null, ArrayPool<byte>? pool = null)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        // ArrayPool only promises Length >= minimumLength. With a hard budget we must
        // know capacity BEFORE allocation, so use exact arrays rather than guessing buckets.
        if (pool != null && (budget == null || budget.Limit == 0))
        {
            var rented = pool.Rent(length);
            if (budget != null && !budget.TryReserve(rented.Length))
            {
                pool.Return(rented);
                throw new BufferBudgetExceededException();
            }
            try { return new OwnedBuffer(rented, budget, pool); }
            catch
            {
                try { pool.Return(rented); }
                finally { budget?.Release(rented.Length); }
                throw;
            }
        }

        if (budget != null && !budget.TryReserve(length)) throw new BufferBudgetExceededException();
        try { return new OwnedBuffer(new byte[length], budget, null); }
        catch
        {
            budget?.Release(length);
            throw;
        }
    }

    public bool TryDispose()
    {
        var array = Interlocked.Exchange(ref _array, null);
        if (array == null) return false;
        try { _pool?.Return(array); }
        finally { _budget?.Release(array.Length); }
        return true;
    }

    public void Dispose() => TryDispose();
}
