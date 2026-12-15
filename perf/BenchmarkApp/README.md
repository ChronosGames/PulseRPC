# PulseRPC Benchmark

PulseRPC 性能基准测试工具。

## 项目结构

```
PulseRPC.Benchmark/           # 主项目
├── Program.cs                # CLI 入口
├── Models/                   # 配置和结果模型
├── Scenarios/                # 测试场景
├── Clustering/               # 真实三节点 TCP 拓扑与基准
├── Server/                   # 服务端实现
├── Client/                   # 客户端运行器
└── Reports/                  # 报告生成

PulseRPC.Benchmark.Contracts/ # 契约定义
├── IBenchmarkHub.cs          # Hub 接口
└── Messages.cs               # 消息定义
```

## 构建

```bash
cd perf/BenchmarkApp
dotnet build
```

## 使用方法

### 1. 启动服务端

```bash
dotnet run -c release --project PulseRPC.Benchmark -- server --tcp-port 12345
```

### 2. 运行客户端测试

**查看可用场景：**
```bash
dotnet run --project PulseRPC.Benchmark -- list
```

**延迟测试（Latency）：**
```bash
dotnet run -c release --project PulseRPC.Benchmark -- client latency --port 12345 --iterations 100000 --warmup 100
```

```
═══════════════════════════════════════════════════════════════
  基准测试结果: latency
═══════════════════════════════════════════════════════════════

  状态: 成功
  开始时间: 2026-01-22 15:20:52
  结束时间: 2026-01-22 15:21:04
  总时长: 11.39 秒

  ─── 延迟指标 ───────────────────────────────────────────────
  样本数:     100,000
  平均延迟:   0.104 ms
  最小延迟:   0.072 ms
  最大延迟:   9.237 ms
  P50:        0.098 ms
  P90:        0.120 ms
  P95:        0.131 ms
  P99:        0.193 ms
  标准差:     0.054 ms

  ─── 吞吐量指标 ─────────────────────────────────────────────
  总操作数:   100,000
  成功:       100,000
  失败:       0
  成功率:     100.00%
  OPS:        8776.11 ops/s

═══════════════════════════════════════════════════════════════
```

**吞吐量测试（Throughput）：**
```bash
dotnet run -c release --project PulseRPC.Benchmark -- client throughput --port 12345 --connections 10 --duration 30
```

```
═══════════════════════════════════════════════════════════════
  基准测试结果: throughput
═══════════════════════════════════════════════════════════════

  状态: 成功
  开始时间: 2026-01-22 15:19:57
  结束时间: 2026-01-22 15:20:28
  总时长: 30.95 秒

  ─── 延迟指标 ───────────────────────────────────────────────
  样本数:     251,883
  平均延迟:   0.112 ms
  最小延迟:   0.070 ms
  最大延迟:   25.848 ms
  P50:        0.099 ms
  P90:        0.123 ms
  P95:        0.142 ms
  P99:        0.210 ms
  标准差:     0.322 ms

  ─── 吞吐量指标 ─────────────────────────────────────────────
  总操作数:   251,892
  成功:       251,883
  失败:       9
  成功率:     100.00%
  OPS:        8169.40 ops/s
  数据传输:   491.96 MB
  带宽:       15.96 MB/s

═══════════════════════════════════════════════════════════════
```

**上传带宽测试（Upload）：**
```bash
dotnet run -c release --project PulseRPC.Benchmark -- client upload --port 12345 --size 65536 --duration 30
```

**下载带宽测试（Download）：**
```bash
dotnet run -c release --project PulseRPC.Benchmark -- client download --port 12345 --size 65536 --duration 30
```

**稳定性测试（Stability）：**
```bash
dotnet run -c release --project PulseRPC.Benchmark -- client stability --port 12345 --duration 300
```

```
═══════════════════════════════════════════════════════════════
  基准测试结果: stability
═══════════════════════════════════════════════════════════════

  状态: 成功
  开始时间: 2026-01-22 15:57:47
  结束时间: 2026-01-22 16:02:47
  总时长: 300.04 秒

  ─── 延迟指标 ───────────────────────────────────────────────
  样本数:     100,000
  平均延迟:   0.127 ms
  最小延迟:   0.082 ms
  最大延迟:   27.598 ms
  P50:        0.116 ms
  P90:        0.142 ms
  P95:        0.161 ms
  P99:        0.225 ms
  标准差:     0.271 ms

  ─── 吞吐量指标 ─────────────────────────────────────────────
  总操作数:   2,231,850
  成功:       2,231,850
  失败:       0
  成功率:     100.00%
  OPS:        7439.50 ops/s

  ─── 资源指标 ───────────────────────────────────────────────
  平均内存:   6.52 MB
  峰值内存:   9.25 MB
  GC Gen0:    2684
  GC Gen1:    92
  GC Gen2:    3

  ─── 稳定性指标 ─────────────────────────────────────────────
  内存泄漏:   未检测到
  内存增长率: 316.89 KB/sample
  连接失败:   0
  内存样本:   11

═══════════════════════════════════════════════════════════════
```

### 3. 真实三节点 TCP 基准

该命令在同一进程内启动三个独立 PulseServer，外部用户上下文先进入 A 的 `GatewayFrontHub`，节点间使用内置 `TcpNodeTransport`，每次计量请求均完整经过 `Gateway A -> B -> C`，并在 C 校验 claims、角色、权限及 bearer token 剥离：

```bash
dotnet run -c Release --project PulseRPC.Benchmark -- cluster-three-hop --warmup 200 --iterations 10000 --concurrency 8
```

CI 或本地快速验证使用 smoke 参数；它会把规模限制为最多 5 次预热、30 次计量和 2 并发：

```bash
dotnet run -c Release --project PulseRPC.Benchmark -- cluster-three-hop --smoke
```

输出包含 `ops/s` 以及端到端延迟 `p50/p95/p99`。

### 4. 传输与 Actor 高并发架构基线

该命令覆盖内置 TCP 发送队列的背压（`transport-tcp-send-queue`）、热 Actor 查找、Actor mailbox 背压、并发创建/移除，以及多个真实 Actor 共享 `object` 结果池的 Ask 调用。两个背压场景使用固定 200 微秒的受限消费者来稳定制造队列压力，不代表真实网络 RTT。Ask 场景经过 `PulseServiceBase` 邮箱并校验每次返回值，补充网络 soak 简化业务路由未覆盖的池化路径。报告同时记录吞吐量、端到端 `p50/p95/p99/max`、进程级分配字节/操作，以及从提交到开始消费的等待分布。报告 schema 已更新为 v3，与旧基线比较前需要使用相同负载重新采集。

仓库参考负载固定为 2,000 次操作和 32 个 worker；正式模式默认重复 3 轮，并逐指标报告中位数：

```bash
dotnet run -c Release --project PulseRPC.Benchmark -- architecture-baseline \
  --operations 2000 --concurrency 32 \
  --output baselines/architecture-reference-windows-x64.json
```

在同一台空闲机器、相同 Runtime/OS/GC 配置下比较新结果：

```bash
dotnet run -c Release --project PulseRPC.Benchmark -- architecture-baseline \
  --operations 2000 --concurrency 32 \
  --compare baselines/architecture-reference-windows-x64.json \
  --output architecture-current.json
```

`--max-regression-percent` 可在同机重复跑稳定后启用门禁；默认值 `0` 只报告差异。命令会拒绝 workload 或 schema 不一致的比较，并禁止在 Runtime、OS、CPU、进程架构或 GC 模式不同的环境中启用百分比门禁。分配量使用 `GC.GetTotalAllocatedBytes`，包含并发调度驱动开销，因此适合观察同环境趋势，不应当解释为单个 API 的纯分配量。CI 使用 `--smoke` 验证场景可运行，不把共享 runner 的易波动性能数值设为硬门禁。

### 5. RPC 持续并发与故障恢复

先以 Release 构建，再分别运行两条链路，避免同机负载互相干扰：

```bash
dotnet build PulseRPC.Benchmark/PulseRPC.Benchmark.csproj -c Release
dotnet PulseRPC.Benchmark/bin/Release/net10.0/PulseRPC.Benchmark.dll rpc-soak client --duration 600 --connections 8 --size 1024 --output artifacts/soak/client
dotnet PulseRPC.Benchmark/bin/Release/net10.0/PulseRPC.Benchmark.dll rpc-soak cluster --duration 600 --concurrency 32 --size 1024 --output artifacts/soak/cluster
```

客户端场景运行真实 TCP/KCP RPC，保持正常连接持续调用，同时向独立故障连接注入慢读、慢回调、UDP 丢包和断线重连。集群场景运行同一进程内三个独立 PulseServer，以真实节点 TCP、认证和路由执行 A→B 与 A→B→C 调用，对 C 注入停止/重启、连接重置、限速和双向黑洞。共享租约存储为进程内 CAS 存储；此场景不代表多进程崩溃或 Redis 网络分区验证。

集群场景使用 `UseGameNodeProfile()`，并显式把单连接并发从该配置的默认 16 调整为 32；每 shard 并发仍有界为 32。默认 32 个 worker 中有 21 个访问故障目标，若保持 16 个执行槽，黑洞会占满 A→B 共享连接的执行预算，正常请求也可能排队超时。容量边界由回归测试保留，库的默认配置未调整。部署时应根据共享节点连接上的故障并发和请求期限配置预算，不能把并发上限理解成自动提供业务隔离。

每 10 秒输出分类吞吐、成功与失败各自的延迟直方图，以及托管内存、进程内存、GC、线程和队列指标。正常连接与故障目标分开统计；故障期间允许的发送失败和超时不等同于正常连接成功。载荷错乱、重复执行、不符合预期的失败和超出期限的调用会明确记录，并使命令失败。

集群故障失败同时校验异常类型、请求时间与有界故障窗口，窗口在同一代 C 节点租约已观察到续租、且续租前后业务探针均成功后关闭；首笔成功可能使用即将过期的旧租约，不能单独作为恢复依据；跨节点丢失原始类型的错误需匹配同一操作的 B→C 转发失败记录。未知内部错误保持非预期，不能仅凭故障阶段或异常文本放行。转发记录使用固定 1024 槽，覆盖或缺失证据时保守分类。预期与非预期失败各按稳定诊断签名保留最多 64 条首例，重复错误不再占用样例额度；签名区分流量、阶段、故障 ID、分类原因、异常类型与代码、最多四层转发异常链和取消令牌状态，不包含请求 ID、时间或消息文本。每类结果另保留最多 256 个签名的累计计数及请求时间范围；超出容量的失败次数单列为 aggregate overflow，不能据此推断遗漏的不同签名数。聚合计数加 overflow 等于该类总失败数；保存样例数加 suppressed 也等于该类总失败数。时间关联不等于故障因果证明；失败延迟截至观测到异常时，不包含随后排空等待。

客户端意外连接失败另保留每条连接前 10 条诊断，包含异常链、连接代次、会话 ID 和 UDP 代理端点，不受预期丢包错误的采样上限影响。KCP 重连以新会话 ID 协商；同端点合法新会话会替换旧会话，跨端点占用的 ID 仍被拒绝。现有 wire 没有会话 epoch，无法保证识别所有迟到的合法旧握手，详见[传输模型](../../docs/concepts/transport-model.md)。

负载采用固定数量 worker，每次调用完成后发起下一次调用。延迟因此是该并发模型下的观测值，不能替代固定到达速率下的排队延迟或生产容量测试。直方图为固定容量，分位数近似；不会为每次请求保留样本。负载期间不强制 GC，预热、排空和清理后记录静默检查点。应结合后半程内存低点、GC 后存活量、队列和句柄数量判断保留增长，不能仅凭 Working Set 上升断言泄漏。

`--duration` 最少 60 秒，默认 600 秒；客户端 `--connections` 表示每种协议的正常连接数，每连接两个 worker，故障连接另计。集群 `--concurrency` 默认 32，正常请求 `--size` 默认 1024 字节。正式对比时保持机器、运行时、参数和其他负载一致；10 分钟通过仅说明这段观测窗口内的行为。

### 6. 导出结果

从仓库根目录比较 RPC soak 报告：

```powershell
./scripts/compare-rpc-soak.ps1 -Paths artifacts/soak/client, artifacts/soak/cluster | ConvertTo-Json -Depth 8
```

成功吞吐使用 baseline、fault、recovery 的实际总时长，包含跨阶段完成的成功请求，排除预热、清理及空闲等待。p50/p99 保留各流量、各阶段的原始分布，不能把分组或多轮的百分位加权平均为整体百分位。脚本保留失败轮次及错误计数。新报告记录 benchmark 和 server 程序集版本、模块标识；正式 A/B 还应保存源码差异、构建方式与 workload 参数，确保仅目标变量不同。

添加 `--output` 参数将结果保存为 JSON 文件：

```bash
dotnet run -c release --project PulseRPC.Benchmark -- client latency --port 12345 --output result.json
```

### 7. P1 冻结与配对复测

P1 的固定参数保存在 [p1-protocol.json](baselines/p1-protocol.json)。[opt40 验收记录](baselines/p1-opt40-20261105.json)保存 2026-11-05 的环境、源码内容指纹、逐轮数据、负向轮次、分阶段延迟和正确性审计；它是历史测量，不替代下一次运行的现场对照。

| 原口径验收结果 | opt40 |
| --- | --- |
| 固定集群 5 对吞吐提升中位数 | +11.15%，原门槛 ≥10% |
| 客户端 3 对吞吐提升中位数 | +6.16% |
| 原 P1 增量 3 对吞吐提升中位数 | +3.61% |
| 客户端 600 秒配对吞吐 | +2.74% |
| TCP 正常流量长测 p50 / p99 | p50 持平，p99 持平或下降 |
| KCP 正常流量长测 p50 / p99 | p50 约减半，p99 下降 35%–60% |
| 回归与清理 | 1,338 项回归；25 次运行成功；9 项 soak 清理后队列及注册数归零 |

个别短配对吞吐和 p50 曾回退，完整记录保留在 JSON 中。故障连接、握手和跨阶段样本也单独保留，其中长测 KCP 重连恢复 p99 增加 441.85%（两侧各 10 个样本），不能套用表中正常流量的延迟结论。集群故障注入包含 33 次按既有规则分类的预期 lease fencing，其中 2 次来自恢复探测；验收要求零**非预期**失败，不宣称注入故障没有错误。发送路径仍然独立。

从仓库根目录使用 PowerShell 7。完整配对入口目前面向 Windows，与这组验收环境一致；CI 只验证统计脚本、原定计划和短 smoke，不在共享 runner 上判定性能门槛。准备运行会构建和回归，测量运行不会构建，也不会暂停 IDE、WSL、安全服务或其他应用。完整配对应另行安排稳定负载窗口。

历史对照来自已归档的二进制目录，未随源码提交。先取回同一历史泵版的运行时与固定探针，以及原 P1 固定探针，替换下列路径；原始记录中的 `preCommitHead` 不能单独重建当时带未提交修改的对照。缺少归档时应先取回归档，不能把当前代码作为旧版对照。

```powershell
$controlRuntime = 'C:/P1Archive/pump/runtime'
$controlFixed = 'C:/P1Archive/pump/fixed/FixedProbe.dll'
$priorP1Fixed = 'C:/P1Archive/prior-p1/fixed/FixedProbe.dll'
$candidate = 'artifacts/p1/candidate'
$results = 'artifacts/p1/paired'

./scripts/prepare-p1-candidate.ps1 -OutputDirectory $candidate -ControlRuntime $controlRuntime
$run = @{
    Candidate = $candidate
    ControlFixedProbe = $controlFixed
    PriorP1FixedProbe = $priorP1Fixed
    OutputDirectory = $results
}
./scripts/run-p1-paired.ps1 @run -Stage Short -PlanOnly | Format-Table
./scripts/run-p1-paired.ps1 @run -Stage Short
./scripts/compare-p1-paired.ps1 -Directory $results | ConvertTo-Json -Depth 12
# 审查短配对的每个 traffic/phase 和负向轮次后，再进入原定三个 600 秒长测。
./scripts/run-p1-paired.ps1 @run -Stage Long
```

准备脚本强制 Release 重建，执行 Server/Client/Infrastructure 回归及架构 smoke，保存源码差异、测试报告与冻结输入。历史客户端对照只替换当前 `PulseRPC.Benchmark.dll/.pdb` 测量入口，保留旧运行时库；固定探针保持原实现。不要在测试之间替换这些文件。

短阶段依次运行 5 对 30 秒固定集群、3 对 60 秒客户端、3 对 30 秒原 P1 增量；每组从对照开始，按 AB/BA 交替。固定吞吐中位数不足 10% 时立即停止。长阶段顺序为旧客户端、新客户端、新集群，各 600 秒；两阶段校验同一组输入哈希。所有输出目录禁止覆盖，失败日志和轮次保留。`comparison.json` 中的缺失分布、负向变化和失败状态必须纳入审查；阶段 `Completed` 只代表执行完成，不自动授予验收通过。

库的实际程序集、deps/runtimeconfig、退出码、主机 CPU、受保护进程可读计数及清理状态均记录在结果目录。新构建的程序集版本可能因 Git 提交标识变化而不同，应以冻结 manifest 及源码内容核对，不能把构建 ID 变化误认为业务代码变化。大型 DLL、采样和原始日志继续保存在 `artifacts` 或外部归档。

## 命令行参数

### 服务端参数

| 参数 | 默认值 | 说明 |
|------|--------|------|
| `--tcp-port` | 12345 | TCP 监听端口 |

### 客户端参数

| 参数 | 默认值 | 说明 |
|------|--------|------|
| `--host` | localhost | 服务端主机地址 |
| `--port` | 12345 | 服务端端口 |
| `--iterations` | 10000 | 迭代次数 |
| `--duration` | 30 | 持续时间（秒） |
| `--connections` | 1 | 并发连接数 |
| `--size` | 1024 | 消息大小（字节） |
| `--warmup` | 100 | 预热迭代次数 |
| `--output` | - | 输出文件路径（JSON） |

### 三节点 TCP 参数

| 参数 | 默认值 | 说明 |
|------|--------|------|
| `--warmup` | 200 | 预热请求数 |
| `--iterations` | 10000 | 计量请求数 |
| `--concurrency` | CPU 核数 | 并发请求数 |
| `--smoke` | false | 启用短跑上限 |

### 架构基线参数

| 参数 | 默认值 | 说明 |
|------|--------|------|
| `--operations` | 2000 | 两个受限背压场景的操作数；非 smoke 时热查找至少 20 万次，生命周期至少 5,000 次 |
| `--concurrency` | `CPU * 4`，限制为 8–64 | 并发 worker 数 |
| `--repetitions` | 3 | 正式基准重复次数（1–9），报告逐指标中位数；smoke 固定为 1 |
| `--smoke` | false | 将规模限制为最多 250 次操作和 8 并发 |
| `--output` | - | JSON 结果输出路径 |
| `--compare` | - | 旧 JSON 基线路径 |
| `--max-regression-percent` | 0 | P95、分配、等待或吞吐回归超过阈值时失败；0 仅报告 |

## 测试场景说明

| 场景 | 说明 |
|------|------|
| `latency` | 测量单次 RPC 调用的往返时间（RTT） |
| `throughput` | 测量系统的吞吐量和处理能力 |
| `upload` | 测试客户端到服务端的数据传输带宽 |
| `download` | 测试服务端到客户端的数据传输带宽 |
| `stability` | 长时间运行测试，监控内存泄漏和连接稳定性 |

## 测试结果

```
═══════════════════════════════════════════════════════════════
  基准测试结果: latency
═══════════════════════════════════════════════════════════════

  状态: 成功
  开始时间: 2026-01-22 15:07:30
  结束时间: 2026-01-22 15:07:42
  总时长: 12.39 秒

  ─── 延迟指标 ───────────────────────────────────────────────
  样本数:     100,000
  平均延迟:   0.113 ms
  最小延迟:   0.076 ms
  最大延迟:   16.300 ms
  P50:        0.105 ms
  P90:        0.134 ms
  P95:        0.148 ms
  P99:        0.218 ms
  标准差:     0.101 ms

  ─── 吞吐量指标 ─────────────────────────────────────────────
  总操作数:   100,000
  成功:       100,000
  失败:       0
  成功率:     100.00%
  OPS:        8073.19 ops/s

═══════════════════════════════════════════════════════════════
```
