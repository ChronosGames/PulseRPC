using PulseRPC.Shared;

namespace PulseRPC.Server;

/// <summary>
/// 传输通道配置
/// </summary>
public class TransportChannelConfiguration
{
    /// <summary>
    /// 通道名称
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// 传输类型
    /// </summary>
    public TransportType Type { get; set; }

    /// <summary>
    /// 监听端口
    /// </summary>
    public int Port { get; set; }

    /// <summary>监听地址。默认所有 IPv4 接口；TLS sidecar 后端应显式使用 loopback。</summary>
    public System.Net.IPAddress ListenAddress { get; set; } = System.Net.IPAddress.Any;

    /// <summary>
    /// 传输选项
    /// </summary>
    public TransportOptions? Options { get; set; }

    /// <summary>
    /// 是否为默认传输
    /// </summary>
    public bool IsDefault { get; set; } = false;

    /// <summary>
    /// 创建TCP传输配置
    /// </summary>
    public static TransportChannelConfiguration Tcp(string name, int port, TransportOptions? options = null, bool isDefault = false) =>
        new()
        {
            Name = name,
            Type = TransportType.TCP,
            Port = port,
            Options = options,
            IsDefault = isDefault
        };

    /// <summary>
    /// 创建KCP传输配置
    /// </summary>
    public static TransportChannelConfiguration Kcp(string name, int port, TransportOptions? options = null, bool isDefault = false) =>
        new()
        {
            Name = name,
            Type = TransportType.KCP,
            Port = port,
            Options = options,
            IsDefault = isDefault
        };
}
