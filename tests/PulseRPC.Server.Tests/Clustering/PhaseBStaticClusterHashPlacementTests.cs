using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MemoryPack;
using Microsoft.Extensions.DependencyInjection;
using PulseRPC;
using PulseRPC.Clustering;
using PulseRPC.Messaging;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Extensions;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

/// <summary>
/// Phase B 回归：静态成员 + hash placement + 基于 INodeTransport 的最小节点链路。
/// </summary>
public class PhaseBStaticClusterHashPlacementTests
{
    [Fact]
    public void HashPlacementStrategy_MapsHubAndKeyToStableOwnerAcrossRingInstances()
    {
        var nodes = new[] { "node-a", "node-b", "node-c" };
        var strategyA = new HashPlacementStrategy(new NodeConsistentHashRing(nodes));
        var strategyB = new HashPlacementStrategy(new NodeConsistentHashRing(new[] { "node-c", "node-a", "node-b" }));

        var ownerA = strategyA.SelectOwner("RoomHub", "room-42");
        var ownerB = strategyB.SelectOwner("RoomHub", "room-42");

        ownerA.Should().Be(ownerB);
        nodes.Should().Contain(ownerA);
        HashPlacementStrategy.BuildIdentity("RoomHub", "room-42").Should().Be("RoomHub:room-42");
    }

    [Fact]
    public async Task ActorCalls_RequireVersionedTransportBeforeWritingAFrame()
    {
        var transport = new CapturingNodeTransport(Array.Empty<byte>());
        var link = new TransportBackedNodeLink(transport);

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await link.AskActorAsync("node-b", "RoomHub", "room-1", 0x1234, ReadOnlyMemory<byte>.Empty));
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await link.SendActorAsync("node-b", "RoomHub", "room-1", 0x1234, ReadOnlyMemory<byte>.Empty));
        transport.LastFrame.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task TransportBackedNodeLink_SendToConnectionAsync_UsesGatewayRelayProtocol()
    {
        var transport = new CapturingNodeTransport(Array.Empty<byte>());
        var link = new TransportBackedNodeLink(transport);
        var clientFrame = new byte[] { 8, 7, 6 };

        await link.SendToConnectionAsync("gateway-a", "conn-9", clientFrame);

        EnvelopeRelay.TryReadHeader(transport.LastFrame, out var header, out var body).Should().BeTrue();
        header.Type.Should().Be(MessageType.OneWay);
        header.Hub.Should().Be(NodeWireProtocol.GatewayRelayHubName);
        header.MethodId.Should().Be(PulseRPC.Gateway.GatewayProtocolIds.RelayPushFrame);

        var command = MemoryPackSerializer.Deserialize<(string, byte[])>(body.Span);
        command.Item1.Should().Be("conn-9");
        command.Item2.Should().Equal(clientFrame);
    }

    [Fact]
    public async Task TransportBackedNodeLink_AskConnectionAsync_UsesGatewayRelayProtocolAndUnwrapsResponse()
    {
        var clientResponse = new byte[] { 4, 5, 6 };
        var transport = new CapturingNodeTransport(MemoryPackSerializer.Serialize(clientResponse));
        var link = new TransportBackedNodeLink(transport);

        var result = await link.AskConnectionAsync(
            "gateway-a", "conn-9", 0x2345, new byte[] { 1, 2 }, TimeSpan.FromSeconds(3));

        result.ToArray().Should().Equal(clientResponse);
        EnvelopeRelay.TryReadHeader(transport.LastFrame, out var header, out var body).Should().BeTrue();
        header.Type.Should().Be(MessageType.Request);
        header.Hub.Should().Be(NodeWireProtocol.GatewayRelayHubName);
        header.MethodId.Should().Be(PulseRPC.Gateway.GatewayProtocolIds.RelayAskConnection);

        var request = MemoryPackSerializer.Deserialize<(string, ushort, byte[], int)>(body.Span);
        request.Item1.Should().Be("conn-9");
        request.Item2.Should().Be(0x2345);
        request.Item3.Should().Equal(new byte[] { 1, 2 });
        request.Item4.Should().Be(3000);
    }

    [Fact]
    public void AddPulseClustering_WhenNodeTransportRegistered_UsesTransportBackedNodeLink()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<INodeTransport>(new CapturingNodeTransport(Array.Empty<byte>()));

        services.AddPulseClustering(
            topology =>
            {
                topology.LocalNodeId = "node-a";
                topology.Members.Add(new ClusterNodeEndpoint { NodeId = "node-a", Host = "127.0.0.1", Port = 5001 });
                topology.Members.Add(new ClusterNodeEndpoint { NodeId = "node-b", Host = "127.0.0.1", Port = 5002 });
            },
            auth => auth.SharedSecret = "secret");

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<INodeLink>().Should().BeOfType<TransportBackedNodeLink>();
        provider.GetRequiredService<IActorPlacementStrategy>().Should().BeOfType<HashPlacementStrategy>();
    }

    private sealed class CapturingNodeTransport : INodeTransport
    {
        private readonly ReadOnlyMemory<byte> _response;

        public CapturingNodeTransport(ReadOnlyMemory<byte> response) => _response = response;

        public ReadOnlyMemory<byte> LastFrame { get; private set; }

        public ValueTask SendFrameAsync(string targetNodeId, ReadOnlyMemory<byte> framedPacket, CancellationToken cancellationToken = default)
        {
            LastFrame = framedPacket;
            return default;
        }

        public ValueTask<ReadOnlyMemory<byte>> AskFrameAsync(string targetNodeId, ReadOnlyMemory<byte> framedPacket, CancellationToken cancellationToken = default)
        {
            LastFrame = framedPacket;
            return new ValueTask<ReadOnlyMemory<byte>>(_response);
        }
    }
}
