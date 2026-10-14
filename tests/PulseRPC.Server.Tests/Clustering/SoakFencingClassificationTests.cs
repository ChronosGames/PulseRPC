using System.Diagnostics;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class SoakFencingClassificationTests
{
    [Fact]
    public void FencingRequiresMatchingStructuredForwardEvidence()
    {
        var decision = Classify(new PulseRemoteException("opaque", "ACTOR_LEASE_FENCED"));
        Assert.True(decision.Expected);
        Assert.Equal("matched-lease-fencing-with-fault-overlap", decision.Reason);
    }

    [Theory]
    [InlineData(0)] // no evidence
    [InlineData(1)] // different operation
    [InlineData(2)] // evidence outside request time
    [InlineData(3)] // request outside fault window
    [InlineData(4)] // healthy path
    public void FencingWithoutValidAttributionRemainsUnexpected(int invalidContext)
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp() - 1;
        policy.BeginFault(1, "node-stop", started, long.MaxValue);
        if (invalidContext != 0)
            policy.RecordForwardFailure(invalidContext == 1 ? "43:body" : "42:body",
                new PulseRemoteException("opaque", "ACTOR_LEASE_FENCED"), default);
        if (invalidContext == 2) started = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        var ended = invalidContext == 2 ? started + 1 : Stopwatch.GetTimestamp();
        if (invalidContext == 3) policy.EndFault(started);

        Assert.False(policy.Classify(new PulseRemoteException("opaque", "ACTOR_LEASE_FENCED"),
            invalidContext == 4, "fault", 42, started, ended, default).Expected);
    }

    [Theory]
    [InlineData("INVALID_OPERATION")]
    [InlineData("INTERNAL_ERROR")]
    [InlineData("CUSTOM_ERROR")]
    [InlineData(null)]
    public void OtherErrorsCannotBorrowFencingEvidence(string? code)
        => Assert.False(Classify(new PulseRemoteException("ACTOR_LEASE_FENCED in text only", code)).Expected);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FencingCannotBorrowNetworkOrUnknownEvidence(bool unknown)
        => Assert.False(Classify(new PulseRemoteException("opaque", "ACTOR_LEASE_FENCED"),
            unknown ? new InvalidOperationException("lease fencing in text only") : new IOException()).Expected);

    private static SoakFailureDecision Classify(Exception outer, Exception? forward = null)
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp() - 1;
        policy.BeginFault(1, "node-stop", started, long.MaxValue);
        policy.RecordForwardFailure("42:body", forward ?? new PulseRemoteException("opaque", "ACTOR_LEASE_FENCED"), default);
        return policy.Classify(outer, false, "fault", 42, started, Stopwatch.GetTimestamp(), default);
    }
}
