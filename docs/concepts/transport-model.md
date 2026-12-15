# 传输与连接模型

本文只描述当前实现。首次运行 RPC 请使用三项目 [HelloRPC](../../samples/HelloRPC/)；这里解释它背后的传输、连接和消息所有权。

## 当前数据路径

```text
客户端生成代理
  -> IClientChannel
  -> TCP / KCP
  -> Server listener
  -> ServerTransportChannel
  -> ServerChannelManager（唯一连接注册表）
  -> MessageEngine（固定 worker shard + 每 shard 有界队列）
  -> IServiceRoutingTable
  -> ResponseProcessor
  -> 原物理连接
```

这条路径有三个明确边界：

1. 传输负责建立连接、收发字节和关闭 socket。
2. Channel 负责连接身份、认证上下文、请求与响应关联。
3. 生成的 Hub 代理和路由表负责强类型 RPC。

## 服务端连接所有权

每个 `ServerRuntime` 只有一个 `ServerChannelManager`。Listener 接受物理连接后，将其包装为 `ServerTransportChannel` 并发布到这个注册表；消息引擎、响应处理器、广播和管理查询都读取同一个实例。

```text
ServerRuntime
  ├─ listeners
  ├─ ServerChannelManager  <- 唯一连接注册表
  ├─ MessageEngine         <- 订阅连接与消息事件
  └─ ResponseProcessor     <- 向原物理连接发送响应
```

连接注册成功后，注册表取得 channel 和底层 transport 的所有权：

- 连接断开、超时、Server Stop 或 DI provider Dispose 都会从注册表移除并释放 channel。
- 同一连接 ID 重连时，旧 channel 的迟到事件不能删除新 channel。
- 取消帧、认证上下文和响应始终绑定到各自的物理连接实例。
- 使用 `IPulseServer.GetChannel` 和 `GetAllChannels` 查询连接。

`StopAsync` 是资源边界：它先停止 listener、等待接入任务，再关闭注册表中的活动连接，最后停止消息引擎。返回后不应再有该 server 拥有的活动 socket 或消息 worker。

## 固定 shard 与背压

`PulseServerOptions` 是服务端消息运行时的有效配置入口：

```csharp
services.AddPulseServer(options =>
{
    options.AddTcp("tcp", 9090, isDefault: true);
    options.AddKcp("kcp", 9091);
    options.MessageWorkerShardCount = Math.Max(1, Environment.ProcessorCount);
    options.MessageQueueCapacityPerShard = 1024;
});
```

连接建立时以 round-robin 固定绑定一个 shard。逻辑分片数只由 `MessageWorkerShardCount` 决定，不随连接数增长。每个 shard 的队列容量固定；队列满时新消息立即拒绝，载荷和请求取消状态在拒绝路径释放。

### 消息执行契约与所有权

shard 是逻辑调度分区，不是专用物理线程。它负责连接 lane 的准入、轮转和执行名额，
业务代码运行在共享 .NET 线程池上。同步阻塞处理器不得阻塞其他有执行名额的连接进入业务；
异步等待释放线程，但继续占用该请求的执行名额和载荷预算。

生命周期为 `Running → Stopping → Stopped`。入队和执行完成通过同一个就绪调度方法，
在有名额时直接发布执行工作项；每个工作项领取一条消息，不经过额外的信号量唤醒循环。
领取、轮转、容量归还和停止转换共享一把生命周期锁，业务处理与载荷清理不在锁内执行。

| 阶段 | 所有者与释放条件 |
| --- | --- |
| 准入失败 | 调用方仍拥有载荷和租约，负责拒绝清理；shard 不执行 finalizer |
| 排队 | shard 的连接 lane 拥有消息；计入全局/单连接排队数量及载荷字节 |
| 已领取、执行或异步等待 | 执行工作项拥有消息；排队数量减少，并发名额和载荷字节继续占用 |
| 处理结束 | 依次释放载荷 owner、执行消息 finalizer、释放连接租约；随后归还并发名额和载荷字节 |
| 停止 | 立即拒绝新消息，释放尚未领取的积压；已领取消息负责自己的最终清理，全部退出后才释放 shard 资源 |

ready 队列中同一 lane 最多出现一次，每次领取一条消息后，仍可执行的 lane 回到队尾。
单连接并发为 1 时保持执行顺序；大于 1 时不保证业务完成顺序。lane 按物理连接租约区分，
同 ID 重连时，新连接使用独立的执行名额。Actor 邮箱的只读并发、写入独占及租约 fencing 继续由 Actor 层负责。

消息处理的执行上下文沿用 shard 创建时的上下文，入队线程的 `AsyncLocal` 值不能改变它；
不同处理任务之间的上下文修改也不能泄漏。请求身份和 `PulseContext` 仍由消息处理边界设置和恢复。
超时、连接取消或停服不会提前回收仍被业务处理器使用的载荷；已过期的排队消息不进入业务代码。

停止操作可重复调用并等待同一次清理。取消回调、业务异常、载荷清理异常或日志异常，
都不能跳过其他消息的最终清理。该契约不改变响应队列、TCP 单写者或节点 RPC 的截止时间行为。

可通过 `RuntimeQueueMetrics` 观察真实 capacity、depth、high watermark、saturation 和 rejected enqueue，再用相同 workload 调整 shard 数或容量。

响应处理按连接并发配置选择调度方式：`MaxConcurrentMessagesPerConnection = 1` 时交给固定响应 worker，使消息 worker 能及时处理下一条请求；大于 1 的内置 TCP 连接在名额可用时由消息 worker 直接序列化并提交发送队列。非 TCP 和直送溢出仍由响应 worker 处理。每条 TCP 连接的实际写入保持串行，响应可以按配置并发在途。响应总容量同时计算排队项和活跃发送，单连接最多占用 `min(64, max(1, 总容量 / 2))` 个名额。配额不足时异步等待，不能提前占住其他连接的全局名额；总容量耗尽时仍会向上游施加背压。总容量为 1 时只有单槽，不提供连接间容量隔离。

取消帧只发起取消，不在网络接收路径等待业务取消回调。重复取消复用同一任务，回调异常会记录；停止消息引擎时会等待这些任务完成。响应缓冲同样保留至传输真正结束，停止响应处理器会等待全部活跃发送完成。

## 客户端黄金路径

客户端使用 `PulseClientBuilder` 创建一个生命周期明确的 `IPulseClient`，再显式建立 `IClientChannel`：

```csharp
using var client = new PulseClientBuilder().Build();
await client.InitializeAsync();

var channel = await client.ConnectToServerAsync("127.0.0.1", 9090);
try
{
    var hub = channel.GetHub<IMyHub>();
    var result = await hub.GetDataAsync("value");
}
finally
{
    await channel.DisconnectAsync();
    await client.StopAsync();
}
```

`GetHub<T>()` 由 Client Source Generator 提供；契约需继承 `IPulseHub`，并在客户端程序集使用 `PulseClientGeneration` 声明生成目标。完整接线见 [HelloRPC Client](../../samples/HelloRPC/HelloRPC.Client/)。

### 配置和连接生命周期

客户端要求显式主机和端口。使用服务发现时，先在应用层解析端点，再通过
`ConnectionDescriptor.CreateTcp` 或 `CreateKcp` 创建连接。仅提供 `ServiceName` 会在校验时失败。
服务名可与端点一起设置，供 `GetServiceConnections` 和路由匹配使用。服务端集群的成员发现不受影响。

Builder 在构建时复制连接描述。建连时通道保留名称、标签、权重和策略的快照。
不同 ID 的连接可以并行握手，同一 ID 只能注册一次。需要动态调整权重时使用
`ClientOptions.LoadBalancing.WeightProvider`，或更新已连接通道的 `Descriptor.Weight`。

每条连接优先使用 `ConnectionDescriptor.TransportOptions`，否则使用 `WithTransportOptions` 提供的同类型默认配置。
默认配置也适用于客户端初始化后创建的连接。通过传输选项配置 `AutoReconnect`、`ReconnectInterval`
和 `MaxReconnectAttempts`。成功握手后重置重试计数，主动断开或释放会取消重连。

`WithAuthentication`、`WithConnectionPooling` 和 `WithRetryPolicy` 已移除。
认证请使用[业务登录或受控网关](../guides/authentication.md)。
`WithLoadBalancing(strategy, options)` 的非空选项字典会在构建时被拒绝，请使用强类型配置。

## TCP 与 KCP

当前枚举成员是 `TransportType.TCP` 和 `TransportType.KCP`。

- TCP 提供可靠、有序字节流，是 HelloRPC 和一般业务的默认选择。
- KCP 面向需要低延迟、可调 UDP 可靠性的场景；部署前需要验证 MTU、拥塞参数和网络策略。

`TcpTransportOptions.SendTimeout` 默认 10 秒，覆盖等待入队与 socket 写入。

发送循环可把已经排队的相邻小帧合并为一次写入，每次最多两帧、8 KiB，不等待凑批。
合并写入采用两帧中较早的期限；各帧和合并缓冲都保留到实际写入结束。
合并缓冲计入发送内存预算，预算不足时按原顺序逐帧发送。
入队前取消不会关闭连接；已入队的明文帧在写入前取消时会被跳过，连接保持可用。
写入开始后取消或发送超时会退役物理连接，缓冲区仍须等待实际写入结束才归还。
已经编码的压缩或加密帧保持提交顺序，调用者取消只影响该调用的返回值。

TCP 可分别配置 `MaxSendPacketSize` 和 `MaxReceivePacketSize`。两者限制包含 RPC 消息头的
原始消息字节数，不含 TCP 帧头；压缩、加密封装另计开销，不能用压缩绕过原文长度限制。
未设置时都沿用 `MaxPacketSize`。游戏网关可将接收限制设小、发送限制设大，客户端相反。
`ReceiveBufferSize` 单独控制托管常驻读取块；未设置时沿用 `RecvBufferSize`，后者仍控制 socket 接收缓冲。

发送在申请变换工作区和整帧之前取得名额，最多有 `SendQueueCapacity + 1` 个准备、排队或正在写入的帧；
额外等待准入的调用也最多为 `SendQueueCapacity`，超过时返回 `false`。可用 `MaxBufferedSendBytes`
进一步限制活跃发送缓冲的实际容量。`MaxBufferedReceiveBytes` 限制组帧、解码和内部异步消费者持有的容量，
不足时在申请对应数组前拒绝并关闭该接收连接。两项默认 `0`，保持无额外字节配额；发送名额与单包上限仍有效。
接收在读取包体前准入；内部 owner 路径一直计费到服务端处理结束或客户端响应反序列化完成。
公开事件路径按整帧正文长度预留，复用常驻读取块时也保留该预留；解码工作区的实际容量另计。
配额由独立客户端 transport、服务端 listener 或节点出站 transport 持有，同一 owner 的连接共享，
不同 listener、节点 transport 或命名运行时互不占用额度。

无论是否启用字节硬配额，发送和内部 owner 接收路径都使用既有数组池：先租用，再按池实际返回的数组长度
预留容量，预留失败的数组立即归还并拒绝该次操作，因此配额按池桶容量而不是请求长度计费（最多约为请求长度的两倍）。
只有必须精确长度的临时数组（例如 V2 信封体的切片拷贝）才在分配前按请求长度预留。共享预算和 owner 按实际容量计费，
缓冲扩容时旧、新数组同时计费，实际 I/O 结束后才释放发送所有权。该配额不包含常驻读取块、socket 内核缓冲、
调用方传入的载荷、业务 DTO、Brotli 原生工作区或移交后由业务保留的数据，也不是进程总内存上限。

`ReceiveBodyTimeout` 默认 30 秒，从完整合法 TCP 帧头到包体读取完成计时，零星到达的字节不会重置期限；
等候下一条帧头的空闲连接不受该期限影响。节点选项提供相同字段，方向上限未设置时沿用 `MaxFrameSize`。

默认响应处理器按实际 RPC 包长度执行既有 1 MiB 与 TCP 连接发送上限的较小值；超限返回相同 MessageId 的小型
`RESPONSE_TOO_LARGE` 错误。MemoryPack 写入的实际长度和 UTF-8 最坏情况工作区分别限额，避免误拒合法字符串。
内置 TCP 响应和新生成客户端请求在取得发送名额后，直接序列化到预留 TCP 头的最终缓冲。
无变换时该数组直接交给单写者；压缩、加密仍有必要的工作区和输出数组。完整 owner 的实际容量持续
计入发送预算，实际 I/O 返回后才归还，取消通知不能提前释放它。
其他传输及自定义 TCP 派生类型保留原发送契约：响应工作区有独立预算，超过 64 KiB 不保留，
packet 继续使用 `MemoryPool`；这些预算均不限制底层池的闲置内存。
响应发送失败会关闭原物理连接，避免请求仅能等到超时。

旧客户端 `RentSerializationBuffer` 仍返回 `ArrayBufferWriter<byte>`。每个通道只缓存容量不超过
64 KiB 的 writer，同时限制为最多 32 个、总容量不超过 256 KiB；关闭通道会清空缓存，迟归还也不会重新填充。
这些限制按数组实际容量计算，不按 `WrittenCount` 计算。它们限制闲置保留，不限制旧 API 调用方自行扩容的
在用 writer；新生成客户端的内置 TCP 路径使用前述发送预算。其他传输的响应工作区每个 pump 最多保留
64 KiB，其独立预算保守包含在用及闲置容量，停止后释放。

内置 TCP 接收通过内部单消费者转交 owner，服务端可直接把载荷切片交给消息处理管道。
客户端强类型响应在原调用上下文恢复后反序列化，再归还接收 owner；慢上下文的等待时间也计入活跃预算。
公开 `DataReceived`、raw RPC 结果和 raw Receiver 参数继续使用独立内存；公开 parsed 观察者与内部处理器
使用独立的载荷副本，观察者释放自己的 holder 不会使内部处理器的载荷失效。

集群节点 TCP 使用独立的确认写路径，发送期限沿用 `TcpNodeTransportOptions.RequestTimeout`，
覆盖写锁等待与 socket 写入。尚未开始写入时，调用者取消只撤销本次发送；开始写入后，
调用者取消由 RPC 响应等待处理，帧仍需完整写完。发送期限到达则关闭整条连接，
原写操作结束后才归还帧缓冲；取消不保证远端业务未执行。
内置节点请求先取得请求名额，所有节点发送先取得写入名额，再序列化到最终 TCP 帧。Gateway 参数直接编码，保持原 `byte[]`
wire；V2 保留原版本化信封和外层 `byte[]` 包装。V2 的完整数组借用至序列化结束，切片所需的临时数组与
帧扩容同时计入发送预算。公开 `Task<byte[]>` 返回值和自定义 `INodeTransport` 收到的帧仍具有独立所有权。
本地发送容量、包大小或写队列拒绝通过 `RpcAdmissionException` 报告，不关闭健康连接或中断其他在途请求。
序列化准备失败也只影响当前调用；实际 socket 写入失败仍使原连接失效。
节点连接关闭时先拒绝新操作、取消排队并中止 socket，再等待在途连接、发送与接收退出后释放资源。
同步 `Dispose` 只发起该过程，`TcpNodeTransport.DisposeAsync` 等待最终清理；停服时应使用
异步 DI provider 释放或显式等待 `DisposeAsync`。内部异步失效与连接更换路径也会等待清理，
避免关闭回调等待自身。清理故障会保留，但不应替换触发关闭的原始 RPC 失败或阻止新连接恢复。

`KcpTransportOptions.ConversationId` 默认每份配置随机生成一个 32 位会话 ID，不使用固定的 `1`。
通过客户端连接管理器建连时，每条连接独立复制配置并生成默认会话 ID。显式指定的 ID 会保留。直接构造底层传输或显式指定 ID 时，调用方应避免同一监听器上的活跃会话冲突。
随机 ID 不保证绝对唯一；服务端仍拒绝其他端点接管已有 ID，发生冲突时应创建新连接和新配置。
同一 UDP 端点完成协商的合法新 ID 视为新会话，替换旧会话；被其他端点占用的 ID 仍拒绝。
现有 wire 没有会话 epoch，无法保证识别所有迟到的合法旧握手；旧数据帧与合法新会话握手的处理不同。

KCP 的有效接收窗口至少为 128 个分片，单条 wire 消息最多 128 个分片。内置 MTU 为 1400，
每分片载荷最多 1376 字节；未压缩、未加密时，扣除 1 字节 wire 标志后，传输消息最多
176127 字节（其中还包含 RPC 消息头）。压缩、加密后的 wire 消息也受分片上限约束；
超过上限的发送会立即返回 `false`，不会进入一个无法完成的发送队列。较大的业务数据应拆成
有业务边界的多个请求，或使用 TCP。

`KcpTransportOptions.SendQueueCapacity` 限制待发送和未确认分片的总数，默认 1024。
服务端新消息成功入队后会请求一次及时刷新，不必等待下一个周期更新；周期更新期限、
重传期限、发送窗口和容量限制仍然生效。刷新期间收到的请求会保留到下一次更新，输出回调不会并发执行。
达到上限时 `SendAsync` 返回 `false`；数据被确认后释放容量，后续发送可继续。
窗口恢复通知与零窗口探测负责恢复被接收窗口暂停的发送，不代表远端业务已处理消息。
客户端 RPC 和单向命令遇到传输拒绝会立即抛出 `IOException`；RPC 默认期限也覆盖发送等待。

服务端通过 `AddTcp` / `AddKcp` 配置 listener；客户端通过 `ConnectToServerAsync(..., transport: TransportType.TCP/KCP)` 选择传输。两者最终进入相同的 Channel Registry 和固定 shard 消息路径。

## 默认和命名服务端

- `AddPulseServer`：推荐的单 server Generic Host 入口，自动 Start/Stop。
- `AddNamedPulseServer`：多个独立 runtime；每个名称拥有独立注册表、shard 和队列，统一 HostedService 顺序启动、逆序停止。

两个入口均通过 `ServerRuntimeComponentFactory` 创建运行时组件。

## 相关文档

- [服务端运行时](server-runtime.md)
- [客户端和服务端使用指南](../guides/client-server.md)
- [命名服务器](../guides/named-server.md)
- [迁移指南](../guides/migration.md)
