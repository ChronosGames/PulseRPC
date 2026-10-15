using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using PulseRPC.Server.Clustering;

namespace PulseRPC.Benchmark.Soak;

// Kept in the benchmark: this is fault-injection attribution, not a runtime retry policy.
internal sealed class SoakFailurePolicy
{
    internal const int EvidenceCapacity = 1024;
    // The runtime type is internal and Benchmark is unsigned. Resolve it once from
    // the trusted Server assembly; a missing/renamed type must fail visibly, never
    // fall back to message or exception type-name matching.
    private static readonly Type ConnectionWriteAbortedType = typeof(TcpNodeTransport).Assembly.GetType(
        "PulseRPC.Server.Clustering.NodeConnectionWriteAbortedException", throwOnError: true)!;
    private readonly object _gate = new();
    private readonly Dictionary<long, LinkedListNode<SoakForwardFailure>> _forwardFailures = new(EvidenceCapacity);
    private readonly LinkedList<SoakForwardFailure> _evidenceOrder = new();
    private SoakFaultWindow? _fault;
    private long _overwritten;

    // Discarded duplicate records or oldest unconsumed records evicted at capacity.
    public long OverwrittenEvidence => Interlocked.Read(ref _overwritten);

    public void BeginFault(int id, string name, long startedTimestamp, long deadlineTimestamp)
    {
        lock (_gate) _fault = new(id, name, startedTimestamp, deadlineTimestamp);
    }

    public void EndFault(long timestamp)
    {
        lock (_gate)
            if (_fault is { } fault)
                _fault = fault with { EndedTimestamp = Math.Min(timestamp, fault.EndedTimestamp) };
    }

    public SoakFaultWindow? FindOverlappingFault(long startedTimestamp, long endedTimestamp)
    {
        lock (_gate)
            return _fault is { } fault && endedTimestamp > startedTimestamp &&
                fault.EndedTimestamp > fault.StartedTimestamp && endedTimestamp > fault.StartedTimestamp &&
                startedTimestamp < fault.EndedTimestamp ? fault : null;
    }

    public void RecordForwardFailure(string payload, Exception exception, CancellationToken cancellationToken)
    {
        var separator = payload.IndexOf(':');
        if (separator < 0 || !long.TryParse(payload.AsSpan(0, separator), NumberStyles.None,
                CultureInfo.InvariantCulture, out var id) || id <= 0) return;
        var timestamp = Stopwatch.GetTimestamp();
        var chain = new List<SoakExceptionLayer>(4);
        var current = (Exception?)exception;
        // Diagnostic values only: never retain exception objects, messages or stacks.
        while (current is not null && chain.Count < 4)
        {
            chain.Add(new(current.GetType().FullName ?? current.GetType().Name,
                current is SocketException layerSocket ? (int)layerSocket.SocketErrorCode : null,
                current is ObjectDisposedException disposed ? Limit(disposed.ObjectName) : null));
            current = current.InnerException;
        }
        var evidence = new SoakForwardFailure(id, timestamp,
            exception.GetType().FullName ?? exception.GetType().Name,
            exception is PulseRemoteException remote ? Limit(remote.ErrorCode) : null,
            exception is SocketException socket ? (int)socket.SocketErrorCode : null,
            FailureKind(exception, cancellationToken, forwarding: true), chain.ToArray(), current is not null);
        lock (_gate)
        {
            // Operation IDs can be far apart even with few in-flight calls: healthy
            // traffic continues while the fault target waits. Never alias by ID bits.
            if (_forwardFailures.ContainsKey(id))
            {
                Interlocked.Increment(ref _overwritten);
                return; // Keep the first failure, including an unknown original cause.
            }
            if (_forwardFailures.Count == EvidenceCapacity)
            {
                var oldest = _evidenceOrder.First!;
                _forwardFailures.Remove(oldest.Value.OperationId);
                _evidenceOrder.RemoveFirst();
                Interlocked.Increment(ref _overwritten);
            }
            _forwardFailures.Add(id, _evidenceOrder.AddLast(evidence));
        }
    }

    public SoakFailureDecision Classify(Exception exception, bool healthy, string startPhase,
        long operationId, long startedTimestamp, long endedTimestamp, CancellationToken requestToken)
    {
        SoakFaultWindow? fault;
        SoakForwardFailure? evidence = null;
        lock (_gate)
        {
            fault = _fault;
            if (_forwardFailures.Remove(operationId, out var found))
            {
                evidence = found.Value;
                _evidenceOrder.Remove(found);
            }
        }
        // Phase names never authorize an error. A matching time window is correlation,
        // not proof that the injected fault caused this particular failure.
        if (healthy) return new(false, "healthy-path", fault, evidence);
        if (endedTimestamp <= startedTimestamp || fault is not { } window ||
            window.EndedTimestamp <= window.StartedTimestamp || endedTimestamp <= window.StartedTimestamp ||
            startedTimestamp >= window.EndedTimestamp)
            return new(false, "no-overlapping-fault", fault, evidence);
        var kind = FailureKind(exception, requestToken, forwarding: false);
        if (evidence is { } observed)
        {
            if (observed.Timestamp < startedTimestamp ||
                observed.Timestamp < window.StartedTimestamp)
                return new(false, "out-of-window-forward-evidence", fault, evidence);
            // A later timeout/reset must not hide an already observed internal error.
            if (observed.Kind == "unknown") return new(false, "unknown-forward-failure", fault, evidence);
            if (observed.Timestamp > endedTimestamp)
            {
                // B's independent continuation may report after A captured its end.
                // Keep that timestamp, but only the outer failure can authorize this case.
                return kind != "unknown"
                    ? new(true, "known-" + kind + "-with-fault-overlap-late-forward-evidence", fault, evidence)
                    : new(false, "out-of-window-forward-evidence", fault, evidence);
            }
        }
        if (kind != "unknown") return new(true, "known-" + kind + "-with-fault-overlap", fault, evidence);
        if (exception is PulseRemoteException { ErrorCode: "ACTOR_LEASE_FENCED" } &&
            evidence is { Kind: "lease-fenced" })
            return new(true, "matched-lease-fencing-with-fault-overlap", fault, evidence);
        // A generic remote error needs the same operation's known B->C failure.
        // Keep the legacy flattened form compatible; other structured codes and
        // unrelated local exception types cannot borrow this attribution.
        if (evidence is { Kind: not "lease-fenced" } && (exception.GetType() == typeof(InvalidOperationException) ||
            exception is PulseRemoteException { ErrorCode: "INTERNAL_ERROR" }))
            return new(true, "matched-forward-failure-with-fault-overlap", fault, evidence);
        return new(false, "unrecognized-failure", fault, evidence);
    }

    private static string FailureKind(Exception exception, CancellationToken token, bool forwarding)
    {
        if (exception.GetType() == typeof(TimeoutException)) return "timeout";
        if (exception is OperationCanceledException cancelled && token.CanBeCanceled &&
            token.IsCancellationRequested && cancelled.CancellationToken == token) return "deadline-cancel";
        if (exception is PulseRemoteException { ErrorCode: "TIMEOUT" }) return "remote-timeout";
        // A lease rejection is expected only when the same operation carried the
        // exact framework code at both authenticated hops during a recorded fault.
        if (forwarding && exception is PulseRemoteException { ErrorCode: "ACTOR_LEASE_FENCED" }) return "lease-fenced";
        if (exception is SocketException socket && IsConnectionFailure(socket.SocketErrorCode)) return "network";
        if (forwarding && exception.GetType() == ConnectionWriteAbortedType) return "connection-write-aborted";
        // Only the instrumented B->C await can authorize I/O failures. The node
        // reconnect/read paths wrap known failures; inspect at most three exact
        // IOException wrappers, never subclasses or arbitrary inner exceptions.
        if (forwarding && exception.GetType() == typeof(IOException))
        {
            if (exception.InnerException is null) return "network";
            var inner = exception;
            for (var depth = 0; depth < 3 && inner.GetType() == typeof(IOException) &&
                inner.InnerException is not null; depth++)
                inner = inner.InnerException;
            if (inner.GetType() == ConnectionWriteAbortedType) return "connection-write-aborted";
            if (inner.GetType() == typeof(TimeoutException)) return "timeout";
            if (inner is SocketException wrappedSocket &&
                (IsConnectionFailure(wrappedSocket.SocketErrorCode) ||
                 wrappedSocket.SocketErrorCode == SocketError.OperationAborted))
                return "network";
        }
        return "unknown";
    }

    private static bool IsConnectionFailure(SocketError error) => error is
        SocketError.ConnectionAborted or SocketError.ConnectionReset or SocketError.ConnectionRefused or
        SocketError.TimedOut or SocketError.NetworkDown or SocketError.NetworkUnreachable or
        SocketError.HostDown or SocketError.HostUnreachable or SocketError.NotConnected or SocketError.Shutdown;

    private static string? Limit(string? value) => value is { Length: > 512 } ? value[..512] : value;
}

internal readonly record struct SoakFaultWindow(int Id, string Name, long StartedTimestamp, long EndedTimestamp);
internal readonly record struct SoakExceptionLayer(string ExceptionType, int? SocketErrorCode, string? ObjectName);
internal readonly record struct SoakForwardFailure(long OperationId, long Timestamp, string ExceptionType,
    string? ErrorCode, int? SocketErrorCode, string Kind,
    SoakExceptionLayer[] ExceptionChain, bool ExceptionChainTruncated);
internal readonly record struct SoakFailureDecision(bool Expected, string Reason,
    SoakFaultWindow? Fault, SoakForwardFailure? ForwardFailure);
