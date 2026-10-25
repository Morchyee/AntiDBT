# antiDBT Phase 5.6 T3 验收报告：有界上下文与术语一致性

**执行者**：OpenCode（DeepSeek V4.1 Flash Free）  
**执行日期**：2026-10-25  
**分支**：`experiment/opencode-phase5.6`  
**T3 起始基线**：`9b60179`（T2 checkpoint：translation lifecycle 并发验证与修复）  
**验收结论**：**通过（Pass）**

---

## 1. 本阶段完成内容

T3 的目标是在不改变既有翻译生命周期语义的前提下，为翻译请求增加“有限但相关”的上下文和“确定且可解释”的术语约束。本阶段完成了以下内容：

1. **用户术语表（User Glossary）**
   - 新增 `GlossaryEntry`、`UserGlossary` 与 `TerminologyService`。
   - 拉丁文本按整词匹配，`AI` 不会命中 `OpenAI` 或 `xAI`；允许拉丁术语紧邻 CJK 文本（如 `OpenAI的模型`）。
   - 默认大小写不敏感，条目可显式声明 `CaseSensitive`。
   - 同一大小写模式下重复的规范源词采用“后定义覆盖前定义”，空源词/空目标词被丢弃。
   - 术语表按源词、目标词、大小写模式确定性排序，指纹不依赖用户输入顺序。

2. **有界上下文选择**
   - 新增 `TranslationContextSelector`，只选择同一 Session 中位于当前句之前的 Final 句。
   - 默认字符预算 `ContextCharacterBudget = 1200`，同时保留 `ContextSentences` 的句数上限（最大 12）。
   - 最近相邻 Final 句为强制保留项；其余候选优先选择包含命中术语的句子，再按距离由近到远填充。
   - 输出始终恢复为时间顺序；预算不足时仅对最近的强制句做 rune-safe 尾部截断，不拆开 UTF-16 代理对。
   - `ContextSentences = 0` 或预算 `<= 0` 时返回空上下文，保持原有“关闭上下文”语义。

3. **缓存指纹与版本化**
   - 新增 `ContextFingerprint`（`ctx-v1`），覆盖上下文句数、顺序、内容以及 lookahead 的存在性与内容。
   - 新增 `TranslationCacheKey`（`mt-cache-v3`），把语言对、源文、上下文指纹和完整术语表指纹纳入缓存键。
   - 术语目标、大小写模式、上下文顺序或 lookahead 任一变化都会产生不同缓存键，避免返回过期术语或旧上下文译文。
   - 稳定输入的缓存复用仍然有效，T3 回归确认相同输入只触发一次 Provider 调用。

4. **Scheduler 集成**
   - 普通翻译、ContextualRevision 与 DisplayGroup 组合翻译统一使用 `TerminologyService` 匹配术语。
   - 普通翻译与回修的上下文选择均使用字符预算选择器，替换原先仅按句数截取的 `SelectContext`。
   - `TranslationRequest.Glossary` 携带命中术语；主 Provider、回修 Provider 与 fallback Provider 收到同一份术语和上下文。
   - 诊断事件增加 `contextChars` 与 `glossaryCount`，便于定位上下文/术语导致的请求差异。

5. **LLM 提示注入**
   - `HttpTranslationProvider` 在 LLM System Prompt 中新增 `Required Terminology` 区块，以 `"源词" => "目标词"` 形式注入。
   - 注入前再次规范化、去重并限制规模（最多 64 条、约 2000 字符；单条过长条目跳过），避免提示无界膨胀。
   - 直接调用 Provider 且请求未携带术语时，使用 Provider 自身配置的术语表匹配当前文本、上下文与 lookahead。
   - 用户消息仍然只包含待翻译源文；上下文与 lookahead 只出现在 System Prompt，并明确要求不得复述。
   - Fallback 路径复用原始 `TranslationRequest`，不重新构造请求，因此术语与上下文不会在主备切换时丢失。

6. **配置与持久化**
   - `TranslationConfiguration` 新增 `ContextCharacterBudget` 与 `Glossary`；`TranslationRequest` 新增 `Glossary`。
   - `SettingsStore` 校验顶层与 Provider Profile 的非空术语表及正数上下文预算。
   - `MainWindow` 的 Pipeline 配置比较纳入上下文预算、上下文开关、语义等待和术语表，配置变化会触发管线重建。
   - 设置保存/加载回归覆盖顶层与 Profile 的术语表、大小写标记和字符预算。

---

## 2. 源码变更

| 文件 | 变更 |
|---|---|
| `src/AntiDbt.Core/Terminology.cs` | 新增术语条目、规范化、整词/大小写匹配、去重、确定性指纹与 `TerminologyService` |
| `src/AntiDbt.Core/TranslationContext.cs` | 新增 `ContextFingerprint`、版本化 `TranslationCacheKey`、有界上下文选择器 |
| `src/AntiDbt.Core/Contracts.cs` | `TranslationRequest.Glossary`；`ContextCharacterBudget`；`Glossary` 配置 |
| `src/AntiDbt.Core/TranslationScheduler.cs` | 上下文预算选择、术语匹配、版本化缓存键、请求/诊断字段 |
| `src/AntiDbt.Providers/HttpTranslationProvider.cs` | LLM System Prompt 结构化术语注入；直连调用的配置术语回退 |
| `src/AntiDbt.Windows/SettingsStore.cs` | 术语表与上下文预算的持久化校验（含 Provider Profile） |
| `src/AntiDbt.Desktop/MainWindow.cs` | 配置变化检测纳入 T3 字段与术语表 |
| `tests/AntiDbt.Core.Tests/T3ContextGlossaryTests.cs` | 新增 16 个 Core 术语/上下文/缓存/Scheduler 用例 |
| `tests/AntiDbt.Core.Tests/Program.cs` | 注册 T3 测试套件 |
| `tests/AntiDbt.Providers.Tests/Program.cs` | 新增 3 个本地 LLM 提示与 fallback 用例 |
| `tests/AntiDbt.Windows.Tests/Program.cs` | 新增 1 个设置持久化与非法 Profile 预算拒绝用例 |

---

## 3. 测试设计

### 3.1 Core（16 项）

术语：

1. 整词匹配与大小写折叠，确认 `AI` 不命中 `OpenAI`、`xAI`。
2. 大小写敏感条目的精确保护。
3. 多词术语与符号术语（`Visual Studio`、`C++`）。
4. 指纹稳定且对目标词、大小写模式变化敏感。
5. 同源重复条目后定义覆盖。
6. 跨源文/上下文/lookahead 的术语去重与确定性顺序。

上下文：

7. 字符预算硬上限与最近句保留。
8. 时间顺序恢复。
9. 术语句优先于较近但无关的句子。
10. 超大最近句的安全尾部截断。
11. 零句数、零预算与负预算的关闭语义。
12. `ContextFingerprint` 对顺序、lookahead 及 `null`/空串差异敏感。
13. `TranslationCacheKey` 对源文、目标语言、上下文、术语指纹敏感且版本化。

Scheduler：

14. 普通翻译请求携带跨源文/上下文命中的术语，且不误命中子串。
15. Scheduler 实际应用字符预算与术语优先顺序。
16. 稳定输入仍命中缓存，只调用一次 Provider。

### 3.2 Provider（3 项，仅 localhost fixture）

1. LLM System Prompt 包含结构化术语、上下文与 lookahead；user message 只含源文。
2. 直接调用 Provider 且请求无术语时，使用配置术语表注入。
3. 主 Provider 失败后，fallback 收到完全相同的术语、上下文与 lookahead。

### 3.3 Windows（1 项）

1. 顶层与 Provider Profile 的术语表、大小写标记和 `ContextCharacterBudget` 可保存/加载；预算为 0 的 Profile 被拒绝。

> 以上测试不依赖随机 sleep，Provider 测试只访问进程内 localhost fixture，不调用云服务。

---

## 4. 测量结果

| 验证项 | 结果 |
|---|---|
| `dotnet build AntiDbt.sln` | **0 warning / 0 error** |
| `AntiDbt.Core.Tests` | **155 / 155 通过**（T2 后新增 16 项） |
| `AntiDbt.Quality.Tests` | **38 / 38 通过** |
| `AntiDbt.Providers.Tests` | **48 / 48 通过**（新增 3 项） |
| `AntiDbt.Windows.Tests` | **21 / 21 通过**（新增 1 项） |
| `AntiDbt.Providers.Multi.Tests` | **86 / 86 通过** |
| `AntiDbt.CloudSpeech.Tests` | **36 / 36 通过** |
| `AntiDbt.Language.Tests` | **78 / 78 通过** |
| `AntiDbt.Domestic.Tests` | **74 / 74 通过** |
| `AntiDbt.Diagnostics`（合成 Core 压测） | 通过；40,000 事件，2,000 行，P50 0.241 ms，P95 0.342 ms |
| 全局物理请求计数泄漏 | 0（T2 套件前后断言仍通过） |

详细日志保存在（已被 Git 忽略）：

- `artifacts/t3-core-final.log`
- `artifacts/t3-quality-final.log`
- `artifacts/t3-providers-final.log`
- `artifacts/t3-windows-final.log`
- `artifacts/t3-providers-multi-final.log`
- `artifacts/t3-cloudspeech-final.log`
- `artifacts/t3-language-final.log`
- `artifacts/t3-domestic-final.log`
- `artifacts/t3-diagnostics-final.log`
- `artifacts/core-tests.json`、`artifacts/provider-tests.json`、`artifacts/windows-tests.json`

---

## 5. 安全与边界

- 未访问 `E:\AntiDBT`、`E:\AntiDBT-AG`。
- 未调用任何付费云 API；Provider/Windows 测试使用本地 fixture、合成凭据或脚本化 Provider。
- 未 push、未 merge、未发布。
- 未修改既有断言以迁就实现；T3 仅新增测试与必要的配置校验。
- 缓存键只包含语言、文本、上下文指纹与术语指纹，不包含 API Key、Session 凭据或原始请求对象。
- LLM 术语注入设置了条数与字符上限，避免用户配置造成提示无界增长。
- GUI/WPF 相关行为需真实界面确认的部分标记为 **Manual Verification Required**。

---

## 6. 未解决问题与限制

1. **术语编辑器缺失**：当前只能通过 `TranslationConfiguration.Glossary` 配置术语，尚无独立 WPF 编辑界面。术语的增删改、导入导出和冲突提示需人工验证 → **Manual Verification Required**。
2. **术语约束不是硬替换**：LLM 可能忽略 System Prompt 中的映射；测试验证的是提示结构与主备请求一致性，不是云端模型的实际遵守率。传统 MT Provider（DeepL/Azure/Google/百度/阿里/火山）没有结构化术语参数，仍只能依赖上下文与模型自身能力，无法保证术语保留。
3. **术语冲突语义**：大小写敏感与不敏感条目以不同身份共存；同一规范源词建议只保留一个定义。当前没有配置期冲突提示，需在后续编辑器阶段补齐。
4. **上下文预算单位**：按 UTF-16 code unit 计数，已避免拆分代理对，但极端组合字符仍可能在字符边界处被截断。
5. **Prompt 规模上限**：超过 64 条或约 2000 字符的术语不会全部注入；这是有界性保护，不是术语匹配失败。
6. **Provider 不合作**：沿用 T2 的进程级请求门，永久不释放 Task 的 Provider 会持续占用配额；这是 fail-closed 设计。

---

## 7. 最新 Git 提交与后续

- T3 代码、测试与报告提交信息：`feat(phase5.6): T3 bounded context and terminology consistency`。
- 下一阶段：**T4 智能语义分句**。
  - 提炼 `PhraseBoundaryEvaluator` 纯函数与 A1 短语边界评分。
  - `StreamingSentenceManager` 联动未完从句与静音缓冲，默认最多延至 1000 ms。
  - 保护 `$15.50`、`12:30`、否定短语与原生端点/EOF 语义。
  - 用 T1 Quality 工具验证 `unfinished-short-pause` 的 Premature Count 降低或清零。
- 之后进入 T5：有界 `SessionMemory`、低优先级受控回修、零闪烁显示保护与长会话测试。
