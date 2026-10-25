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
| T4 | 未开始 | — |
| T5 | 未开始 | — |

### 基线

- 分支：`experiment/opencode-phase5.6`
- T1 基线：`155cf38`
- T2 起始提交：`e12809d`；T2 checkpoint：`9b60179`
- T3 起始提交：`9b60179`；T3 checkpoint：本文件所在提交
- T3 完成时测试：Core 161、Quality 38、Providers 50、Windows 21 全通过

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

## 4. 下一步（T4）

1. 在 Core 提炼 `PhraseBoundaryEvaluator`，实现 A1 短语边界评分。
2. 改造 `StreamingSentenceManager`：未完从句可有限延迟静音切分（默认最多 1000 ms），但在 `PreferredSeconds`、原生端点或 EOF 时果断切分。
3. 保护 `$15.50`、`12:30`、否定短语等不被截断。
4. 用 T1 Quality 工具检查 `unfinished-short-pause` 的 Premature Count。
5. 完成后写 `T4-ACCEPTANCE.md`、更新本日志并创建本地 checkpoint。
6. 之后进入 T5：有界 `SessionMemory`、低优先级受控回修、零闪烁显示保护与长会话测试。

---

## 5. 恢复命令

```powershell
cd E:\AntiDBT-OC
git status --short
git log --oneline -5
dotnet build AntiDbt.sln
dotnet run --project tests/AntiDbt.Core.Tests/AntiDbt.Core.Tests.csproj
dotnet run --project tests/AntiDbt.Quality.Tests/AntiDbt.Quality.Tests.csproj
dotnet run --project tests/AntiDbt.Providers.Tests/AntiDbt.Providers.Tests.csproj
dotnet run --project tests/AntiDbt.Windows.Tests/AntiDbt.Windows.Tests.csproj
```

约束：不访问 `E:\AntiDBT` / `E:\AntiDBT-AG`；不 push / merge；不调用付费 API；GUI 相关检查标记 `Manual Verification Required`。
