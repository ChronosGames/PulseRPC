using System.Net;
using PulseRPC.Abstractions.Transport.Security;
using PulseRPC.Client.Transport;
using PulseRPC.Server.Transport;
using PulseRPC.Shared;
using Xunit;

namespace PulseRPC.Server.Tests.Transport;

public sealed class KcpWireSecurityIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposedServerChannel_MustReleaseConversationForNewEndpoint(bool closeFirst)
    {
        const uint conversationId = 0x56781234;
        using var listener = new KcpServerListener(0);
        var firstAccepted = new TaskCompletionSource<KcpServerTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAccepted = new TaskCompletionSource<KcpServerTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedCount = 0;
        listener.ConnectionAccepted += (_, args) =>
        {
            var transport = Assert.IsType<KcpServerTransport>(args.Transport);
            if (Interlocked.Increment(ref acceptedCount) == 1) firstAccepted.TrySetResult(transport);
            else secondAccepted.TrySetResult(transport);
        };
        await listener.StartAsync();
        var port = ((IPEndPoint)listener.LocalEndPoint).Port;
        using var first = CreateClient("disposed-peer-first");
        using var second = CreateClient("disposed-peer-second");
        await first.ConnectAsync("127.0.0.1", port);
        var oldTransport = await firstAccepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var oldChannel = new ServerTransportChannel(oldTransport);
        var disconnected = 0;
        oldTransport.StateChanged += (_, args) =>
        {
            if (args.CurrentState == ConnectionState.Disconnected) Interlocked.Increment(ref disconnected);
        };

        if (closeFirst) await oldTransport.CloseAsync();
        oldChannel.Dispose();
        oldChannel.Dispose();
        oldTransport.Dispose();

        // The first UDP socket remains bound, so this handshake necessarily comes from a new endpoint.
        await second.ConnectAsync("127.0.0.1", port);
        Assert.NotEqual(first.LocalEndPoint, second.LocalEndPoint);
        Assert.False(oldTransport.IsConnected);
        Assert.Equal(1, Volatile.Read(ref disconnected));
        var replacement = await secondAccepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        replacement.DataReceived += (_, args) => received.TrySetResult(args.Data.ToArray());
        var payload = new byte[] { 1, 2, 3, 4 };
        Assert.True(await second.SendAsync(payload));
        Assert.Equal(payload, await received.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        await second.DisconnectAsync();
        await listener.StopAsync();

        static KcpClientTransport CreateClient(string id) => new(id, new KcpTransportOptions
        {
            ConversationId = conversationId, HandshakeRetryCount = 1, HandshakeTimeout = 300,
            EnableNetworkDiagnostics = false
        });
    }

    [Fact]
    public async Task DefaultKcpOptions_MustAllowTwoIndependentClients()
    {
        using var listener = new KcpServerListener(0);
        using var first = new KcpClientTransport("first-default", new KcpTransportOptions
        {
            HandshakeRetryCount = 1, HandshakeTimeout = 300, EnableNetworkDiagnostics = false
        });
        using var second = new KcpClientTransport("second-default", new KcpTransportOptions
        {
            HandshakeRetryCount = 1, HandshakeTimeout = 300, EnableNetworkDiagnostics = false
        });
        await listener.StartAsync();
        var port = ((IPEndPoint)listener.LocalEndPoint).Port;
        await first.ConnectAsync(IPAddress.Loopback.ToString(), port);
        await second.ConnectAsync(IPAddress.Loopback.ToString(), port);
        Assert.True(first.IsConnected);
        Assert.True(second.IsConnected);
        await first.DisconnectAsync();
        await second.DisconnectAsync();
        await listener.StopAsync();
    }

    [Fact]
    public async Task KcpV3_MustNegotiateAndRoundTripCompressedEncryptedMessages()
    {
        const uint conversationId = 0x31415926;
        var provider = new StaticKeyProvider(
            new TransportEncryptionKey(77, Enumerable.Repeat((byte)0x7C, 32).ToArray()));
        var serverOptions = CreateOptions(provider, conversationId);
        var clientOptions = CreateOptions(provider, conversationId);
        using var listener = new KcpServerListener(0, serverOptions);
        using var client = new KcpClientTransport("secure-kcp-client", clientOptions);
        var accepted = new TaskCompletionSource<KcpServerTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.ConnectionAccepted += (_, args) =>
        {
            var transport = Assert.IsType<KcpServerTransport>(args.Transport);
            transport.DataReceived += (_, data) => serverReceived.TrySetResult(data.Data.ToArray());
            accepted.TrySetResult(transport);
        };

        await listener.StartAsync();
        var port = ((IPEndPoint)listener.LocalEndPoint).Port;
        await client.ConnectAsync(IPAddress.Loopback.ToString(), port);
        var server = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var payload = Enumerable.Repeat((byte)0x51, 4096).ToArray();

        Assert.True(await client.SendAsync(payload));
        Assert.Equal(payload, await serverReceived.Task.WaitAsync(TimeSpan.FromSeconds(3)));

        var clientReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DataReceived += (_, data) => clientReceived.TrySetResult(data.Data.ToArray());
        Assert.True(await server.SendAsync(payload));
        Assert.Equal(payload, await clientReceived.Task.WaitAsync(TimeSpan.FromSeconds(3)));

        await client.DisconnectAsync();
        await listener.StopAsync();
    }

    private static KcpTransportOptions CreateOptions(
        ITransportEncryptionKeyProvider provider,
        uint conversationId)
        => new()
        {
            ConversationId = conversationId,
            Interval = 5,
            UseCompression = true,
            UseEncryption = true,
            EncryptionKeyProvider = provider,
            CompressionThreshold = 256,
            HandshakeRetryCount = 1,
            EnableNetworkDiagnostics = false
        };

    private sealed class StaticKeyProvider : ITransportEncryptionKeyProvider
    {
        private readonly TransportEncryptionKey _key;

        public StaticKeyProvider(TransportEncryptionKey key) => _key = key;

        public TransportEncryptionKey GetCurrentKey() => _key;

        public bool TryGetKey(uint keyId, out TransportEncryptionKey key)
        {
            key = _key;
            return keyId == _key.KeyId;
        }
    }
}
