using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Benchmark.Soak.Generated;
using PulseRPC.Client;
using PulseRPC.Client.Configuration;
using PulseRPC.Server.Extensions;
using PulseRPC.Shared;

namespace PulseRPC.Benchmark.Soak;

internal static class ClientRpcSoak
{
    public static async Task RunAsync(SoakOptions options, SoakMetrics metrics, CancellationToken cancellationToken)
    {
        if (options.PayloadBytes is < 8 or > 65536)
            throw new ArgumentOutOfRangeException(nameof(options.PayloadBytes), "Client soak payload must be 8..65536 bytes.");
        if (options.ResponseBytes != 0 && (options.ResponseBytes is < ClientSoakHub.CommandBytes or > ClientSoakHub.MaximumResponseBytes))
            throw new ArgumentOutOfRangeException(nameof(options.ResponseBytes), "Response size must be 0 (Echo) or 64..65536 bytes.");
        var tcpPort = ReservePort(SocketType.Stream, ProtocolType.Tcp);
        var kcpPort = ReservePort(SocketType.Dgram, ProtocolType.Udp);
        var builder = Host.CreateApplicationBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.Services.AddPulseServer(server =>
        {
            server.AddTcp("soak-tcp", tcpPort, configure: transport =>
            {
                transport.SendTimeout = options.RequestTimeout;
                transport.SendQueueCapacity = 128;
                transport.SendBufferSize = 8192;
            });
            server.AddKcp("soak-kcp", kcpPort);
            // A slow write must not monopolize the shard shared by ordinary connections.
            server.MessageWorkerShardCount = 4;
            server.MaxConcurrentMessagesPerShard = 8;
            server.MaxConcurrentMessagesPerConnection = 1;
            server.MaxQueuedMessagesPerConnection = 128;
            server.MaxPendingMessageBytesPerConnection = 12 * 1024 * 1024;
            server.MaxPendingMessageBytesPerShard = 24 * 1024 * 1024;
        });
        builder.Services.AddSingleton<IClientSoakHub, ClientSoakHub>();
        builder.Services.AddClientSoakReceiverHubContext();
        var host = builder.Build();
        var clock = new PhaseClock(options.Duration);
        var connections = new List<ConnectionLoad>();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? phaseTask = null;
        try
        {
            await host.StartAsync(cancellationToken);
            for (var index = 0; index < options.Connections; index++)
            {
                connections.Add(new ConnectionLoad("tcp.normal", index, TransportType.TCP, tcpPort,
                    options.ConcurrencyPerConnection, options, metrics, clock, run.Cancel));
                connections.Add(new ConnectionLoad("kcp.normal", index, TransportType.KCP, kcpPort,
                    options.ConcurrencyPerConnection, options, metrics, clock, run.Cancel));
            }
            connections.Add(new ConnectionLoad("tcp.slowread", 0, TransportType.TCP, tcpPort, 64, options, metrics, clock, run.Cancel));
            connections.Add(new ConnectionLoad("tcp.slowcallback", 0, TransportType.TCP, tcpPort, 1, options, metrics, clock, run.Cancel));
            connections.Add(new ConnectionLoad("kcp.loss", 0, TransportType.KCP, kcpPort,
                options.ConcurrencyPerConnection, options, metrics, clock, run.Cancel));
            // Warm all real network paths before baseline memory and measured duration.
            foreach (var connection in connections) await connection.WarmupAsync(cancellationToken);
            metrics.Event("client-topology", $"TCP+KCP; normal connections per protocol={options.Connections}; workers per normal connection={options.ConcurrencyPerConnection}; payload={options.PayloadBytes}; slowread=64 x 64KiB; UDP bidirectional loss=10%; cycle={clock.CycleSeconds:F1}s");
            if (options.ResponseBytes != 0)
                metrics.Event("client-asymmetric-workload", $"normal TCP/KCP Snapshot: command={ClientSoakHub.CommandBytes}B, response={options.ResponseBytes}B; fault connections keep Echo. Each worker reuses its command; each server invocation allocates one business-result byte[] and copies the command prefix, with a zero tail. Full response validation and these business allocations are harness costs included identically in A/B, not attributed solely to the runtime.");
            metrics.CaptureCheckpoint("warmup", forceGc: true);
            clock.Start();
            metrics.CurrentPhase = "baseline";
            metrics.StartSampling();
            run.CancelAfter(options.Duration);
            phaseTask = ObservePhasesAsync(clock, metrics, connections, run.Token);
            await Task.WhenAll(connections.Select(connection => connection.RunAsync(run.Token)));
            metrics.CurrentPhase = "drained";
            metrics.CaptureCheckpoint("drained", forceGc: true);
        }
        finally
        {
            run.Cancel();
            if (phaseTask is not null) await phaseTask;
            metrics.CurrentPhase = "cleanup";
            foreach (var connection in connections) await connection.DisposeAsync();
            await host.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            host.Dispose();
            metrics.CaptureCheckpoint("cleanup", forceGc: true);
        }
    }

    private static async Task ObservePhasesAsync(PhaseClock clock, SoakMetrics metrics, List<ConnectionLoad> connections, CancellationToken stop)
    {
        string? previous = null;
        var previousCycle = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var phase = clock.Phase;
                if (phase != previous)
                {
                    if (previous == "recovery") foreach (var connection in connections) connection.CheckRecovery(previousCycle);
                    metrics.CurrentPhase = phase;
                    metrics.Event("client-phase", $"cycle={clock.Cycle}; phase={phase}");
                    previous = phase;
                    previousCycle = clock.Cycle;
                }
                await Task.Delay(25, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            if (previous == "recovery") foreach (var connection in connections) connection.CheckRecovery(previousCycle);
        }
    }

    private static int ReservePort(SocketType socketType, ProtocolType protocol)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, socketType, protocol);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private sealed class PhaseClock(TimeSpan duration)
    {
        private readonly Stopwatch _time = new();
        public double CycleSeconds { get; } = Math.Min(60, duration.TotalSeconds);
        public int Cycle => (int)(_time.Elapsed.TotalSeconds / CycleSeconds);
        public string Phase
        {
            get
            {
                var offset = _time.Elapsed.TotalSeconds % CycleSeconds;
                return offset < CycleSeconds / 3 ? "baseline" : offset < CycleSeconds * 2 / 3 ? "fault" : "recovery";
            }
        }
        public void Start() => _time.Start();
    }

    private sealed class ConnectionLoad(
        string traffic, int index, TransportType transport, int port, int concurrency,
        SoakOptions options, SoakMetrics metrics, PhaseClock clock, Action stopRun) : IAsyncDisposable
    {
        private Session? _session;
        private long _sequence;
        private int _generation;
        private long _success;
        private long _unexpected;
        private long _callbackCount;
        private long _udpPackets;
        private long _udpDropped;
        private long _tcpPauses;
        private int _errorSamples;
        private int _unexpectedConnectSamples;
        private string _connectContext = "not started";
        private bool _measured;
        private CancellationToken _measurementStop;
        private int _lastCutCycle = -1;
        private int _recoveryGeneration;
        private int _recoveredCycle = -1;
        private long _recoveryStarted;
        private readonly ConcurrentQueue<Task> _stalledRequests = new();
        private bool IsFaultConnection => traffic is not "tcp.normal" and not "kcp.normal";
        private bool UsesSnapshot => options.ResponseBytes != 0 && !IsFaultConnection;

        public async Task WarmupAsync(CancellationToken cancellationToken)
        {
            _session = await ConnectAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var payload = MakeOrdinaryPayload(0);
            var response = await InvokeAsync(_session, payload, false, timeout.Token);
            if (!ResponseMatches(payload, response)) throw new InvalidDataException("Warmup payload mismatch.");
        }

        public async Task RunAsync(CancellationToken stop)
        {
            _measured = true;
            _measurementStop = stop;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    if (_session is null)
                    {
                        var started = Stopwatch.GetTimestamp();
                        var phase = clock.Phase;
                        try
                        {
                            _session = await ConnectAsync(stop);
                            metrics.Record(traffic + ".connect", phase, started, SoakOutcome.Success);
                            metrics.Event("client-reconnected", $"{traffic}[{index}] generation={_generation}; receiver registered");
                        }
                        catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                        catch (Exception error)
                        {
                            var expected = IsFaultConnection && phase == "fault";
                            metrics.Record(traffic + ".connect", phase, started,
                                expected ? SoakOutcome.ExpectedFailure : SoakOutcome.UnexpectedFailure,
                                timedOut: error is OperationCanceledException or TimeoutException);
                            if (expected) ErrorSample(error);
                            else
                            {
                                Interlocked.Increment(ref _unexpected);
                                if (Interlocked.Increment(ref _unexpectedConnectSamples) <= 10)
                                {
                                    var diagnostic = error is HandshakeException handshake
                                        ? handshake.GetDetailedDescription() + Environment.NewLine + error
                                        : error.ToString();
                                    metrics.Event("client-unexpected-connect", $"{traffic}[{index}]; phase={phase}; {_connectContext}; {diagnostic}");
                                }
                            }
                            await Task.Delay(100, stop);
                            continue;
                        }
                    }

                    using var generation = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    var session = _session;
                    var forcedCut = 0;
                    session.Ready = true;
                    var control = IsFaultConnection ? Task.Run(async () =>
                    {
                        try
                        {
                            while (!generation.IsCancellationRequested)
                            {
                                if (clock.Phase == "recovery" && clock.Cycle != Volatile.Read(ref _lastCutCycle))
                                {
                                    _recoveryStarted = Stopwatch.GetTimestamp();
                                    Volatile.Write(ref _recoveryGeneration, _generation + 1);
                                    Volatile.Write(ref _lastCutCycle, clock.Cycle);
                                    Interlocked.Exchange(ref forcedCut, 1);
                                    metrics.Event("client-link-cut", $"{traffic}[{index}] generation={_generation}");
                                    session.Proxy?.Cut();
                                    generation.Cancel();
                                    return;
                                }
                                await Task.Delay(25, generation.Token);
                            }
                        }
                        catch (OperationCanceledException) when (generation.IsCancellationRequested) { }
                    }) : Task.CompletedTask;

                    var workers = Enumerable.Range(0, concurrency).Select(worker => WorkerAsync(worker)).ToArray();
                    await Task.WhenAll(workers);
                    generation.Cancel();
                    await control;
                    // No old request tasks survive into the next connection generation.
                    if (stop.IsCancellationRequested) break;
                    await CloseSessionAsync();
                    if (!stop.IsCancellationRequested) await Task.Delay(100, stop);

                    async Task WorkerAsync(int worker)
                    {
                        var ordinary = MakeOrdinaryPayload(worker);
                        var large = traffic == "tcp.slowread" ? MakePayload(65536, worker) : ordinary;
                        try
                        {
                            while (!generation.IsCancellationRequested)
                            {
                                var phase = clock.Phase;
                                if (traffic == "tcp.slowread" && phase != "fault" && worker != 0)
                                {
                                    await Task.Delay(25, generation.Token);
                                    continue;
                                }
                                var payload = traffic == "tcp.slowread" && phase == "fault" ? large : ordinary;
                                var sequence = Interlocked.Increment(ref _sequence);
                                BinaryPrimitives.WriteInt64LittleEndian(payload, sequence);
                                var started = Stopwatch.GetTimestamp();
                                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(generation.Token);
                                timeout.CancelAfter(options.RequestTimeout);
                                try
                                {
                                    var request = InvokeAsync(session, payload, traffic == "tcp.slowcallback", timeout.Token);
                                    byte[] response;
                                    try
                                    {
                                        response = await request.WaitAsync(options.RequestTimeout + TimeSpan.FromSeconds(1));
                                    }
                                    catch (TimeoutException) when (!request.IsCompleted)
                                    {
                                        metrics.InvariantFailure($"{traffic}[{index}] request ignored cancellation until the external watchdog.");
                                        stopRun();
                                        session.Channel.Dispose();
                                        // Keep this request attached to its worker; never replace a hung request with another one.
                                        try { await request.WaitAsync(TimeSpan.FromSeconds(2)); }
                                        catch (TimeoutException)
                                        {
                                            _stalledRequests.Enqueue(request);
                                            metrics.InvariantFailure($"{traffic}[{index}] request remained pending after channel disposal.");
                                        }
                                        catch (Exception) { }
                                        return;
                                    }
                                    if (stop.IsCancellationRequested) break;
                                    if (!ResponseMatches(payload, response))
                                    {
                                        metrics.Record(traffic, phase, started, SoakOutcome.DataMismatch, payload.Length, response.Length);
                                        metrics.InvariantFailure($"{traffic}[{index}] returned a different payload or request sequence.");
                                    }
                                    else
                                    {
                                        metrics.Record(traffic, phase, started, SoakOutcome.Success, payload.Length, response.Length);
                                        Interlocked.Increment(ref _success);
                                        if (IsFaultConnection && phase == "recovery" && _generation >= Volatile.Read(ref _recoveryGeneration)
                                            && Volatile.Read(ref _lastCutCycle) == clock.Cycle
                                            && Interlocked.Exchange(ref _recoveredCycle, clock.Cycle) != clock.Cycle)
                                            metrics.Event("client-recovered", $"{traffic}[{index}]; cycle={clock.Cycle}; generation={_generation}; elapsedMs={Stopwatch.GetElapsedTime(_recoveryStarted).TotalMilliseconds:F1}");
                                    }
                                }
                                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                                catch (Exception error)
                                {
                                    if (stop.IsCancellationRequested) break;
                                    var expected = IsFaultConnection && (phase == "fault" || clock.Phase == "fault" || Volatile.Read(ref forcedCut) != 0);
                                    metrics.Record(traffic, phase, started, expected ? SoakOutcome.ExpectedFailure : SoakOutcome.UnexpectedFailure,
                                        payload.Length, timedOut: timeout.IsCancellationRequested && !generation.IsCancellationRequested || error is TimeoutException);
                                    if (!expected) Interlocked.Increment(ref _unexpected);
                                    ErrorSample(error);
                                    if (!session.Channel.IsConnected || error is IOException or ObjectDisposedException)
                                        generation.Cancel();
                                }
                                if (traffic == "tcp.slowcallback") await Task.Delay(20, generation.Token);
                                else if (traffic == "tcp.slowread" && phase != "fault") await Task.Delay(100, generation.Token);
                            }
                        }
                        catch (OperationCanceledException) when (generation.IsCancellationRequested) { }
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        private byte[] MakeOrdinaryPayload(int worker)
        {
            var payload = MakePayload(UsesSnapshot ? ClientSoakHub.CommandBytes : options.PayloadBytes, worker);
            if (UsesSnapshot)
            {
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), (int)transport);
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(12), index);
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(16), worker);
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(20), _generation);
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(24), options.Seed);
            }
            return payload;
        }

        private Task<byte[]> InvokeAsync(Session session, byte[] payload, bool push, CancellationToken cancellationToken)
            => UsesSnapshot
                ? session.Hub.SnapshotAsync(payload, options.ResponseBytes, cancellationToken)
                : session.Hub.EchoAsync(payload, push, cancellationToken);

        private bool ResponseMatches(byte[] command, byte[] response)
            => UsesSnapshot ? ClientSoakHub.IsSnapshotResponse(command, response, options.ResponseBytes)
                : response.AsSpan().SequenceEqual(command);

        private async Task<Session> ConnectAsync(CancellationToken cancellationToken)
        {
            var next = new Session();
            var generation = ++_generation;
            _connectContext = $"generation={generation}; target=127.0.0.1:{port}; proxy initialization";
            try
            {
                if (traffic == "tcp.slowread") next.Proxy = new TcpReadPauseProxy(port, () => next.Ready && clock.Phase == "fault");
                else if (traffic == "kcp.loss") next.Proxy = new UdpLossProxy(port, options.Seed + generation,
                    () => next.Ready && clock.Phase == "fault");
                next.Client = new PulseClientBuilder().WithLogging(NullLoggerFactory.Instance).Build();
                await next.Client.InitializeAsync(cancellationToken);
                var targetPort = next.Proxy?.Port ?? port;
                var descriptor = transport == TransportType.TCP
                    ? ConnectionDescriptor.CreateTcp(Guid.NewGuid().ToString("N"), traffic, "127.0.0.1", targetPort)
                    : ConnectionDescriptor.CreateKcp(Guid.NewGuid().ToString("N"), traffic, "127.0.0.1", targetPort);
                descriptor.TransportOptions = transport == TransportType.TCP
                    ? new TcpTransportOptions { SendTimeout = options.RequestTimeout, AutoReconnect = false }
                    : new KcpTransportOptions { AutoReconnect = false };
                _connectContext = $"generation={generation}; target=127.0.0.1:{port}; proxyPort={next.Proxy?.Port}; conv={(descriptor.TransportOptions as KcpTransportOptions)?.ConversationId}";
                if (next.Proxy is UdpLossProxy udpProxy) _connectContext += $"; {udpProxy.Endpoints}";
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                next.Channel = await next.Client.ConnectAsync(descriptor, timeout.Token);
                next.Hub = next.Channel.GetHub<IClientSoakHub>();
                next.Subscription = next.Channel.RegisterReceiver<IClientSoakReceiver>(new Receiver(this));
                return next;
            }
            catch
            {
                await next.DisposeAsync();
                throw;
            }
        }

        private void ErrorSample(Exception error)
        {
            if (Interlocked.Increment(ref _errorSamples) <= 3)
                metrics.Event("client-error-sample", $"{traffic}[{index}]: {error.GetType().Name}: {error.Message}");
        }

        public void CheckRecovery(int cycle)
        {
            if (IsFaultConnection && (Volatile.Read(ref _lastCutCycle) != cycle || Volatile.Read(ref _recoveredCycle) != cycle))
                metrics.InvariantFailure($"{traffic}[{index}] failed to complete a successful RPC on a new channel in recovery cycle {cycle}.");
        }

        private async ValueTask CloseSessionAsync()
        {
            var session = _session;
            if (session is null) return;
            _session = null;
            await session.DisposeAsync();
            if (session.Proxy is UdpLossProxy udp) { _udpPackets += udp.Packets; _udpDropped += udp.Dropped; }
            if (session.Proxy is TcpReadPauseProxy tcp) _tcpPauses += tcp.Pauses;
        }

        public async ValueTask DisposeAsync()
        {
            await CloseSessionAsync();
            if (!_stalledRequests.IsEmpty)
            {
                try { await Task.WhenAll(_stalledRequests).WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException) { metrics.InvariantFailure($"{traffic}[{index}] still has a bounded retained request after final client cleanup."); }
                catch (Exception) { }
            }
            if (!_measured) return;
            _measured = false;
            metrics.Event("client-connection-summary", $"{traffic}[{index}]: success={_success}; unexpected={_unexpected}; generations={_generation}; callbacks={_callbackCount}; UDP packets={_udpPackets}, dropped={_udpDropped}; TCP pause entries={_tcpPauses}");
            if (_success == 0) metrics.InvariantFailure($"{traffic}[{index}] made no measured progress.");
            if (traffic == "kcp.loss" && _udpDropped == 0) metrics.InvariantFailure("UDP loss injection dropped no packets.");
            if (traffic == "tcp.slowread" && _tcpPauses == 0) metrics.InvariantFailure("TCP slow-read injection never paused a pump.");
        }

        private async Task RecordCallbackAsync(long sequence, long previous, CancellationToken cancellationToken)
        {
            var phase = clock.Phase;
            var started = Stopwatch.GetTimestamp();
            if (sequence <= previous) metrics.InvariantFailure("Receiver callbacks overlapped, duplicated or arrived out of order.");
            if (phase == "fault" && traffic == "tcp.slowcallback")
                await Task.Delay(250, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_measurementStop.IsCancellationRequested) return;
            Interlocked.Increment(ref _callbackCount);
            metrics.Record("tcp.callback", phase, started, SoakOutcome.Success);
        }

        private sealed class Receiver(ConnectionLoad owner) : IClientSoakReceiver
        {
            private long _lastSequence;
            private int _active;
            public async Task OnSignalAsync(long sequence, CancellationToken cancellationToken = default)
            {
                if (Interlocked.Increment(ref _active) != 1) owner.CallbackOverlap();
                try { await owner.RecordCallbackAsync(sequence, Interlocked.Exchange(ref _lastSequence, sequence), cancellationToken); }
                finally { Interlocked.Decrement(ref _active); }
            }
        }

        private void CallbackOverlap() => metrics.InvariantFailure("Receiver async callbacks overlapped.");
    }

    private static byte[] MakePayload(int length, int marker)
    {
        var payload = new byte[length];
        for (var index = 8; index < payload.Length; index++) payload[index] = (byte)(index * 31 + marker);
        return payload;
    }

    private sealed class Session : IAsyncDisposable
    {
        public IPulseClient? Client;
        public IClientChannel Channel = null!;
        public IClientSoakHub Hub = null!;
        public ISubscriptionToken? Subscription;
        public IClientSoakProxy? Proxy;
        public volatile bool Ready;

        public async ValueTask DisposeAsync()
        {
            Ready = false;
            Subscription?.Dispose();
            Proxy?.Cut();
            try
            {
                if (Client is not null)
                {
                    try { await Client.StopAsync(graceful: false).WaitAsync(TimeSpan.FromSeconds(5)); }
                    finally { Client.Dispose(); }
                }
            }
            finally
            {
                if (Proxy is not null) await Proxy.DisposeAsync();
            }
        }
    }
}
