using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Messaging;
using PulseRPC.Server.Processing.Engine;
using PulseRPC.Shared;
using Xunit;

namespace PulseRPC.Server.Tests.Processing;

public sealed class MessageWorkerConcurrencyTests
{
    [Fact]
    public async Task SlowConnection_DoesNotBlockAnotherConnection_AndRetainsItsOwnOrder()
    {
        var slowEntered = Signal();
        var releaseSlow = Signal();
        var nextOnSlow = Signal();
        var fastCompleted = Signal();
        var slowCalls = 0;
        await using var shard = new MessageWorkerShard("fair", 16, async (slot, _) =>
        {
            if (slot.ConnectionId == "slow")
            {
                if (Interlocked.Increment(ref slowCalls) == 1)
                {
                    slowEntered.TrySetResult();
                    await releaseSlow.Task;
                }
                else nextOnSlow.TrySetResult();
            }
            else fastCompleted.TrySetResult();
            return ProcessingResult.SuccessResult(null);
        }, _ => { }, NullLogger.Instance, maxConcurrency: 2);
        try
        {
            Assert.True(shard.TryEnqueue(Slot("slow")));
            await slowEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(shard.TryEnqueue(Slot("slow")));
            Assert.True(shard.TryEnqueue(Slot("fast")));
            await fastCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(nextOnSlow.Task.IsCompleted);
            releaseSlow.TrySetResult();
            await nextOnSlow.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { releaseSlow.TrySetResult(); }
    }

    [Fact]
    public async Task SynchronousBlockingHandler_DoesNotBlockAnotherConnection()
    {
        var blockedEntered = Signal();
        var fastCompleted = Signal();
        using var release = new ManualResetEventSlim();
        await using var shard = new MessageWorkerShard("sync-blocked", 8, (slot, _) =>
        {
            if (slot.ConnectionId == "blocked")
            {
                blockedEntered.TrySetResult();
                release.Wait();
            }
            else fastCompleted.TrySetResult();
            return ValueTask.FromResult(ProcessingResult.SuccessResult(null));
        }, _ => { }, NullLogger.Instance, maxConcurrency: 2);
        try
        {
            Assert.True(shard.TryEnqueue(Slot("blocked")));
            await blockedEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(shard.TryEnqueue(Slot("fast")));
            await fastCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task MultiplexedConnection_CanRunIndependentRequestsConcurrently()
    {
        var entered = Signal();
        var release = Signal();
        var fast = Signal();
        var calls = 0;
        await using var shard = new MessageWorkerShard("multiplexed", 8, async (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }
            else fast.TrySetResult();
            return ProcessingResult.SuccessResult(null);
        }, _ => { }, NullLogger.Instance, maxConcurrency: 2, maxConcurrencyPerConnection: 2);
        try
        {
            Assert.True(shard.TryEnqueue(Slot("node-a")));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(shard.TryEnqueue(Slot("node-a")));
            await fast.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task ConcurrencyAndQueueAreBounded_DisposalKeepsInFlightPayloadsUntilCompletion()
    {
        var entered = Signal();
        var release = Signal();
        var backlogDropped = Signal();
        var calls = 0;
        var finalized = 0;
        var owners = Enumerable.Range(0, 5).Select(_ => new Owner()).ToArray();
        var shard = new MessageWorkerShard("bounded-parallel", 2, async (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 2) entered.TrySetResult();
            await release.Task; // Deliberately ignores cancellation.
            return ProcessingResult.SuccessResult(null);
        }, _ => { if (Interlocked.Increment(ref finalized) == 2) backlogDropped.TrySetResult(); },
            NullLogger.Instance, maxConcurrency: 2, maxConcurrencyPerConnection: 2);
        Task? disposal = null;
        try
        {
            Assert.True(shard.TryEnqueue(Slot("node", owners[0])));
            Assert.True(shard.TryEnqueue(Slot("node", owners[1])));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(shard.TryEnqueue(Slot("node", owners[2])));
            Assert.True(shard.TryEnqueue(Slot("node", owners[3])));
            Assert.False(shard.TryEnqueue(Slot("node", owners[4])));
            owners[4].Dispose();
            disposal = shard.DisposeAsync().AsTask();
            await backlogDropped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(disposal.IsCompleted);
            Assert.Equal(0, owners[0].Disposed);
            Assert.Equal(0, owners[1].Disposed);
            Assert.Equal(2, calls);
            release.TrySetResult();
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(owners, owner => Assert.Equal(1, owner.Disposed));
        }
        finally
        {
            release.TrySetResult();
            await (disposal ?? shard.DisposeAsync().AsTask());
        }
    }

    [Fact]
    public async Task ConcurrentDispatches_IsolateAsyncLocalContext()
    {
        var ambient = new AsyncLocal<string?> { Value = "seed" };
        var firstEntered = Signal();
        var secondEntered = Signal();
        var finished = Signal();
        var count = 0;
        var observed = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        await using var shard = new MessageWorkerShard("contexts", 8, async (slot, _) =>
        {
            observed[slot.ConnectionId + ":initial"] = ambient.Value!;
            ambient.Value = slot.ConnectionId;
            if (slot.ConnectionId == "a")
            {
                firstEntered.TrySetResult();
                await secondEntered.Task;
            }
            else
            {
                await firstEntered.Task;
                secondEntered.TrySetResult();
            }
            observed[slot.ConnectionId + ":final"] = ambient.Value!;
            return ProcessingResult.SuccessResult(null);
        }, _ => { if (Interlocked.Increment(ref count) == 2) finished.TrySetResult(); },
            NullLogger.Instance, maxConcurrency: 2);
        Assert.True(shard.TryEnqueue(Slot("a")));
        Assert.True(shard.TryEnqueue(Slot("b")));
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("seed", observed["a:initial"]);
        Assert.Equal("seed", observed["b:initial"]);
        Assert.Equal("a", observed["a:final"]);
        Assert.Equal("b", observed["b:final"]);
        Assert.Equal("seed", ambient.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedRequest_MustResumeWhenGlobalOrConnectionSlotIsReleased(bool sameConnection)
    {
        var firstEntered = Signal();
        var secondEntered = Signal();
        var releaseFirst = Signal();
        var releaseSecond = Signal();
        var queuedCompleted = Signal();
        var owners = Enumerable.Range(0, 3).Select(_ => new Owner()).ToArray();
        var first = Slot("first", owners[0]);
        var second = Slot(sameConnection ? "first" : "second", owners[1]);
        var queued = Slot(sameConnection ? "first" : "queued", owners[2]);
        var shard = new MessageWorkerShard("wake-after-capacity", 8, async (slot, _) =>
        {
            if (slot.MessageId == first.MessageId)
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task;
            }
            else if (slot.MessageId == second.MessageId)
            {
                secondEntered.TrySetResult();
                await releaseSecond.Task;
            }
            else queuedCompleted.TrySetResult();
            return ProcessingResult.SuccessResult(null);
        }, _ => { }, NullLogger.Instance,
            maxConcurrency: sameConnection ? 4 : 2, maxConcurrencyPerConnection: 2);
        try
        {
            Assert.True(shard.TryEnqueue(first));
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(shard.TryEnqueue(second));
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(shard.TryEnqueue(queued));
            Assert.False(queuedCompleted.Task.IsCompleted);
            releaseFirst.TrySetResult();
            await queuedCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, owners[1].Disposed);
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            await shard.DisposeAsync();
        }
        Assert.All(owners, owner => Assert.Equal(1, owner.Disposed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdmissionContext_DoesNotChangeWorkerContext(bool queueBehindActiveRequest)
    {
        var ambient = new AsyncLocal<string?> { Value = "worker" };
        var entered = Signal();
        var release = Signal();
        var observed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Slot("connection");
        await using var shard = new MessageWorkerShard("admission-context", 8, async (slot, _) =>
        {
            if (slot.MessageId == first.MessageId)
            {
                entered.TrySetResult();
                await release.Task;
            }
            else
            {
                observed.TrySetResult(ambient.Value);
                ambient.Value = "handler";
            }
            return ProcessingResult.SuccessResult(null);
        }, _ => { }, NullLogger.Instance);
        try
        {
            if (queueBehindActiveRequest)
            {
                Assert.True(shard.TryEnqueue(first));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            ambient.Value = "caller";
            Assert.True(shard.TryEnqueue(Slot("connection")));
            release.TrySetResult();
            Assert.Equal("worker", await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("caller", ambient.Value);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task ReadyConnections_TakeTurnsWhenExecutionCapacityReturns()
    {
        var entered = Signal();
        var release = Signal();
        var finished = Signal();
        var order = new List<string>();
        var finalized = 0;
        await using var shard = new MessageWorkerShard("round-robin", 16, async (slot, _) =>
        {
            if (slot.ConnectionId == "blocked")
            {
                entered.TrySetResult();
                await release.Task;
            }
            else order.Add(slot.ConnectionId!);
            return ProcessingResult.SuccessResult(null);
        }, _ => { if (Interlocked.Increment(ref finalized) == 8) finished.TrySetResult(); }, NullLogger.Instance);
        try
        {
            Assert.True(shard.TryEnqueue(Slot("blocked")));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 4; i++) Assert.True(shard.TryEnqueue(Slot("hot")));
            for (var i = 0; i < 3; i++) Assert.True(shard.TryEnqueue(Slot("other")));
            release.TrySetResult();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new[] { "hot", "other", "hot", "other", "hot", "other", "hot" }, order);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task AdmissionRacingWithStop_FinalizesEveryPayloadExactlyOnce()
    {
        const int producers = 8;
        const int messagesPerProducer = 64;
        var ready = Signal();
        var race = Signal();
        var release = Signal();
        var started = 0;
        var accepted = 0;
        var finalized = 0;
        var owners = Enumerable.Range(0, producers * messagesPerProducer).Select(_ => new Owner()).ToArray();
        var shard = new MessageWorkerShard("stop-race", 64, async (_, _) =>
        {
            await release.Task;
            return ProcessingResult.SuccessResult(null);
        }, _ => Interlocked.Increment(ref finalized), NullLogger.Instance,
            maxConcurrency: 4, maxConcurrencyPerConnection: 2);
        var admissions = Enumerable.Range(0, producers).Select(producer => Task.Run(async () =>
        {
            for (var i = 0; i < messagesPerProducer; i++)
            {
                var owner = owners[producer * messagesPerProducer + i];
                var slot = Slot(producer.ToString(), owner);
                slot.Payload = new byte[1];
                if (shard.TryEnqueue(slot)) Interlocked.Increment(ref accepted);
                else owner.Dispose();
                if (i == 0)
                {
                    if (Interlocked.Increment(ref started) == producers) ready.TrySetResult();
                    await race.Task;
                }
                if (i % 8 == 0) await Task.Yield();
            }
        })).ToArray();
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            race.TrySetResult();
            await Task.Yield();
            var stopped = shard.DisposeAsync().AsTask();
            Assert.Same(stopped, shard.DisposeAsync().AsTask());
            await Task.WhenAll(admissions).WaitAsync(TimeSpan.FromSeconds(5));
            release.TrySetResult();
            await stopped.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(accepted >= producers);
            Assert.Equal(accepted, finalized);
            Assert.All(owners, owner => Assert.Equal(1, owner.Disposed));
            Assert.Equal(0, shard.QueueDepth);
            Assert.Equal(0, shard.InFlightCount);
            Assert.Equal(0, shard.PendingBytes);
            Assert.False(shard.TryEnqueue(Slot("after-stop")));
        }
        finally
        {
            race.TrySetResult();
            release.TrySetResult();
            await Task.WhenAll(admissions);
            await shard.DisposeAsync();
        }
    }

    [Fact]
    public async Task Stop_DropsBacklogWhileCancellationCallbackWaitsForCleanup()
    {
        var entered = Signal();
        var release = Signal();
        using var backlogFinalized = new ManualResetEventSlim();
        var callbackFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backlog = Slot("connection", new Owner());
        var shard = new MessageWorkerShard("stop-callback", 4, async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return ProcessingResult.SuccessResult(null);
        }, slot => { if (slot.MessageId == backlog.MessageId) backlogFinalized.Set(); }, NullLogger.Instance);
        using var registration = shard.ShutdownToken.Register(() =>
            callbackFinished.TrySetResult(backlogFinalized.Wait(TimeSpan.FromSeconds(5))));
        try
        {
            Assert.True(shard.TryEnqueue(Slot("connection")));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(shard.TryEnqueue(backlog));
            var stopped = shard.DisposeAsync().AsTask();
            Assert.True(await callbackFinished.Task.WaitAsync(TimeSpan.FromSeconds(6)));
            Assert.False(stopped.IsCompleted);
            release.TrySetResult();
            await stopped.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, ((Owner)backlog.PayloadOwner!).Disposed);
        }
        finally { release.TrySetResult(); await shard.DisposeAsync(); }
    }

    [Fact]
    public async Task SuppressedWorkerContext_DoesNotInheritAdmissionContext()
    {
        var ambient = new AsyncLocal<string?> { Value = "caller" };
        var observed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        MessageWorkerShard shard;
        using (ExecutionContext.SuppressFlow())
        {
            shard = new MessageWorkerShard("suppressed-context", 4, (_, _) =>
            {
                observed.TrySetResult(ambient.Value);
                return ValueTask.FromResult(ProcessingResult.SuccessResult(null));
            }, _ => { }, NullLogger.Instance);
        }
        await using (shard)
        {
            Assert.True(shard.TryEnqueue(Slot("connection")));
            Assert.Null(await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("caller", ambient.Value);
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static MessageSlot Slot(string connection, Owner? owner = null)
    {
        var id = Guid.NewGuid();
        return new MessageSlot
        {
            ConnectionId = connection, MessageId = id,
            Header = new MessageHeader(MessageType.Request, "Test", "Call") { MessageId = id },
            PayloadOwner = owner, EnqueueTime = Stopwatch.GetTimestamp()
        };
    }
    private sealed class Owner : IDisposable
    {
        private int _disposed;
        public int Disposed => Volatile.Read(ref _disposed);
        public void Dispose() => Interlocked.Increment(ref _disposed);
    }
}
