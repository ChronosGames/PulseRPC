using System.Collections;
using System.Net;
using System.Reflection;
using System.Threading.Channels;
using PulseRPC.Client.Transport;
using PulseRPC.Server.Transport;
using PulseRPC.Shared;
using Xunit;

namespace PulseRPC.Server.Tests.Transport;

public sealed class KcpListenerCloseTaskLifecycleTests
{
    [Fact]
    public async Task ClosedConnections_MustNotAccumulateCompletedTasksWhileListening()
    {
        using var listener = new KcpServerListener(0);
        var accepted = Channel.CreateBounded<KcpServerTransport>(16);
        listener.ConnectionAccepted += (_, args) => accepted.Writer.TryWrite((KcpServerTransport)args.Transport);
        await listener.StartAsync();
        var port = ((IPEndPoint)listener.LocalEndPoint).Port;
        var clients = new List<KcpClientTransport>();
        var endpoints = new HashSet<string>();
        try
        {
            // Keep client sockets alive so every generation has a distinct remote endpoint.
            for (var index = 0; index < 16; index++)
            {
                var client = new KcpClientTransport($"close-history-{index}", new KcpTransportOptions
                {
                    AutoReconnect = false, Interval = 5, HandshakeRetryCount = 1,
                    HandshakeTimeout = 1000, EnableNetworkDiagnostics = false
                });
                clients.Add(client);
                await client.ConnectAsync(IPAddress.Loopback.ToString(), port);
                var server = await accepted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                Assert.True(endpoints.Add(server.Id));
                await server.CloseAsync().WaitAsync(TimeSpan.FromSeconds(3));
                Assert.False(server.IsConnected);
            }

            Assert.True(listener.IsListening);
            var tracked = (ICollection)typeof(KcpServerListener)
                .GetField("_connectionCloseTasks", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(listener)!;
            Assert.Empty(tracked);
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
            await listener.StopAsync();
        }
    }
}
