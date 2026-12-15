using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using PulseRPC.Shared.Tcp;

namespace PulseRPC.Shared;

/// <summary>
/// 帮助类：在异步上下文中安全使用 <c>Span&lt;T&gt;</c>
/// 通过将 Span 操作封装在同步方法中来避免 async/await 限制
/// </summary>
internal static class AsyncSpanHelper
{
    /// <summary>
    /// 准备单独的消息头
    /// </summary>
    public static int PrepareFrameHeader(byte[] buffer, FrameHeader messageHeader)
    {
        WriteFrameHeaderSync(buffer.AsSpan(0, FrameHeader.Size), messageHeader);
        return FrameHeader.Size;
    }

    /// <summary>
    /// 异步发送小包数据的优化版本
    /// </summary>
    public static async Task<bool> SendSmallPacketAsync(
        Stream stream,
        byte[] headerBuffer,
        ReadOnlyMemory<byte> data,
        FrameHeader messageHeader,
        CancellationToken cancellationToken)
    {
        try
        {
            // 在同步上下文中准备头部数据
            var headerSize = PrepareFrameHeader(headerBuffer, messageHeader);

            // 异步发送头部
            await stream.WriteAsync(headerBuffer, 0, headerSize, cancellationToken);

            // 异步发送数据
            await stream.WriteAsync(data, cancellationToken);

            // 异步刷新
            await stream.FlushAsync(cancellationToken);

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 从缓冲区读取消息头 - 同步版本
    /// 格式: [Magic:2][Length:4][MessageId:2][Flags:2]
    /// </summary>
    public static FrameHeader ReadFrameHeaderSync(ReadOnlySpan<byte> buffer)
    {
        var magic = BinaryPrimitives.ReadUInt16LittleEndian(buffer[..2]);
        var length = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(2, 4));
        var messageId = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(6, 2));
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(8, 2));
        return new FrameHeader(magic, length, messageId, flags);
    }

    #region 同步方法

    /// <summary>
    /// 将消息头写入缓冲区 - 同步版本
    /// 格式: [Magic:2][Length:4][MessageId:2][Flags:2]
    /// </summary>
    public static void WriteFrameHeaderSync(Span<byte> buffer, FrameHeader header)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, header.Magic);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[2..], header.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[6..], header.MessageId);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[8..], header.Flags);
    }

    #endregion
}
