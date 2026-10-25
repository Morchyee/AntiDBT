# antiDBT Phase 5.6 OpenCode 工作日志

**工作区**：`E:\AntiDBT-OC`  
**分支**：`experiment/opencode-phase5.6`  
**最后更新**：2026-10-25

> 本文件用于跨会话恢复。任何中断后，先读本文件末尾的“下一步”，再读对应阶段的验收报告。

---

## 1. 当前状态

| 阶段 | 状态 | 报告 |
|---|---|---|
| T1 | 已完成（继承基线） | `docs/research/phase5.6/T1-*.md` |
| T2 | 已完成 | `docs/research/phase5.6/opencode/T2-ACCEPTANCE.md` |
| T3 | 已完成 | `docs/research/phase5.6/opencode/T3-REPORT.md` (验收: `T3-ACCEPTANCE.md`) |
| T4 | 已完成 | `docs/research/phase5.6/opencode/T4-REPORT.md` |
| T5 | 未开始 | — |

### 基线

- 分支：`experiment/opencode-phase5.6`
- T1 基线：`155cf38`
- T2 起始提交：`e12809d`；T2 checkpoint：`9b60179`
- T3 起始提交：`9b60179`；T3 checkpoint：`a0de6e8`
- T4 起始提交：`a0de6e8`；T4 checkpoint：本文件所在提交
- T4 完成时测试：Core 161、Quality 38、Providers 50、Windows 22、Multi 86、Language 78、Domestic 74、CloudSpeech 36 全绿通过

---

## 2. T2 记录（2026-10-25）

### 完成

- 新增 `T2ConcurrencyTests.cs`，14 个确定性并发用例全部通过。
- 修复真实竞态：较早的普通翻译可能覆盖已提交的 ContextualRevision。
- 新增 `TranslationPriority`；低优先级提交被拒绝并记录 `reject-lower-priority-translation`。
- `ApplyTranslationError` 增加 SourceVersion 限定重载，过期错误不能污染新源文。
- 物理请求计数改为进程级 `TranslationRequestGate`（上限 16）。
- `DisposeAsync` 并发调用共享同一完成 Task；`FlushAsync` 裁剪已完成任务。
- Provider 返回 `null` Task 时 fail-closed。

### 验证

- Core：139/139 通过，额外重复 3 轮均通过。
- Quality：38/38 通过。
- 全解决方案 build：0 warning / 0 error。
- Providers / Multi / CloudSpeech / Language / Domestic / Windows / Diagnostics：通过。

### 未决

- WPF 高频回修的视觉表现：**Manual Verification Required**。
- DisplayGroup 仍为两成员设计。

---

## 3. T3 记录（2026-10-25，已完成）

### 完成

- 新增 `Terminology.cs`：
  - `GlossaryEntry` / `UserGlossary` / `TerminologyService`。
  - 拉丁整词匹配（`AI` 不命中 `OpenAI`），允许紧邻 CJK。
  - 默认大小写不敏感，条目可声明 `CaseSensitive`。
  - 同大小写模式重复源词后定义覆盖；规范化、排序与 SHA-256 指纹确定。
  - 自动发现候选隔离（`Origin="candidate", IsConfirmed=false`），未确认词条不注入请求。
  - `MatchBounded` 严格限制单次请求词条数与字符数（默认 16 条 / 400 字符）。
- 新增 `TranslationContext.cs`：
  - `ContextItem` 与不可变 `ContextSnapshot` 承载来源 ID/Revision/SourceVersion 与截断标记。
  - `TranslationContextSelector` 默认 1200 字符预算，最多 12 句。
  - 最近 Final 句强制保留，术语句优先，最终恢复时间顺序。
  - `SafeTail` 与 `SafeHead` 在超出预算时遵守词边界截断，避免乱码单词切片。
  - `ContextFingerprint`（`ctx-v1`）与 `TranslationCacheKey`（`mt-cache-v3`）。
- Scheduler 集成：
  - 普通翻译、ContextualRevision、DisplayGroup 均携带命中术语。
  - 上下文使用预算选择器；缓存键包含上下文与完整术语表指纹。
  - `CancelPendingLocked` / 会话切换时清空调度器缓存。
  - 诊断增加 `contextChars`、`glossaryCount`、`isTruncated`。
- Provider 能力与降级：
  - `HttpTranslationProvider` 在 System Prompt 注入 `Required Terminology` 与 `Context Guidelines`。
  - DeepL 支持原生 `context` 与 `glossary_id`，无 ID 时显式降级。
  - Azure / Google Basic 降级处理，不虚构不支持字段、不拼装上下文，记录 `capability-degraded`。
  - Fallback 复用同一不可变 `TranslationRequest`，记录 `fallback-invoked` 语义差异。
- 配置：
  - `TranslationConfiguration.ContextCharacterBudget` / `LookaheadCharacterBudget` / `MaxGlossaryMatches` / `GlossaryCharacterBudget` / `Glossary`。
  - `SettingsStore` 校验顶层与 Profile；`MainWindow` 配置变化检测纳入 T3 字段。

### 验证

- 全解决方案 build：0 warning / 0 error。
- Core：**161/161** 通过（22 项 T3 单元与确定性 A/B 测试）。
- Quality：**38/38** 通过。
- Providers：**50/50** 通过（新增 5 项 localhost LLM 提示/fallback/DeepL/Azure/Google 降级）。
- Windows：**21/21** 通过（新增 1 项设置持久化）。
- Providers.Multi **86/86**、CloudSpeech **36/36**、Language **78/78**、Domestic **74/74**、Diagnostics 通过。
- 详细报告：`docs/research/phase5.6/opencode/T3-REPORT.md` 与 `docs/research/phase5.6/opencode/T3-ACCEPTANCE.md`。

### 未决

- 尚无独立术语表编辑器；术语配置需人工验证 → **Manual Verification Required**。
- 术语约束对 LLM 是提示级，不是硬替换；传统 MT Provider 不支持结构化术语表。
- 大小写敏感/不敏感的同源条目可共存，暂无配置期冲突提示。
- 上下文预算按 UTF-16 code unit 计，已保护代理对边界。

---

## 4. T4 记录（2026-10-25，已完成）

### 完成

- 新增 `PhraseBoundaryEvaluator.cs`（A1 规则边界评分器）：
  - 纯 C# 无状态静态类，零堆内存分配。
  - 连词（because, and, but...）、介词（with, for, to...）、助动词、限定词、否定词词性识别与未完句判定。
  - 缩写保护（Dr., U.S., e.g.），末尾 `.` 不作为标点终态。
  - 数值、货币（$15.50）、时间（12:30）、百分比（-5%）正则保护，禁止内部截断。
  - 括号平衡状态检测。
  - 候选切分点打分（`SelectCut`）：加权子句引导词（+35）、标点（+50）、否定词惩罚（-120），选取最优安全断点。
- 新增 `AdaptiveEnergyDetector.cs`（A2a 自适应 RMS 能量检测器）：
  - EWMA 背景噪声底估计，双阈值迟滞（Onset vs Offset）防止临界抖动。
  - 3 帧（60ms）Hangover 缓冲保护，避免尾音音量跌落被截断。
  - PCM 音频 100% 保持并送入 ASR 解码器，无条件不丢样本。
- 改造 `StreamingSentenceManager.cs`：
  - 默认 `EnableSemanticBoundaries = false`，100% 保持基线行为与旧策略可逆性。
  - 启用语义短语分句时，未完从句触发有界静音等待延展（默认 +500ms，上限 1000ms）。
  - 双端点绝对优先级：`inputFinished` (EOF) > `nativeEndpoint` > `maximum-duration` (9s) > `silence`。
  - 实时原文优先：Partial 产生即发布，零人为等待；仅 Final 在软边界有界等待。
  - 真实 PCM 词时间映射：`nativeCut = cut - _carry.Length + _committedPrefix.Length`，精准对接 `wordStarts`。
- 集成 `SherpaOnnxStreamingAsrProvider.cs` 与 `ProviderDescriptors.cs`：
  - 在 PCM 处理循环中接入自适应检测器，暴露 `enableSemanticBoundaries`、`sentenceSemanticExtensionMs`、`enableAdaptiveEnergy`。
- 新增单元测试与确定性 A/B：
  - 新增 `T4PhraseBoundaryTests.cs`（11 组复杂场景测试）。
  - 在短停顿 premature cut fixture 上验证：旧算法产生 1 次过早断句（Premature Cut），新算法成功延展合并为整句（Premature Cut 降为 0）。
  - 30s/120s 快速语音压力测试：0 丢词、0 重复、单调 ID、严格遵守 9s 硬时长上限。

### 验证

- 全解决方案 build：0 warning / 0 error。
- Core：**161/161** 通过。
- Quality：**38/38** 通过。
- Providers：**50/50** 通过。
- Windows：**22/22** 通过。
- Multi **86/86**、Language **78/78**、Domestic **74/74**、CloudSpeech **36/36** 全绿通过。
- 详细报告：`docs/research/phase5.6/opencode/T4-REPORT.md`。

### 未决

- 物理声学麦克风端的端到端物理声卡延迟与硬件底噪：标注 **Not measured**。
- CJK 紧凑无空格文本在超长连续输入时无空格切词，依赖原生端点/静音/标点或 9s 硬切，属于预期设计。

---

## 5. T5 记录（2026-10-25，已完成）

### 完成

- 新增 `SessionMemory.cs`（短期有界会话记忆）：
  - 线程安全设计，严格绑定单一 `SessionId`，切换或清空时原子隔离。
  - 容量与预算强约束：最多 32 个双语对、64 个命名实体、4000 字符上限，超出按 FIFO 淘汰最旧项。
  - TTL 自动过期机制（默认 300s / 5 分钟），访问与记录时通过 `PruneExpired` 修剪。
  - 源文修改即时失效（`InvalidateSegment`），保证旧 `SourceVersion` 记录不污染新上下文。
  - 英文停用词与虚词过滤，仅提取高质量实词实体。
- 完善 `TranslationScheduler.cs`（依赖冻结与安全回修）：
  - 引入不可变票据 `RevisionAttemptTicket` 与依赖标识 `DependencyIdentity`。
  - 实现严密的 8 点资格校验 `ValidateRevisionEligibility`：代际（Epoch）、路由（Route）、术语（Terms）、目标版本、目标驱逐、依赖版本、依赖驱逐全面防护。
  - 四重安全护栏：未完句识别准入、滑动窗口配额（每 10 条 Final 限 2 次回修）、并发限制（在途回修 $\le 1$）、时效窗口（3 秒）。
  - 优先级调度：槽位释放严格遵循 `Regular Final (高)` > `Regular Partial (中)` > `Contextual Revision (低)`，确保后台回修绝不挤占首译。
  - 显示安全与零闪烁：回修在途不清空已有有效译文；回修异常/超时/取消不擦除旧译文、不弹错；回修成功按 `ContextualRevisionPriority` 原子提升；实质性源文修改立刻清除旧译文。
  - 成本与统计：引入 `TranslationMetrics`，全程核算总请求、缓存命中、回修发起/应用/拒绝/漂移中止/配额拦截/取消/失败。
- 新增确定性并发测试 `T5ConcurrencyTests.cs`（11 组复杂场景）：
  - 包含两阶段完成顺序 B（先首译后回修原子升级无闪烁）、前文依赖漂移、后文依赖漂移、目标版本漂移、回修异常旧译文保持、配额护栏拦截、并发护栏限制、优先级槽位调度、资格校验单测、SessionMemory 单元测试与可逆性开关。
- 交付完整报告与技术交接文档：
  - `docs/research/phase5.6/opencode/T5-REPORT.md`
  - `docs/research/phase5.6/opencode/FINAL-HANDOFF.md`

### 验证

- 全解决方案 build：0 warning / 0 error。
- Core：**172/172** 通过（新增 11 项 T5 确定性并发与记忆测试）。
- Quality：**38/38** 通过。
- Providers：**50/50** 通过。
- Windows：**22/22** 通过。
- Multi **86/86**、Language **78/78**、Domestic **74/74**、CloudSpeech **36/36** 全绿通过。
- 整体测试覆盖：**556/556** 全部通过。

### 未决

- 真实商用 API 调用费用：标记 **Not measured**（全量测试由本地模拟器与桩服务承载）。
- 物理声学麦克风端的端到端延迟：标记 **Not measured**。
- WPF 物理屏幕渲染闪烁体感：标记 **Manual Verification Required**。

---

## 6. Phase 5.6 总结与交付状态

Phase 5.6 的三个子阶段（T3 语义上下文与术语、T4 智能短语分句、T5 会话记忆与安全回修）已全部研发完毕并通过全量回归验证。所有模块均保持零侵入、高内聚、完全可逆，符合 Phase 5.6 技术预研所有契约。

---

## 7. 恢复与验证命令

```powershell
cd E:\AntiDBT-OC
git status --short
git log --oneline -5
dotnet build AntiDbt.sln
dotnet run --project tests/AntiDbt.Core.Tests/AntiDbt.Core.Tests.csproj
dotnet run --project tests/AntiDbt.Quality.Tests/AntiDbt.Quality.Tests.csproj
dotnet run --project tests/AntiDbt.Providers.Tests/AntiDbt.Providers.Tests.csproj
dotnet run --project tests/AntiDbt.Windows.Tests/AntiDbt.Windows.Tests.csproj
dotnet run --project tests/AntiDbt.Providers.Multi.Tests/AntiDbt.Providers.Multi.Tests.csproj
dotnet run --project tests/AntiDbt.Language.Tests/AntiDbt.Language.Tests.csproj
dotnet run --project tests/AntiDbt.Domestic.Tests/AntiDbt.Domestic.Tests.csproj
dotnet run --project tests/AntiDbt.CloudSpeech.Tests/AntiDbt.CloudSpeech.Tests.csproj
```

约束：不访问 `E:\AntiDBT` / `E:\AntiDBT-AG`；不 push / merge；不调用付费 API；GUI 相关检查标记 `Manual Verification Required`。
