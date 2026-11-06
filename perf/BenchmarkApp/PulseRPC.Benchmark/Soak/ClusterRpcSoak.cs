using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using PulseRPC.Benchmark.Clustering;
using PulseRPC.Clustering;

namespace PulseRPC.Benchmark.Soak;

/// <summary>Concurrent authenticated TCP RPC against three independent in-process servers.</summary>
internal static class ClusterRpcSoak
{
    public static async Task RunAsync(SoakOptions options, SoakMetrics metrics, CancellationToken cancellationToken)
    {
        ClusterTcpFaultProxy? proxy = null;
        ThreeNodeTcpTopology? topology = null;
        var audit = new ExecutionAudit(metrics);
        var payloadTail = new string('x', Math.Max(0, options.PayloadBytes - 17));
        long nextOperation = 0;
        long warmupOperations = 0;
        var failures = new SoakFailurePolicy();
        var nodeStopped = false;
        var unfinished = new List<Task>();
        string Payload(out long operationId)
        {
            operationId = Interlocked.Increment(ref nextOperation);
            return operationId.ToString("D16", CultureInfo.InvariantCulture) + ":" + payloadTail;
        }

        try
        {
            topology = await ThreeNodeTcpTopology.StartAsync(new ThreeNodeTcpTopologyOptions
            {
                ConnectTimeout = options.RequestTimeout,
                RequestTimeout = options.RequestTimeout,
                CallTimeout = options.RequestTimeout,
                LeaseDuration = TimeSpan.FromSeconds(2),
                RecoveryTtl = TimeSpan.FromMilliseconds(300),
                MinimumLogLevel = LogLevel.Critical,
                UseProductionDispatcher = true,
                MaxConcurrentMessagesPerConnection = 32,
                OnBusinessExecution = audit.Record,
                OnTerminalForwardFailure = failures.RecordForwardFailure,
                AdvertisePort = (node, port) => node == ThreeNodeTcpTopology.NodeC
                    ? (proxy = new ClusterTcpFaultProxy(port)).Port : port,
            }, cancellationToken).ConfigureAwait(false);

            for (var warmup = 0; warmup < 16; warmup++)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(options.RequestTimeout);
                await topology.InvokeHealthyAsync(Payload(out _), timeout.Token).ConfigureAwait(false);
                await topology.InvokeAsync(Payload(out _), timeout.Token).ConfigureAwait(false);
            }
            warmupOperations = nextOperation;
            metrics.Event("topology", "3 in-process PulseServers; production MessageEngine/dispatcher/response queues, UseGameNodeProfile (32/shard, bounded queues/bytes) with explicit benchmark connection concurrency 32 (profile default 16); authenticated TCP links; shared in-memory CAS lease; local Gateway A ingress; custom stateless business probes validate claims and operation IDs, not generated Actor mailboxes; C alone passes through bounded TCP proxy.");
            metrics.CaptureCheckpoint("baseline", forceGc: true);
            metrics.CurrentPhase = "baseline";
            metrics.StartSampling();
            using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            run.CancelAfter(options.Duration);

            async Task<bool> InvokeAsync(bool healthy, string traffic, CancellationToken token)
            {
                var startPhase = metrics.CapturePhase(out var started);
                var phase = startPhase.Name;
                var payload = Payload(out var operationId);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
                request.CancelAfter(options.RequestTimeout);
                var operation = healthy
                    ? topology.InvokeHealthyAsync(payload, request.Token).AsTask()
                    : topology.InvokeAsync(payload, request.Token).AsTask();
                try
                {
                    // This guard observes a broken caller deadline without allowing a
                    // stuck request to silently reduce the configured concurrency.
                    var response = await operation.WaitAsync(options.RequestTimeout + TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                    var endPhase = metrics.CapturePhase(out var ended);
                    if (!ResponseMatches(response, payload, healthy))
                    {
                        metrics.RecordClusterCompletion(traffic, startPhase, endPhase, started, ended, operationId,
                            SoakOutcome.DataMismatch, failures, payload.Length, response.Length);
                        metrics.InvariantFailure("Cluster response payload or execution route did not match the unique operation.");
                        return false;
                    }
                    metrics.RecordClusterCompletion(traffic, startPhase, endPhase, started, ended, operationId,
                        SoakOutcome.Success, failures, payload.Length, response.Length);
                    return true;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    await ObserveShutdownCompletionAsync(operation, payload, healthy, traffic, phase,
                        started, request.Token, metrics, unfinished,
                        options.RequestTimeout + TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                    return false;
                }
                catch (Exception exception)
                {
                    var ended = Stopwatch.GetTimestamp();
                    var endPhase = metrics.CurrentPhase;
                    if (!operation.IsCompleted)
                    {
                        metrics.InvariantFailure("Cluster Ask remained pending beyond its caller deadline and watchdog.");
                        // Keep the one underlying operation observed. Do not generate
                        // unlimited replacement calls if cancellation is broken.
                        await ObserveCompletionAsync(operation, metrics, unfinished,
                            options.RequestTimeout + TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                        run.Cancel();
                    }
                    var decision = failures.Classify(exception, healthy, phase, operationId, started, ended, request.Token);
                    metrics.RecordFailure(traffic, phase, endPhase, started, ended,
                        operationId, exception, decision, payload.Length, request.Token);
                    return false;
                }
            }

            async Task WorkerAsync(int index)
            {
                var healthy = index % 3 == 0;
                while (!run.IsCancellationRequested)
                {
                    var succeeded = await InvokeAsync(healthy, healthy ? "healthy" : "fault-target", run.Token).ConfigureAwait(false);
                    // Do not turn a disconnected target into an unbounded tight retry
                    // storm. Every attempt still has a new business operation ID.
                    if (!succeeded && !healthy && !run.IsCancellationRequested)
                        await Task.Delay(1, CancellationToken.None).ConfigureAwait(false);
                }
            }

            // Ten 60-second cycles for the requested 600-second run. Short smoke runs
            // compress phases enough to exercise all four fault types at least once.
            var phaseLength = TimeSpan.FromSeconds(Math.Min(20, Math.Max(1, options.Duration.TotalSeconds / 12)));
            var workers = Enumerable.Range(0, Math.Max(2, options.Concurrency))
                .Select(index => Task.Run(() => WorkerAsync(index), CancellationToken.None)).ToArray();
            try
            {
                for (var cycle = 0; !run.IsCancellationRequested; cycle++)
                {
                    metrics.CurrentPhase = "baseline";
                    await Task.Delay(phaseLength, run.Token).ConfigureAwait(false);
                    var fault = cycle % 4;
                    var name = new[] { "node-stop", "connection-reset", "slow-connection", "blackhole" }[fault];
                    metrics.CurrentPhase = "fault";
                    metrics.Event("fault-start", name);
                    var faultStarted = Stopwatch.GetTimestamp();
                    failures.BeginFault(cycle + 1, name, faultStarted,
                        faultStarted + (long)(phaseLength.TotalSeconds * 2 * Stopwatch.Frequency));
                    switch (fault)
                    {
                        case 0:
                            nodeStopped = true;
                            await topology.StopNodeCAsync(run.Token).WaitAsync(TimeSpan.FromSeconds(10), run.Token).ConfigureAwait(false);
                            break;
                        case 1: proxy!.DisconnectAll(); break;
                        case 2: proxy!.SetDelay(TimeSpan.FromMilliseconds(25)); break;
                        case 3: proxy!.SetBlackhole(true); break;
                    }
                    while (Stopwatch.GetElapsedTime(faultStarted) < phaseLength)
                    {
                        var remaining = phaseLength - Stopwatch.GetElapsedTime(faultStarted);
                        if (remaining <= TimeSpan.Zero) break;
                        await Task.Delay(remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), run.Token).ConfigureAwait(false);
                        if (fault == 1) proxy!.DisconnectAll();
                    }

                    metrics.CurrentPhase = "recovery";
                    var recoveryStarted = Stopwatch.GetTimestamp();
                    // Discard bytes held by the proxy at fault removal; cancellation
                    // must not be followed by a stale backlog burst into the new owner.
                    proxy!.DisconnectAll();
                    proxy.SetDelay(TimeSpan.Zero);
                    proxy.SetBlackhole(false);
                    if (nodeStopped)
                    {
                        await topology.RestartNodeCAsync(run.Token).WaitAsync(TimeSpan.FromSeconds(10), run.Token).ConfigureAwait(false);
                        nodeStopped = false;
                    }
                    var recovered = false;
                    ActorPlacement? previousSuccessfulLease = null;
                    while (!run.IsCancellationRequested && Stopwatch.GetElapsedTime(recoveryStarted) < phaseLength)
                    {
                        if (await InvokeAsync(false, "recovery-probe", run.Token).ConfigureAwait(false))
                        {
                            var lease = await topology.GetLeaseStore(ThreeNodeTcpTopology.NodeC)
                                .ResolveAsync(ThreeNodeTcpTopology.TerminalHub, "terminal", run.Token).ConfigureAwait(false);
                            // A first reply can use a lease issued while C was offline,
                            // just before it expires. Require observed owner renewal
                            // between successful probes before ending fault attribution.
                            if (IsRecoveryConfirmed(previousSuccessfulLease, lease))
                            {
                                recovered = true;
                                failures.EndFault(Stopwatch.GetTimestamp());
                                metrics.Event("recovery", $"{name}; milliseconds={Stopwatch.GetElapsedTime(recoveryStarted).TotalMilliseconds:F1}; proxyConnections={proxy.ActiveConnections}; leaseRenewalConfirmed=true");
                                break;
                            }
                            previousSuccessfulLease = lease;
                        }
                        else previousSuccessfulLease = null;
                        await Task.Delay(50, run.Token).ConfigureAwait(false);
                    }
                    if (!recovered && !run.IsCancellationRequested)
                        metrics.InvariantFailure($"Node C did not recover within the {phaseLength.TotalSeconds:F1}s recovery phase after {name}.");
                    var recoveryRemaining = phaseLength - Stopwatch.GetElapsedTime(recoveryStarted);
                    if (recoveryRemaining > TimeSpan.Zero) await Task.Delay(recoveryRemaining, run.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested) { }
            finally
            {
                await StopWorkersAsync(run, workers, proxy!, options.RequestTimeout + TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            metrics.CurrentPhase = "drained";
            if (unfinished.All(task => task.IsCompleted)) metrics.CaptureCheckpoint("drained", forceGc: true);
            metrics.RecordClusterOperationAccounting(nextOperation, warmupOperations);
            metrics.Event("cluster-audit", $"issued={nextOperation}; healthyEffects={audit.Healthy}; terminalEffects={audit.Terminal}; duplicates={audit.Duplicates}; proxyAccepted={proxy!.AcceptedConnections}; proxyBytes={proxy.ForwardedBytes}; boundedAuditSlots=1048576");
            metrics.Event("cluster-failure-diagnostics", $"forwardEvidenceCapacity={SoakFailurePolicy.EvidenceCapacity}; overwrittenOrLate={failures.OverwrittenEvidence}; expected failures require known types and fault-window overlap, not proven causation");
        }
        finally
        {
            metrics.CurrentPhase = "cleanup";
            if (proxy is not null) { proxy.DisconnectAll(); proxy.SetBlackhole(false); }
            if (topology is not null) await topology.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            if (proxy is not null) await proxy.DisposeAsync().ConfigureAwait(false);
            if (unfinished.Count > 0)
            {
                try { await Task.WhenAll(unfinished).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch { }
            }
            if (unfinished.All(task => task.IsCompleted)) metrics.CaptureCheckpoint("cleanup", forceGc: true);
            else metrics.InvariantFailure("Cluster resources still have unfinished calls after cleanup.");
        }
    }

    internal static bool IsRecoveryConfirmed(ActorPlacement? previousSuccessfulLease, ActorPlacement? currentLease)
        => previousSuccessfulLease is { IsMigrating: false } previous &&
           currentLease is { IsMigrating: false } current &&
           current.NodeId == ThreeNodeTcpTopology.NodeC && previous.NodeId == current.NodeId &&
           previous.LeaseId == current.LeaseId && current.IsValidAt(DateTime.UtcNow) &&
           current.ExpiresAtUtcTicks > previous.ExpiresAtUtcTicks;

    internal static bool ResponseMatches(string? response, string payload, bool healthy)
    {
        var suffix = healthy ? "|node-a>node-b" : "|node-a>node-b>node-c";
        return response is not null && response.Length == payload.Length + suffix.Length &&
            response.AsSpan(0, payload.Length).SequenceEqual(payload) &&
            response.AsSpan(payload.Length).SequenceEqual(suffix);
    }

    internal static async Task ObserveShutdownCompletionAsync(
        Task<string> operation, string payload, bool healthy, string traffic, string startPhase,
        long startedTimestamp, CancellationToken requestToken, SoakMetrics metrics,
        List<Task> unfinished, TimeSpan timeout)
    {
        var stopObservedTimestamp = Stopwatch.GetTimestamp();
        var stopPhase = metrics.CurrentPhase;
        try { await operation.WaitAsync(timeout).ConfigureAwait(false); }
        catch { }

        // The cancelled caller wait is not the underlying task's terminal state.
        // Re-observe a completed task even if completion raced the bounded wait.
        string state;
        bool? payloadMatches = null;
        Exception? failure = null;
        if (!operation.IsCompleted)
        {
            state = "pending";
            lock (unfinished) unfinished.Add(operation);
        }
        else
        {
            try
            {
                var response = await operation.ConfigureAwait(false);
                state = "succeeded";
                payloadMatches = ResponseMatches(response, payload, healthy);
            }
            catch (Exception exception)
            {
                state = operation.IsCanceled ? "cancelled" : "faulted";
                failure = exception;
            }
        }

        var observedTimestamp = Stopwatch.GetTimestamp();
        var operationId = long.Parse(payload.AsSpan(0, 16), CultureInfo.InvariantCulture);
        metrics.RecordShutdownTerminal(operationId, traffic, startPhase, stopPhase, metrics.CurrentPhase,
            startedTimestamp, stopObservedTimestamp, observedTimestamp, state, payloadMatches, failure, requestToken);
        if (state == "pending")
            metrics.InvariantFailure("A cancelled underlying cluster Ask did not drain; quiescent checkpoints are withheld until it completes.");
        else if (state == "faulted")
            metrics.InvariantFailure("An underlying cluster Ask faulted during global shutdown; see its independent shutdown terminal record.");
        else if (payloadMatches == false)
            metrics.InvariantFailure("A cluster reply observed during global shutdown did not match its unique operation or route.");
    }

    private static async Task ObserveCompletionAsync(
        Task operation, SoakMetrics metrics, List<Task> unfinished, TimeSpan timeout)
    {
        try { await operation.WaitAsync(timeout).ConfigureAwait(false); }
        catch { }
        if (!operation.IsCompleted)
        {
            lock (unfinished) unfinished.Add(operation);
            metrics.InvariantFailure("A cancelled underlying cluster Ask did not drain; quiescent checkpoints are withheld until it completes.");
        }
    }

    internal static async Task StopWorkersAsync(
        CancellationTokenSource run, Task[] workers, ClusterTcpFaultProxy proxy, TimeSpan timeout)
    {
        try
        {
            await run.CancelAsync().ConfigureAwait(false);
            // CancelAfter may still be notifying callbacks when CancelAsync returns.
            // Join the workers before teardown can turn cancellation into a network failure.
            await Task.WhenAll(workers).WaitAsync(timeout, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            proxy.DisconnectAll();
            proxy.SetDelay(TimeSpan.Zero);
            proxy.SetBlackhole(false);
        }
    }

    private sealed class ExecutionAudit(SoakMetrics metrics)
    {
        private readonly long[] _seen = new long[1 << 20];
        private long _healthy;
        private long _terminal;
        private long _duplicates;
        public long Healthy => Interlocked.Read(ref _healthy);
        public long Terminal => Interlocked.Read(ref _terminal);
        public long Duplicates => Interlocked.Read(ref _duplicates);

        public void Record(string traffic, string payload)
        {
            var separator = payload.IndexOf(':');
            if (separator < 0 || !long.TryParse(payload.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            { metrics.InvariantFailure("Terminal business handler received a malformed operation ID."); return; }
            ref var slot = ref _seen[id & (_seen.Length - 1)];
            while (true)
            {
                var previous = Volatile.Read(ref slot);
                if (previous >= id)
                {
                    if (Interlocked.Increment(ref _duplicates) == 1)
                        metrics.InvariantFailure(previous == id ? "Duplicate cluster business effect for the same operation ID." : "Cluster effect arrived more than one million operations late.");
                    return;
                }
                if (Interlocked.CompareExchange(ref slot, id, previous) == previous) break;
            }
            if (traffic == "healthy") Interlocked.Increment(ref _healthy);
            else Interlocked.Increment(ref _terminal);
        }
    }
}
