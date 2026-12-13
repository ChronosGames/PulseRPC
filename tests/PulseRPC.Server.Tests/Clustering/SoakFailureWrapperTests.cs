using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Benchmark.Soak;
using PulseRPC.Server.Clustering;
using PulseRPC.Shared;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class SoakFailureWrapperTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public void KnownForwardFailure_ExactIoWrappersMustPreserveClassification(int wrappers, bool socket)
    {
        // GetPeerAsync wraps its previous connect timeout in IOException during
        // reconnect backoff; OnStateChanged wraps the NetworkStream I/O failure.
        Exception terminal = socket
            ? new SocketException((int)SocketError.ConnectionReset)
            : new TimeoutException("opaque deadline", new TaskCanceledException());
        var decision = ClassifyForward(Wrap(terminal, wrappers));

        Assert.True(decision.Expected);
        Assert.Equal(socket ? "network" : "timeout", decision.ForwardFailure!.Value.Kind);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void OperationAborted_ExactForwardIoWrappersMustRetainAttribution(int wrappers)
    {
        var decision = ClassifyForward(Wrap(new SocketException((int)SocketError.OperationAborted), wrappers),
            new PulseRemoteException("opaque remote error", "INTERNAL_ERROR"));

        Assert.True(decision.Expected);
        Assert.Equal("network", decision.ForwardFailure!.Value.Kind);
        Assert.Equal("matched-forward-failure-with-fault-overlap", decision.Reason);
    }

    [Theory]
    [InlineData(0)] // no evidence
    [InlineData(1)] // different operation
    [InlineData(2)] // evidence precedes request
    [InlineData(3)] // request outside fault window
    [InlineData(4)] // healthy traffic
    [InlineData(5)] // no fault window
    public void OperationAborted_WithoutValidForwardAttributionMustStayUnexpected(int invalidContext)
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp() - 1;
        if (invalidContext != 5) policy.BeginFault(1, "connection-reset", started, long.MaxValue);
        if (invalidContext != 0)
            policy.RecordForwardFailure(invalidContext == 1 ? "43:payload" : "42:payload",
                Wrap(new SocketException((int)SocketError.OperationAborted), 1), default);
        if (invalidContext == 2) started = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        var ended = invalidContext == 2 ? started + 1 : Stopwatch.GetTimestamp();
        if (invalidContext == 3) policy.EndFault(started);

        Assert.False(policy.Classify(new PulseRemoteException("opaque remote error", "INTERNAL_ERROR"),
            invalidContext == 4, "fault", 42, started, ended, default).Expected);
    }

    [Theory]
    [InlineData(0)] // bare socket failure lacks the instrumented I/O wrapper
    [InlineData(1)] // IOException subclass
    [InlineData(2)] // excessive wrapper depth
    public void OperationAborted_UnknownForwardShapeMustStayUnexpected(int shape)
    {
        var socket = new SocketException((int)SocketError.OperationAborted);
        Exception failure = shape switch
        {
            0 => socket,
            1 => new DerivedIOException(socket),
            _ => Wrap(socket, 4)
        };

        var decision = ClassifyForward(failure, new TimeoutException());

        Assert.False(decision.Expected);
        Assert.Equal("unknown-forward-failure", decision.Reason);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void OperationAborted_LocalFailureWithoutForwardEvidenceMustStayUnexpected(int wrappers)
    {
        var policy = new SoakFailurePolicy();
        policy.BeginFault(1, "connection-reset", 100, 300);

        Assert.False(policy.Classify(Wrap(new SocketException((int)SocketError.OperationAborted), wrappers),
            false, "fault", 42, 110, 200, default).Expected);
    }

    [Fact]
    public void OperationAborted_MustNotReplaceFirstUnknownForwardFailure()
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp() - 1;
        policy.BeginFault(1, "connection-reset", started, long.MaxValue);
        policy.RecordForwardFailure("42:payload", new NullReferenceException(), default);
        policy.RecordForwardFailure("42:payload",
            Wrap(new SocketException((int)SocketError.OperationAborted), 1), default);

        var decision = policy.Classify(new PulseRemoteException("opaque remote error", "INTERNAL_ERROR"),
            false, "fault", 42, started, Stopwatch.GetTimestamp(), default);

        Assert.False(decision.Expected);
        Assert.Equal("System.NullReferenceException", decision.ForwardFailure!.Value.ExceptionType);
        Assert.Equal("unknown-forward-failure", decision.Reason);
    }

    [Theory]
    [InlineData(0)] // protocol/programming error
    [InlineData(1)] // IOException subclass
    [InlineData(2)] // unrelated cancellation
    [InlineData(3)] // connection-close provenance is not established by the name
    [InlineData(4)] // non-network socket failure
    [InlineData(5)] // unrecognized inner exception
    public void WrappedUnknownFailure_MustNotBeExcusedByKnownOuterTimeout(int kind)
    {
        using var unrelated = new CancellationTokenSource();
        unrelated.Cancel();
        Exception terminal = kind switch
        {
            0 => new InvalidDataException(),
            1 => new DerivedIOException(new SocketException((int)SocketError.ConnectionReset)),
            2 => new OperationCanceledException(unrelated.Token),
            3 => new ObjectDisposedException("TcpNodeTransportConnection"),
            4 => new SocketException((int)SocketError.AccessDenied),
            _ => new NullReferenceException(),
        };

        var decision = ClassifyForward(Wrap(terminal, 2), new TimeoutException());

        Assert.False(decision.Expected);
        Assert.Equal("unknown-forward-failure", decision.Reason);
    }

    [Fact]
    public void ExcessiveIoWrapperDepth_MustStayUnexpected()
    {
        var decision = ClassifyForward(Wrap(new SocketException((int)SocketError.ConnectionReset), 4));
        Assert.False(decision.Expected);
        Assert.Equal("unknown", decision.ForwardFailure!.Value.Kind);
    }

    [Fact]
    public void LocalIoWrapperWithoutForwardEvidence_MustStayUnexpected()
    {
        var policy = new SoakFailurePolicy();
        policy.BeginFault(1, "node-stop", 100, 300);
        Assert.False(policy.Classify(Wrap(new TimeoutException(), 1), false,
            "fault", 42, 110, 200, default).Expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StructuredRemoteInternalError_WithKnownForwardWrapperMustRetainAttribution(bool socket)
    {
        Exception failure = socket
            ? Wrap(new SocketException((int)SocketError.ConnectionReset), 2)
            : Wrap(new TimeoutException("opaque deadline", new TaskCanceledException()), 1);

        var decision = ClassifyForward(failure, new PulseRemoteException("opaque remote error", "INTERNAL_ERROR"));

        Assert.True(decision.Expected);
        Assert.Equal("matched-forward-failure-with-fault-overlap", decision.Reason);
    }

    [Theory]
    [InlineData("INTERNAL_ERROR", false)]
    [InlineData("TIMEOUT", false)]
    [InlineData("INTERNAL_ERROR", true)]
    [InlineData("TIMEOUT", true)]
    public void StructuredRemoteError_UnknownForwardEvidenceMustStillWin(string outerCode, bool remoteInner)
    {
        Exception failure = remoteInner
            ? new PulseRemoteException("opaque terminal failure", "INTERNAL_ERROR")
            : new NullReferenceException();

        var decision = ClassifyForward(failure, new PulseRemoteException("opaque outer failure", outerCode));

        Assert.False(decision.Expected);
        Assert.Equal("unknown-forward-failure", decision.Reason);
    }

    [Theory]
    [InlineData(0)] // no evidence
    [InlineData(1)] // different operation
    [InlineData(2)] // evidence outside request time
    [InlineData(3)] // request outside fault window
    [InlineData(4)] // healthy traffic
    public void StructuredRemoteInternalError_WithoutValidAttributionMustStayUnexpected(int invalidContext)
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp() - 1;
        policy.BeginFault(1, "connection-reset", started, long.MaxValue);
        if (invalidContext != 0)
            policy.RecordForwardFailure(invalidContext == 1 ? "43:payload" : "42:payload", new IOException(), default);
        if (invalidContext == 2) started = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        var ended = invalidContext == 2 ? started + 1 : Stopwatch.GetTimestamp();
        if (invalidContext == 3) policy.EndFault(started);

        Assert.False(policy.Classify(new PulseRemoteException("opaque remote error", "INTERNAL_ERROR"),
            invalidContext == 4, "fault", 42, started, ended, default).Expected);
    }

    [Theory]
    [InlineData("UNAUTHORIZED")]
    [InlineData("INVALID_OPERATION")]
    [InlineData("SERVER_BUSY")]
    [InlineData("CUSTOM_ERROR")]
    [InlineData(null)]
    public void StructuredRemoteError_OtherCodesMustNotBorrowKnownForwardEvidence(string? code)
    {
        var decision = ClassifyForward(Wrap(new SocketException((int)SocketError.ConnectionReset), 2),
            new PulseRemoteException("INTERNAL_ERROR appearing only in text", code));

        Assert.False(decision.Expected);
    }

    [Fact]
    public async Task NodeConnectionDisconnectWrapper_MustPreserveKnownSocketFailureAtForwardBoundary()
    {
        var client = new TcpNodeClient("policy-test", new TcpTransportOptions(),
            TimeSpan.FromSeconds(1), NullLogger.Instance);
        var connection = new TcpNodeTransportConnection(client, TimeSpan.FromSeconds(1), 1, NullLogger.Instance);
        try
        {
            var pending = (ConcurrentDictionary<Guid, TaskCompletionSource<ReadOnlyMemory<byte>>>)
                typeof(TcpNodeTransportConnection).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(connection)!;
            var completion = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(pending.TryAdd(Guid.NewGuid(), completion));
            var readFailure = new IOException("opaque read failure", new SocketException((int)SocketError.ConnectionReset));

            // Exercise the production disconnect wrapper and pending-call failure,
            // rather than reproducing that wrapper inside the classifier test.
            typeof(TcpNodeTransportConnection).GetMethod("OnStateChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(connection, [client, new TransportStateEventArgs(client.Id,
                    ConnectionState.Connected, ConnectionState.Disconnected, exception: readFailure)]);
            var failure = await Assert.ThrowsAsync<IOException>(() => completion.Task);
            Assert.Same(readFailure, failure.InnerException);
            Assert.Empty(pending);

            Assert.True(ClassifyForward(failure).Expected);
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    private static SoakFailureDecision ClassifyForward(Exception failure, Exception? outer = null)
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp() - 1;
        policy.BeginFault(1, "connection-reset", started, long.MaxValue);
        policy.RecordForwardFailure("42:payload", failure, default);
        return policy.Classify(outer ?? new InvalidOperationException("opaque remote error"),
            false, "fault", 42, started, Stopwatch.GetTimestamp(), default);
    }

    private static Exception Wrap(Exception terminal, int wrappers)
    {
        for (var i = 0; i < wrappers; i++) terminal = new IOException("opaque I/O wrapper", terminal);
        return terminal;
    }

    private sealed class DerivedIOException(Exception inner) : IOException("derived I/O", inner);
}
