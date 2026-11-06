using Microsoft.Extensions.Logging;
using PulseRPC.Benchmark.Clustering;
using PulseRPC.Benchmark.Soak;
using PulseRPC.Clustering;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

[Collection(ThreeNodeTcpEndToEndCollection.Name)]
public sealed class ClusterRecoveryLeaseTests
{
    [Fact]
    public async Task FirstSuccessfulRpc_CanBeFollowedByFencingBeforeTheOwnerRenews()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        ClusterTcpFaultProxy? proxy = null;
        await using var topology = await ThreeNodeTcpTopology.StartAsync(new ThreeNodeTcpTopologyOptions
        {
            UseProductionDispatcher = true,
            LeaseDuration = TimeSpan.FromSeconds(30),
            RequestTimeout = TimeSpan.FromSeconds(5),
            CallTimeout = TimeSpan.FromSeconds(5),
            MinimumLogLevel = LogLevel.None,
            AdvertisePort = (node, port) => node == ThreeNodeTcpTopology.NodeC
                ? (proxy = new ClusterTcpFaultProxy(port)).Port : port
        }, deadline.Token);
        await using var proxyLifetime = proxy!;
        await topology.InvokeAsync("warmup", deadline.Token);
        await topology.StopNodeCAsync(deadline.Token);
        await topology.RestartNodeCAsync(deadline.Token);
        // Establish the new connection before controlling the remaining lease TTL.
        for (var attempt = 0; ; attempt++)
        {
            try { await topology.InvokeAsync("reconnect-" + attempt, deadline.Token); break; }
            catch (IOException) { await Task.Delay(50, deadline.Token); }
        }
        var store = topology.GetLeaseStore(ThreeNodeTcpTopology.NodeC);
        var lease = (await store.ResolveAsync(ThreeNodeTcpTopology.TerminalHub, "terminal", deadline.Token))!.Value;
        Assert.True(await store.RenewAsync(ThreeNodeTcpTopology.TerminalHub, "terminal", lease.NodeId,
            lease.LeaseId, TimeSpan.FromMilliseconds(500), deadline.Token));
        Assert.Equal("probe|node-a>node-b>node-c", await topology.InvokeAsync("probe", deadline.Token));
        var firstSuccessfulLease = await store.ResolveAsync(ThreeNodeTcpTopology.TerminalHub, "terminal", deadline.Token);
        Assert.NotNull(firstSuccessfulLease);

        // A successful response does not prove that the restarted owner's heartbeat
        // has renewed this generation. Delay the next frame across its expiry.
        proxy!.SetDelay(TimeSpan.FromMilliseconds(750));
        var failure = await Record.ExceptionAsync(async () => await topology.InvokeAsync("in-transit", deadline.Token));
        proxy.SetDelay(TimeSpan.Zero);
        Assert.Equal("ACTOR_LEASE_FENCED", Assert.IsType<PulseRemoteException>(failure).ErrorCode);
        Assert.False(ClusterRpcSoak.IsRecoveryConfirmed(null, firstSuccessfulLease));
    }

    [Fact]
    public void RecoveryRequiresSuccessfulProbesAcrossARenewalOfTheSameGeneration()
    {
        var first = new ActorPlacement(ThreeNodeTcpTopology.NodeC, "lease-1", DateTime.UtcNow.AddSeconds(2).Ticks);
        Assert.False(ClusterRpcSoak.IsRecoveryConfirmed(null, first));
        Assert.False(ClusterRpcSoak.IsRecoveryConfirmed(first, first));
        Assert.False(ClusterRpcSoak.IsRecoveryConfirmed(first, null));
        Assert.False(ClusterRpcSoak.IsRecoveryConfirmed(first,
            new ActorPlacement(ThreeNodeTcpTopology.NodeC, "lease-2", first.ExpiresAtUtcTicks + 1)));
        Assert.False(ClusterRpcSoak.IsRecoveryConfirmed(first,
            new ActorPlacement(ThreeNodeTcpTopology.NodeB, first.LeaseId, first.ExpiresAtUtcTicks + 1)));
        Assert.False(ClusterRpcSoak.IsRecoveryConfirmed(first,
            new ActorPlacement(first.NodeId, first.LeaseId, first.ExpiresAtUtcTicks + 1, true)));
        Assert.False(ClusterRpcSoak.IsRecoveryConfirmed(first,
            new ActorPlacement(first.NodeId, first.LeaseId, DateTime.UtcNow.AddSeconds(-1).Ticks)));
        Assert.True(ClusterRpcSoak.IsRecoveryConfirmed(first,
            new ActorPlacement(first.NodeId, first.LeaseId, first.ExpiresAtUtcTicks + 1)));
    }
}
