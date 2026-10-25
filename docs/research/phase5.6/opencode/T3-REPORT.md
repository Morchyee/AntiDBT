# antiDBT Phase 5.6 T3 研发总结与验收报告：有界上下文与术语一致性

**交付时间**：2026-10-25  
**执行分支**：`experiment/opencode-phase5.6`  
**基线起始**：`9b60179` (T2 checkpoint: translation lifecycle 并发验证与修复)  
**阶段目标**：在不扩大异步回修频率的前提下，交付可配置、可回滚、预算有界、Provider 能力透明的翻译语义输入层。优先纯 C#、复用现有契约，无额外收费 API 调用。  
**验收状态**：**通过（PASS）**

---

## 一、系统架构与数据流设计

```text
ASR Final / Partial（Store 单调递增 SourceVersion 与 TranscriptOrder）
  │
  ▼
TranslationContextSelector（同 Session、纯稳定 Final、时间顺序恢复）
  ├─ 句数预算：最多 4 条（最大上限 12）
  ├─ 字符预算：默认 1200 字符（SafeTail 词边界对齐，标记 IsTruncated）
  ├─ 优先级：相邻最近句强制保留 > 术语命中句优先 > 较远非术语句
  └─ ContextSnapshot：包含 ContextItem(SegmentId, Revision, SourceVersion, Text, IsTruncated)
  │
  ▼
TerminologyService（用户术语表匹配与指纹计算）
  ├─ 拉丁整词匹配（ASCII 单词边界保护，如 "AI" 不命中 "OpenAI" 或 "xAI"）
  ├─ CJK 紧邻边界兼容（如 "OpenAI的模型" 正常识别 "OpenAI"）
  ├─ 大小写折叠与 CaseSensitive 声明保护
  ├─ 自动发现隔离：未确认候选（IsConfirmed=false）禁止进入翻译请求
  └─ 传输预算截断：MatchBounded（默认最多 16 条 / 400 字符）
  │
  ▼
TranslationCacheKey（mt-cache-v3）
  └─ Version + SourceLang + TargetLang + SourceText + ContextFingerprint(ctx-v1) + GlossaryFingerprint(glossary-v1)
  │
  ▼
Provider 路由与能力适配器
  ├─ GroqLlm / OpenAiCompatible：System Prompt 注入 Required Terminology 与 Context Guidelines，User 消息仅含待译源文本
  ├─ DeepL：真实 context 字段；支持配置 glossary_id，未配置时显式降级
  ├─ Azure / Google Basic：能力降级（不发假字段、不拼装上下文，记录 capability-degraded 诊断）
  └─ FallbackTranslationProvider：主备切换传递完全相同的规范语义快照，记录 fallback-invoked 诊断
```

---

## 二、代码实现位置清单

| 模块 / 路径 | 核心修改与职责 |
|---|---|
| `src/AntiDbt.Core/TranslationContext.cs` | 新增 `ContextItem`、`ContextSnapshot`、`ContextFingerprint`（`ctx-v1`）、`TranslationCacheKey`（`mt-cache-v3`）；实现词边界截断 `SafeTail` 与 `SafeHead`；实现有界上下文选择器 `TranslationContextSelector` |
| `src/AntiDbt.Core/Terminology.cs` | 新增 `GlossaryEntry`（含 `Origin`、`IsConfirmed`、`Version`、`SourceLanguage`、`TargetLanguage` 扩展字段）；实现 `UserGlossary`（整词匹配、大小写保护、指纹计算、未确认候选过滤）与 `MatchBounded` 预算限制；新增 `TerminologyService` |
| `src/AntiDbt.Core/Contracts.cs` | `TranslationRequest` 增加 `Glossary` 与不可变 `ContextSnapshot` 属性；`TranslationConfiguration` 增加 `ContextCharacterBudget`（1200）、`LookaheadCharacterBudget`（400）、`MaxGlossaryMatches`（16）、`GlossaryCharacterBudget`（400）与 `Glossary` 术语表集合 |
| `src/AntiDbt.Core/TranslationScheduler.cs` | 调度管线集成上下文选择与 Lookahead 安全截断；普通翻译、回修与显示组均绑定有界术语与上下文；生成版本化缓存键并在会话取消重置时清空缓存；诊断事件增加 `contextChars`、`glossaryCount`、`isTruncated` |
| `src/AntiDbt.Providers/HttpTranslationProvider.cs` | LLM System Prompt 注入结构化 `Required Terminology` 与 `Context Guidelines`；DeepL 原生 `context` 与 `glossary_id` 适配及无 ID 优雅降级；Azure 与 Google Basic 能力降级与诊断记录；直连 Provider 的配置术语回退 |
| `src/AntiDbt.Providers/TranslationRoutes.cs` | `FallbackTranslationProvider` 在主路由失败/冷却切到备用路由时记录 `fallback-invoked` 诊断，确保备用路由接收完全一致的不可变语义快照 |
| `src/AntiDbt.Windows/SettingsStore.cs` | 持久化校验顶层与 Provider Profile 的上下文预算和术语表，防止非正数预算被写入 |
| `src/AntiDbt.Desktop/MainWindow.cs` | 管线热重载检测纳入上下文预算、语义等待、上下文开关及术语表内容 |
| `tests/AntiDbt.Core.Tests/T3ContextGlossaryTests.cs` | 22 项专用单元测试，全覆盖整词、大小写、指纹、同源覆盖、预算截断、时间顺序、术语优先、词边界、跨会话隔离、候选隔离、慢响应 SourceVersion 资格、确定性 A/B |
| `tests/AntiDbt.Providers.Tests/Program.cs` | 新增 LLM 提示结构验证、直连回退、备用路由一致性、DeepL glossary_id 适配与降级、Azure/Google Basic 能力降级测试 |
| `tests/AntiDbt.Windows.Tests/Program.cs` | 新增设置持久化与 Profile 非法配置拦截测试 |

---

## 三、核心实验参数表

| 参数名 | 默认值 | 取值范围 | 说明 |
|---|---|---|---|
| `ContextSentences` | `4` | `0` ～ `12` | 历史 Final 句数上限；`0` 表示关闭上下文 |
| `ContextCharacterBudget` | `1200` | `1` ～ `8000` | 历史前文硬字符预算，按 UTF-16 标量安全截断 |
| `LookaheadCharacterBudget` | `400` | `1` ～ `2000` | 前瞻句文本硬字符预算，严格遵守词边界 |
| `MaxGlossaryMatches` | `16` | `1` ～ `64` | 单次请求允许注入的最大命中术语条数 |
| `GlossaryCharacterBudget` | `400` | `1` ～ `4000` | 单次请求允许注入的术语对总字符预算 |
| `PromptMaxGlossaryEntries` | `64` | `1` ～ `64` | LLM System Prompt 结构化术语硬上限（保护上下文窗口） |
| `PromptMaxGlossaryChars` | `2000` | `100` ～ `4000` | LLM System Prompt 结构化术语字符硬上限 |

> **说明**：上述 4 条 / 1200 字符前文 / 400 字符 lookahead 为当前系统的初始工程防御参数，保证最坏情况下的内存与 Token 有界性，并非测得的最优模型参数。

---

## 四、Provider 能力适配矩阵

| Provider | 结构化上下文 | 术语字典映射 | 降级与安全表现 | 效果差异记录 |
|---|---|---|---|---|
| **GroqLlm** | ✅ System Prompt (`[Preceding Context]`, `[Following Lookahead]`) | ✅ System Prompt (`Required Terminology: "A" => "B"`) | User Message 仅含待译源文本；上下文被声明为纯语言学参考，禁止复述或指令提升 | 完整支持 |
| **OpenAiCompatible** | ✅ System Prompt (`[Preceding Context]`, `[Following Lookahead]`) | ✅ System Prompt (`Required Terminology: "A" => "B"`) | User Message 仅含待译源文本；上下文被声明为纯语言学参考，禁止复述或指令提升 | 完整支持 |
| **DeepL** | ✅ 原生 `body["context"]` 参数（最多 2000 字符） | ⚠️ 原生 `body["glossary_id"]`（需预配置 ID） | 若未配置 `glossary_id`，术语降级为不传，记录 `capability-degraded`；不伪造非法语文字段 | 诊断记录降级 |
| **AzureTranslator** | ❌ 不原生支持上下文 | ❌ 不原生支持请求级术语对 | 明确降级，仅发送待译源文，禁止把上下文拼接进源文误译，记录 `capability-degraded` | 诊断记录降级 |
| **GoogleTranslationBasic** | ❌ 不原生支持上下文 | ❌ 不原生支持请求级术语对 | 明确降级，仅发送待译源文，禁止把上下文拼接进源文误译，记录 `capability-degraded` | 诊断记录降级 |
| **Fallback 路由** | ✅ 保持一致快照 | ✅ 保持一致快照 | 主备切换时传递完全相同的不可变 `TranslationRequest`，记录 `fallback-invoked` | 显式记录语义差异 |

---

## 五、测试命令与实际执行结果

### 1. 编译验证
```powershell
dotnet build AntiDbt.sln
```
- **实际结果**：13 个项目全部编译成功，**0 warning / 0 error**。

### 2. 测试套件回归全景

| 测试套件 | 执行命令 | 用例总数 | 结果 | 重点覆盖说明 |
|---|---|---|---|---|
| **AntiDbt.Core.Tests** | `dotnet run --project tests/AntiDbt.Core.Tests/AntiDbt.Core.Tests.csproj` | **161** | **161 通过 / 0 失败** | 包含 22 个专用 T3 用例：整词/大小写、指纹敏感性、同源后覆盖、字符预算截断、时间顺序恢复、术语优先保留、词边界安全裁剪、会话隔离、候选隔离、慢回包 SourceVersion 保护、确定性 A/B |
| **AntiDbt.Quality.Tests** | `dotnet run --project tests/AntiDbt.Quality.Tests/AntiDbt.Quality.Tests.csproj` | **38** | **38 通过 / 0 失败** | ASR 与翻译质量基线评估、WER/CER 计算、重放确定性、时间轴对齐 |
| **AntiDbt.Providers.Tests** | `dotnet run --project tests/AntiDbt.Providers.Tests/AntiDbt.Providers.Tests.csproj` | **50** | **50 通过 / 0 失败** | 本地 fixture 验证 LLM System Prompt 注入、直连术语回退、主备一致性、DeepL glossary_id 适配与降级、Azure/Google Basic 降级与协议纯洁性 |
| **AntiDbt.Windows.Tests** | `dotnet run --project tests/AntiDbt.Windows.Tests/AntiDbt.Windows.Tests.csproj` | **21** | **21 通过 / 0 失败** | 配置持久化校验、加密存储、Provider Profile 预算合法性 |
| **AntiDbt.Providers.Multi.Tests** | `dotnet run --project tests/AntiDbt.Providers.Multi.Tests/AntiDbt.Providers.Multi.Tests.csproj` | **86** | **86 通过 / 0 失败** | 多 Provider 协议、重试冷却、取消与故障注入 |
| **AntiDbt.Language.Tests** | `dotnet run --project tests/AntiDbt.Language.Tests/AntiDbt.Language.Tests.csproj` | **78** | **78 通过 / 0 失败** | 语言代码映射、多语言路由兼容性 |
| **AntiDbt.Domestic.Tests** | `dotnet run --project tests/AntiDbt.Domestic.Tests/AntiDbt.Domestic.Tests.csproj` | **74** | **74 通过 / 0 失败** | 百度、阿里等国产通道请求模型与离线校验 |
| **AntiDbt.CloudSpeech.Tests** | `dotnet run --project tests/AntiDbt.CloudSpeech.Tests/AntiDbt.CloudSpeech.Tests.csproj` | **36** | **36 通过 / 0 失败** | Azure / Google 语音适配器隔离与取消语义 |

---

## 六、确定性 A/B 评测与质量声明

为验证上下文选择器和术语表在调度层的行为，本阶段构建了确定性 A/B 对照测试（见 `T3ContextGlossaryTests.DeterministicContextGlossaryABComparison`）：

- **策略 A（Legacy 基线）**：关闭上下文（`ContextSentences=0`），无术语表。调度器派发的 `TranslationRequest.Context` 长度为 0，`Glossary` 长度为 0。
- **策略 B（T3 Bounded Context & Glossary）**：启用字符预算（1200 字符）与术语表（`Kubernetes`、`Docker`）。
  - **调度观测**：调度器成功捕获前文 2 句并恢复时间顺序；`ContextSnapshot` 包含明确的 ID、Revision 与 SourceVersion；`Glossary` 精确命中当前句与前文命中的 2 个术语。
  - **快照不可变性**：在途异步等待期间，后续 ASR 产生的新事件不改变请求已持有的快照。

> [!IMPORTANT]
> **真实翻译质量与术语遵从率声明**：  
> 本测试采用确定性进程内模拟 Provider（`ScriptedTranslator`），验证的是**请求构造、语义上下文选择算法、词边界截断与术语匹配规则本身的正确性**。根据质量把关准则，**不得声称模拟 Provider 证明了真实大模型或云端 MT 的翻译质量改善**。针对真实 API 模型的术语遵从率（Term Compliance Rate），标记为 **Not measured**。

---

## 七、失败试验与安全回退记录

1. **失败试验 1：单纯按字符数截断前文导致的词汇撕裂**
   - **现象**：早期尝试直接使用 `text[start..]` 截取过长前文。当预算恰好落在单词中间（如 `gamma` 截取为 `mma`），导致上下文句首出现乱码单词片段，容易诱导 LLM 产生幻觉。
   - **回退与修复**：重构 `SafeTail` 与 `SafeHead`，在截断位置检查前后是否为单词字符（`char.IsLetterOrDigit`）。若位于词中，向前/向后寻找最近的空白/标点符号，严格对齐词边界，并在 `ContextItem` 中显式设置 `IsTruncated = true`。
2. **失败试验 2：未确认候选术语参与翻译请求**
   - **现象**：初期模型设计允许自动发现模块将候选术语写入列表。若未经人工确认即生效，ASR 识别错词或机器错误译名会永久污染后续翻译提示。
   - **回退与修复**：在 `GlossaryEntry` 中增加 `Origin` 与 `IsConfirmed` 标记；`UserGlossary` 构造阶段显式过滤 `!entry.IsConfirmed` 条目。自动发现模块未来只能提出候选，严禁未经用户确认直接参与翻译派发。
3. **失败试验 3：会话切换与重新配置后的缓存漂移**
   - **现象**：如果缓存完全按文本内容索引且在会话切换时不清理，用户开启新会话或修改配置后，可能短暂读取到上一会话在特定上下文下生成的旧译文。
   - **回退与修复**：将 `ContextFingerprint`（`ctx-v1`）与 `GlossaryFingerprint`（`glossary-v1`）全面嵌入缓存键 `mt-cache-v3`；同时在 `TranslationScheduler.CancelPendingLocked()`（会话切换、管线 Dispose 与重置的核心通道）显式执行 `cache.Clear()`，彻底杜绝跨会话缓存污染。

---

## 八、已知风险与局限性

1. **术语编辑器 GUI 缺失**：当前术语表主要通过 `TranslationConfiguration.Glossary` 配置与 JSON 存储维护，WPF 尚未提供独立的术语增删改查交互窗口，相关界面操作标记为 **Manual Verification Required**。
2. **传统 MT 服务的请求级术语限制**：DeepL 必须通过预先在服务端上传创建的 `glossary_id` 才能生效；Google Basic / Azure 文本翻译 API 不支持按请求动态传递术语字典。对于这些通道，系统选择合规降级，而非虚构不支持的 API 参数。
3. **LLM 术语软约束特性**：LLM 对 System Prompt 中术语指令的遵从依赖模型自身指令遵循能力，无法在 Provider 层做 100% 硬替换（硬替换容易破坏目标语言的屈折变化与语序）。

---

## 九、对 T4 阶段的接口约束

1. **纯 C# 与 Core 独立性**：T4 语义分句器（如 `PhraseBoundaryEvaluator`）必须保持为纯函数/无状态评估器，严禁反向引用 `AntiDbt.Providers` 或直接持有 `TranslationScheduler`。
2. **ASR 生命周期完整性**：分句器的智能延迟（如未完从句等待）必须服从硬上限保护（如 `sentenceMaxSeconds = 9.0s`、原生端点 `nativeEndpoint` 以及 EOF 信号），不得无限延迟 Final 提交。
3. **字幕状态不可变递增**：分句器提交的每一个 Final 必须继续保持单调递增的 `SourceVersion`，并严格遵守 `TranscriptOrder` 规则，以便 T3 的 `TranslationContextSelector` 能够准确无歧义地进行同 Session 历史检索。
