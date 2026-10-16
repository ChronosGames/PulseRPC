using System.Buffers;
using PulseRPC.Shared.Buffers;
using Xunit;

namespace PulseRPC.Server.Tests.Transport;

public sealed class BufferBudgetTests
{
    [Fact]
    public void WriterPrefix_MustCountItsPhysicalCapacityWithoutExposingItAsPayload()
    {
        var budget = new BufferBudget(74);
        using var writer = new BoundedBufferWriter(64, budget, prefixLength: 10);
        writer.Write(new byte[] { 1, 2, 3 });
        Assert.Equal(74, writer.Capacity);
        Assert.Equal(writer.Capacity, budget.UsedBytes);
        Assert.Equal(3, writer.WrittenCount);
        Assert.Equal(new byte[] { 1, 2, 3 }, writer.WrittenMemory.ToArray());
        using var owner = writer.DetachBuffer();
        Assert.Equal(74, owner.Capacity);
        Assert.Equal(new byte[] { 1, 2, 3 }, owner.Memory.Slice(10, 3).ToArray());
        Assert.Equal(0, writer.Capacity);
        Assert.Equal(0, writer.WrittenCount);
    }

    [Fact]
    public void WriterGrowth_PoolReturnFailureMustNotLoseTheReplacementOwner()
    {
        var budget = new BufferBudget(0);
        var pool = new OversizedArrayPool { FailReturn = true };
        var writer = new BoundedBufferWriter(8192, budget, pool: pool);
        writer.Write(new byte[] { 1, 2, 3 });
        Assert.Throws<InvalidOperationException>(() => writer.GetMemory(writer.Capacity));
        try
        {
            Assert.Equal(writer.Capacity, budget.UsedBytes);
            Assert.Equal(new byte[] { 1, 2, 3 }, writer.WrittenMemory.ToArray());
        }
        finally { Assert.Throws<InvalidOperationException>(writer.Dispose); }
        Assert.Equal(pool.RentCalls, pool.ReturnCalls);
        Assert.Equal(0, budget.UsedBytes);
    }

    [Fact]
    public void DetachedWriter_MustTransferCapacityWithoutClearingOrReleasingInFlightData()
    {
        var budget = new BufferBudget(2048);
        using var writer = new BoundedBufferWriter(1024, budget);
        writer.Write(new byte[] { 1, 2, 3, 4 });
        var memory = writer.WrittenMemory;
        var detach = typeof(BoundedBufferWriter).GetMethod("DetachBuffer");
        Assert.NotNull(detach);
        using var owner = Assert.IsType<OwnedBuffer>(detach.Invoke(writer, null));
        Assert.Equal(owner.Capacity, budget.UsedBytes);
        Assert.Equal(0, writer.WrittenCount);
        Assert.Equal(0, writer.Capacity);
        writer.Write(new byte[] { 9, 8, 7 });
        writer.Clear();
        writer.Dispose();
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, memory.ToArray());
        Assert.Equal(owner.Capacity, budget.UsedBytes);
        owner.Dispose();
        Assert.Equal(0, budget.UsedBytes);
    }

    [Fact]
    public void SharedBudget_MultipleOwnersMustAccountForAggregateCapacity()
    {
        var budget = new BufferBudget(128);
        var first = OwnedBuffer.Rent(96, budget);
        try
        {
            Assert.Equal(128, budget.Limit);
            Assert.Equal(96, budget.UsedBytes);
            Assert.Throws<BufferBudgetExceededException>(() => OwnedBuffer.Rent(64, budget));
            Assert.Equal(96, budget.UsedBytes);
        }
        finally { first.Dispose(); }

        Assert.Equal(0, budget.UsedBytes);
        using (var next = OwnedBuffer.Rent(64, budget))
        {
            Assert.Equal(64, budget.UsedBytes);
            Assert.Equal(64, next.Capacity);
        }
        Assert.Equal(0, budget.UsedBytes);
    }

    [Fact]
    public void HardBudget_MustKeepPoolingAndChargeTheArrayThatActuallyCameBack()
    {
        // A hard quota must not turn every frame into a fresh GC allocation: rent first,
        // charge the real pooled length, and hand a rejected array straight back.
        var budget = new BufferBudget(2048);
        var pool = new OversizedArrayPool();
        var owner = OwnedBuffer.Rent(32, budget, pool);
        try
        {
            Assert.Equal(1, pool.RentCalls);
            Assert.Equal(1032, owner.Capacity);
            Assert.Equal(owner.Capacity, owner.Array.Length);
            Assert.Equal(owner.Capacity, budget.UsedBytes);
            owner.Memory.Span[0] = 0x5A;
            Assert.Equal((byte)0x5A, owner.Array[0]);

            Assert.Throws<BufferBudgetExceededException>(() => OwnedBuffer.Rent(1017, budget, pool));
            Assert.Equal(2, pool.RentCalls);
            Assert.Equal(1, pool.ReturnCalls);
            Assert.Equal(1032, budget.UsedBytes);
        }
        finally { owner.Dispose(); }

        owner.Dispose();
        Assert.Equal(2, pool.ReturnCalls);
        Assert.Equal(0, budget.UsedBytes);
    }

    [Fact]
    public void HardBudget_WithoutPoolMustRejectBeforeAllocatingTheExactArray()
    {
        var budget = new BufferBudget(64);
        using var owner = OwnedBuffer.Rent(32, budget);

        Assert.Equal(32, owner.Capacity);
        Assert.Throws<BufferBudgetExceededException>(() => OwnedBuffer.Rent(33, budget));
        Assert.Equal(32, budget.UsedBytes);
    }

    [Fact]
    public void UnboundedBudget_MustChargeActualPoolCapacityAndReturnOnlyOnce()
    {
        var budget = new BufferBudget(0);
        var pool = new OversizedArrayPool();
        var owner = OwnedBuffer.Rent(17, budget, pool);

        Assert.Equal(1, pool.RentCalls);
        Assert.True(owner.Capacity > 17);
        Assert.Equal(owner.Array.Length, owner.Capacity);
        Assert.Equal(owner.Capacity, budget.UsedBytes);
        owner.Dispose();
        owner.Dispose();

        Assert.Equal(1, pool.ReturnCalls);
        Assert.Equal(0, budget.UsedBytes);
    }

    [Fact]
    public void FailedPoolRent_MustNotKeepABudgetCharge()
    {
        var budget = new BufferBudget(0);
        var pool = new OversizedArrayPool { FailRent = true };

        Assert.Throws<OutOfMemoryException>(() => OwnedBuffer.Rent(17, budget, pool));

        Assert.Equal(0, budget.UsedBytes);
        Assert.Equal(0, pool.ReturnCalls);
    }

    [Fact]
    public void FailedPoolReturn_MustStillReleaseBudgetWithoutReturningTwice()
    {
        var budget = new BufferBudget(0);
        var pool = new OversizedArrayPool { FailReturn = true };
        var owner = OwnedBuffer.Rent(17, budget, pool);

        Assert.Throws<InvalidOperationException>(owner.Dispose);
        owner.Dispose();

        Assert.Equal(1, pool.ReturnCalls);
        Assert.Equal(0, budget.UsedBytes);
    }

    [Fact]
    public void WriterGrowth_MustReserveOldAndNewCapacityTogetherAndPreserveOldDataOnFailure()
    {
        var budget = new BufferBudget(512);
        using var writer = new BoundedBufferWriter(1024, budget);
        var original = Enumerable.Repeat((byte)0x6A, 256).ToArray();
        writer.Write(original);
        var originalCapacity = writer.Capacity;
        Assert.InRange(originalCapacity, 256, 512);
        Assert.Equal(originalCapacity, budget.UsedBytes);

        // Every valid next buffer is larger than the retained old buffer. Charging only
        // the capacity difference would incorrectly allow this growth within 512 bytes.
        Assert.Throws<BufferBudgetExceededException>(() => writer.GetMemory(originalCapacity - writer.WrittenCount + 1));

        Assert.Equal(originalCapacity, writer.Capacity);
        Assert.Equal(originalCapacity, budget.UsedBytes);
        Assert.Equal(original.Length, writer.WrittenCount);
        Assert.Equal(original, writer.WrittenMemory.ToArray());
        writer.Dispose();
        writer.Dispose();
        Assert.Equal(0, budget.UsedBytes);
    }

    [Fact]
    public void WriterGrowth_WhenBudgetAllowsBothBuffersMustReleaseOldCapacity()
    {
        var budget = new BufferBudget(2048);
        using var writer = new BoundedBufferWriter(1024, budget);
        var original = Enumerable.Repeat((byte)0x3C, 256).ToArray();
        writer.Write(original);
        var originalCapacity = writer.Capacity;

        var extension = writer.GetMemory(originalCapacity - writer.WrittenCount + 1);
        extension.Span[0] = 0x7F;
        writer.Advance(1);

        Assert.True(writer.Capacity > originalCapacity);
        Assert.Equal(writer.Capacity, budget.UsedBytes);
        Assert.Equal(original, writer.WrittenMemory[..original.Length].ToArray());
        Assert.Equal((byte)0x7F, writer.WrittenMemory.Span[original.Length]);
    }

    [Fact]
    public void WriterSizeHintOverLimit_MustFailBeforeAllocating()
    {
        var budget = new BufferBudget(1024);
        using var writer = new BoundedBufferWriter(64, budget);

        Assert.Throws<BufferLimitExceededException>(() => writer.GetMemory(65));

        Assert.Equal(0, budget.UsedBytes);
        Assert.Equal(0, writer.WrittenCount);
        Assert.Equal(0, writer.Capacity);
    }

    [Fact]
    public void WriterAdvanceOverLimit_MustPreserveWrittenData()
    {
        var budget = new BufferBudget(1024);
        using var writer = new BoundedBufferWriter(64, budget);
        var memory = writer.GetMemory(64);
        memory.Span[..32].Fill(0x55);
        writer.Advance(32);

        Assert.Throws<BufferLimitExceededException>(() => writer.Advance(33));

        Assert.Equal(32, writer.WrittenCount);
        Assert.Equal(Enumerable.Repeat((byte)0x55, 32).ToArray(), writer.WrittenMemory.ToArray());
        Assert.Equal(writer.Capacity, budget.UsedBytes);
    }

    [Fact]
    public void WriterScratchCapacity_MustBeChargedEvenWhenLogicalLimitIsSmaller()
    {
        var budget = new BufferBudget(400);
        using var writer = new BoundedBufferWriter(128, budget, maxBufferCapacity: 400);
        var memory = writer.GetMemory(300);
        memory.Span[..128].Fill(0x2B);

        Assert.InRange(writer.Capacity, 300, 400);
        Assert.Equal(writer.Capacity, budget.UsedBytes);
        Assert.Throws<BufferLimitExceededException>(() => writer.Advance(129));
        Assert.Equal(0, writer.WrittenCount);
        writer.Advance(128);
        Assert.Equal(Enumerable.Repeat((byte)0x2B, 128).ToArray(), writer.WrittenMemory.ToArray());
    }

    [Fact]
    public void WriterClearAndResetLimit_MustRetainCapacityChargeAndApplyNewLogicalLimit()
    {
        var budget = new BufferBudget(512);
        using var writer = new BoundedBufferWriter(128, budget);
        writer.Write(new byte[64]);
        var capacity = writer.Capacity;

        writer.Clear();
        writer.ResetLimit(32);

        Assert.Equal(0, writer.WrittenCount);
        Assert.True(writer.WrittenMemory.IsEmpty);
        Assert.Equal(capacity, writer.Capacity);
        Assert.Equal(capacity, budget.UsedBytes);
        writer.GetMemory(32).Span[..32].Fill(0xA5);
        Assert.Throws<BufferLimitExceededException>(() => writer.Advance(33));
        writer.Advance(32);
        Assert.Equal(Enumerable.Repeat((byte)0xA5, 32).ToArray(), writer.WrittenMemory.ToArray());
    }

    [Fact]
    public void BudgetReservation_MustNotOverflowInt32Accounting()
    {
        var budget = new BufferBudget(2L * int.MaxValue);

        Assert.True(budget.TryReserve(int.MaxValue));
        Assert.True(budget.TryReserve(int.MaxValue));
        Assert.Equal(2L * int.MaxValue, budget.UsedBytes);
        Assert.False(budget.TryReserve(1));
        budget.Release(int.MaxValue);
        budget.Release(int.MaxValue);

        Assert.Equal(0, budget.UsedBytes);
    }

    private sealed class OversizedArrayPool : ArrayPool<byte>
    {
        public int RentCalls { get; private set; }
        public int ReturnCalls { get; private set; }
        public bool FailRent { get; init; }
        public bool FailReturn { get; init; }

        public override byte[] Rent(int minimumLength)
        {
            RentCalls++;
            if (FailRent) throw new OutOfMemoryException("Controlled pool allocation failure.");
            return new byte[minimumLength + 1000];
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            ReturnCalls++;
            if (FailReturn) throw new InvalidOperationException("Controlled pool return failure.");
        }
    }
}
