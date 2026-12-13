using System.Diagnostics;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class SoakFailureEvidenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CollidingOperationIds_MustBothRetainEvidenceUntilTheirOwnClassification(bool reverseArrival)
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp();
        policy.BeginFault(1, "slow-connection", started, long.MaxValue);
        long[] ids = [42, 42 + SoakFailurePolicy.EvidenceCapacity];
        foreach (var id in reverseArrival ? ids.Reverse() : ids)
            policy.RecordForwardFailure($"{id}:payload", new IOException(), default);

        var ended = Stopwatch.GetTimestamp();
        var unrelated = Classify(policy, 42 + 2 * SoakFailurePolicy.EvidenceCapacity, started, ended);
        Assert.False(unrelated.Expected);
        Assert.Null(unrelated.ForwardFailure);
        foreach (var id in ids)
        {
            var decision = Classify(policy, id, started, ended);
            Assert.True(decision.Expected);
            Assert.Equal(id, decision.ForwardFailure!.Value.OperationId);
            Assert.Null(Classify(policy, id, started, ended).ForwardFailure);
        }
        Assert.Equal(0, policy.OverwrittenEvidence);
    }

    [Fact]
    public void FullCapacity_MustEvictOldestUnconsumedEvidenceAndCountEveryDiscard()
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp();
        policy.BeginFault(1, "slow-connection", started, long.MaxValue);
        const int excess = 9;
        var total = SoakFailurePolicy.EvidenceCapacity + excess;
        // Sparse, descending IDs model old slow requests completing after newer traffic.
        // Every ID shares the old ring index, but all are distinct in-flight failures.
        for (var index = 0; index < total; index++)
        {
            var id = 1L + (total - index) * SoakFailurePolicy.EvidenceCapacity;
            policy.RecordForwardFailure($"{id}:payload", new IOException(), default);
        }

        var ended = Stopwatch.GetTimestamp();
        var retained = 0;
        for (var index = 0; index < total; index++)
        {
            var id = 1L + (total - index) * SoakFailurePolicy.EvidenceCapacity;
            var decision = Classify(policy, id, started, ended);
            Assert.Equal(index >= excess, decision.Expected);
            if (decision.ForwardFailure is { } evidence)
            {
                Assert.Equal(id, evidence.OperationId);
                retained++;
            }
        }
        Assert.Equal(SoakFailurePolicy.EvidenceCapacity, retained);
        Assert.Equal(excess, policy.OverwrittenEvidence);
    }

    [Fact]
    public void ConsumedEvidence_MustReleaseCapacityWithoutEvictingUnconsumedEvidence()
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp();
        policy.BeginFault(1, "slow-connection", started, long.MaxValue);
        policy.RecordForwardFailure("1:keep", new IOException(), default);
        for (var index = 1; index <= 3 * SoakFailurePolicy.EvidenceCapacity; index++)
        {
            var id = 1L + index * SoakFailurePolicy.EvidenceCapacity;
            policy.RecordForwardFailure($"{id}:consume", new IOException(), default);
            Assert.True(Classify(policy, id, started, Stopwatch.GetTimestamp()).Expected);
        }

        Assert.True(Classify(policy, 1, started, Stopwatch.GetTimestamp()).Expected);
        Assert.Equal(0, policy.OverwrittenEvidence);
    }

    private static SoakFailureDecision Classify(SoakFailurePolicy policy, long id, long started, long ended)
        => policy.Classify(new PulseRemoteException("opaque remote failure", "INTERNAL_ERROR"),
            false, "fault", id, started, ended, default);
}
