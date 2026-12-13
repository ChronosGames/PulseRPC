using FluentAssertions;
using MemoryPack;
using PulseRPC.Clustering;
using PulseRPC.Messaging;
using PulseRPC.Server.Clustering;
using Xunit;
using Xunit.Abstractions;

namespace PulseRPC.Server.Tests.Clustering;

/// <summary>
/// 版本化 Actor 帧的发送侧分配回归：每跳晋升到 Gen1 的字节主要来自请求体在
/// Body 复制、信封序列化、byte[] 参数包装、组帧这几步里被反复复制。
/// </summary>
public sealed class NodeLinkFrameAllocationTests(ITestOutputHelper output)
{
    private const string TargetNode = "node-b";
    private const int BodySize = 1024;

    private static readonly NodeTransportCapabilities FullCapabilities = NodeWireProtocol.SupportedCapabilities;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VersionedActorFrame_MustNotCopyTheRequestBodyMoreThanOnce(bool ask)
    {
        var transport = new ReplayingTransport(FullCapabilities, responseBody: new byte[BodySize]);
        var link = new TransportBackedNodeLink(transport);
        var body = CreateBody(BodySize);

        // 预热：JIT、线程静态缓存、会话协商。
        for (var index = 0; index < 64; index++)
        {
            await InvokeAsync(link, body, ask);
        }

        var frameLength = transport.LastFrame.Length;
        const int iterations = 256;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++)
        {
            await InvokeAsync(link, body, ask);
        }

        var perCall = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)iterations;
        output.WriteLine($"ask={ask} frame={frameLength} B, allocated={perCall:F0} B/call");

        // 帧本身必须分配一次（交给传输层后由其独占）；允许再加约 1 KiB 用于信封对象、消息头、
        // 异步机制等固定开销。额外的 Body 复制、信封 byte[]、byte[] 参数包装、响应解包复制都会超出该预算。
        perCall.Should().BeLessThanOrEqualTo(frameLength + 1024,
            "the request body must be copied exactly once into the outgoing frame, and the response must not be re-copied");
    }

    [Fact]
    public async Task VersionedActorFrame_MustStayByteCompatibleWithMemoryPackByteArrayArgument()
    {
        var transport = new ReplayingTransport(FullCapabilities, responseBody: CreateBody(16));
        var link = new TransportBackedNodeLink(transport);
        var body = CreateBody(BodySize);

        var response = await link.AskActorAsync(TargetNode, "OrderHub", "order-1", 0x1234, body, "gw-1", "conn-1", leaseId: "lease-7");

        EnvelopeRelay.TryReadHeader(transport.LastFrame, out var header, out var wrapped).Should().BeTrue();
        header.Type.Should().Be(MessageType.Request);
        header.Hub.Should().Be(NodeWireProtocol.ClusterInternalHubName);
        header.MethodId.Should().Be(NodeWireProtocol.AskActorV2ProtocolId);
        header.Flags.Should().Be(MessageFlags.RequireResponse);
        header.MessageId.Should().NotBe(Guid.Empty);

        // 接收端用 byte[] Hub 参数读取：必须能原样还原信封。
        var envelopeBytes = NodeWireProtocol.ParseByteArrayResult(wrapped.Span);
        var envelope = NodeWireProtocol.ParseActorInvocation(envelopeBytes);
        envelope.WireVersion.Should().Be(NodeWireProtocol.CurrentWireVersion);
        envelope.Hub.Should().Be("OrderHub");
        envelope.Key.Should().Be("order-1");
        envelope.ProtocolId.Should().Be(0x1234);
        envelope.Body.Should().Equal(body.ToArray());
        envelope.SourceNodeId.Should().Be("gw-1");
        envelope.ReplyTo.Should().Be("conn-1");
        envelope.LeaseId.Should().Be("lease-7");
        envelope.MessageId.Should().NotBe(Guid.Empty);
        envelope.Caller.Should().BeNull();

        // 与历史实现逐字节一致：Serialize(byte[] Serialize(envelope))。
        var legacy = MemoryPackSerializer.Serialize(NodeWireProtocol.SerializeActorInvocation(envelope));
        wrapped.ToArray().Should().Equal(legacy);

        // 响应解包必须与 MemoryPack byte[] 语义一致。
        response.ToArray().Should().Equal(MemoryPackSerializer.Deserialize<byte[]>(transport.LastResponse.Span));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VersionedActorFrame_PreservesEntireLegacyFrameIncludingHeaderDefaults(bool ask)
    {
        var transport = new ReplayingTransport(FullCapabilities, responseBody: Array.Empty<byte>());
        var link = new TransportBackedNodeLink(transport);
        await InvokeAsync(link, CreateBody(BodySize + 32).AsMemory(17, BodySize), ask);

        EnvelopeRelay.TryReadHeader(transport.LastFrame, out var header, out var wrapped).Should().BeTrue();
        var envelope = NodeWireProtocol.ParseActorInvocation(NodeWireProtocol.ParseByteArrayResult(wrapped.Span));
        var legacyPayload = MemoryPackSerializer.Serialize(NodeWireProtocol.SerializeActorInvocation(envelope));
        transport.LastFrame.ToArray().Should().Equal(EnvelopeRelay.WriteFrame(header, legacyPayload),
            "the complete frame, including header timestamp/sequence defaults, must match the old writer");
    }

    [Fact]
    public async Task VersionedActorFrame_BodySliceMustBeCopiedExactly()
    {
        var transport = new ReplayingTransport(FullCapabilities, responseBody: Array.Empty<byte>());
        var link = new TransportBackedNodeLink(transport);
        var backing = CreateBody(BodySize + 64);
        var slice = new ReadOnlyMemory<byte>(backing, 17, BodySize);

        await link.SendActorAsync(TargetNode, "OrderHub", "order-2", 0x4321, slice, messageId: Guid.NewGuid());

        EnvelopeRelay.TryReadHeader(transport.LastFrame, out var header, out var wrapped).Should().BeTrue();
        header.MethodId.Should().Be(NodeWireProtocol.SendActorV2ProtocolId);
        var envelope = NodeWireProtocol.ParseActorInvocation(NodeWireProtocol.ParseByteArrayResult(wrapped.Span));
        envelope.Body.Should().Equal(slice.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(BodySize)]
    public async Task VersionedActorFrame_ResponseUnwrapMustMatchMemoryPackForEverySize(int size)
    {
        var transport = new ReplayingTransport(FullCapabilities, responseBody: CreateBody(size));
        var link = new TransportBackedNodeLink(transport);

        var response = await link.AskActorAsync(TargetNode, "OrderHub", "order-3", 0x0001, CreateBody(8));

        response.ToArray().Should().Equal(MemoryPackSerializer.Deserialize<byte[]>(transport.LastResponse.Span));
    }

    [Fact]
    public async Task VersionedActorFrame_EmptyResponsePayloadMustUnwrapToEmpty()
    {
        var transport = new ReplayingTransport(FullCapabilities, responseBody: null);
        var link = new TransportBackedNodeLink(transport);

        var response = await link.AskActorAsync(TargetNode, "OrderHub", "order-4", 0x0001, CreateBody(8));

        response.IsEmpty.Should().BeTrue();
    }

    private static ValueTask InvokeAsync(TransportBackedNodeLink link, ReadOnlyMemory<byte> body, bool ask)
        => ask
            ? Discard(link.AskActorAsync(TargetNode, "OrderHub", "order-1", 0x1234, body, leaseId: "lease-7"))
            : link.SendActorAsync(TargetNode, "OrderHub", "order-1", 0x1234, body, messageId: Guid.NewGuid(), leaseId: "lease-7");

    private static async ValueTask Discard(ValueTask<ReadOnlyMemory<byte>> task) => _ = await task;

    private static byte[] CreateBody(int size)
    {
        var body = new byte[size];
        for (var index = 0; index < body.Length; index++)
        {
            body[index] = (byte)(index * 31 + 7);
        }

        return body;
    }

    /// <summary>同步完成的版本化传输替身：记录最后一帧，返回预先用 MemoryPack 包装的 byte[] 响应。</summary>
    private sealed class ReplayingTransport : IVersionedNodeTransport
    {
        private readonly NodeTransportSession _session;
        private readonly ReadOnlyMemory<byte> _response;

        public ReplayingTransport(NodeTransportCapabilities capabilities, byte[]? responseBody)
        {
            _session = new NodeTransportSession(TargetNode, NodeWireProtocol.CurrentWireVersion, capabilities);
            _response = responseBody is null ? ReadOnlyMemory<byte>.Empty : MemoryPackSerializer.Serialize(responseBody);
        }

        public ReadOnlyMemory<byte> LastFrame { get; private set; }

        public ReadOnlyMemory<byte> LastResponse => _response;

        public ValueTask<NodeTransportSession> GetSessionAsync(string targetNodeId, CancellationToken cancellationToken = default)
            => new(_session);

        public ValueTask SendFrameAsync(string targetNodeId, ReadOnlyMemory<byte> framedPacket, CancellationToken cancellationToken = default)
        {
            LastFrame = framedPacket;
            return default;
        }

        public ValueTask<ReadOnlyMemory<byte>> AskFrameAsync(string targetNodeId, ReadOnlyMemory<byte> framedPacket, CancellationToken cancellationToken = default)
        {
            LastFrame = framedPacket;
            return new ValueTask<ReadOnlyMemory<byte>>(_response);
        }
    }
}
