using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Client.Tests;

public sealed class TcpReceiveAllocationTests
{
    [Fact]
    public async Task SynchronousExactRead_MustNotAllocateTaskForEachFragment()
    {
        using var fixture = await ReadFixture.CreateAsync(maxRead: 128);
        var buffer = new byte[512];
        const int warmup = 128;
        const int iterations = 1024;
        long allocated = 0;
        for (var index = 0; index < warmup + iterations; index++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var read = fixture.Transport.ReadExactAsync(buffer, 0, buffer.Length);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(read.IsCompletedSuccessfully);
            Assert.True(await read);
            if (index >= warmup) allocated += bytes;
        }

        Assert.Equal((warmup + iterations) * 4, fixture.Stream.ReadCalls);
        var bytesPerRead = (double)allocated / iterations;
        Assert.True(bytesPerRead <= 32,
            $"Successful synchronous exact read allocated {bytesPerRead:F1} B; budget is 32 B.");
    }

    [Fact]
    public async Task ExactRead_MustJoinFragmentsAndRespectDestinationOffset()
    {
        using var fixture = await ReadFixture.CreateAsync(maxRead: 7);
        var buffer = Enumerable.Repeat((byte)0xCC, 64).ToArray();

        Assert.True(await fixture.Transport.ReadExactAsync(buffer, 5, 53));

        Assert.Equal(8, fixture.Stream.ReadCalls);
        for (var index = 0; index < buffer.Length; index++)
            Assert.Equal(index is >= 5 and < 58 ? (byte)(index - 5) : (byte)0xCC, buffer[index]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    public async Task ExactRead_EofMustReturnFalseWithoutOverwritingUnreadBytes(int availableBytes)
    {
        using var fixture = await ReadFixture.CreateAsync(maxRead: 7, availableBytes);
        var buffer = Enumerable.Repeat((byte)0xCC, 40).ToArray();

        Assert.False(await fixture.Transport.ReadExactAsync(buffer, 4, 31));

        for (var index = 0; index < buffer.Length; index++)
            Assert.Equal(index >= 4 && index < 4 + availableBytes ? (byte)(index - 4) : (byte)0xCC, buffer[index]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactRead_CancellationMustStopBeforeReadingAnotherFragment(bool afterFirstFragment)
    {
        using var fixture = await ReadFixture.CreateAsync(maxRead: 7);
        var buffer = Enumerable.Repeat((byte)0xCC, 32).ToArray();
        if (afterFirstFragment) fixture.Stream.AfterFirstRead = fixture.Transport.CancelRead;
        else fixture.Transport.CancelRead();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Transport.ReadExactAsync(buffer, 3, 21));

        Assert.Equal(afterFirstFragment ? 1 : 0, fixture.Stream.ReadCalls);
        for (var index = 0; index < buffer.Length; index++)
            Assert.Equal(afterFirstFragment && index is >= 3 and < 10 ? (byte)(index - 3) : (byte)0xCC, buffer[index]);
    }

    private sealed class ReadFixture(ReadTestTransport transport, ScriptedNetworkStream stream, Socket peer) : IDisposable
    {
        public ReadTestTransport Transport { get; } = transport;
        public ScriptedNetworkStream Stream { get; } = stream;

        public static async Task<ReadFixture> CreateAsync(int maxRead, int availableBytes = int.MaxValue)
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
                var stream = new ScriptedNetworkStream(socket, maxRead, availableBytes);
                return new ReadFixture(new ReadTestTransport(socket, stream), stream, peer);
            }
            catch
            {
                peer?.Dispose();
                socket.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Transport.Dispose();
            peer.Dispose();
        }
    }

    private sealed class ReadTestTransport : TcpTransport
    {
        public ReadTestTransport(Socket socket, NetworkStream stream)
            : base(new TcpTransportOptions(), NullLogger.Instance)
        {
            _socket = socket;
            _stream = stream;
            _state = ConnectionState.Connected;
        }

        public override string Id => "tcp-receive-allocation-test";
        public Task<bool> ReadExactAsync(byte[] buffer, int offset, int count)
            => ReadExactBytesAsync(buffer, offset, count);
        public void CancelRead() => _cts.Cancel();
    }

    private sealed class ScriptedNetworkStream(Socket socket, int maxRead, int availableBytes)
        : NetworkStream(socket, ownsSocket: false)
    {
        private int _position;
        private int _remaining = availableBytes;
        public int ReadCalls { get; private set; }
        public Action? AfterFirstRead { get; set; }

        // Match NetworkStream's Task overload conversion; only socket scheduling is replaced.
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(buffer.Length, Math.Min(maxRead, _remaining));
            for (var index = 0; index < count; index++) buffer.Span[index] = (byte)_position++;
            _remaining -= count;
            ReadCalls++;
            if (ReadCalls == 1) AfterFirstRead?.Invoke();
            return new ValueTask<int>(count);
        }
    }
}
