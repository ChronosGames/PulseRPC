using System.Buffers.Binary;
using MemoryPack;
using Moq;
using PulseRPC.Client.Channels;
using PulseRPC.Messaging;
using PulseRPC.Serialization;
using PulseRPC.Shared;
using Xunit;

namespace PulseRPC.Client.Tests;

public sealed class TransportChannelReceiveAllocationTests
{
    [Fact]
    public async Task OwnedResponse_MustAvoidPayloadSizedAllocationAndSurviveLaterFrames()
    {
        var transport = new Mock<IClientTransport>();
        transport.SetupGet(value => value.Id).Returns("owned-response");
        Guid messageId = default;
        transport.Setup(value => value.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns((ReadOnlyMemory<byte> data, CancellationToken _) =>
            {
                messageId = ReadHeader(data).MessageId;
                return Task.FromResult(true);
            });
        using var channel = new TransportChannel(transport.Object, PulseRPCSerializerProvider.Instance,
            new TransportChannelOptions { HeartbeatInterval = TimeSpan.Zero });

        async Task<ReadOnlyMemory<byte>> ReceiveResponse(byte value, bool measure)
        {
            var pending = channel.InvokeHubRawAsync("GameHub", 1, new byte[] { 1 }).AsTask();
            var payload = Enumerable.Repeat(value, 64 * 1024).ToArray();
            var frame = TransportChannelDispatchTests.Frame(MessageType.Response, messageId, 1, payload);
            var args = new TransportDataEventArgs(frame, frame.Length);
            var before = GC.GetAllocatedBytesForCurrentThread();
            transport.Raise(mock => mock.DataReceived += null, args);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (measure)
                Assert.True(allocated < 8192, $"Receiving an owned 64KiB payload allocated {allocated} bytes.");
            return await pending.WaitAsync(TimeSpan.FromSeconds(2));
        }

        await ReceiveResponse(0, measure: false);
        var retained = await ReceiveResponse(42, measure: true);
        var next = await ReceiveResponse(43, measure: true);
        Assert.Equal(64 * 1024, retained.Length);
        Assert.All(retained.ToArray(), value => Assert.Equal((byte)42, value));
        Assert.All(next.ToArray(), value => Assert.Equal((byte)43, value));
    }

    [Theory]
    [InlineData(MessageType.Event)]
    [InlineData(MessageType.ReverseRequest)]
    public async Task AsyncReceiver_MustRetainOwnedPayloadAcrossAwaitAndLaterFrames(MessageType type)
    {
        var transport = new Mock<IClientTransport>();
        transport.SetupGet(value => value.Id).Returns("owned-callback");
        transport.Setup(value => value.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var channel = new TransportChannel(transport.Object, PulseRPCSerializerProvider.Instance,
            new TransportChannelOptions { HeartbeatInterval = TimeSpan.Zero });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new List<ReadOnlyMemory<byte>>();

        async ValueTask<ReadOnlyMemory<byte>> Handle(ReadOnlyMemory<byte> data, CancellationToken token)
        {
            if (received.Count == 0)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            received.Add(data);
            if (received.Count == 2) completed.TrySetResult();
            return data;
        }

        using var subscription = type == MessageType.Event
            ? channel.RegisterAsyncEventHandler(1, async (data, token) => { await Handle(data, token); })
            : channel.RegisterRequestHandler(1, Handle);
        void Receive(byte value)
        {
            var frame = TransportChannelDispatchTests.Frame(type, Guid.NewGuid(), 1,
                Enumerable.Repeat(value, 64 * 1024).ToArray());
            // A transport may reuse its input buffer after creating these owning event args.
            var args = new TransportDataEventArgs(frame.AsMemory());
            transport.Raise(mock => mock.DataReceived += null, args);
            Array.Clear(frame);
        }

        try
        {
            Receive(42);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Receive(43);
        }
        finally
        {
            release.TrySetResult();
        }
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, received.Count);
        for (var i = 0; i < received.Count; i++)
        {
            Assert.Equal(64 * 1024, received[i].Length);
            Assert.All(received[i].ToArray(), value => Assert.Equal((byte)(42 + i), value));
        }
    }

    private static MessageHeader ReadHeader(ReadOnlyMemory<byte> frame)
        => MemoryPackSerializer.Deserialize<MessageHeader>(
            frame.Span.Slice(4, BinaryPrimitives.ReadInt32LittleEndian(frame.Span)))!;
}
