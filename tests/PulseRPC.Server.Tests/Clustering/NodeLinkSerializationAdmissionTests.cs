using System.Buffers;
using System.Net.Sockets;
using System.Reflection;
using FluentAssertions;
using PulseRPC.Benchmark.Clustering;
using PulseRPC.Clustering;
using PulseRPC.Messaging;
using PulseRPC.Server.Clustering;
using PulseRPC.Shared;
using PulseRPC.Server.Processing;
using PulseRPC.Shared.Buffers;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

[Collection(ThreeNodeTcpEndToEndCollection.Name)]
public sealed class NodeLinkSerializationAdmissionTests
{
    [Theory]
    [InlineData(false, "budget")]
    [InlineData(true, "budget")]
    [InlineData(false, "size")]
    [InlineData(true, "size")]
    [InlineData(false, "write")]
    [InlineData(true, "write")]
    [InlineData(true, "prepare-io")]
    [InlineData(true, "prepare-socket")]
    [InlineData(true, "prepare-disposed")]
    public async Task LocalAdmissionRejection_PreservesPeerAndAnUnrelatedPendingRpc(bool serialized, string limit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(new ThreeNodeTcpTopologyOptions
        {
            RequestTimeout = TimeSpan.FromSeconds(10),
            LeaseDuration = TimeSpan.FromSeconds(10),
        }, timeout.Token);
        topology.PauseBeforeTerminalForward();
        var pending = topology.InvokeAsync("pending-survives", timeout.Token).AsTask();
        TcpNodeClient? client = null;
        BufferBudget? previousBudget = null;
        TcpTransportOptions? options = null;
        int? previousLimit = null;
        Action<int>? releaseWrites = null;
        var reserved = 0;
        try
        {
            await topology.WaitUntilTerminalForwardAsync(timeout.Token);
            var transport = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeA);
            var acquired = await AcquireConnectionAsync(transport, timeout.Token, ThreeNodeTcpTopology.NodeB);
            var connection = acquired.Connection;
            client = acquired.Client;
            previousBudget = client.SendMemoryBudget;
            options = (TcpTransportOptions)typeof(TcpTransport).GetField("_options", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
            previousLimit = options.MaxSendPacketSize;
            if (limit == "budget") client.ConfigureMemoryBudgets(new BufferBudget(1), client.ReceiveMemoryBudget);
            else if (limit == "size") options.MaxSendPacketSize = 64;
            else if (limit == "write")
            {
                var capacity = GetWriteCapacity(client);
                releaseWrites = capacity.Release;
                while (capacity.TryAcquire()) reserved++;
            }
            var payload = new byte[128 * 1024];
            Exception? preparationFailure = limit switch
            {
                "prepare-io" => new IOException("Controlled input read failure."),
                "prepare-socket" => new SocketException((int)SocketError.ConnectionReset),
                "prepare-disposed" => new ObjectDisposedException(nameof(ThrowingReadMemory)),
                _ => null,
            };
            using var failingInput = preparationFailure is null ? null : new ThrowingReadMemory(payload.Length, preparationFailure);
            var failure = await Record.ExceptionAsync(async () =>
            {
                if (failingInput is not null)
                    _ = await new TransportBackedNodeLink(transport).AskActorAsync(ThreeNodeTcpTopology.NodeB,
                        "Unsent", "key", 1, failingInput.Buffer, cancellationToken: timeout.Token, leaseId: "unsent");
                else if (serialized)
                    _ = await new TransportBackedNodeLink(transport).AskConnectionAsync(ThreeNodeTcpTopology.NodeB,
                        "Unsent", 1, payload, TimeSpan.FromSeconds(3), timeout.Token);
                else
                    _ = await transport.AskFrameAsync(ThreeNodeTcpTopology.NodeB,
                        NodeWireProtocol.BuildFrame(MessageType.Request, "Unsent", 1, payload, MessageFlags.RequireResponse), timeout.Token);
            });
            if (preparationFailure is null)
                failure.Should().BeOfType<RpcAdmissionException>("local capacity or size rejection is not a network failure");
            else
                failure.Should().BeSameAs(preparationFailure, "input preparation failures retain their original source");
            connection.IsConnected.Should().BeTrue();
            pending.IsCompleted.Should().BeFalse("the unrelated request is still paused at its live remote handler");

            RestoreAdmission();
            topology.ResumeTerminalForward();
            (await pending.WaitAsync(timeout.Token)).Should().Be("pending-survives|node-a>node-b>node-c");
            (await topology.InvokeHealthyAsync("reused-peer", timeout.Token)).Should().Be("reused-peer|node-a>node-b");
            (await AcquireConnectionAsync(transport, timeout.Token, ThreeNodeTcpTopology.NodeB)).Connection.Should().BeSameAs(connection);
        }
        finally
        {
            RestoreAdmission();
            topology.ResumeTerminalForward();
            await Record.ExceptionAsync(async () => await pending.WaitAsync(timeout.Token));
        }

        void RestoreAdmission()
        {
            if (reserved != 0)
            {
                try { releaseWrites!(reserved); }
                catch (ObjectDisposedException) { }
                reserved = 0;
            }
            if (client is not null && previousBudget is not null)
                client.ConfigureMemoryBudgets(previousBudget, client.ReceiveMemoryBudget);
            if (options is not null) options.MaxSendPacketSize = previousLimit;
        }
    }

    [Theory]
    [InlineData("actor-ask")]
    [InlineData("actor-send")]
    [InlineData("gateway-ask")]
    [InlineData("gateway-send")]
    public async Task CallerCancellation_DoesNotReleaseSerializedFrameBeforeActualWriteEnds(string operation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var transport = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (connection, client) = await AcquireConnectionAsync(transport, timeout.Token);
        var streamField = typeof(TcpTransport).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic)!;
        using var original = (NetworkStream)streamField.GetValue(client)!;
        var socket = (Socket)typeof(TcpTransport).GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        using var stream = new ControlledWriteStream(socket);
        streamField.SetValue(client, stream);
        var initialBudget = client.SendMemoryBudget.UsedBytes;
        var requestSlots = GetField<SemaphoreSlim>(connection, "_requestSlots");
        var initialRequests = requestSlots.CurrentCount;
        var initialWrites = GetField<int>(client, "_availableWriteSlots");
        var send = InvokeAsync(new TransportBackedNodeLink(transport), operation, new byte[128 * 1024], caller.Token);
        try
        {
            await stream.Entered.Task.WaitAsync(timeout.Token);
            var expected = stream.Buffer.ToArray();
            caller.Cancel();
            if (operation == "gateway-send")
                send.IsCompleted.Should().BeFalse("a one-way send still waits for its actual write");
            else
            {
                Assert.Same(send, await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(1))));
                var failure = await Record.ExceptionAsync(async () => await send.WaitAsync(timeout.Token));
                var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(failure);
                // The gateway relay adds its own linked deadline token.
                cancelled.CancellationToken.IsCancellationRequested.Should().BeTrue();
                if (operation != "gateway-ask") cancelled.CancellationToken.Should().Be(caller.Token);
                requestSlots.CurrentCount.Should().Be(initialRequests);
            }
            client.SendMemoryBudget.UsedBytes.Should().BeGreaterThan(initialBudget);
            GetField<int>(client, "_availableWriteSlots").Should().Be(initialWrites - 1);
            stream.Buffer.ToArray().Should().Equal(expected);
            stream.Fail(new IOException("Controlled actual write failure."));
            if (operation == "gateway-send")
                (await Record.ExceptionAsync(async () => await send.WaitAsync(timeout.Token))).Should().BeOfType<IOException>();
            // RPC cancellation ends the caller's wait, while close must still drain
            // the original write before its slot and frame can be reclaimed.
            await connection.CloseAsync().WaitAsync(timeout.Token);
            client.SendMemoryBudget.UsedBytes.Should().Be(initialBudget);
            requestSlots.CurrentCount.Should().Be(initialRequests);
            GetField<int>(client, "_availableWriteSlots").Should().Be(initialWrites);
        }
        finally
        {
            stream.Fail(new IOException("Test cleanup releases the controlled write."));
            await Record.ExceptionAsync(async () => await send.WaitAsync(timeout.Token));
            await connection.CloseAsync().WaitAsync(timeout.Token);
        }
    }

    [Theory]
    [InlineData("actor-ask", "request")]
    [InlineData("actor-send", "request")]
    [InlineData("gateway-ask", "request")]
    [InlineData("actor-ask", "write")]
    [InlineData("actor-send", "write")]
    [InlineData("gateway-ask", "write")]
    [InlineData("gateway-send", "write")]
    [InlineData("actor-ask", "budget")]
    [InlineData("actor-send", "budget")]
    [InlineData("gateway-ask", "budget")]
    [InlineData("gateway-send", "budget")]
    public async Task RejectedNodeCall_DoesNotReadOrCopyPayloadBeforeAdmission(string operation, string limit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var transport = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (connection, client) = await AcquireConnectionAsync(transport, timeout.Token);
        var requestSlots = GetField<SemaphoreSlim>(connection, "_requestSlots");
        var capacity = limit == "request"
            ? (TryAcquire: (Func<bool>)(() => requestSlots.Wait(0)), Release: (Action<int>)(count => requestSlots.Release(count)))
            : GetWriteCapacity(client);
        var reserved = 0;
        var previousBudget = client.SendMemoryBudget;
        if (limit == "budget")
            client.ConfigureMemoryBudgets(new BufferBudget(1), client.ReceiveMemoryBudget);
        else
            while (capacity.TryAcquire()) reserved++;
        using var payload = new ObservedMemory(128 * 1024);
        try
        {
            var link = new TransportBackedNodeLink(transport);
            var failure = await Record.ExceptionAsync(async () =>
                await InvokeAsync(link, operation, payload.Buffer, timeout.Token).WaitAsync(timeout.Token));

            failure.Should().NotBeNull("the controlled admission capacity is exhausted");
            failure.Should().NotBeOfType<TimeoutException>("admission must fail without waiting for a remote response");
            payload.Reads.Should().Be(0, "request, write and byte admission precede payload serialization");
            client.SendMemoryBudget.UsedBytes.Should().Be(0);
        }
        finally
        {
            if (reserved != 0)
            {
                // A rejected write may already retire and dispose this connection.
                // Cleanup must not hide the payload-admission assertion above.
                try { capacity.Release(reserved); }
                catch (ObjectDisposedException) { }
            }
            client.ConfigureMemoryBudgets(previousBudget, client.ReceiveMemoryBudget);
        }
    }

    private static (Func<bool> TryAcquire, Action<int> Release) GetWriteCapacity(TcpNodeClient client)
    {
        var acquire = typeof(TcpNodeClient).GetMethod("TryAcquireWriteSlot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<bool>>(client);
        var release = typeof(TcpNodeClient).GetMethod("ReleaseWriteSlot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action>(client);
        return (acquire, count => { for (var index = 0; index < count; index++) release(); });
    }

    private static async Task InvokeAsync(TransportBackedNodeLink link, string operation,
        ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        switch (operation)
        {
            case "actor-ask":
                _ = await link.AskActorAsync(ThreeNodeTcpTopology.NodeC, "Unsent", "key", 1, payload,
                    cancellationToken: token, leaseId: "unsent");
                break;
            case "actor-send":
                await link.SendActorAsync(ThreeNodeTcpTopology.NodeC, "Unsent", "key", 1, payload,
                    cancellationToken: token, messageId: Guid.NewGuid(), leaseId: "unsent");
                break;
            case "gateway-ask":
                _ = await link.AskConnectionAsync(ThreeNodeTcpTopology.NodeC, "Unsent", 1, payload,
                    TimeSpan.FromSeconds(3), token);
                break;
            case "gateway-send":
                await link.SendToConnectionAsync(ThreeNodeTcpTopology.NodeC, "Unsent", payload, token);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static async Task<(TcpNodeTransportConnection Connection, TcpNodeClient Client)> AcquireConnectionAsync(
        TcpNodeTransport owner, CancellationToken token, string targetNodeId = ThreeNodeTcpTopology.NodeC)
    {
        var operation = typeof(TcpNodeTransport).GetMethod("GetPeerAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(owner, new object[] { targetNodeId, token })!;
        var task = (Task)operation.GetType().GetMethod("AsTask")!.Invoke(operation, null)!;
        await task.WaitAsync(token);
        var peer = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var connection = (TcpNodeTransportConnection)peer.GetType().GetProperty("Connection")!.GetValue(peer)!;
        return (connection, GetField<TcpNodeClient>(connection, "_transport"));
    }

    private static T GetField<T>(object target, string name)
        => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private sealed class ObservedMemory(int size) : MemoryManager<byte>
    {
        private readonly byte[] _bytes = new byte[size];
        public int Reads { get; private set; }
        public Memory<byte> Buffer => CreateMemory(_bytes.Length);
        public override Span<byte> GetSpan() { Reads++; return _bytes; }
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private sealed class ThrowingReadMemory(int size, Exception failure) : MemoryManager<byte>
    {
        public Memory<byte> Buffer => CreateMemory(size);
        public override Span<byte> GetSpan() => throw failure;
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private sealed class ControlledWriteStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ReadOnlyMemory<byte> Buffer { get; private set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Buffer = buffer;
            Entered.TrySetResult();
            return new(_completion.Task);
        }
        public void Fail(Exception exception) => _completion.TrySetException(exception);
    }
}
