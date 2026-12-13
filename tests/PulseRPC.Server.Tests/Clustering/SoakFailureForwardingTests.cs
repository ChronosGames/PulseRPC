using MemoryPack;
using Microsoft.Extensions.DependencyInjection;
using PulseRPC.Benchmark.Clustering;
using PulseRPC.Benchmark.Soak;
using PulseRPC.Routing;
using System.Diagnostics;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class SoakFailureForwardingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForwardAwaitFailure_ReportsOriginalExceptionAndRethrowsIt(bool diagnosticThrows)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var completion = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new ForwardRouter(completion.Task);
        using var services = new ServiceCollection().AddSingleton<IPulseRouter>(router).BuildServiceProvider();
        var original = new IOException("original transport failure");
        var reports = 0;
        var probe = new ThreeHopProbe(onTerminalForwardFailure: (payload, exception, token) =>
        {
            Assert.Equal("42:payload", payload);
            Assert.Same(original, exception);
            Assert.Equal(deadline.Token, token);
            reports++;
            if (diagnosticThrows) throw new FormatException("diagnostic failure must not replace original");
        });
        var routing = new ThreeHopRoutingTable(ThreeNodeTcpTopology.NodeB, probe, _ => ValueTask.CompletedTask);
        var operation = routing.RouteByProtocolIdAsync(services, ThreeNodeTcpTopology.EntryHub,
            ThreeNodeTcpTopology.EntryProtocolId, "key", MemoryPackSerializer.Serialize("42:payload"), deadline.Token).AsTask();
        Assert.False(operation.IsCompleted);
        completion.SetException(original);
        Assert.Same(original, await Assert.ThrowsAsync<IOException>(() => operation));
        Assert.Equal(1, reports);
    }

    [Fact]
    public async Task SuccessfulForward_DoesNotRunDiagnosticCallback()
    {
        var router = new ForwardRouter(Task.FromResult<ReadOnlyMemory<byte>>(MemoryPackSerializer.Serialize("response")));
        using var services = new ServiceCollection().AddSingleton<IPulseRouter>(router).BuildServiceProvider();
        var reports = 0;
        var routing = new ThreeHopRoutingTable(ThreeNodeTcpTopology.NodeB,
            new ThreeHopProbe(onTerminalForwardFailure: (_, _, _) => reports++), _ => ValueTask.CompletedTask);
        Assert.Equal("response", await routing.RouteByProtocolIdAsync(services, ThreeNodeTcpTopology.EntryHub,
            ThreeNodeTcpTopology.EntryProtocolId, "key", MemoryPackSerializer.Serialize("42:payload")));
        Assert.Equal(0, reports);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingDiagnosticEvidence_MustPreserveOriginalFailureAndStayUnexpected(bool malformedBody)
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp();
        policy.BeginFault(1, "blackhole", started, long.MaxValue);
        var original = new IOException("original network error");
        var router = new ForwardRouter(Task.FromException<ReadOnlyMemory<byte>>(original));
        using var services = new ServiceCollection().AddSingleton<IPulseRouter>(router).BuildServiceProvider();
        var callbacks = 0;
        var routing = new ThreeHopRoutingTable(ThreeNodeTcpTopology.NodeB,
            new ThreeHopProbe(onTerminalForwardFailure: (_, _, _) =>
            {
                callbacks++;
                throw new FormatException("diagnostic callback failed before storing evidence");
            }), _ => ValueTask.CompletedTask);
        var body = malformedBody ? Array.Empty<byte>() : MemoryPackSerializer.Serialize("42:payload");
        var operation = routing.RouteByProtocolIdAsync(services, ThreeNodeTcpTopology.EntryHub,
            ThreeNodeTcpTopology.EntryProtocolId, "key", body).AsTask();
        Assert.Same(original, await Assert.ThrowsAsync<IOException>(() => operation));
        Assert.Equal(malformedBody ? 0 : 1, callbacks);
        var result = policy.Classify(new InvalidOperationException("flattened"), false,
            "fault", 42, started, Stopwatch.GetTimestamp(), default);
        Assert.False(result.Expected);
        Assert.Null(result.ForwardFailure);
    }

    private sealed class ForwardRouter(Task<ReadOnlyMemory<byte>> response) : IPulseRouter
    {
        public ValueTask<ReadOnlyMemory<byte>> AskAsync(in PulseAddress address, ushort protocolId,
            ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) => new(response);
        public ValueTask SendAsync(in PulseAddress address, ushort protocolId, ReadOnlyMemory<byte> body,
            DeliveryMode delivery = DeliveryMode.AtMostOnce, CancellationToken cancellationToken = default,
            Guid messageId = default) => throw new NotSupportedException();
    }
}
