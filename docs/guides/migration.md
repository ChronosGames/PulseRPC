# 迁移指南

本文记录当前推荐迁移方向。历史设计文档中的 `BaseService`、`ConcurrentServiceBase`、旧 ServiceDiscovery 包名和旧 Receiver 模型不再作为新代码入口。

## 强类型 RPC 与内部缓冲所有权

新生成的 Hub 代理调用 `ClientRpc.InvokeAsync<TRequest, TResponse>` / `SendAsync<TRequest>`，
需搭配包含该 helper 的客户端运行时升级。旧生成代理不必重生成：旧租用接口仍返回
`ArrayBufferWriter<byte>`，旧 raw API 和线上协议保持兼容。自定义通道继续通过 `IHubAddressedClientChannel` 调用。

内置 TCP 将请求或响应直接写入发送 owner，发送完成即可归还请求缓冲，无需等业务响应。
强类型响应的接收 owner 保留至原调用上下文中的反序列化完成，不改变 Unity formatter 的调用上下文。
公开 raw 数据仍可独立保留。启用接收硬配额时，须同时容纳内部排队、处理中和等待客户端上下文恢复的缓冲；
不能只按单次 socket 读取大小设置额度。

## TCP 方向限制与内存准入

现有 `MaxPacketSize`、`RecvBufferSize` 和 TCP/节点 wire 格式保持兼容，不需要重新生成代理。
只有显式设置 `MaxSendPacketSize`、`MaxReceivePacketSize` 或 `ReceiveBufferSize` 时才覆盖对应旧值；
节点方向上限默认沿用 `MaxFrameSize`。小上行、大下行的游戏配置应在两端对应设置相反的收发上限。

可分别启用 `MaxBufferedSendBytes` / `MaxBufferedReceiveBytes` 活跃缓冲配额（默认 `0`）。
配额需要容纳变换工作区、实际发送帧以及扩容时同时存活的旧、新数组，不应仅按逻辑 payload 大小设置。
详见[传输与连接模型](../concepts/transport-model.md#tcp-与-kcp)中的作用范围与所有权边界。
满载发送会返回 `false`；应用应沿用现有发送失败处理，避免无界重试。

TCP 包体默认须在合法帧头到达后 30 秒内收完；慢速大包可显式增大 `ReceiveBodyTimeout`，空闲连接不受影响。
响应超过既有 1 MiB 上限现在返回 `RESPONSE_TOO_LARGE`，替代此前的静默跳过和请求超时；
错误仍沿用现有错误消息协议。业务可据此拆分过大的下行响应。

## 迁移到安全的 Actor 交接与客户端回调

- Actor 迁移传输应实现 `PulseRPC.Abstractions.Clustering.IActorMigrationTransport` 的 Prepare / Complete / Abort，并通过已认证节点 RPC 调用目标协调器的对应入口。仅发送快照的旧传输及直接 `MigrateInAsync` 导入会明确拒绝。使用共享迁移租约存储、正常服务工厂和带 `PulseServiceManager` 的协调器，详见[Actor 迁移接线](client-server.md#l3-actor-状态迁移)。
- 自定义 `IClientChannel` 若承接重新生成的 Receiver 事件，应实现可选的 `PulseRPC.Abstractions.Channels.IAsyncEventClientChannel`。内置通道默认等待异步事件按顺序完成；Unity 中在主线程注册 Receiver，以捕获正确的线程上下文。
- `AtMostOnce` 与 `Ask` 不再在结果不明时自动换属主重投。需要主动重试的业务应使用幂等键；路由总期限通过 `ClusterTopologyOptions.CallTimeout` 配置。

## 迁移到统一 IPulseHub

1. 把服务契约收敛到继承 `IPulseHub` 的接口。
2. 服务端实现使用当前 `PulseServiceBase` / 服务注册 API。
3. 客户端通过 Source Generator 生成代理调用。
4. 服务端推送接口按当前 Hub/Receiver 生成器约定整理。

## 迁移服务发现

旧独立 `PulseRPC.ServiceDiscovery`、`PulseRPC.LoadBalancing` 命名空间不作为当前入口。新代码优先使用：

- `PulseRPC.Infrastructure`
- `PulseRPC.Infrastructure.Consul`
- `PulseRPC.Infrastructure.Etcd`
- `PulseRPC.Infrastructure.Kubernetes`

## 迁移历史示例

`samples/README.md` 已标记历史探索示例。迁移这些示例前，先确认当前公共 API，并补最小构建测试。

## 迁移手写 Router 协议常量

如果服务端使用 `GameHubProtocol` 一类手写协议号和 `IPulseRouter` 序列化代码，不再把消费项目角色写进共享 Hub 契约；在消费程序集添加本地 marker：

```csharp
using PulseRPC.Abstractions;

[assembly: PulseRouterGeneration(typeof(IGameHub))]
```

改用生成的 `GameHubRouterProxy` 或其 `ForActor(...)` 入口。带 marker 的程序集只生成列出的 Router proxy，不创建服务路由、registry、Receiver host 类型或 ModuleInitializer。提供该 Hub 的宿主不添加 marker，继续从同一个未绑定角色的契约生成 provider 路由；两侧协议号由生成器一致计算。契约与实现位于同一项目的旧场景仍可保留 `[PulseHub]` 覆盖。

## 迁移 Receiver 推送错误处理

生成的 Receiver push 默认是 `ReceiverDeliveryMode.BestEffort`，会忽略单个目标的非取消发送错误。历史生成代码的多目标路径吞异常、单目标路径传播异常；现在两条路径使用同一显式策略，且 `OperationCanceledException` 始终传播。依赖“发送失败立即中断”的调用应显式改为：

```csharp
var clients = hubContext.Clients.WithDeliveryMode(ReceiverDeliveryMode.Strict);
await clients.Single(connectionId).OnMessageAsync(message, cancellationToken);
```

该扩展现在由 `PulseRPC.Server` 运行时提供；普通类库不再需要引用最终宿主生成的 `Generated`
命名空间。取消在 `BestEffort` 与 `Strict` 下仍会传播。

## 迁移服务端消息引擎配置

服务端消息引擎已收敛为固定数量 worker shard、每 shard 有界队列与可配置的在途并发。新代码只通过 `PulseServerOptions` 配置：

```csharp
services.AddPulseServer(options =>
{
    options.AddTcp(7000);
    options.MessageWorkerShardCount = Math.Max(1, Environment.ProcessorCount);
    options.MessageQueueCapacityPerShard = 1024;
});
```

连接会在当前生命周期内绑定一个 shard；队列满时立即拒绝新消息。断开连接会取消该 connection generation 的在途工作，旧积压不会被同 ID 的新连接继续处理。运行时不再创建每连接处理器、L1/L2/L3 管线、adaptive scheduler 或分层内存池。

以下已发布 API 仅为兼容保留，并已标记 `[Obsolete]`：

| 旧 API | 迁移方式 |
| --- | --- |
| `MessageEngineConfiguration` | 使用 `PulseServerOptions.MessageWorkerShardCount` 和 `MessageQueueCapacityPerShard` |
| `TieredEngineManagerOptions` / `TieredMessageProcessorOptions` | 不再配置每连接队列、batch 或 L1/L2/L3；改用两个 shard 选项 |
| `AddTieredMessageEngine(...)` / tiered monitoring options | 使用 `AddPulseServer(...)`；指标读取 `EngineStatistics` 与 `RuntimeQueueMetrics` |
| `AdaptiveBatchScheduler` 及其 batch 参数 | 不再接入服务端运行时；通过固定 shard 数和有界容量控制并发与背压 |
| `AddServiceScheduler(...)` / `InvokeWithSchedulerAsync(...)` | 该独立 scheduler 不被 `MessageEngine` 消费；删除注册，使用固定 shard 配置 |
| `ServerPreset` / `ServerPresets` / `PulseServerOptions.UsePreset(...)` | 显式调用 `AddTcp` / `AddKcp` 并设置两个 shard 选项 |
| `PulseServerOptions.BackpressurePolicy` / `DefaultOperationTimeout` / `MaxConcurrentOperations` / `EnableDetailedLogging` | 背压使用有界 shard 队列及连接/载荷预算；并发使用 shard 数与每 shard 并发；日志使用 `Microsoft.Extensions.Logging` |
| `BackpressureStrategy` | 未接入固定 shard 引擎；队列满固定为立即拒绝，通过队列容量和拒绝指标调优 |
| `ServerOptions` / `ServerConfigurationBuilder` | 使用 `PulseServerOptions` 和 `AddPulseServer(...)` |
| `ResponseProcessorOptions` | 不再作为 `AddPulseServer` 配置入口；响应处理由内部运行时组合 |
| `IPulseServer.ChannelPool` mutation | 使用 `GetChannel` / `GetAllChannels` 查询；连接由 runtime 独占，停止服务器时统一释放 |
| `AddPulseServiceFactory<T>` / `PulseServiceFactoryOptions` / `IPulseServiceFactoryMetrics` | 使用 `AddPulseService<T>`、`PulseServiceManagerOptions` 与 `IServiceAccessor<T>` |
| `ServiceLifecycleOptions` | 未被统一管理器消费；使用 `PulseServiceManagerOptions` 配置回收与缓存生命周期 |
| `AddPulseHubFactory<THub,TService>` / `IPulseHubFactory<THub,TService>` | Hub 保持无状态并使用标准 DI；通过 `IServiceAccessor<TService>` 访问有状态实例 |
| `WithAuthentication` / `WithConnectionPooling` / `WithRetryPolicy` | 已移除；删除这些配置，认证、池化与重试需要在业务层或未来已接线 API 中显式建模 |
| `ClientPresets` / `UseGameClientPreset` 等 | 已移除；改为显式配置连接 transport，并通过 `ClientOptions.LoadBalancing` 配置有效负载均衡输入 |
| `ClientOptions.DefaultTimeout` / `MaxConcurrentConnections` / `EnableDebugMode` / `EnableStatistics` / `AutoCleanupInterval` / `Settings` | 已移除；RPC 超时使用生成方法的 `CancellationToken`，连接/握手参数放到各 `ConnectionDescriptor.TransportOptions`，日志使用 `Microsoft.Extensions.Logging` |
| `ChannelPresets` | 已移除；使用 `ConnectionDescriptor.TransportOptions`（TCP/KCP 强类型派生项） |
| `ConnectionPoolOptions` / `PoolingStrategy` | 已移除；注册显式 `ConnectionDescriptor`，不要创建池配置 DTO |
| `Configuration.RetryPolicy` | 已移除；使用业务层有界重试并确保幂等 |
| `ServiceConnectionOptions` | 已移除；直接配置 `ConnectionDescriptor` |
| `ServiceProxyOptions` 中除 `LoadBalancingHint` / `StickyKey` 外的字段 | 已移除；使用显式 `connectionId` 重载或 transport/channel 的有效配置 |
| `EventListenerOptions` | 已移除；新代码直接使用 `IClientChannel.RegisterReceiver<T>()` 或无 options 的生成注册入口 |
| `ServiceDiscoveryOptions` | 已移除；注册显式连接，服务端集群发现使用 `PulseRPC.Infrastructure.*` |

不要把旧字段机械映射成新的高数值。先使用默认值，再以 `message-engine.shard` 队列指标和固定 workload 决定是否调整。

### 游戏服务端并发与准入

- `MaxConcurrentMessagesPerShard` 和 `MaxConcurrentMessagesPerConnection` 默认均为 `1`；调高后，最大在途数为 shard 数乘以每 shard 并发。单连接并发大于 `1` 时不再保证网络请求处理顺序，同一 Actor 写请求仍通过邮箱互斥。
- 新的单连接排队、连接/分片载荷字节和服务端期限预算默认 `0`，保留原有配置；可从 `UseGameGatewayProfile()` / `UseGameNodeProfile()` 起步。字节预算覆盖排队和实际未完成的业务，不把合作式取消误当成已释放资源。
- 准入过载返回 `SERVER_BUSY`，响应队列也满时关闭物理连接；客户端应使用有界退避，并为资产操作提供持久化业务操作 ID。自定义 `IResponseProcessor` 应实现非阻塞 `TryProcessMessageResult`，否则过载时使用关闭连接策略。
- 专属邮箱可重入读请求新增默认上限 `64`，通过 `ServiceExecutionOptions.MaxConcurrentReentrantRequests` 调整；写请求仍独占。热点 Actor 宜使用小邮箱和 `ThrowException`，避免大量调用等待同一个 Actor 并占满入口执行槽。
- Actor 租约过期或续租失败会停止接收该实例的新任务、取消 Tick 并请求清理。运行中的业务应观察 `ActorLeaseCancellationToken`，持久化写入仍须数据库 fencing 和幂等。
- `TransportChannelConfiguration.ListenAddress` 默认仍为所有 IPv4 接口；应用放到 TLS 代理之后时，应显式绑定 loopback 并关闭后端端口的外部访问。

### 投递重试分类

`DeliveryRetryExecutor` 默认仅重试网络 IO、Socket 错误、超时和 `SERVER_BUSY`，不再重试任意业务异常。
有意用业务异常表达短暂故障的应用可配置 `DeliveryRetryOptions.ShouldRetry`；取消始终停止重试。
默认退避加入 20% 抖动，可通过 `JitterRatio = 0` 关闭，最终仍受 `MaxDelay` 和 `MaxAttempts` 限制。
超时或连接断开可能发生在数据库已提交之后；重试必须复用业务操作 ID。`DeliveryMode.ExactlyOnce`
只有当前进程内的有限去重窗口，不能替代持久化幂等记录和事务，也不能保证 Redis Pub/Sub 断线期间补投。

## 迁移到严格 Hub 路由和 node wire v2

- 重新生成客户端代理；新代理要求通道实现 `IHubAddressedClientChannel` 并始终发送 canonical Hub，不再静默回退为空 Hub 调用。
- 手写 `IClientChannel.InvokeRawAsync` / `SendCommandAsync` 调用无法提供 Hub，现已标记为 `[Obsolete]` 并给出迁移诊断。需要进入严格网络入口的代码应改用 `IHubAddressedClientChannel.InvokeHubRawAsync` / `SendHubCommandAsync`。
- 所有集群节点先部署支持能力协商的版本，再保持 `ClusterNodeWireOptions.AllowLegacyActorProtocol=false`。如滚动升级必须短期开启 legacy，应接受该窗口没有 claims 传播与 lease fencing，并在升级完成后关闭。
- 多节点环境注册共享 `IActorLeaseStore`；默认进程内实现不再被多成员拓扑接受。
- 显式设置 `TcpNodeTransportOptions.SecurityMode`。生产选择 `ExternalMutualTls` 前必须先让节点端口实际处于 mTLS 保护层之后；本机测试才可使用 `InsecureDevelopment`。
- wire v2 的 Send 现在等待远端执行 ACK。容量规划应重新测量延迟/吞吐；跨进程 exactly-once 仍需持久 inbox 或业务幂等，不能只依赖进程内去重窗口。

### 节点 RPC 的远端错误

节点调用收到合法 `ErrorResponse` 时现在抛出 `PulseRemoteException`，不再把远端失败包装为 `InvalidOperationException`。原先捕获后者的代码应改为捕获 `PulseRemoteException`，读取 `ErrorCode`、`Message` 和可空的 `ErrorDetails`；不要从消息文本推断错误类型。未知错误码会保留，协议帧格式不变。远端 `TIMEOUT` 仍属于远端执行失败，不是本地网络超时，也不会触发结果不明请求的自动重投。

节点解码器保留收到的原始详情。中间节点转发该异常时保留错误码和消息；默认 `IncludeStackTrace=false` 会把不透明的远端详情置空，避免将其中的堆栈或敏感文本继续公开。启用该内部设置时原样转发详情，不追加中间节点堆栈。业务需要对外公开的错误信息应放入经过检查的错误码和消息中，不应依赖详情始终存在。

执行节点在业务反序列化与调用前拒绝失效的 Actor 租约时，错误码为 `ACTOR_LEASE_FENCED`。它覆盖租约缺失或过期、迁移保留、属主或租约代次不匹配；具体原因不通过此错误码公开。调用方应读取 `PulseRemoteException.ErrorCode`，而非匹配 `INVALID_OPERATION` 或消息文本。该拒绝保留原有租约校验，不触发自动重投或节点健康降级。

内置 TCP 传输的内部连接代次被关闭时，以 `IOException` 报告网络失败，并保留已记录的原始关闭原因。已释放的顶层 `TcpNodeTransport` 仍报告 `ObjectDisposedException`。连接关闭后只有后续显式调用可以建立新连接，已发送但缺少响应的请求不会自动重放。

### 集群调用的取消来源

集群 Ask、AtMostOnce Send 与内置 TCP 节点调用的期限转换边界，在自身创建的链接令牌被调用方取消时，会将 `OperationCanceledException.CancellationToken` 恢复为该边界收到的调用方令牌，并把原异常保留在 `InnerException`。只有异常携带本层拥有的链接令牌，且调用方令牌已取消时才做这一转换；这些边界不会仅因调用方或期限恰好已取消，就改写陌生令牌的取消和其他异常。自身期限触发的取消仍报告 `TimeoutException`。该调整不改变取消时机、请求重投或已经发送到远端的业务效果；缺少应答仍不能证明远端没有执行。

## 相关文档

- [RPC 模型](../concepts/rpc-model.md)
- [Source Generator 模型](../concepts/source-generation.md)
- [测试指南](testing.md)
- [性能指南](performance.md)
- [传输与消息执行模型](../concepts/transport-model.md)
- [历史归档](../archive/)

## 游戏服务端生产验收扩展

`PulseRPC.Server.Processing.RpcAdmissionException` 新增为公开高级 API，构造参数为错误消息；默认响应处理器将它映射为 `SERVER_BUSY`。自定义准入门闸可在排空时使用，客户端仍须区分可重试操作并携带持久化操作 ID。公开签名记录在 Server 的 Unshipped 基线中。

`PulseContextData.FromAuthenticationContext` 现在快照已验证身份的非角色 claims，角色仍独立复制。Gateway 转发后的后端可读取会话等已验证 claim；不应在业务中将原始客户端字段替代验证后的上下文。

GameServer 示例默认要求当前数据库会话；旧二进制混合升级/回滚时使用显式兼容阶段，详见[专项验收](game-server-acceptance.md)。已有框架协议及 C# 9 客户端签名保持兼容。
