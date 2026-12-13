using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class SoakFailureDiagnosticsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ForwardEvidence_MustKeepBoundedStructuredExceptionChain(int shape)
    {
        Exception leaf = shape == 1
            ? new ObjectDisposedException(new string('o', 1024), "private leaf message")
            : new SocketException((int)SocketError.ConnectionReset);
        Exception exception = new IOException("private outer message",
            new InvalidOperationException("private middle message", new IOException("private inner message", leaf)));
        if (shape == 2) exception = new Exception("private extra message", exception);
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp();
        policy.BeginFault(1, "connection-reset", started, long.MaxValue);
        policy.RecordForwardFailure("42:private payload", exception, default);
        var decision = policy.Classify(new InvalidOperationException(), false, "fault", 42,
            started, Stopwatch.GetTimestamp(), default);
        // Adding diagnostics must not broaden the existing classification rules.
        Assert.False(decision.Expected);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(decision.ForwardFailure,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var root = json.RootElement;
        Assert.True(root.TryGetProperty("exceptionChain", out var chain), "Forward evidence must retain its bounded structured exception chain.");
        var layers = chain.EnumerateArray().ToArray();
        Assert.Equal(4, layers.Length);
        Assert.Equal(exception.GetType().FullName, layers[0].GetProperty("exceptionType").GetString());
        Assert.Equal(shape == 2, root.GetProperty("exceptionChainTruncated").GetBoolean());
        Assert.All(layers, layer => Assert.Equal(
            new[] { "exceptionType", "objectName", "socketErrorCode" },
            layer.EnumerateObject().Select(property => property.Name).OrderBy(name => name).ToArray()));
        if (shape == 0)
        {
            Assert.Equal("System.Net.Sockets.SocketException", layers[3].GetProperty("exceptionType").GetString());
            Assert.Equal((int)SocketError.ConnectionReset, layers[3].GetProperty("socketErrorCode").GetInt32());
        }
        else if (shape == 1)
        {
            Assert.Equal("System.ObjectDisposedException", layers[3].GetProperty("exceptionType").GetString());
            Assert.Equal(new string('o', 512), layers[3].GetProperty("objectName").GetString());
        }
        else Assert.Equal("System.IO.IOException", layers[3].GetProperty("exceptionType").GetString());
        Assert.DoesNotContain("private", root.GetRawText());
    }

    [Fact]
    public async Task CancellationFailure_MustRecordTokenStateEvenWithoutRequestToken()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pulserpc-soak-diagnostics-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("test", new SoakOptions { OutputDirectory = folder });
            var started = Stopwatch.GetTimestamp();
            metrics.RecordFailure("fault-target", "fault", "fault", started, Stopwatch.GetTimestamp(), 42,
                new OperationCanceledException(), new SoakFailureDecision(false, "unrecognized-failure", null, null));
            using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var example = Assert.Single(summary.RootElement.GetProperty("failureExamples").EnumerateArray());
            Assert.True(example.TryGetProperty("cancellation", out var cancellation), "Cancellation examples must expose token state and equality.");
            Assert.False(cancellation.GetProperty("exceptionTokenCanBeCanceled").GetBoolean());
            Assert.False(cancellation.GetProperty("exceptionTokenIsCancellationRequested").GetBoolean());
            Assert.False(cancellation.GetProperty("requestTokenCanBeCanceled").GetBoolean());
            Assert.False(cancellation.GetProperty("requestTokenIsCancellationRequested").GetBoolean());
            Assert.True(cancellation.GetProperty("exceptionTokenEqualsRequestToken").GetBoolean());
            Assert.True(cancellation.GetProperty("observedTimestamp").GetInt64() >= example.GetProperty("endedTimestamp").GetInt64());
            Assert.Equal("UnexpectedFailure", example.GetProperty("outcome").GetString());
            Assert.Equal(1, summary.RootElement.GetProperty("unexpectedFailures").GetInt64());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationFailure_MustDistinguishCallerAndLinkedTokenWithoutChangingClassification(bool useLinkedToken)
    {
        var folder = Path.Combine(Path.GetTempPath(), "pulserpc-soak-diagnostics-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var request = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
            request.Cancel();
            var exception = new OperationCanceledException(useLinkedToken ? linked.Token : request.Token);
            var started = Stopwatch.GetTimestamp();
            var policy = new SoakFailurePolicy();
            policy.BeginFault(1, "blackhole", started - 1, long.MaxValue);
            var ended = Stopwatch.GetTimestamp();
            var decision = policy.Classify(exception, false, "fault", 42, started, ended, request.Token);
            Assert.Equal(!useLinkedToken, decision.Expected);
            await using var metrics = new SoakMetrics("test", new SoakOptions { OutputDirectory = folder });
            metrics.RecordFailure("fault-target", "fault", "fault", started, ended, 42,
                exception, decision, requestToken: request.Token);
            var report = await metrics.CompleteAsync();
            using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(report));
            var example = Assert.Single(summary.RootElement.GetProperty("failureExamples").EnumerateArray());
            var cancellation = example.GetProperty("cancellation");
            Assert.True(cancellation.GetProperty("exceptionTokenCanBeCanceled").GetBoolean());
            Assert.True(cancellation.GetProperty("exceptionTokenIsCancellationRequested").GetBoolean());
            Assert.True(cancellation.GetProperty("requestTokenCanBeCanceled").GetBoolean());
            Assert.True(cancellation.GetProperty("requestTokenIsCancellationRequested").GetBoolean());
            Assert.Equal(!useLinkedToken, cancellation.GetProperty("exceptionTokenEqualsRequestToken").GetBoolean());
            Assert.Equal(useLinkedToken ? "UnexpectedFailure" : "ExpectedFailure", example.GetProperty("outcome").GetString());
            using var line = JsonDocument.Parse((await File.ReadAllLinesAsync(report.Replace(".summary.json", ".samples.jsonl")))
                .Single(value => value.Contains("\"type\":\"failure-example\"", StringComparison.Ordinal)));
            Assert.True(JsonElement.DeepEquals(cancellation, line.RootElement.GetProperty("example").GetProperty("cancellation")));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task NonCancellationFailure_MustNotInventExceptionTokenState()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pulserpc-soak-diagnostics-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var request = new CancellationTokenSource();
            request.Cancel();
            await using var metrics = new SoakMetrics("test", new SoakOptions { OutputDirectory = folder });
            var started = Stopwatch.GetTimestamp();
            metrics.RecordFailure("fault-target", "fault", "fault", started, Stopwatch.GetTimestamp(), 42,
                new TimeoutException(), new SoakFailureDecision(true, "known-timeout-with-fault-overlap", null, null),
                requestToken: request.Token);
            using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var example = Assert.Single(summary.RootElement.GetProperty("failureExamples").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, example.GetProperty("cancellation").ValueKind);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
