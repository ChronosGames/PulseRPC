using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PulseRPC.Benchmark.Clustering;
using PulseRPC.Clustering;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Extensions;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

[Collection(ThreeNodeTcpEndToEndCollection.Name)]
public sealed class TcpNodeTransportLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderDisposeAsync_MustDrainActiveWriteIncludingDetachedPeer(bool detachPeer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var transport = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (state, connection, client) = await GetConnectionAsync(transport, ThreeNodeTcpTopology.NodeC, timeout.Token);
        using var provider = Own(transport);
        using var original = GetBaseField<NetworkStream>(client, "_stream");
        using var blocked = new BlockedWriteStream(GetBaseField<Socket>(client, "_socket"));
        typeof(TcpTransport).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, blocked);
        var send = client.SendAsync(new byte[] { 1 });
        await blocked.Entered.Task.WaitAsync(timeout.Token);
        if (detachPeer)
        {
            state.GetType().GetField("Current")!.SetValue(state, null);
            connection.Dispose();
        }
        var dispose = provider.DisposeAsync().AsTask();
        try
        {
            dispose.IsCompleted.Should().BeFalse("an admitted write still owns its frame buffer");
        }
        finally
        {
            blocked.Completion.TrySetException(new IOException("Controlled write completion."));
            await Record.ExceptionAsync(async () => await send.WaitAsync(timeout.Token));
            await dispose.WaitAsync(timeout.Token);
            await connection.CloseAsync().WaitAsync(timeout.Token);
            AssertOwnerReleased(transport);
        }
    }

    [Fact]
    public async Task ProviderDisposeAsync_MustDrainReceiveCallback()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var transport = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (_, connection, client) = await GetConnectionAsync(transport, ThreeNodeTcpTopology.NodeC, timeout.Token);
        using var provider = Own(transport);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DataReceived += (_, _) =>
        {
            entered.TrySetResult();
            release.Wait();
        };
        var request = topology.InvokeAsync("receive-close", timeout.Token).AsTask();
        await entered.Task.WaitAsync(timeout.Token);
        var dispose = provider.DisposeAsync().AsTask();
        try
        {
            dispose.IsCompleted.Should().BeFalse("the connection's receive callback has not returned");
        }
        finally
        {
            release.Set();
            await dispose.WaitAsync(timeout.Token);
            await connection.CloseAsync().WaitAsync(timeout.Token);
            await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token));
        }
    }

    [Fact]
    public async Task ProviderDisposeAsync_MustDrainConnectBeforeSocketPublication()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var logger = new ConnectGateLogger();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPulseClustering(
            topology =>
            {
                topology.LocalNodeId = "source";
                topology.Members.Add(new ClusterNodeEndpoint
                {
                    NodeId = "target", Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                });
            },
            auth => auth.SharedSecret = "lifecycle-test-secret");
        services.Configure<TcpNodeTransportOptions>(options => options.SecurityMode = NodeTransportSecurityMode.InsecureDevelopment);
        services.AddSingleton<ILogger<TcpNodeTransport>>(logger);
        using var provider = services.BuildServiceProvider();
        var transport = (TcpNodeTransport)provider.GetRequiredService<INodeTransport>();
        var connect = Task.Run(() => transport.GetSessionAsync("target", timeout.Token).AsTask());
        await logger.Entered.Task.WaitAsync(timeout.Token);
        var dispose = provider.DisposeAsync().AsTask();
        try
        {
            dispose.IsCompleted.Should().BeFalse("an admitted ConnectAsync is still inside its Connecting callback");
            listener.Pending().Should().BeFalse();
        }
        finally
        {
            logger.Release.Set();
            await Record.ExceptionAsync(async () => await connect.WaitAsync(timeout.Token));
            await dispose.WaitAsync(timeout.Token);
        }
        listener.Pending().Should().BeFalse("closing before publication must not leave an escaping socket");
        AssertOwnerReleased(transport);
    }

    [Fact]
    public async Task ProviderDisposeAsync_OneCloseFault_MustStillDrainOtherConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var transport = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (_, first, firstClient) = await GetConnectionAsync(transport, ThreeNodeTcpTopology.NodeC, timeout.Token);
        var (_, second, secondClient) = await GetConnectionAsync(transport, ThreeNodeTcpTopology.NodeA, timeout.Token);
        using var provider = Own(transport);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstRegistration = GetBaseField<CancellationTokenSource>(firstClient, "_cts").Token.Register(() =>
            throw new InvalidOperationException("Controlled first-connection cancellation failure."));
        using var secondRegistration = GetBaseField<CancellationTokenSource>(secondClient, "_cts").Token.Register(() =>
        {
            entered.TrySetResult();
            release.Wait();
        });
        var dispose = provider.DisposeAsync().AsTask();
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            dispose.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.Set();
            await Record.ExceptionAsync(async () => await dispose.WaitAsync(timeout.Token));
            await Record.ExceptionAsync(async () => await first.CloseAsync().WaitAsync(timeout.Token));
            await second.CloseAsync().WaitAsync(timeout.Token);
        }
        dispose.IsFaulted.Should().BeTrue("asynchronous shutdown must expose cleanup failure after draining all peers");
        AssertOwnerReleased(transport);
    }

    [Fact]
    public async Task ProviderDisposeAsync_MustDrainLifetimeCancellationCallbackAndShareCompletion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var transport = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        using var provider = Own(transport);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetime = (CancellationTokenSource)typeof(TcpNodeTransport)
            .GetField("_lifetimeCts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(transport)!;
        using var registration = lifetime.Token.Register(() =>
        {
            transport.Dispose(); // Reentrant stop must not join this callback.
            entered.TrySetResult();
            release.Wait();
        });
        var dispose = provider.DisposeAsync().AsTask();
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            dispose.IsCompleted.Should().BeFalse();
            var first = transport.DisposeAsync().AsTask();
            transport.DisposeAsync().AsTask().Should().BeSameAs(first);
            Record.Exception(() => _ = lifetime.Token).Should().BeNull();
        }
        finally
        {
            release.Set();
            await dispose.WaitAsync(timeout.Token);
        }
        AssertOwnerReleased(transport);
    }

    [Fact]
    public async Task Reconnect_MustRemoveClosedGenerationsInsteadOfRetainingHistory()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var transport = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        for (var generation = 0; generation < 3; generation++)
        {
            var (_, connection, _) = await GetConnectionAsync(transport, ThreeNodeTcpTopology.NodeC, timeout.Token);
            GetLiveConnections(transport).Count.Should().Be(1);
            await connection.CloseAsync().WaitAsync(timeout.Token);
        }
        await transport.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        AssertOwnerReleased(transport);
    }

    private static IDictionary GetLiveConnections(TcpNodeTransport transport)
        => (IDictionary)typeof(TcpNodeTransport)
            .GetField("_liveConnections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(transport)!;

    private static void AssertOwnerReleased(TcpNodeTransport transport)
    {
        GetLiveConnections(transport).Count.Should().Be(0);
        var lifetime = (CancellationTokenSource)typeof(TcpNodeTransport)
            .GetField("_lifetimeCts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(transport)!;
        Record.Exception(() => _ = lifetime.Token).Should().BeOfType<ObjectDisposedException>();
    }

    private static ServiceProvider Own(TcpNodeTransport transport)
    {
        var provider = new ServiceCollection().AddSingleton(_ => transport).BuildServiceProvider();
        provider.GetRequiredService<TcpNodeTransport>();
        return provider;
    }

    private static async Task<(object State, TcpNodeTransportConnection Connection, TcpNodeClient Client)>
        GetConnectionAsync(TcpNodeTransport transport, string target, CancellationToken token)
    {
        await transport.GetSessionAsync(target, token);
        var peers = (IDictionary)typeof(TcpNodeTransport).GetField("_peers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(transport)!;
        var state = peers[target]!;
        var peer = state.GetType().GetField("Current")!.GetValue(state)!;
        var connection = (TcpNodeTransportConnection)peer.GetType().GetProperty("Connection")!.GetValue(peer)!;
        var client = (TcpNodeClient)typeof(TcpNodeTransportConnection).GetField("_transport", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
        return (state, connection, client);
    }

    private static T GetBaseField<T>(TcpNodeClient client, string name)
        => (T)typeof(TcpTransport).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;

    private sealed class BlockedWriteStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            return new ValueTask(Completion.Task);
        }
    }

    private sealed class ConnectGateLogger : ILogger<TcpNodeTransport>, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> fields &&
                fields.Any(pair => pair.Key == "NewState" && Equals(pair.Value, ConnectionState.Connecting)))
            {
                Entered.TrySetResult();
                Release.Wait();
            }
        }
        public void Dispose() => Release.Dispose();
    }
}
