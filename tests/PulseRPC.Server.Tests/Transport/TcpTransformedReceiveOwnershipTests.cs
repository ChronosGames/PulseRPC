using System.Buffers.Binary;
using System.Buffers;
using System.Reflection;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using PulseRPC.Abstractions.Transport.Security;
using PulseRPC.Shared;
using PulseRPC.Shared.Security;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Transport;

public sealed class TcpTransformedReceiveOwnershipTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OwnedReceive_MustRetainBudgetUntilConsumerReleases_AndIsolatePublicEvent(bool compression, bool encryption)
    {
        var options = new TcpTransportOptions
        {
            UseCompression = compression, UseEncryption = encryption,
            EncryptionKeyProvider = new StaticKeyProvider(), CompressionThreshold = 16,
            ReceiveBufferSize = 32, MaxBufferedReceiveBytes = 4096
        };
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connect = socket.ConnectAsync(listener.LocalEndpoint);
        using var peer = await listener.AcceptSocketAsync();
        await connect;
        using var stream = new SynchronousFrameStream(socket, 0);
        using var transport = new ReceiveTransport(socket, stream, options);
        var offer = TransportWireNegotiator.CreateClientOffer(options);
        Assert.True(transport.TryAcceptWireHandshake(TransportWireNegotiator.SerializeOffer(offer),
            out var response, out var reason), reason);
        Assert.True(TransportWireNegotiator.TryCompleteClient(options, offer, response, out var session, out reason), reason);
        using var client = session!;
        for (var index = 1; index <= 2; index++)
        {
            var payload = Enumerable.Repeat((byte)index, 512).ToArray();
            using var encoded = client.Encode(payload);
            var frame = new byte[FrameHeader.Size + encoded.Data.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(frame, ProtocolConstants.ProtocolMagic);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(2), encoded.Data.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8), (ushort)(
                ((encoded.Flags & TransportWireSession.CompressedFlag) != 0 ? FrameHeader.FlagCompressed : 0) |
                ((encoded.Flags & TransportWireSession.EncryptedFlag) != 0 ? FrameHeader.FlagEncrypted : 0)));
            encoded.Data.CopyTo(frame, FrameHeader.Size);
            stream.Frames.Add(frame);
        }
        var receiver = new OwnedReceiver();
        var property = typeof(TcpTransport).GetProperty("OwnedDataReceived", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(property);
        property.SetValue(transport, Delegate.CreateDelegate(property.PropertyType, receiver,
            typeof(OwnedReceiver).GetMethod(nameof(OwnedReceiver.Receive))!));
        var snapshots = new List<ReadOnlyMemory<byte>>();
        transport.DataReceived += (_, e) => snapshots.Add(e.Data);
        try
        {
            await transport.ReadFrames();
            Assert.Equal(2, receiver.Owners.Count);
            Assert.Equal(1024, transport.ReceiveMemoryBudget.UsedBytes);
            for (var index = 0; index < 2; index++)
            {
                Assert.Equal(512, receiver.Payloads[index].Length);
                Assert.True(receiver.Payloads[index].Span.IndexOfAnyExcept((byte)(index + 1)) < 0);
                receiver.Owners[index].Memory.Span.Fill(0xDD);
                Assert.True(snapshots[index].Span.IndexOfAnyExcept((byte)(index + 1)) < 0);
            }
        }
        finally
        {
            foreach (var owner in receiver.Owners) owner.Dispose();
        }
        Assert.Equal(0, transport.ReceiveMemoryBudget.UsedBytes);
    }

    private sealed class OwnedReceiver
    {
        public List<IMemoryOwner<byte>> Owners { get; } = new();
        public List<ReadOnlyMemory<byte>> Payloads { get; } = new();
        public void Receive(ReadOnlyMemory<byte> data, ref IMemoryOwner<byte>? owner)
        {
            Assert.NotNull(owner);
            Owners.Add(owner);
            Payloads.Add(data);
            owner = null;
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DecodedPayload_MustBecomeTheEventBufferWithoutAnotherFullCopy(bool compression, bool encryption)
    {
        const int payloadSize = 256 * 1024;
        const int warmupFrames = 2;
        const int measuredFrames = 12;
        var provider = new StaticKeyProvider();
        var options = new TcpTransportOptions
        {
            UseCompression = compression,
            UseEncryption = encryption,
            EncryptionKeyProvider = provider,
            CompressionThreshold = 256,
            ReceiveBufferSize = 512 * 1024,
            MaxBufferedReceiveBytes = 2 * payloadSize + 64 * 1024
        };
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connect = socket.ConnectAsync(listener.LocalEndpoint);
        using var peer = await listener.AcceptSocketAsync();
        await connect;
        using var stream = new SynchronousFrameStream(socket, warmupFrames);
        using var transport = new ReceiveTransport(socket, stream, options);
        var offer = TransportWireNegotiator.CreateClientOffer(options);
        Assert.True(transport.TryAcceptWireHandshake(TransportWireNegotiator.SerializeOffer(offer),
            out var response, out var serverReason), serverReason);
        Assert.True(TransportWireNegotiator.TryCompleteClient(options, offer, response,
            out var client, out var clientReason), clientReason);
        using var clientSession = client!;
        var payload = new byte[payloadSize];
        for (var index = 0; index < warmupFrames + measuredFrames; index++)
        {
            payload.AsSpan().Fill((byte)(index + 1));
            using var encoded = clientSession.Encode(payload);
            var frame = new byte[FrameHeader.Size + encoded.Data.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(frame, ProtocolConstants.ProtocolMagic);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(2), encoded.Data.Length);
            var flags = (ushort)(((encoded.Flags & TransportWireSession.CompressedFlag) != 0 ? FrameHeader.FlagCompressed : 0) |
                ((encoded.Flags & TransportWireSession.EncryptedFlag) != 0 ? FrameHeader.FlagEncrypted : 0));
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8), flags);
            encoded.Data.CopyTo(frame, FrameHeader.Size);
            stream.Frames.Add(frame);
        }
        var received = new List<ReadOnlyMemory<byte>>(warmupFrames + measuredFrames);
        transport.DataReceived += (_, args) => received.Add(args.Data);

        // Scripted synchronous I/O keeps the actual ReceiveLoop/Decode/event path on one
        // thread. Input preparation, the permanent read block and two warmups are excluded.
        var receive = transport.ReadFrames();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - stream.AllocationStart;
        Assert.True(receive.IsCompletedSuccessfully);
        Assert.Equal(warmupFrames + measuredFrames, received.Count);
        Assert.True(stream.AllocationStart >= 0);
        var bytesPerFrame = (double)allocated / measuredFrames;
        Assert.True(bytesPerFrame < payloadSize + 32 * 1024,
            $"Transformed receive allocated {bytesPerFrame:F0} B/frame for a {payloadSize} B payload; " +
            "the decoded array must be transferred to the event instead of copied again.");
        Assert.Equal(0, transport.ReceiveMemoryBudget.UsedBytes);

        var arrays = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < received.Count; index++)
        {
            Assert.Equal(payloadSize, received[index].Length);
            Assert.True(received[index].Span.IndexOfAnyExcept((byte)(index + 1)) < 0);
            Assert.True(MemoryMarshal.TryGetArray(received[index], out var segment));
            Assert.True(arrays.Add(segment.Array!), "Published payloads must retain independent storage.");
        }
    }

    private sealed class ReceiveTransport : TcpTransport
    {
        public ReceiveTransport(Socket socket, NetworkStream stream, TcpTransportOptions options) : base(options)
        {
            _socket = socket;
            _stream = stream;
            _state = ConnectionState.Connected;
            _handshakeCompleted = true;
        }

        public override string Id => "transformed-receive-owner";
        public Task ReadFrames() => ReceiveLoopAsync();
    }

    private sealed class SynchronousFrameStream(Socket socket, int warmupFrames) : NetworkStream(socket, ownsSocket: false)
    {
        private int _index;
        private int _offset;
        public List<byte[]> Frames { get; } = new();
        public long AllocationStart { get; private set; } = -1;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_index == warmupFrames && _offset == 0 && AllocationStart < 0)
                AllocationStart = GC.GetAllocatedBytesForCurrentThread();
            if (_index == Frames.Count) return new ValueTask<int>(0);
            var frame = Frames[_index];
            var count = Math.Min(buffer.Length, frame.Length - _offset);
            frame.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            if (_offset == frame.Length)
            {
                _index++;
                _offset = 0;
            }
            return new ValueTask<int>(count);
        }
    }

    private sealed class StaticKeyProvider : ITransportEncryptionKeyProvider
    {
        private readonly TransportEncryptionKey _key = new(71, Enumerable.Repeat((byte)0x71, 32).ToArray());
        public TransportEncryptionKey GetCurrentKey() => _key;
        public bool TryGetKey(uint keyId, out TransportEncryptionKey key)
        {
            key = _key;
            return keyId == key.KeyId;
        }
    }
}
