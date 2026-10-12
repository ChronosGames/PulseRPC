using System.Buffers.Binary;
using PulseRPC.Shared.Kcp;
using Xunit;

namespace PulseRPC.Client.Tests;

public sealed class KcpFlowControlTests
{
    private const uint ConversationId = 0x10203040;
    private const int Mss = 1400 - KcpSegmentHeader.HeaderSize;

    [Fact]
    public void Send_MessageExceedingReceiveWindow_MustRejectWithoutBlockingFollowingMessage()
    {
        using var link = new TestLink();

        Assert.Equal(-2, link.Sender.Send(new byte[200 * 1024]));
        Assert.Equal(0, link.Sender.Send(new byte[] { 42 }));
        link.Pump(1000);

        var received = new byte[1];
        Assert.Equal(1, link.Receiver.Recv(received));
        Assert.Equal(42, received[0]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(32)]
    [InlineData(128)]
    [InlineData(256)]
    public void Receive_MaximumMessage_MustCompleteWithDifferentWindowConfigurations(int receiveWindow)
    {
        using var link = new TestLink();
        Assert.Equal(0, link.Sender.SetWindowSize(32, 256));
        Assert.Equal(0, link.Receiver.SetWindowSize(32, receiveWindow));
        var payload = Enumerable.Range(0, Mss * 128).Select(i => (byte)i).ToArray();

        Assert.Equal(0, link.Sender.Send(payload));
        link.Pump(5000);

        Assert.Equal(payload.Length, link.Receiver.PeekSize());
        var received = new byte[payload.Length];
        Assert.Equal(payload.Length, link.Receiver.Recv(received));
        Assert.Equal(payload, received);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Receive_DrainingFullWindow_MustResumeSenderEvenWhenWindowUpdateIsLost(bool dropWindowUpdate)
    {
        using var link = new TestLink();
        for (var i = 0; i < 160; i++)
        {
            Assert.Equal(0, link.Sender.Send(new byte[] { (byte)i }));
        }
        link.Pump(1000);

        var received = new byte[1];
        for (var i = 0; i < 128; i++)
        {
            Assert.Equal(1, link.Receiver.Recv(received));
            Assert.Equal(i, received[0]);
        }
        Assert.Equal(-1, link.Receiver.PeekSize());
        link.DropNextWindowUpdate = dropWindowUpdate;

        link.Pump(dropWindowUpdate ? 20_000u : 1000u);

        for (var i = 128; i < 160; i++)
        {
            Assert.Equal(1, link.Receiver.Recv(received));
            Assert.Equal(i, received[0]);
        }
        Assert.False(link.DropNextWindowUpdate);
    }

    [Fact]
    public void Recv_MustMoveAlreadyAcknowledgedSegmentsFromReceiveBuffer()
    {
        using var receiver = new KcpCore(ConversationId, (_, _) => { });
        for (uint sequence = 0; sequence < 129; sequence++)
        {
            var packet = new byte[KcpSegmentHeader.HeaderSize + 1];
            BinaryPrimitives.WriteUInt32LittleEndian(packet, ConversationId);
            packet[4] = (byte)KcpCommand.Push;
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), 128);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), sequence);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(20), 1);
            packet[^1] = (byte)sequence;
            Assert.Equal(0, receiver.Input(packet));
        }

        var received = new byte[1];
        for (var i = 0; i < 129; i++)
        {
            Assert.Equal(1, receiver.Recv(received));
            Assert.Equal(i, received[0]);
        }
    }

    [Fact]
    public void Send_WithoutAcknowledgements_MustBoundQueuedAndInFlightSegments()
    {
        using var link = new TestLink();
        for (var i = 0; i < 1024; i++)
        {
            Assert.Equal(0, link.Sender.Send(new byte[] { 1 }));
        }
        link.Sender.Update(0);

        Assert.Equal(-3, link.Sender.Send(new byte[] { 2 }));

        link.Pump(1000);
        Assert.Equal(0, link.Sender.Send(new byte[] { 3 }));
    }

    [Fact]
    public void Send_QueueCapacity_MustRejectWholeMessageAndRecoverAfterAcknowledgement()
    {
        using var link = new TestLink();
        Assert.Equal(0, link.Sender.SetSendQueueCapacity(2));
        Assert.Equal(-1, link.Sender.SetSendQueueCapacity(0));
        Assert.Equal(0, link.Sender.Send(new byte[] { 1 }));
        Assert.Equal(-3, link.Sender.Send(new byte[Mss + 1]));
        Assert.Equal(0, link.Sender.Send(new byte[] { 2 }));
        link.Sender.Update(0);
        Assert.Equal(-3, link.Sender.Send(new byte[] { 3 }));

        link.Pump(1000);

        var received = new byte[1];
        Assert.Equal(1, link.Receiver.Recv(received));
        Assert.Equal(1, received[0]);
        Assert.Equal(1, link.Receiver.Recv(received));
        Assert.Equal(2, received[0]);
        Assert.Equal(-1, link.Receiver.PeekSize());
        Assert.Equal(0, link.Sender.Send(new byte[] { 3 }));
        link.Pump(1000);
        Assert.Equal(1, link.Receiver.Recv(received));
        Assert.Equal(3, received[0]);
    }

    [Fact]
    public void Input_DuplicatePushBurst_MustBoundPendingAcknowledgements()
    {
        byte[]? packet = null;
        var acknowledgements = new List<byte[]>();
        using var sender = new KcpCore(ConversationId, (buffer, size) => packet = buffer[..size]);
        using var receiver = new KcpCore(ConversationId, (buffer, size) => acknowledgements.Add(buffer[..size]));
        Assert.Equal(0, sender.Send(new byte[] { 42 }));
        sender.Update(0);
        Assert.NotNull(packet);

        for (var i = 0; i < 4096; i++)
        {
            Assert.Equal(0, receiver.Input(packet));
        }
        receiver.Update(0);

        Assert.InRange(acknowledgements.Count, 1, 128);
        var received = new byte[1];
        Assert.Equal(1, receiver.Recv(received));
        Assert.Equal(42, received[0]);
        Assert.Equal(-1, receiver.Recv(received));
    }

    [Fact]
    public void Input_AcknowledgementOverflow_MustStillRecoverThroughRetransmission()
    {
        var packets = new Queue<byte[]>();
        var acknowledgements = new Queue<byte[]>();
        using var sender = new KcpCore(ConversationId, (buffer, size) => packets.Enqueue(buffer[..size]));
        using var receiver = new KcpCore(ConversationId, (buffer, size) => acknowledgements.Enqueue(buffer[..size]));
        Assert.Equal(0, sender.NoDelay(1, 10, 2, true));
        Assert.Equal(0, receiver.NoDelay(1, 10, 2, true));
        for (var i = 0; i < 32; i++)
        {
            Assert.Equal(0, sender.Send(new byte[] { (byte)i }));
        }
        sender.Update(0);
        var initialPackets = packets.ToArray();
        packets.Clear();
        Assert.Equal(32, initialPackets.Length);

        // 丢失第 0 段，并用第 1 段的重复包占满 ACK 配额，后续乱序段仍须接收。
        for (var i = 0; i < 4096; i++)
        {
            Assert.Equal(0, receiver.Input(initialPackets[1]));
        }
        foreach (var packet in initialPackets.Skip(2))
        {
            Assert.Equal(0, receiver.Input(packet));
        }
        receiver.Update(0);
        Assert.InRange(acknowledgements.Count, 1, 128);
        while (acknowledgements.TryDequeue(out var acknowledgement))
        {
            Assert.Equal(0, sender.Input(acknowledgement));
        }

        for (uint now = 10; now < 2000; now += 10)
        {
            sender.Update(now);
            while (packets.TryDequeue(out var packet))
                Assert.Equal(0, receiver.Input(packet));
            receiver.Update(now);
            while (acknowledgements.TryDequeue(out var acknowledgement))
                Assert.Equal(0, sender.Input(acknowledgement));
        }

        var received = new byte[1];
        for (var i = 0; i < 32; i++)
        {
            Assert.Equal(1, receiver.Recv(received));
            Assert.Equal(i, received[0]);
        }
        Assert.Equal(-1, receiver.Recv(received));
        Assert.Equal(0, sender.SetSendQueueCapacity(1));
        Assert.Equal(0, sender.Send(new byte[] { 42 }));
    }

    private sealed class TestLink : IDisposable
    {
        private readonly Queue<byte[]> _senderPackets = new();
        private readonly Queue<byte[]> _receiverPackets = new();
        private uint _now;

        public KcpCore Sender { get; }
        public KcpCore Receiver { get; }
        public bool DropNextWindowUpdate { get; set; }

        public TestLink()
        {
            Sender = new KcpCore(ConversationId, (buffer, size) => _senderPackets.Enqueue(buffer[..size]));
            Receiver = new KcpCore(ConversationId, (buffer, size) => _receiverPackets.Enqueue(buffer[..size]));
            Assert.Equal(0, Sender.NoDelay(1, 10, 2, true));
            Assert.Equal(0, Receiver.NoDelay(1, 10, 2, true));
        }

        public void Pump(uint duration)
        {
            var end = _now + duration;
            for (; _now < end; _now += 10)
            {
                Sender.Update(_now);
                while (_senderPackets.TryDequeue(out var packet))
                {
                    Assert.Equal(0, Receiver.Input(packet));
                }
                Receiver.Update(_now);
                while (_receiverPackets.TryDequeue(out var packet))
                {
                    if (DropNextWindowUpdate && packet[4] == (byte)KcpCommand.WindowsResponse)
                    {
                        DropNextWindowUpdate = false;
                        continue;
                    }
                    Assert.Equal(0, Sender.Input(packet));
                }
            }
        }

        public void Dispose()
        {
            Sender.Dispose();
            Receiver.Dispose();
        }
    }
}
