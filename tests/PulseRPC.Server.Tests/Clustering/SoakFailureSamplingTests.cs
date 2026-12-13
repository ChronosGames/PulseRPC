using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class SoakFailureSamplingTests
{
    [Fact]
    public async Task DuplicateStorm_MustLeaveFirstEvidenceForLaterFaultAndDifferentForwardFailure()
    {
        await WithMetrics(async metrics =>
        {
            for (var operation = 1; operation <= 300; operation++)
                Record(metrics, operation, new TaskCanceledException("request " + operation), faultId: 1);
            Record(metrics, 301, new TaskCanceledException(), faultId: 2);
            Record(metrics, 302, new InvalidOperationException(), faultId: 2,
                forward: Forward(302, new("System.ObjectDisposedException", null, "SemaphoreSlim")));
            Record(metrics, 303, new InvalidOperationException(), faultId: 2,
                forward: Forward(303, new("System.ObjectDisposedException", null, "NetworkStream")));

            using var summary = await Read(metrics);
            var root = summary.RootElement;
            var examples = root.GetProperty("failureExamples").EnumerateArray().ToArray();
            Assert.Equal(new long[] { 1, 301, 302, 303 }, examples.Select(x => x.GetProperty("operationId").GetInt64()));
            Assert.Equal(299, root.GetProperty("suppressedUnexpectedFailureExamples").GetInt64());
            var aggregates = root.GetProperty("failureAggregates").EnumerateArray().ToArray();
            Assert.Equal(4, aggregates.Length);
            Assert.Equal(303, aggregates.Sum(x => x.GetProperty("count").GetInt64()));
            Assert.Equal(300, aggregates.Single(x => x.GetProperty("signature").GetProperty("faultId").GetInt32() == 1)
                .GetProperty("count").GetInt64());
            Assert.Equal(0, root.GetProperty("overflowUnexpectedFailureAggregates").GetInt64());
        });
    }

    [Fact]
    public async Task Signature_MustIgnoreMessageOperationTimestampsAndChainArrayIdentity()
    {
        await WithMetrics(async metrics =>
        {
            for (var operation = 1; operation <= 20; operation++)
                Record(metrics, operation, new InvalidOperationException("different message " + operation),
                    forward: Forward(operation, new("System.Net.Sockets.SocketException", (int)SocketError.ConnectionReset, null)));
            using var summary = await Read(metrics);
            var aggregate = Assert.Single(summary.RootElement.GetProperty("failureAggregates").EnumerateArray());
            Assert.Equal(20, aggregate.GetProperty("count").GetInt64());
            Assert.True(aggregate.GetProperty("exampleSaved").GetBoolean());
            Assert.Equal(1, aggregate.GetProperty("firstOperationId").GetInt64());
            Assert.Equal(20, aggregate.GetProperty("lastOperationId").GetInt64());
            Assert.Single(summary.RootElement.GetProperty("failureExamples").EnumerateArray());
        });
    }

    [Theory]
    [InlineData("reason")]
    [InlineData("outer-object")]
    [InlineData("outer-code")]
    [InlineData("outer-socket")]
    [InlineData("forward-type")]
    [InlineData("forward-code")]
    [InlineData("forward-socket")]
    [InlineData("forward-kind")]
    [InlineData("chain-type")]
    [InlineData("chain-object")]
    [InlineData("chain-socket")]
    [InlineData("chain-truncated")]
    public async Task Signature_MustSeparateStructuredDiagnosticDifferences(string difference)
    {
        await WithMetrics(async metrics =>
        {
            Exception first = difference switch
            {
                "outer-object" => new ObjectDisposedException("first"),
                "outer-code" => new PulseRemoteException("opaque", "FIRST"),
                "outer-socket" => new SocketException((int)SocketError.ConnectionReset),
                _ => new InvalidOperationException()
            };
            var second = difference switch
            {
                "outer-object" => new ObjectDisposedException("second"),
                "outer-code" => new PulseRemoteException("opaque", "SECOND"),
                "outer-socket" => new SocketException((int)SocketError.ConnectionRefused),
                _ => first
            };
            var forward = Forward(1, new("System.ObjectDisposedException", null, "first"));
            var changed = difference switch
            {
                "forward-type" => forward with { ExceptionType = "System.Exception" },
                "forward-code" => forward with { ErrorCode = "SECOND" },
                "forward-socket" => forward with { SocketErrorCode = (int)SocketError.ConnectionReset },
                "forward-kind" => forward with { Kind = "network" },
                "chain-type" => forward with { ExceptionChain = [new("System.Exception", null, "first")] },
                "chain-object" => forward with { ExceptionChain = [new("System.ObjectDisposedException", null, "second")] },
                "chain-socket" => forward with { ExceptionChain = [new("System.ObjectDisposedException", (int)SocketError.ConnectionReset, "first")] },
                "chain-truncated" => forward with { ExceptionChainTruncated = true },
                _ => forward
            };
            Record(metrics, 1, first, forward: forward);
            Record(metrics, 2, second, reason: difference == "reason" ? "different" : "unknown-forward-failure", forward: changed);
            using var summary = await Read(metrics);
            Assert.Equal(2, summary.RootElement.GetProperty("failureAggregates").GetArrayLength());
            Assert.Equal(2, summary.RootElement.GetProperty("failureExamples").GetArrayLength());
        });
    }

    [Fact]
    public async Task Signature_MustKeepDifferentCancellationTokenEvidence()
    {
        await WithMetrics(async metrics =>
        {
            using var caller = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
            caller.Cancel();
            Record(metrics, 1, new OperationCanceledException(caller.Token), requestToken: caller.Token);
            Record(metrics, 2, new OperationCanceledException(linked.Token), requestToken: caller.Token);
            using var summary = await Read(metrics);
            Assert.Equal(2, summary.RootElement.GetProperty("failureAggregates").GetArrayLength());
            var examples = summary.RootElement.GetProperty("failureExamples").EnumerateArray().ToArray();
            Assert.True(examples[0].GetProperty("cancellation").GetProperty("exceptionTokenEqualsRequestToken").GetBoolean());
            Assert.False(examples[1].GetProperty("cancellation").GetProperty("exceptionTokenEqualsRequestToken").GetBoolean());
        });
    }

    [Fact]
    public async Task Aggregates_MustBeBoundedPerOutcomeAndAccountForEveryOverflowUnderConcurrency()
    {
        await WithMetrics(async metrics =>
        {
            // Fill known groups deterministically; subsequent parallel updates must
            // still find them after distinct-group capacity has been exhausted.
            foreach (var expected in new[] { false, true })
                for (var index = 0; index < 300; index++)
                    Record(metrics, index + 1, new TimeoutException(), expected: expected, reason: "reason-" + index);
            Parallel.For(0, 1536, index => Record(metrics, index + 1000, new TimeoutException(),
                expected: index >= 768, reason: "reason-" + index % 256));

            using var summary = await Read(metrics);
            var root = summary.RootElement;
            Assert.Equal(256, root.GetProperty("failureAggregateLimitPerOutcome").GetInt32());
            var aggregates = root.GetProperty("failureAggregates").EnumerateArray().ToArray();
            Assert.Equal(512, aggregates.Length);
            Assert.All(aggregates, aggregate => Assert.Equal(4, aggregate.GetProperty("count").GetInt64()));
            foreach (var outcome in new[] { "ExpectedFailure", "UnexpectedFailure" })
            {
                var matching = aggregates.Where(x => x.GetProperty("signature").GetProperty("outcome").GetString() == outcome).ToArray();
                Assert.Equal(256, matching.Length);
                Assert.Equal(64, matching.Count(x => x.GetProperty("exampleSaved").GetBoolean()));
                Assert.Equal(1024, matching.Sum(x => x.GetProperty("count").GetInt64()));
            }
            Assert.Equal(44, root.GetProperty("overflowExpectedFailureAggregates").GetInt64());
            Assert.Equal(44, root.GetProperty("overflowUnexpectedFailureAggregates").GetInt64());
            Assert.Equal(1004, root.GetProperty("suppressedExpectedFailureExamples").GetInt64());
            Assert.Equal(1004, root.GetProperty("suppressedUnexpectedFailureExamples").GetInt64());
            Assert.Equal(1068, root.GetProperty("unexpectedFailures").GetInt64());
            Assert.Equal(128, root.GetProperty("failureExamples").GetArrayLength());
        });
    }

    private static SoakForwardFailure Forward(long operation, SoakExceptionLayer layer)
        => new(operation, Stopwatch.GetTimestamp(), "System.IO.IOException", null, null, "unknown", [layer], false);

    private static void Record(SoakMetrics metrics, long operation, Exception exception, int faultId = 1,
        bool expected = false, string reason = "unknown-forward-failure", SoakForwardFailure? forward = null,
        CancellationToken requestToken = default)
    {
        var now = Stopwatch.GetTimestamp();
        metrics.RecordFailure("fault-target", "fault", "fault", now - 1, now, operation, exception,
            new(expected, reason, new(faultId, "node-stop", 1, long.MaxValue), forward), requestToken: requestToken);
    }

    private static async Task<JsonDocument> Read(SoakMetrics metrics)
        => JsonDocument.Parse(await File.ReadAllTextAsync(await metrics.CompleteAsync()));

    private static async Task WithMetrics(Func<SoakMetrics, Task> test)
    {
        var folder = Path.Combine(Path.GetTempPath(), "pulserpc-soak-sampling-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var metrics = new SoakMetrics("test", new SoakOptions { OutputDirectory = folder });
            await test(metrics);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
