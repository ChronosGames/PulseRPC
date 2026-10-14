using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PulseRPC.Clustering;
using PulseRPC.Routing;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Processing;
using PulseRPC.Server.Routing;
using PulseRPC.Server.Services;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public class ClusterPulseRouterCancellationTests
{
    private const string Local = "node-local";
    private const string Remote = "node-remote";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallerCancellation_FromOwnedDeadlineWait_PreservesCallerToken(bool ask)
    {
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var router = CreateRouter(token =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult(token);
            // Deliberately ignore cancellation so the router's own wait must finish the call.
            return new ValueTask<ReadOnlyMemory<byte>>(response.Task);
        });
        var call = InvokeAsync(router, ask, caller.Token);
        try
        {
            var ownedToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(caller.Token, ownedToken);
            caller.Cancel();

            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => call.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(caller.Token, error.CancellationToken);
            var inner = Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
            Assert.Equal(ownedToken, inner.CancellationToken);
            Assert.Equal(1, calls);
        }
        finally
        {
            response.TrySetResult(ReadOnlyMemory<byte>.Empty);
            try { await call; } catch (OperationCanceledException) { }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnedDeadlineAndCallerCancellation_BothRequested_PreservesCallerPriority(bool ask)
    {
        using var caller = new CancellationTokenSource();
        OperationCanceledException? original = null;
        using var router = CreateRouter(token =>
        {
            using var deadlineReached = new ManualResetEventSlim();
            using var registration = token.Register(deadlineReached.Set);
            Assert.True(deadlineReached.Wait(TimeSpan.FromSeconds(5)));
            caller.Cancel();
            original = new OperationCanceledException(token);
            return ValueTask.FromException<ReadOnlyMemory<byte>>(original);
        }, TimeSpan.FromMilliseconds(100));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => InvokeAsync(router, ask, caller.Token));

        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Same(original, error.InnerException);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallerAndDeadlineCompetition_MustNotExposeOwnedLinkedToken(bool ask)
    {
        // Bounded scheduling coverage, not a claim that every run hits the instruction-sized
        // filter race. Both legal outcomes preserve their source: caller token or timeout.
        for (var iteration = 0; iteration < 16; iteration++)
        {
            using var caller = new CancellationTokenSource();
            var response = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var router = CreateRouter(_ => new ValueTask<ReadOnlyMemory<byte>>(response.Task),
                TimeSpan.FromMilliseconds(25));
            Task? cancel = iteration % 2 == 0 ? CancelAsync(caller) : null;
            var call = InvokeAsync(router, ask, caller.Token);
            cancel ??= CancelAsync(caller);
            try
            {
                var error = await Record.ExceptionAsync(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.NotNull(error);
                if (error is OperationCanceledException cancelled)
                    Assert.Equal(caller.Token, cancelled.CancellationToken);
                else
                    Assert.IsType<TimeoutException>(error);
                Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
            }
            finally
            {
                response.TrySetResult(ReadOnlyMemory<byte>.Empty);
                await cancel;
                await Record.ExceptionAsync(() => call);
            }
        }

        static async Task CancelAsync(CancellationTokenSource source)
        {
            await Task.Delay(25);
            source.Cancel();
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task UnrelatedCancellation_WhenCallerAlsoCanceled_IsNotRelabeled(bool ask, bool cancellable)
    {
        using var caller = new CancellationTokenSource();
        using var unrelated = new CancellationTokenSource();
        unrelated.Cancel();
        var expected = new OperationCanceledException(cancellable ? unrelated.Token : default);
        var calls = 0;
        using var router = CreateRouter(_ =>
        {
            Interlocked.Increment(ref calls);
            caller.Cancel();
            // Complete inline, before the router starts its outer wait: there is no cancellation race.
            return ValueTask.FromException<ReadOnlyMemory<byte>>(expected);
        });

        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => InvokeAsync(router, ask, caller.Token));

        Assert.Same(expected, actual);
        Assert.Equal(expected.CancellationToken, actual.CancellationToken);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task UnrelatedCancellation_AfterOwnedDeadline_IsNotRelabeled(bool ask, bool cancellable)
    {
        using var unrelated = new CancellationTokenSource();
        unrelated.Cancel();
        var expected = new OperationCanceledException(cancellable ? unrelated.Token : default);
        using var router = CreateRouter(token =>
        {
            using var deadlineReached = new ManualResetEventSlim();
            using var registration = token.Register(deadlineReached.Set);
            // A synchronous dependency returns only after the deadline. The outer WaitAsync
            // has not started, so the observed cancellation must be this unrelated exception.
            Assert.True(deadlineReached.Wait(TimeSpan.FromSeconds(5)));
            return ValueTask.FromException<ReadOnlyMemory<byte>>(expected);
        }, TimeSpan.FromMilliseconds(100));

        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => InvokeAsync(router, ask, CancellationToken.None));

        Assert.Same(expected, actual);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BusinessFailure_WhenCallerAlsoCanceled_IsNotReplacedOrRetried(bool ask)
    {
        using var caller = new CancellationTokenSource();
        var expected = new InvalidOperationException("business failure");
        var calls = 0;
        using var router = CreateRouter(_ =>
        {
            Interlocked.Increment(ref calls);
            caller.Cancel();
            return ValueTask.FromException<ReadOnlyMemory<byte>>(expected);
        });

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvokeAsync(router, ask, caller.Token));

        Assert.Same(expected, actual);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnedDeadline_WithoutCallerCancellation_RemainsTimeoutAndDoesNotReplay(bool ask)
    {
        using var caller = new CancellationTokenSource();
        var response = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var router = CreateRouter(_ =>
        {
            Interlocked.Increment(ref calls);
            return new ValueTask<ReadOnlyMemory<byte>>(response.Task);
        }, TimeSpan.FromMilliseconds(100));
        var call = InvokeAsync(router, ask, caller.Token);
        try
        {
            var error = await Assert.ThrowsAsync<TimeoutException>(
                () => call.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
            Assert.False(caller.IsCancellationRequested);
            Assert.Equal(1, calls);
        }
        finally
        {
            response.TrySetResult(ReadOnlyMemory<byte>.Empty);
            try { await call; } catch (TimeoutException) { }
        }
    }

    private static Task InvokeAsync(ClusterPulseRouter router, bool ask, CancellationToken token)
    {
        var address = PulseAddress.Actor("RoomHub", "actor-key", Remote);
        return ask
            ? router.AskAsync(address, 0x1234, ReadOnlyMemory<byte>.Empty, token).AsTask()
            : router.SendAsync(address, 0x1234, ReadOnlyMemory<byte>.Empty, DeliveryMode.AtMostOnce, token).AsTask();
    }

    private static ClusterPulseRouter CreateRouter(
        Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> invoke, TimeSpan? timeout = null)
    {
        var nodeLink = Substitute.For<INodeLink>();
        nodeLink.AskActorAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ushort>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(),
                Arg.Any<string>())
            .Returns(call => invoke(call.ArgAt<CancellationToken>(7)));
        nodeLink.SendActorAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ushort>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(),
                Arg.Any<Guid>(), Arg.Any<string>())
            .Returns(call => SendAsync(invoke, call.ArgAt<CancellationToken>(7)));
        var directory = Substitute.For<IActorDirectory>();
        directory.ActivateAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new ActorPlacement(Remote, "lease-1", DateTime.UtcNow.AddMinutes(1).Ticks)));
        var backplane = Substitute.For<IPulseBackplane>();
        backplane.Subscribe(Arg.Any<BackplaneMessageHandler>()).Returns(Substitute.For<IDisposable>());
        var local = new LocalPulseRouter(
            new ServerChannelManager(NullLogger<ServerChannelManager>.Instance), new GroupManager(),
            new UserConnectionMapping(), EmptyServiceProvider.Instance, NullLogger<LocalPulseRouter>.Instance);
        return new ClusterPulseRouter(local, new NodeConsistentHashRing(new[] { Local, Remote }), directory,
            nodeLink, backplane,
            Options.Create(new ClusterTopologyOptions { LocalNodeId = Local, CallTimeout = timeout ?? TimeSpan.FromSeconds(30) }),
            NullLogger<ClusterPulseRouter>.Instance);
    }

    private static async ValueTask SendAsync(
        Func<CancellationToken, ValueTask<ReadOnlyMemory<byte>>> invoke, CancellationToken token)
    {
        await invoke(token);
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public static readonly EmptyServiceProvider Instance = new();
        public object? GetService(Type serviceType) => null;
    }
}
