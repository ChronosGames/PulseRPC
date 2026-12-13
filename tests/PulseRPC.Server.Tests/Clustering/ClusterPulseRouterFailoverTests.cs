using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MemoryPack;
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

/// <summary>
/// P7 故障接管：<see cref="ClusterPulseRouter"/> 在跨节点 Actor 调用失败时上报节点健康、把故障节点
/// 移出存活集并把 <c>(Hub, Key)</c> 重新映射到存活节点后重试（属主接管）。
/// </summary>
public class ClusterPulseRouterFailoverTests
{
    private const string Local = "node-local";
    private const string A = "node-a";
    private const string B = "node-b";

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public static readonly EmptyServiceProvider Instance = new();
        public object? GetService(Type serviceType) => null;
    }

    private static LocalPulseRouter CreateLocal()
        => new(
            new ServerChannelManager(NullLogger<ServerChannelManager>.Instance),
            new GroupManager(),
            new UserConnectionMapping(),
            EmptyServiceProvider.Instance,
            NullLogger<LocalPulseRouter>.Instance);

    private static StaticClusterMembership CreateMembership(int failureThreshold)
    {
        var topology = new ClusterTopologyOptions
        {
            LocalNodeId = Local,
            Members =
            {
                new ClusterNodeEndpoint { NodeId = Local, Host = "127.0.0.1", Port = 5000 },
                new ClusterNodeEndpoint { NodeId = A, Host = "127.0.0.1", Port = 5001 },
                new ClusterNodeEndpoint { NodeId = B, Host = "127.0.0.1", Port = 5002 },
            },
        };
        return new StaticClusterMembership(
            Options.Create(topology),
            Options.Create(new StaticClusterMembershipOptions
            {
                FailureThreshold = failureThreshold,
                QuarantineDuration = TimeSpan.FromMinutes(10), // 测试期间不触发自动半开恢复
            }));
    }

    /// <summary>找到一个在全成员环中属主为 <paramref name="fullOwner"/>、在去掉 A 后的环中属主为 <paramref name="reducedOwner"/> 的 Key。</summary>
    private static string FindKeyForFailover(string fullOwner, string reducedOwner)
    {
        var full = new NodeConsistentHashRing(new[] { Local, A, B });
        var reduced = new NodeConsistentHashRing(new[] { Local, B });
        for (var i = 0; i < 100_000; i++)
        {
            var key = $"actor-{i}";
            if (full.GetOwner(HashPlacementStrategy.BuildIdentity("RoomHub", key)) == fullOwner
                && reduced.GetOwner(HashPlacementStrategy.BuildIdentity("RoomHub", key)) == reducedOwner)
            {
                return key;
            }
        }

        throw new InvalidOperationException("未能构造出满足故障接管路径的 Key，测试环境哈希分布异常。");
    }

    private static ClusterPulseRouter CreateRouter(StaticClusterMembership membership, INodeLink nodeLink,
        IActorDirectory? directory = null, ClusterTopologyOptions? options = null)
    {
        var ring = new NodeConsistentHashRing(new[] { Local, A, B });
        var actorDirectory = directory ?? new LeaseActorDirectory(
            Options.Create(new LeaseActorDirectoryOptions
            {
                LeaseDuration = TimeSpan.FromMilliseconds(40),
            }));
        var backplane = Substitute.For<IPulseBackplane>();
        backplane.Subscribe(Arg.Any<BackplaneMessageHandler>()).Returns(Substitute.For<IDisposable>());
        var topology = Options.Create(options ?? new ClusterTopologyOptions { LocalNodeId = Local });

        return new ClusterPulseRouter(
            CreateLocal(), ring, actorDirectory, nodeLink, backplane, topology,
            NullLogger<ClusterPulseRouter>.Instance,
            new DeliveryRetryOptions { MaxAttempts = 1 },
            membership);
    }

    [Fact]
    public async Task SendAsync_AtLeastOnce_WhenFailedOwnerKeepsRenewing_UsesTotalDeadline()
    {
        using var membership = CreateMembership(failureThreshold: 1);
        var key = FindKeyForFailover(A, B);
        var directory = Substitute.For<IActorDirectory>();
        directory.ActivateAsync("RoomHub", key, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new ActorPlacement(A, "lease-a", DateTime.UtcNow.AddSeconds(1).Ticks)));
        directory.ResolveAsync("RoomHub", key, Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult<ActorPlacement?>(new ActorPlacement(A, "lease-a", DateTime.UtcNow.AddSeconds(1).Ticks)));
        var nodeLink = Substitute.For<INodeLink>();
        nodeLink.SendActorAsync(A, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ushort>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(),
                Arg.Any<Guid>(), Arg.Any<string>())
            .Returns(ValueTask.FromException(new System.IO.IOException("node link unavailable; Redis still reachable")));
        using var router = CreateRouter(membership, nodeLink, directory,
            new ClusterTopologyOptions { LocalNodeId = Local, CallTimeout = TimeSpan.FromMilliseconds(100) });
        using var cleanup = new CancellationTokenSource();
        var call = router.SendAsync(PulseAddress.Actor("RoomHub", key), 0x1234, ReadOnlyMemory<byte>.Empty,
            DeliveryMode.AtLeastOnce, cleanup.Token).AsTask();
        try
        {
            var finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(2)));
            finished.Should().BeSameAs(call, "the total deadline must bound lease handoff even while the owner renews");
            await ((Func<Task>)(() => call)).Should().ThrowAsync<TimeoutException>();
        }
        finally
        {
            cleanup.Cancel();
            try { await call; } catch (Exception) { }
        }
    }

    [Fact]
    public async Task AskAsync_WhenDirectoryIgnoresCancellation_UsesTotalDeadlineWithoutLaterSending()
    {
        using var membership = CreateMembership(failureThreshold: 1);
        var key = FindKeyForFailover(A, B);
        var placement = new TaskCompletionSource<ActorPlacement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var directory = Substitute.For<IActorDirectory>();
        directory.ActivateAsync("RoomHub", key, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<ActorPlacement>(placement.Task));
        var nodeLink = Substitute.For<INodeLink>();
        using var router = CreateRouter(membership, nodeLink, directory,
            new ClusterTopologyOptions { LocalNodeId = Local, CallTimeout = TimeSpan.FromMilliseconds(50) });
        using var cleanup = new CancellationTokenSource();
        var call = router.AskAsync(PulseAddress.Actor("RoomHub", key), 0x1234, ReadOnlyMemory<byte>.Empty, cleanup.Token).AsTask();
        try
        {
            var finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(2)));
            finished.Should().BeSameAs(call);
            await ((Func<Task>)(() => call)).Should().ThrowAsync<TimeoutException>();
        }
        finally
        {
            cleanup.Cancel();
            placement.TrySetResult(new ActorPlacement(A, "lease-a", DateTime.UtcNow.AddMinutes(1).Ticks));
            try { await call; } catch (Exception) { }
        }
        await Task.Delay(25);
        nodeLink.ReceivedCalls().Should().BeEmpty("expired calls must not send after a late directory response");
    }

    [Fact]
    public async Task SendAsync_AtMostOnce_WhenExecutionSucceededButAckIsLost_DoesNotReplay()
    {
        using var membership = CreateMembership(failureThreshold: 1);
        var nodeLink = Substitute.For<INodeLink>();
        var executions = 0;
        nodeLink.SendActorAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ushort>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(),
                Arg.Any<Guid>(), Arg.Any<string>())
            .Returns(call =>
            {
                executions++;
                return call.ArgAt<string>(0) == A
                    ? ValueTask.FromException(new System.IO.IOException("ACK lost after execution"))
                    : ValueTask.CompletedTask;
            });
        using var router = CreateRouter(membership, nodeLink);
        var key = FindKeyForFailover(A, B);

        var action = async () => await router.SendAsync(PulseAddress.Actor("RoomHub", key), 0x1234,
            ReadOnlyMemory<byte>.Empty, DeliveryMode.AtMostOnce);

        await action.Should().ThrowAsync<System.IO.IOException>();
        executions.Should().Be(1);
        membership.LiveNodeIds.Should().NotContain(A);
    }

    [Fact]
    public async Task AskAsync_WhenExecutionSucceededButResponseIsLost_DoesNotReplay()
    {
        using var membership = CreateMembership(failureThreshold: 1);
        var nodeLink = Substitute.For<INodeLink>();
        var executions = 0;
        nodeLink.AskActorAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ushort>(),
                Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(),
                Arg.Any<string>())
            .Returns(call =>
            {
                executions++;
                return call.ArgAt<string>(0) == A
                    ? ValueTask.FromException<ReadOnlyMemory<byte>>(new TimeoutException("response lost after execution"))
                    : ValueTask.FromResult<ReadOnlyMemory<byte>>(ReadOnlyMemory<byte>.Empty);
            });
        using var router = CreateRouter(membership, nodeLink);
        var key = FindKeyForFailover(A, B);

        var action = async () => await router.AskAsync(PulseAddress.Actor("RoomHub", key), 0x1234,
            ReadOnlyMemory<byte>.Empty);

        await action.Should().ThrowAsync<TimeoutException>();
        executions.Should().Be(1);
        membership.LiveNodeIds.Should().NotContain(A);
    }

    [Fact]
    public async Task SendAsync_WhenOwnerNodeFails_MustFailoverToSurvivingRemoteOwner()
    {
        using var membership = CreateMembership(failureThreshold: 1);
        var nodeLink = Substitute.For<INodeLink>();

        // A 不可达：抛异常；B 正常。
        nodeLink
            .SendActorAsync(A, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ushort>(), Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<Guid>(), Arg.Any<string>())
            .Returns(_ => throw new TimeoutException("node-a unreachable"));

        var router = CreateRouter(membership, nodeLink);
        var key = FindKeyForFailover(fullOwner: A, reducedOwner: B);
        var body = MemoryPackSerializer.Serialize("failover-payload");

        await router.SendAsync(PulseAddress.Actor("RoomHub", key), 0x1234, body, DeliveryMode.AtLeastOnce);

        // 首次尝试打到故障节点 A（失败），接管后重试到存活节点 B（成功）。
        await nodeLink.Received().SendActorAsync(A, "RoomHub", key, 0x1234, Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<Guid>(), Arg.Any<string>());
        await nodeLink.Received(1).SendActorAsync(B, "RoomHub", key, 0x1234, Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<Guid>(), Arg.Any<string>());

        membership.LiveNodeIds.Should().NotContain(A);
        membership.LiveNodeIds.Should().Contain(B);
    }

    [Fact]
    public async Task SendAsync_FailoverRetries_MustCarrySameMessageIdForExactlyOnceDedup()
    {
        using var membership = CreateMembership(failureThreshold: 1);
        var nodeLink = Substitute.For<INodeLink>();

        var capturedMessageIds = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        nodeLink
            .SendActorAsync(A, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ushort>(), Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<Guid>(), Arg.Any<string>())
            .Returns(ci => { capturedMessageIds.Add(ci.ArgAt<Guid>(8)); throw new TimeoutException("node-a unreachable"); });
        nodeLink
            .SendActorAsync(B, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ushort>(), Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<Guid>(), Arg.Any<string>())
            .Returns(ci => { capturedMessageIds.Add(ci.ArgAt<Guid>(8)); return ValueTask.CompletedTask; });

        var router = CreateRouter(membership, nodeLink);
        var key = FindKeyForFailover(fullOwner: A, reducedOwner: B);

        await router.SendAsync(PulseAddress.Actor("RoomHub", key), 0x1234, MemoryPackSerializer.Serialize("x"), DeliveryMode.ExactlyOnce);

        // 故障接管的两次尝试（A 失败 + B 成功）必须携带同一个非空 messageId，使远端 Actor 侧去重生效。
        capturedMessageIds.Should().HaveCountGreaterThanOrEqualTo(2);
        capturedMessageIds.Distinct().Should().HaveCount(1);
        capturedMessageIds.Should().NotContain(Guid.Empty);
    }

    [Fact]
    public async Task SendAsync_WithExplicitNodeId_MustNotFailover()
    {
        using var membership = CreateMembership(failureThreshold: 1);
        var nodeLink = Substitute.For<INodeLink>();
        nodeLink
            .SendActorAsync(A, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ushort>(), Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<Guid>(), Arg.Any<string>())
            .Returns(_ => throw new TimeoutException("node-a unreachable"));

        var router = CreateRouter(membership, nodeLink);
        var body = MemoryPackSerializer.Serialize("explicit");

        // 显式指定目标节点 A：即使 A 失败也不做属主接管，原样抛出。
        var act = async () => await router.SendAsync(PulseAddress.Actor("RoomHub", "any-key", A), 0x1234, body, DeliveryMode.AtLeastOnce);

        await act.Should().ThrowAsync<TimeoutException>();
        await nodeLink.DidNotReceive().SendActorAsync(B, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ushort>(), Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<Guid>(), Arg.Any<string>());
    }

    [Fact]
    public async Task AskAsync_WhenRemoteBusinessCallFails_MustNotQuarantineOrFailover()
    {
        using var membership = CreateMembership(failureThreshold: 1);
        var nodeLink = Substitute.For<INodeLink>();
        nodeLink
            .AskActorAsync(A, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ushort>(), Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<string>())
            .Returns(ValueTask.FromException<ReadOnlyMemory<byte>>(
                new InvalidOperationException("remote business rejection")));

        var router = CreateRouter(membership, nodeLink);
        var key = FindKeyForFailover(fullOwner: A, reducedOwner: B);

        var act = async () => await router.AskAsync(
            PulseAddress.Actor("RoomHub", key),
            0x1234,
            MemoryPackSerializer.Serialize("business-error"));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("remote business rejection");
        membership.LiveNodeIds.Should().Contain(A);
        await nodeLink.DidNotReceive().AskActorAsync(
            B,
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<ushort>(),
            Arg.Any<ReadOnlyMemory<byte>>(),
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<string>());
    }
}
