using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using PulseRPC.Benchmark.Clustering;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

[Collection(ThreeNodeTcpEndToEndCollection.Name)]
public sealed class ClusterRpcFaultSoakTests
{
    [Theory]
    [InlineData(15, null, false)]
    [InlineData(16, null, true)]
    [InlineData(16, 32, false)]
    public async Task SharedNodeConnection_HealthyTrafficRequiresAnAvailableExecutionSlot(
        int blockedCalls, int? connectionConcurrency, bool healthyTimesOut)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(new ThreeNodeTcpTopologyOptions
        {
            UseProductionDispatcher = true,
            MaxConcurrentMessagesPerConnection = connectionConcurrency,
            MinimumLogLevel = LogLevel.Critical,
            RequestTimeout = TimeSpan.FromSeconds(3),
            CallTimeout = TimeSpan.FromSeconds(3),
        }, deadline.Token);
        await topology.InvokeAsync("warmup", deadline.Token);
        topology.PauseBeforeTerminalForward();
        var blocked = Enumerable.Range(0, blockedCalls)
            .Select(index => topology.InvokeAsync("blocked-" + index, deadline.Token).AsTask()).ToArray();
        try
        {
            while (topology.EntryExecutionCount != blockedCalls + 1)
                await Task.Delay(5, deadline.Token);
            using var healthyDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            healthyDeadline.CancelAfter(TimeSpan.FromMilliseconds(250));
            var healthy = async () => await topology.InvokeHealthyAsync("healthy-probe", healthyDeadline.Token);
            if (healthyTimesOut)
                await healthy.Should().ThrowAsync<OperationCanceledException>();
            else
                (await healthy()).Should().Be("healthy-probe|node-a>node-b");
        }
        finally
        {
            topology.ResumeTerminalForward();
            await Task.WhenAll(blocked).WaitAsync(deadline.Token);
        }
        (await topology.InvokeHealthyAsync("after-release", deadline.Token))
            .Should().Be("after-release|node-a>node-b");
    }

    [Fact]
    public async Task ProductionNodeProfile_BlackholeIsBounded_HealthyPeerTrafficContinues_AndReconnectDoesNotReplay()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        ClusterTcpFaultProxy? proxy = null;
        var executions = new ConcurrentDictionary<string, int>();
        await using var topology = await ThreeNodeTcpTopology.StartAsync(new ThreeNodeTcpTopologyOptions
        {
            UseProductionDispatcher = true,
            MinimumLogLevel = LogLevel.Critical,
            RequestTimeout = TimeSpan.FromMilliseconds(350),
            ConnectTimeout = TimeSpan.FromMilliseconds(350),
            CallTimeout = TimeSpan.FromMilliseconds(350),
            LeaseDuration = TimeSpan.FromMilliseconds(300),
            RecoveryTtl = TimeSpan.FromMilliseconds(200),
            AdvertisePort = (node, port) => node == ThreeNodeTcpTopology.NodeC
                ? (proxy = new ClusterTcpFaultProxy(port)).Port : port,
            OnBusinessExecution = (_, payload) => executions.AddOrUpdate(payload, 1, (_, count) => count + 1),
        }, deadline.Token);
        await using var proxyLifetime = proxy!;
        (await topology.InvokeAsync("warmup", deadline.Token)).Should().Be("warmup|node-a>node-b>node-c");

        proxy!.SetBlackhole(true);
        var watch = Stopwatch.StartNew();
        var interrupted = topology.InvokeAsync("blackholed", deadline.Token).AsTask();
        var healthy = Enumerable.Range(0, 8).Select(async index =>
            (await topology.InvokeHealthyAsync("healthy-" + index, deadline.Token))
                .Should().Be($"healthy-{index}|node-a>node-b"));
        await Task.WhenAll(healthy).WaitAsync(TimeSpan.FromSeconds(3), deadline.Token);
        var failure = async () => await interrupted;
        await failure.Should().ThrowAsync<Exception>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        executions.Should().NotContainKey("blackholed");

        proxy.DisconnectAll();
        proxy.SetBlackhole(false);
        await WaitForRecoveryAsync(topology, "after-blackhole", deadline.Token);
        for (var cycle = 0; cycle < 2; cycle++)
        {
            await topology.StopNodeCAsync(deadline.Token);
            var down = async () => await topology.InvokeAsync("down-" + cycle, deadline.Token);
            await down.Should().ThrowAsync<Exception>();
            (await topology.InvokeHealthyAsync("healthy-down-" + cycle, deadline.Token))
                .Should().Be($"healthy-down-{cycle}|node-a>node-b");
            await topology.RestartNodeCAsync(deadline.Token);
            await WaitForRecoveryAsync(topology, "restart-" + cycle, deadline.Token);
        }
        executions.Values.Should().OnlyContain(count => count == 1);
        executions.Should().NotContainKey("blackholed").And.NotContainKey("down-0").And.NotContainKey("down-1");
        proxy.ActiveConnections.Should().BeLessThanOrEqualTo(4);
    }

    private static async Task WaitForRecoveryAsync(ThreeNodeTcpTopology topology, string prefix, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        for (var attempt = 0; watch.Elapsed < TimeSpan.FromSeconds(4); attempt++)
        {
            try
            {
                var payload = $"{prefix}-{attempt}";
                (await topology.InvokeAsync(payload, token)).Should().Be(payload + "|node-a>node-b>node-c");
                return;
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                await Task.Delay(50, token);
            }
        }
        throw new TimeoutException("Real node TCP RPC did not recover after clearing the injected fault.");
    }
}
