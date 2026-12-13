using System.Threading.Tasks;
using PulseRPC;
using PulseRPC.Clustering;
using PulseRPC.Protocol;
using PulseRPC.Server;

namespace PulseRPC.Server.Clustering;

/// <summary>
/// 节点↔节点内部 RPC 契约 —— 由每个 PulseRPC 服务端节点提供，供其它节点经 <see cref="PulseRPC.Clustering.INodeLink"/> 调用。
/// </summary>
/// <remarks>
/// <para>
/// 服务端一侧复用现有服务端源生成管线生成骨架（<see cref="ClusterInternalHub"/> 为业务实现）。
/// 方法以 <see cref="ProtocolAttribute"/> 显式固定协议号，供外部 <see cref="PulseRPC.Clustering.INodeLink"/>
/// 实现按同一协议稳定调用。
/// </para>
/// <para>
/// 不面向业务代码；业务侧应通过 <see cref="PulseRPC.Routing.IPulseRouter"/>（Actor 地址）间接触发跨节点调用。
/// </para>
/// </remarks>
public interface IClusterInternalHub : IPulseHub
{
    /// <summary>
    /// 节点互信鉴权：校验来自 <paramref name="nodeId"/> 的凭据，通过后把当前连接标记为「节点连接」。
    /// </summary>
    [ClientFacing]
    [Protocol(NodeWireProtocol.AuthenticateProtocolId)]
    Task<bool> AuthenticateAsync(string nodeId, byte[] credential);

    /// <summary>
    /// 在节点鉴权成功后协商 node wire 版本与能力，并把结果绑定到当前物理连接。
    /// </summary>
    [Protocol(NodeWireProtocol.NegotiateProtocolId)]
    Task<byte[]> NegotiateAsync(byte[] request);

    /// <summary>版本化请求/响应 Actor 调用。</summary>
    [Protocol(NodeWireProtocol.AskActorV2ProtocolId)]
    Task<byte[]> AskActorV2Async(byte[] envelope);

    /// <summary>执行 Actor 命令并确认远端执行结果。</summary>
    [Protocol(NodeWireProtocol.SendActorV2ProtocolId)]
    Task SendActorV2Async(byte[] envelope);
}
