using System.IO;

namespace PulseRPC.Server.Clustering;

/// <summary>连接取消或自有网络流/socket 释放中止了节点写入；不代表调用者取消。</summary>
internal sealed class NodeConnectionWriteAbortedException(Exception innerException)
    : IOException("节点 TCP 连接关闭，写入已中止。", innerException);
