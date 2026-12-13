using System.Diagnostics;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class SoakFailureTimingTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void KnownLateForwardFailure_MustNotInvalidateIndependentLocalDeadline(
        bool callerCancellation, bool networkFailure)
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        Exception outer = callerCancellation ? new OperationCanceledException(caller.Token) : new TimeoutException();
        Exception forward = networkFailure ? new IOException() : new TimeoutException();
        var policy = WithLateEvidence(forward, out var started, out var ended);

        var decision = policy.Classify(outer, false, "fault", 42, started, ended, caller.Token);

        Assert.True(decision.Expected);
        Assert.True(decision.ForwardFailure!.Value.Timestamp > ended);
        Assert.Equal(networkFailure ? "network" : "timeout", decision.ForwardFailure.Value.Kind);
        Assert.Equal(42, decision.ForwardFailure.Value.OperationId);
        Assert.False(policy.Classify(outer, true, "fault", 42, started, ended, caller.Token).Expected);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public void UnknownOrBusinessLateForwardFailure_MustStillInvalidateLocalDeadline(
        bool callerCancellation, int forwardKind)
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        Exception outer = callerCancellation ? new OperationCanceledException(caller.Token) : new TimeoutException();
        Exception forward = forwardKind switch
        {
            0 => new NullReferenceException(),
            1 => new InvalidOperationException("business rejection"),
            _ => new PulseRemoteException("business rejection", "INVALID_OPERATION")
        };
        var policy = WithLateEvidence(forward, out var started, out var ended);

        var decision = policy.Classify(outer, false, "fault", 42, started, ended, caller.Token);

        Assert.False(decision.Expected);
        Assert.Equal("unknown", decision.ForwardFailure!.Value.Kind);
        Assert.True(decision.ForwardFailure.Value.Timestamp > ended);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void LateEvidence_MustNotAuthorizeGenericRemoteOrLeaseFailure(int outerKind)
    {
        Exception outer = outerKind switch
        {
            0 => new InvalidOperationException("legacy opaque remote failure"),
            1 => new PulseRemoteException("opaque remote failure", "INTERNAL_ERROR"),
            _ => new PulseRemoteException("lease rejection", "ACTOR_LEASE_FENCED")
        };
        Exception forward = outerKind == 2
            ? new PulseRemoteException("lease rejection", "ACTOR_LEASE_FENCED")
            : new IOException();
        var policy = WithLateEvidence(forward, out var started, out var ended);

        var decision = policy.Classify(outer, false, "fault", 42, started, ended, default);

        Assert.False(decision.Expected);
        Assert.NotNull(decision.ForwardFailure);
        Assert.True(decision.ForwardFailure.Value.Timestamp > ended);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateKnownEvidence_MustNotAuthorizeForeignCancellationOrNoFaultOverlap(bool noOverlap)
    {
        using var caller = new CancellationTokenSource();
        using var foreign = new CancellationTokenSource();
        caller.Cancel();
        foreign.Cancel();
        var policy = WithLateEvidence(new TimeoutException(), out var started, out var ended);
        Exception outer = noOverlap ? new TimeoutException() : new OperationCanceledException(foreign.Token);
        if (noOverlap) policy.BeginFault(2, "next fault", ended + 1, long.MaxValue);

        Assert.False(policy.Classify(outer, false, "fault", 42, started, ended, caller.Token).Expected);
    }

    private static SoakFailurePolicy WithLateEvidence(Exception exception, out long started, out long ended)
    {
        var boundary = Stopwatch.GetTimestamp();
        started = boundary - Stopwatch.Frequency;
        ended = boundary - 1;
        var policy = new SoakFailurePolicy();
        policy.BeginFault(1, "blackhole", started - 1, long.MaxValue);
        // The caller has already captured its end before the independent B continuation
        // records its failure. Classification must not move the RPC end or wait for B.
        policy.RecordForwardFailure("42:payload", exception, default);
        return policy;
    }
}
