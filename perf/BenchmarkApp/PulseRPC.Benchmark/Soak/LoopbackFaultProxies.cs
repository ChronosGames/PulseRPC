using System.Net;
using System.Net.Sockets;

namespace PulseRPC.Benchmark.Soak;

// Each proxy belongs to one connection generation. Pumps use fixed buffers and
// never queue packets/tasks; cancellation closes the sockets and joins the pumps.
internal interface IClientSoakProxy : IAsyncDisposable
{
    int Port { get; }
    void Cut();
}

internal sealed class TcpReadPauseProxy : IClientSoakProxy
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<bool> _pause;
    private readonly int _targetPort;
    private readonly Task _pump;
    private TcpClient? _downstream;
    private TcpClient? _upstream;
    private long _pauses;
    private long _bytes;

    public TcpReadPauseProxy(int targetPort, Func<bool> pause)
    {
        _targetPort = targetPort;
        _pause = pause;
        _listener.Start(1);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _pump = RunAsync();
    }

    public int Port { get; }
    public long Pauses => Interlocked.Read(ref _pauses);
    public long DownstreamBytes => Interlocked.Read(ref _bytes);

    private async Task RunAsync()
    {
        try
        {
            _downstream = await _listener.AcceptTcpClientAsync(_stop.Token);
            _upstream = new TcpClient { NoDelay = true, ReceiveBufferSize = 4096 };
            await _upstream.ConnectAsync(IPAddress.Loopback, _targetPort, _stop.Token);
            _downstream.NoDelay = true;
            var up = CopyAsync(_downstream.GetStream(), _upstream.GetStream(), false);
            var down = CopyAsync(_upstream.GetStream(), _downstream.GetStream(), true);
            await Task.WhenAny(up, down);
            Cut();
            await Task.WhenAll(up, down);
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
        {
            // Socket failures are observed by the real RPC callers and classified there.
        }
    }

    private async Task CopyAsync(NetworkStream source, NetworkStream target, bool downstream)
    {
        var buffer = new byte[16 * 1024];
        while (!_stop.IsCancellationRequested)
        {
            if (downstream && _pause())
            {
                Interlocked.Increment(ref _pauses);
                while (_pause()) await Task.Delay(25, _stop.Token);
            }
            var count = await source.ReadAsync(buffer, _stop.Token);
            if (count == 0) return;
            await target.WriteAsync(buffer.AsMemory(0, count), _stop.Token);
            if (downstream) Interlocked.Add(ref _bytes, count);
        }
    }

    public void Cut()
    {
        _stop.Cancel();
        _listener.Stop();
        _downstream?.Dispose();
        _upstream?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Cut();
        await _pump;
        _stop.Dispose();
    }
}

internal sealed class UdpLossProxy : IClientSoakProxy
{
    private readonly Socket _front = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly Socket _back = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<bool> _drop;
    private readonly IPEndPoint _target;
    private readonly Task _pump;
    private EndPoint? _client;
    private long _packets;
    private long _dropped;

    public UdpLossProxy(int targetPort, int seed, Func<bool> drop)
    {
        _target = new IPEndPoint(IPAddress.Loopback, targetPort);
        _drop = drop;
        _front.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _back.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Port = ((IPEndPoint)_front.LocalEndPoint!).Port;
        Endpoints = $"front={_front.LocalEndPoint}; back={_back.LocalEndPoint}; target={_target}";
        _pump = Task.WhenAll(PumpAsync(true, seed), PumpAsync(false, seed ^ 0x712ac));
    }

    public int Port { get; }
    public string Endpoints { get; }
    public long Packets => Interlocked.Read(ref _packets);
    public long Dropped => Interlocked.Read(ref _dropped);

    private async Task PumpAsync(bool outbound, int seed)
    {
        var buffer = new byte[65536];
        var random = new Random(seed);
        var input = outbound ? _front : _back;
        var output = outbound ? _back : _front;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var received = await input.ReceiveFromAsync(buffer, SocketFlags.None,
                    new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                if (outbound)
                {
                    // A new front port may reuse an old backend port: late server
                    // packets must never become client traffic or be reflected.
                    if (_target.Equals(received.RemoteEndPoint)) continue;
                    var client = Volatile.Read(ref _client);
                    if (client is null) Volatile.Write(ref _client, received.RemoteEndPoint);
                    else if (!client.Equals(received.RemoteEndPoint)) continue;
                }
                else if (!_target.Equals(received.RemoteEndPoint)) continue;
                var target = outbound ? _target : Volatile.Read(ref _client);
                Interlocked.Increment(ref _packets);
                if (_drop() && random.Next(10) == 0)
                {
                    Interlocked.Increment(ref _dropped);
                    continue;
                }
                if (target is not null)
                    await output.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, target, _stop.Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    public void Cut()
    {
        _stop.Cancel();
        _front.Dispose();
        _back.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Cut();
        await _pump;
        _stop.Dispose();
    }
}
