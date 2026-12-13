using System.Collections.Generic;
using System.Threading.Tasks;
using System.Security.Cryptography;
using PulseRPC.Abstractions.Transport.Security;

namespace PulseRPC.Shared;

/// <summary>
/// 传输选项
/// </summary>
public abstract class TransportOptions
{
    /// <summary>
    /// 读取缓冲区大小
    /// </summary>
    public int RecvBufferSize { get; set; } = 8192;

    /// <summary>
    /// 写入缓冲区大小
    /// </summary>
    public int SendBufferSize { get; set; } = 8192;

    /// <summary>
    /// 连接超时 (毫秒)
    /// </summary>
    public int ConnectionTimeout { get; set; } = 5000;

    /// <summary>
    /// 握手重试次数
    /// </summary>
    public int HandshakeRetryCount { get; set; } = 3;

    /// <summary>
    /// 单次握手超时 (毫秒)
    /// </summary>
    public int HandshakeTimeout { get; set; } = 2000;

    /// <summary>
    /// 是否启用网络诊断
    /// </summary>
    public bool EnableNetworkDiagnostics { get; set; } = true;

    /// <summary>
    /// UDP接收超时 (毫秒)
    /// </summary>
    public int UdpReceiveTimeout { get; set; } = 1000;

    /// <summary>
    /// 无延迟模式
    /// 0: 默认，正常模式，有延迟
    /// 1: 无延迟模式，适用于交互性强，实时性高的场景
    /// </summary>
    public bool NoDelay { get; set; } = true;

    /// <summary>
    /// 是否启用自动重连
    /// </summary>
    public bool AutoReconnect { get; set; } = false;

    /// <summary>
    /// 重连间隔 (毫秒)
    /// </summary>
    public int ReconnectInterval { get; set; } = 5000;

    /// <summary>
    /// 最大重连次数 (0表示无限)
    /// </summary>
    public int MaxReconnectAttempts { get; set; } = 3;

    /// <summary>
    /// 是否启用保活 (TCP)
    /// </summary>
    public bool KeepAlive { get; set; } = true;

    /// <summary>
    /// 保活间隔 (毫秒) (TCP)
    /// </summary>
    [Obsolete("内置 TCP 传输当前仅启用系统 KeepAlive；自定义 keepalive 间隔尚未实现。")]
    public int KeepAliveInterval { get; set; } = 30000;

    /// <summary>
    /// 是否使用压缩
    /// </summary>
    public bool UseCompression { get; set; } = false;

    /// <summary>
    /// Brotli 压缩阈值。仅当原始消息达到该长度且压缩后确实更小时才压缩。
    /// 握手双方取较大值作为本次连接的固定阈值。
    /// </summary>
    public int CompressionThreshold { get; set; } = 1024;

    /// <summary>
    /// 是否使用加密
    /// </summary>
    public bool UseEncryption { get; set; } = false;

    /// <summary>
    /// AES-256-GCM 密钥来源。启用 <see cref="UseEncryption"/> 时必须设置。
    /// </summary>
    public ITransportEncryptionKeyProvider? EncryptionKeyProvider { get; set; }

    /// <summary>
    /// 单个消息帧允许的最大字节数（消息体长度上限）。
    /// 接收端据此校验帧长度，超过则视为非法并断开连接，用于防御异常/恶意超大帧。
    /// 发送端超过该上限的消息将被拒绝发送。
    /// 默认 4 MB，可按业务需要调大。
    /// </summary>
    public int MaxPacketSize { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// 小包阈值
    /// </summary>
    /// <remarks>
    /// 已废弃：传输层不再进行应用层分片，所有消息以单帧收发（受 <see cref="MaxPacketSize"/> 约束）。
    /// 保留仅为兼容旧配置，不再影响 framing 行为。
    /// </remarks>
    [Obsolete("传输层不再支持应用层分片；此选项不再影响 framing 行为。")]
    public int SmallPacketThreshold { get; set; } = 64 * 1024;

    /// <summary>
    /// 分块大小
    /// </summary>
    /// <remarks>
    /// 已废弃：传输层不再进行应用层分片。保留仅为兼容旧配置，不再影响 framing 行为。
    /// </remarks>
    [Obsolete("传输层不再支持应用层分片；此选项不再影响 framing 行为。")]
    public int ChunkSize { get; set; } = 32 * 1024;
}

/// <summary>
/// TCP传输配置
/// </summary>
public class TcpTransportOptions : TransportOptions
{
    /// <summary>
    /// 发送的原始消息体字节数上限，不含 TCP 帧头及压缩、加密开销。
    /// 必须为正值；未设置时沿用 <see cref="TransportOptions.MaxPacketSize"/>。
    /// </summary>
    public int? MaxSendPacketSize { get; set; }

    /// <summary>
    /// 接收的原始消息体字节数上限，不含 TCP 帧头及压缩、加密开销。
    /// 必须为正值；未设置时沿用 <see cref="TransportOptions.MaxPacketSize"/>。
    /// </summary>
    public int? MaxReceivePacketSize { get; set; }

    /// <summary>
    /// 每连接的托管读取缓冲区字节数，不改变 socket 接收缓冲区。
    /// 必须为正值；未设置时沿用 <see cref="TransportOptions.RecvBufferSize"/>。
    /// </summary>
    public int? ReceiveBufferSize { get; set; }

    /// <summary>
    /// TCP 活跃发送缓冲区的实际容量字节数上限，覆盖准备、排队和发送。
    /// 独立客户端按实例限制；服务端同一 listener 的连接共享额度，不跨 runtime。
    /// 默认 0 表示不另设字节上限；不包含闲置缓存、业务对象及用户持有的内存。
    /// </summary>
    public long MaxBufferedSendBytes { get; set; }

    /// <summary>
    /// TCP 组帧、解码以及内部异步消费者持有的接收缓冲区实际容量字节数上限。
    /// 独立客户端按实例限制；服务端同一 listener 的连接共享额度，不跨 runtime。
    /// 默认 0 表示不另设字节上限；不包含常驻读取块、闲置缓存、业务对象及移交给用户的内存。
    /// </summary>
    public long MaxBufferedReceiveBytes { get; set; }

    /// <summary>
    /// 从读到完整合法帧头至读完正文的绝对期限，必须为正值，默认 30 秒。
    /// 不限制尚未收到消息的空闲连接，分片到达不会重置期限。
    /// </summary>
    public TimeSpan ReceiveBodyTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 从入队到网络写入完成的发送期限。超时或已接受发送的取消会关闭连接，避免半帧继续发送。
    /// 必须为正值，默认 10 秒。
    /// </summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 连接超时时间
    /// </summary>
    [Obsolete("使用 TransportOptions.ConnectionTimeout（毫秒）；此重复选项不再参与连接。")]
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Socket LingerState
    /// </summary>
    public bool EnableLinger { get; set; } = false;

    /// <summary>
    /// Linger超时时间
    /// </summary>
    public int LingerTime { get; set; } = 0;

    /// <summary>
    /// 发送队列容量（用于高并发发送优化）
    /// 默认 1024。准备、排队及正在写入的帧最多为此值加一；额外等待准入的调用最多为此值，超过则返回 false。
    /// </summary>
    public int SendQueueCapacity { get; set; } = 1024;
}

/// <summary>
/// KCP传输配置
/// </summary>
public class KcpTransportOptions : TransportOptions
{
    /// <summary>
    /// KCP会话ID。默认每份配置独立随机生成；显式设置时必须避免同一监听器上的活跃会话冲突。
    /// </summary>
    public uint ConversationId { get; set; } = CreateConversationId();

    private static uint CreateConversationId()
    {
        Span<byte> bytes = stackalloc byte[4];
        uint id;
        do
        {
            RandomNumberGenerator.Fill(bytes);
            id = BitConverter.ToUInt32(bytes);
        } while (id is 0 or uint.MaxValue);
        return id;
    }

    /// <summary>
    /// 内部更新间隔(毫秒)
    /// 越小，更新频率越高，性能消耗越大
    /// </summary>
    public int Interval { get; set; } = 10;

    /// <summary>
    /// 快速重传门限
    /// 2表示重传一次，收到2次ack未得到响应将会重传
    /// </summary>
    public int Resend { get; set; } = 2;

    /// <summary>
    /// 是否关闭拥塞控制
    /// false: 不关闭拥塞控制
    /// true: 关闭拥塞控制，适用于高带宽低延迟网络
    /// </summary>
    public bool DisableFlowControl { get; set; } = true;

    /// <summary>
    /// 发送窗口大小
    /// </summary>
    public int SendWindow { get; set; } = 32;

    /// <summary>
    /// 接收窗口大小
    /// </summary>
    /// <remarks>有效接收窗口至少为 128 个分片，以保证支持的单条消息能够完整接收。</remarks>
    public int RecvWindow { get; set; } = 128;

    /// <summary>
    /// 待发送与未确认分片的总容量，必须为正数。达到上限后 SendAsync 返回 false。
    /// </summary>
    /// <remarks>内置 MTU 为 1400，每分片载荷最多 1376 字节；该限制同时约束慢连接的消息积压。</remarks>
    public int SendQueueCapacity { get; set; } = 1024;
}
