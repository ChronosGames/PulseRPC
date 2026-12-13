using System.Diagnostics;
using System.Text.Json;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class SoakSlowMaximumTests
{
    [Fact]
    public async Task TrafficMaximum_IsRetainedWhenAnotherTrafficExhaustsPhaseSamples()
    {
        await WithMetrics(async (metrics, output) =>
        {
            var phase = metrics.CapturePhase(out var started);
            var policy = new SoakFailurePolicy();
            for (var i = 0; i < 48; i++)
                Record(metrics, "kcp.normal", phase, started, 150, i, policy);
            Record(metrics, "tcp.normal", phase, started, 333, 48, policy);

            await metrics.CompleteAsync();
            var samples = ReadRows(output, "slow-request");
            Assert.Equal(48, samples.Length);
            Assert.All(samples, row => Assert.Equal("kcp.normal", row.GetProperty("traffic").GetString()));
            var maximum = Assert.Single(ReadRows(output, "slow-request-maximum")
                .Where(row => row.GetProperty("traffic").GetString() == "tcp.normal"));
            Assert.Equal(333, maximum.GetProperty("elapsedMs").GetDouble());
            Assert.Equal(48, maximum.GetProperty("operationId").GetInt64());
            Assert.Equal(started, maximum.GetProperty("startedTimestamp").GetInt64());
        });
    }

    [Fact]
    public async Task ConcurrentMaximum_KeepsOneConsistentCompletionAndFreezesFaultWindow()
    {
        await WithMetrics(async (metrics, output) =>
        {
            var phase = metrics.CapturePhase(out var started);
            var policy = new SoakFailurePolicy();
            policy.BeginFault(1, "slow-connection", started - 1, long.MaxValue);
            Parallel.For(0, 64, i => Record(metrics, "fault-target", phase, started, 101 + i, i, policy));
            policy.EndFault(started + Stopwatch.Frequency);
            policy.BeginFault(2, "later-blackhole", started + Stopwatch.Frequency, long.MaxValue);

            await metrics.CompleteAsync();
            var maximum = Assert.Single(ReadRows(output, "slow-request-maximum"));
            Assert.Equal(63, maximum.GetProperty("operationId").GetInt64());
            Assert.Equal(164, maximum.GetProperty("elapsedMs").GetDouble());
            Assert.Equal(started, maximum.GetProperty("startedTimestamp").GetInt64());
            Assert.Equal(started + 164 * Stopwatch.Frequency / 1000,
                maximum.GetProperty("endedTimestamp").GetInt64());
            Assert.Equal(1, maximum.GetProperty("fault").GetProperty("id").GetInt32());
            Assert.Equal("slow-connection", maximum.GetProperty("fault").GetProperty("name").GetString());
        });
    }

    [Fact]
    public async Task TrafficMaximum_IsRetainedAfterGlobalImmediateSampleBudgetIsExhausted()
    {
        await WithMetrics(async (metrics, output) =>
        {
            var policy = new SoakFailurePolicy();
            for (var batch = 0; batch < 11; batch++)
            {
                metrics.CurrentPhase = "phase-" + batch;
                var phase = metrics.CapturePhase(out var started);
                for (var i = 0; i < 48; i++) Record(metrics, "kcp.normal", phase, started, 150, i, policy);
            }
            metrics.CurrentPhase = "last-phase";
            var lastPhase = metrics.CapturePhase(out var lastStarted);
            Record(metrics, "tcp.normal", lastPhase, lastStarted, 400, 999, policy);

            await metrics.CompleteAsync();
            Assert.Equal(512, ReadRows(output, "slow-request").Length);
            var maximum = Assert.Single(ReadRows(output, "slow-request-maximum")
                .Where(row => row.GetProperty("traffic").GetString() == "tcp.normal"));
            Assert.Equal(999, maximum.GetProperty("operationId").GetInt64());
            Assert.Equal(400, maximum.GetProperty("elapsedMs").GetDouble());
        });
    }

    [Fact]
    public async Task FailureMaximum_PreservesItsCapturedEndAndExistingFailureClassification()
    {
        await WithMetrics(async (metrics, output) =>
        {
            metrics.CapturePhase(out var started);
            var ended = started + Stopwatch.Frequency / 5;
            var fault = new SoakFaultWindow(2, "connection-reset", started + 1, ended + 1);
            metrics.RecordFailure("fault-target", "baseline", "fault", started, ended, 123,
                new TimeoutException(), new(true, "known-timeout-with-fault-overlap", fault, null));

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var maximum = Assert.Single(ReadRows(output, "slow-request-maximum"));
            Assert.Equal("ExpectedFailure", maximum.GetProperty("outcome").GetString());
            Assert.Equal("baseline", maximum.GetProperty("phase").GetString());
            Assert.Equal("baseline", maximum.GetProperty("startPhase").GetString());
            Assert.Equal("fault", maximum.GetProperty("endPhase").GetString());
            Assert.Equal(ended, maximum.GetProperty("endedTimestamp").GetInt64());
            Assert.Equal(123, maximum.GetProperty("operationId").GetInt64());
            Assert.Equal(2, maximum.GetProperty("fault").GetProperty("id").GetInt32());
            Assert.Equal(0, report.RootElement.GetProperty("unexpectedFailures").GetInt64());
        });
    }

    [Fact]
    public async Task MaximumStorage_UsesExistingBoundedGroupsIncludingOverflow()
    {
        await WithMetrics(async (metrics, output) =>
        {
            var phase = metrics.CapturePhase(out var started);
            var policy = new SoakFailurePolicy();
            for (var i = 0; i < 100; i++)
                Record(metrics, "traffic-" + i, phase, started, 101 + i, i, policy);

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var maxima = ReadRows(output, "slow-request-maximum");
            Assert.Equal(64, maxima.Length);
            Assert.Contains(maxima, row => row.GetProperty("operationId").GetInt64() == 99);
            var total = report.RootElement.GetProperty("traffic").EnumerateArray()
                .Sum(group => group.GetProperty("outcomes")[0].GetProperty("count").GetInt64());
            Assert.Equal(100, total);
        });
    }

    private static void Record(SoakMetrics metrics, string traffic, SoakMetrics.PhaseSnapshot phase,
        long started, long milliseconds, int operation, SoakFailurePolicy policy)
        => metrics.RecordClusterCompletion(traffic, phase, phase, started,
            started + milliseconds * Stopwatch.Frequency / 1000, operation, SoakOutcome.Success, policy);

    private static JsonElement[] ReadRows(string output, string type)
        => File.ReadLines(Assert.Single(Directory.GetFiles(output, "*.samples.jsonl")))
            .Where(line => line.Contains("\"type\":\"" + type + "\"", StringComparison.Ordinal))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();

    private static async Task WithMetrics(Func<SoakMetrics, string, Task> action)
    {
        var output = Path.Combine(Path.GetTempPath(), "pulserpc-maximum-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("cluster", new() { OutputDirectory = output });
            metrics.CurrentPhase = "baseline";
            await action(metrics, output);
        }
        finally { Directory.Delete(output, recursive: true); }
    }
}
