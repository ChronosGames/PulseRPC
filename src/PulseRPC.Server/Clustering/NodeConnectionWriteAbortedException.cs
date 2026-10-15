using System.IO;

namespace PulseRPC.Server.Clustering;

/// <summary>连接自身取消令牌中止了已接纳的节点写入；不代表调用者取消或某个操作系统错误。</summary>
internal sealed class NodeConnectionWriteAbortedException(OperationCanceledException innerException)
    : IOException("节点 TCP 连接关闭，写入已中止。", innerException);
