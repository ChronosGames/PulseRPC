using System.Reflection;
using System.Linq.Expressions;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Messaging;
using PulseRPC.Server.Processing.Engine;
using PulseRPC.Shared;
using Xunit;

namespace PulseRPC.Server.Tests.Processing;

public sealed class MessageWorkerShardAllocationTests
{
    [Fact]
    public async Task SuccessfulSynchronousSlot_MustNotAllocateErrorLogClosures()
    {
        const int warmup = 128;
        const int iterations = 1024;
        var handled = 0;
        var finalized = 0;
        var owner = new CountingOwner();
        await using var shard = new MessageWorkerShard(
            $"allocation-{Guid.NewGuid():N}", 1,
            (_, _) =>
            {
                handled++;
                return ValueTask.FromResult(ProcessingResult.SuccessResult(null));
            },
            _ => finalized++, NullLogger.Instance);
        var laneType = typeof(MessageWorkerShard).GetNestedType("ConnectionLane", BindingFlags.NonPublic)!;
        var lane = Activator.CreateInstance(laneType, BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, args: ["allocation"], culture: null)!;
        var inFlight = typeof(MessageWorkerShard).GetField("_inFlight", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var active = laneType.GetField("Active", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var slotParameter = Expression.Parameter(typeof(MessageSlot));
        var method = typeof(MessageWorkerShard).GetMethod("ProcessSlotAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var process = Expression.Lambda<Func<MessageSlot, Task>>(
            Expression.Call(Expression.Constant(shard), method, slotParameter, Expression.Constant(lane, laneType)),
            slotParameter).Compile();
        var slot = new MessageSlot
        {
            ConnectionId = "allocation",
            Header = new MessageHeader(MessageType.Request, "svc", "method"),
            PayloadOwner = owner
        };

        long allocated = 0;
        for (var index = 0; index < warmup + iterations; index++)
        {
            // Ownership is normally reserved by the scheduler; setup stays outside the measured region.
            inFlight.SetValue(shard, 1);
            active.SetValue(lane, 1);
            // Invoke actual processing, finalization and slot return; the handler completes inline.
            var before = GC.GetAllocatedBytesForCurrentThread();
            var completed = process(slot);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(completed.IsCompletedSuccessfully);
            await completed;
            if (index >= warmup) allocated += bytes;
        }

        Assert.Equal(warmup + iterations, handled);
        Assert.Equal(warmup + iterations, finalized);
        Assert.Equal(warmup + iterations, owner.DisposeCount);
        Assert.Equal((long)(warmup + iterations), shard.ProcessedCount);
        var bytesPerMessage = (double)allocated / iterations;
        Assert.True(bytesPerMessage <= 32,
            $"Successful synchronous slot allocated {bytesPerMessage:F1} B; budget is 32 B.");
    }

    private sealed class CountingOwner : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }
}
