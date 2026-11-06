using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Client.Tests;

public sealed class TcpReceiveAdmissionTests
{
    [Fact]
    public async Task OversizedFrameAfterCompletedFrame_MustRejectBeforeReadingItsBody()
    {
        await using var fixture = await ReceiveFixture.CreateAsync(new TcpTransportOptions
        {
            RecvBufferSize = 256,
            MaxReceivePacketSize = 128,
            MaxBufferedReceiveBytes = 64
        });
        var payload = Enumerable.Repeat((byte)0x5A, 64).ToArray();
        var frames = new byte[2 * FrameHeader.Size + payload.Length + 256];
        BinaryPrimitives.WriteUInt16LittleEndian(frames, ProtocolConstants.ProtocolMagic);
        BinaryPrimitives.WriteInt32LittleEndian(frames.AsSpan(2), payload.Length);
        payload.CopyTo(frames, FrameHeader.Size);
        var next = FrameHeader.Size + payload.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(frames.AsSpan(next), ProtocolConstants.ProtocolMagic);
        BinaryPrimitives.WriteInt32LittleEndian(frames.AsSpan(next + 2), 256);
        fixture.Stream.Enqueue(frames);
        fixture.Start();
        await fixture.Transport.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(payload, Assert.Single(fixture.Received).ToArray());
        Assert.Equal(2 * FrameHeader.Size + payload.Length, fixture.Stream.ReadBytes);
        Assert.Equal(ConnectionState.Disconnected, fixture.Transport.State);
    }

    [Theory]
    [InlineData(64, 512)]
    [InlineData(1024, 64)]
    public async Task CoalescedFrames_MustKeepBoundariesAndReadEveryByteOnce(int payloadSize, int bufferSize)
    {
        await using var fixture = await ReceiveFixture.CreateAsync(new TcpTransportOptions
        {
            RecvBufferSize = bufferSize,
            MaxBufferedReceiveBytes = payloadSize,
            ReceiveBodyTimeout = TimeSpan.FromSeconds(2)
        });
        var payloads = Enumerable.Range(1, 3)
            .Select(value => Enumerable.Repeat((byte)value, payloadSize).ToArray()).ToArray();
        var frames = new byte[3 * (FrameHeader.Size + payloadSize)];
        for (var i = 0; i < payloads.Length; i++)
        {
            var offset = i * (FrameHeader.Size + payloadSize);
            BinaryPrimitives.WriteUInt16LittleEndian(frames.AsSpan(offset), ProtocolConstants.ProtocolMagic);
            BinaryPrimitives.WriteInt32LittleEndian(frames.AsSpan(offset + 2), payloadSize);
            payloads[i].CopyTo(frames, offset + FrameHeader.Size);
        }
        fixture.Stream.Enqueue(frames);
        fixture.Stream.Complete();
        fixture.Start();
        await fixture.Transport.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(payloads.Length, fixture.Received.Count);
        for (var i = 0; i < payloads.Length; i++)
            Assert.Equal(payloads[i], fixture.Received[i].ToArray());
        Assert.Equal(frames.Length, fixture.Stream.ReadBytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CompleteFrameFollowedByStalledBody_MustStillEnforceTheNextDeadline(int fragmentSize)
    {
        await using var fixture = await ReceiveFixture.CreateAsync(new TcpTransportOptions
        {
            RecvBufferSize = 16,
            MaxBufferedReceiveBytes = 128,
            ReceiveBodyTimeout = TimeSpan.FromMilliseconds(150)
        });
        var payload = Enumerable.Repeat((byte)0x5A, 128).ToArray();
        fixture.Stream.EnqueueHeader(payload.Length);
        fixture.Stream.Enqueue(payload);
        fixture.Stream.EnqueueHeader(payload.Length);
        if (fragmentSize != 0) fixture.Stream.Enqueue(new byte[fragmentSize]);

        fixture.Start();
        await fixture.Transport.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(payload, Assert.Single(fixture.Received).ToArray());
        Assert.True(fixture.Stream.ReadCancellationObserved);
        Assert.Equal(ConnectionState.Disconnected, fixture.Transport.State);
    }

    [Fact]
    public async Task BodyOverBudget_MustRejectBeforeReadingBody()
    {
        await using var fixture = await ReceiveFixture.CreateAsync(new TcpTransportOptions
        {
            RecvBufferSize = 16,
            MaxBufferedReceiveBytes = 64,
            ReceiveBodyTimeout = TimeSpan.FromSeconds(10)
        });
        fixture.Stream.EnqueueHeader(128);

        fixture.Start();
        await fixture.Transport.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, fixture.Stream.ReadCalls);
        Assert.False(fixture.Stream.BodyReadStarted.Task.IsCompleted);
        Assert.Empty(fixture.Received);
        Assert.Equal(ConnectionState.Disconnected, fixture.Transport.State);
    }

    [Fact]
    public async Task StalledBody_MustExpireAndFinishReadBeforeReceiveLoopEnds()
    {
        await using var fixture = await ReceiveFixture.CreateAsync(new TcpTransportOptions
        {
            RecvBufferSize = 16,
            MaxBufferedReceiveBytes = 512,
            ReceiveBodyTimeout = TimeSpan.FromMilliseconds(150)
        });
        fixture.Stream.EnqueueHeader(512);

        fixture.Start();
        await fixture.Stream.BodyReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await fixture.Transport.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(fixture.Stream.ReadCancellationObserved);
        Assert.Empty(fixture.Received);
        Assert.Equal(ConnectionState.Disconnected, fixture.Transport.State);
    }

    [Fact]
    public async Task BodyDeadline_MustNotRestartWhenMoreFragmentsArrive()
    {
        await using var fixture = await ReceiveFixture.CreateAsync(new TcpTransportOptions
        {
            RecvBufferSize = 16,
            MaxBufferedReceiveBytes = 4096,
            ReceiveBodyTimeout = TimeSpan.FromMilliseconds(200)
        });
        fixture.Stream.EnqueueHeader(4096);
        fixture.Stream.Enqueue(new byte[] { 1 });
        fixture.Stream.Enqueue(new byte[] { 2 });
        fixture.Stream.Enqueue(new byte[] { 3 });
        using var stopDripping = new CancellationTokenSource();

        fixture.Start();
        await fixture.Stream.BodyReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var drip = DripAsync(fixture.Stream, stopDripping.Token);
        try
        {
            await fixture.Transport.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(fixture.Stream.ReadCalls > 3);
            Assert.True(fixture.Stream.ReadCancellationObserved);
            Assert.Empty(fixture.Received);
            Assert.Equal(ConnectionState.Disconnected, fixture.Transport.State);
        }
        finally
        {
            stopDripping.Cancel();
            await drip;
        }
    }

    [Fact]
    public async Task IdleBeforeHeader_MustNotUseBodyDeadline()
    {
        await using var fixture = await ReceiveFixture.CreateAsync(new TcpTransportOptions
        {
            RecvBufferSize = 16,
            MaxBufferedReceiveBytes = 128,
            ReceiveBodyTimeout = TimeSpan.FromMilliseconds(100)
        });

        fixture.Start();
        await fixture.Stream.FirstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(TimeSpan.FromMilliseconds(350));

        Assert.False(fixture.Transport.ReceiveTask.IsCompleted);
        Assert.True(fixture.Transport.IsConnected);
        var payload = Enumerable.Repeat((byte)0xA5, 128).ToArray();
        fixture.Stream.EnqueueHeader(payload.Length);
        fixture.Stream.Enqueue(payload);
        fixture.Stream.Complete();
        await fixture.Transport.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(payload, Assert.Single(fixture.Received).ToArray());
    }

    [Fact]
    public async Task CompletedFrames_MustReleaseReceiveAdmissionAndKeepPublishedDataStable()
    {
        await using var fixture = await ReceiveFixture.CreateAsync(new TcpTransportOptions
        {
            RecvBufferSize = 16,
            MaxBufferedReceiveBytes = 128,
            ReceiveBodyTimeout = TimeSpan.FromSeconds(2)
        });
        var payloads = Enumerable.Range(1, 3)
            .Select(value => Enumerable.Repeat((byte)value, 128).ToArray()).ToArray();
        foreach (var payload in payloads)
        {
            fixture.Stream.EnqueueHeader(payload.Length);
            fixture.Stream.Enqueue(payload);
        }
        fixture.Stream.Complete();

        fixture.Start();
        await fixture.Transport.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(payloads.Length, fixture.Received.Count);
        for (var index = 0; index < payloads.Length; index++)
            Assert.Equal(payloads[index], fixture.Received[index].ToArray());
    }

    private static async Task DripAsync(ScriptedNetworkStream stream, CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(40), token);
                stream.Enqueue(new byte[] { 0x5A });
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private sealed class ReceiveFixture(ReceiveTestTransport transport, ScriptedNetworkStream stream, Socket peer)
        : IAsyncDisposable
    {
        public ReceiveTestTransport Transport { get; } = transport;
        public ScriptedNetworkStream Stream { get; } = stream;
        public List<ReadOnlyMemory<byte>> Received { get; } = new();

        public static async Task<ReceiveFixture> CreateAsync(TcpTransportOptions options)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Socket? peer = null;
            try
            {
                var connect = socket.ConnectAsync(listener.LocalEndpoint);
                peer = await listener.AcceptSocketAsync();
                await connect;
                var stream = new ScriptedNetworkStream(socket);
                return new ReceiveFixture(new ReceiveTestTransport(socket, stream, options), stream, peer);
            }
            catch
            {
                peer?.Dispose();
                socket.Dispose();
                throw;
            }
        }

        public void Start()
        {
            Transport.DataReceived += (_, args) => Received.Add(args.Data);
            Transport.Start();
        }

        public async ValueTask DisposeAsync()
        {
            Transport.CancelRead();
            try { await Transport.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2)); }
            finally
            {
                Transport.Dispose();
                peer.Dispose();
            }
        }
    }

    private sealed class ReceiveTestTransport : TcpTransport
    {
        public ReceiveTestTransport(Socket socket, NetworkStream stream, TcpTransportOptions options)
            : base(options, NullLogger.Instance)
        {
            _socket = socket;
            _stream = stream;
            _state = ConnectionState.Connected;
            _handshakeCompleted = true;
        }

        public override string Id => "tcp-receive-admission-test";
        public Task ReceiveTask => _receiveTask ?? Task.CompletedTask;
        public void Start() => _receiveTask = ReceiveLoopAsync();
        public void CancelRead() => _cts.Cancel();
    }

    private sealed class ScriptedNetworkStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        private readonly Channel<byte[]> _segments = Channel.CreateUnbounded<byte[]>();
        private ReadOnlyMemory<byte> _current;
        private int _readCalls;
        private int _readBytes;
        private int _readCancellationObserved;
        public int ReadCalls => Volatile.Read(ref _readCalls);
        public int ReadBytes => Volatile.Read(ref _readBytes);
        public bool ReadCancellationObserved => Volatile.Read(ref _readCancellationObserved) != 0;
        public TaskCompletionSource<bool> FirstReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> BodyReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void EnqueueHeader(int length)
        {
            var header = new byte[FrameHeader.Size];
            BinaryPrimitives.WriteUInt16LittleEndian(header, ProtocolConstants.ProtocolMagic);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(2), length);
            Enqueue(header);
        }

        public void Enqueue(byte[] bytes) => Assert.True(_segments.Writer.TryWrite(bytes));
        public void Complete() => _segments.Writer.TryComplete();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var calls = Interlocked.Increment(ref _readCalls);
            if (calls == 1) FirstReadStarted.TrySetResult(true);
            if (calls == 2) BodyReadStarted.TrySetResult(true);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_current.IsEmpty)
                {
                    if (!await _segments.Reader.WaitToReadAsync(cancellationToken)) return 0;
                    _current = await _segments.Reader.ReadAsync(cancellationToken);
                }
                var count = Math.Min(buffer.Length, _current.Length);
                _current[..count].CopyTo(buffer);
                _current = _current[count..];
                Interlocked.Add(ref _readBytes, count);
                return count;
            }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref _readCancellationObserved, 1);
                throw;
            }
        }
    }
}
