using System;

namespace PulseRPC;

/// <summary>
/// 客户端或集群节点收到远端 RPC 错误响应时抛出的异常。
/// </summary>
/// <remarks>
/// 远端以 <see cref="PulseRPC.Messaging.MessageType.Error"/> 回传
/// <see cref="PulseRPC.Messaging.ErrorResponse"/> 后，调用端保留收到的错误代码、消息和详情。
/// 此异常表示已收到远端失败响应，不等同于本地连接超时或网络断开。
/// </remarks>
public sealed class PulseRemoteException : Exception
{
    /// <summary>
    /// 远端回传的错误代码（框架错误码或自定义错误码）。
    /// </summary>
    public string? ErrorCode { get; }

    /// <summary>
    /// 远端回传的错误详情，可能为异常类型、堆栈或自定义文本。
    /// 中间节点未启用详细错误时会清除转发的详情，因此该值可以为空。
    /// </summary>
    public string? ErrorDetails { get; }

    public PulseRemoteException(string message, string? errorCode = null, string? errorDetails = null)
        : base(message)
    {
        ErrorCode = errorCode;
        ErrorDetails = errorDetails;
    }
}
