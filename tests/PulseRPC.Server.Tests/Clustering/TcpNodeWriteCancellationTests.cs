using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Reflection;
using FluentAssertions;
using PulseRPC.Benchmark.Clustering;
using PulseRPC.Clustering;
using PulseRPC.Messaging;
using PulseRPC.Server.Clustering;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

[Collection(ThreeNodeTcpEndToEndCollection.Name)]
public sealed class TcpNodeWriteCancellationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConnectionCancelledDuringWrite_MustReportIoFailureAndDrainBeforeRecovery(bool ask, bool synchronousCompletion)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (connection, client) = await AcquireConnectionAsync(owner, timeout.Token);
        var slots = GetConnectionField<SemaphoreSlim>(connection, "_requestSlots");
        var availableSlots = slots.CurrentCount;
        var lifetime = GetClientField<CancellationTokenSource>(client, "_cts");
        var connectionToken = lifetime.Token;
        using var original = GetClientField<NetworkStream>(client, "_stream");
        using var stream = new ControlledWriteStream(GetClientField<Socket>(client, "_socket"));
        SetStream(client, stream);
        if (synchronousCompletion)
        {
            stream.OnWrite = token =>
            {
                connection.Dispose();
                stream.Fail(new OperationCanceledException("Controlled connection cancellation.", token));
            };
        }

        var executions = topology.TerminalExecutionCount;
        var frame = NodeWireProtocol.BuildFrame(MessageType.Request, "UnsentWriteCancellationTest", 1,
            ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
        var request = ask
            ? connection.AskFrameAsync(frame, timeout.Token).AsTask()
            : SendFrameAsync(connection, frame, timeout.Token);
        Exception? failure;
        try
        {
            await stream.Entered.Task.WaitAsync(timeout.Token);
            stream.WriteToken.Should().Be(connectionToken, "the admitted write is owned by the connection, not this RPC");
            if (!synchronousCompletion)
            {
                var close = connection.CloseAsync();
                connectionToken.IsCancellationRequested.Should().BeTrue();
                close.IsCompleted.Should().BeFalse("the rented frame must remain owned until its actual write ends");
                request.IsCompleted.Should().BeFalse();
                Record.Exception(() => _ = lifetime.Token).Should().BeNull();
                GetPending(connection).Should().BeEmpty();
                stream.Fail(new OperationCanceledException("Controlled connection cancellation.", stream.WriteToken));
            }
            failure = await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token));
        }
        finally
        {
            // A failed assertion must not leave the simulated write holding close forever.
            stream.Fail(new IOException("Test cleanup released the controlled write."));
            await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token));
            await connection.CloseAsync().WaitAsync(timeout.Token);
        }

        GetPending(connection).Should().BeEmpty();
        slots.CurrentCount.Should().Be(availableSlots);
        Record.Exception(() => _ = lifetime.Token).Should().BeOfType<ObjectDisposedException>();
        topology.TerminalExecutionCount.Should().Be(executions, "the controlled write sent no bytes and must never be replayed");
        (await topology.InvokeAsync("after-write-cancellation", timeout.Token))
            .Should().Be("after-write-cancellation|node-a>node-b>node-c");
        topology.TerminalExecutionCount.Should().Be(executions + 1);
        failure.Should().BeOfType<IOException>()
            .Which.InnerException.Should().BeSameAs(stream.Failure, "the original owned cancellation must remain inspectable");
    }

    [Theory]
    [InlineData("caller", false)]
    [InlineData("foreign", false)]
    [InlineData("foreign", true)]
    [InlineData("none", true)]
    [InlineData("owned-active", false)]
    public async Task WriteCancellation_NotOwnedByConnection_MustPreserveOriginalException(string source, bool closeConnection)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        using var foreign = new CancellationTokenSource();
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (connection, client) = await AcquireConnectionAsync(owner, timeout.Token);
        using var original = GetClientField<NetworkStream>(client, "_stream");
        using var stream = new ControlledWriteStream(GetClientField<Socket>(client, "_socket"));
        SetStream(client, stream);
        var request = client.SendAsync(new byte[] { 1 }, caller.Token);
        Exception? failure;
        OperationCanceledException? originalFailure = null;
        try
        {
            await stream.Entered.Task.WaitAsync(timeout.Token);
            caller.Cancel();
            foreign.Cancel();
            if (closeConnection)
                connection.Dispose();
            var token = source == "caller" ? caller.Token : source == "foreign" ? foreign.Token :
                source == "owned-active" ? stream.WriteToken : CancellationToken.None;
            if (source == "owned-active")
                token.IsCancellationRequested.Should().BeFalse();
            else
                token.Should().NotBe(stream.WriteToken);
            originalFailure = new OperationCanceledException("Cancellation from another owner.", token);
            stream.Fail(originalFailure);
            failure = await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token));
        }
        finally
        {
            stream.Fail(new IOException("Test cleanup released the controlled write."));
            await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token));
            if (closeConnection)
                await connection.CloseAsync().WaitAsync(timeout.Token);
            else
                SetStream(client, original);
        }

        failure.Should().BeSameAs(originalFailure, "token ownership cannot be inferred from another token's cancellation state");
        (await topology.InvokeAsync("after-unrelated-cancellation", timeout.Token))
            .Should().Be("after-unrelated-cancellation|node-a>node-b>node-c");
    }

    private static async Task<ReadOnlyMemory<byte>> SendFrameAsync(
        TcpNodeTransportConnection connection, byte[] frame, CancellationToken token)
    {
        await connection.SendFrameAsync(frame, token);
        return ReadOnlyMemory<byte>.Empty;
    }

    private static async Task<(TcpNodeTransportConnection Connection, TcpNodeClient Client)> AcquireConnectionAsync(
        TcpNodeTransport owner, CancellationToken token)
    {
        var operation = typeof(TcpNodeTransport).GetMethod("GetPeerAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(owner, new object[] { ThreeNodeTcpTopology.NodeC, token })!;
        var task = (Task)operation.GetType().GetMethod("AsTask")!.Invoke(operation, null)!;
        await task.WaitAsync(token);
        var peer = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var connection = (TcpNodeTransportConnection)peer.GetType().GetProperty("Connection")!.GetValue(peer)!;
        return (connection, GetConnectionField<TcpNodeClient>(connection, "_transport"));
    }

    private static ConcurrentDictionary<Guid, TaskCompletionSource<ReadOnlyMemory<byte>>> GetPending(TcpNodeTransportConnection connection)
        => GetConnectionField<ConcurrentDictionary<Guid, TaskCompletionSource<ReadOnlyMemory<byte>>>>(connection, "_pending");

    private static T GetConnectionField<T>(TcpNodeTransportConnection connection, string name)
        => (T)typeof(TcpNodeTransportConnection).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;

    private static T GetClientField<T>(TcpNodeClient client, string name)
        => (T)typeof(TcpTransport).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;

    private static void SetStream(TcpNodeClient client, NetworkStream stream)
        => typeof(TcpTransport).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, stream);

    private sealed class ControlledWriteStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<CancellationToken>? OnWrite { get; set; }
        public CancellationToken WriteToken { get; private set; }
        public Exception? Failure { get; private set; }

        public void Fail(Exception exception)
        {
            if (_completion.TrySetException(exception))
                Failure = exception;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteToken = cancellationToken;
            Entered.TrySetResult();
            OnWrite?.Invoke(cancellationToken);
            return new ValueTask(_completion.Task);
        }
    }
}
