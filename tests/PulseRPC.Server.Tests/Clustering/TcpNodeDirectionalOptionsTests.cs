using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PulseRPC.Clustering;
using PulseRPC.Server.Clustering;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class TcpNodeDirectionalOptionsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NodeTransport_MustMapDirectionalAndManagedBufferOptions(bool explicitOptions)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var options = new TcpNodeTransportOptions
        {
            SecurityMode = NodeTransportSecurityMode.InsecureDevelopment,
            MaxFrameSize = 4096,
            RecvBufferSize = 65536,
            MaxSendPacketSize = explicitOptions ? 2048 : null,
            MaxReceivePacketSize = explicitOptions ? 16384 : null,
            ReceiveBufferSize = explicitOptions ? 512 : null,
            MaxBufferedSendBytes = 2 * 1024 * 1024,
            MaxBufferedReceiveBytes = 4 * 1024 * 1024,
            ReceiveBodyTimeout = TimeSpan.FromSeconds(7),
        };
        await using var transport = Create(endpoint, options);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var connecting = transport.GetSessionAsync("remote", cancellation.Token).AsTask();
        using var peer = await listener.AcceptTcpClientAsync().WaitAsync(cancellation.Token);
        try
        {
            // Inspect the real outbound client while the controlled peer holds its handshake.
            var connections = (Dictionary<string, (TcpNodeTransportConnection Connection, Task<Exception?> Cleanup)>)
                typeof(TcpNodeTransport).GetField("_liveConnections", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(transport)!;
            var connection = Assert.Single(connections).Value.Connection;
            var client = (TcpNodeClient)typeof(TcpNodeTransportConnection)
                .GetField("_transport", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
            var mapped = Field<TcpTransportOptions>(client, "_options");
            Assert.Equal(options.MaxFrameSize, mapped.MaxPacketSize);
            Assert.Equal(options.MaxSendPacketSize, mapped.MaxSendPacketSize);
            Assert.Equal(options.MaxReceivePacketSize, mapped.MaxReceivePacketSize);
            Assert.Equal(options.ReceiveBufferSize, mapped.ReceiveBufferSize);
            Assert.Equal(options.MaxBufferedSendBytes, mapped.MaxBufferedSendBytes);
            Assert.Equal(options.MaxBufferedReceiveBytes, mapped.MaxBufferedReceiveBytes);
            Assert.Equal(options.ReceiveBodyTimeout, mapped.ReceiveBodyTimeout);
            Assert.Equal(explicitOptions ? 512 : 65536, Field<byte[]>(client, "_receiveBuffer").Length);
            Assert.True(Field<Socket>(client, "_socket").ReceiveBufferSize >= 65536);
        }
        finally
        {
            cancellation.Cancel();
            await Record.ExceptionAsync(() => connecting.WaitAsync(TimeSpan.FromSeconds(3)));
        }
    }

    [Theory]
    [InlineData(0, null, null)]
    [InlineData(-1, null, null)]
    [InlineData(null, 0, null)]
    [InlineData(null, -1, null)]
    [InlineData(null, null, 0)]
    [InlineData(null, null, -1)]
    public void NodeTransport_MustRejectInvalidExplicitDirectionalOptions(int? send, int? receive, int? buffer)
    {
        var options = new TcpNodeTransportOptions
        {
            SecurityMode = NodeTransportSecurityMode.InsecureDevelopment,
            MaxSendPacketSize = send,
            MaxReceivePacketSize = receive,
            ReceiveBufferSize = buffer,
        };
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            using var transport = Create(new IPEndPoint(IPAddress.Loopback, 12345), options);
        });
    }

    private static T Field<T>(TcpTransport transport, string name)
        => (T)typeof(TcpTransport).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(transport)!;

    private static TcpNodeTransport Create(IPEndPoint endpoint, TcpNodeTransportOptions options)
        => new(new FixedResolver(endpoint), Substitute.For<INodeAuthenticator>(),
            Options.Create(new ClusterTopologyOptions { LocalNodeId = "local" }), Options.Create(options),
            NullLogger<TcpNodeTransport>.Instance);

    private sealed class FixedResolver(IPEndPoint endpoint) : INodeEndpointResolver
    {
        public bool TryResolve(string nodeId, out NodeEndpoint result)
        {
            result = new NodeEndpoint(endpoint.Address.ToString(), endpoint.Port);
            return true;
        }
    }
}
