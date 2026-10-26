# antiDBT Phase 5.6 最终合并门禁

**最终决策：CONDITIONAL PASS**

**审计日期：2026-10-26**
**范围：真实源码审查、历史版本同脚本对照、可控 Provider 运行实验、双版本性能与兼容性、全量自动化。**

仅在下列条件全部满足后允许合并；**原待审分支仅含 `ee849ed` 的状态不满足条件**：

1. 合入本报告对应的 Scheduler 修复、永久回归测试及证据，不能只合入历史计数修复。修复、测试工具和验收证据分开创建本地提交；集成者须核对下述源码指纹及第 10 节收尾记录。
2. 明确接受并发契约：每个 Scheduler 的实际未完成 Provider 调用最多 2，实际回修最多为该实例构造时配置；跨 Scheduler 重建仍采用既有**进程级 16 请求硬上限**，不是进程级 2/回修配置上限。若发布要求跨实例也严格遵守当前配置，本门禁不授权该要求下的合并，必须先统一进程级配额并补充验证。
3. 接受安全与可用性取舍：忽略取消且永不完成的 Provider 会持续占用物理配额；不能同时承诺“实际并发不超限”和“无条件立即启动替代请求”。排队尝试可取消/超时，Provider 返回后已验证恢复。
4. 对关闭功能时的明确差异作出接受决定，尤其 `CancelPending` 后缓存清空导致重复请求数增加；不得继续宣称完全等价或零行为差异。
5. 完成本报告末尾真人操作清单，全部标记为 **Manual Verification Required**，不以自动化 WPF smoke 代替。

## 1. 安全环境与版本身份

- 起始 `git status --short --branch` 无已有修改；HEAD 为 `f2e5caa9509ee07c79d4b8e9cab76e14e18391d5`，原分支 `experiment/phase5.6-independent-fixes`。
- 已验证祖先依赖：`efc9cac` → `ee849ed` → 起始 HEAD；不以报告声称的依赖替代 Git 检查。
- 使用新分支 `audit/phase5.6-final-merge-gate`，未覆盖原分支、未清理用户文件。
- 历史实验使用独立 detached worktree：`E:/AntiDBT-audit-efc9cac`、`E:/AntiDBT-audit-ee849ed`；兼容性 worktree 为 `E:/AntiDBT-OC-compat-v055`。
- Windows x64，SDK `10.0.402`，.NET `10.0.13`。运行日志及脚本均保留。审计实验阶段未执行 commit；收尾阶段仅创建本地提交，不执行 push、merge、rebase、tag 或发布。
- C# LSP 返回没有配置服务器，因此使用实际源码、编译和运行实验；没有伪称完成 LSP 引用检查。

最终生产文件 `src/AntiDbt.Core/TranslationScheduler.cs` SHA256：

`9E052A6EDAB71432EA8554A032EAB19B36050B6423106CE884C260C442CD6466`

同一最终回归源 `tests/AntiDbt.Core.Tests/MergeGateConcurrencyTests.cs` SHA256：

`379669A0CF6774A6E5EB6697A4F43532A47DC6FEF10D0B0EF8548745893BC8F7`

完整命令、同步方式和审计实验时的源文件指纹：[concurrency-metadata.json](evidence/concurrency-metadata.json)。其中 `commitsCreated: false` 描述实验阶段；后续本地提交及提交前验证见第 10 节。以上字节身份标识实测源码，不能用起始 HEAD 代替补丁身份。

## 2. F-IND-09 最终判定

### 2.1 `Interlocked.Exchange` 证明的范围

`Job.TryReleaseRevisionSlot()` 对初始为 0 的字段执行原子 Exchange(1)：只有第一次返回旧值 0，其余调用返回 1。同一 Job 的释放标记因此最多成功一次；它是原子读改写，不是 CompareExchange/CAS。

`ee849ed` 修复了已登记 Job 在 `CancelSegment` 与晚到 `finally` 之间的重复递减。**它没有证明实际 Provider 并发安全，也没有保证所有已增加的配额都已登记到 Job。** 原报告“根治实际并发”推论撤回。

### 2.2 三类数值不能混用

| 观测 | 所表示的生命周期 | 不能证明的内容 |
|---|---|---|
| `ActiveConcurrentRevisions` / `ActiveSlotCount` | Scheduler 的逻辑回修预留与执行槽 | 取消后的底层调用是否已经返回 |
| `tasks` 中尚未完成的调度 Task | 调度状态机，包括等待准入的任务 | 已脱离逻辑任务的 raw Provider Task 数 |
| 假 Provider 的未完成返回 Task / 同时在途调用 | 从进入 `TranslateAsync` 到手动门禁完成 | SDK Task 结束后远端服务器是否仍处理 HTTP 请求 |

实验 Provider **故意完全忽略 CancellationToken**，返回值仅由独立 TaskCompletionSource 门禁完成。逻辑取消并 Flush 后，逻辑槽和调度 Task 可以已经归零，而两个 raw Provider Task 仍未完成。历史版继续启动两个请求，实际在途达到 4；不能拿逻辑计数正确掩盖该事实。

### 2.3 计数与结束路径审查

| 路径 | 审查结果与修复后的所有权 |
|---|---|
| 回修准入 | 唯一增加点在 `TryTriggerContextualRevision`；配额检查、增加、ticket 准备和 Job 登记现在处于同一 `sync` 临界区 |
| DisplayGroup ticket 准备失败 | 同一临界区内回滚刚增加的逻辑配额，不与 CancelPending 的会话清零交错 |
| 同 key 替换、Schedule 抢占、CancelSegment | 取消 Job，并以单次释放标记释放逻辑配额；不释放仍在运行的 Provider 物理租约 |
| 两类回修的 finally | 使用同一个释放标记；仅在字典仍指向本 Job 时删除，不能移除后来登记的新 Job |
| 普通任务结束及 128 Job 淘汰 | 普通任务不持有回修计数；淘汰的回修仍由取消后的 finally 释放，属于延迟回收而非提前释放 |
| CancelPending / DisposeAsync | 将旧 Job 标记已释放再清空逻辑配额；晚到 finally 不减新会话计数；物理租约不清零 |
| FlushAsync | 等待调用时捕获的调度 Task 快照，不承诺所有 raw Provider 调用已返回，也不包含之后新调度的任务 |
| BeginSession | 属于 SubtitleStore，不直接重置 Scheduler；流水线会先 CancelPending。保留历史和迟到结果隔离已由测试覆盖 |

物理租约在 `ExecuteTranslateWithAccountingAsync` 中统一获取，覆盖普通、ContextualRevision 和 DisplayGroupRevision 三条实际调用路径。回修先取得回修租约，再取得总请求租约；等待取消、全局门拒绝、同步异常或 null Task 均回滚已取得租约。进入 Provider 后，只有 raw Task 完成的 continuation 释放物理租约，观察故障异常，逻辑 WaitAsync 取消不能释放它。

continuation 只捕获两个租约对象，不为一个挂死请求额外保留整个 Scheduler/SubtitleStore。租约不在 DisposeAsync 中提前 Dispose，因为底层完成回调可以晚于 Dispose 返回。

**饥饿边界：**普通 Final 优先规则没有改动；物理配额等待不重置现有 deadline。永久挂死的两次调用会阻止本实例新增实际请求，这是有界并发的必要取舍，不声称可强制终止不合作插件，也不证明所有负载下回修绝无饥饿。固定门禁实验已验证底层返回后普通请求和等待回修均可恢复。

## 3. 同一最终脚本的修复前后红绿对照

所有版本使用**同一份最终回归源码与入口**；不是各版本分别编写“容易通过”的测试。每个场景、每个版本重复 100 次；Release，失败消息和次数直接记录于 JSON。

| 最终场景 | `efc9cac` 通过/100 | `ee849ed` 通过/100 | 最终审计补丁通过/100 |
|---|---:|---:|---:|
| CounterLateFinally：取消旧回修并等待其真正 finally，另一个回修仍被门禁阻塞 | 0 | 100 | 100 |
| PhysicalLimitAcrossCancellation：两个 raw 调用未完成，取消并切会话后再调度两个请求 | 0 | 0 | 100 |
| RevisionPhysicalLimit：配置回修并发 1，旧 raw 回修未返回时尝试下一次回修 | 0 | 0 | 100 |
| ReservationSurvivesCancelPending：已加配额但尚未登记时取消 | 0 | 0 | 100 |

旧版的最终失败原因分别为：

- `DOUBLE RELEASE: logical revisions=0; rev2 raw task incomplete=True`。
- `PHYSICAL LIMIT EXCEEDED: logicalSlots=2; schedulerTasks=2; rawTasks=4; providerPeak=4; limit=2`。
- `REVISION PHYSICAL LIMIT EXCEEDED: logicalRevisions=1; rawRevisions=2; limit=1`。
- `UNOWNED RESERVATION: registeredRevisions=1; logicalRevisions=0`。

**新增问题及最小修复：**

- **F-MG-01 / High：逻辑取消提前释放实际请求容量。** 增加实例级总请求与回修 SemaphoreSlim 租约，并将释放绑定到 raw Provider Task 完成；保留快速逻辑取消和有限 Dispose。
- **F-MG-02 / High：回修预留与登记之间 CancelPending 清零。** ticket 准备、配额预留和登记统一受 `sync` 保护，去除重复的登记分支。此临界区可能等待 Store monitor；已审查内部 Store validator 不反向获取 Scheduler monitor，受控双 monitor 场景 100 次无死锁。不是对任意外部回调的形式证明。

同步不是 `Task.Delay` 碰运气：FIFO 单线程 SynchronizationContext 推进实际状态机；Channel/TCS 保持 Provider 不完成；等待捕获的旧调度 Task 集证明旧 finally 已执行。登记实验直接调用真实 private trigger，绕开 Schedule 中无关的 final-window monitor，使用真实 Scheduler/Store monitor 和线程等待状态控制交错；生产代码没有测试 hook。

原始结果：[efc9cac](merge-gate-efc9cac.json)、[ee849ed](merge-gate-ee849ed.json)、[最终补丁](merge-gate-fixed.json)。仅有物理租约修复、尚无登记原子性修复时的 [中间结果](merge-gate-physical-fix-only.json) 为前三项通过、登记场景 100 次失败，保留了第二次修复的红绿证据。

复现命令（在仓库根目录，各命令单独执行）：

```powershell
dotnet run --project tests/AntiDbt.MergeGate.Audit -c Release -p:AuditCoreRoot=E:/AntiDBT-audit-efc9cac/src/AntiDbt.Core -- 100 E:/AntiDBT-OC/docs/research/phase5.6/merge-gate-efc9cac.json
dotnet run --project tests/AntiDbt.MergeGate.Audit -c Release -p:AuditCoreRoot=E:/AntiDBT-audit-ee849ed/src/AntiDbt.Core -- 100 E:/AntiDBT-OC/docs/research/phase5.6/merge-gate-ee849ed.json
dotnet run --project tests/AntiDbt.MergeGate.Audit -c Release -- 100 E:/AntiDBT-OC/docs/research/phase5.6/merge-gate-fixed.json
```

永久测试共用该回归源，替换了原 `Task.Delay(100)` 的 T5 双减测试。旧“忽略取消也必须立即启动第三请求”测试已删除，改为验证物理上限及恢复；进程级 16 请求测试改用连续销毁/重建的多个实例，不再要求单实例累积 16 个 raw 调用。

## 4. 实际 Provider 上限：已验证与限制

- 单实例跨 CancelPending/BeginSession：两个旧调用未返回时，新请求只等待准入，实际未完成调用不超过 2；旧调用返回后新请求完成，旧会话译文不污染新会话。
- 单实例回修配置 1：逻辑计数可先归零，但 raw 回修仍占回修物理租约；后续回修等待，不突破 1，释放后可成功应用。
- Dispose/reconfiguration 跨实例：现有 process-wide `TranslationRequestGate.Limit=16` 保持不变。全量 T2 场景用多个已 Dispose 的 Scheduler 保留 raw 调用，验证第 17 次被 fail-closed 拒绝、全部返回后可恢复。**进程实际在途可以超过某一个实例的 2；未把 16 宣称为配置值 1 或 2。**
- Provider Task 已取消/完成、但远端服务仍在处理的情况，无法通过进程内 Task 门禁证明。此次不是付费远端服务压测，不能声称验证了网络服务端实际并行度。

## 5. 性能复核：真实优化前后实现

优化前为 T6 直接前驱 `d1f38a60956ae41ece920272d2d7b6725d19e98a`；优化提交 `76ebbeed7fdaf364c4a7c336e9679a12ad6f4d59`；后版为真实工作树源码快照。脚本导出完整原文件，双程序集 `extern alias` 调用，没有手写近似算法。后版还包含 `efc9cac` 输出上限保护，所以这是前驱至当前的对照，不声称严格分离单个改动的因果贡献。

Release；同进程同输入；关闭 TieredCompilation/PGO；每项每版 3 次预热、15 轮测量，交替先后顺序，保留全部 180 条样本，无异常值剔除。P50/P95 为 nearest-rank，15 个样本的 P95 即最大值；标准差为总体标准差。下表时间 ms，分配为同步调用线程累计托管分配均值 B，不是存活堆或原生内存；完整全进程分配也在原始统计中。

| 工作负载 | 版本 | P50 | P95 | 均值 | 标准差 | 线程分配 B |
|---|---|---:|---:|---:|---:|---:|
| Ring 读写 | 前 | 234.1368 | 271.4074 | 236.7955 | 16.7623 | 38,640,128 |
| Ring 读写 | 后 | 10.2830 | 11.3159 | 10.0253 | 0.9832 | 38,640,128 |
| Ring 持续覆盖 | 前 | 312.7659 | 365.5587 | 308.9761 | 41.1767 | 19,440,128 |
| Ring 持续覆盖 | 后 | 7.5900 | 21.6002 | 8.1657 | 3.8114 | 19,440,128 |
| StreamingPcmConverter | 前 | 54.4793 | 73.2626 | 54.9816 | 8.7246 | 12,912,064 |
| StreamingPcmConverter | 后 | 47.1127 | 59.7851 | 45.3963 | 6.6635 | 10,400,064 |
| Store 已有行更新 | 前 | 195.7454 | 297.2359 | 199.5128 | 34.9185 | 544,000 |
| Store 已有行更新 | 后 | 7.1681 | 10.9361 | 7.5564 | 1.7795 | 544,000 |
| Store 时序追加 | 前 | 271.4938 | 317.3053 | 273.6678 | 24.9115 | 496,792 |
| Store 时序追加 | 后 | 34.7047 | 38.9406 | 33.9735 | 3.9987 | 496,792 |
| Store 逆序插入 | 前 | 316.7896 | 385.5901 | 317.0534 | 28.2017 | 496,792 |
| Store 逆序插入 | 后 | 314.5687 | 333.9518 | 308.8669 | 19.8901 | 496,792 |

输入：固定种子 5606 的 3840 B PCM 包；Ring 容量 640000、预填 638080，每轮 10000 次写读（正常读 3840 B、覆盖读 1920 B）；Converter 为 48kHz/16bit/stereo，每轮 2000 包；Store 计时前预建 2000 行，计时内 1000 次调用，输入准备不计时。音频输入完整 SHA256 为 `FC62CF954AC1F14F5A56524363442776FB6F967DCF52D0D7F03BA0B12C883761`。

31 组真实前后一致性检查通过：4 种 Ring 容量各 1000 次操作、24 种整数 PCM 格式碎片转换、3 种 Store 更新模式。逐字节/逐行及完整哈希见 [parity.json](perf-audit/parity.json)。

**撤回旧“提升约 200%”及“完全消除二次分配”结论。** Converter 仍有拼接、上界及裁剪数组；Store 仅邻居比较是 O(1)，整个 ApplySource 仍有 FindIndex 等线性工作。逆序插入没有同等收益。没有绑核、温控、置信区间或显著性检验；测量窗口其他审计构建已暂停，但不宣称完全隔离操作系统负载。数据不能外推到 WPF 帧率或真实 ASR 端到端延迟。

复现：`pwsh -NoProfile -File tests/AntiDbt.Phase56.Perf/Run-PerfAudit.ps1`。环境、源码指纹、逐轮 CSV/JSON、均值/分位数及全进程分配位于 [perf-audit/](perf-audit/)。最终 Scheduler 修复未改变这三个被测实现。

## 6. 全开关关闭：以 v0.5.5 为基线

基线 tag `v0.5.5` → `7b88afaa954182ad716919ac8872baa813e7bbb3`。同一隔离 harness 编译并运行基线和**最终 Scheduler 指纹**对应源码。关闭 ContextAwareTranslation、ContextualRevision、SessionMemory、SemanticBoundaries、AdaptiveEnergy；历史版不存在的属性不注入，术语表默认空表。

两版各 14 场景 × 3 轮，场景断言均零失败；每轮 12 个归一化观测相同、2 个不同。**断言通过不代表完全等价。**

| 范围 | 已实测结果与边界 |
|---|---|
| 输出文本与顺序 | 长前文 1306 字符未截断，同时间戳按 ID 排序，排除未来句/Interim；有限分句流的文本、时间、批次输出相符 |
| 普通请求调度 | 两槽、Final 优先顺序 `s0,s1,s3,s2` 相符；不存在关闭开关后创建回修/DisplayGroup 的观测 |
| 上下文 | lookahead 为 null、前文完整、无语义等待事件，会话记忆为空 |
| 抢占与取消 | Final 抢占 Interim、CancelSegment、CancelPending 对在途/排队任务的取消信号和迟到结果隔离相符 |
| 错误与会话切换 | 通用异常、空响应、鉴权、限流、真实 1 秒超时的请求/字幕错误相符；clear:false 会话隔离相符 |
| **差异：同身份清空重建** | 基线 Provider 调用 1 次，将 `OLD` 写到 `new.`；当前调用 2 次并正确写 `NEW`。这是安全修复，不应恢复旧缺陷 |
| **差异：CancelPending 缓存生命周期** | 基线调用 1 次，当前调用 2 次，最终字幕相同；可能增加实际计费请求，需明确接受 |

新物理配额策略下，两个旧 Provider 均忽略取消且未返回时，新请求会等待；因此更不能以这些有限场景宣称任意时序下恢复旧调度行为。功能关闭时没有回修任务，不能把这组实验冒充“在途回修取消”验证；后者由启用功能的并发实验覆盖。

最终证据：[compatibility-final/](evidence/compatibility-final/)，含每个源文件 SHA256、两版构建日志、6 份运行 JSON、比较表和校验和；早期快照证据保留在 `evidence/compatibility/`，不冒充最终代码。

```powershell
pwsh -NoProfile -File docs/research/phase5.6/evidence/compatibility-harness/Run-Compatibility.ps1 -Repetitions 3 -EvidenceDirectory E:/AntiDBT-OC/docs/research/phase5.6/evidence/compatibility-final
```

未证明全部语言/输入、全部开关组合、非默认术语表、硬时长分割、真实远端服务、Native ASR/VAD 整链路兼容。原“100% 恢复旧行为”结论已从旧报告撤销。

## 7. 完整自动化结果

最终命令：

```powershell
pwsh -NoProfile -File tests/AntiDbt.MergeGate.Audit/Run-Automation.ps1 -Output docs/research/phase5.6/evidence/automation-final
```

Release solution build 成功，0 警告、0 错误。10 套标准自动化均 exit 0、无超时；按本轮实际输出统计如下，不沿用原报告的 571：

| 标准套件 | 通过 | 失败 | 口径 |
|---|---:|---:|---|
| CloudSpeech.Tests | 36 | 0 | 离线 SDK/gateway fixtures，不是真实云识别 |
| Core.Tests | 176 | 0 | 包含最终回归、取消、会话及既有流水线场景 |
| Diagnostics | 1 | 0 | 40000 事件合成运行，一次 pass，不计作 40000 条测试 |
| Domestic.Tests | 74 | 0 | 离线及自有 localhost，合成凭据 |
| IndependentAcceptance | 12 | 0 | 音频/Store/内存等边界和自动化 STA 模板测试 |
| Language.Tests | 78 | 0 | 注册表与配置/协议契约 |
| Providers.Multi.Tests | 86 | 0 | Provider 契约及异常路径 |
| Providers.Tests | 50 | 0 | 实际日志 50 条 PASS，含本地 Sherpa 模型/音频场景；不是旧表中的 49 |
| Quality.Tests | 38 | 0 | 质量评测工具行为，不是此次真人翻译质量评分 |
| Windows.Tests | 23 | 0 | Windows/DPAPI/PCM 及采集生命周期 fixtures |
| **标准总计** | **574** | **0** | 不与下列补充运行重复累加 |

额外执行：CloudSpeech `--native-smoke` 成功（仅 Azure native 资源创建/PCM 输入/释放，**未启动云识别**）；Providers.Multi `--localhost` 18 项零失败；Domestic `--offline` 42 项零失败。桌面真实进程 `antiDBT.dll --smoke-test` exit 0，176 个自动化检查零失败，产生实际渲染 PNG 与状态 JSON；已查看自动化截图，不能把模拟 DPI/程序化滚动当真人跨屏操作。

最终命令、退出码、超时标志、耗时：[automation-final/summary.json](evidence/automation-final/summary.json)。原始日志、桌面截图与 trace 均在同目录；之前完整通过的运行也保留在 `evidence/automation/`。标准测试按项目独立运行，没有因 solution 未列 Quality.Tests 而漏掉该项目。

### 中途失败与测试迁移

第一次物理上限修复后的 Core 为 175 项、1 项失败：`PipelinePublishesSplitBatchBeforeSchedulingMembers` 报 `A task was canceled.`。该 fixture 保持旧 P2 和新 U 未完成，还要等 V 进入后才释放 P2，隐含至少三次实际并发。已在首个 split Final 进入后返回过时 P2，仍验证迟到结果拒绝、批次原子性及 U/V 两种完成顺序；没有跳过用例、吞异常或降低目标并发断言。之后 Core 176 项零失败，完整最终运行再次通过。

早期并发实验原型的 6 次设置顺序失败、错误 monitor 门禁而停止的一次实验，以及嵌套 PowerShell 包装器的变量展开错误，均记录于 [intermediate-failures.json](evidence/intermediate-failures.json)。只有最终稳定同步脚本计入确定性复现；包装器报错没有被当成成功，最终独立入口的实际输出与源指纹另外保留。

## 8. 未验证风险与真人门禁

以下项目均为 **Manual Verification Required**，当前无真人通过证据：

- [ ] 真人滚轮/拖动历史、取消跟随及“回到底部”交接。
- [ ] 真实多显示器 100%/150%/200% DPI 跨屏、字体和窗口布局。
- [ ] 真机透明穿透、置顶、全局热键与全屏程序共存。
- [ ] WASAPI 物理设备热插拔、换声卡及恢复时延。
- [ ] 真实 DeepL/LLM 长句回修的闪烁/空白与可读性感知。

其他边界：跨实例硬上限与实例配置不是同一契约；真实远端请求存活期未测；不合作 Provider 可无限占用物理配额；有限场景不是无竞态的形式证明；本次没有重新开展真人音频/翻译质量基准。没有把这些风险伪装成 574 条自动化已覆盖。

## 9. 交付与合并约束

生产修改仅在 `TranslationScheduler.cs`；回归源及 Core runner/T2/T5/split fixture 同步迁移。独立历史回归入口、性能工具、兼容性脚本和全部原始证据可复现。旧 `FINAL-INDEPENDENT-ACCEPTANCE.md` 已标记被本报告取代，并修正 F-IND-09、性能和兼容性结论。

本报告的条件性许可适用于**带上述修复的审计工作树**，不是对原待审提交的背书。缺少任一前置条件，不允许仅凭历史 ACCEPT 或本轮测试总数合并/发布。没有自动执行任何合并、推送或发布。

## 10. 审计分支收尾与本地提交

本次收尾只检查已有差异、复核证据并提交；**未再次开展全仓审计，未修改生产代码或测试实现**。

初始 213 个待提交文件已逐个分类：生产代码 1 个、回归测试及 runner 5 个、测试工具 10 个、审计报告 2 个、证据与保留规则 195 个。逐文件清单及本次验证结果见 [closeout-verification.json](evidence/closeout-verification.json)；该收尾记录是另加的 1 个证据文件。没有发现应排除的意外修改、重复注册测试、生产测试 hook、临时调试代码、无关文件或待提交构建二进制。`bin/`、`obj/`、性能工具 `.generated/` 及 `artifacts/` 保持忽略，不删除用户文件。两轮自动化截图、早期兼容性及中间失败证据属于已明确标注的独立历史快照，予以保留。

### 提交前重新验证

```powershell
pwsh -NoProfile -File tests/AntiDbt.MergeGate.Audit/Run-Automation.ps1 -Output artifacts/phase56-closeout/automation
dotnet run --project tests/AntiDbt.MergeGate.Audit -c Release -- 100 artifacts/phase56-closeout/concurrency.json
```

- Release solution build：0 警告、0 错误。15 个构建/运行命令均 exit 0、无超时；10 套标准测试重新统计为 **574 通过、0 失败**。
- 同一回归源的四个并发场景各 100 次，**400/400 通过**；新生成的并发 JSON 与 `merge-gate-fixed.json` 字节完全一致。
- 补充运行：localhost 18 项、offline 42 项、native smoke 均成功；真实桌面进程 smoke exit 0，176 个检查全部通过，已查看实际渲染截图。仍不替代第 8 节真人操作。
- 最终兼容性元数据的 21 个当前 Core 源文件及 3 个 harness 文件 SHA256 全部匹配；两份兼容性目录的 `SHA256SUMS.txt` 各 17 项全部匹配。性能快照 22 个后版文件中 21 个与当前一致，唯一差异是已声明的修复前 Scheduler；被测 Ring、Converter、Store 未变化。没有重写历史哈希或重跑历史性能实验。
- 重新验证过程中捕获的 81 个生产及本轮测试/工具输入文件均未变化。原始收尾日志和截图留在忽略的 `artifacts/phase56-closeout/`，提交的收尾 JSON 保留命令结果、计数、源文件指纹和输出指纹，不再复制一整套重复截图。

### Git 字节身份与提交拆分

仓库现有 `core.autocrlf=true` 会将 CRLF 文本规范化为 Git blob 中的 LF；这不是测试后的代码修改。第 1 节 SHA256 是**实测工作树字节**，不能直接当作 Git blob 内容 SHA256。最终 Scheduler 的 Git blob 内容 SHA256 为：

`48896E819326BA7AE5D258954A547C4CE9CD8E418B616ADE0C4DE68BEDFFF98B`

它与实测 `9E052A6E…` 仅有 CRLF/LF 差异，已逐字节验证；回归源 Git blob 内容 SHA256 与第 1 节相同。收尾 JSON 同时记录实测源码、提交源码及证据的规范化指纹；在不同换行环境复核历史证据时须区分原始文件字节与规范化内容，不能把换行转换冒充功能变化。

已创建的两个独立本地提交：

- 并发安全修复：`45eb946ccddf25f7afc05d03be7eb462b481efd2`。
- 回归测试与复现实验：`a5914b617805d29e206d73f8483dfb496a900b6c`。

验收报告与必要证据单独提交，其完整 SHA 由最终交付消息及本分支 Git 历史标识，避免报告自引用自身提交 SHA。所有暂存路径均显式指定，并检查暂存清单、差异及字节身份，不使用 `git add .` 或 `git add -A`。

默认 `git diff --cached --check` 另报告 32 份原始日志的 EOF 空行；这些是工具捕获的真实输出，不为消除格式告警而裁剪或改写证据。报告新增文件的两处行尾空格已移除；使用单次 `git -c core.whitespace=-blank-at-eof diff --cached --check` 复核其余空白规则，不修改仓库配置。该例外不是测试失败，也不表示默认暂存检查零告警。

**收尾不提升许可等级：仍为 CONDITIONAL PASS，不是无条件允许立即合并。** 第 1 节并发契约、可用性/缓存差异接受决定及全部 Manual Verification Required 仍是合并前置条件；本次没有 push、merge、rebase、发布或删除用户文件。
