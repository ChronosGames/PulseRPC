using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using PulseRPC.Diagnostics;

namespace PulseRPC.Benchmark.Soak;

/// <summary>Bounded process telemetry and latency histograms; no per-request samples are retained.</summary>
internal sealed class SoakMetrics : IAsyncDisposable
{
    private const int MaximumGroups = 64;
    private const int HistogramBuckets = 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly ConcurrentDictionary<(string Traffic, string Phase), Counters[]> _groups = new();
    private readonly object _groupGate = new();
    private readonly object _phaseGate = new();
    private readonly Dictionary<string, long> _phaseTicks = new(StringComparer.Ordinal) { ["warmup"] = 0, ["overflow"] = 0 };
    private readonly object _outputGate = new();
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly CancellationTokenSource _samplingCancellation = new();
    private readonly StreamWriter _writer;
    private readonly SoakOptions _options;
    private readonly string _scenario;
    private readonly string _reportPath;
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly List<Checkpoint> _checkpoints = new();
    private readonly Queue<ResourceSample> _tail = new();
    private readonly Counters[] _overflow = CreateCounters();
    private Task? _sampling;
    private Task<string>? _completion;
    private bool _closed;
    private PhaseSnapshot _phase = new("warmup", 0, Stopwatch.GetTimestamp());
    private readonly long _clockTimestamp;
    private readonly DateTimeOffset _clockUtc;
    private long _unexpectedFailures;
    private long _dataMismatches;
    private long _invariantFailures;
    private long _sampleNumber;
    private double _lastSampleSeconds;
    private double _lastCpuSeconds;
    private long _lastAllocatedBytes;
    private const int MaximumFailureExamplesPerOutcome = 64;
    private const int MaximumFailureAggregatesPerOutcome = 256;
    private readonly List<object> _failureExamples = new();
    private readonly Dictionary<FailureSignature, FailureAggregate> _expectedFailureAggregates = new();
    private readonly Dictionary<FailureSignature, FailureAggregate> _unexpectedFailureAggregates = new();
    private int _expectedFailureExamples;
    private int _unexpectedFailureExamples;
    private long _suppressedExpectedFailureExamples;
    private long _suppressedUnexpectedFailureExamples;
    private long _overflowExpectedFailureAggregates;
    private long _overflowUnexpectedFailureAggregates;
    private const int MaximumShutdownExamples = 64;
    private readonly List<object> _shutdownExamples = new();
    private long _shutdownSucceeded, _shutdownCancelled, _shutdownFaulted, _shutdownPending;
    private long _suppressedShutdownExamples;
    private long _shutdownMinimumOperationId = long.MaxValue, _shutdownMaximumOperationId;
    private object? _clusterOperationAccounting;
    // Bounded long-tail samples: a slow request is written with its UTC start/end so it can be
    // correlated with external GC/thread-pool traces from the same run. Caps keep fault phases
    // (where slow requests are expected) from crowding out steady-state tail observations.
    private const long SlowRequestThresholdMicroseconds = 100_000;
    private const int MaximumSlowSamplesPerPhase = 48;
    private const int MaximumSlowSamples = 512;
    private readonly ConcurrentDictionary<string, int> _slowSamplesByPhase = new(StringComparer.Ordinal);
    private int _slowSamples;
    private long _suppressedSlowSamples;

    public SoakMetrics(string scenario, SoakOptions options)
    {
        _scenario = scenario;
        _options = options;
        var clockBefore = Stopwatch.GetTimestamp();
        _clockUtc = DateTimeOffset.UtcNow;
        var clockAfter = Stopwatch.GetTimestamp();
        _clockTimestamp = clockBefore + (clockAfter - clockBefore) / 2;
        if (options.SampleInterval <= TimeSpan.Zero || options.SampleInterval > TimeSpan.FromSeconds(10))
            throw new ArgumentOutOfRangeException(nameof(options), "SampleInterval must be positive and at most 10 seconds.");
        Directory.CreateDirectory(options.OutputDirectory);
        var prefix = Path.Combine(Path.GetFullPath(options.OutputDirectory), $"{scenario}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}");
        _reportPath = prefix + ".summary.json";
        _writer = new StreamWriter(prefix + ".samples.jsonl") { AutoFlush = true };
        _groups[("overflow", "overflow")] = _overflow;
        Write(new
        {
            type = "environment", scenario, utc = DateTimeOffset.UtcNow, build = BuildIdentity(),
            processId = Environment.ProcessId, runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription, architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processorCount = Environment.ProcessorCount, serverGc = GCSettings.IsServerGC,
            gcLatencyMode = GCSettings.LatencyMode.ToString(), options,
            clock = new { timestamp = _clockTimestamp, utc = _clockUtc, beforeTimestamp = clockBefore,
                afterTimestamp = clockAfter, stopwatchFrequency = Stopwatch.Frequency },
            histogram = "1024 fixed logarithmic microsecond buckets; percentile upper bounds, at most about 2.2% bucket width",
            groupLimit = MaximumGroups,
            payloadInterpretation = "sentBytes is application payload offered by callers, not confirmed wire bytes; receivedBytes is returned application payload. Both exclude framing, serialization overhead and retransmissions.",
            memoryInterpretation = "Managed bytes include uncollected objects during load. Working set/private bytes and GC heap reservation are not retained-object counts. Forced collections occur only at explicit quiescent checkpoints."
        });
        _lastSampleSeconds = ElapsedSeconds;
        _lastCpuSeconds = _process.TotalProcessorTime.TotalSeconds;
        _lastAllocatedBytes = GC.GetTotalAllocatedBytes(precise: false);
    }

    public string CurrentPhase
    {
        get => Volatile.Read(ref _phase).Name;
        set
        {
            ArgumentException.ThrowIfNullOrEmpty(value);
            lock (_phaseGate)
            {
                if (_phase.Name == value) return;
                var now = Stopwatch.GetTimestamp();
                _phaseTicks[_phase.Name] += now - _phase.StartedTimestamp;
                if (!_phaseTicks.ContainsKey(value))
                {
                    if (_phaseTicks.Count >= MaximumGroups) value = "overflow";
                    else _phaseTicks.Add(value, 0);
                }
                Volatile.Write(ref _phase, new(value, _phase.Generation + 1, now));
            }
        }
    }
    // Only phase changes allocate. A request captures a consistent phase/timestamp
    // without locking or mistaking a later occurrence of the same name for its start.
    internal sealed record PhaseSnapshot(string Name, long Generation, long StartedTimestamp);

    public PhaseSnapshot CapturePhase(out long timestamp)
    {
        while (true)
        {
            var phase = Volatile.Read(ref _phase);
            timestamp = Stopwatch.GetTimestamp();
            if (ReferenceEquals(phase, Volatile.Read(ref _phase))) return phase;
        }
    }
    public long UnexpectedFailureCount => Interlocked.Read(ref _unexpectedFailures);
    public long DataMismatchCount => Interlocked.Read(ref _dataMismatches);
    public long InvariantFailureCount => Interlocked.Read(ref _invariantFailures);
    public bool HasFailures => UnexpectedFailureCount != 0 || DataMismatchCount != 0 || InvariantFailureCount != 0;

    public void Record(string traffic, long startedTimestamp, SoakOutcome outcome,
        long sentBytes = 0, long receivedBytes = 0, bool timedOut = false)
        => Record(traffic, CurrentPhase, startedTimestamp, outcome, sentBytes, receivedBytes, timedOut);

    public void Record(string traffic, string phase, long startedTimestamp, SoakOutcome outcome,
        long sentBytes = 0, long receivedBytes = 0, bool timedOut = false)
    {
        var endPhase = CapturePhase(out var endedTimestamp);
        var cohort = phase != endPhase.Name || startedTimestamp < endPhase.StartedTimestamp ? "transition" : phase;
        RecordCompletion(traffic, cohort, new(startedTimestamp, endedTimestamp, phase, null,
            endPhase.Name, endPhase.Generation, null, null),
            outcome, sentBytes, receivedBytes, timedOut);
    }

    public void RecordClusterCompletion(string traffic, PhaseSnapshot startPhase, PhaseSnapshot endPhase,
        long startedTimestamp, long endedTimestamp, long operationId, SoakOutcome outcome,
        SoakFailurePolicy failures, long sentBytes = 0, long receivedBytes = 0)
    {
        var cohort = ReferenceEquals(startPhase, endPhase) ? startPhase.Name : "transition";
        RecordCompletion(traffic, cohort,
            new(startedTimestamp, endedTimestamp, startPhase.Name, startPhase.Generation,
                endPhase.Name, endPhase.Generation, operationId, failures),
            outcome, sentBytes, receivedBytes, false);
    }

    private readonly record struct Completion(long StartedTimestamp, long EndedTimestamp,
        string StartPhase, long? StartPhaseGeneration, string EndPhase, long? EndPhaseGeneration,
        long? OperationId, SoakFailurePolicy? Failures);

    private sealed record SlowMaximum(string Traffic, string Phase, Completion Completion,
        SoakOutcome Outcome, long ElapsedUs, bool TimedOut, SoakFaultWindow? Fault);

    private void RecordCompletion(string traffic, string phase, Completion completion, SoakOutcome outcome,
        long sentBytes, long receivedBytes, bool timedOut)
    {
        if (outcome is < SoakOutcome.Success or > SoakOutcome.DataMismatch) throw new ArgumentOutOfRangeException(nameof(outcome));
        if (!_groups.TryGetValue((traffic, phase), out var counters))
        {
            lock (_groupGate)
            {
                if (!_groups.TryGetValue((traffic, phase), out counters))
                {
                    counters = _groups.Count >= MaximumGroups ? _overflow : CreateCounters();
                    if (!ReferenceEquals(counters, _overflow)) _groups[(traffic, phase)] = counters;
                }
            }
        }
        var elapsedUs = Math.Max(0, (long)(Stopwatch.GetElapsedTime(completion.StartedTimestamp, completion.EndedTimestamp).TotalMilliseconds * 1000));
        counters[(int)outcome].Record(elapsedUs, sentBytes, receivedBytes, timedOut);
        if (outcome == SoakOutcome.UnexpectedFailure) Interlocked.Increment(ref _unexpectedFailures);
        if (outcome == SoakOutcome.DataMismatch) Interlocked.Increment(ref _dataMismatches);
        if (elapsedUs >= SlowRequestThresholdMicroseconds)
        {
            counters[(int)outcome].RecordSlowMaximum(traffic, phase, completion, outcome, elapsedUs, timedOut);
            RecordSlowSample(traffic, phase, outcome, elapsedUs, timedOut, completion);
        }
    }

    private void RecordSlowSample(string traffic, string phase, SoakOutcome outcome, long elapsedUs, bool timedOut,
        Completion completion)
    {
        var perPhase = _slowSamplesByPhase.AddOrUpdate(phase, 1, static (_, count) => count + 1);
        if (perPhase > MaximumSlowSamplesPerPhase || Interlocked.Increment(ref _slowSamples) > MaximumSlowSamples)
        {
            Interlocked.Increment(ref _suppressedSlowSamples);
            return;
        }

        WriteSlowRequest("slow-request", traffic, phase, outcome, elapsedUs, timedOut, completion,
            completion.Failures?.FindOverlappingFault(completion.StartedTimestamp, completion.EndedTimestamp));
    }

    private void WriteSlowRequest(string type, string traffic, string phase, SoakOutcome outcome,
        long elapsedUs, bool timedOut, Completion completion, SoakFaultWindow? fault)
    {
        var endUtc = _clockUtc + Stopwatch.GetElapsedTime(_clockTimestamp, completion.EndedTimestamp);
        Write(new
        {
            type, utc = endUtc,
            elapsedSeconds = Stopwatch.GetElapsedTime(_started, completion.EndedTimestamp).TotalSeconds, phase, traffic,
            outcome = outcome.ToString(), timedOut, elapsedMs = elapsedUs / 1000.0,
            startedUtc = _clockUtc + Stopwatch.GetElapsedTime(_clockTimestamp, completion.StartedTimestamp),
            completion.OperationId, completion.StartedTimestamp, completion.EndedTimestamp,
            stopwatchFrequency = Stopwatch.Frequency, completion.StartPhase,
            completion.EndPhase, completion.StartPhaseGeneration, completion.EndPhaseGeneration, fault,
            interpretation = "Captured request boundaries, before result validation/reporting for cluster RPC. UTC is mapped from the environment clock anchor. Transition includes any phase generation change, even a return to the same name. Fault overlap is correlation, not proof of causation.",
        });
    }

    public void Event(string name, string? detail = null)
        => Write(new { type = "event", utc = DateTimeOffset.UtcNow, elapsedSeconds = ElapsedSeconds, phase = CurrentPhase, name, detail });

    public void RecordShutdownTerminal(long operationId, string traffic, string startPhase,
        string stopPhase, string observedPhase, long startedTimestamp, long stopObservedTimestamp,
        long observedTimestamp, string state, bool? payloadMatches, Exception? exception,
        CancellationToken requestToken)
    {
        // Only the bounded global-stop path uses this group. It never changes the
        // ordinary RPC histograms or their success/failure latency denominators.
        lock (_outputGate)
        {
            switch (state)
            {
                case "succeeded": _shutdownSucceeded++; break;
                case "cancelled": _shutdownCancelled++; break;
                case "faulted": _shutdownFaulted++; break;
                case "pending": _shutdownPending++; break;
                default: throw new ArgumentOutOfRangeException(nameof(state));
            }
            _shutdownMinimumOperationId = Math.Min(_shutdownMinimumOperationId, operationId);
            _shutdownMaximumOperationId = Math.Max(_shutdownMaximumOperationId, operationId);
            if (_shutdownExamples.Count >= MaximumShutdownExamples)
            {
                _suppressedShutdownExamples++;
                return;
            }
            var example = new
            {
                operationId, traffic, startPhase, stopPhase, observedPhase,
                startedTimestamp, stopObservedTimestamp, observedTimestamp,
                stopwatchFrequency = Stopwatch.Frequency, state, payloadMatches,
                exceptionType = exception?.GetType().FullName,
                errorCode = exception is PulseRemoteException remote ? Limit(remote.ErrorCode) : null,
                socketErrorCode = exception is System.Net.Sockets.SocketException socket ? (int?)socket.SocketErrorCode : null,
                objectName = exception is ObjectDisposedException disposed ? Limit(disposed.ObjectName) : null,
                cancellation = exception is OperationCanceledException cancelled ? new
                {
                    exceptionTokenCanBeCanceled = cancelled.CancellationToken.CanBeCanceled,
                    exceptionTokenIsCancellationRequested = cancelled.CancellationToken.IsCancellationRequested,
                    requestTokenCanBeCanceled = requestToken.CanBeCanceled,
                    requestTokenIsCancellationRequested = requestToken.IsCancellationRequested,
                    exceptionTokenEqualsRequestToken = cancelled.CancellationToken == requestToken
                } : null
            };
            _shutdownExamples.Add(example);
            Write(new { type = "shutdown-terminal", example });
        }
    }

    public void RecordClusterOperationAccounting(long issued, long warmupOperations)
    {
        // Call only after workers drain; reuse existing counters instead of adding
        // another shared atomic operation to every successful RPC.
        var recordedOutcomes = _groups.Values.Sum(counters => counters.Sum(counter => Interlocked.Read(ref counter.Count)));
        lock (_outputGate)
        {
            var shutdownObserved = _shutdownSucceeded + _shutdownCancelled + _shutdownFaulted + _shutdownPending;
            var accounted = warmupOperations + recordedOutcomes + shutdownObserved;
            var valid = issued == accounted;
            _clusterOperationAccounting = new
            {
                issued, warmupOperations, recordedOutcomes, shutdownObserved, accounted,
                unaccounted = issued - accounted, valid,
                interpretation = "Recorded outcomes include recovery probes. Shutdown observations are separate; pending is not a completed terminal and fails the run. This equation accounts issued operations, not business-effect exactly-once semantics."
            };
            Write(new { type = "cluster-operation-accounting", accounting = _clusterOperationAccounting });
            if (!valid) InvariantFailure("Cluster issued operations do not equal warmup, recorded RPC outcomes and independent shutdown observations.");
        }
    }

    private object SnapshotShutdownTerminals()
    {
        var total = _shutdownSucceeded + _shutdownCancelled + _shutdownFaulted + _shutdownPending;
        return new
        {
            total, succeeded = _shutdownSucceeded, cancelled = _shutdownCancelled,
            faulted = _shutdownFaulted, pending = _shutdownPending,
            exampleLimit = MaximumShutdownExamples, suppressedExamples = _suppressedShutdownExamples,
            minimumOperationId = total == 0 ? (long?)null : _shutdownMinimumOperationId,
            maximumOperationId = total == 0 ? (long?)null : _shutdownMaximumOperationId,
            examples = _shutdownExamples,
            interpretation = "Underlying Task state observed after the global-stop caller wait; timestamps are observation times, not exact Task completion times. Faults, pending work and invalid successful payloads fail independently of ordinary business histograms. Examples retain no payload, exception object, message or stack."
        };
    }

    public void RecordFailure(string traffic, string startPhase, string endPhase,
        long startedTimestamp, long endedTimestamp, long operationId, Exception exception,
        SoakFailureDecision decision, long sentBytes = 0, CancellationToken requestToken = default)
    {
        // Failure reporting can follow asynchronous draining. Use the captured RPC
        // end, while leaving the existing success Record timing path unchanged.
        Counters[] counters;
        lock (_groupGate)
        {
            if (!_groups.TryGetValue((traffic, startPhase), out counters!))
            {
                counters = _groups.Count >= MaximumGroups ? _overflow : CreateCounters();
                if (!ReferenceEquals(counters, _overflow)) _groups[(traffic, startPhase)] = counters;
            }
        }
        var outcome = decision.Expected ? SoakOutcome.ExpectedFailure : SoakOutcome.UnexpectedFailure;
        var elapsedUs = Math.Max(0, (long)(Stopwatch.GetElapsedTime(startedTimestamp, endedTimestamp).TotalMilliseconds * 1000));
        counters[(int)outcome].Record(elapsedUs, sentBytes, 0, exception is TimeoutException or OperationCanceledException);
        if (elapsedUs >= SlowRequestThresholdMicroseconds)
            counters[(int)outcome].RecordSlowMaximum(traffic, startPhase,
                new(startedTimestamp, endedTimestamp, startPhase, null, endPhase, null, operationId, null),
                outcome, elapsedUs, exception is TimeoutException or OperationCanceledException, decision.Fault);
        if (!decision.Expected) Interlocked.Increment(ref _unexpectedFailures);
        lock (_outputGate)
        {
            var signature = CreateFailureSignature(traffic, startPhase, endPhase, exception, decision, requestToken);
            var aggregates = decision.Expected ? _expectedFailureAggregates : _unexpectedFailureAggregates;
            ref var count = ref (decision.Expected ? ref _expectedFailureExamples : ref _unexpectedFailureExamples);
            ref var suppressed = ref (decision.Expected ? ref _suppressedExpectedFailureExamples : ref _suppressedUnexpectedFailureExamples);
            if (aggregates.TryGetValue(signature, out var aggregate))
            {
                aggregate.Record(operationId, startedTimestamp, endedTimestamp, decision.Fault);
                suppressed++;
                return;
            }
            if (aggregates.Count >= MaximumFailureAggregatesPerOutcome)
            {
                if (decision.Expected) _overflowExpectedFailureAggregates++;
                else _overflowUnexpectedFailureAggregates++;
                suppressed++;
                return;
            }
            var saveExample = count < MaximumFailureExamplesPerOutcome;
            aggregate = new(signature, saveExample, operationId, startedTimestamp, endedTimestamp, decision.Fault);
            aggregates.Add(signature, aggregate);
            if (!saveExample)
            {
                suppressed++;
                return;
            }
            count++;
            // Only bounded unexpected examples need an origin stack; never add this
            // work to successful calls or retain the exception object itself.
            var stackTrace = decision.Expected ? null : exception.StackTrace;
            if (stackTrace is { Length: > 4096 }) stackTrace = stackTrace[..4096];
            var example = new
            {
                traffic, operationId, startPhase, endPhase, startedTimestamp, endedTimestamp,
                stopwatchFrequency = Stopwatch.Frequency,
                outcome = decision.Expected ? "ExpectedFailure" : "UnexpectedFailure",
                exceptionType = exception.GetType().FullName,
                errorCode = exception is PulseRemoteException remote ? Limit(remote.ErrorCode) : null,
                socketErrorCode = exception is System.Net.Sockets.SocketException socket ? (int?)socket.SocketErrorCode : null,
                objectName = exception is ObjectDisposedException disposed ? Limit(disposed.ObjectName) : null,
                // This snapshot is taken during reporting, which can follow draining.
                // Equality does not expose a linked token's parent relationship.
                cancellation = exception is OperationCanceledException cancelled ? new
                {
                    observedTimestamp = Stopwatch.GetTimestamp(),
                    exceptionTokenCanBeCanceled = cancelled.CancellationToken.CanBeCanceled,
                    exceptionTokenIsCancellationRequested = cancelled.CancellationToken.IsCancellationRequested,
                    requestTokenCanBeCanceled = requestToken.CanBeCanceled,
                    requestTokenIsCancellationRequested = requestToken.IsCancellationRequested,
                    exceptionTokenEqualsRequestToken = cancelled.CancellationToken == requestToken
                } : null,
                message = Limit(exception.Message), stackTrace, decision.Reason, decision.Fault, decision.ForwardFailure
            };
            _failureExamples.Add(example);
            Write(new { type = "failure-example", example });
        }
    }

    private static string? Limit(string? text) => text is { Length: > 512 } ? text[..512] : text;

    // IDs, times and messages identify occurrences, not failure kinds. Fixed chain
    // fields compare by value without serializing a key or retaining exceptions.
    private static FailureSignature CreateFailureSignature(string traffic, string startPhase, string endPhase,
        Exception exception, SoakFailureDecision decision, CancellationToken requestToken)
    {
        ForwardSignature? forward = null;
        if (decision.ForwardFailure is { } evidence)
        {
            var chain = evidence.ExceptionChain;
            SoakExceptionLayer? Layer(int index) => index < chain.Length
                ? new(Limit(chain[index].ExceptionType)!, chain[index].SocketErrorCode, Limit(chain[index].ObjectName)) : null;
            forward = new(Limit(evidence.ExceptionType)!, Limit(evidence.ErrorCode), evidence.SocketErrorCode,
                Limit(evidence.Kind)!, Layer(0), Layer(1), Layer(2), Layer(3),
                evidence.ExceptionChainTruncated || chain.Length > 4);
        }
        CancellationSignature? cancellation = exception is OperationCanceledException cancelled
            ? new(cancelled.CancellationToken.CanBeCanceled, cancelled.CancellationToken.IsCancellationRequested,
                requestToken.CanBeCanceled, requestToken.IsCancellationRequested, cancelled.CancellationToken == requestToken)
            : null;
        return new(decision.Expected ? "ExpectedFailure" : "UnexpectedFailure", Limit(traffic)!,
            Limit(startPhase)!, Limit(endPhase)!, decision.Fault?.Id, Limit(decision.Fault?.Name), Limit(decision.Reason)!,
            Limit(exception.GetType().FullName ?? exception.GetType().Name)!,
            exception is PulseRemoteException remote ? Limit(remote.ErrorCode) : null,
            exception is System.Net.Sockets.SocketException socket ? (int?)socket.SocketErrorCode : null,
            exception is ObjectDisposedException disposed ? Limit(disposed.ObjectName) : null, forward, cancellation);
    }

    private readonly record struct FailureSignature(string Outcome, string Traffic, string StartPhase, string EndPhase,
        int? FaultId, string? FaultName, string Reason, string ExceptionType, string? ErrorCode,
        int? SocketErrorCode, string? ObjectName, ForwardSignature? ForwardFailure, CancellationSignature? Cancellation);

    private readonly record struct ForwardSignature(string ExceptionType, string? ErrorCode, int? SocketErrorCode,
        string Kind, SoakExceptionLayer? Layer0, SoakExceptionLayer? Layer1, SoakExceptionLayer? Layer2,
        SoakExceptionLayer? Layer3, bool ExceptionChainTruncated);

    private readonly record struct CancellationSignature(bool ExceptionTokenCanBeCanceled,
        bool ExceptionTokenIsCancellationRequested, bool RequestTokenCanBeCanceled,
        bool RequestTokenIsCancellationRequested, bool ExceptionTokenEqualsRequestToken);

    private sealed class FailureAggregate
    {
        public FailureSignature Signature { get; }
        public bool ExampleSaved { get; }
        public long Count { get; private set; }
        public long FirstOperationId { get; }
        public long LastOperationId { get; private set; }
        public long FirstStartedTimestamp { get; private set; }
        public long LastEndedTimestamp { get; private set; }
        public SoakFaultWindow? Fault { get; private set; }

        public FailureAggregate(FailureSignature signature, bool exampleSaved, long operationId,
            long startedTimestamp, long endedTimestamp, SoakFaultWindow? fault)
        {
            Signature = signature;
            ExampleSaved = exampleSaved;
            FirstOperationId = operationId;
            FirstStartedTimestamp = startedTimestamp;
            Record(operationId, startedTimestamp, endedTimestamp, fault);
        }

        public void Record(long operationId, long startedTimestamp, long endedTimestamp, SoakFaultWindow? fault)
        {
            Count++;
            LastOperationId = operationId;
            FirstStartedTimestamp = Math.Min(FirstStartedTimestamp, startedTimestamp);
            LastEndedTimestamp = Math.Max(LastEndedTimestamp, endedTimestamp);
            if (fault is { } window)
                Fault = new(window.Id, Signature.FaultName!, window.StartedTimestamp,
                    Math.Min(Fault?.EndedTimestamp ?? long.MaxValue, window.EndedTimestamp));
        }
    }

    public void InvariantFailure(string message)
    {
        var count = Interlocked.Increment(ref _invariantFailures);
        // Preserve diagnostic examples without letting a broken invariant flood the report.
        if (count <= 32) Event("invariant-failure", message);
    }

    public void CaptureCheckpoint(string name, bool forceGc = false)
    {
        if (forceGc)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        lock (_outputGate)
        {
            var checkpoint = new Checkpoint(name, forceGc, CaptureResources());
            if (_checkpoints.Count < 16) _checkpoints.Add(checkpoint);
            Write(new { type = "checkpoint", checkpoint });
        }
    }

    public void StartSampling()
    {
        lock (_outputGate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _sampling ??= SampleAsync();
        }
    }

    private async Task SampleAsync()
    {
        try
        {
            while (!_samplingCancellation.IsCancellationRequested)
            {
                CaptureSample();
                await Task.Delay(_options.SampleInterval, _samplingCancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_samplingCancellation.IsCancellationRequested) { }
    }

    private void CaptureSample()
    {
        lock (_outputGate)
        {
            var resources = CaptureResources();
            if (CurrentPhase is "baseline" or "fault" or "recovery")
            {
                _tail.Enqueue(resources);
                while (_tail.Count > 12) _tail.Dequeue();
            }
            var duration = resources.ElapsedSeconds - _lastSampleSeconds;
            var cpuPercent = duration <= 0 ? 0 : 100 * (resources.CpuSeconds - _lastCpuSeconds) / duration / Environment.ProcessorCount;
            var allocatedBytesPerSecond = duration <= 0 ? 0 : (resources.TotalAllocatedBytes - _lastAllocatedBytes) / duration;
            _lastSampleSeconds = resources.ElapsedSeconds;
            _lastCpuSeconds = resources.CpuSeconds;
            _lastAllocatedBytes = resources.TotalAllocatedBytes;
            Write(new
            {
                type = "sample", number = ++_sampleNumber, phase = CurrentPhase,
                intervalSeconds = duration, cpuPercentOfMachine = cpuPercent, allocatedBytesPerSecond, resources,
                phaseDurationSeconds = PhaseDurations(), traffic = SnapshotTraffic(window: true),
                invariantFailures = InvariantFailureCount
            });
            Console.WriteLine($"[soak:{_scenario}] {resources.ElapsedSeconds:F0}s phase={CurrentPhase} managed={resources.ManagedBytes / 1048576d:F1}MiB private={resources.PrivateBytes / 1048576d:F1}MiB threads={resources.ThreadCount} unexpected={UnexpectedFailureCount} invariant={InvariantFailureCount}");
        }
    }

    public Task<string> CompleteAsync()
    {
        lock (_outputGate) return _completion ??= CompleteCoreAsync();
    }

    private async Task<string> CompleteCoreAsync()
    {
        await Task.Yield();
        _samplingCancellation.Cancel();
        if (_sampling is not null) await _sampling.ConfigureAwait(false);
        CaptureSample();
        lock (_outputGate)
        {
            var firstGcCheckpoint = _checkpoints.FirstOrDefault(checkpoint => checkpoint.ForcedGc);
            var maximumSlowSamples = 0;
            foreach (var counters in _groups.Values)
            {
                foreach (var counter in counters)
                {
                    if (counter.MaximumSlowRequest is not { } maximum) continue;
                    WriteSlowRequest("slow-request-maximum", maximum.Traffic, maximum.Phase,
                        maximum.Outcome, maximum.ElapsedUs, maximum.TimedOut, maximum.Completion, maximum.Fault);
                    maximumSlowSamples++;
                }
            }
            var report = new
            {
                scenario = _scenario, utc = DateTimeOffset.UtcNow, elapsedSeconds = ElapsedSeconds,
                options = _options, hasFailures = HasFailures, build = BuildIdentity(),
                unexpectedFailures = UnexpectedFailureCount, dataMismatches = DataMismatchCount,
                invariantFailures = InvariantFailureCount, traffic = SnapshotTraffic(window: false),
                shutdownTerminals = SnapshotShutdownTerminals(),
                clusterOperationAccounting = _clusterOperationAccounting,
                failureExamples = _failureExamples,
                failureExampleLimitPerOutcome = MaximumFailureExamplesPerOutcome,
                suppressedExpectedFailureExamples = _suppressedExpectedFailureExamples,
                suppressedUnexpectedFailureExamples = _suppressedUnexpectedFailureExamples,
                failureAggregates = _expectedFailureAggregates.Values.Concat(_unexpectedFailureAggregates.Values).ToArray(),
                failureAggregateLimitPerOutcome = MaximumFailureAggregatesPerOutcome,
                overflowExpectedFailureAggregates = _overflowExpectedFailureAggregates,
                overflowUnexpectedFailureAggregates = _overflowUnexpectedFailureAggregates,
                failureAggregationInterpretation = "For RecordFailure calls, per outcome: sum(aggregate.count) + overflow equals saved examples + suppressed. Failures reported through Record have histograms only. Overflow counts occurrences without an aggregate, not distinct signatures. Signatures exclude occurrence IDs, times and messages; signature strings are limited to 512 characters and forward chains to four layers. First/last operation IDs follow reporting order; timestamp bounds use minimum RPC start and maximum RPC end.",
                phaseDurationSeconds = PhaseDurations(),
                checkpoints = _checkpoints,
                quiescentComparisons = _checkpoints.Where(checkpoint => checkpoint.ForcedGc && !ReferenceEquals(checkpoint, firstGcCheckpoint))
                    .Select(checkpoint => new
                    {
                        baseline = firstGcCheckpoint!.Name, checkpoint = checkpoint.Name,
                        managedBytesDelta = checkpoint.Resources.ManagedBytes - firstGcCheckpoint.Resources.ManagedBytes,
                        privateBytesDelta = checkpoint.Resources.PrivateBytes - firstGcCheckpoint.Resources.PrivateBytes,
                        handlesDelta = checkpoint.Resources.HandleCount - firstGcCheckpoint.Resources.HandleCount,
                        threadsDelta = checkpoint.Resources.ThreadCount - firstGcCheckpoint.Resources.ThreadCount,
                        queueRegistrationsDelta = checkpoint.Resources.QueueRegistrations - firstGcCheckpoint.Resources.QueueRegistrations,
                        histogramStorageBytesDelta = checkpoint.Resources.HistogramStorageBytes - firstGcCheckpoint.Resources.HistogramStorageBytes
                    }).ToArray(),
                tailLowPoints = GetTailLowPoints(),
                slowRequestSamples = new
                {
                    thresholdMs = SlowRequestThresholdMicroseconds / 1000.0,
                    written = Math.Min(Volatile.Read(ref _slowSamples), MaximumSlowSamples),
                    suppressed = Interlocked.Read(ref _suppressedSlowSamples),
                    perPhaseLimit = MaximumSlowSamplesPerPhase,
                },
                slowRequestMaximums = new
                {
                    written = maximumSlowSamples, limit = MaximumGroups * 4,
                    interpretation = "One maximum slow completion per existing traffic/phase/outcome counter, independent of immediate sample budgets; overflow traffic shares the existing overflow counters. Equal maxima retain one winner. Emitted at completion as slow-request-maximum, with the original request boundaries and fault snapshot; this is not a complete tail trace."
                },
                interpretation = "Deltas compare explicitly named lifecycle checkpoints; warm topology and disposed topology are different baselines. Tail low points are observations, not a leak verdict. Histograms and metric groups are bounded; per-window counters may straddle a sampling boundary under concurrent writes. Record and RecordClusterCompletion retain outcomes spanning phase boundaries in transition, including a return to the same phase name. Cluster RecordFailure retains start-phase classification with separate fault-overlap evidence."
            };
            File.WriteAllText(_reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonOptions) { WriteIndented = true }));
            Write(new { type = "complete", reportPath = _reportPath, hasFailures = HasFailures });
            _closed = true;
            _writer.Dispose();
            return _reportPath;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CompleteAsync().ConfigureAwait(false);
        _samplingCancellation.Dispose();
        _process.Dispose();
    }

    private double ElapsedSeconds => Stopwatch.GetElapsedTime(_started).TotalSeconds;

    private Dictionary<string, double> PhaseDurations()
    {
        lock (_phaseGate)
        {
            var durations = _phaseTicks.ToDictionary(pair => pair.Key, pair => (double)pair.Value / Stopwatch.Frequency, StringComparer.Ordinal);
            durations[_phase.Name] += (double)(Stopwatch.GetTimestamp() - _phase.StartedTimestamp) / Stopwatch.Frequency;
            return durations;
        }
    }

    private static object[] BuildIdentity()
        => new[] { typeof(SoakMetrics).Assembly, typeof(PulseRPC.Server.Clustering.ActorLeaseHeartbeat).Assembly }
            .Select(assembly => (object)new
            {
                name = assembly.GetName().Name,
                version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
                moduleId = assembly.ManifestModule.ModuleVersionId
            }).ToArray();

    private object[] SnapshotTraffic(bool window)
        => _groups.OrderBy(entry => entry.Key.Traffic, StringComparer.Ordinal).ThenBy(entry => entry.Key.Phase, StringComparer.Ordinal)
            .Where(entry => entry.Value.Any(counter => Interlocked.Read(ref counter.Count) > 0))
            .Select(entry => (object)new
            {
                traffic = entry.Key.Traffic, phase = entry.Key.Phase,
                outcomes = entry.Value.Select((counter, index) => counter.Snapshot((SoakOutcome)index, window)).ToArray()
            }).ToArray();

    private ResourceSample CaptureResources()
    {
        _process.Refresh();
        var gc = GC.GetGCMemoryInfo();
        ThreadPool.GetAvailableThreads(out var availableWorker, out var availableIo);
        var queues = RuntimeQueueMetrics.GetSnapshots();
        return new ResourceSample
        {
            Utc = DateTimeOffset.UtcNow, ElapsedSeconds = ElapsedSeconds,
            WorkingSetBytes = _process.WorkingSet64, PrivateBytes = _process.PrivateMemorySize64,
            ManagedBytes = GC.GetTotalMemory(forceFullCollection: false), LastGcHeapBytes = gc.HeapSizeBytes,
            GcCommittedBytes = gc.TotalCommittedBytes, GcFragmentedBytes = gc.FragmentedBytes,
            TotalAllocatedBytes = GC.GetTotalAllocatedBytes(precise: false), GcPausePercent = gc.PauseTimePercentage,
            TotalGcPauseSeconds = GC.GetTotalPauseDuration().TotalSeconds,
            Gen0Collections = GC.CollectionCount(0), Gen1Collections = GC.CollectionCount(1), Gen2Collections = GC.CollectionCount(2),
            ThreadCount = _process.Threads.Count, HandleCount = _process.HandleCount, CpuSeconds = _process.TotalProcessorTime.TotalSeconds,
            ThreadPoolThreads = ThreadPool.ThreadCount, PendingThreadPoolWork = ThreadPool.PendingWorkItemCount,
            CompletedThreadPoolWork = ThreadPool.CompletedWorkItemCount,
            AvailableWorkerThreads = availableWorker, AvailableIoThreads = availableIo,
            QueueRegistrations = queues.Count,
            MetricGroups = _groups.Count, HistogramStorageBytes = (long)_groups.Count * 4 * 2 * HistogramBuckets * sizeof(long),
            Queues = queues.GroupBy(queue => queue.QueueName).OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => (object)new
            {
                name = group.Key, instances = group.Count(), depth = group.Sum(queue => (long)queue.Depth),
                capacity = group.Sum(queue => (long)queue.Capacity), highWatermark = group.Sum(queue => (long)queue.HighWatermark),
                maxSaturation = group.Max(queue => queue.Saturation), rejected = group.Sum(queue => queue.RejectedEnqueues),
                enqueueWaitCount = group.Sum(queue => queue.EnqueueWaitCount),
                enqueueWaitMilliseconds = group.Sum(queue => queue.EnqueueWaitDuration.TotalMilliseconds)
            }).ToArray()
        };
    }

    private object? GetTailLowPoints()
    {
        var samples = _tail.ToArray();
        if (samples.Length < 4) return null;
        var first = samples.Take(samples.Length / 2).ToArray();
        var second = samples.Skip(samples.Length / 2).ToArray();
        return new
        {
            sampleCount = samples.Length, startSeconds = samples[0].ElapsedSeconds, endSeconds = samples[^1].ElapsedSeconds,
            firstHalfMinimumManagedBytes = first.Min(sample => sample.ManagedBytes),
            secondHalfMinimumManagedBytes = second.Min(sample => sample.ManagedBytes),
            firstHalfMinimumPrivateBytes = first.Min(sample => sample.PrivateBytes),
            secondHalfMinimumPrivateBytes = second.Min(sample => sample.PrivateBytes)
        };
    }

    private void Write(object value)
    {
        lock (_outputGate)
        {
            if (!_closed) _writer.WriteLine(JsonSerializer.Serialize(value, JsonOptions));
        }
    }

    private static Counters[] CreateCounters() => [new(), new(), new(), new()];

    private sealed class Counters
    {
        private readonly long[] _histogram = new long[HistogramBuckets];
        private readonly long[] _windowHistogram = new long[HistogramBuckets];
        public long Count;
        private long _sentBytes, _receivedBytes, _timeouts, _maxUs;
        private long _windowSentBytes, _windowReceivedBytes, _windowTimeouts, _windowMaxUs;
        private SlowMaximum? _slowMaximum;

        public SlowMaximum? MaximumSlowRequest => Volatile.Read(ref _slowMaximum);

        public void RecordSlowMaximum(string traffic, string phase, Completion completion, SoakOutcome outcome,
            long elapsedUs, bool timedOut, SoakFaultWindow? fault = null)
        {
            if (MaximumSlowRequest is { } previous && previous.ElapsedUs >= elapsedUs) return;
            // Only a new slow maximum locks/allocates. Publish all boundaries together;
            // a delayed smaller contender must never overwrite the winning request.
            lock (this)
            {
                if (_slowMaximum is { } current && current.ElapsedUs >= elapsedUs) return;
                fault ??= completion.Failures?.FindOverlappingFault(completion.StartedTimestamp, completion.EndedTimestamp);
                if (fault is { } window && (window.EndedTimestamp <= window.StartedTimestamp ||
                    completion.EndedTimestamp <= window.StartedTimestamp || completion.StartedTimestamp >= window.EndedTimestamp))
                    fault = null;
                Volatile.Write(ref _slowMaximum, new(traffic, phase, completion with { Failures = null },
                    outcome, elapsedUs, timedOut, fault));
            }
        }

        public void Record(long elapsedUs, long sentBytes, long receivedBytes, bool timedOut)
        {
            var bucket = Math.Clamp((int)Math.Ceiling(Math.Log2(elapsedUs + 1d) * 32), 0, HistogramBuckets - 1);
            Interlocked.Increment(ref _histogram[bucket]);
            Interlocked.Increment(ref _windowHistogram[bucket]);
            Interlocked.Add(ref _sentBytes, sentBytes);
            Interlocked.Add(ref _receivedBytes, receivedBytes);
            Interlocked.Add(ref _windowSentBytes, sentBytes);
            Interlocked.Add(ref _windowReceivedBytes, receivedBytes);
            if (timedOut) { Interlocked.Increment(ref _timeouts); Interlocked.Increment(ref _windowTimeouts); }
            SetMaximum(ref _maxUs, elapsedUs);
            SetMaximum(ref _windowMaxUs, elapsedUs);
            Interlocked.Increment(ref Count);
        }

        public object Snapshot(SoakOutcome outcome, bool window)
        {
            var buckets = new long[HistogramBuckets];
            for (var i = 0; i < buckets.Length; i++)
                buckets[i] = window ? Interlocked.Exchange(ref _windowHistogram[i], 0) : Interlocked.Read(ref _histogram[i]);
            var count = buckets.Sum();
            return new
            {
                outcome = outcome.ToString(), count, cumulativeCount = Interlocked.Read(ref Count),
                sentBytes = window ? Interlocked.Exchange(ref _windowSentBytes, 0) : Interlocked.Read(ref _sentBytes),
                receivedBytes = window ? Interlocked.Exchange(ref _windowReceivedBytes, 0) : Interlocked.Read(ref _receivedBytes),
                timeouts = window ? Interlocked.Exchange(ref _windowTimeouts, 0) : Interlocked.Read(ref _timeouts),
                p50Milliseconds = Percentile(buckets, count, 0.50), p95Milliseconds = Percentile(buckets, count, 0.95),
                p99Milliseconds = Percentile(buckets, count, 0.99),
                p999Milliseconds = Percentile(buckets, count, 0.999),
                maxMilliseconds = (window ? Interlocked.Exchange(ref _windowMaxUs, 0) : Interlocked.Read(ref _maxUs)) / 1000d
            };
        }

        private static double? Percentile(long[] buckets, long count, double percentile)
        {
            if (count == 0) return null;
            var target = (long)Math.Ceiling(count * percentile);
            long cumulative = 0;
            for (var i = 0; i < buckets.Length; i++)
            {
                cumulative += buckets[i];
                if (cumulative >= target) return (Math.Pow(2, i / 32d) - 1) / 1000;
            }
            return null;
        }

        private static void SetMaximum(ref long target, long value)
        {
            var current = Interlocked.Read(ref target);
            while (value > current)
            {
                var observed = Interlocked.CompareExchange(ref target, value, current);
                if (observed == current) return;
                current = observed;
            }
        }
    }

    private sealed record Checkpoint(string Name, bool ForcedGc, ResourceSample Resources);

    private sealed class ResourceSample
    {
        public DateTimeOffset Utc { get; init; }
        public double ElapsedSeconds { get; init; }
        public long WorkingSetBytes { get; init; }
        public long PrivateBytes { get; init; }
        public long ManagedBytes { get; init; }
        public long LastGcHeapBytes { get; init; }
        public long GcCommittedBytes { get; init; }
        public long GcFragmentedBytes { get; init; }
        public long TotalAllocatedBytes { get; init; }
        public double GcPausePercent { get; init; }
        public double TotalGcPauseSeconds { get; init; }
        public int Gen0Collections { get; init; }
        public int Gen1Collections { get; init; }
        public int Gen2Collections { get; init; }
        public int ThreadCount { get; init; }
        public int HandleCount { get; init; }
        public double CpuSeconds { get; init; }
        public int ThreadPoolThreads { get; init; }
        public long PendingThreadPoolWork { get; init; }
        public long CompletedThreadPoolWork { get; init; }
        public int AvailableWorkerThreads { get; init; }
        public int AvailableIoThreads { get; init; }
        public int QueueRegistrations { get; init; }
        public int MetricGroups { get; init; }
        public long HistogramStorageBytes { get; init; }
        public object[] Queues { get; init; } = [];
    }
}
