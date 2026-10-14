using Microsoft.Extensions.Logging;
using PulseRPC.Benchmark.Clustering;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

[Collection(ThreeNodeTcpEndToEndCollection.Name)]
public sealed class NodeRemoteErrorTests
{
    [Theory]
    [InlineData("TIMEOUT", "System.TimeoutException")]
    [InlineData("UNAUTHORIZED", "System.UnauthorizedAccessException")]
    [InlineData("INVALID_OPERATION", "System.InvalidOperationException")]
    [InlineData("GAME_CUSTOM_FAILURE", "opaque original details")]
    [InlineData("FUTURE_CODE", null)]
    public async Task AuthenticatedMultiHop_MustPreserveRemoteErrorWithoutReplay(string code, string? details)
    {
        const string message = "Original terminal failure; TIMEOUT in text is not an error code.";
        Exception original = code switch
        {
            "TIMEOUT" => new TimeoutException(message),
            "UNAUTHORIZED" => new UnauthorizedAccessException(message),
            "INVALID_OPERATION" => new InvalidOperationException(message),
            _ => new PulseRemoteException(message, code, details)
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(new ThreeNodeTcpTopologyOptions
        {
            UseProductionDispatcher = true,
            RequestTimeout = TimeSpan.FromSeconds(5),
            CallTimeout = TimeSpan.FromSeconds(5),
            LeaseDuration = TimeSpan.FromSeconds(15),
            MinimumLogLevel = LogLevel.None,
            // The terminal validates the authenticated caller before invoking this hook.
            OnBusinessExecution = (traffic, _) => { if (traffic == "fault-target") throw original; }
        }, timeout.Token);

        var failure = await Record.ExceptionAsync(async () => await topology.InvokeAsync("remote-error", timeout.Token));

        var remote = Assert.IsType<PulseRemoteException>(failure);
        Assert.Equal(code, remote.ErrorCode);
        // Each forwarding node uses the default IncludeStackTrace=false boundary.
        Assert.Null(remote.ErrorDetails);
        Assert.Equal(message, remote.Message);
        Assert.Equal(1, topology.EntryExecutionCount);
        Assert.Equal(1, topology.TerminalExecutionCount);
    }
}
