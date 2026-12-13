using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Abstractions.Transport.Security;
using PulseRPC.Shared;
using PulseRPC.Shared.Security;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Transport;

/// <summary>
/// 加密帧的序号在编码时分配，对端按序号严格校验（重放/乱序即断开）。
/// 同一条连接上并发发送者的「编码 → 入队」必须保持原子，写出顺序才与序号一致。
/// </summary>
public sealed class TcpEncryptedSendOrderingTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task ConcurrentEncryptedSends_MustReachTheWireInSequenceOrder()
    {
        await using var fixture = await EncryptedFixture.CreateAsync(blockFirstRent: true);
        var payloadA = Payload(64, 0xA1);
        var payloadB = Payload(64, 0xB2);

        // A 已分配序号 1，卡在编码之后、入队之前（帧缓冲租用处）。
        var first = Task.Run(() => fixture.Transport.SendAsync(payloadA));
        await fixture.Pool.FirstRentEntered.Task.WaitAsync(Wait);
        // B 在 A 入队前到达。若没有原子段，B 会拿到序号 2 并抢先入队写出。
        var second = Task.Run(() => fixture.Transport.SendAsync(payloadB));
        await Task.WhenAny(fixture.Stream.FirstWrite.Task, Task.Delay(250));

        fixture.Pool.ReleaseFirstRent();

        Assert.True(await first.WaitAsync(Wait));
        Assert.True(await second.WaitAsync(Wait));

        // The send pump may coalesce both frames into one write.
        var frames = ReadFrames(fixture.Stream);
        Assert.Equal(new ulong[] { 1, 2 }, frames.Select(SequenceOf));
        // 对端会话按写出顺序解码必须成功，且还原的就是 A、B。
        Assert.Equal(payloadA, DecodeBody(fixture.Peer, frames[0]));
        Assert.Equal(payloadB, DecodeBody(fixture.Peer, frames[1]));
        Assert.True(fixture.Transport.IsConnected);
    }

    [Fact]
    public async Task EncryptedSend_MustNotHoldTheOrderingSectionWhileAFrameIsBeingWritten()
    {
        // 顺序只需覆盖「编码 → 入队」；一帧在写出时阻塞，不能挡住下一帧编码入队（否则加密连接退化为串行写）。
        await using var fixture = await EncryptedFixture.CreateAsync(blockFirstRent: false, blockFirstWrite: true);
        var first = fixture.Transport.SendAsync(Payload(64, 0xA1));
        await fixture.Stream.FirstWrite.Task.WaitAsync(Wait);

        var second = fixture.Transport.SendAsync(Payload(64, 0xB2));
        await WaitUntilAsync(() => fixture.Pool.RentCount == 2);
        Assert.False(second.IsCompleted);

        fixture.Stream.ReleaseFirstWrite();
        Assert.True(await first.WaitAsync(Wait));
        Assert.True(await second.WaitAsync(Wait));
        await WaitUntilAsync(() => fixture.Stream.Writes.Count == 2);
        Assert.Equal(new ulong[] { 1, 2 }, fixture.Stream.Writes.Select(SequenceOf));
    }

    [Fact]
    public async Task CancelledQueuedEncryptedFrame_MustStillReachTheWireToAvoidSequenceGaps()
    {
        // 加密帧的序号在「编码 → 入队」原子段内分配。一旦入队，该序号已被占用；
        // 若因调用方取消而跳过写出，对端会在序号 2 处发现序号 1 缺失而断开。
        // 因此已入队的加密帧视作承诺写出：取消只影响调用方返回值，不得跳过写出。
        await using var fixture = await EncryptedFixture.CreateAsync(blockFirstRent: false, blockFirstWrite: true);
        var first = fixture.Transport.SendAsync(Payload(64, 0xA1));
        await fixture.Stream.FirstWrite.Task.WaitAsync(Wait);

        using var cancellation = new CancellationTokenSource();
        var second = fixture.Transport.SendAsync(Payload(64, 0xB2), cancellation.Token);
        await WaitUntilAsync(() => fixture.Pool.RentCount == 2);
        // 序号 2 已编码入队后再取消：必须仍按序写出，不能留下空洞。
        cancellation.Cancel();

        fixture.Stream.ReleaseFirstWrite();
        await first.WaitAsync(Wait);
        await second.WaitAsync(Wait);
        await WaitUntilAsync(() => fixture.Stream.Writes.Count == 2);

        var frames = fixture.Stream.Writes;
        Assert.Equal(new ulong[] { 1, 2 }, frames.Select(SequenceOf));
        Assert.Equal(Payload(64, 0xA1), DecodeBody(fixture.Peer, frames[0]));
        Assert.Equal(Payload(64, 0xB2), DecodeBody(fixture.Peer, frames[1]));
        Assert.True(fixture.Transport.IsConnected);
    }

    [Fact]
    public async Task ConcurrentEncryptedClientSends_MustAllArriveOverARealConnection()
    {
        // 真实握手 + 真实 socket：8 个并发发送者共用一条加密客户端连接。
        // 任一帧乱序都会让服务端拒绝解码并断开，后续帧就收不齐。
        const int senders = 8, framesPerSender = 500, total = senders * framesPerSender;
        var provider = new StaticKeyProvider();
        var options = () => new TcpTransportOptions { UseEncryption = true, EncryptionKeyProvider = provider };
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        using var listener = new PulseRPC.Server.Transport.TcpServerListener(port, options());
        using var client = new PulseRPC.Client.Transport.TcpClientTransport("encrypted-ordering-client", options());
        var received = 0;
        var allReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverDropped = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.ConnectionAccepted += (_, args) =>
        {
            args.Transport.DataReceived += (_, _) =>
            {
                if (Interlocked.Increment(ref received) == total) allReceived.TrySetResult();
            };
            args.Transport.StateChanged += (_, state) =>
            {
                if (state.CurrentState is not ConnectionState.Connected) serverDropped.TrySetResult(state.Reason);
            };
        };
        await listener.StartAsync();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback.ToString(), port);
            Assert.True(client.IsConnected);
            var payload = Payload(64, 0xEE);
            await Task.WhenAll(Enumerable.Range(0, senders).Select(_ => Task.Run(async () =>
            {
                for (var i = 0; i < framesPerSender; i++)
                    Assert.True(await client.SendAsync(payload));
            })));

            var finished = await Task.WhenAny(allReceived.Task, serverDropped.Task).WaitAsync(TimeSpan.FromSeconds(10));
            if (!ReferenceEquals(finished, allReceived.Task))
                Assert.Fail($"服务端在收齐前断开：{await serverDropped.Task}，已收 {Volatile.Read(ref received)}/{total}");
            Assert.True(client.IsConnected);
        }
        finally
        {
            await client.DisconnectAsync();
            await listener.StopAsync();
        }
    }

    private static ulong SequenceOf(byte[] frame)
        => BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(FrameHeader.Size + 6, 8));

    private static List<byte[]> ReadFrames(RecordingStream stream)
    {
        var wire = stream.Writes.SelectMany(write => write).ToArray();
        var frames = new List<byte[]>();
        for (var offset = 0; offset < wire.Length;)
        {
            var remaining = wire.AsSpan(offset);
            var header = MemoryMarshal.Read<FrameHeader>(remaining);
            Assert.True(header.IsValid && header.IsEncrypted);
            Assert.InRange(header.Length, 1, remaining.Length - FrameHeader.Size);
            var frameLength = FrameHeader.Size + header.Length;
            frames.Add(remaining[..frameLength].ToArray());
            offset += frameLength;
        }

        return frames;
    }

    private static byte[] DecodeBody(TransportWireSession peer, byte[] frame)
        => peer.Decode(frame.AsSpan(FrameHeader.Size), TransportWireSession.EncryptedFlag);

    private static byte[] Payload(int length, byte fill)
    {
        var payload = new byte[length];
        Array.Fill(payload, fill);
        return payload;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(Wait);
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    private sealed class EncryptedFixture(OrderingTransport transport, RecordingStream stream, GatedPool pool,
        TransportWireSession peer, Socket peerSocket) : IAsyncDisposable
    {
        public OrderingTransport Transport { get; } = transport;
        public RecordingStream Stream { get; } = stream;
        public GatedPool Pool { get; } = pool;
        public TransportWireSession Peer { get; } = peer;

        public static async Task<EncryptedFixture> CreateAsync(bool blockFirstRent, bool blockFirstWrite = false)
        {
            var options = new TcpTransportOptions
            {
                UseEncryption = true,
                EncryptionKeyProvider = new StaticKeyProvider(),
            };
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Socket? peerSocket = null;
            try
            {
                var connect = socket.ConnectAsync(listener.LocalEndpoint);
                peerSocket = await listener.AcceptSocketAsync();
                await connect;
                var stream = new RecordingStream(socket, blockFirstWrite);
                var pool = new GatedPool(blockFirstRent);
                var transport = new OrderingTransport(socket, stream, pool, options);
                // 本端作为服务端安装会话；用对应的客户端会话充当对端解码。
                var offer = TransportWireNegotiator.CreateClientOffer(options);
                Assert.True(transport.TryAcceptWireHandshake(TransportWireNegotiator.SerializeOffer(offer),
                    out var response, out var reason), reason);
                Assert.True(TransportWireNegotiator.TryCompleteClient(options, offer, response, out var peer, out reason), reason);
                transport.StartSender();
                return new EncryptedFixture(transport, stream, pool, peer!, peerSocket);
            }
            catch
            {
                peerSocket?.Dispose();
                socket.Dispose();
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            Pool.ReleaseFirstRent();
            Stream.ReleaseFirstWrite();
            Transport.Dispose();
            Peer.Dispose();
            peerSocket.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OrderingTransport : TcpTransport
    {
        public OrderingTransport(Socket socket, NetworkStream stream, ArrayPool<byte> pool, TcpTransportOptions options)
            : base(options, NullLogger.Instance, pool)
        {
            _socket = socket;
            _stream = stream;
            _state = ConnectionState.Connected;
        }

        public void StartSender() => StartSendTask();
        public override string Id => "encrypted-send-ordering";
    }

    /// <summary>按次序记录每次写出的字节；可选地让首次写出阻塞到放行。</summary>
    private sealed class RecordingStream(Socket socket, bool blockFirstWrite) : NetworkStream(socket, ownsSocket: false)
    {
        private readonly TaskCompletionSource<bool> _firstWriteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<byte[]> _writes = new();

        public TaskCompletionSource<bool> FirstWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<byte[]> Writes
        {
            get { lock (_writes) return _writes.ToArray(); }
        }

        public void ReleaseFirstWrite() => _firstWriteGate.TrySetResult(true);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int index;
            lock (_writes)
            {
                index = _writes.Count;
                _writes.Add(buffer.ToArray());
            }
            FirstWrite.TrySetResult(true);
            if (index == 0 && blockFirstWrite) await _firstWriteGate.Task;
        }
    }

    /// <summary>首次租用可阻塞到放行：把调用者精确停在「编码之后、入队之前」。</summary>
    private sealed class GatedPool(bool blockFirstRent) : ArrayPool<byte>
    {
        private readonly ManualResetEventSlim _firstRentGate = new(!blockFirstRent);
        private int _rentCount;

        public int RentCount => Volatile.Read(ref _rentCount);
        public TaskCompletionSource<bool> FirstRentEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseFirstRent() => _firstRentGate.Set();

        public override byte[] Rent(int minimumLength)
        {
            if (Interlocked.Increment(ref _rentCount) == 1)
            {
                FirstRentEntered.TrySetResult(true);
                _firstRentGate.Wait();
            }
            return new byte[minimumLength];
        }

        public override void Return(byte[] array, bool clearArray = false) { }
    }

    private sealed class StaticKeyProvider : ITransportEncryptionKeyProvider
    {
        private readonly TransportEncryptionKey _key = new(7, Enumerable.Repeat((byte)0x5C, 32).ToArray());
        public TransportEncryptionKey GetCurrentKey() => _key;
        public bool TryGetKey(uint keyId, out TransportEncryptionKey key)
        {
            key = _key;
            return keyId == _key.KeyId;
        }
    }
}
