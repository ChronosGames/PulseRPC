using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Abstractions.Transport.Security;
using PulseRPC.Client.Transport;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Transport;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Transport;

public sealed class TcpDirectionalOptionsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SmallBusinessLimits_MustNotRejectLegacySizedTransportHandshake(bool nodeClient)
    {
        var options = Options(0, 32, 32);
        await using var pair = await ConnectionPair.StartAsync(options, options, nodeClient);

        Assert.True(await pair.Client.SendAsync(new byte[32]));
        Assert.Equal(new byte[32], await pair.ServerReceived.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(await pair.Server.SendAsync(new byte[32]));
        Assert.Equal(new byte[32], await pair.ClientReceived.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(await pair.Client.SendAsync(new byte[33]));
        Assert.False(await pair.Server.SendAsync(new byte[33]));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task DirectionalLimits_MustAllowLargeRepliesAndRejectOversizedCommands(bool nodeClient, int transform)
    {
        var clientOptions = Options(transform, 1024, 16384);
        var serverOptions = Options(transform, 16384, 1024);
        await using var pair = await ConnectionPair.StartAsync(clientOptions, serverOptions, nodeClient);
        var command = new byte[1024];
        var response = Enumerable.Repeat((byte)0xA5, 16384).ToArray();

        Assert.True(await pair.Client.SendAsync(command));
        Assert.Equal(command, await pair.ServerReceived.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(await pair.Server.SendAsync(response));
        Assert.Equal(response, await pair.ClientReceived.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(await pair.Client.SendAsync(new byte[1025]));
        Assert.False(await pair.Server.SendAsync(new byte[16385]));
        Assert.True(pair.Client.IsConnected);
        Assert.True(pair.Server.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiveLimit_MustRejectPeerPayloadThatFitsLegacyLimit(bool nodeClient)
    {
        await using var pair = await ConnectionPair.StartAsync(
            Options(0, 4096, 4096), Options(0, 4096, 1024), nodeClient);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Server.StateChanged += (_, args) =>
        {
            if (args.CurrentState == ConnectionState.Disconnected) disconnected.TrySetResult();
        };

        await pair.Client.SendAsync(new byte[1025]);
        var completed = await Task.WhenAny(disconnected.Task, pair.ServerReceived.Task)
            .WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Same(disconnected.Task, completed);
        Assert.False(pair.ServerReceived.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ManagedReadBuffer_MustOverrideIndependentlyOrInheritLegacySocketSetting(bool nodeClient, bool explicitBuffer)
    {
        var options = new TcpTransportOptions
        {
            RecvBufferSize = 65536,
            ReceiveBufferSize = explicitBuffer ? 512 : null,
            MaxPacketSize = 1024,
        };
        await using var pair = await ConnectionPair.StartAsync(options, options, nodeClient);
        foreach (var transport in new TcpTransport[] { pair.Client, pair.Server })
        {
            Assert.Equal(explicitBuffer ? 512 : 65536, Field<byte[]>(transport, "_receiveBuffer").Length);
            Assert.True(Field<Socket>(transport, "_socket").ReceiveBufferSize >= 65536);
            Assert.True(await transport.SendAsync(new byte[1024]));
            Assert.False(await transport.SendAsync(new byte[1025]));
        }
        Assert.Equal(1024, (await pair.ClientReceived.Task.WaitAsync(TimeSpan.FromSeconds(3))).Length);
        Assert.Equal(1024, (await pair.ServerReceived.Task.WaitAsync(TimeSpan.FromSeconds(3))).Length);
    }

    private static T Field<T>(TcpTransport transport, string name)
        => (T)typeof(TcpTransport).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(transport)!;

    private static TcpTransportOptions Options(int transform, int send, int receive)
        => new()
        {
            MaxPacketSize = 4096,
            MaxSendPacketSize = send,
            MaxReceivePacketSize = receive,
            UseCompression = transform == 1,
            UseEncryption = transform == 2,
            EncryptionKeyProvider = transform == 2 ? new KeyProvider() : null,
            CompressionThreshold = 64,
        };

    private sealed class KeyProvider : ITransportEncryptionKeyProvider
    {
        private readonly TransportEncryptionKey _key = new(1, Enumerable.Repeat((byte)0xAB, 32).ToArray());
        public TransportEncryptionKey GetCurrentKey() => _key;
        public bool TryGetKey(uint keyId, out TransportEncryptionKey key)
        {
            key = _key;
            return keyId == _key.KeyId;
        }
    }

    private sealed class ConnectionPair : IAsyncDisposable
    {
        private readonly TcpServerListener _listener;
        public TcpTransport Client { get; }
        public TcpServerTransport Server { get; private set; } = null!;
        public TaskCompletionSource<byte[]> ClientReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<byte[]> ServerReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private ConnectionPair(TcpTransportOptions clientOptions, TcpTransportOptions serverOptions, bool nodeClient)
        {
            _listener = new TcpServerListener(0, serverOptions, null, IPAddress.Loopback);
            Client = nodeClient
                ? new TcpNodeClient("direction-node", clientOptions, TimeSpan.FromSeconds(3), NullLogger.Instance)
                : new TcpClientTransport("direction-client", clientOptions);
        }

        public static async Task<ConnectionPair> StartAsync(TcpTransportOptions clientOptions, TcpTransportOptions serverOptions, bool nodeClient)
        {
            var pair = new ConnectionPair(clientOptions, serverOptions, nodeClient);
            try
            {
                var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                pair._listener.ConnectionAccepted += (_, args) =>
                {
                    pair.Server = Assert.IsType<TcpServerTransport>(args.Transport);
                    pair.Server.DataReceived += (_, data) => pair.ServerReceived.TrySetResult(data.Data.ToArray());
                    accepted.TrySetResult();
                };
                pair.Client.DataReceived += (_, data) => pair.ClientReceived.TrySetResult(data.Data.ToArray());
                await pair._listener.StartAsync();
                var endpoint = (IPEndPoint)pair._listener.LocalEndPoint;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                if (pair.Client is TcpNodeClient node)
                    await node.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, timeout.Token);
                else
                    await ((TcpClientTransport)pair.Client).ConnectAsync(endpoint.Address.ToString(), endpoint.Port, timeout.Token);
                await accepted.Task.WaitAsync(timeout.Token);
                return pair;
            }
            catch
            {
                await pair.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Client is TcpNodeClient node)
                await node.CloseAsync().WaitAsync(TimeSpan.FromSeconds(3));
            else
                await ((TcpClientTransport)Client).DisconnectAsync();
            Client.Dispose();
            Server?.Dispose();
            await _listener.StopAsync();
            _listener.Dispose();
        }
    }
}
