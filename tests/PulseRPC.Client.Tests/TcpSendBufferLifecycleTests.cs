using System.Buffers;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Client.Tests;

public sealed class TcpSendBufferLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreCancelledSend_MustNotWriteRentOrCloseConnection(bool startSender)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connect = socket.ConnectAsync(listener.LocalEndpoint);
        using var peer = await listener.AcceptSocketAsync();
        await connect;
        var pool = new TrackingArrayPool();
        var stream = new BlockingNetworkStream(socket);
        using var transport = new QueueTestTcpTransport(socket, stream, pool, new TcpTransportOptions(), startSender);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.False(await transport.SendAsync(new byte[32], cancellation.Token));
        Assert.False(stream.WriteStarted.Task.IsCompleted);
        Assert.Equal(0, pool.RentCount);
        Assert.True(transport.IsConnected);
    }

    [Fact]
    public async Task DirectSendCancellation_AfterWriteStartsMustCloseConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connect = socket.ConnectAsync(listener.LocalEndpoint);
        using var peer = await listener.AcceptSocketAsync();
        await connect;
        var stream = new BlockingNetworkStream(socket);
        using var transport = new QueueTestTcpTransport(socket, stream, ArrayPool<byte>.Shared,
            new TcpTransportOptions(), startSender: false);
        using var cancellation = new CancellationTokenSource();
        var send = transport.SendAsync(new byte[32], cancellation.Token);
        await stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        Assert.False(await send.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.False(transport.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptedSendCancellation_MustCloseSocketBeforeWriteObservesCancellation(bool startSender)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connect = socket.ConnectAsync(listener.LocalEndpoint);
        using var peer = await listener.AcceptSocketAsync();
        await connect;
        var handle = socket.SafeHandle;
        var stream = new BlockingNetworkStream(socket, honorCancellation: false);
        using var transport = new QueueTestTcpTransport(socket, stream, ArrayPool<byte>.Shared,
            new TcpTransportOptions(), startSender);
        using var cancellation = new CancellationTokenSource();
        var send = transport.SendAsync(new byte[32], cancellation.Token);
        await stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            cancellation.Cancel();
            Assert.True(handle.IsClosed);
        }
        finally
        {
            stream.ReleaseWrites();
            await send.WaitAsync(TimeSpan.FromSeconds(1));
        }
        Assert.False(await send);
        Assert.False(transport.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptedSendCancellation_MustAbortConnectionAndReleaseQueuedBuffers(bool useDeadline)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connect = socket.ConnectAsync(listener.LocalEndpoint);
        using var peer = await listener.AcceptSocketAsync();
        await connect;
        var pool = new TrackingArrayPool();
        var stream = new BlockingNetworkStream(socket);
        using var transport = new QueueTestTcpTransport(socket, stream, pool,
            new TcpTransportOptions { SendTimeout = useDeadline ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(10) });
        using var cancellation = new CancellationTokenSource();
        var send = transport.SendAsync(new byte[32], cancellation.Token);
        await stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var queued = transport.SendAsync(new byte[32]);
        if (!useDeadline) cancellation.Cancel();
        try
        {
            Assert.False(await send.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.False(await queued.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.False(transport.IsConnected);
            Assert.Equal(0, pool.OutstandingCount);
            Assert.Equal(0, pool.DuplicateReturnCount);
        }
        finally { stream.ReleaseWrites(); }
    }

    [Fact]
    public async Task SendAsync_MustCompleteOnlyAfterUnderlyingWriteFinishes()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connectTask = clientSocket.ConnectAsync(listener.LocalEndpoint);
        using var serverSocket = await listener.AcceptSocketAsync();
        await connectTask;

        var blockingStream = new BlockingNetworkStream(clientSocket);
        using var transport = new QueueTestTcpTransport(
            clientSocket,
            blockingStream,
            ArrayPool<byte>.Shared,
            new TcpTransportOptions { SendQueueCapacity = 1 });

        var send = transport.SendAsync(new byte[32]);
        await blockingStream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(send.IsCompleted);
        blockingStream.ReleaseWrites();
        Assert.True(await send.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task FullQueueCancellationAndDispose_MustReturnEveryRentedBufferExactlyOnce()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connectTask = clientSocket.ConnectAsync(listener.LocalEndpoint);
        using var serverSocket = await listener.AcceptSocketAsync();
        await connectTask;

        var pool = new TrackingArrayPool();
        var blockingStream = new BlockingNetworkStream(clientSocket);
        using var transport = new QueueTestTcpTransport(
            clientSocket,
            blockingStream,
            pool,
            new TcpTransportOptions
            {
                MaxPacketSize = 1024,
                SendQueueCapacity = 1,
            });

        var payload = new byte[128];
        var firstSend = transport.SendAsync(payload);
        await blockingStream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var secondSend = transport.SendAsync(payload);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.False(await transport.SendAsync(payload, canceled.Token));
        Assert.Equal(2, pool.RentCount);
        Assert.Equal(0, pool.ReturnCount);

        transport.Dispose();

        Assert.False(await firstSend.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(await secondSend.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(2, pool.ReturnCount);
        Assert.Equal(0, pool.DuplicateReturnCount);
        Assert.Equal(0, pool.OutstandingCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullQueueCompletion_MustReturnWaitingAndQueuedBuffersExactlyOnce(bool allowBatchBuffer)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connectTask = clientSocket.ConnectAsync(listener.LocalEndpoint);
        using var serverSocket = await listener.AcceptSocketAsync();
        await connectTask;

        var pool = new TrackingArrayPool();
        var blockingStream = new BlockingNetworkStream(clientSocket);
        using var transport = new QueueTestTcpTransport(
            clientSocket,
            blockingStream,
            pool,
            new TcpTransportOptions
            {
                MaxPacketSize = 1024,
                SendQueueCapacity = 1,
                MaxBufferedSendBytes = allowBatchBuffer ? 0 : 2 * (FrameHeader.Size + 128),
            });

        var payload = new byte[128];
        var firstSend = transport.SendAsync(payload);
        await blockingStream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var secondSend = transport.SendAsync(payload);

        var waitingSend = transport.SendAsync(payload);
        Assert.False(waitingSend.IsCompleted);
        Assert.Equal(2, pool.RentCount);

        blockingStream.ReleaseWrites();

        Assert.True(await firstSend.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(await secondSend.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(await waitingSend.WaitAsync(TimeSpan.FromSeconds(3)));
        // The second and third frames may share a fourth buffer when the budget permits coalescing.
        Assert.InRange(pool.RentCount, 3, allowBatchBuffer ? 4 : 3);
        Assert.Equal(pool.RentCount, pool.ReturnCount);
        Assert.Equal(0, pool.DuplicateReturnCount);
        Assert.Equal(0, pool.OutstandingCount);
    }

    [Fact]
    public async Task UncontendedSend_MustNotCreateATimerOrLinkedTokenSourcePerFrame()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connect = socket.ConnectAsync(listener.LocalEndpoint);
        using var peer = await listener.AcceptSocketAsync();
        await connect;
        var stream = new CompletedWriteStream(socket);
        using var transport = new QueueTestTcpTransport(socket, stream, ArrayPool<byte>.Shared, new TcpTransportOptions());
        using var cancellation = new CancellationTokenSource();
        var payload = new byte[32];
        for (var index = 0; index < 256; index++) Assert.True(await transport.SendAsync(payload, cancellation.Token));

        const int iterations = 2048;
        var before = GC.GetTotalAllocatedBytes(precise: true);
        for (var index = 0; index < iterations; index++) Assert.True(await transport.SendAsync(payload, cancellation.Token));
        var bytesPerSend = (double)(GC.GetTotalAllocatedBytes(precise: true) - before) / iterations;

        Assert.Equal(iterations + 256, stream.WriteCount);
        // Measured 979 B/frame while every send created a linked CancellationTokenSource, a timer
        // and an abort delegate; 736 B/frame with the deadline model (frame item completion,
        // owned buffer and the caller's async box remain). The budget sits just under the old cost.
        Assert.True(bytesPerSend <= 800, $"uncontended send allocates {bytesPerSend:F0} B/frame; budget is 800 B");
    }

    [Fact]
    public async Task WaitingSendCancellation_MustNotRentOrCloseConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connect = socket.ConnectAsync(listener.LocalEndpoint);
        using var peer = await listener.AcceptSocketAsync();
        await connect;
        var pool = new TrackingArrayPool();
        var stream = new BlockingNetworkStream(socket);
        using var transport = new QueueTestTcpTransport(socket, stream, pool,
            new TcpTransportOptions { SendQueueCapacity = 1 });
        var first = transport.SendAsync(new byte[32]);
        await stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = transport.SendAsync(new byte[32]);
        using var cancellation = new CancellationTokenSource();
        var waiting = transport.SendAsync(new byte[32], cancellation.Token);
        try
        {
            Assert.Equal(2, pool.RentCount);
            cancellation.Cancel();
            Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(transport.IsConnected);
        }
        finally { stream.ReleaseWrites(); }
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, pool.OutstandingCount);
        Assert.Equal(0, pool.DuplicateReturnCount);
    }

    private sealed class QueueTestTcpTransport : TcpTransport
    {
        public QueueTestTcpTransport(
            Socket socket,
            NetworkStream stream,
            ArrayPool<byte> sendBufferPool,
            TcpTransportOptions options,
            bool startSender = true)
            : base(options, NullLogger.Instance, sendBufferPool)
        {
            _socket = socket;
            _stream = stream;
            _state = ConnectionState.Connected;
            if (startSender) StartSendTask();
        }

        public override string Id => "tcp-send-buffer-test";
    }

    private sealed class BlockingNetworkStream : NetworkStream
    {
        private readonly bool _honorCancellation;

        public BlockingNetworkStream(Socket socket, bool honorCancellation = true)
            : base(socket, ownsSocket: false)
        {
            _honorCancellation = honorCancellation;
        }

        public TaskCompletionSource<bool> WriteStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource<bool> _writeGate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseWrites() => _writeGate.TrySetResult(true);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            WriteStarted.TrySetResult(true);
            await _writeGate.Task.WaitAsync(_honorCancellation ? cancellationToken : CancellationToken.None);
        }
    }

    private sealed class CompletedWriteStream : NetworkStream
    {
        private int _writeCount;

        public CompletedWriteStream(Socket socket) : base(socket, ownsSocket: false) { }

        public int WriteCount => Volatile.Read(ref _writeCount);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _writeCount);
            return cancellationToken.IsCancellationRequested
                ? ValueTask.FromCanceled(cancellationToken)
                : ValueTask.CompletedTask;
        }
    }

    private sealed class TrackingArrayPool : ArrayPool<byte>
    {
        private readonly object _syncRoot = new();
        private readonly HashSet<byte[]> _outstanding = new(ReferenceEqualityComparer.Instance);
        private int _rentCount;
        private int _returnCount;
        private int _duplicateReturnCount;

        public int RentCount => Volatile.Read(ref _rentCount);
        public int ReturnCount => Volatile.Read(ref _returnCount);
        public int DuplicateReturnCount => Volatile.Read(ref _duplicateReturnCount);

        public int OutstandingCount
        {
            get
            {
                lock (_syncRoot)
                {
                    return _outstanding.Count;
                }
            }
        }

        public override byte[] Rent(int minimumLength)
        {
            var buffer = new byte[minimumLength];
            lock (_syncRoot)
            {
                _outstanding.Add(buffer);
            }
            Interlocked.Increment(ref _rentCount);
            return buffer;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            lock (_syncRoot)
            {
                if (!_outstanding.Remove(array))
                {
                    Interlocked.Increment(ref _duplicateReturnCount);
                }
            }
            Interlocked.Increment(ref _returnCount);
        }
    }
}
