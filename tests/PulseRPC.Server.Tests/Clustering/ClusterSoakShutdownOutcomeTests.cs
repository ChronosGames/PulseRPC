using System.Diagnostics;
using System.Text.Json;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class ClusterSoakShutdownOutcomeTests
{
    [Theory]
    [InlineData(0, "succeeded", false)]
    [InlineData(1, "cancelled", false)]
    [InlineData(2, "faulted", true)]
    [InlineData(3, "faulted", true)]
    [InlineData(4, "pending", true)]
    [InlineData(5, "succeeded", true)]
    public async Task ShutdownWaitWon_MustRecordActualUnderlyingState_OutsideBusinessHistograms(
        int completion, string expectedState, bool hasFailures)
    {
        var folder = Path.Combine(Path.GetTempPath(), "pulserpc-shutdown-outcome-" + Guid.NewGuid().ToString("N"));
        var operation = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var run = new CancellationTokenSource();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
        try
        {
            await using var metrics = new SoakMetrics("test", new SoakOptions { OutputDirectory = folder });
            const string payload = "0000000000000042:payload";
            var started = Stopwatch.GetTimestamp();
            var stoppedWait = operation.Task.WaitAsync(run.Token);
            run.Cancel();
            // This is the actual caller-wait race: cancellation has irrevocably won
            // while the underlying task remains independent and incomplete.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stoppedWait);
            Assert.False(operation.Task.IsCompleted);
            switch (completion)
            {
                case 0: operation.SetResult(payload + "|node-a>node-b>node-c"); break;
                case 1: operation.SetCanceled(request.Token); break;
                case 2: operation.SetException(new InvalidOperationException("controlled shutdown fault")); break;
                // An OCE in a faulted Task is not a cancelled Task.
                case 3: operation.SetException(new OperationCanceledException(request.Token)); break;
                case 5: operation.SetResult("wrong response"); break;
            }
            metrics.CurrentPhase = "recovery";
            var unfinished = new List<Task>();
            await ClusterRpcSoak.ObserveShutdownCompletionAsync(operation.Task, payload, false,
                "fault-target", "baseline", started, request.Token, metrics, unfinished, TimeSpan.Zero);
            metrics.RecordClusterOperationAccounting(33, 32);

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var root = report.RootElement;
            Assert.True(root.TryGetProperty("shutdownTerminals", out var shutdown),
                "The global-stop path must retain the underlying task's observed state instead of silently discarding its operation.");
            Assert.Equal(1, shutdown.GetProperty("total").GetInt64());
            foreach (var state in new[] { "succeeded", "cancelled", "faulted", "pending" })
                Assert.Equal(state == expectedState ? 1 : 0, shutdown.GetProperty(state).GetInt64());
            var example = Assert.Single(shutdown.GetProperty("examples").EnumerateArray());
            Assert.Equal(42, example.GetProperty("operationId").GetInt64());
            Assert.Equal(expectedState, example.GetProperty("state").GetString());
            Assert.Equal("fault-target", example.GetProperty("traffic").GetString());
            Assert.Equal("baseline", example.GetProperty("startPhase").GetString());
            Assert.Equal("recovery", example.GetProperty("stopPhase").GetString());
            Assert.Equal("recovery", example.GetProperty("observedPhase").GetString());
            Assert.Equal(started, example.GetProperty("startedTimestamp").GetInt64());
            Assert.True(example.GetProperty("stopObservedTimestamp").GetInt64() >= started);
            Assert.True(example.GetProperty("observedTimestamp").GetInt64() >= example.GetProperty("stopObservedTimestamp").GetInt64());
            if (completion is 0 or 5)
                Assert.Equal(completion == 0, example.GetProperty("payloadMatches").GetBoolean());
            if (completion is 2 or 3)
                Assert.Equal(completion == 2 ? typeof(InvalidOperationException).FullName : typeof(OperationCanceledException).FullName,
                    example.GetProperty("exceptionType").GetString());
            Assert.Equal(hasFailures, root.GetProperty("hasFailures").GetBoolean());
            Assert.Equal(0, root.GetProperty("unexpectedFailures").GetInt64());
            Assert.Equal(0, root.GetProperty("dataMismatches").GetInt64());
            Assert.Empty(root.GetProperty("traffic").EnumerateArray());
            var accounting = root.GetProperty("clusterOperationAccounting");
            Assert.Equal(33, accounting.GetProperty("issued").GetInt64());
            Assert.Equal(32, accounting.GetProperty("warmupOperations").GetInt64());
            Assert.Equal(0, accounting.GetProperty("recordedOutcomes").GetInt64());
            Assert.Equal(1, accounting.GetProperty("shutdownObserved").GetInt64());
            Assert.True(accounting.GetProperty("valid").GetBoolean());
            Assert.Equal(completion == 4 ? 1 : 0, unfinished.Count);
            if (completion == 4) Assert.Same(operation.Task, unfinished[0]);
        }
        finally
        {
            operation.TrySetResult("released after pending observation");
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ShutdownObservation_MustKeepAllCounts_WhenExamplesReachTheirBound()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pulserpc-shutdown-bound-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("test", new SoakOptions { OutputDirectory = folder });
            metrics.CurrentPhase = "recovery";
            var unfinished = new List<Task>();
            using var request = new CancellationTokenSource();
            request.Cancel();
            for (var operationId = 1; operationId <= 66; operationId++)
            {
                var payload = operationId.ToString("D16", System.Globalization.CultureInfo.InvariantCulture) + ":payload";
                await ClusterRpcSoak.ObserveShutdownCompletionAsync(
                    Task.FromResult(payload + "|node-a>node-b"), payload, true, "healthy", "recovery",
                    Stopwatch.GetTimestamp(), request.Token, metrics, unfinished, TimeSpan.Zero);
            }

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            Assert.True(report.RootElement.TryGetProperty("shutdownTerminals", out var shutdown),
                "Shutdown observations need bounded diagnostics with complete counts.");
            Assert.Equal(66, shutdown.GetProperty("total").GetInt64());
            Assert.Equal(66, shutdown.GetProperty("succeeded").GetInt64());
            Assert.Equal(64, shutdown.GetProperty("exampleLimit").GetInt32());
            Assert.Equal(64, shutdown.GetProperty("examples").GetArrayLength());
            Assert.Equal(2, shutdown.GetProperty("suppressedExamples").GetInt64());
            Assert.Equal(1, shutdown.GetProperty("minimumOperationId").GetInt64());
            Assert.Equal(66, shutdown.GetProperty("maximumOperationId").GetInt64());
            Assert.False(report.RootElement.GetProperty("hasFailures").GetBoolean());
            Assert.Empty(report.RootElement.GetProperty("traffic").EnumerateArray());
            Assert.Empty(unfinished);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task ShutdownObservation_MustWaitForUnderlyingCompletion_AndKeepBothPhaseObservations()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pulserpc-shutdown-phase-" + Guid.NewGuid().ToString("N"));
        var operation = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var metrics = new SoakMetrics("test", new SoakOptions { OutputDirectory = folder });
            using var request = new CancellationTokenSource();
            request.Cancel();
            metrics.CurrentPhase = "recovery";
            const string payload = "0000000000000042:payload";
            var unfinished = new List<Task>();
            var observation = ClusterRpcSoak.ObserveShutdownCompletionAsync(operation.Task, payload, true,
                "healthy", "fault", Stopwatch.GetTimestamp(), request.Token, metrics, unfinished, TimeSpan.FromSeconds(5));
            Assert.False(observation.IsCompleted);
            metrics.CurrentPhase = "cleanup";
            operation.SetResult(payload + "|node-a>node-b");
            await observation.WaitAsync(TimeSpan.FromSeconds(5));

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var example = Assert.Single(report.RootElement.GetProperty("shutdownTerminals").GetProperty("examples").EnumerateArray());
            Assert.Equal("succeeded", example.GetProperty("state").GetString());
            Assert.Equal("fault", example.GetProperty("startPhase").GetString());
            Assert.Equal("recovery", example.GetProperty("stopPhase").GetString());
            Assert.Equal("cleanup", example.GetProperty("observedPhase").GetString());
            Assert.Empty(unfinished);
        }
        finally
        {
            operation.TrySetResult("released");
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ShutdownFaultAfterExampleLimit_MustStillBeCountedAndFailTheRun()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pulserpc-shutdown-overflow-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("test", new SoakOptions { OutputDirectory = folder });
            using var request = new CancellationTokenSource();
            request.Cancel();
            var unfinished = new List<Task>();
            for (var i = 1; i <= 65; i++)
            {
                var payload = i.ToString("D16", System.Globalization.CultureInfo.InvariantCulture) + ":payload";
                var operation = i == 65 ? Task.FromException<string>(new InvalidOperationException())
                    : Task.FromResult(payload + "|node-a>node-b");
                await ClusterRpcSoak.ObserveShutdownCompletionAsync(operation, payload, true, "healthy", "recovery",
                    Stopwatch.GetTimestamp(), request.Token, metrics, unfinished, TimeSpan.Zero);
            }
            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var root = report.RootElement;
            var shutdown = root.GetProperty("shutdownTerminals");
            Assert.Equal(65, shutdown.GetProperty("total").GetInt64());
            Assert.Equal(1, shutdown.GetProperty("faulted").GetInt64());
            Assert.Equal(1, shutdown.GetProperty("suppressedExamples").GetInt64());
            Assert.Equal(65, shutdown.GetProperty("maximumOperationId").GetInt64());
            Assert.Equal(64, shutdown.GetProperty("examples").GetArrayLength());
            Assert.True(root.GetProperty("hasFailures").GetBoolean());
            Assert.Equal(0, root.GetProperty("unexpectedFailures").GetInt64());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task FinalAccounting_MustUseExistingBusinessCounters_AndExposeMissingIssuedOperations()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pulserpc-shutdown-accounting-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("test", new SoakOptions { OutputDirectory = folder });
            metrics.Record("healthy", "baseline", Stopwatch.GetTimestamp(), SoakOutcome.Success);
            metrics.Record("fault-target", "fault", Stopwatch.GetTimestamp(), SoakOutcome.ExpectedFailure);
            // 32 warmup + 2 recorded outcomes cannot account for 35 issued operations.
            metrics.RecordClusterOperationAccounting(35, 32);
            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));
            var accounting = report.RootElement.GetProperty("clusterOperationAccounting");
            Assert.Equal(2, accounting.GetProperty("recordedOutcomes").GetInt64());
            Assert.Equal(0, accounting.GetProperty("shutdownObserved").GetInt64());
            Assert.Equal(1, accounting.GetProperty("unaccounted").GetInt64());
            Assert.False(accounting.GetProperty("valid").GetBoolean());
            Assert.True(report.RootElement.GetProperty("hasFailures").GetBoolean());
            Assert.Equal(0, report.RootElement.GetProperty("unexpectedFailures").GetInt64());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
