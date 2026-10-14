using System.Collections;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Reflection;
using FluentAssertions;
using PulseRPC.Benchmark.Clustering;
using PulseRPC.Clustering;
using PulseRPC.Messaging;
using PulseRPC.Server.Clustering;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

[Collection(ThreeNodeTcpEndToEndCollection.Name)]
public sealed class TcpNodeConnectionGenerationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquiredPeer_InvalidatedBeforeUse_MustReportIoFailureWithoutSending(bool ask)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (peer, connection, _) = await AcquirePeerAsync(owner, timeout.Token);
        var before = topology.TerminalExecutionCount;

        // This is the exact peer returned by GetPeerAsync. A competing failed call retires
        // the same generation before this caller reaches Connection.Ask/SendFrameAsync.
        await InvalidateAsync(owner, peer).WaitAsync(timeout.Token);
        var frame = CreateRequest();
        var failure = await Record.ExceptionAsync(async () =>
        {
            if (ask)
                await connection.AskFrameAsync(frame, timeout.Token).AsTask().WaitAsync(timeout.Token);
            else
                await connection.SendFrameAsync(frame, timeout.Token).AsTask().WaitAsync(timeout.Token);
        });

        GetPending(connection).Should().BeEmpty();
        topology.TerminalExecutionCount.Should().Be(before, "a retired peer cannot send a new request");
        failure.Should().BeOfType<IOException>("peer retirement is a connection failure, not public-owner lifecycle misuse");
    }

    [Fact]
    public async Task RegisteredRequest_DisposedDuringWrite_MustFailAsIoAndRetainResourcesUntilWriteExits()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (_, connection, client) = await AcquirePeerAsync(owner, timeout.Token);
        var requestSlots = GetConnectionField<SemaphoreSlim>(connection, "_requestSlots");
        var availableSlots = requestSlots.CurrentCount;
        var lifetime = GetClientField<CancellationTokenSource>(client, "_cts");
        using var original = GetClientField<NetworkStream>(client, "_stream");
        using var blocked = new ControlledWriteStream(GetClientField<Socket>(client, "_socket"));
        typeof(TcpTransport).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(client, blocked);

        var request = connection.AskFrameAsync(CreateRequest(), timeout.Token).AsTask();
        await blocked.Entered.Task.WaitAsync(timeout.Token);
        GetPending(connection).Should().ContainSingle();
        var close = connection.CloseAsync();
        Exception? failure;
        try
        {
            GetPending(connection).Should().BeEmpty("retirement must terminate every registered response waiter");
            close.IsCompleted.Should().BeFalse("an admitted write still owns its rented frame and lifetime resources");
            request.IsCompleted.Should().BeFalse("retiring a response waiter must not release a buffer still used by the write");
            Record.Exception(() => _ = lifetime.Token).Should().BeNull();
        }
        finally
        {
            // Deliberately ignore socket abort until released, as an already admitted I/O
            // completion can race with close. No bytes from this test write reach the peer.
            blocked.Completion.TrySetResult();
            failure = await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token));
            await close.WaitAsync(timeout.Token);
        }

        GetPending(connection).Should().BeEmpty();
        requestSlots.CurrentCount.Should().Be(availableSlots);
        Record.Exception(() => _ = lifetime.Token).Should().BeOfType<ObjectDisposedException>();
        failure.Should().BeOfType<IOException>("intentional generation retirement must not fabricate a disposed business object");
    }

    [Fact]
    public async Task RetiredExecutedRequest_MustNotReplayOrInvalidateReplacement_AndNextRequestMustRecover()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var release = new ManualResetEventSlim();
        var executed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forwardFailure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        const string interruptedPayload = "executed-before-peer-retirement";
        await using var topology = await ThreeNodeTcpTopology.StartAsync(new ThreeNodeTcpTopologyOptions
        {
            UseProductionDispatcher = true,
            RequestTimeout = TimeSpan.FromSeconds(10),
            LeaseDuration = TimeSpan.FromSeconds(30),
            OnBusinessExecution = (_, payload) =>
            {
                if (payload != interruptedPayload) return;
                executed.TrySetResult();
                release.Wait(timeout.Token);
            },
            OnTerminalForwardFailure = (payload, exception, _) =>
            {
                if (payload == interruptedPayload) forwardFailure.TrySetResult(exception);
            },
        }, timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (oldPeer, oldConnection, _) = await AcquirePeerAsync(owner, timeout.Token);
        var request = topology.InvokeAsync(interruptedPayload, timeout.Token).AsTask();
        Exception? remoteFailure;
        Exception observedForwardFailure;
        try
        {
            await executed.Task.WaitAsync(timeout.Token);
            topology.TerminalExecutionCount.Should().Be(1);
            GetPending(oldConnection).Should().ContainSingle();
            await InvalidateAsync(owner, oldPeer).WaitAsync(timeout.Token);
            observedForwardFailure = await forwardFailure.Task.WaitAsync(timeout.Token);
            remoteFailure = await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token));
        }
        finally
        {
            release.Set();
            await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token));
        }

        // A new request may create a new connection, but the uncertain old request must not
        // be replayed. A late failure from its generation must only retire that old peer.
        var (replacement, replacementConnection, _) = await AcquirePeerAsync(owner, timeout.Token);
        replacement.Should().NotBeSameAs(oldPeer);
        await InvalidateAsync(owner, oldPeer).WaitAsync(timeout.Token);
        GetCurrentPeer(owner).Should().BeSameAs(replacement);
        replacementConnection.IsConnected.Should().BeTrue();
        (await topology.InvokeAsync("after-retirement", timeout.Token))
            .Should().Be("after-retirement|node-a>node-b>node-c");
        topology.EntryExecutionCount.Should().Be(2);
        topology.TerminalExecutionCount.Should().Be(2, "each explicit call executes once; losing a response cannot authorize replay");
        GetPending(oldConnection).Should().BeEmpty();
        GetPending(replacementConnection).Should().BeEmpty();
        remoteFailure.Should().BeOfType<PulseRemoteException>();
        observedForwardFailure.Should().BeOfType<IOException>("the B-to-C generation was retired after C executed the request");
    }

    [Fact]
    public async Task DisposedPublicOwner_MustRemainLifecycleMisuse()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        await owner.DisposeAsync();

        var failure = await Record.ExceptionAsync(async () =>
            await owner.AskFrameAsync(ThreeNodeTcpTopology.NodeC, CreateRequest(), timeout.Token));

        failure.Should().BeOfType<ObjectDisposedException>()
            .Which.ObjectName.Should().Be(nameof(TcpNodeTransport));
    }

    [Fact]
    public async Task FailedGeneration_DisposedBeforeCapturedCallerUsesIt_MustRetainOriginalSocketCause()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (peer, connection, client) = await AcquirePeerAsync(owner, timeout.Token);
        var socketFailure = new SocketException((int)SocketError.ConnectionReset);
        // Deliver a controlled transport failure before retirement. The late caller must
        // retain that original cause, rather than receive a generic disposal replacement.
        typeof(TcpNodeTransportConnection).GetMethod("OnStateChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(connection, new object[]
            {
                client,
                new TransportStateEventArgs(client.Id, ConnectionState.Connected, ConnectionState.Failed,
                    "Controlled reset before retirement.", socketFailure),
            });
        await InvalidateAsync(owner, peer).WaitAsync(timeout.Token);

        var failure = await Record.ExceptionAsync(async () =>
            await connection.AskFrameAsync(CreateRequest(), timeout.Token).AsTask().WaitAsync(timeout.Token));

        failure.Should().BeOfType<IOException>().Which.InnerException.Should().BeSameAs(socketFailure);
        GetPending(connection).Should().BeEmpty();
    }

    private static byte[] CreateRequest()
        => NodeWireProtocol.BuildFrame(MessageType.Request, "UnsentGenerationTest", 1,
            ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);

    private static async Task<(object Peer, TcpNodeTransportConnection Connection, TcpNodeClient Client)>
        AcquirePeerAsync(TcpNodeTransport owner, CancellationToken token)
    {
        var operation = typeof(TcpNodeTransport).GetMethod("GetPeerAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(owner, new object[] { ThreeNodeTcpTopology.NodeC, token })!;
        var task = (Task)operation.GetType().GetMethod("AsTask")!.Invoke(operation, null)!;
        await task.WaitAsync(token);
        var peer = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var connection = (TcpNodeTransportConnection)peer.GetType().GetProperty("Connection")!.GetValue(peer)!;
        return (peer, connection, GetConnectionField<TcpNodeClient>(connection, "_transport"));
    }

    private static Task InvalidateAsync(TcpNodeTransport owner, object peer)
        => ((ValueTask)typeof(TcpNodeTransport).GetMethod("InvalidateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(owner, new[] { (object)ThreeNodeTcpTopology.NodeC, peer })!).AsTask();

    private static object GetCurrentPeer(TcpNodeTransport owner)
    {
        var peers = (IDictionary)typeof(TcpNodeTransport).GetField("_peers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(owner)!;
        var state = peers[ThreeNodeTcpTopology.NodeC]!;
        return state.GetType().GetField("Current")!.GetValue(state)!;
    }

    private static ConcurrentDictionary<Guid, TaskCompletionSource<ReadOnlyMemory<byte>>> GetPending(TcpNodeTransportConnection connection)
        => GetConnectionField<ConcurrentDictionary<Guid, TaskCompletionSource<ReadOnlyMemory<byte>>>>(connection, "_pending");

    private static T GetConnectionField<T>(TcpNodeTransportConnection connection, string name)
        => (T)typeof(TcpNodeTransportConnection).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;

    private static T GetClientField<T>(TcpNodeClient client, string name)
        => (T)typeof(TcpTransport).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;

    private sealed class ControlledWriteStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            return new ValueTask(Completion.Task);
        }
    }
}
