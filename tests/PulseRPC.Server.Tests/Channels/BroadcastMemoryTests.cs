using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Messaging;
using PulseRPC.Routing;
using PulseRPC.Server.Processing;
using PulseRPC.Server.Routing;
using PulseRPC.Server.Security;
using PulseRPC.Server.Services;
using PulseRPC.Server.Transport;
using Xunit;

namespace PulseRPC.Server.Tests.Channels;

public class BroadcastMemoryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Broadcast_BlockedTargets_MustBoundActiveSends(bool useRouter)
    {
        using var fixture = new BroadcastFixture(useRouter, 128);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var active = 0;
        var maximum = 0;
        foreach (var transport in fixture.Transports)
        {
            transport.SendHandler = async (_, _) =>
            {
                Interlocked.Increment(ref started);
                var current = Interlocked.Increment(ref active);
                UpdateMaximum(ref maximum, current);
                try { return await release.Task; }
                finally { Interlocked.Decrement(ref active); }
            };
        }

        var broadcast = fixture.SendAsync(new byte[] { 42 });
        try
        {
            Volatile.Read(ref started).Should().BeInRange(2, 32,
                "a broadcast must not materialize a pending send for every recipient");
            broadcast.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.TrySetResult(true);
            await broadcast.WaitAsync(TimeSpan.FromSeconds(5));
        }

        started.Should().Be(128);
        maximum.Should().BeLessThanOrEqualTo(32);
        active.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Broadcast_OneSlowTarget_MustKeepAdvancingOtherTargets(bool useRouter)
    {
        using var fixture = new BroadcastFixture(useRouter, 96);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = 0;
        fixture.Transports[0].SendHandler = (_, _) => release.Task;
        foreach (var transport in fixture.Transports.Skip(1))
        {
            transport.SendHandler = (_, _) =>
            {
                if (Interlocked.Increment(ref completed) == fixture.Transports.Length - 1)
                    fastCompleted.TrySetResult();
                return Task.FromResult(true);
            };
        }

        var broadcast = fixture.SendAsync(new byte[] { 43 });
        try
        {
            await fastCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            broadcast.IsCompleted.Should().BeFalse("the slow send still owns the shared payload");
        }
        finally
        {
            release.TrySetResult(true);
            await broadcast.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Broadcast_FailedAndCancelledTargets_MustPreserveResultSemantics(bool useRouter)
    {
        using var fixture = new BroadcastFixture(useRouter, 96);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var called = 0;
        for (var i = 0; i < fixture.Transports.Length; i++)
        {
            var outcome = i % 4;
            fixture.Transports[i].SendHandler = (_, _) =>
            {
                Interlocked.Increment(ref called);
                return outcome switch
                {
                    0 => Task.FromResult(true),
                    1 => Task.FromResult(false),
                    2 => Task.FromException<bool>(new IOException("controlled send failure")),
                    _ => Task.FromCanceled<bool>(cancelled.Token)
                };
            };
        }

        var successes = await fixture.SendAsync(new byte[] { 44 }).WaitAsync(TimeSpan.FromSeconds(5));

        called.Should().Be(96);
        successes.Should().Be(useRouter ? 0 : 24,
            "router fan-out absorbs individual failures, while the manager counts successful targets");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Broadcast_Cancellation_MustKeepSharedPayloadUntilActualSendCompletes(bool useRouter)
    {
        using var fixture = new BroadcastFixture(useRouter, 64);
        using var cancellation = new CancellationTokenSource();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<ArraySegment<byte>>();
        var completed = 0;
        var body = Enumerable.Repeat((byte)0x5a, 64 * 1024).ToArray();
        foreach (var transport in fixture.Transports)
        {
            var isSlow = ReferenceEquals(transport, fixture.Transports[0]);
            transport.SendHandler = (data, _) =>
            {
                MemoryMarshal.TryGetArray(data, out var segment).Should().BeTrue();
                seen.Enqueue(segment);
                if (isSlow) return release.Task;
                if (Interlocked.Increment(ref completed) == fixture.Transports.Length - 1)
                    fastCompleted.TrySetResult();
                return Task.FromResult(true);
            };
        }

        var broadcast = fixture.SendAsync(body, cancellation.Token);
        try
        {
            await fastCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            broadcast.IsCompleted.Should().BeFalse("cancellation cannot reclaim a buffer still used by a send that ignores cancellation");
            var segments = seen.ToArray();
            segments.Should().HaveCount(64);
            foreach (var segment in segments)
            {
                ReferenceEquals(segment.Array, segments[0].Array).Should().BeTrue(
                    "the broadcast shares one plaintext allocation among recipients");
                fixture.ReadBody(segment.AsMemory()).Span.SequenceEqual(body).Should().BeTrue();
            }
        }
        finally
        {
            release.TrySetResult(true);
            await broadcast.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Broadcast_ConcurrentCalls_MustStartInOrderForTargetsBeyondWindow(bool useRouter)
    {
        using var fixture = new BroadcastFixture(useRouter, 96);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveries = fixture.Transports.Select(_ => new ConcurrentQueue<byte>()).ToArray();
        for (var i = 0; i < fixture.Transports.Length; i++)
        {
            var observed = deliveries[i];
            fixture.Transports[i].SendHandler = (data, _) =>
            {
                var marker = fixture.ReadBody(data).Span[0];
                observed.Enqueue(marker);
                return marker == 1 ? releaseFirst.Task : Task.FromResult(true);
            };
        }

        var first = fixture.SendAsync(new byte[] { 1 });
        var second = fixture.SendAsync(new byte[] { 2 });
        releaseFirst.TrySetResult(true);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        foreach (var observed in deliveries)
            observed.Should().Equal(new byte[] { 1, 2 },
                "the later broadcast must not overtake targets not yet started by the first window");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Broadcast_AllTargetsStarted_MustAllowNextBroadcastBeforeSlowSendCompletes(bool useRouter)
    {
        using var fixture = new BroadcastFixture(useRouter, 64);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = 0;
        foreach (var transport in fixture.Transports)
        {
            var isSlow = ReferenceEquals(transport, fixture.Transports[0]);
            transport.SendHandler = (data, _) =>
            {
                if (fixture.ReadBody(data).Span[0] == 2) return Task.FromResult(true);
                if (isSlow) return release.Task;
                if (Interlocked.Increment(ref completed) == fixture.Transports.Length - 1)
                    fastCompleted.TrySetResult();
                return Task.FromResult(true);
            };
        }

        var first = fixture.SendAsync(new byte[] { 1 });
        Task<int>? second = null;
        try
        {
            await fastCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = fixture.SendAsync(new byte[] { 2 });
            await second.WaitAsync(TimeSpan.FromSeconds(5));
            first.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.TrySetResult(true);
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            if (second is not null) await second.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Broadcast_CancelledWhileWaitingForDispatch_MustReturnWithoutSendingAndKeepGateUsable(bool useRouter)
    {
        using var fixture = new BroadcastFixture(useRouter, 96);
        using var cancellation = new CancellationTokenSource();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledSends = 0;
        var laterSends = 0;
        foreach (var transport in fixture.Transports)
        {
            transport.SendHandler = (data, _) =>
            {
                var marker = fixture.ReadBody(data).Span[0];
                if (marker == 1) return release.Task;
                if (marker == 2) Interlocked.Increment(ref cancelledSends);
                if (marker == 3) Interlocked.Increment(ref laterSends);
                return Task.FromResult(true);
            };
        }

        var first = fixture.SendAsync(new byte[] { 1 });
        var cancelled = fixture.SendAsync(new byte[] { 2 }, cancellation.Token);
        try
        {
            cancellation.Cancel();
            (await cancelled.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(0);
            cancelledSends.Should().Be(0, "a cancelled dispatch waiter must not start any target");
            first.IsCompleted.Should().BeFalse("cancelling a queued broadcast must not release another broadcast's in-flight sends");
        }
        finally
        {
            release.TrySetResult(true);
            await Task.WhenAll(first, cancelled).WaitAsync(TimeSpan.FromSeconds(5));
        }

        await fixture.SendAsync(new byte[] { 3 }).WaitAsync(TimeSpan.FromSeconds(5));
        laterSends.Should().Be(96, "the cancelled waiter must neither release nor retain the dispatch gate");
    }

    private static void UpdateMaximum(ref int maximum, int current)
    {
        int previous;
        do
        {
            previous = Volatile.Read(ref maximum);
            if (previous >= current) return;
        } while (Interlocked.CompareExchange(ref maximum, current, previous) != previous);
    }

    private sealed class BroadcastFixture : IDisposable, IServiceProvider
    {
        private readonly ServerChannelManager _manager;
        private readonly LocalPulseRouter? _router;

        internal MockServerTransport[] Transports { get; }

        internal BroadcastFixture(bool useRouter, int count)
        {
            _manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
            for (var i = 0; i < count; i++)
            {
                var id = $"broadcast-{i}";
                var transport = new MockServerTransport(id);
                var channel = _manager.AddChannel(transport);
                var authentication = new AuthenticationContext(id);
                authentication.SetClientAuthentication(id, id);
                channel.SetAuthentication(authentication);
            }

            // Use the manager's stable snapshot order so the gated target is visited first.
            Transports = _manager.GetAuthenticatedChannels()
                .Select(channel => (MockServerTransport)((ServerTransportChannel)channel).Transport)
                .ToArray();
            if (useRouter)
            {
                _router = new LocalPulseRouter(_manager, new GroupManager(), new UserConnectionMapping(),
                    this, NullLogger<LocalPulseRouter>.Instance);
            }
        }

        internal Task<int> SendAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default)
            => _router is null ? _manager.BroadcastAsync(body, cancellationToken) : SendThroughRouterAsync(body, cancellationToken);

        private async Task<int> SendThroughRouterAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
        {
            await _router!.SendAsync(PulseAddress.AllClients("BroadcastHub"), 0x1234, body,
                cancellationToken: cancellationToken);
            return 0;
        }

        internal ReadOnlyMemory<byte> ReadBody(ReadOnlyMemory<byte> data)
        {
            if (_router is null) return data;
            MessagePacket.TryReadFrom(data.Span, out var packet).Should().BeTrue();
            return packet.Payload.ToArray();
        }

        public object? GetService(Type serviceType) => null;
        public void Dispose() => _manager.Dispose();
    }
}
