using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace PulseRPC.Benchmark.Soak;

/// <summary>Loopback-only, bounded byte-stream fault injection in front of node C.</summary>
public sealed class ClusterTcpFaultProxy : IAsyncDisposable
{
    private readonly int _targetPort;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<long, Connection> _connections = new();
    private readonly Func<TcpListener, CancellationToken, ValueTask<TcpClient>> _accept;
    private readonly Task _acceptLoop;
    private TaskCompletionSource? _blackhole;
    private int _delayMilliseconds;
    private long _nextConnection;
    private long _accepted;
    private long _forwardedBytes;

    public ClusterTcpFaultProxy(int targetPort) : this(targetPort, null)
    {
    }

    internal ClusterTcpFaultProxy(int targetPort, Func<TcpListener, CancellationToken, ValueTask<TcpClient>>? accept)
    {
        _targetPort = targetPort;
        _accept = accept ?? ((listener, token) => listener.AcceptTcpClientAsync(token));
        _listener.Start(64);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptAsync();
    }

    public int Port { get; }
    public int ActiveConnections => _connections.Count;
    public long AcceptedConnections => Interlocked.Read(ref _accepted);
    public long ForwardedBytes => Interlocked.Read(ref _forwardedBytes);

    public void SetDelay(TimeSpan perChunkDelay)
        => Volatile.Write(ref _delayMilliseconds, (int)Math.Clamp(perChunkDelay.TotalMilliseconds, 0, 1000));

    public void SetBlackhole(bool enabled)
    {
        if (enabled)
            Interlocked.CompareExchange(ref _blackhole,
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), null);
        else
            Interlocked.Exchange(ref _blackhole, null)?.TrySetResult();
    }

    public void DisconnectAll()
    {
        foreach (var connection in _connections.Values) connection.Close();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient incoming;
                try
                {
                    incoming = await _accept(_listener, _stop.Token).ConfigureAwait(false);
                }
                catch (SocketException exception) when (!_stop.IsCancellationRequested &&
                    exception.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
                {
                    continue;
                }
                if (_connections.Count >= 64) { incoming.Dispose(); continue; }
                incoming.NoDelay = true;
                var id = Interlocked.Increment(ref _nextConnection);
                var connection = new Connection(incoming, _stop.Token);
                _connections[id] = connection;
                Interlocked.Increment(ref _accepted);
                connection.Completion = ForwardAsync(id, connection);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (SocketException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
    }

    private async Task ForwardAsync(long id, Connection connection)
    {
        try
        {
            await connection.Outgoing.ConnectAsync(IPAddress.Loopback, _targetPort, connection.Token).ConfigureAwait(false);
            connection.Outgoing.NoDelay = true;
            var outbound = PumpAsync(connection.Incoming.GetStream(), connection.Outgoing.GetStream(), connection.Token);
            var inbound = PumpAsync(connection.Outgoing.GetStream(), connection.Incoming.GetStream(), connection.Token);
            await Task.WhenAny(outbound, inbound).ConfigureAwait(false);
            connection.Close();
            try { await Task.WhenAll(outbound, inbound).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            connection.Dispose();
            _connections.TryRemove(id, out _);
        }
    }

    private async Task PumpAsync(NetworkStream source, NetworkStream destination, CancellationToken token)
    {
        var buffer = new byte[4096];
        while (true)
        {
            var count = await source.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0) return;
            var blackhole = Volatile.Read(ref _blackhole);
            if (blackhole is not null) await blackhole.Task.WaitAsync(token).ConfigureAwait(false);
            var delay = Volatile.Read(ref _delayMilliseconds);
            if (delay > 0) await Task.Delay(delay, token).ConfigureAwait(false);
            await destination.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            Interlocked.Add(ref _forwardedBytes, count);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        SetBlackhole(false);
        DisconnectAll();
        await _acceptLoop.ConfigureAwait(false);
        await Task.WhenAll(_connections.Values.Select(connection => connection.Completion)).ConfigureAwait(false);
        _stop.Dispose();
    }

    private sealed class Connection : IDisposable
    {
        private readonly CancellationTokenSource _lifetime;
        private int _closed;
        public Connection(TcpClient incoming, CancellationToken token)
        {
            Incoming = incoming;
            Incoming.LingerState = new LingerOption(true, 0);
            Outgoing.LingerState = new LingerOption(true, 0);
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        }
        public TcpClient Incoming { get; }
        public TcpClient Outgoing { get; } = new();
        public CancellationToken Token => _lifetime.Token;
        public Task Completion { get; set; } = Task.CompletedTask;
        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            _lifetime.Cancel();
            Incoming.Dispose();
            Outgoing.Dispose();
        }
        public void Dispose() { Close(); _lifetime.Dispose(); }
    }
}
