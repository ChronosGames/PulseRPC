using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PulseRPC.Clustering;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Contexts;
using PulseRPC.Server.Gateway;
using PulseRPC.Server.Security;
using PulseRPC.Server.Transport;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

/// <summary>
/// 回归测试：<see cref="ClusterInternalHub"/>（§P4/§P5 §10 多跳回执）——
/// 未通过节点互信鉴权时必须拒绝转发；携带 <c>(sourceNodeId, replyTo)</c> 的网关中转调用必须
/// 惰性注册虚拟连接并在被调 Actor 执行期间把 <see cref="PulseContext.CurrentConnectionId"/>
/// 临时切换为该虚拟连接标识（调用结束后必须恢复），从而支持后续经 <c>Clients.Client(...)</c> 多跳回执。
/// </summary>
public class ClusterInternalHubTests
{
    private static (ClusterInternalHub Hub, IServerChannelManager ChannelManager, IServiceRoutingTable RoutingTable) CreateHub()
    {
        var authenticator = Substitute.For<INodeAuthenticator>();
        var channelManager = Substitute.For<IServerChannelManager>();
        var nodeLink = Substitute.For<INodeLink>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        var routingTable = Substitute.For<IServiceRoutingTable>();
        routingTable.IsProtocolIdValid(Arg.Any<string>(), Arg.Any<ushort>()).Returns(true);

        var directory = Substitute.For<IActorDirectory>();
        directory.ResolveAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ActorPlacement("node-local", "lease-1", DateTime.UtcNow.AddHours(1).Ticks));

        var hub = new ClusterInternalHub(
            authenticator, channelManager, nodeLink, serviceProvider,
            NullLogger<ClusterInternalHub>.Instance, routingTable,
            actorDirectory: directory,
            topologyOptions: Options.Create(new ClusterTopologyOptions { LocalNodeId = "node-local" }));

        return (hub, channelManager, routingTable);
    }

    private static IDisposable EnterNodeConnectionScope(CancellationToken cancellationToken = default)
    {
        var authContext = new AuthenticationContext("peer-conn-1");
        authContext.SetServiceAuthentication("node-backend-1", "node-backend-1", token: NodeConnectionGate.NodeConnectionScope,
            scopes: new[] { NodeConnectionGate.NodeConnectionScope });
        authContext.Properties[NodeWireProtocol.NegotiatedNodeIdPropertyName] = "node-backend-1";
        authContext.Properties[NodeWireProtocol.NegotiatedWireVersionPropertyName] = NodeWireProtocol.CurrentWireVersion;
        authContext.Properties[NodeWireProtocol.NegotiatedCapabilitiesPropertyName] = NodeWireProtocol.SupportedCapabilities;
        // FromAuthenticationContext 本身不会回填 ConnectionId（真实管线中由 transport 提供），测试里显式补上，
        // 以验证虚拟连接切换前后 CurrentConnectionId 的往返。
        return PulseContext.SetContext(PulseContextData.FromAuthenticationContext(authContext) with
        {
            ConnectionId = "peer-conn-1",
            CancellationToken = cancellationToken,
        });
    }

    private static byte[] CreateEnvelope(string key, ushort protocolId, string sourceNodeId = "",
        string replyTo = "", Guid messageId = default)
        => NodeWireProtocol.SerializeActorInvocation(new NodeActorInvocationEnvelope
        {
            WireVersion = NodeWireProtocol.CurrentWireVersion,
            Hub = "RoomHub",
            Key = key,
            ProtocolId = protocolId,
            Body = [],
            SourceNodeId = sourceNodeId,
            ReplyTo = replyTo,
            MessageId = messageId,
            LeaseId = "lease-1",
        });

    [Fact]
    public async Task SendActorV2Async_WithoutNodeConnectionAuthentication_MustThrowUnauthorized()
    {
        var (hub, channelManager, _) = CreateHub();

        var act = async () => await hub.SendActorV2Async(CreateEnvelope("room-1", 0x1111));

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        channelManager.DidNotReceiveWithAnyArgs().GetOrRegisterVirtualChannel(default!, default!);
    }

    [Fact]
    public async Task SendActorV2Async_WithSourceNodeIdAndReplyTo_MustRegisterVirtualChannel_AndSwitchCurrentConnectionIdDuringRouting()
    {
        var (hub, channelManager, routingTable) = CreateHub();
        var virtualChannel = Substitute.For<IServerChannel>();
        channelManager.GetOrRegisterVirtualChannel(Arg.Any<string>(), Arg.Any<Func<string, IServerChannel>>())
            .Returns(virtualChannel);

        string? connectionIdDuringRouting = null;
        CallSourceType? sourceTypeDuringRouting = null;
        string? userIdDuringRouting = "not-captured";
        IReadOnlySet<string>? permissionsDuringRouting = null;
        string? serviceNameDuringRouting = null;
        string? serviceKeyDuringRouting = null;
        routingTable.RouteByProtocolIdAsync(Arg.Any<IServiceProvider>(), "RoomHub", 0x2222, "room-9", Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                connectionIdDuringRouting = PulseContext.CurrentConnectionId;
                sourceTypeDuringRouting = PulseContext.Current?.SourceType;
                userIdDuringRouting = PulseContext.CurrentUserId;
                permissionsDuringRouting = PulseContext.Current?.Permissions;
                serviceNameDuringRouting = PulseContext.Current?.ServiceName;
                serviceKeyDuringRouting = PulseContext.CurrentServiceKey;
                return new ValueTask<object?>((object?)null);
            });

        using (EnterNodeConnectionScope())
        {
            await hub.SendActorV2Async(CreateEnvelope("room-9", 0x2222, sourceNodeId: "gateway-1", replyTo: "client-conn-3"));

            // 调用结束后当前上下文（鉴权作用域）中的连接 Id 必须已恢复，不残留虚拟连接标识。
            PulseContext.CurrentConnectionId.Should().Be("peer-conn-1");
            PulseContext.Current?.SourceType.Should().Be(CallSourceType.InternalService);
        }

        connectionIdDuringRouting.Should().Be(GatewayVirtualChannel.ComposeId("gateway-1", "client-conn-3"));
        sourceTypeDuringRouting.Should().Be(CallSourceType.ExternalUser);
        userIdDuringRouting.Should().BeNull("未附带调用方身份的网关调用必须使用匿名上下文");
        permissionsDuringRouting.Should().BeEmpty("Gateway 业务调用不得继承 cluster-node 权限");
        serviceNameDuringRouting.Should().Be("RoomHub");
        serviceKeyDuringRouting.Should().Be("room-9");
        channelManager.Received(1).GetOrRegisterVirtualChannel(
            GatewayVirtualChannel.ComposeId("gateway-1", "client-conn-3"), Arg.Any<Func<string, IServerChannel>>());
    }

    [Fact]
    public async Task SendActorV2Async_WithoutReplyTo_MustNotRegisterVirtualChannel_AndLeaveConnectionIdUnchanged()
    {
        var (hub, channelManager, routingTable) = CreateHub();
        using var cts = new CancellationTokenSource();
        string? connectionIdDuringRouting = null;
        routingTable.RouteByProtocolIdAsync(Arg.Any<IServiceProvider>(), "RoomHub", 0x3333, "room-1", Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                connectionIdDuringRouting = PulseContext.CurrentConnectionId;
                return new ValueTask<object?>((object?)null);
            });

        using (EnterNodeConnectionScope(cts.Token))
        {
            await hub.SendActorV2Async(CreateEnvelope("room-1", 0x3333));
        }

        connectionIdDuringRouting.Should().Be("peer-conn-1");
        await routingTable.Received(1).RouteByProtocolIdAsync(
            Arg.Any<IServiceProvider>(),
            "RoomHub",
            0x3333,
            "room-1",
            Arg.Any<ReadOnlyMemory<byte>>(),
            cts.Token);
        channelManager.DidNotReceiveWithAnyArgs().GetOrRegisterVirtualChannel(default!, default!);
    }

    [Fact]
    public async Task AskActorV2Async_WhenRoutingResultIsNull_MustReturnEmptyArray_WithoutTouchingSerializerRegistry()
    {
        var (hub, _, routingTable) = CreateHub();
        routingTable.RouteByProtocolIdAsync(Arg.Any<IServiceProvider>(), "RoomHub", 0x4444, "k", Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<object?>((object?)null));

        byte[] result;
        using (EnterNodeConnectionScope())
        {
            result = await hub.AskActorV2Async(CreateEnvelope("k", 0x4444));
        }

        result.Should().BeEmpty();
    }

    /// <summary>
    /// §P6/§10.3：跨节点转发的 <c>SendActorV2Async</c> 携带非空 MessageId 时，第二次收到同一
    /// <c>(hub,key,messageId)</c> 必须被去重跳过，不重复执行——支撑 <c>ClusterPulseRouter</c> 在
    /// <see cref="PulseRPC.DeliveryMode.ExactlyOnce"/> 下的跨节点重试不会造成远端重复生效。
    /// </summary>
    [Fact]
    public async Task SendActorV2Async_WithSameMessageId_MustSkipSecondExecution()
    {
        var (hub, _, routingTable) = CreateHub();
        var callCount = 0;
        routingTable.RouteByProtocolIdAsync(Arg.Any<IServiceProvider>(), "RoomHub", 0x6666, "room-1", Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callCount++;
                return new ValueTask<object?>((object?)null);
            });
        var messageId = Guid.NewGuid();

        using (EnterNodeConnectionScope())
        {
            await hub.SendActorV2Async(CreateEnvelope("room-1", 0x6666, messageId: messageId));
            await hub.SendActorV2Async(CreateEnvelope("room-1", 0x6666, messageId: messageId));
        }

        callCount.Should().Be(1, "同一 MessageId 的第二次转发应被去重跳过");
    }

    [Fact]
    public async Task SendActorV2Async_WithEmptyMessageId_MustAlwaysExecute_NoDedup()
    {
        var (hub, _, routingTable) = CreateHub();
        var callCount = 0;
        routingTable.RouteByProtocolIdAsync(Arg.Any<IServiceProvider>(), "RoomHub", 0x7777, "room-1", Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callCount++;
                return new ValueTask<object?>((object?)null);
            });

        using (EnterNodeConnectionScope())
        {
            await hub.SendActorV2Async(CreateEnvelope("room-1", 0x7777));
            await hub.SendActorV2Async(CreateEnvelope("room-1", 0x7777));
        }

        callCount.Should().Be(2, "未携带 MessageId（Guid.Empty）表示调用方未要求去重，应始终执行");
    }

    [Fact]
    public async Task SendActorV2Async_WithMessageId_WhenExecutionFails_MustReleaseReservation_ForSubsequentRetry()
    {
        var (hub, _, routingTable) = CreateHub();
        var callCount = 0;
        routingTable.RouteByProtocolIdAsync(Arg.Any<IServiceProvider>(), "RoomHub", 0x8888, "room-1", Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callCount++;
                throw new InvalidOperationException("boom");
            });
        var messageId = Guid.NewGuid();

        using (EnterNodeConnectionScope())
        {
            var first = async () => await hub.SendActorV2Async(CreateEnvelope("room-1", 0x8888, messageId: messageId));
            await first.Should().ThrowAsync<InvalidOperationException>();

            var second = async () => await hub.SendActorV2Async(CreateEnvelope("room-1", 0x8888, messageId: messageId));
            await second.Should().ThrowAsync<InvalidOperationException>();
        }

        callCount.Should().Be(2, "首次执行失败应释放去重预占，第二次携带同一 MessageId 的调用应重新尝试而不是被跳过");
    }
}
