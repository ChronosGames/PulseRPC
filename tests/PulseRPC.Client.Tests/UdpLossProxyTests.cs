using System.Net;
using System.Net.Sockets;
using System.Text;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Client.Tests;

public sealed class UdpLossProxyTests
{
    [Fact]
    public async Task LateServerDatagramAtFront_IsNotReflected_AndDoesNotReplaceClient()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var target = NewSocket();
        using var client = NewSocket();
        await using var proxy = new UdpLossProxy(Port(target), 1, () => false);
        var front = new IPEndPoint(IPAddress.Loopback, proxy.Port);

        // A fresh front port can reuse an older proxy's backend port.
        await SendAsync(target, "late-server-packet", front, deadline.Token);
        await AssertNoDatagramAsync(target);

        var back = await RegisterClientAsync(client, target, front, deadline.Token);
        await SendAsync(target, "another-late-server-packet", front, deadline.Token);
        await AssertNoDatagramAsync(target);
        await SendAsync(target, "real-response", back, deadline.Token);
        await AssertDatagramAsync(client, "real-response", deadline.Token);
    }

    [Fact]
    public async Task Backend_RejectsDatagramsFromAnEndpointOtherThanTarget()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var target = NewSocket();
        using var client = NewSocket();
        using var unrelated = NewSocket();
        await using var proxy = new UdpLossProxy(Port(target), 1, () => false);
        var back = await RegisterClientAsync(client, target,
            new IPEndPoint(IPAddress.Loopback, proxy.Port), deadline.Token);

        await SendAsync(unrelated, "unrelated-response", back, deadline.Token);
        await AssertNoDatagramAsync(client);
        await SendAsync(target, "real-response", back, deadline.Token);
        await AssertDatagramAsync(client, "real-response", deadline.Token);
    }

    [Fact]
    public async Task Front_RemainsBoundToTheFirstClientForThisProxyGeneration()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var target = NewSocket();
        using var client = NewSocket();
        using var unrelated = NewSocket();
        await using var proxy = new UdpLossProxy(Port(target), 1, () => false);
        var front = new IPEndPoint(IPAddress.Loopback, proxy.Port);
        var back = await RegisterClientAsync(client, target, front, deadline.Token);

        await SendAsync(unrelated, "unrelated-request", front, deadline.Token);
        await AssertNoDatagramAsync(target);
        await SendAsync(target, "real-response", back, deadline.Token);
        await AssertDatagramAsync(client, "real-response", deadline.Token);
        await SendAsync(client, "next-request", front, deadline.Token);
        await AssertDatagramAsync(target, "next-request", deadline.Token);
    }

    private static UdpClient NewSocket() => new(new IPEndPoint(IPAddress.Loopback, 0));

    private static int Port(UdpClient socket) => ((IPEndPoint)socket.Client.LocalEndPoint!).Port;

    private static async Task SendAsync(UdpClient socket, string value, IPEndPoint destination, CancellationToken token)
    {
        await socket.SendAsync(Encoding.UTF8.GetBytes(value), destination, token);
    }

    private static async Task<IPEndPoint> RegisterClientAsync(UdpClient client, UdpClient target,
        IPEndPoint front, CancellationToken token)
    {
        await SendAsync(client, "request", front, token);
        var received = await target.ReceiveAsync(token);
        Assert.Equal("request", Encoding.UTF8.GetString(received.Buffer));
        return received.RemoteEndPoint;
    }

    private static async Task AssertDatagramAsync(UdpClient socket, string expected, CancellationToken token)
    {
        var received = await socket.ReceiveAsync(token);
        Assert.Equal(expected, Encoding.UTF8.GetString(received.Buffer));
    }

    private static async Task AssertNoDatagramAsync(UdpClient socket)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await socket.ReceiveAsync(deadline.Token));
    }
}
