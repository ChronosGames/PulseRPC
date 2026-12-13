using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PulseRPC.Server.Configuration;
using PulseRPC.Server.Services;
using PulseRPC.Server.Services.Scheduling;
using Xunit;

namespace PulseRPC.Server.Tests.Services;

public sealed class ServiceExecutionSafetyTests
{
    [Theory]
    [InlineData(ServiceSchedulingMode.DefaultPool)]
    [InlineData(ServiceSchedulingMode.ThreadAffinity)]
    public async Task Stop_MustDrainAllAcceptedWorkBeforeSavingState(ServiceSchedulingMode mode)
    {
        var options = Options.Create(new ServiceSchedulingOptions { WorkerThreadCount = 1 });
        var ring = new ConsistentHashRing(1, 150);
        using var affinity = new ThreadAffinityManager(ring, options, NullLogger<ThreadAffinityManager>.Instance);
        await using var scheduler = new ThreadAffinityScheduler(ring, affinity, options, NullLogger<ThreadAffinityScheduler>.Instance);
        await scheduler.StartAsync(default);
        await using var service = new TestService(new ServiceExecutionOptions { SchedulingMode = mode }, scheduler);
        await service.StartAsync();
        var started = Signal();
        var release = Signal();
        var first = service.EnqueueAsync(async () => { started.SetResult(); await release.Task; service.Value++; });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = service.EnqueueAsync(async () => { await Task.Yield(); service.Value++; return 42; });
        var stop = service.StopAsync();
        try
        {
            Assert.False(stop.IsCompleted);
            Assert.False(service.Saved);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, second, stop).WaitAsync(TimeSpan.FromSeconds(3));
        }
        Assert.Equal(2, service.SavedValue);
    }

    [Fact]
    public async Task DefaultPool_MustHonorConfiguredConcurrencyAcrossBothOverloads()
    {
        await using var service = new TestService(ServiceExecutionOptions.StatelessIO.With(maxConcurrency: 2));
        await service.StartAsync();
        var release = Signal();
        var active = 0;
        async Task Work() { Interlocked.Increment(ref active); await release.Task; }
        var calls = Enumerable.Range(0, 32).Select(i => i % 2 == 0
            ? service.EnqueueAsync(Work)
            : service.EnqueueAsync(async () => { await Work(); return i; })).ToArray();
        try { Assert.Equal(2, Volatile.Read(ref active)); }
        finally { release.TrySetResult(); await Task.WhenAll(calls); }
    }

    [Fact]
    public void UnsupportedYielding_MustFailExplicitly()
        => Assert.Throws<NotSupportedException>(() => new TestService(ServiceExecutionOptions.StatefulIO.With(enableYielding: true)));

    [Fact]
    public void AttributeYielding_MustNotBeSilentlyIgnored()
        => Assert.Throws<NotSupportedException>(() => new UnsupportedService());

    [Fact]
    public async Task StatefulIOPreset_RemainsUsableWithSerialExecution()
    {
        await using var service = new TestService(ServiceExecutionOptions.StatefulIO);
        await service.StartAsync();
        Assert.Equal(42, await service.EnqueueAsync(() => Task.FromResult(42)));
    }

    [Fact]
    public async Task StopTimeout_MustFailBeforeSnapshotOrStopHook()
    {
        await using var service = new TestService(ServiceExecutionOptions.Actor);
        await service.StartAsync();
        var started = Signal();
        var release = Signal();
        var call = service.EnqueueAsync(async () => { started.SetResult(); await release.Task; });
        await started.Task;
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() => service.StopAsync());
            Assert.False(service.Saved);
            Assert.Equal(ServiceLifecycleState.Faulted, service.State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StopAsync());
        }
        finally { release.TrySetResult(); await call; }
    }

    [Fact]
    public async Task CancelledStop_RetryMustNotClaimTheRunningWorkHasDrained()
    {
        await using var service = new TestService(ServiceExecutionOptions.StatelessIO);
        await service.StartAsync();
        var started = Signal();
        var release = Signal();
        var call = service.EnqueueAsync(async () => { started.SetResult(); await release.Task; });
        await started.Task;
        using var cancellation = new CancellationTokenSource();
        var stop = service.StopAsync(cancellation.Token);
        cancellation.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StopAsync());
            Assert.False(service.Saved);
        }
        finally { release.TrySetResult(); await call; }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [PulseService(Scenario = ServiceScenario.Custom, EnableYielding = true)]
    private sealed class UnsupportedService() : PulseServiceBase("test", "unsupported");

    private sealed class TestService(ServiceExecutionOptions options, IThreadAffinityScheduler? scheduler = null)
        : PulseServiceBase("test", "one", executionOptions: options, affinityScheduler: scheduler)
    {
        public int Value;
        public bool Saved;
        public int SavedValue;
        public override Task OnStoppingAsync(CancellationToken cancellationToken = default)
        {
            SavedValue = Value;
            Saved = true;
            return Task.CompletedTask;
        }
    }
}
