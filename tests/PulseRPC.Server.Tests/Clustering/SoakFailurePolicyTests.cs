using System.Diagnostics;
using System.Text.Json;
using System.Net.Sockets;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class SoakFailurePolicyTests
{
    public static IEnumerable<object[]> UnrelatedFailures()
    {
        yield return [new NullReferenceException()];
        yield return [new UnauthorizedAccessException()];
        yield return [new InvalidOperationException("remote-looking text is not a structured code")];
        yield return [new InvalidDataException()];
        yield return [new FormatException()];
        yield return [new IOException("unattributed local I/O")];
        yield return [new DerivedIOException()];
        yield return [new OperationCanceledException()];
        yield return [new SocketException((int)SocketError.AccessDenied)];
        yield return [new PulseRemoteException("TIMEOUT in a message does not authorize it", "INTERNAL_ERROR")];
    }

    [Theory]
    [MemberData(nameof(UnrelatedFailures))]
    public void FaultPhase_MustNotExcuseUnrelatedException(Exception exception)
    {
        var policy = new SoakFailurePolicy();
        policy.BeginFault(1, "blackhole", 100, 300);
        Assert.False(policy.Classify(exception, false, "fault", 1, 110, 200, default).Expected);
    }

    [Theory]
    [InlineData("baseline", 10, 90)]
    [InlineData("recovery", 210, 220)]
    public void TimeoutOutsideFaultWindow_MustBeUnexpected(string phase, long started, long ended)
    {
        var policy = new SoakFailurePolicy();
        policy.BeginFault(1, "blackhole", 100, 300);
        policy.EndFault(200);
        Assert.False(policy.Classify(new TimeoutException(), false, phase, 1, started, ended, default).Expected);
    }

    [Fact]
    public void BaselineRequestOverlappingFault_MayClassifyOnlyKnownTimeout()
    {
        var policy = new SoakFailurePolicy();
        policy.BeginFault(1, "blackhole", 100, 300);
        policy.EndFault(200);
        Assert.True(policy.Classify(new TimeoutException(), false, "baseline", 1, 90, 150, default).Expected);
        Assert.False(policy.Classify(new TimeoutException(), true, "baseline", 2, 90, 150, default).Expected);
    }

    [Fact]
    public void CancelledDifferentToken_MustNotExcuseUnrelatedCancellation()
    {
        using var request = new CancellationTokenSource();
        using var other = new CancellationTokenSource();
        request.Cancel();
        other.Cancel();
        var policy = new SoakFailurePolicy();
        policy.BeginFault(1, "blackhole", 100, 300);
        Assert.False(policy.Classify(new OperationCanceledException(other.Token), false,
            "fault", 1, 110, 200, request.Token).Expected);
        Assert.True(policy.Classify(new OperationCanceledException(request.Token), false,
            "fault", 2, 110, 200, request.Token).Expected);
    }

    [Fact]
    public void ForwardEvidence_MustMatchOperationTimeAndBeConsumedOnce()
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp();
        policy.BeginFault(1, "connection-reset", started, long.MaxValue);
        policy.RecordForwardFailure("1:payload", new IOException("closed transport"), default);
        var ended = Stopwatch.GetTimestamp();
        var flattened = new InvalidOperationException("opaque remote error");
        Assert.False(policy.Classify(flattened, false, "fault", 2, started, ended, default).Expected);
        var result = policy.Classify(flattened, false, "fault", 1, started, ended, default);
        Assert.True(result.Expected);
        Assert.Equal("System.IO.IOException", result.ForwardFailure!.Value.ExceptionType);
        Assert.Equal("network", result.ForwardFailure.Value.Kind);
        Assert.Null(result.ForwardFailure.Value.ErrorCode);
        Assert.False(policy.Classify(flattened, false, "fault", 1, started, ended, default).Expected);

        policy.RecordForwardFailure("3:payload", new IOException(), default);
        var beforeRequest = Stopwatch.GetTimestamp() + 1;
        Assert.False(policy.Classify(flattened, false, "fault", 3, beforeRequest, beforeRequest + 1, default).Expected);
    }

    [Fact]
    public void ForwardEvidence_UnknownOrDerivedIoFailureMustStayUnexpected()
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp();
        policy.BeginFault(1, "blackhole", started, long.MaxValue);
        Exception[] exceptions = [new NullReferenceException(), new InvalidDataException(), new DerivedIOException(),
            new UnauthorizedAccessException(), new InvalidOperationException(), new OperationCanceledException(),
            new IOException("bad inner", new FormatException())];
        for (var i = 0; i < exceptions.Length; i++)
        {
            var id = i + 1;
            policy.RecordForwardFailure($"{id}:payload", exceptions[i], default);
            var decision = policy.Classify(new InvalidOperationException("flattened"), false,
                "fault", id, started, Stopwatch.GetTimestamp(), default);
            Assert.False(decision.Expected);
            Assert.Equal("unknown", decision.ForwardFailure!.Value.Kind);
        }
    }

    [Fact]
    public void BoundedEvidence_CollidingIdsAndDuplicateMustRetainTheirOwnFirstEvidence()
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp();
        policy.BeginFault(1, "blackhole", started, long.MaxValue);
        policy.RecordForwardFailure("1:payload", new IOException(), default);
        policy.RecordForwardFailure($"{1 + SoakFailurePolicy.EvidenceCapacity}:payload", new TimeoutException(), default);
        policy.RecordForwardFailure("1:late", new NullReferenceException(), default);
        var ended = Stopwatch.GetTimestamp();
        Assert.False(policy.Classify(new InvalidOperationException(), false, "fault",
            1 + 2 * SoakFailurePolicy.EvidenceCapacity, started, ended, default).Expected);
        var first = policy.Classify(new InvalidOperationException(), false, "fault", 1, started, ended, default);
        Assert.True(first.Expected);
        Assert.Equal("System.IO.IOException", first.ForwardFailure!.Value.ExceptionType);
        var second = policy.Classify(new InvalidOperationException(), false, "fault",
            1 + SoakFailurePolicy.EvidenceCapacity, started, ended, default);
        Assert.True(second.Expected);
        Assert.Equal("System.TimeoutException", second.ForwardFailure!.Value.ExceptionType);
        Assert.Equal(1, policy.OverwrittenEvidence);
    }

    [Fact]
    public void StructuredRemoteCode_MustUseExactKnownCodeAndFaultWindow()
    {
        var policy = new SoakFailurePolicy();
        policy.BeginFault(1, "blackhole", 100, 300);
        Assert.True(policy.Classify(new PulseRemoteException("opaque", "TIMEOUT"), false,
            "baseline", 1, 90, 150, default).Expected);
        Assert.False(policy.Classify(new PulseRemoteException("TIMEOUT", "INTERNAL_ERROR"), false,
            "fault", 2, 110, 150, default).Expected);
    }

    [Theory]
    [InlineData(90, 100, 100, 200)]
    [InlineData(150, 150, 100, 200)]
    [InlineData(160, 150, 100, 200)]
    [InlineData(90, 150, 100, 100)]
    public void HalfOpenWindows_EmptyOrTouchingIntervalsMustBeUnexpected(
        long started, long ended, long faultStart, long faultEnd)
    {
        var policy = new SoakFailurePolicy();
        policy.BeginFault(1, "blackhole", faultStart, faultEnd);
        Assert.False(policy.Classify(new TimeoutException(), false, "fault", 1, started, ended, default).Expected);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void UnknownForwardEvidence_MustNotBeHiddenByKnownOuterFailure(int outerKind)
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp();
        policy.BeginFault(1, "blackhole", started, long.MaxValue);
        policy.RecordForwardFailure("42:payload", new NullReferenceException("original bug"), default);
        Exception outer = outerKind switch
        {
            0 => new TimeoutException(),
            1 => new SocketException((int)SocketError.ConnectionReset),
            _ => new PulseRemoteException("opaque", "TIMEOUT")
        };
        var ended = Stopwatch.GetTimestamp();
        var decision = policy.Classify(outer, false, "fault", 42, started, ended, default);
        Assert.False(decision.Expected);
        Assert.Equal("System.NullReferenceException", decision.ForwardFailure!.Value.ExceptionType);
        // Absence of same-operation evidence must not disable the local known-error rule.
        Assert.True(policy.Classify(outer, false, "fault", 43, started, ended, default).Expected);
    }

    [Fact]
    public void ForwardEvidenceBeforeRequest_MustFailClosedEvenForKnownOuterTimeout()
    {
        var policy = new SoakFailurePolicy();
        var now = Stopwatch.GetTimestamp();
        policy.BeginFault(1, "blackhole", now - 2 * Stopwatch.Frequency, long.MaxValue);
        policy.RecordForwardFailure("42:payload", new IOException(), default);
        var started = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        var ended = started + Stopwatch.Frequency / 2;
        Assert.False(policy.Classify(new TimeoutException(), false, "fault", 42, started, ended, default).Expected);
    }

    [Fact]
    public async Task ExpectedFailure_MustKeepStructuredDiagnosticInSummaryAndJsonLines()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pulserpc-soak-failure-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("test", new SoakOptions { OutputDirectory = folder });
            var started = Stopwatch.GetTimestamp();
            var policy = new SoakFailurePolicy();
            policy.BeginFault(7, "blackhole", started - 1, started + Stopwatch.Frequency);
            metrics.CurrentPhase = "fault";
            var exception = new TimeoutException("known test timeout");
            var ended = Stopwatch.GetTimestamp();
            var decision = policy.Classify(exception, false, "baseline", 42, started, ended, default);
            metrics.RecordFailure("fault-target", "baseline", "fault", started, ended, 42, exception, decision);
            var report = await metrics.CompleteAsync();
            using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(report));
            var example = Assert.Single(summary.RootElement.GetProperty("failureExamples").EnumerateArray());
            Assert.Equal(42, example.GetProperty("operationId").GetInt64());
            Assert.Equal("System.TimeoutException", example.GetProperty("exceptionType").GetString());
            Assert.Equal("baseline", example.GetProperty("startPhase").GetString());
            Assert.Equal("fault", example.GetProperty("endPhase").GetString());
            Assert.Equal(7, example.GetProperty("fault").GetProperty("id").GetInt32());
            Assert.Equal(started, example.GetProperty("startedTimestamp").GetInt64());
            Assert.Equal(ended, example.GetProperty("endedTimestamp").GetInt64());
            Assert.Contains("\"type\":\"failure-example\"", await File.ReadAllTextAsync(report.Replace(".summary.json", ".samples.jsonl")));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task FailureExamples_MustBeBoundedAndReserveCapacityForUnexpectedFailures()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pulserpc-soak-failure-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("test", new SoakOptions { OutputDirectory = folder });
            var started = Stopwatch.GetTimestamp();
            var exception = new TimeoutException(new string('x', 2048));
            Parallel.For(0, 2000, index => metrics.RecordFailure("fault-target", "fault", "recovery",
                started, Stopwatch.GetTimestamp(), index + 1, exception,
                new SoakFailureDecision(index < 1000, "test-" + index % 1000, new SoakFaultWindow(1, "blackhole", started, long.MaxValue), null)));
            using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var examples = summary.RootElement.GetProperty("failureExamples").EnumerateArray().ToArray();
            Assert.Equal(128, examples.Length);
            Assert.Equal(64, examples.Count(x => x.GetProperty("outcome").GetString() == "UnexpectedFailure"));
            Assert.All(examples, x => Assert.Equal(512, x.GetProperty("message").GetString()!.Length));
            Assert.Equal(936, summary.RootElement.GetProperty("suppressedExpectedFailureExamples").GetInt64());
            Assert.Equal(936, summary.RootElement.GetProperty("suppressedUnexpectedFailureExamples").GetInt64());
            Assert.Equal(1000, summary.RootElement.GetProperty("unexpectedFailures").GetInt64());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task FailureLatency_MustUseCapturedEndRatherThanDelayedRecordTime()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pulserpc-soak-failure-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("test", new SoakOptions { OutputDirectory = folder });
            // The RPC finished in 1 ms, but reporting occurs about 2 seconds later.
            // Explicit timestamps keep this regression deterministic without sleeping.
            var started = Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency;
            var ended = started + Stopwatch.Frequency / 1000;
            metrics.RecordFailure("fault-target", "fault", "recovery", started, ended, 42,
                new TimeoutException(), new SoakFailureDecision(true, "test", null, null));
            using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var group = Assert.Single(summary.RootElement.GetProperty("traffic").EnumerateArray());
            var failure = group.GetProperty("outcomes").EnumerateArray()
                .Single(x => x.GetProperty("outcome").GetString() == "ExpectedFailure");
            Assert.InRange(failure.GetProperty("maxMilliseconds").GetDouble(), 0.99, 1.01);
            Assert.InRange(failure.GetProperty("p99Milliseconds").GetDouble(), 0.99, 1.03);
            var example = Assert.Single(summary.RootElement.GetProperty("failureExamples").EnumerateArray());
            Assert.Equal(started, example.GetProperty("startedTimestamp").GetInt64());
            Assert.Equal(ended, example.GetProperty("endedTimestamp").GetInt64());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private sealed class DerivedIOException : IOException { }
}
