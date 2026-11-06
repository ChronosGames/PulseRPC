using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using FluentAssertions;
using PulseRPC.Benchmark.Clustering;
using PulseRPC.Benchmark.Soak;
using PulseRPC.Clustering;
using PulseRPC.Messaging;
using PulseRPC.Server.Clustering;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

[Collection(ThreeNodeTcpEndToEndCollection.Name)]
public sealed class TcpNodeWriteCancellationTests
{
    [Fact]
    public async Task CancelledWriteWaiters_ReleaseCapacityAndDoNotBlockRemainingWriters()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (connection, client) = await AcquireConnectionAsync(owner, timeout.Token);
        using var original = GetClientField<NetworkStream>(client, "_stream");
        using var stream = new ControlledWriteStream(GetClientField<Socket>(client, "_socket"));
        SetStream(client, stream);
        var available = GetAvailableWriteSlots(client);
        var initialBudget = client.SendMemoryBudget.UsedBytes;
        var frame = NodeWireProtocol.BuildFrame(MessageType.Request, "UnsentWriteWaiterTest", 1,
            ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
        using var cancelled = new CancellationTokenSource();
        var first = client.SendNodeFrameAsync(frame, timeout.Token);
        Task<bool>[] abandoned = [];
        Task<bool>[] remaining = [];
        try
        {
            await stream.Entered.Task.WaitAsync(timeout.Token);
            abandoned = Enumerable.Range(0, 8).Select(_ => client.SendNodeFrameAsync(frame, cancelled.Token)).ToArray();
            remaining = Enumerable.Range(0, 8).Select(_ => client.SendNodeFrameAsync(frame, timeout.Token)).ToArray();
            GetAvailableWriteSlots(client).Should().Be(available - 17);
            cancelled.Cancel();
            foreach (var request in abandoned)
                (await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token)))
                    .Should().BeAssignableTo<OperationCanceledException>();

            GetAvailableWriteSlots(client).Should().Be(available - 9, "cancelled queued writes must return their admission slots");
            stream.WriteCount.Should().Be(1, "only the owner may enter the stream while its write is unfinished");
            stream.Complete();
            (await first.WaitAsync(timeout.Token)).Should().BeTrue();
            (await Task.WhenAll(remaining).WaitAsync(timeout.Token)).Should().OnlyContain(sent => sent);
            stream.WriteCount.Should().Be(9, "cancelled waiters must never reach the stream");
            GetAvailableWriteSlots(client).Should().Be(available);
            client.SendMemoryBudget.UsedBytes.Should().Be(initialBudget);
            connection.IsConnected.Should().BeTrue();
        }
        finally
        {
            cancelled.Cancel();
            stream.Complete();
            await Record.ExceptionAsync(async () =>
                await Task.WhenAll(abandoned.Concat(remaining).Prepend(first)).WaitAsync(timeout.Token));
            SetStream(client, original);
        }

        (await topology.InvokeAsync("after-cancelled-writers", timeout.Token))
            .Should().Be("after-cancelled-writers|node-a>node-b>node-c");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendFrameAsync_DisposedOwnedNetworkWrite_MustRetainProvenanceReleaseResourcesAndRecover(bool disposeStream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (connection, client) = await AcquireConnectionAsync(owner, timeout.Token);
        var availableWrites = GetAvailableWriteSlots(client);
        var initialBudget = client.SendMemoryBudget.UsedBytes;
        var connectionToken = GetClientField<CancellationTokenSource>(client, "_cts").Token;
        var stream = GetClientField<NetworkStream>(client, "_stream");
        var socket = GetClientField<Socket>(client, "_socket");
        Assert.IsType<NetworkStream>(stream);
        var executions = topology.TerminalExecutionCount;
        var frame = NodeWireProtocol.BuildFrame(MessageType.Request, "UnsentDisposedNetworkWriteTest", 1,
            ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
        var closed = false;
        using var input = new AdmittedReadMemory(frame,
            () => GetAvailableWriteSlots(client) == availableWrites - 1 &&
                client.SendMemoryBudget.UsedBytes > initialBudget,
            () =>
            {
                // Close after admission and frame allocation, before the real NetworkStream write.
                // A receiving-loop socket close does not require cancelling the connection token.
                connectionToken.IsCancellationRequested.Should().BeFalse();
                if (disposeStream) stream.Dispose();
                else socket.Dispose();
                connectionToken.IsCancellationRequested.Should().BeFalse();
                closed = true;
            });
        Exception? failure;
        try
        {
            // SendFrameAsync copies input at the actual write boundary. Ask now
            // snapshots input before waiting, so its input hook runs too early
            // to inject a failure originating from NetworkStream.WriteAsync.
            failure = await Record.ExceptionAsync(async () =>
                await connection.SendFrameAsync(input.Buffer, timeout.Token).AsTask().WaitAsync(timeout.Token));

            closed.Should().BeTrue("the test must reach an admitted write with a live frame owner");
            GetAvailableWriteSlots(client).Should().Be(availableWrites);
            client.SendMemoryBudget.UsedBytes.Should().Be(initialBudget);
        }
        finally
        {
            await connection.CloseAsync().WaitAsync(timeout.Token);
        }

        topology.TerminalExecutionCount.Should().Be(executions, "the aborted frame must not be replayed");
        (await topology.InvokeAsync("after-disposed-network-write", timeout.Token))
            .Should().Be("after-disposed-network-write|node-a>node-b>node-c");
        topology.TerminalExecutionCount.Should().Be(executions + 1);
        var aborted = Assert.IsType<NodeConnectionWriteAbortedException>(failure);
        if (disposeStream)
            Assert.IsType<ObjectDisposedException>(aborted.InnerException);
        else
            Assert.IsType<ObjectDisposedException>(Assert.IsType<IOException>(aborted.InnerException).InnerException);
        AssertOwnedWriteAttribution(aborted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposedDuringFramePreparation_MustNotBorrowNetworkWriteProvenance(bool wrapped)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (connection, client) = await AcquireConnectionAsync(owner, timeout.Token);
        var requestSlots = GetConnectionField<SemaphoreSlim>(connection, "_requestSlots");
        var availableRequests = requestSlots.CurrentCount;
        var availableWrites = GetAvailableWriteSlots(client);
        var initialBudget = client.SendMemoryBudget.UsedBytes;
        var frame = NodeWireProtocol.BuildFrame(MessageType.Request, "UnsentDisposedPreparationTest", 1,
            ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
        Exception originalFailure = new ObjectDisposedException(nameof(AdmittedReadMemory));
        if (wrapped) originalFailure = new IOException("Failure from input memory.", originalFailure);
        using var input = new AdmittedReadMemory(frame,
            () => !GetPending(connection).IsEmpty && GetAvailableWriteSlots(client) == availableWrites - 1 &&
                client.SendMemoryBudget.UsedBytes > initialBudget,
            () =>
            {
                GetClientField<Socket>(client, "_socket").Dispose();
                throw originalFailure;
            });
        try
        {
            var failure = await Record.ExceptionAsync(async () =>
                await connection.AskFrameAsync(input.Buffer, timeout.Token).AsTask().WaitAsync(timeout.Token));

            failure.Should().BeSameAs(originalFailure, "input access is outside the owned network write boundary");
            GetPending(connection).Should().BeEmpty();
            requestSlots.CurrentCount.Should().Be(availableRequests);
            GetAvailableWriteSlots(client).Should().Be(availableWrites);
            client.SendMemoryBudget.UsedBytes.Should().Be(initialBudget);
            ClassifyForward(failure!).Expected.Should().BeFalse();
        }
        finally
        {
            await connection.CloseAsync().WaitAsync(timeout.Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposedFromCustomStream_MustNotBorrowOwnedNetworkWriteProvenance(bool wrapped)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (connection, client) = await AcquireConnectionAsync(owner, timeout.Token);
        using var original = GetClientField<NetworkStream>(client, "_stream");
        using var stream = new ControlledWriteStream(GetClientField<Socket>(client, "_socket"));
        SetStream(client, stream);
        var frame = NodeWireProtocol.BuildFrame(MessageType.Request, "UnsentCustomStreamDisposedTest", 1,
            ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
        var request = connection.AskFrameAsync(frame, timeout.Token).AsTask();
        Exception originalFailure = new ObjectDisposedException(nameof(ControlledWriteStream));
        if (wrapped) originalFailure = new IOException("Failure from a custom stream.", originalFailure);
        Exception? failure;
        try
        {
            await stream.Entered.Task.WaitAsync(timeout.Token);
            var close = connection.CloseAsync();
            stream.WriteToken.IsCancellationRequested.Should().BeTrue();
            close.IsCompleted.Should().BeFalse();
            stream.Fail(originalFailure);
            failure = await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token));
        }
        finally
        {
            stream.Fail(new IOException("Test cleanup released the controlled write."));
            await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token));
            await connection.CloseAsync().WaitAsync(timeout.Token);
        }

        failure.Should().BeSameAs(originalFailure, "a closed connection cannot establish a custom stream exception's origin");
        GetPending(connection).Should().BeEmpty();
        client.SendMemoryBudget.UsedBytes.Should().Be(0);
        var decision = ClassifyForward(failure!);
        decision.Expected.Should().BeFalse();
        decision.ForwardFailure!.Value.Kind.Should().Be("unknown");
    }

    [Fact]
    public async Task OperationAbortedDuringWrite_MustPreserveFailureReleaseResourcesAndRecover()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (connection, client) = await AcquireConnectionAsync(owner, timeout.Token);
        var requestSlots = GetConnectionField<SemaphoreSlim>(connection, "_requestSlots");
        var availableRequests = requestSlots.CurrentCount;
        var availableWrites = GetAvailableWriteSlots(client);
        var initialBudget = client.SendMemoryBudget.UsedBytes;
        using var original = GetClientField<NetworkStream>(client, "_stream");
        using var stream = new ControlledWriteStream(GetClientField<Socket>(client, "_socket"));
        SetStream(client, stream);
        var executions = topology.TerminalExecutionCount;
        var frame = NodeWireProtocol.BuildFrame(MessageType.Request, "UnsentOperationAbortedTest", 1,
            ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
        var request = connection.AskFrameAsync(frame, timeout.Token).AsTask();
        var originalFailure = new IOException("Controlled aborted socket write.",
            new SocketException((int)SocketError.OperationAborted));
        Exception? failure;
        try
        {
            await stream.Entered.Task.WaitAsync(timeout.Token);
            request.IsCompleted.Should().BeFalse();
            GetPending(connection).Should().ContainSingle();
            requestSlots.CurrentCount.Should().Be(availableRequests - 1);
            GetAvailableWriteSlots(client).Should().Be(availableWrites - 1);
            client.SendMemoryBudget.UsedBytes.Should().BeGreaterThan(initialBudget,
                "the unfinished write must retain its frame capacity");

            stream.Fail(originalFailure);
            failure = await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token));

            failure.Should().BeSameAs(originalFailure, "an OS I/O abort is not a caller cancellation");
            GetPending(connection).Should().BeEmpty();
            requestSlots.CurrentCount.Should().Be(availableRequests);
            GetAvailableWriteSlots(client).Should().Be(availableWrites);
            client.SendMemoryBudget.UsedBytes.Should().Be(initialBudget);
        }
        finally
        {
            stream.Fail(new IOException("Test cleanup released the controlled write."));
            await Record.ExceptionAsync(async () => await request.WaitAsync(timeout.Token));
            await connection.CloseAsync().WaitAsync(timeout.Token);
        }

        topology.TerminalExecutionCount.Should().Be(executions, "the failed write must not be replayed");
        (await topology.InvokeAsync("after-operation-aborted", timeout.Token))
            .Should().Be("after-operation-aborted|node-a>node-b>node-c");
        topology.TerminalExecutionCount.Should().Be(executions + 1);
        var decision = ClassifyForward(failure!);
        decision.Expected.Should().BeTrue();
        decision.ForwardFailure!.Value.Kind.Should().Be("network");
    }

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
        var availableSlots = GetAvailableWriteSlots(client);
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
        GetAvailableWriteSlots(client).Should().Be(availableSlots);
        Record.Exception(() => _ = lifetime.Token).Should().BeOfType<ObjectDisposedException>();
        topology.TerminalExecutionCount.Should().Be(executions, "the controlled write sent no bytes and must never be replayed");
        (await topology.InvokeAsync("after-write-cancellation", timeout.Token))
            .Should().Be("after-write-cancellation|node-a>node-b>node-c");
        topology.TerminalExecutionCount.Should().Be(executions + 1);
        failure.Should().BeAssignableTo<IOException>()
            .Which.InnerException.Should().BeSameAs(stream.Failure, "the original owned cancellation must remain inspectable");
        AssertOwnedWriteAttribution(failure!);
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
        ClassifyForward(failure!).Expected.Should().BeFalse("a different or unrequested token cannot establish connection ownership");
        (await topology.InvokeAsync("after-unrelated-cancellation", timeout.Token))
            .Should().Be("after-unrelated-cancellation|node-a>node-b>node-c");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    public void OrdinaryIoCancellation_WithSameMessageMustNotEstablishConnectionOwnership(int wrappers, bool cancelled)
    {
        using var unrelated = new CancellationTokenSource();
        if (cancelled) unrelated.Cancel();
        Exception failure = new IOException("节点 TCP 连接关闭，写入已中止。",
            new OperationCanceledException(unrelated.Token));
        for (var i = 0; i < wrappers; i++) failure = new IOException("outer I/O", failure);

        var decision = ClassifyForward(failure);

        decision.Expected.Should().BeFalse();
        decision.ForwardFailure!.Value.Kind.Should().Be("unknown");
    }

    private static void AssertOwnedWriteAttribution(Exception failure)
    {
        // Exercise the original exception captured from a controlled production write,
        // including the exact IOException wrappers used by disconnect/reconnect paths.
        var wrapped = failure;
        for (var depth = 0; depth <= 3; depth++)
        {
            var decision = ClassifyForward(wrapped);
            decision.Expected.Should().BeTrue("this same-operation failure has a proven connection-owned write cancellation");
            decision.ForwardFailure!.Value.Kind.Should().Be("connection-write-aborted");
            wrapped = new IOException("outer I/O", wrapped);
        }
        ClassifyForward(wrapped).Expected.Should().BeFalse("wrapper inspection must remain bounded");
        for (var invalidContext = 1; invalidContext <= 5; invalidContext++)
            ClassifyForward(failure, invalidContext).Expected.Should().BeFalse("typed provenance alone cannot authorize unrelated traffic");

        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp() - 1;
        policy.BeginFault(1, "connection-reset", started, long.MaxValue);
        policy.RecordForwardFailure("42:payload", new OperationCanceledException(), default);
        policy.RecordForwardFailure("42:payload", failure, default);
        policy.Classify(new PulseRemoteException("opaque", "INTERNAL_ERROR"), false,
            "fault", 42, started, Stopwatch.GetTimestamp(), default).Expected.Should().BeFalse(
                "a later known connection close must not overwrite the first unknown failure");
    }

    private static SoakFailureDecision ClassifyForward(Exception failure, int invalidContext = 0)
    {
        var policy = new SoakFailurePolicy();
        var started = Stopwatch.GetTimestamp() - 1;
        policy.BeginFault(1, "connection-reset", started, long.MaxValue);
        if (invalidContext != 1)
            policy.RecordForwardFailure(invalidContext == 2 ? "43:payload" : "42:payload", failure, default);
        if (invalidContext == 3) started = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        var ended = invalidContext == 3 ? started + 1 : Stopwatch.GetTimestamp();
        if (invalidContext == 4) policy.EndFault(started);
        return policy.Classify(new PulseRemoteException("opaque", "INTERNAL_ERROR"),
            invalidContext == 5, "fault", 42, started, ended, default);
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

    private static int GetAvailableWriteSlots(TcpNodeClient client)
        => (int)typeof(TcpNodeClient)
            .GetField("_availableWriteSlots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;

    private static void SetStream(TcpNodeClient client, NetworkStream stream)
        => typeof(TcpTransport).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, stream);

    private sealed class AdmittedReadMemory(byte[] data, Func<bool> admitted, Action beforeRead) : MemoryManager<byte>
    {
        private Action? _beforeRead = beforeRead;
        public Memory<byte> Buffer => CreateMemory(data.Length);

        public override Span<byte> GetSpan()
        {
            if (_beforeRead is { } action && admitted())
            {
                _beforeRead = null;
                action();
            }
            return data;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private sealed class ControlledWriteStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writeCount;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<CancellationToken>? OnWrite { get; set; }
        public CancellationToken WriteToken { get; private set; }
        public Exception? Failure { get; private set; }
        public int WriteCount => Volatile.Read(ref _writeCount);

        public void Complete() => _completion.TrySetResult();

        public void Fail(Exception exception)
        {
            if (_completion.TrySetException(exception))
                Failure = exception;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _writeCount);
            WriteToken = cancellationToken;
            Entered.TrySetResult();
            OnWrite?.Invoke(cancellationToken);
            return new ValueTask(_completion.Task);
        }
    }
}
