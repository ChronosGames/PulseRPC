using System.Diagnostics;
using System.Text.Json;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class ClusterSoakPhaseAttributionTests
{
    [Fact]
    public async Task ChangedPhaseAtSameClockTick_MustRemainInTransitionCohort()
    {
        var output = Path.Combine(Path.GetTempPath(), "pulserpc-phase-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("client", new() { OutputDirectory = output });
            metrics.CurrentPhase = "baseline";
            metrics.CurrentPhase = "fault";
            var boundary = metrics.CapturePhase(out _).StartedTimestamp;
            metrics.Record("tcp.normal", "baseline", boundary, SoakOutcome.Success);

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var traffic = Assert.Single(report.RootElement.GetProperty("traffic").EnumerateArray());
            Assert.Equal("transition", traffic.GetProperty("phase").GetString());
        }
        finally { Directory.Delete(output, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessAcrossPhaseBoundary_IsKeptInTransitionCohort(bool returnsToSamePhase)
    {
        var output = Path.Combine(Path.GetTempPath(), "pulserpc-phase-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("cluster", new() { OutputDirectory = output });
            metrics.CurrentPhase = "baseline";
            var started = Stopwatch.GetTimestamp();
            metrics.CurrentPhase = "fault";
            if (returnsToSamePhase) metrics.CurrentPhase = "baseline";

            metrics.Record("fault-target", "baseline", started, SoakOutcome.Success, 1024, 1045);

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var traffic = Assert.Single(report.RootElement.GetProperty("traffic").EnumerateArray());
            Assert.Equal("transition", traffic.GetProperty("phase").GetString());
            var success = traffic.GetProperty("outcomes")[0];
            Assert.Equal(1, success.GetProperty("count").GetInt64());
            Assert.Equal(1024, success.GetProperty("sentBytes").GetInt64());
            Assert.Equal(1045, success.GetProperty("receivedBytes").GetInt64());
        }
        finally { Directory.Delete(output, recursive: true); }
    }

    [Fact]
    public async Task SuccessWithinPhase_KeepsOriginalCohort()
    {
        var output = Path.Combine(Path.GetTempPath(), "pulserpc-phase-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("cluster", new() { OutputDirectory = output });
            metrics.CurrentPhase = "baseline";
            var started = Stopwatch.GetTimestamp();
            metrics.Record("fault-target", "baseline", started, SoakOutcome.Success);

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var traffic = Assert.Single(report.RootElement.GetProperty("traffic").EnumerateArray());
            Assert.Equal("baseline", traffic.GetProperty("phase").GetString());
            Assert.Equal(1, traffic.GetProperty("outcomes")[0].GetProperty("count").GetInt64());
        }
        finally { Directory.Delete(output, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClusterSlowCompletion_PreservesCapturedBoundariesAndFaultEvidence(bool returnsToSamePhase)
    {
        var output = Path.Combine(Path.GetTempPath(), "pulserpc-phase-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("cluster", new() { OutputDirectory = output });
            var policy = new SoakFailurePolicy();
            metrics.CurrentPhase = "baseline";
            var startPhase = metrics.CapturePhase(out var started);
            metrics.CurrentPhase = "fault";
            if (returnsToSamePhase) metrics.CurrentPhase = "baseline";
            var endPhase = metrics.CapturePhase(out _);
            // Explicit synthetic boundaries avoid a wall-clock sleep/performance assertion.
            var ended = started + Stopwatch.Frequency / 5;
            policy.BeginFault(3, "slow-connection", started + 1, ended + 1);
            // Reporting can happen after another phase change; neither end nor duration
            // may be replaced by the current phase or time of JSON serialization.
            metrics.CurrentPhase = "cleanup";

            metrics.RecordClusterCompletion("fault-target", startPhase, endPhase, started, ended, 42,
                SoakOutcome.Success, policy, 1024, 1045);

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var group = Assert.Single(report.RootElement.GetProperty("traffic").EnumerateArray());
            Assert.Equal("transition", group.GetProperty("phase").GetString());
            Assert.Equal(200, group.GetProperty("outcomes")[0].GetProperty("maxMilliseconds").GetDouble());
            using var sample = ReadSlowSample(output);
            var slow = sample.RootElement;
            Assert.Equal(42, slow.GetProperty("operationId").GetInt64());
            Assert.Equal(started, slow.GetProperty("startedTimestamp").GetInt64());
            Assert.Equal(ended, slow.GetProperty("endedTimestamp").GetInt64());
            Assert.Equal(Stopwatch.Frequency, slow.GetProperty("stopwatchFrequency").GetInt64());
            Assert.Equal("baseline", slow.GetProperty("startPhase").GetString());
            Assert.Equal(returnsToSamePhase ? "baseline" : "fault", slow.GetProperty("endPhase").GetString());
            Assert.NotEqual(slow.GetProperty("startPhaseGeneration").GetInt64(),
                slow.GetProperty("endPhaseGeneration").GetInt64());
            Assert.Equal(3, slow.GetProperty("fault").GetProperty("id").GetInt32());
            Assert.Equal("slow-connection", slow.GetProperty("fault").GetProperty("name").GetString());
            Assert.Equal(TimeSpan.FromMilliseconds(200),
                slow.GetProperty("utc").GetDateTimeOffset() - slow.GetProperty("startedUtc").GetDateTimeOffset());
        }
        finally { Directory.Delete(output, recursive: true); }
    }

    [Fact]
    public async Task ClusterCompletion_ReportedAfterPhaseChange_KeepsCapturedPurePhase()
    {
        var output = Path.Combine(Path.GetTempPath(), "pulserpc-phase-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("cluster", new() { OutputDirectory = output });
            metrics.CurrentPhase = "baseline";
            var phase = metrics.CapturePhase(out var started);
            var ended = started + Stopwatch.Frequency / 5;
            var policy = new SoakFailurePolicy();
            policy.BeginFault(1, "later-fault", ended, ended + Stopwatch.Frequency);
            metrics.CurrentPhase = "fault";

            metrics.RecordClusterCompletion("healthy", phase, phase, started, ended, 7,
                SoakOutcome.Success, policy);

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var group = Assert.Single(report.RootElement.GetProperty("traffic").EnumerateArray());
            Assert.Equal("baseline", group.GetProperty("phase").GetString());
            using var sample = ReadSlowSample(output);
            Assert.Equal(JsonValueKind.Null, sample.RootElement.GetProperty("fault").ValueKind);
            Assert.Equal("baseline", sample.RootElement.GetProperty("endPhase").GetString());
        }
        finally { Directory.Delete(output, recursive: true); }
    }

    [Theory]
    [InlineData(10, 20, false)]
    [InlineData(20, 30, true)]
    [InlineData(30, 40, false)]
    [InlineData(25, 25, false)]
    [InlineData(35, 25, false)]
    public void FaultEvidence_RequiresActualIntervalOverlap(long started, long ended, bool overlaps)
    {
        var policy = new SoakFailurePolicy();
        policy.BeginFault(1, "slow-connection", 20, 30);
        Assert.Equal(overlaps, policy.FindOverlappingFault(started, ended).HasValue);
    }

    [Fact]
    public async Task ClusterFastCompletion_DoesNotAllocatePerRequestForAttribution()
    {
        var output = Path.Combine(Path.GetTempPath(), "pulserpc-phase-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("cluster", new() { OutputDirectory = output });
            var policy = new SoakFailurePolicy();
            metrics.CurrentPhase = "baseline";
            void RecordBatch()
            {
                for (var i = 0; i < 10_000; i++)
                {
                    var phase = metrics.CapturePhase(out var started);
                    metrics.RecordClusterCompletion("healthy", phase, phase, started, started + 1, i,
                        SoakOutcome.Success, policy, 1024, 1038);
                }
            }
            RecordBatch();
            var before = GC.GetAllocatedBytesForCurrentThread();
            RecordBatch();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated <= 1024, $"Fast attribution allocated {allocated} bytes for 10,000 calls.");

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var group = Assert.Single(report.RootElement.GetProperty("traffic").EnumerateArray());
            Assert.Equal(20_000, group.GetProperty("outcomes")[0].GetProperty("count").GetInt64());
        }
        finally { Directory.Delete(output, recursive: true); }
    }

    private static JsonDocument ReadSlowSample(string output)
    {
        var lines = File.ReadAllLines(Assert.Single(Directory.GetFiles(output, "*.samples.jsonl")));
        return JsonDocument.Parse(Assert.Single(lines.Where(line => line.Contains("\"type\":\"slow-request\"", StringComparison.Ordinal))));
    }
}
