using System.Collections.Concurrent;
using System.Reflection;
using PulseRPC.Server.Services;
using Xunit;

namespace PulseRPC.Server.Tests.Services;

// GetResult below only consumes sources already completed by SetResult/SetException;
// it does not wait for asynchronous work. The lock regression intentionally coordinates dedicated threads.
#pragma warning disable xUnit1031
public sealed class PooledValueTaskSourceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public Task GenericReturn_WithAnExistingLocalQueue_DoesNotFreezeTheWholeBag()
        => AssertReturnDoesNotFreezeBag(
            PooledValueTaskSource<LockResult>.Create,
            source => source.SetResult(default),
            source => source.GetValueTask().GetAwaiter().GetResult());

    [Fact]
    public Task NonGenericReturn_WithAnExistingLocalQueue_DoesNotFreezeTheWholeBag()
        => AssertReturnDoesNotFreezeBag(
            PooledValueTaskSource.Create,
            source => source.SetResult(),
            source => source.GetValueTask().GetAwaiter().GetResult());

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void GenericCompletion_AfterConsumption_CanReuseTheSameSource(int outcome)
    {
        var source = PooledValueTaskSource<CompletionResult>.Create();
        if (outcome == 0)
        {
            source.SetResult(new CompletionResult(17));
            Assert.Equal(17, source.GetValueTask().GetAwaiter().GetResult().Value);
        }
        else
        {
            Exception error = outcome == 1 ? new InvalidOperationException("expected") : new OperationCanceledException();
            source.SetException(error);
            Assert.Same(error, Assert.ThrowsAny<Exception>(() => source.GetValueTask().GetAwaiter().GetResult()));
        }

        var reused = PooledValueTaskSource<CompletionResult>.Create();
        Assert.Same(source, reused);
        reused.SetResult(new CompletionResult(23));
        Assert.Equal(23, reused.GetValueTask().GetAwaiter().GetResult().Value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void NonGenericCompletion_AfterConsumption_CanReuseTheSameSource(int outcome)
    {
        var source = PooledValueTaskSource.Create();
        if (outcome == 0)
        {
            source.SetResult();
            source.GetValueTask().GetAwaiter().GetResult();
        }
        else
        {
            Exception error = outcome == 1 ? new InvalidOperationException("expected") : new OperationCanceledException();
            source.SetException(error);
            Assert.Same(error, Assert.ThrowsAny<Exception>(() => source.GetValueTask().GetAwaiter().GetResult()));
        }

        var reused = PooledValueTaskSource.Create();
        Assert.Same(source, reused);
        reused.SetResult();
        reused.GetValueTask().GetAwaiter().GetResult();
    }

    [Fact]
    public Task GenericConcurrentReturns_RespectCapacityAndNeverRentOneSourceTwice()
        => AssertConcurrentReturnsAreBounded(
            PooledValueTaskSource<CapacityResult>.Create,
            source => source.SetResult(default),
            source => source.GetValueTask().GetAwaiter().GetResult());

    [Fact]
    public Task NonGenericConcurrentReturns_RespectCapacityAndNeverRentOneSourceTwice()
        => AssertConcurrentReturnsAreBounded(
            PooledValueTaskSource.Create,
            source => source.SetResult(),
            source => source.GetValueTask().GetAwaiter().GetResult());

    [Fact]
    public async Task ActorAsks_SharingObjectResultPool_PreserveResultsAndDrainOnStop()
    {
        var actors = Enumerable.Range(0, 4).Select(i => new TestActor(i.ToString())).ToArray();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = actors.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var calls = new List<(int Index, Task<object> Task)>();
        try
        {
            foreach (var actor in actors)
                await actor.StartAsync();

            for (var actorIndex = 0; actorIndex < actors.Length; actorIndex++)
            {
                var actor = actors[actorIndex];
                var started = entered[actorIndex];
                for (var index = 0; index < 32; index++)
                {
                    var value = index;
                    calls.Add((value, actor.EnqueueAsync<object>(() => actor.ExecuteAsync(value, started, release.Task))));
                }
            }

            await Task.WhenAll(entered.Select(signal => signal.Task)).WaitAsync(Timeout);
            var stops = actors.Select(actor => actor.StopAsync()).ToArray();
            Assert.All(stops, stop => Assert.False(stop.IsCompleted));
            release.TrySetResult();
            await Task.WhenAll(calls.Select(call => AssertActorCallAsync(call.Index, call.Task)).Concat(stops)).WaitAsync(Timeout);
            Assert.All(actors, actor =>
            {
                Assert.Equal(32, actor.Executed);
                Assert.Equal(0, actor.Active);
                Assert.Equal(ServiceLifecycleState.Stopped, actor.State);
            });
        }
        finally
        {
            release.TrySetResult();
            // Observe every accepted request before disposing the actors, including on assertion failure.
            try { await Task.WhenAll(calls.Select(call => call.Task)).WaitAsync(Timeout); }
            catch (Exception) when (calls.All(call => call.Task.IsCompleted)) { }
            foreach (var actor in actors)
                await actor.DisposeAsync();
        }
    }

    private static async Task AssertActorCallAsync(int index, Task<object> call)
    {
        if (index % 4 == 1)
            await Assert.ThrowsAsync<InvalidOperationException>(() => call);
        else if (index % 4 == 2)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        else
            Assert.Equal(index, Assert.IsType<int>(await call));
    }

    private static async Task AssertReturnDoesNotFreezeBag<TSource>(
        Func<TSource> create, Action<TSource> complete, Action<TSource> consume) where TSource : class
    {
        var pool = GetPool<TSource>();
        // .NET 10's Count freezes all local queues through this lock. This is deliberately
        // a lock-dependency regression, not a timing benchmark or a claim that Add is lock-free.
        var globalLock = typeof(ConcurrentBag<TSource>)
            .GetProperty("GlobalQueuesLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pool)!;
        using var ready = new ManualResetEventSlim();
        using var consumeNow = new ManualResetEventSlim();
        using var consuming = new ManualResetEventSlim();
        using var returned = new ManualResetEventSlim();
        var worker = Task.Factory.StartNew(() =>
        {
            var warmup = create();
            complete(warmup);
            consume(warmup); // Establish this thread's local Add queue before taking the global lock.
            var source = create();
            complete(source);
            ready.Set();
            Assert.True(consumeNow.Wait(Timeout));
            consuming.Set();
            consume(source);
            returned.Set();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var returnedWithoutGlobalLock = false;
        try
        {
            Assert.True(ready.Wait(Timeout));
            lock (globalLock)
            {
                consumeNow.Set();
                Assert.True(consuming.Wait(Timeout));
                returnedWithoutGlobalLock = returned.Wait(TimeSpan.FromSeconds(1));
            }
        }
        finally
        {
            consumeNow.Set();
            await worker.WaitAsync(Timeout);
        }
        Assert.True(returnedWithoutGlobalLock, "Returning a consumed source must not freeze all ConcurrentBag queues to count them.");
    }

    private static async Task AssertConcurrentReturnsAreBounded<TSource>(
        Func<TSource> create, Action<TSource> complete, Action<TSource> consume) where TSource : class
    {
        var pool = GetPool<TSource>();
        var capacity = Environment.ProcessorCount * 4;
        const int workerCount = 8;
        for (var round = 0; round < 8; round++)
        {
            var sources = Enumerable.Range(0, capacity + workerCount).Select(_ => create()).ToArray();
            Assert.Equal(sources.Length, sources.Distinct(ReferenceEqualityComparer.Instance).Count());
            foreach (var source in sources)
                complete(source);

            using var barrier = new Barrier(workerCount);
            var workers = Enumerable.Range(0, workerCount).Select(worker => Task.Factory.StartNew(() =>
            {
                Assert.True(barrier.SignalAndWait(Timeout));
                for (var index = worker; index < sources.Length; index += workerCount)
                    consume(sources[index]);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            await Task.WhenAll(workers).WaitAsync(Timeout);

            var cached = pool.ToArray();
            Assert.InRange(cached.Length, 1, capacity);
            Assert.Equal(cached.Length, cached.Distinct(ReferenceEqualityComparer.Instance).Count());
            var rented = Enumerable.Range(0, capacity + workerCount).Select(_ => create()).ToArray();
            Assert.Equal(rented.Length, rented.Distinct(ReferenceEqualityComparer.Instance).Count());
            Assert.All(cached, cachedSource => Assert.Contains(cachedSource, rented));
            foreach (var source in rented)
            {
                complete(source);
                consume(source);
            }
        }
    }

    private static ConcurrentBag<TSource> GetPool<TSource>() where TSource : class
        => (ConcurrentBag<TSource>)typeof(TSource)
            .GetField("_pool", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    private readonly record struct LockResult;
    private readonly record struct CapacityResult;
    private readonly record struct CompletionResult(int Value);

    private sealed class TestActor(string id) : PulseServiceBase("pool-test", id, executionOptions: ServiceExecutionOptions.Actor)
    {
        public int Active;
        public int Executed;

        public async Task<object> ExecuteAsync(int index, TaskCompletionSource entered, Task release)
        {
            Assert.Equal(1, Interlocked.Increment(ref Active));
            try
            {
                if (index == 0)
                {
                    entered.TrySetResult();
                    await release;
                }
                await Task.Yield();
                Interlocked.Increment(ref Executed);
                if (index % 4 == 1) throw new InvalidOperationException("expected");
                if (index % 4 == 2) throw new OperationCanceledException();
                return index;
            }
            finally { Interlocked.Decrement(ref Active); }
        }
    }
}
#pragma warning restore xUnit1031
