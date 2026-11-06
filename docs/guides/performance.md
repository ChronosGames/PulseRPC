# 性能指南

性能优化应以真实调用路径为准。先用基准工具复现瓶颈，再修改传输、序列化或调度实现。

## 优先级

1. 明确场景：延迟、吞吐、广播、Actor 调度、序列化或连接数。
2. 运行基准测试并保存参数。
3. 检查分配、锁竞争、通道背压和序列化成本。
4. 修改后用同样参数对比。
5. 把结论写入 PR 或变更记录。

## 工具

```bash
cd perf/BenchmarkApp
dotnet run -c Release --project PulseRPC.Benchmark -- server --tcp-port 12345
dotnet run -c Release --project PulseRPC.Benchmark -- client latency --port 12345 --iterations 100000 --warmup 100
dotnet run -c Release --project PulseRPC.Benchmark -- client throughput --port 12345
```

## 持续并发与故障恢复验证

使用 BenchmarkApp 的 `rpc-soak client` 和 `rpc-soak cluster` 分别运行客户端及集群负载。它们区分正常连接与故障目标，采集每 10 秒的吞吐、成功/失败尾延迟、内存、GC 和队列趋势，并在排空后检查存活内存。命令、参数和故障范围见 [BenchmarkApp 使用说明](../../perf/BenchmarkApp/README.md#5-rpc-持续并发与故障恢复)。

两轮应在同一台空闲机器上顺序运行。先用 10 分钟发现可重复故障，再延长已稳定的相同 workload；不要用单次 Working Set 增长或故障目标的预期超时直接判定泄漏或整体性能回退。该工具采用固定并发的闭环请求，不代表生产到达率压力；三节点场景也不等同于多机进程崩溃和共享存储故障验证。

## 实现建议

- 保持消息 DTO 简单，避免无意义的大对象图。
- 避免在热路径新增反射、LINQ 大量分配或同步阻塞。
- 网络缓冲优先使用现有池化组件。
- 对大包、压缩、批处理等能力先确认协议和验证成本。

## Workstation GC 与 gen0 预算

游戏节点默认 Workstation GC。同机 32 并发集群探针上，每次 gen0 晋升约 400 KiB，超过 Workstation 的 256 KiB gen1 下限，因此默认会 gen0/gen1 交替，暂停约占墙钟 14–17%。这不是泄漏，把 GC 设置写进代码也解决不了。

按部署规格用环境变量选择，先在目标机器上用同一 workload 复测工作集和尾延迟：

- 客户端或单进程游戏节点（Workstation）：`DOTNET_GCgen0size=0x2000000`（32 MiB）。同机探针暂停占比约 6%，GC 次数约降到默认的三分之一，gen1 交替基本消失。
- `DOTNET_GCgen0size=0x4000000`（64 MiB）可把暂停再压到约 3%，但本轮出现更多 gen1、工作集更大；不要默认拉到 64 MiB。
- 专用服务器进程：`DOTNET_gcServer=1` 与 `DOTNET_GCHeapCount=4`。暂停约 3%；是否关闭 DATAS（`DOTNET_GCDynamicAdaptationMode=0`）以工作集和 p99 为准。

## 服务端 worker shard

服务端消息执行资源由两个 `PulseServerOptions` 属性控制：

```csharp
services.AddPulseServer(options =>
{
    options.AddTcp(7000);
    options.MessageWorkerShardCount = Math.Max(1, Environment.ProcessorCount);
    options.MessageQueueCapacityPerShard = 1024;
});
```

- `MessageWorkerShardCount` 是固定的逻辑调度分片数，不是专用线程数。增加它会增加队列和独立执行预算；业务任务仍由共享线程池执行，应结合分片、单连接并发及字节容量评估收益。
- `MessageQueueCapacityPerShard` 是每个 shard 的排队上限。增加容量只能吸收短时突发，也会提高最坏情况下的排队延迟和内存占用。
- 连接在其生命周期内固定绑定一个 shard。默认每 shard 在途上限为 1，长调用会阻塞该 shard；提高 `MaxConcurrentMessagesPerShard` 后，不同连接可在预算内并发，单连接仍受自身在途上限约束。应先缩短 handler 临界路径，再用相同 workload 调整并发与 shard 数。
- 队列满时立即拒绝新消息。不要依赖历史的 priority sleep/retry、adaptive batching 或 L1/L2/L3 配置规避背压。

调优时同时记录 `message-engine.shard` 的 capacity、depth、saturation、高水位和 rejected enqueue，并在同一机器上比较吞吐、延迟与分配。只提高容量而不处理持续过载，会把拒绝转换成更长的尾延迟。

## 相关文档

- [传输模型](../concepts/transport-model.md)
- [测试指南](testing.md)
- [历史网络优化计划](../archive/roadmaps/260703-network-optimization-plan.md)
