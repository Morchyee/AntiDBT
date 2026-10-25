# antiDBT Phase 5.6 T2 验收报告：统一翻译生命周期与并发安全

**执行者**：OpenCode（DeepSeek V4.1 Flash Free）  
**执行日期**：2026-10-25  
**分支**：`experiment/opencode-phase5.6`  
**T2 起始基线**：`e12809d`（T2 checkpoint：unified translation lifecycle、并发安全与交接文档）  
**验收结论**：**通过（Pass）**

---

## 1. 本阶段完成内容

T2 的目标不是新增一个翻译功能，而是把普通翻译、上下文回修、DisplayGroup 组合翻译全部纳入同一套可取消、可限流、可校验的作业生命周期。本阶段完成了以下内容：

1. **统一作业注册**
   - ContextualRevision 与 DisplayGroupRevision 均注册进 `TranslationScheduler.jobs`。
   - `CancelPending`、`CancelSegment` 和 `DisposeAsync` 能覆盖回修作业，不再存在脱离注册表的“影子任务”。
   - 每个作业拥有独立的 `Cancellation` 与 `Attempt` 票据，终态清理时只有仍指向自己的注册项才会被移除。

2. **物理请求全局限额**
   - 新增进程级 `TranslationRequestGate`，对所有向 `ITranslationProvider.TranslateAsync` 发起的物理调用计数，硬上限 16。
   - 计数不随 Scheduler 重建而重置，避免切换 Provider 后旧请求仍占用网络连接时出现无界并发。
   - Provider 返回 `null` Task、同步抛异常、超时后迟到完成等路径均保证计数归还。

3. **SourceVersion 提交资格校验**
   - `SubtitleStore.ApplyTranslation` / `ApplyTranslationError` 增加 SourceVersion 重载。
   - 旧版本响应、旧 Revision 响应、旧 Session 响应均被拒绝并写入诊断事件。
   - 错误回写同样受 SourceVersion 约束，避免过期错误污染新字幕。

4. **翻译优先级保护**
   - 新增 `TranslationPriority`：普通翻译为 0，ContextualRevision 为 1。
   - 同一 SourceVersion 下，低优先级响应不能覆盖已提交的高优先级回修。
   - 新 SourceVersion 会重置优先级，防止旧回修的优先级泄漏到新文本。

5. **取消、超时与 Dispose 竞态**
   - 超时释放 Scheduler slot 与作业注册，但迟到结果不会提交。
   - `DisposeAsync` 对并发调用共享同一个完成 Task，不重复执行清理。
   - `FlushAsync` 在结束后裁剪已完成 Task，避免长时间运行时的跟踪集合膨胀。
   - Provider 不响应取消时，Dispose 最多等待 3 秒，作业与槽位状态仍然收敛。

6. **原子提交与 DisplayGroup 交接**
   - 翻译提交保持一帧内的原子可见性；`Changed` 订阅者不会看到“Revision 已变但文本仍是旧版本”的中间状态。
   - DisplayGroup 组合译文始终保留在显示层，只有所有成员都取得精确译文后才原子清除，避免重复或丢失。
   - 精确译文不会误写入 DisplayGroup 的 fallback 字段。

---

## 2. 源码变更

| 文件 | 变更 |
|---|---|
| `src/AntiDbt.Core/TranslationScheduler.cs` | 回修作业统一注册与取消；全局物理请求计数；错误回写携带 SourceVersion；并发 Dispose；Task 跟踪清理；T2 内部诊断属性 |
| `src/AntiDbt.Core/SubtitleStore.cs` | SourceVersion 错误重载；TranslationPriority；低优先级覆盖拒绝；新源版本优先级重置 |
| `src/AntiDbt.Core/TranslationRequestGate.cs` | 新增进程级物理请求门（上限 16） |
| `src/AntiDbt.Core/AntiDbt.Core.csproj` | 向 `AntiDbt.Core.Tests` 暴露内部诊断属性 |
| `tests/AntiDbt.Core.Tests/T2ConcurrencyTests.cs` | 新增 14 个确定性并发竞态用例 |
| `tests/AntiDbt.Core.Tests/Program.cs` | 注册 T2 测试套件 |

---

## 3. 确定性测试设计

T2 测试不依赖随机 sleep 或概率性竞态，所有时序均由 `TaskCompletionSource`、显式 Gate 和轮询条件驱动：

- `GateTranslator` 让每个 Provider 调用停在可控的未完成 Task 上。
- `WaitAsync(predicate)` / `WaitForCountAsync` 以 5 ms 间隔等待确定性条件，并带超时失败信息。
- 每个用例结束统一执行 `CancelPending`、完成所有未决 Gate、`FlushAsync` 与 `DisposeAsync`，保证全局计数归零。

### 覆盖的 14 个场景

1. SourceVersion 拒绝迟到翻译
2. SourceVersion 拒绝迟到错误；低优先级翻译不得覆盖回修
3. Final 升级后旧 Revision 响应被拒绝
4. Session 切换后旧 Session 响应被拒绝
5. 陈旧 Schedule 快照不创建作业
6. Contextual 回修不会被更早的普通响应覆盖
7. 源文修正后 Contextual 回修过期
8. DisplayGroup 到精确译文的一帧交接
9. 取消 Segment 能阻止排队中的 ContextualRevision
10. 超时释放槽位且迟到结果被拒绝
11. 不配合取消的 Provider 与并发 Dispose
12. 全局 16 个物理请求硬上限与恢复
13. 原子提交期间快照一致
14. Pipeline 翻译过程中 Dispose

---

## 4. 测量结果

| 验证项 | 结果 |
|---|---|
| `dotnet build AntiDbt.sln` | 0 warning / 0 error |
| `AntiDbt.Core.Tests` | **139 / 139 通过**（T2 新增 14 项） |
| Core 重复运行 | 额外 3 轮，均 0 failure |
| `AntiDbt.Quality.Tests` | **38 / 38 通过** |
| Providers 测试 | 通过 |
| Providers.Multi | 86 / 86 通过 |
| CloudSpeech | 36 / 36 通过 |
| Language | 78 / 78 通过 |
| Domestic | 74 / 74 通过 |
| Windows / Diagnostics | 通过 |
| T2 套件耗时 | 约 1.4 s（含 1 秒超时用例） |
| 全局请求计数泄漏 | 0（套件前后均断言） |

详细结果保存在：
- `artifacts/core-tests.json`（139 项，0 failure）
- `artifacts/t2-run.log`
- `artifacts/quality-run.log`
- `artifacts/provider-tests.json`
- `artifacts/windows-tests.json`

> 注：T2 测试中的 1 秒超时是产品超时语义验证，不是随机等待；其余竞态均由 Gate 控制。

---

## 5. 安全与边界

- 未访问 `E:\AntiDBT`、`E:\AntiDBT-AG`。
- 未调用任何付费云 API；所有 Provider 测试使用本地 fixture 或脚本化 Provider。
- 未 push、未 merge、未发布。
- 未修改既有测试断言以“迁就实现”；仅新增 T2 套件。
- GUI/WPF 相关行为需人工确认的部分标记为 **Manual Verification Required**；T2 核心逻辑不依赖 GUI。

---

## 6. 未解决问题

1. **人工回放验证**：字幕窗口在高频回修下的视觉闪烁需要真实 WPF 运行确认 → **Manual Verification Required**。
2. **Provider 不合作上限**：物理请求门只限制“同时未完成”的调用数；如果 Provider 永久不释放 Task，计数会在进程生命周期内持续占用，这是 fail-closed 设计，不是泄漏。后续如需回收需 Provider 层超时或进程隔离。
3. **DisplayGroup 仅支持两成员**：沿用 Phase 5.5.5 设计，T2 未扩展为任意长度组合，避免改变既有语义。

---

## 7. 最新 Git 提交与后续

- T2 代码与报告提交：见本报告所在 checkpoint commit（提交信息 `test(phase5.6): verify T2 translation lifecycle concurrency and fix races`）。
- 下一阶段：**T3 有界上下文与术语一致性**。
  - `UserGlossary` / `TerminologyService` 精确词边界匹配
  - 1200 字符上下文预算与术语/最近句优先
  - `ContextFingerprint` 与翻译缓存版本化
  - LLM System Prompt 结构化术语注入
  - 主备 Provider 术语一致性测试
