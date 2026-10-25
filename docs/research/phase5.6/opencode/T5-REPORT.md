# Phase 5.6 / T5 研发报告：有界会话记忆与安全译文回修

**执行周期**：2026-10-25  
**工作目录**：`E:\AntiDBT-OC`  
**核心分支**：`experiment/opencode-phase5.6`  
**测试覆盖**：全套回归 556/556 通过（Core 172/172、Quality 38/38、Providers 50/50、Windows 22/22、Multi 86/86、Language 78/78、Domestic 74/74、CloudSpeech 36/36）

---

## 1. 目标与背景

在实时连续语音识别与机器翻译流程中，先出现的未完从句（例如句尾停在连词、介词或助动词：`we can`、`because`）通常会率先以 Final 发布并完成首译。当紧随其后的完整从句（如 `continue.`）被识别并发布时，若仅按单句孤立翻译，先前句子的译文可能出现断层或语义歧义。

T5 的核心目标：**在绝对保障字幕实时性、可见性、稳定性的前提下，引入短期有界会话记忆（SessionMemory）与单次受控上下文回修（Contextual Revision），提升前后句语义连贯性，并严格防止无界重译、上下文漂移、过时覆盖与显示闪烁。**

---

## 2. 核心架构设计

### 2.1 短期有界会话记忆（`SessionMemory.cs`）

`SessionMemory` 是专为单 Session、单语言对、单路由设计的短期线程安全记忆容器：
- **Session 强隔离**：严格绑定 `_currentSessionId`；切换 Session 或调用 `PurgeSession` / `Clear` 时，原子清空所有双语对与实体，绝不跨会话泄漏。
- **条目与容量约束**：
  - 双语对上限：`_maxPairs = 32`（默认可调，超出驱逐最旧项）。
  - 命名实体上限：`_maxEntities = 64`（默认可调，超出驱逐最旧项）。
  - 字符总预算：`_characterBudget = 4000`（按源文与译文总字符累加，超额时按 FIFO 逐个剔除）。
- **硬时间 TTL（Time-To-Live）**：默认 `300s`（5 分钟），访问与记录时通过 `PruneExpiredLocked` 自动修剪过期条目。
- **动态失效（`InvalidateSegment`）**：当某段落发生源文修正（产生更高的 `SourceVersion`），旧 `SourceVersion` 的双语与实体记录立刻作废。
- **安全词法提取**：自动过滤常见英文虚词与停用词（`the`, `and`, `is`, `we`, `because` 等），仅保留首字母大写实词作为实体候选。

### 2.2 依赖身份冻结（`RevisionAttemptTicket` & `DependencyIdentity`）

每个发起的上下文修订尝试均被赋予不可变快照票据：
```csharp
public sealed record RevisionAttemptTicket(
    long PipelineEpoch,
    long SessionId,
    string SegmentId,
    int Revision,
    long SourceVersion,
    string AttemptId,
    string ContextFingerprint,
    string TermsVersion,
    string RouteVersion,
    IReadOnlyList<DependencyIdentity> Dependencies);
```
- **完整资格绑定**：捕获创建瞬间的调度器流水线代际（`PipelineEpoch`）、会话 ID、目标段落修订号与源版本号、上下文指纹、术语表指纹、路由版本以及所有前文与后文依赖段落的 `(SegmentId, Revision, SourceVersion)`。
- **双重校验**：在异步 MT 发出前（Pre-check）与回包提交前（Post-check）两次通过 `ValidateRevisionEligibility` 校验。

### 2.3 严密的资格校验规则（`ValidateRevisionEligibility`）

任意以下情况均拒绝回修提交并记录对应诊断事件：
1. **Pipeline Epoch 漂移**：调度器被取消或重启（`epoch-drift` $\rightarrow$ `contextual-revision-rejected-dependency-drift`）。
2. **路由漂移**：Provider 或 Model 配置发生变更（`route-drift` $\rightarrow$ `contextual-revision-rejected-dependency-drift`）。
3. **术语表指纹漂移**：术语库发生增删改（`terms-drift` $\rightarrow$ `contextual-revision-rejected-dependency-drift`）。
4. **目标段落被驱逐**：目标已超出 Store 历史窗口（`target-evicted` $\rightarrow$ `contextual-revision-rejected-stale`）。
5. **目标版本漂移**：目标段落发生了源文修改（`target-version-drift` $\rightarrow$ `contextual-revision-rejected-stale`）。
6. **依赖段落被驱逐**：使用到的前文或后文已不在 Store（`dependency-evicted` $\rightarrow$ `contextual-revision-rejected-dependency-drift`）。
7. **依赖版本漂移**：使用到的前文或后文被修正（`dependency-version-drift` $\rightarrow$ `contextual-revision-rejected-dependency-drift`）。

### 2.4 受控回修资格与护栏（Guardrails）

1. **未完句判定（`IsIncompleteClause`）**：仅尾部停在从句引导词、连词、介词、助动词、弱代词或逗号/分号的 Final 段落有资格触发回修。
2. **滑动窗口配额（Quota Guardrail）**：每 10 条 Final 句子中最多允许 2 次上下文回修（`MaxContextualRevisionsPerTenFinals = 2`），超限拒绝并记 `contextual-revision-quota-blocked`。
3. **并发上限（Concurrency Guardrail）**：全局同时在途的上下文回修严格限制为至多 1 个（`MaxConcurrentContextualRevisions = 1`），防止并行风暴，超限记 `contextual-revision-concurrency-blocked`。
4. **时效窗口（Window Guardrail）**：自目标段落被接收起超过 3 秒（`ContextualRevisionWindowSeconds = 3`）不再回修，记录 `contextual-revision-window-expired`。
5. **单次修订**：使用 `_retranslated` 集合确保每段至多修订一次，杜绝死循环。

### 2.5 优先级调度与饿死防护

在 `TranslationScheduler.ReleaseSlot` 中实施严格的分级优先级调度：
```
1. JobKind.Regular && IsFinal (最高优先级：新 Final 首译)
2. JobKind.Regular (普通优先级：Partial 实时草稿)
3. JobKind.ContextualRevision / DisplayGroupRevision (后台低优先级)
```
- 底层槽位释放时，等待中的新 Final 永远先于后台回修获得并发槽，**回修绝不挤占或饿死首译**。
- 物理请求受 T2 的 `TranslationRequestGate`（上限 16）保护。

### 2.6 字幕展示安全与防闪烁

1. **回修过程不抹除**：回修请求在途或等待期间，旧有效译文持续正常展示。
2. **失败/超时安全降级**：回修发生网络异常、超时或取消时，绝不调用 `ApplyTranslationError`，绝不擦除已有译文，绝不在字幕区弹错，确保 **零闪烁、零白屏**。
3. **原子交接**：成功回修通过 `SubtitleStore.ApplyTranslation(..., ContextualRevisionPriority)` 原子提升。
4. **实质变更立刻纠正**：若原文发生否定词增删或数字修正，通过既有 `ApplySource` 立刻清除旧译文并重新翻译，不因防闪烁导致错误译文残留。

---

## 3. 实验配置与能力矩阵

### 3.1 配置参数（`TranslationConfiguration`）

| 参数 | 默认值 | 作用范围与说明 | 可调性 |
| :--- | :--- | :--- | :--- |
| `EnableContextualRevision` | `true` | 全局开关：是否允许对未完从句执行后台受控回修 | 动态配置 / 可完全关闭 |
| `MaxContextualRevisionsPerTenFinals` | `2` | 护栏：每 10 条 Final 中回修的最大次数 | 整数 0~10 |
| `MaxConcurrentContextualRevisions` | `1` | 护栏：同时在途的后台回修逻辑槽位上限 | 整数 1~2 |
| `ContextualRevisionWindowSeconds` | `3` | 护栏：允许回修的时间窗口（秒） | 整数 1~10 |
| `EnableSessionMemory` | `true` | 开关：是否启用短期会话记忆 | 布尔值 |
| `SessionMemoryTtlSeconds` | `300` | 记忆存活时间（秒，默认 5 分钟） | 整数 10~3600 |
| `SessionMemoryMaxEntities` | `64` | 实体词最大保留项数 | 整数 1~256 |
| `SessionMemoryMaxPairs` | `32` | 双语对照最大保留句对数 | 整数 1~128 |
| `SessionMemoryCharacterBudget` | `4000` | 记忆总字符预算 | 整数 500~20000 |

### 3.2 Provider 能力矩阵与适配模式

| Provider | 结构化前文 Context | 结构化后文 Lookahead | 术语表 Glossary | 回修执行模式 |
| :--- | :---: | :---: | :---: | :--- |
| **DeepL** | 原生 `context` | 原生 `context`（拼接前文与首部后文） | 原生 `glossary_id`（支持语言对） | 原生单句回修（`ContextualRevision`） |
| **GroqLlm** | System Prompt 注入 | System Prompt 注入（带括号边界） | System Prompt 注入 | 原生单句回修（`ContextualRevision`） |
| **OpenAiCompatible** | System Prompt 注入 | System Prompt 注入（带括号边界） | System Prompt 注入 | 原生单句回修（`ContextualRevision`） |
| **Google Translation Basic** | 不支持（降级） | 不支持（降级） | 不支持（降级） | 降级为双句合译（`DisplayGroupRevision`） |
| **Azure Translator** | 不支持（降级） | 不支持（降级） | 原生 `<mstr:dictionary>` 局部支持 | 降级为双句合译（`DisplayGroupRevision`） |
| **Baidu / Aliyun / 离线** | 不支持（降级） | 不支持（降级） | 不支持（降级） | 降级为双句合译（`DisplayGroupRevision`） |

---

## 4. 确定性并发验证（`T5ConcurrencyTests.cs`）

在 `tests/AntiDbt.Core.Tests/T5ConcurrencyTests.cs` 中实现 11 组确定性并发测试，通过 `GateTranslator`、`SubtitleStore` 真实事件监听与 `CaptionDiagnostics` 验证：

| 测试用例名称 | 验证场景与行为断言 | 实测耗时 | 结果 |
| :--- | :--- | :--- | :---: |
| `T5/OrderB_RegularThenRevisionAtomicallyUpgrades` | **两阶段完成顺序 B**：首译先以 Priority 0 上屏，随后回修以 ContextualRevisionPriority 原子升级，Store 无白屏/闪烁。 | 75 ms | **PASS** |
| `T5/DependencyDrift_LookaheadUpdatedRejectsRevision` | **后文依赖漂移**：回修在途期间后文发生 source correction，校验器发现 `dependency-version-drift`，回修被拒，旧译文保持。 | 31 ms | **PASS** |
| `T5/DependencyDrift_PredecessorUpdatedRejectsRevision` | **前文依赖漂移**：回修在途期间前文发生 source correction，校验器发现 `dependency-version-drift`，回修被拒，指标与诊断记录。 | 28 ms | **PASS** |
| `T5/TargetDrift_SourceCorrectionRejectsStaleRevision` | **目标自身漂移**：目标段落被修正为新版本，回修完成时发现 `target-version-drift`，记录 `contextual-revision-rejected-stale`，新版本不被污染。 | 24 ms | **PASS** |
| `T5/RevisionFailure_PreservesInitialTranslationWithoutFlicker` | **回修异常无闪烁**：回修提供方抛出异常/超时，初译文保持展示，`TranslationError` 为空，指标 `RevisionsFailed` 自增。 | 22 ms | **PASS** |
| `T5/QuotaGuardrail_MaxTwoRevisionsPerTenFinalsBlocksThird` | **配额护栏**：连续 3 个未完句触发回修，第 3 次被配额拦截，记录 `contextual-revision-quota-blocked`，指标 `RevisionsQuotaBlocked >= 1`。 | 39 ms | **PASS** |
| `T5/ConcurrencyGuardrail_MaxOneConcurrentRevisionBlocksSecond` | **并发护栏**：第 1 次回修在途挂起时，第 2 次回修尝试被拦截，`ActiveConcurrentRevisions` 始终 $\le 1$。 | 27 ms | **PASS** |
| `T5/Priority_ReleasedSlotPrioritizesRegularFinalOverRevision` | **优先级调度**：并发槽位满时，槽位释放后等待中的新 Final 优先于回修获取槽位，零饿死。 | 23 ms | **PASS** |
| `T5/TicketValidation_AllDriftAndEvictionRules` | **资格规则全覆盖**：Epoch 漂移、Route 漂移、Terms 漂移、目标驱逐、目标版本漂移、依赖驱逐、依赖版本漂移规则逐项单测验证。 | 1 ms | **PASS** |
| `T5/SessionMemory_UnitCapacityTtlAndEviction` | **会话记忆单测**：容量淘汰（超 32 淘汰最旧）、字符预算限制、停用词过滤、Session 隔离、段落修改失效、TTL 到期修剪。 | 152 ms | **PASS** |
| `T5/Reversibility_ToggleContextualRevision` | **策略完全可逆**：`EnableContextualRevision = false` 时，遇到未完句 0 次发起回修，0 额外开销。 | 25 ms | **PASS** |

---

## 5. 全解决方案回归证据

执行所有 8 个测试工程，全绿无警告无失败：

```powershell
dotnet build AntiDbt.sln                                          # 0 警告 / 0 错误
dotnet run --project tests/AntiDbt.Core.Tests                     # 172/172 PASS (包含 11 项 T5 测试)
dotnet run --project tests/AntiDbt.Quality.Tests                  # 38/38 PASS
dotnet run --project tests/AntiDbt.Providers.Tests                # 50/50 PASS
dotnet run --project tests/AntiDbt.Windows.Tests                  # 22/22 PASS
dotnet run --project tests/AntiDbt.Providers.Multi.Tests          # 86/86 PASS
dotnet run --project tests/AntiDbt.Language.Tests                 # 78/78 PASS
dotnet run --project tests/AntiDbt.Domestic.Tests                 # 74/74 PASS
dotnet run --project tests/AntiDbt.CloudSpeech.Tests              # 36/36 PASS
```
**总计通过用例**：556 项。

---

## 6. 失败实验与教训

1. **并发回修释放时机与测试 Drain 死锁**：
   - *问题*：测试在等待回修完成时，若直接调用 `scheduler.FlushAsync()`，由于并发槽位（2 槽）被另一未完成的常规请求占用，导致 `FlushAsync` 超时。
   - *解决*：在确定性测试中显式配合 `GateTranslator` 模拟常规请求回包，严格测试槽位流转与释放时序。
2. **Provider 上下文能力未区分时的分支走向**：
   - *问题*：初始测试未显式配置 `Provider = "DeepL"`，导致测试用例进入传统 Provider 的 `DisplayGroupRevision` 双句合译逻辑，而非预期测试的上下文回修逻辑。
   - *解决*：在调度器与测试夹具中明确区分原生上下文 Provider（DeepL / Groq / OpenAI）与降级 Provider，验证不同路径下的行为确定性。

---

## 7. 未测量项与安全声明

- **真实云端商用 API 费用**：本阶段所有验证全部运行于本地模拟桩（`GateTranslator`、`ControlledTranslator`、localhost 测试服务器），**未发起任何真实收费 API 调用**。
- **端到端物理声卡麦克风延迟**：标记为 **Not measured**。
- **交互 UI 视觉无闪烁感受**：已在数据流层面验证 `ApplyTranslation` 与 Store 状态单调性，真实显示器渲染体感标记为 **Manual Verification Required**。

---

## 8. 可逆性与回滚指引

若生产环境中需要禁用回修与会话记忆，仅需修改配置：
```json
{
  "Translation": {
    "EnableContextualRevision": false,
    "EnableSessionMemory": false
  }
}
```
此时 `TryTriggerContextualRevision` 将立即返回，完全退回 v0.5.5 单句翻译逻辑，零额外 API 请求，无任何破坏性残留。
