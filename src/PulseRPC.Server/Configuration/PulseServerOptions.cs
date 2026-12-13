using PulseRPC.Shared;

namespace PulseRPC.Server.Configuration;

/// <summary>
/// Configuration options for <see cref="PulseServer"/>.
/// </summary>
public sealed class PulseServerOptions
{
    // === Transport Configuration ===

    /// <summary>
    /// List of transport configurations.
    /// At least one transport must be configured, and exactly one must be marked as default.
    /// </summary>
    public List<TransportChannelConfiguration> Transports { get; set; } = new();

    // === Message Engine Configuration ===

    /// <summary>
    /// Fixed number of message worker shards. Each connection is assigned to one shard for its lifetime.
    /// </summary>
    public int MessageWorkerShardCount { get; set; } = Math.Max(1, Environment.ProcessorCount);

    /// <summary>
    /// Maximum number of queued messages in each worker shard.
    /// </summary>
    public int MessageQueueCapacityPerShard { get; set; } = 1024;

    /// <summary>每个分片最多同时执行的请求数。默认 1，保留原有串行行为。</summary>
    public int MaxConcurrentMessagesPerShard { get; set; } = 1;

    /// <summary>
    /// 每个物理连接最多同时执行的请求数。默认 1，保持该连接内的执行顺序。
    /// 节点多路复用连接可调大；启用并发后，业务顺序由 Actor 邮箱及业务序号管理。
    /// </summary>
    public int MaxConcurrentMessagesPerConnection { get; set; } = 1;

    /// <summary>单连接最多排队的消息数；0 表示仅受分片队列容量限制。</summary>
    public int MaxQueuedMessagesPerConnection { get; set; }

    /// <summary>分片排队及在途请求的载荷字节上限；0 表示不额外限制。</summary>
    public long MaxPendingMessageBytesPerShard { get; set; }

    /// <summary>单连接排队及在途请求的载荷字节上限；0 表示不额外限制。</summary>
    public long MaxPendingMessageBytesPerConnection { get; set; }

    /// <summary>请求在本节点排队和执行的总期限上限；0 保留客户端期限。</summary>
    public int MaxRequestTimeoutMs { get; set; }

    /// <summary>
    /// 启用 facet 级 client-facing 可见性检查。
    /// </summary>
    /// <remarks>
    /// 默认 <c>false</c>。启用后，只有标注了
    /// <see cref="PulseRPC.ClientFacingAttribute"/>（facet 级或方法级）的方法才允许外部客户端调用，
    /// 其余方法即使实现了业务鉴权逻辑也会被协议框架层直接拒绝（<see cref="PulseRPC.Server.Security.ClientFacingAccessDeniedException"/>）。
    /// </remarks>
    public bool EnableClientFacingGate { get; set; } = false;

    /// <summary>
    /// Validates the configuration options.
    /// </summary>
    /// <exception cref="InvalidOperationException">Configuration is invalid</exception>
    public void Validate()
    {
        if (Transports.Count == 0)
            throw new InvalidOperationException("At least one transport must be configured");

        var defaultCount = Transports.Count(t => t.IsDefault);
        if (defaultCount != 1)
            throw new InvalidOperationException($"Exactly one transport must be marked as default (found {defaultCount})");

        var uniqueNames = Transports.Select(t => t.Name).Distinct().Count();
        if (uniqueNames != Transports.Count)
            throw new InvalidOperationException("Transport names must be unique");

        // Validate port ranges
        foreach (var transport in Transports)
        {
            ArgumentNullException.ThrowIfNull(transport.ListenAddress);
            if (transport.Port < 1 || transport.Port > 65535)
                throw new InvalidOperationException($"Transport '{transport.Name}' port must be between 1 and 65535 (got {transport.Port})");
        }

        if (MessageWorkerShardCount <= 0)
            throw new InvalidOperationException("MessageWorkerShardCount must be greater than zero");

        if (MessageQueueCapacityPerShard <= 0)
            throw new InvalidOperationException("MessageQueueCapacityPerShard must be greater than zero");

        if (MaxConcurrentMessagesPerShard <= 0 || MaxConcurrentMessagesPerConnection <= 0)
            throw new InvalidOperationException("Message concurrency limits must be greater than zero");

        if (MaxQueuedMessagesPerConnection < 0 || MaxPendingMessageBytesPerShard < 0 ||
            MaxPendingMessageBytesPerConnection < 0 || MaxRequestTimeoutMs < 0)
            throw new InvalidOperationException("Message admission budgets must not be negative");

    }

    /// <summary>
    /// 添加 TCP 传输
    /// </summary>
    /// <param name="port">监听端口</param>
    /// <param name="isDefault">是否为默认传输</param>
    /// <param name="configure">传输选项配置</param>
    /// <returns>当前选项实例，支持链式调用</returns>
    public PulseServerOptions AddTcp(int port, bool isDefault = true, Action<TcpTransportOptions>? configure = null)
    {
        var options = new TcpTransportOptions();
        configure?.Invoke(options);
        Transports.Add(TransportChannelConfiguration.Tcp($"tcp-{port}", port, options, isDefault));
        return this;
    }

    /// <summary>
    /// 添加 TCP 传输（带名称）
    /// </summary>
    /// <param name="name">传输名称</param>
    /// <param name="port">监听端口</param>
    /// <param name="isDefault">是否为默认传输</param>
    /// <param name="configure">传输选项配置</param>
    /// <returns>当前选项实例，支持链式调用</returns>
    public PulseServerOptions AddTcp(string name, int port, bool isDefault = true, Action<TcpTransportOptions>? configure = null)
    {
        var options = new TcpTransportOptions();
        configure?.Invoke(options);
        Transports.Add(TransportChannelConfiguration.Tcp(name, port, options, isDefault));
        return this;
    }

    /// <summary>
    /// 添加 KCP 传输
    /// </summary>
    /// <param name="port">监听端口</param>
    /// <param name="isDefault">是否为默认传输</param>
    /// <param name="configure">传输选项配置</param>
    /// <returns>当前选项实例，支持链式调用</returns>
    public PulseServerOptions AddKcp(int port, bool isDefault = false, Action<KcpTransportOptions>? configure = null)
    {
        var options = new KcpTransportOptions();
        configure?.Invoke(options);
        Transports.Add(TransportChannelConfiguration.Kcp($"kcp-{port}", port, options, isDefault));
        return this;
    }

    /// <summary>
    /// 添加 KCP 传输（带名称）
    /// </summary>
    /// <param name="name">传输名称</param>
    /// <param name="port">监听端口</param>
    /// <param name="isDefault">是否为默认传输</param>
    /// <param name="configure">传输选项配置</param>
    /// <returns>当前选项实例，支持链式调用</returns>
    public PulseServerOptions AddKcp(string name, int port, bool isDefault = false, Action<KcpTransportOptions>? configure = null)
    {
        var options = new KcpTransportOptions();
        configure?.Invoke(options);
        Transports.Add(TransportChannelConfiguration.Kcp(name, port, options, isDefault));
        return this;
    }
}
