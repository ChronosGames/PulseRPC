# 发送契约与验证映射

本文记录当前发送实现的行为边界，用于诊断和后续内部修改审查。TCP 发送核心仍分别实现；本文不引入新的统一调度器、发送语义或性能容忍值。传输使用说明见[传输模型](../concepts/transport-model.md)，正式性能验收见 [P1 固定口径](../../perf/BenchmarkApp/baselines/p1-protocol.json)。

## 完成信号与所有权

必须区分以下三个事件：

1. **准入完成**：获得有界容量，允许准备或持有帧；不表示已写入。
2. **本地传输完成**：TCP 完整帧写入结束，或 KCP 已接纳并复制到协议栈；不表示远端业务执行完成。
3. **RPC 完成**：收到应答、调用取消或调用期限到达。节点 RPC 可以先于底层写入结束。

`OwnedBuffer`、`BufferBudget`、`BoundedBufferWriter` 已由两套 TCP 实现复用。预算计算实际租用容量，包含仍在使用的帧、变换和临时缓冲，不是仅计算 payload 长度。准入拒绝不得先读取、复制或序列化节点 payload；实际 I/O 未结束时不得归还其缓冲和写入名额。

普通 TCP 在入队成功前由发送调用持有帧，入队成功后交给单写者，直到实际 I/O 或跳过清理结束；合并写入同时持有原帧和合并缓冲。节点 TCP 由内部发送操作持有帧和写入名额，RPC 外层先返回不会转移或释放这些所有权。对应实现见 [TcpTransport](../../src/PulseRPC.Shared/Tcp/TcpTransport.cs)、[TcpNodeTransportConnection](../../src/PulseRPC.Server/Clustering/TcpNodeTransportConnection.cs) 和 [BufferBudget / OwnedBuffer](../../src/PulseRPC.Shared/Buffers/BufferBudget.cs)。

| 边界 | 普通 TCP | 节点 TCP | KCP / 响应层 |
| --- | --- | --- | --- |
| 正常发送成功 | 等待实际写入完成 | 等待实际写入完成 | KCP 成功只表示协议栈接纳；响应发送仍需遵守对应传输契约 |
| 容量 | 排队容量为 `C`；发送槽为 `C + 1`；普通业务发送的轻量准入等待者另限为 `C` | 写入名额 `C` 包含准备、等写许可和实际写入；满时立即拒绝 | 响应总容量包含排队和在途；KCP 容量按待发送及未确认分片计算 |
| 序列化 | 准入后执行；准入等待后仍保留 formatter 的调用上下文 | 获得容量后、取得写许可前执行，允许与上一笔 I/O 重叠 | 内置 TCP 响应可直接序列化进最终帧；其他传输使用独立交付缓冲 |
| 编码顺序 | 加密帧的编码到入队保持顺序；下一帧编码可与前一笔 I/O 重叠 | 取得写许可后编码并写入 | KCP 维持自己的编码、刷新、窗口和重传顺序 |
| 调用取消 | 明文已入队但未开始写入的帧可跳过；写入中取消退役连接；已提交的变换帧不因调用取消简单丢弃 | 等待写许可可取消；实际写入使用连接令牌；单次 RPC 可结束等待而不关闭共用连接 | 不把单次 RPC 取消解释为远端业务未执行 |
| 发送期限 | 覆盖准入与写入；已入队帧被领取时发现过期会退役连接 | 等待写许可超时不必关闭连接；实际写入超时关闭连接并观察原 I/O 结束 | 响应期限与 TCP 自身期限合并；节点 RPC 期限与连接写入期限仍独立 |
| 小帧合并 | 只合并已排队的相邻帧，最多两帧 / 8 KiB；不等待凑批；无额外预算则逐帧写 | 当前不使用该合并路径 | 批处理不作为发送契约整理的附带修改 |
| 关闭 | 停止准入，处理已接纳的队列及在途所有权 | `Dispose` 发起停止；`CloseAsync` 确认已接纳操作、接收观察与取消回调退出 | 旧连接 generation 的失败不得关闭替代连接或触发自动重放 |

这里的 `C` 指对应路径的 `SendQueueCapacity`。两条路径的同名配置不代表同一种计数范围，不能据此强行比较队列占用比例。握手控制帧和发送任务启动前的路径还具有独立入口，不应从业务数据面测试推断其全部行为。

响应“直送”绕过的是响应 worker，仍进入 TCP 单写者发送路径。串行连接、非 TCP 和溢出继续由响应 worker 处理；两种响应入口共享连接容量和在途清理。连接 lane 与物理 generation 绑定，直送不得越过已经排队的响应。

## 现有行为测试映射

表中的用例为当前已有测试，不代表每种情况都做过完整笛卡尔组合。尤其不能用单个正常发送测试替代取消、变换、关闭和容量交错测试。

| ID | 必须保持的行为 | 现有用例 |
| --- | --- | --- |
| S01 | TCP 成功只能发生在底层写入结束后 | [TcpSendBufferLifecycleTests](../../tests/PulseRPC.Client.Tests/TcpSendBufferLifecycleTests.cs)：`SendAsync_MustCompleteOnlyAfterUnderlyingWriteFinishes` |
| S02 | 准入先于序列化；节点拒绝不读取 payload | [TcpMemoryAdmissionTests](../../tests/PulseRPC.Server.Tests/Transport/TcpMemoryAdmissionTests.cs)：`SerializedSend_MustWaitForAdmissionBeforeCallingSerializer`；[NodeLinkSerializationAdmissionTests](../../tests/PulseRPC.Server.Tests/Clustering/NodeLinkSerializationAdmissionTests.cs)：`RejectedNodeCall_DoesNotReadOrCopyPayloadBeforeAdmission` |
| S03 | 本地准入失败不损伤连接和其他 RPC | [NodeLinkSerializationAdmissionTests](../../tests/PulseRPC.Server.Tests/Clustering/NodeLinkSerializationAdmissionTests.cs)：`LocalAdmissionRejection_PreservesPeerAndAnUnrelatedPendingRpc` |
| S04 | 预算按真实池容量计费；写入结束才释放 | [TcpMemoryAdmissionTests](../../tests/PulseRPC.Server.Tests/Transport/TcpMemoryAdmissionTests.cs)：`SendOverBudget_MustReturnTheRentedArrayAndRejectWithoutClosingConnection`、`PendingWrite_MustKeepCapacityUntilIoCompletesAndReleaseAfterSuccessOrFailure` |
| S05 | 节点 RPC 截止时间可以早于实际写入结束 | [TcpNodeTransportConnectionTests](../../tests/PulseRPC.Server.Tests/Clustering/TcpNodeTransportConnectionTests.cs)：`AskFrameAsync_DeadlineMustNotWaitForAnActiveWriteToFinish`；[NodeLinkSerializationAdmissionTests](../../tests/PulseRPC.Server.Tests/Clustering/NodeLinkSerializationAdmissionTests.cs)：`CallerCancellation_DoesNotReleaseSerializedFrameBeforeActualWriteEnds` |
| S06 | 明文写前取消保留连接；写中取消保留内存至 I/O 结束 | [TcpMemoryAdmissionTests](../../tests/PulseRPC.Server.Tests/Transport/TcpMemoryAdmissionTests.cs)：`CancelledBeforeWrite_MustSkipFrameWithoutRetiringConnection`、`CancelledWriteIgnoringToken_MustKeepCapacityUntilTheActualWriteEnds` |
| S07 | 节点写中调用取消不关闭共用连接；等锁期限取较早边界 | [TcpNodeTransportConnectionTests](../../tests/PulseRPC.Server.Tests/Clustering/TcpNodeTransportConnectionTests.cs)：`SendAsync_CallerCancelsActiveWrite_MustFinishFrameWithoutClosingConnection`、`AskFrameAsync_QueuedWrite_UsesEarlierDeadlineWithoutLeakingPermit` |
| S08 | 排队到期不得发送；实际写入超时必须观察原 I/O | [TcpMemoryAdmissionTests](../../tests/PulseRPC.Server.Tests/Transport/TcpMemoryAdmissionTests.cs)：`QueuedFrame_ExpiredBehindPendingIoMustNotBeWritten`；[TcpNodeTransportConnectionTests](../../tests/PulseRPC.Server.Tests/Clustering/TcpNodeTransportConnectionTests.cs)：`SendAsync_PendingWriteDeadline_MustAbortAndObserveWriteBeforeReturning` |
| S09 | 已完成写入不被下一位写入者或调用方 continuation 阻塞 | [TcpNodeTransportConnectionTests](../../tests/PulseRPC.Server.Tests/Clustering/TcpNodeTransportConnectionTests.cs)：`SendAsync_CompletedWrite_MustNotWaitForTheNextWriter`；[TcpMemoryAdmissionTests](../../tests/PulseRPC.Server.Tests/Transport/TcpMemoryAdmissionTests.cs)：`SendCompletion_BlockedCallerContinuationMustNotBlockTheSender` |
| S10 | 节点序列化可与前一笔 I/O 并行；formatter 上下文不变 | [TcpNodeSerializationOutsideWriteLockTests](../../tests/PulseRPC.Server.Tests/Clustering/TcpNodeSerializationOutsideWriteLockTests.cs)：`SerializeCallback_MustRunWhileAnotherWriteStillHoldsTheConnectionWriteLock`；[TcpMemoryAdmissionTests](../../tests/PulseRPC.Server.Tests/Transport/TcpMemoryAdmissionTests.cs)：`SerializedSend_AfterAdmissionWaitMustSerializeOnTheCallingContext` |
| S11 | 加密序号与上线路径一致；已提交帧不造成序号空洞 | [TcpEncryptedSendOrderingTests](../../tests/PulseRPC.Server.Tests/Transport/TcpEncryptedSendOrderingTests.cs)：`ConcurrentEncryptedSends_MustReachTheWireInSequenceOrder`、`EncryptedSend_MustNotHoldTheOrderingSectionWhileAFrameIsBeingWritten`、`CancelledQueuedEncryptedFrame_MustStillReachTheWireToAvoidSequenceGaps` |
| S12 | 小帧合并保持顺序、较早期限和每个 owner 的生命周期 | [TcpMemoryAdmissionTests](../../tests/PulseRPC.Server.Tests/Transport/TcpMemoryAdmissionTests.cs)：`AlreadyQueuedSmallFrames_MustShareOneWriteAndPreserveFrameOrder`、`CoalescingWithoutSpareMemory_MustFallBackToIndividualWrites`、`CoalescedWrite_MustKeepAllOwnersUntilActualCompletion`、`CoalescedWrite_MustUseTheEarlierFrameDeadline` |
| S13 | 归还失败及连接失败不遗漏名额、信号和其他帧清理 | [TcpMemoryAdmissionTests](../../tests/PulseRPC.Server.Tests/Transport/TcpMemoryAdmissionTests.cs)：`PoolReturnFailure_MustCompleteAcceptedSendsAndReleaseCapacityAndAdmission`、`HalfFrameWriteFailure_MustAbortAndCompleteQueuedFramesFalse`；[TcpSendBufferLifecycleTests](../../tests/PulseRPC.Client.Tests/TcpSendBufferLifecycleTests.cs)：`FullQueueCancellationAndDispose_MustReturnEveryRentedBufferExactlyOnce` |
| S14 | 节点关闭等待真实操作退出，保留原始异常与取消身份 | [TcpNodeTransportConnectionTests](../../tests/PulseRPC.Server.Tests/Clustering/TcpNodeTransportConnectionTests.cs)：`Dispose_ActiveWrite_MustRetainLifetimeResourcesUntilWriteExits`、`Dispose_WhileWriteIsCompleting_MustPreserveOriginalWriteFailure`、`Dispose_WhileQueuedWriteIsCancelled_MustPreserveCallerCancellation` |
| S15 | 旧 generation 不重发已执行请求、不伤害新连接 | [TcpNodeConnectionGenerationTests](../../tests/PulseRPC.Server.Tests/Clustering/TcpNodeConnectionGenerationTests.cs)：`RetiredExecutedRequest_MustNotReplayOrInvalidateReplacement_AndNextRequestMustRecover` |
| S16 | 响应直送不越过积压，且只适用既有连接类型与并发配置 | [ResponseQueueTests](../../tests/PulseRPC.Server.Tests/Processing/ResponseQueueTests.cs)：`QueuedResponse_MustNotBeBypassedByDirectSend`；[ResponseProcessorTests](../../tests/PulseRPC.Server.Tests/Processing/ResponseProcessorTests.cs)：`TcpResponse_OnlyMultiplexedConnectionsMustBypassThePump`、`DirectSend_NonTcpChannel_MustFallBackToThePump` |
| S17 | 响应在途计入总容量，慢连接不占满其他连接的预算 | [ResponseProcessorTests](../../tests/PulseRPC.Server.Tests/Processing/ResponseProcessorTests.cs)：`ActiveSends_MustConsumeGlobalResponseCapacity`、`SlowLaneQuota_MustLeaveGlobalCapacityForHealthyLane`、`DirectSend_StopMustDrainInFlightSends` |
| S18 | KCP 容量、立即刷新及周期/输出串行约束不变 | [KcpServerTransportTests](../../tests/PulseRPC.Server.Tests/Transport/KcpServerTransportTests.cs)：`SendAsync_WithUnacknowledgedMessages_RespectsConfiguredCapacity`、`SendAsync_NewMessage_MustNotWaitForTheNextPeriodicUpdate`；[KcpSendFlushTests](../../tests/PulseRPC.Server.Tests/Transport/KcpSendFlushTests.cs)：`SendFlush_BetweenTicks_MustPreservePeriodicDeadlineAndUnexpiredSegments`、`SendFlush_DuringOutput_MustRetainRequestWithoutOverlappingCallbacks` |

真实 TCP、握手、重连及 wire 变换还由 Client/Server 完整测试套件覆盖。完整回归与子集运行方式见[测试指南](../guides/testing.md)。本矩阵不改变 `ITransport.SendAsync` 的公开签名，也不把节点内部异常映射推广为所有传输的行为。

## 现有诊断能力与边界

| 现有来源 | 可以回答 | 不能直接回答 |
| --- | --- | --- |
| `RuntimeQueueMetrics` | 注册队列的容量、深度、高水位、已埋点位置的入队等待与拒绝累计、关闭后注销 | 普通 TCP 的发送槽等待、编码顺序等待及准入拒绝；节点写许可等待及准入拒绝；各阶段耗时。节点继承的 `transport.tcp.send` 队列未承担其正常数据面发送，零深度不表示节点无等待 |
| `rpc-soak` 的 samples / summary | 进程 CPU、分配、GC、线程池工作、各 traffic/phase 成败与延迟、队列汇总和清理 | 每个 RPC 的内部排队/编码/I/O 时段；按队列名称汇总后的连接级差异 |
| 固定集群探针 | 固定 c=32、1 KiB、A→B→C 的吞吐、p50/p99、CPU/成功和分配/成功 | 无额外诊断时的阶段拆分；不能与客户端混合场景按总吞吐直接比较 |
| EventPipe 托管线程采样、AllocationTick、Contention | 采样到的方法栈、分配类型；对已有 Start/Stop 离线配对可取得 Monitor 等待时长 | 精确 CPU 占比、每个对象的分配字节、异步许可等待耗时；inclusive 方法栈会重叠，不能求和 |
| 主机 CPU 采样 | 当前进程与后台进程负载、采样器自身耗时、无法归属的 CPU | 自动排除全部外部干扰；不能据单次配对归因性能增减 |

诊断与 P1 验收分开保存。诊断使用当前代码冻结输入，先执行无 profiler、开启 profiler、再次无 profiler 的同工作负载观察，并保存每次退出码、失败、输入哈希、运行时版本和主机负载。该顺序只能暴露采样与环境差异，不能单独估算 profiler 的因果开销或宣布无回退。

原 P1 客户端场景的服务端每连接执行并发为 `1`，响应走 worker；不能用它证明多路复用 TCP 响应直送的收益。正常 1 KiB 发送的结果也不替代加密、压缩、大帧或握手的专项性能测量。这些分支的语义证据与性能证据应分开记录。

离线锁等待分析按进程和线程配对 `Contention/Start` / `Stop`，显式报告漏配、重叠和缺少时长的事件；从 `DurationNs` 计算等待时长。跨线程累计时长不等于 CPU 时间、测试时长或 RPC 延迟，也不包含挂起的 Channel / Semaphore 异步等待。归属栈应识别实际声明的方法，不能仅因框架方法的泛型参数含有 `PulseRPC` 就将该栈帧归为 PulseRPC 声明的方法。

若增加观测，先确认现有数据缺少哪个具体答案。优先补离线分析或基准侧采集；需要修改热路径时，另外验证关闭采集与开启采集的开销。不得为取得统一图表而改动准入、取消、编码顺序、发送完成时机或正式验收参数。

当前诊断记录见 [发送路径诊断](../../perf/BenchmarkApp/baselines/send-path-diagnostics-20261120.json)。该记录包含本轮环境限制与观测缺口，不替代 [P1 已验收记录](../../perf/BenchmarkApp/baselines/p1-opt40-20261105.json)。
