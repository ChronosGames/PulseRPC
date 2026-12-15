using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using PulseRPC.Client.Transport;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Client.Tests;

public sealed class TcpClientTransportReconnectTests
{
    [Fact]
    public async Task AutoReconnect_MustReconnectAfterEstablishedSocketCloses()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var firstHandshake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHandshake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var server = Task.Run(async () =>
        {
            using (var first = await listener.AcceptTcpClientAsync(cts.Token))
            {
                await CompleteHandshakeAsync(first.GetStream(), cts.Token);
                firstHandshake.TrySetResult(true);
                await releaseFirst.Task.WaitAsync(cts.Token);
            }

            using var second = await listener.AcceptTcpClientAsync(cts.Token);
            await CompleteHandshakeAsync(second.GetStream(), cts.Token);
            secondHandshake.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cts.Token);
        }, cts.Token);

        using var transport = new TcpClientTransport(
            "tcp-reconnect",
            new TcpTransportOptions
            {
                AutoReconnect = true,
                ReconnectInterval = 50,
                MaxReconnectAttempts = 2,
                ConnectionTimeout = 1000
            });

        await transport.ConnectAsync(IPAddress.Loopback.ToString(), port, cts.Token);
        await firstHandshake.Task.WaitAsync(TimeSpan.FromSeconds(3));
        releaseFirst.TrySetResult(true);

        await secondHandshake.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.True(transport.IsConnected);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server);
    }

    [Fact]
    public async Task ConnectionManager_PreservesRoutingSnapshot()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var manager = new ConnectionManager();
        var descriptor = ConnectionDescriptor.CreateTcp("x", "orders", "127.0.0.1",
            ((IPEndPoint)listener.LocalEndpoint).Port, ConnectionStrategy.Persistent, new() { ["service"] = "cart" });
        descriptor.ServiceName = "delivery";
        descriptor.Weight = 7;
        var connecting = manager.ConnectAsync(descriptor, stop.Token);
        using var peer = await listener.AcceptTcpClientAsync(stop.Token);
        await CompleteHandshakeAsync(peer.GetStream(), stop.Token);
        var channel = await connecting;
        descriptor.Tags.Clear();
        descriptor.Weight = 1;
        Assert.Equal("orders", channel.Descriptor.Name);
        Assert.Equal(7, channel.Descriptor.Weight);
        Assert.Equal(ConnectionStrategy.Persistent, channel.Descriptor.Strategy);
        Assert.Same(channel, Assert.Single(manager.GetServiceConnections("cart")));
        Assert.Same(channel, Assert.Single(manager.GetServiceConnections("delivery")));
    }

    [Fact]
    public async Task ConnectionManager_IndependentHandshakeDoesNotWaitForStalledPeer()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        using var manager = new ConnectionManager();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var first = ConnectionDescriptor.CreateTcp("a", "first", "127.0.0.1", port);
        var stalled = manager.ConnectAsync(first, stop.Token);
        using var peer = await listener.AcceptTcpClientAsync(stop.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ConnectAsync(first, stop.Token));
        var second = manager.ConnectAsync(ConnectionDescriptor.CreateTcp("b", "second", "127.0.0.1", port), stop.Token);
        using var other = await listener.AcceptTcpClientAsync(stop.Token);
        await CompleteHandshakeAsync(other.GetStream(), stop.Token);
        Assert.Equal("b", (await second).Id);
        Assert.False(stalled.IsCompleted);
        await CompleteHandshakeAsync(peer.GetStream(), stop.Token);
        Assert.Equal("a", (await stalled).Id);
    }

    [Fact]
    public void ServiceOnlyConfigurationFailsBeforeConnecting()
    {
        var descriptor = new ConnectionDescriptor { Id = "x", Name = "orders", ServiceName = "orders" };
        Assert.False(descriptor.Validate().IsValid);
        Assert.False(new Configuration.ConnectionConfig { Name = "orders", ServiceName = "orders" }.Validate().IsValid);
        Assert.Throws<ArgumentException>(() => new Configuration.PulseClientBuilder().AddConnection(descriptor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingReconnect_MustStopOnDisconnectOrDispose(bool dispose)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var transport = new TcpClientTransport("manual", new TcpTransportOptions
        {
            AutoReconnect = true, ReconnectInterval = 150
        });
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.StateChanged += (_, e) =>
        {
            if (e.CurrentState == ConnectionState.Reconnecting) retry.TrySetResult();
        };
        var connecting = transport.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, stop.Token);
        using (var peer = await listener.AcceptTcpClientAsync(stop.Token))
        {
            await CompleteHandshakeAsync(peer.GetStream(), stop.Token);
            await connecting;
        }
        await retry.Task.WaitAsync(stop.Token);
        if (dispose) transport.Dispose();
        else await transport.DisconnectAsync();
        await Task.Delay(300, stop.Token);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task FailedHandshakes_MustRespectReconnectLimit()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var transport = new TcpClientTransport("limit", new TcpTransportOptions
        {
            AutoReconnect = true, ReconnectInterval = 30, MaxReconnectAttempts = 1, ConnectionTimeout = 300
        });
        var connecting = transport.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, stop.Token);
        using var first = await listener.AcceptTcpClientAsync(stop.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => connecting);
        using var second = await listener.AcceptTcpClientAsync(stop.Token);
        // 第二次必须真的开始握手，不能因旧接收循环误关新套接字而假通过。
        await second.GetStream().ReadExactlyAsync(new byte[FrameHeader.Size], stop.Token);
        await Task.Delay(650, stop.Token);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task CallerCancellation_MustNotStartBackgroundReconnect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var transport = new TcpClientTransport("cancel", new TcpTransportOptions
        {
            AutoReconnect = true, ReconnectInterval = 25
        });
        var connecting = transport.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, stop.Token);
        using var first = await listener.AcceptTcpClientAsync(stop.Token);
        await first.GetStream().ReadExactlyAsync(new byte[FrameHeader.Size], stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        await Task.Delay(150);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task DisposeFromReconnectCallback_MustNotWaitForItself()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var transport = new TcpClientTransport("dispose-in-callback", new TcpTransportOptions
        {
            AutoReconnect = true, ReconnectInterval = 25, MaxReconnectAttempts = 2
        });
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        transport.StateChanged += (_, e) =>
        {
            if (e.CurrentState == ConnectionState.Reconnecting && Interlocked.Increment(ref attempts) == 2)
            {
                transport.Dispose();
                disposed.TrySetResult();
            }
        };
        var connecting = transport.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, stop.Token);
        using var first = await listener.AcceptTcpClientAsync(stop.Token);
        await CompleteHandshakeAsync(first.GetStream(), stop.Token, accepted: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => connecting);
        using var second = await listener.AcceptTcpClientAsync(stop.Token);
        await CompleteHandshakeAsync(second.GetStream(), stop.Token, accepted: false);
        await disposed.Task.WaitAsync(stop.Token);
    }

    private static async Task CompleteHandshakeAsync(NetworkStream stream, CancellationToken cancellationToken, bool accepted = true)
    {
        var requestHeader = new byte[FrameHeader.Size];
        await stream.ReadExactlyAsync(requestHeader, cancellationToken);
        var bodyLength = BinaryPrimitives.ReadInt32LittleEndian(requestHeader.AsSpan(2, 4));
        var requestBody = new byte[bodyLength];
        await stream.ReadExactlyAsync(requestBody, cancellationToken);

        Assert.Equal(ProtocolConstants.ProtocolMagic, BinaryPrimitives.ReadUInt16LittleEndian(requestHeader));
        Assert.Equal(ProtocolConstants.HandshakeMessageId, BinaryPrimitives.ReadUInt16LittleEndian(requestHeader.AsSpan(6, 2)));
        Assert.Equal(ProtocolConstants.HandshakeRequestFlag, BinaryPrimitives.ReadUInt16LittleEndian(requestHeader.AsSpan(8, 2)));
        var request = HandshakeMessage.FromBytes(requestBody);

        var response = HandshakeResponse.WithExtensions(
            accepted: accepted,
            serverProtocolVersion: ProtocolConstants.CurrentProtocolVersion,
            reason: null,
            extensions: request.Extensions).ToBytes();
        var responseHeader = new byte[FrameHeader.Size];
        BinaryPrimitives.WriteUInt16LittleEndian(responseHeader, ProtocolConstants.ProtocolMagic);
        BinaryPrimitives.WriteInt32LittleEndian(responseHeader.AsSpan(2, 4), response.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(responseHeader.AsSpan(6, 2), ProtocolConstants.HandshakeMessageId);
        BinaryPrimitives.WriteUInt16LittleEndian(responseHeader.AsSpan(8, 2), ProtocolConstants.HandshakeResponseFlag);
        await stream.WriteAsync(responseHeader, cancellationToken);
        await stream.WriteAsync(response, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }
}
