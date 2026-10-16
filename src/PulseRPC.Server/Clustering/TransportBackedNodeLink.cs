using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MemoryPack;
using PulseRPC.Clustering;
using PulseRPC.Gateway;
using PulseRPC.Messaging;
using PulseRPC.Server.Contexts;
using PulseRPC.Shared.Buffers;

namespace PulseRPC.Server.Clustering;

/// <summary>
/// 基于 <see cref="INodeTransport"/> 的最小节点链路实现。
/// </summary>
/// <remarks>
/// 本实现把语义化 <see cref="INodeLink"/> 调用包装为集群内部 Hub / Gateway Relay Hub 的固定协议帧，
/// 确保远端调用经过节点鉴权门禁和 Gateway 最后一跳。具体连接复用、节点鉴权握手和收包分发由注入的
/// <see cref="INodeTransport"/> 实现承担。
/// </remarks>
public sealed class TransportBackedNodeLink : INodeLink
{
    private const NodeTransportCapabilities VersionedActorRequirements =
        NodeTransportCapabilities.VersionedActorEnvelope |
        NodeTransportCapabilities.LeaseFencing |
        NodeTransportCapabilities.HubProtocolValidation;

    private readonly INodeTransport _transport;

    /// <summary>创建基于原始帧传输的节点链路。</summary>
    public TransportBackedNodeLink(INodeTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    /// <inheritdoc/>
    public async ValueTask<ReadOnlyMemory<byte>> AskActorAsync(
        string targetNodeId,
        string hub,
        string key,
        ushort protocolId,
        ReadOnlyMemory<byte> body,
        string sourceNodeId = "",
        string replyTo = "",
        CancellationToken cancellationToken = default,
        string leaseId = "")
    {
        var session = await GetSessionAsync(targetNodeId, cancellationToken).ConfigureAwait(false);
        EnsureCallerContextCanBeForwarded(targetNodeId, session);
        if (CanUseVersionedActorProtocol(session))
        {
            var invocationId = Guid.NewGuid();
            var header = CreateHeader(MessageType.Request, NodeWireProtocol.ClusterInternalHubName,
                NodeWireProtocol.AskActorV2ProtocolId, MessageFlags.RequireResponse);
            var versionedResponse = await AskSerializedAsync(targetNodeId, header,
                (writer, budget) => WriteVersionedActorBody(writer, budget, hub, key, protocolId, body,
                    sourceNodeId, replyTo, invocationId, leaseId, session!), cancellationToken).ConfigureAwait(false);
            return UnwrapByteArrayResponse(versionedResponse);
        }

        var request = (hub, key, protocolId, body, sourceNodeId, replyTo);
        var legacyHeader = CreateHeader(MessageType.Request, NodeWireProtocol.ClusterInternalHubName,
            NodeWireProtocol.AskActorProtocolId, MessageFlags.RequireResponse);
        var response = await AskSerializedAsync(targetNodeId, legacyHeader,
            (writer, _) => MemoryPackSerializer.Serialize(writer, request), cancellationToken).ConfigureAwait(false);
        return UnwrapByteArrayResponse(response);
    }

    /// <inheritdoc/>
    public ValueTask SendActorAsync(
        string targetNodeId,
        string hub,
        string key,
        ushort protocolId,
        ReadOnlyMemory<byte> body,
        string sourceNodeId = "",
        string replyTo = "",
        CancellationToken cancellationToken = default,
        Guid messageId = default,
        string leaseId = "")
        => SendActorCoreAsync(
            targetNodeId, hub, key, protocolId, body,
            sourceNodeId, replyTo, cancellationToken, messageId, leaseId);

    private async ValueTask SendActorCoreAsync(
        string targetNodeId,
        string hub,
        string key,
        ushort protocolId,
        ReadOnlyMemory<byte> body,
        string sourceNodeId,
        string replyTo,
        CancellationToken cancellationToken,
        Guid messageId,
        string leaseId)
    {
        var session = await GetSessionAsync(targetNodeId, cancellationToken).ConfigureAwait(false);
        EnsureCallerContextCanBeForwarded(targetNodeId, session);
        if (CanUseVersionedActorProtocol(session))
        {
            var header = CreateHeader(MessageType.Request, NodeWireProtocol.ClusterInternalHubName,
                NodeWireProtocol.SendActorV2ProtocolId, MessageFlags.RequireResponse);

            // V2 Send 必须等待执行端 ACK。仅等待 socket write 不能支撑 AtLeastOnce/ExactlyOnce：
            // 对端可能在内核收包后、业务执行前崩溃。稳定 MessageId 让调用方安全重试，接收端去重。
            _ = await AskSerializedAsync(targetNodeId, header,
                (writer, budget) => WriteVersionedActorBody(writer, budget, hub, key, protocolId, body,
                    sourceNodeId, replyTo, messageId, leaseId, session!), cancellationToken).ConfigureAwait(false);
            return;
        }

        var command = (hub, key, protocolId, body, sourceNodeId, replyTo, messageId);
        var legacyHeader = CreateHeader(MessageType.OneWay, NodeWireProtocol.ClusterInternalHubName,
            NodeWireProtocol.SendActorProtocolId, MessageFlags.None);
        await SendSerializedAsync(targetNodeId, legacyHeader,
            (writer, _) => MemoryPackSerializer.Serialize(writer, command), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public ValueTask SendToConnectionAsync(
        string targetNodeId,
        string connectionId,
        ReadOnlyMemory<byte> framedPacket,
        CancellationToken cancellationToken = default)
    {
        var command = (connectionId, framedPacket);
        var header = CreateHeader(MessageType.OneWay, NodeWireProtocol.GatewayRelayHubName,
            GatewayProtocolIds.RelayPushFrame, MessageFlags.None);
        return SendSerializedAsync(targetNodeId, header,
            (writer, _) => MemoryPackSerializer.Serialize(writer, command), cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<ReadOnlyMemory<byte>> AskConnectionAsync(
        string targetNodeId,
        string connectionId,
        ushort protocolId,
        ReadOnlyMemory<byte> payload,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = timeout > TimeSpan.Zero ? new CancellationTokenSource(timeout) : null;
        using var linkedCts = timeoutCts is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var effectiveToken = linkedCts?.Token ?? cancellationToken;

        var timeoutMs = timeout > TimeSpan.Zero
            ? (int)Math.Min(timeout.TotalMilliseconds, int.MaxValue)
            : 0;
        var request = (connectionId, protocolId, payload, timeoutMs);
        var header = CreateHeader(MessageType.Request, NodeWireProtocol.GatewayRelayHubName,
            GatewayProtocolIds.RelayAskConnection, MessageFlags.RequireResponse);
        var response = await AskSerializedAsync(targetNodeId, header,
            (writer, _) => MemoryPackSerializer.Serialize(writer, request), effectiveToken).ConfigureAwait(false);
        return UnwrapByteArrayResponse(response);
    }

    private async ValueTask<NodeTransportSession?> GetSessionAsync(
        string targetNodeId,
        CancellationToken cancellationToken)
    {
        if (_transport is not IVersionedNodeTransport versionedTransport)
        {
            return null;
        }

        var session = await versionedTransport.GetSessionAsync(targetNodeId, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(session.NodeId, targetNodeId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                $"节点传输为目标 '{targetNodeId}' 返回了不匹配的已认证节点会话 '{session.NodeId}'。");
        }

        return session;
    }

    private static bool CanUseVersionedActorProtocol(NodeTransportSession? session)
        => session is not null
           && session.WireVersion == NodeWireProtocol.CurrentWireVersion
           && session.Supports(VersionedActorRequirements);

    private static void EnsureCallerContextCanBeForwarded(
        string targetNodeId,
        NodeTransportSession? session)
    {
        if (PulseContext.Current?.SourceType != CallSourceType.ExternalUser)
        {
            return;
        }

        if (!CanUseVersionedActorProtocol(session) ||
            !session!.Supports(NodeTransportCapabilities.ClaimsPrincipal))
        {
            throw new InvalidOperationException(
                $"目标节点 '{targetNodeId}' 未协商 ClaimsPrincipal 版本化转发能力；拒绝把外部用户调用静默降级为匿名 legacy 调用。");
        }
    }

    private static NodeActorInvocationEnvelope CreateActorEnvelope(
        string hub,
        string key,
        ushort protocolId,
        byte[] body,
        string sourceNodeId,
        string replyTo,
        Guid messageId,
        string leaseId,
        NodeTransportSession session)
    {
        var context = PulseContext.Current;
        return new NodeActorInvocationEnvelope
        {
            WireVersion = NodeWireProtocol.CurrentWireVersion,
            Hub = hub ?? string.Empty,
            Key = key ?? string.Empty,
            ProtocolId = protocolId,
            Body = body,
            SourceNodeId = sourceNodeId ?? string.Empty,
            ReplyTo = replyTo ?? string.Empty,
            MessageId = messageId,
            LeaseId = leaseId ?? string.Empty,
            Caller = context?.SourceType == CallSourceType.ExternalUser &&
                     session.Supports(NodeTransportCapabilities.ClaimsPrincipal)
                ? ForwardCaller(context)
                : null,
        };
    }

    // 模板派生或上游转发的上下文共享一份快照；其他上下文按请求捕获。
    private static NodeCallerContextSnapshot ForwardCaller(IPulseContext context)
        => context is PulseContextData { Identity: CallerIdentity identity }
            ? identity.GetForwardSnapshot(context)
            : CaptureCaller(context);

    internal static NodeCallerContextSnapshot CaptureCaller(IPulseContext context)
    {
        var identities = context.User?.Identities
            .Select(identity => new NodeClaimsIdentitySnapshot
            {
                AuthenticationType = identity.AuthenticationType,
                NameClaimType = identity.NameClaimType,
                RoleClaimType = identity.RoleClaimType,
                Claims = identity.Claims.Select(claim =>
                {
                    var snapshot = new NodeClaimSnapshot
                    {
                        Type = claim.Type,
                        Value = claim.Value,
                        ValueType = claim.ValueType,
                        Issuer = claim.Issuer,
                        OriginalIssuer = claim.OriginalIssuer,
                    };
                    foreach (var property in claim.Properties)
                    {
                        snapshot.Properties[property.Key] = property.Value;
                    }

                    return snapshot;
                }).ToArray(),
            })
            .ToArray() ?? Array.Empty<NodeClaimsIdentitySnapshot>();

        return new NodeCallerContextSnapshot
        {
            UserId = context.UserId,
            CallerId = context.CallerId,
            Permissions = context.Permissions.ToArray(),
            Roles = context.Roles.ToArray(),
            ExpiresAtUtcTicks = context.ExpiresAt?.ToUniversalTime().Ticks,
            Identities = identities,
        };
    }

    private static MessageHeader CreateHeader(MessageType type, string hub, ushort protocolId, MessageFlags flags)
        // Match NodeWireProtocol.BuildFrame's normalized header (zero timestamp/sequence).
        => new() { Type = type, ServiceName = hub, MessageId = Guid.NewGuid(), ProtocolId = protocolId, Flags = flags };

    private ValueTask<ReadOnlyMemory<byte>> AskSerializedAsync(string targetNodeId, MessageHeader header,
        Action<BoundedBufferWriter, BufferBudget> writeBody, CancellationToken cancellationToken)
    {
        if (_transport is TcpNodeTransport tcp)
            return tcp.AskSerializedFrameAsync(targetNodeId, header,
                (writer, budget) => WriteFrame(writer, budget, header, writeBody), cancellationToken);
        return _transport.AskFrameAsync(targetNodeId, BuildOwnedFrame(header, writeBody), cancellationToken);
    }

    private ValueTask SendSerializedAsync(string targetNodeId, MessageHeader header,
        Action<BoundedBufferWriter, BufferBudget> writeBody, CancellationToken cancellationToken)
    {
        if (_transport is TcpNodeTransport tcp)
            return tcp.SendSerializedFrameAsync(targetNodeId,
                (writer, budget) => WriteFrame(writer, budget, header, writeBody), cancellationToken);
        return _transport.SendFrameAsync(targetNodeId, BuildOwnedFrame(header, writeBody), cancellationToken);
    }

    private static byte[] BuildOwnedFrame(MessageHeader header, Action<BoundedBufferWriter, BufferBudget> writeBody)
    {
        // External transports retain the existing independently owned byte[] contract.
        var budget = new BufferBudget(0);
        using var writer = new BoundedBufferWriter(int.MaxValue, budget, pool: ArrayPool<byte>.Shared);
        WriteFrame(writer, budget, header, writeBody);
        return writer.WrittenSpan.ToArray();
    }

    private static void WriteFrame(BoundedBufferWriter writer, BufferBudget budget, MessageHeader header,
        Action<BoundedBufferWriter, BufferBudget> writeBody)
    {
        writer.GetSpan(sizeof(int));
        writer.Advance(sizeof(int));
        MemoryPackSerializer.Serialize(writer, header);
        BinaryPrimitives.WriteInt32LittleEndian(writer.WrittenSpan, writer.WrittenCount - sizeof(int));
        writeBody(writer, budget);
    }

    private void WriteVersionedActorBody(BoundedBufferWriter writer, BufferBudget budget,
        string hub, string key, ushort protocolId, ReadOnlyMemory<byte> body, string sourceNodeId,
        string replyTo, Guid messageId, string leaseId, NodeTransportSession session)
    {
        if (_transport is TcpNodeTransport tcp && body.Length > tcp.MaxSendPacketSize)
            throw new BufferLimitExceededException();
        // Keep the published version-tolerant formatter. Only sliced/non-array input
        // needs an exact temporary array, charged alongside the final frame capacity.
        OwnedBuffer? temporaryBody = null;
        try
        {
            byte[] array;
            if (MemoryMarshal.TryGetArray(body, out var segment) && segment.Array is { } backing &&
                segment.Offset == 0 && segment.Count == backing.Length)
                array = backing;
            else
            {
                temporaryBody = OwnedBuffer.Rent(body.Length, budget);
                body.Span.CopyTo(temporaryBody.Memory.Span);
                array = temporaryBody.Array;
            }
            var envelope = CreateActorEnvelope(hub, key, protocolId, array, sourceNodeId, replyTo,
                messageId, leaseId, session);
            var prefix = writer.WrittenCount;
            writer.GetSpan(sizeof(int));
            writer.Advance(sizeof(int));
            MemoryPackSerializer.Serialize(writer, envelope);
            BinaryPrimitives.WriteInt32LittleEndian(writer.WrittenSpan[prefix..], writer.WrittenCount - prefix - sizeof(int));
        }
        finally { temporaryBody?.Dispose(); }
    }

    /// <summary>
    /// 远端 Hub 的 <c>byte[]</c> 返回值在响应 payload 中编码为 <c>[int32 小端长度][原始字节]</c>。
    /// 节点传输返回的响应内存由调用方独占（见 <see cref="PulseRPC.Shared.TransportDataEventArgs"/>），
    /// 直接切片即可；格式不符时回退到 MemoryPack 以保留原有校验与异常语义。
    /// </summary>
    private static ReadOnlyMemory<byte> UnwrapByteArrayResponse(ReadOnlyMemory<byte> response)
    {
        if (response.IsEmpty)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        var span = response.Span;
        if (span.Length >= sizeof(int))
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(span);
            if (length == MemoryPackCode.NullCollection)
            {
                return ReadOnlyMemory<byte>.Empty;
            }

            if (length >= 0 && span.Length == sizeof(int) + length)
            {
                return response.Slice(sizeof(int), length);
            }
        }

        return MemoryPackSerializer.Deserialize<byte[]>(span) ?? Array.Empty<byte>();
    }

}
