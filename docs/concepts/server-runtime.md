# 服务端运行时

PulseRPC 服务端以 .NET 10 为目标。Generic Host 通过 `AddPulseServer` 注册服务端，每个内部 `ServerRuntime` 管理本实例的启停、监听器、连接注册表和消息管线。

```mermaid
flowchart LR
    A["PulseServer / NamedPulseServer"] --> R["ServerRuntime"]
    R --> T["Transport listeners"]
    R --> C["one IServerChannelManager"]
    R --> E["MessageEngine"]
    E --> S["fixed worker shards"]
    S --> Q["bounded queue per shard"]
    E --> D["generated dispatcher"]
    E --> P["response processor"]
    P --> C
```

## 推荐注册

```csharp
builder.Services.AddPulseServer(options =>
{
    options.AddTcp("main", 5055);
    options.MessageWorkerShardCount = Math.Max(1, Environment.ProcessorCount);
    options.MessageQueueCapacityPerShard = 1024;
});
```

`PulseServerOptions` 是服务端唯一有效的根配置。当前真正接入运行时的内容包括：

- TCP/KCP transport 配置；
- `MessageWorkerShardCount`；
- `MessageQueueCapacityPerShard`；
- `EnableClientFacingGate`。

## 固定 worker shard

`MessageEngine` 在构造时一次性创建固定数量的逻辑 shard。每个 shard 管理按连接划分的有界队列、就绪轮转和执行名额，业务处理运行在共享 .NET 线程池上：

1. 连接注册时以 round-robin 选择 shard；
2. 每个物理连接在整个生命周期内保持绑定；
3. 队列满时立即拒绝新消息，调用方不会隐式等待或重试；
4. 断连会取消该连接的在途请求；
5. 同 ID 重连使用新的连接实例及租约，旧连接的请求、取消和迟到响应均与新连接隔离；
6. 停机等待所有 lease、worker、dispatcher 和 response processor 完成释放。

shard 通过 `Running → Stopping → Stopped` 状态机协调准入、执行完成和停止。异步等待释放线程，但保留请求的执行名额与载荷预算，直到业务和最终清理完成；同一连接 lane 按配置限制并发。详见[消息执行契约与所有权](transport-model.md#消息执行契约与所有权)。

逻辑 shard 数由配置固定，业务处理共享 .NET 线程池。

## 单一 Channel Registry

每个 `ServerRuntime` 恰好引用一个 `IServerChannelManager`。消息引擎、响应处理器、服务端查询和广播都使用该实例。

运行时拥有连接。应用通过 `IPulseServer.GetChannel` 和 `IPulseServer.GetAllChannels` 查询同一连接注册表。

不同 named server 拥有不同 runtime 和不同 registry；“单一”指每个 runtime 一个权威 registry，不是让多个 named server 共享全局连接表。

## 默认和命名服务端

- `AddPulseServer` 注册默认运行时，由 HostedService 自动启停。
- 命名服务端按名称注册 keyed 依赖，各自拥有连接注册表，由同一个 HostedService 自动启停。

运行时协调停止顺序，DI 容器释放消息引擎、响应处理器和连接注册表。直接调用 `PulseServer` 构造函数时，传入的依赖由调用方释放。

## 有状态 Service 生命周期

Hub 保持无状态，由标准 DI 管理；有状态 keyed 实例统一由 `PulseServiceManager` 管理，并通过 `IServiceAccessor<TService>` 访问：

```csharp
builder.Services.AddPulseService<RoomService>((services, roomId) =>
    new RoomService(
        roomId,
        services.GetRequiredService<ILogger<RoomService>>()));

builder.Services.AddSingleton<IRoomHub, RoomHub>();

public sealed class RoomHub(IServiceAccessor<RoomService> rooms) : IRoomHub
{
    public async Task SendAsync(string roomId, string text)
    {
        var room = await rooms.GetAsync(roomId);
        await room.EnqueueAsync(() => room.SendAsync(text));
    }
}
```

服务注册目录在 `PulseServiceManager` 首次解析时完成，不依赖 Host 已经执行 `StartAsync`。HostedService 只负责 AutoStart 服务；实例清理器只在最终 options 启用时启动后台循环。

## 验证入口

相关回归测试：

- `MessageEngineLifecycleTests`；
- `MessageWorkerShardLifecycleTests`；
- `ServerRuntimeCompositionTests`；
- `ServerChannelManagerConcurrencyTests`；
- `PulseServiceRegistrationTests`；
- `PulseServiceManagerLifecycleTests`。
