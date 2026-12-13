using FluentAssertions;
using MemoryPack;
using PulseRPC.Clustering;
using PulseRPC.Gateway;
using PulseRPC.Messaging;
using PulseRPC.Server.Clustering;
using Xunit;
using Xunit.Abstractions;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class NodeLinkPayloadCopyTests(ITestOutputHelper output)
{
    private static readonly Guid MessageId = Guid.Parse("f9be789a-965c-44db-8846-9e123dc61050");

    [Theory]
    [InlineData("actor-ask")]
    [InlineData("actor-send")]
    [InlineData("gateway-ask")]
    [InlineData("gateway-send")]
    public void LegacyAndGatewayFrames_AllocateOnlyTheOwnedFramePerPayloadByte(string operation)
    {
        var transport = new CapturingTransport();
        var link = new TransportBackedNodeLink(transport);
        var small = new byte[1024 + 37].AsMemory(17, 1024);
        var large = new byte[32768 + 37].AsMemory(17, 32768);
        Measure(link, operation, small, 32);
        Measure(link, operation, large, 32);
        const int iterations = 64;
        var smallBytes = Measure(link, operation, small, iterations);
        var largeBytes = Measure(link, operation, large, iterations);
        var bytesPerPayloadByte = (largeBytes - smallBytes) / (double)(iterations * (large.Length - small.Length));
        output.WriteLine($"operation={operation}, allocation growth={bytesPerPayloadByte:F3} B/payload byte");

        bytesPerPayloadByte.Should().BeLessThanOrEqualTo(1.25,
            "the fallback transport owns one final frame; sliced input and intermediate wrappers need no new payload arrays");
    }

    [Theory]
    [InlineData("actor-ask")]
    [InlineData("actor-send")]
    [InlineData("gateway-ask")]
    [InlineData("gateway-send")]
    public void LegacyAndGatewayFrames_PreserveByteArrayWireAndIndependentFrameOwnership(string operation)
    {
        var transport = new CapturingTransport();
        var link = new TransportBackedNodeLink(transport);
        var backing = Enumerable.Range(0, 305).Select(i => (byte)i).ToArray();
        var body = backing.AsMemory(17, 256);
        Invoke(link, operation, body);
        var firstFrame = transport.LastFrame;
        var snapshot = firstFrame.ToArray();
        EnvelopeRelay.TryReadHeader(firstFrame, out var header, out var payload).Should().BeTrue();
        var expected = operation switch
        {
            "actor-ask" => MemoryPackSerializer.Serialize(("Hub", "key", (ushort)7, body.ToArray(), "source", "reply")),
            "actor-send" => MemoryPackSerializer.Serialize(("Hub", "key", (ushort)7, body.ToArray(), "source", "reply", MessageId)),
            "gateway-ask" => MemoryPackSerializer.Serialize(("connection", (ushort)7, body.ToArray(), 3000)),
            "gateway-send" => MemoryPackSerializer.Serialize(("connection", body.ToArray())),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        payload.ToArray().Should().Equal(expected);
        firstFrame.ToArray().Should().Equal(EnvelopeRelay.WriteFrame(header, expected),
            "header defaults, including the legacy zero timestamp, must remain byte-compatible");
        header.MethodId.Should().Be(operation switch
        {
            "actor-ask" => NodeWireProtocol.AskActorProtocolId,
            "actor-send" => NodeWireProtocol.SendActorProtocolId,
            "gateway-ask" => GatewayProtocolIds.RelayAskConnection,
            _ => GatewayProtocolIds.RelayPushFrame,
        });
        header.Type.Should().Be(operation.EndsWith("ask", StringComparison.Ordinal) ? MessageType.Request : MessageType.OneWay);
        header.MessageId.Should().NotBe(Guid.Empty);
        backing.AsSpan().Fill(0xCE);
        Invoke(link, operation, body);
        firstFrame.ToArray().Should().Equal(snapshot, "later serialization and input mutation must not affect an earlier outgoing frame");
    }

    private static long Measure(TransportBackedNodeLink link, string operation, ReadOnlyMemory<byte> body, int count)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++) Invoke(link, operation, body);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static void Invoke(TransportBackedNodeLink link, string operation, ReadOnlyMemory<byte> body)
    {
        if (operation == "actor-ask")
        {
            var call = link.AskActorAsync("node", "Hub", "key", 7, body, "source", "reply");
            Assert.True(call.IsCompletedSuccessfully);
            _ = call.Result;
        }
        else if (operation == "gateway-ask")
        {
            var call = link.AskConnectionAsync("node", "connection", 7, body, TimeSpan.FromSeconds(3));
            Assert.True(call.IsCompletedSuccessfully);
            _ = call.Result;
        }
        else
        {
            var call = operation == "actor-send"
                ? link.SendActorAsync("node", "Hub", "key", 7, body, "source", "reply", messageId: MessageId)
                : link.SendToConnectionAsync("node", "connection", body);
            Assert.True(call.IsCompletedSuccessfully);
            call.GetAwaiter().GetResult();
        }
    }

    private sealed class CapturingTransport : INodeTransport
    {
        private readonly ReadOnlyMemory<byte> _response = MemoryPackSerializer.Serialize(Array.Empty<byte>());
        public ReadOnlyMemory<byte> LastFrame { get; private set; }
        public ValueTask SendFrameAsync(string targetNodeId, ReadOnlyMemory<byte> framedPacket, CancellationToken cancellationToken = default)
        {
            LastFrame = framedPacket;
            return default;
        }
        public ValueTask<ReadOnlyMemory<byte>> AskFrameAsync(string targetNodeId, ReadOnlyMemory<byte> framedPacket, CancellationToken cancellationToken = default)
        {
            LastFrame = framedPacket;
            return new(_response);
        }
    }
}
