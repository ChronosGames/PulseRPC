using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;

namespace PulseRPC.Benchmark.Soak;

// Kept in the benchmark: this is fault-injection attribution, not a runtime retry policy.
internal sealed class SoakFailurePolicy
{
    internal const int EvidenceCapacity = 1024;
    private readonly object _gate = new();
    private readonly SoakForwardFailure?[] _forwardFailures = new SoakForwardFailure?[EvidenceCapacity];
    private SoakFaultWindow? _fault;
    private long _overwritten;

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
            ref var slot = ref _forwardFailures[id & (EvidenceCapacity - 1)];
            if (slot is { } previous)
            {
                Interlocked.Increment(ref _overwritten);
                if (previous.OperationId >= id) return;
            }
            slot = evidence;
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
            ref var slot = ref _forwardFailures[operationId & (EvidenceCapacity - 1)];
            if (slot is { } found && found.OperationId == operationId)
            {
                evidence = found;
                slot = null;
            }
        }
        // Phase names never authorize an error. A matching time window is correlation,
        // not proof that the injected fault caused this particular failure.
        if (healthy) return new(false, "healthy-path", fault, evidence);
        if (endedTimestamp <= startedTimestamp || fault is not { } window ||
            window.EndedTimestamp <= window.StartedTimestamp || endedTimestamp <= window.StartedTimestamp ||
            startedTimestamp >= window.EndedTimestamp)
            return new(false, "no-overlapping-fault", fault, evidence);
        if (evidence is { } observed)
        {
            if (observed.Timestamp < startedTimestamp || observed.Timestamp > endedTimestamp ||
                observed.Timestamp < window.StartedTimestamp)
                return new(false, "out-of-window-forward-evidence", fault, evidence);
            // A later timeout/reset must not hide an already observed internal error.
            if (observed.Kind == "unknown") return new(false, "unknown-forward-failure", fault, evidence);
        }
        var kind = FailureKind(exception, requestToken, forwarding: false);
        if (kind != "unknown") return new(true, "known-" + kind + "-with-fault-overlap", fault, evidence);
        // The node transport flattens remote errors to InvalidOperationException.
        // Do not inspect its text: only the same operation's original B->C failure
        // can recover attribution. Unrelated local exception types stay unexpected.
        if (exception.GetType() == typeof(InvalidOperationException) && evidence is not null)
            return new(true, "matched-forward-failure-with-fault-overlap", fault, evidence);
        return new(false, "unrecognized-failure", fault, evidence);
    }

    private static string FailureKind(Exception exception, CancellationToken token, bool forwarding)
    {
        if (exception.GetType() == typeof(TimeoutException)) return "timeout";
        if (exception is OperationCanceledException cancelled && token.CanBeCanceled &&
            token.IsCancellationRequested && cancelled.CancellationToken == token) return "deadline-cancel";
        if (exception is PulseRemoteException { ErrorCode: "TIMEOUT" }) return "remote-timeout";
        if (exception is SocketException socket && IsConnectionFailure(socket.SocketErrorCode)) return "network";
        // Plain I/O failures are trusted only at the instrumented B->C network await.
        // Never allow IOException subclasses (including InvalidDataException), nor
        // arbitrary inner exceptions which may describe protocol/programming errors.
        if (forwarding && exception.GetType() == typeof(IOException) &&
            (exception.InnerException is null || exception.InnerException is SocketException inner &&
                IsConnectionFailure(inner.SocketErrorCode))) return "network";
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
