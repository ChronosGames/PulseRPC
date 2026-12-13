using Microsoft.Extensions.Logging;
using PulseRPC.Abstractions.Clustering;
using PulseRPC.Benchmark.Clustering;
using PulseRPC.Clustering;
using PulseRPC.Messaging;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

[Collection(ThreeNodeTcpEndToEndCollection.Name)]
public sealed class NodeLeaseFencingTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("expired")]
    [InlineData("migrating")]
    [InlineData("owner")]
    [InlineData("generation")]
    public async Task AuthenticatedTcp_LeaseRejectionMustHaveDistinctCodeWithoutExecutionOrReplay(string reason)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(new ThreeNodeTcpTopologyOptions
        {
            UseProductionDispatcher = true,
            RequestTimeout = TimeSpan.FromSeconds(3),
            CallTimeout = TimeSpan.FromSeconds(3),
            LeaseDuration = TimeSpan.FromMinutes(1),
            MinimumLogLevel = LogLevel.None
        }, deadline.Token);
        var store = topology.GetLeaseStore(ThreeNodeTcpTopology.NodeC);
        var transport = topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        await ((IVersionedNodeTransport)transport).GetSessionAsync(ThreeNodeTcpTopology.NodeC, deadline.Token);
        const string key = "lease-fencing-probe";
        var requestLease = "unissued-lease-secret";
        if (reason != "missing")
        {
            var original = await store.ActivateAsync(ThreeNodeTcpTopology.TerminalHub, key,
                reason == "owner" ? ThreeNodeTcpTopology.NodeA : ThreeNodeTcpTopology.NodeC,
                TimeSpan.FromMinutes(1), deadline.Token);
            requestLease = original.LeaseId;
            if (reason == "generation")
            {
                await store.ReleaseAsync(ThreeNodeTcpTopology.TerminalHub, key, original.NodeId, original.LeaseId, deadline.Token);
                var replacement = await store.ActivateAsync(ThreeNodeTcpTopology.TerminalHub, key,
                    original.NodeId, TimeSpan.FromMinutes(1), deadline.Token);
                Assert.NotEqual(original.LeaseId, replacement.LeaseId);
            }
            else if (reason == "expired")
            {
                Assert.True(await store.RenewAsync(ThreeNodeTcpTopology.TerminalHub, key, original.NodeId,
                    original.LeaseId, TimeSpan.FromMilliseconds(1), deadline.Token));
                while (await store.ResolveAsync(ThreeNodeTcpTopology.TerminalHub, key, deadline.Token) is not null)
                    await Task.Delay(1, deadline.Token);
            }
            else if (reason == "migrating")
            {
                Assert.True(await ((IActorLeaseMigration)store).ReserveMigrationAsync(
                    ThreeNodeTcpTopology.TerminalHub, key, original.NodeId, original.LeaseId,
                    ThreeNodeTcpTopology.NodeA, "migration-secret", deadline.Token));
            }
        }

        var invocation = new NodeActorInvocationEnvelope
        {
            WireVersion = NodeWireProtocol.CurrentWireVersion,
            Hub = ThreeNodeTcpTopology.TerminalHub,
            Key = key,
            ProtocolId = ThreeNodeTcpTopology.TerminalProtocolId,
            MessageId = Guid.NewGuid(),
            LeaseId = requestLease,
            // Fencing must reject before business payload deserialization or execution.
            Body = new byte[] { 0xFF }
        };
        var frame = NodeWireProtocol.BuildFrame(MessageType.Request, NodeWireProtocol.ClusterInternalHubName,
            NodeWireProtocol.AskActorV2ProtocolId,
            NodeWireProtocol.SerializeByteArrayArgument(NodeWireProtocol.SerializeActorInvocation(invocation)),
            MessageFlags.RequireResponse);
        var failure = await Record.ExceptionAsync(async () =>
            await transport.AskFrameAsync(ThreeNodeTcpTopology.NodeC, frame, deadline.Token));
        var remote = Assert.IsType<PulseRemoteException>(failure);
        Assert.Equal("ACTOR_LEASE_FENCED", remote.ErrorCode);
        Assert.DoesNotContain(requestLease, remote.Message);
        Assert.DoesNotContain("migration-secret", remote.Message);
        // This is the origin's direct response: default local error details contain
        // only the exception type. An intermediate hop would suppress opaque details.
        Assert.Equal("PulseRPC.Server.Clustering.ActorLeaseFencingException", remote.ErrorDetails);
        Assert.DoesNotContain(requestLease, remote.ErrorDetails);
        Assert.DoesNotContain("migration-secret", remote.ErrorDetails);
        Assert.Equal(0, topology.EntryExecutionCount);
        Assert.Equal(0, topology.TerminalExecutionCount);

        // A fresh, valid authenticated request still works on the same topology.
        Assert.Equal("control|node-a>node-b>node-c", await topology.InvokeAsync("control", deadline.Token));
        Assert.Equal(1, topology.EntryExecutionCount);
        Assert.Equal(1, topology.TerminalExecutionCount);
    }
}
