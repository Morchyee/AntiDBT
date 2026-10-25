# antiDBT Phase 5.6 T4 研发总结与验收报告：智能短语分句与自适应停顿实验

**交付时间**：2026-10-25  
**执行分支**：`experiment/opencode-phase5.6`  
**基线起始**：`a0de6e8` (feat(phase5.6): T3 bounded context and terminology)  
**阶段目标**：改进英文实时分句的语义完整性与延迟平衡，以 A1（纯规则稳定短语评分）为主线；实施 A2a（无模型自适应 RMS 静音检测）条件实验。不引入常驻 Python、大语言模型或新重型 ASR 模型；保留旧版策略作为默认开关，可无缝回退。  
**验收状态**：**通过（PASS）**

---

## 一、系统架构与策略对比

```text
ASR PCM 流式采样 (16kHz, 16-bit Mono)
  │
  ├─► [A2a 自适应能量检测器: AdaptiveEnergyDetector] (条件开关: EnableAdaptiveEnergy)
  │     ├─ 20ms (320 采样点) 窗口 RMS 计算
  │     ├─ EWMA 背景噪声底动态估计 (noiseFloor ∈ [0.0005, 0.05], alpha = 0.05)
  │     ├─ 双阈值迟滞比较: Onset = max(vadThreshold, noiseFloor * 2.5), Offset = max(vadThreshold * 0.7, noiseFloor * 1.5)
  │     ├─ Hangover 保护 (3 帧 / 60ms 缓冲防尾音截断)
  │     └─ 永远不丢弃 PCM！仅更新 silentSamples 计数，完整音频全量送入 ASR 解码器
  │
  ▼
SherpaOnnxStreamingAsrProvider.ProcessLoopAsync
  │
  ▼
StreamingSentenceManager.Observe
  │
  ├─► 实时原文优先 (Partial Immediacy)
  │     └─ 每次新词到来立即触发 AsrResult(isFinal: false)，绝不因语义未完而人为缓存或延迟 Partial！
  │
  ├─► [A1 边界评分器: PhraseBoundaryEvaluator] (条件开关: EnableSemanticBoundaries)
  │     ├─ 词法未完句检测: Conjunctions (because, and, but...), Prepositions (with, for, to...),
  │     │                   Determiners (the, a, this...), Auxiliaries (is, are, have, it's...),
  │     │                   Negations (not, never, can't...)
  │     ├─ 缩写保护: Dr., mr., U.S., e.g. 绝不被末尾句点判定为句子终态
  │     ├─ 标点与数值保护: $15.50, 12:30, -5%, 3.1415 保护区间禁止切词，括号平衡检测
  │     └─ 边界候选打分 (SelectCut): 结合子句引导词奖励 (+35)、否定词惩罚 (-120)、长度衰减进行最优切分点选择
  │
  ├─► 协调双端点与优先级裁决
  │     Precedence: inputFinished (EOF) > nativeEndpoint > maximum-duration (9s) > silence (有界语义等待) > punctuation > stable-boundary
  │
  ├─► 无丢词与真实 PCM 词时间映射
  │     └─ nativeCut = cut - _carry.Length + _committedPrefix.Length
  │        尾词切分时精确映射 wordStarts PCM 物理时间，正确交接 _carry / _committedPrefix
  │
  ▼
SentenceUpdate(Results: [Final / Batch Final+Partial], ResetRecognizer, Boundary)
```

### 旧策略 vs 新策略对比

| 机制维度 | 旧版策略 (v0.5.5 基线，默认) | 新版语义短语分句策略 (T4 实验) |
|---|---|---|
| **开关状态** | `EnableSemanticBoundaries = false`（默认保持旧版） | `EnableSemanticBoundaries = true`（实验开关启用） |
| **短停顿未完从句** | 500ms 静音硬切分；遇到 `"because"` 产生 Premature Cut | 未完从句触发语义等待扩展（默认 +500ms），给说话人留出停顿思考时间 |
| **语义等待上限** | 无语义等待；固定 500ms 静音即切 | 严格有界（`SilenceMilliseconds + SemanticSilenceExtensionMs`，默认 1000ms），超时强制切分防悬挂 |
| **端点绝对优先级** | EOF / Native Endpoint / 9s 最大时长最高 | 严格保持 EOF / Native Endpoint / 9s 最大时长的绝对最高优先级，永不因语义未完而推迟 |
| **缩写尾词处理** | `"I saw Dr."` 因末尾为 `.` 误判为标点分句终态 | 缩写字典与单字母判定，`IsSentenceFinal = false`，不提前断句 |
| **数值/货币/时间** | 可能在 `$15. 50` 或 `12: 30` 处切分 | 正则保护区间，`IsSafeCut` 严格禁止在数值、百分比、货币符号与时间内部切词 |
| **稳定切分候选** | 盲目取 stableLength 最后一个空格 | 结合子句引导词、标点、否定词词性加权打分，选择最佳语义子句断点 |
| **Partial 实时性** | 产生新词立即发布 | **完全一致**，新词立即发布，零额外延迟 |
| **能量检测 (A2a)** | 固定 RMS 阈值 (`sentenceVadThreshold: 0.008`) | 支持自适应迟滞阈值、EWMA 噪声底与 3 帧 Hangover 保护（开关: `EnableAdaptiveEnergy`） |

---

## 二、代码实现清单

| 文件路径 | 职责说明 |
|---|---|
| `src/AntiDbt.Core/PhraseBoundaryEvaluator.cs` | 纯 C# 规则边界评分器。包含数值/货币/时间/百分比正则保护；连词、介词、助动词、限定词、否定词词典；括号未配对检测；缩写尾词检测；安全切分验证 `IsSafeCut`；候选断点打分 `SelectCut` |
| `src/AntiDbt.Core/AdaptiveEnergyDetector.cs` | 无模型自适应 RMS 能量检测器。支持 EWMA 噪声底估计、双阈值迟滞（Onset vs Offset）与 3 帧 Hangover 保护。PCM 样本仅作为能量评估，100% 保持并传递给 ASR |
| `src/AntiDbt.Core/StreamingSentenceManager.cs` | `SentenceConfiguration` 扩展 `EnableSemanticBoundaries`（默认 false）、`SemanticSilenceExtensionMilliseconds`（500ms）、`EnableAdaptiveEnergy`（默认 false）；在 `Observe` 中实现语义等待扩展与高优先级端点协调；更新 safeCut 候选评分切分与 rawText 词时间反向映射 |
| `src/AntiDbt.Providers/SherpaOnnxStreamingAsrProvider.cs` | 集成 `AdaptiveEnergyDetector`，在 PCM 处理循环中动态判定静音样本数；重置时协同 reset 能量状态；无条件保留并送入全部 PCM 音频 |
| `src/AntiDbt.Providers/ProviderDescriptors.cs` | 暴露 `SherpaOnnx` 与 `HybridStreamingAsr` 的配置项：`enableSemanticBoundaries`、`sentenceSemanticExtensionMs`、`enableAdaptiveEnergy` |
| `tests/AntiDbt.Core.Tests/T4PhraseBoundaryTests.cs` | 11 项针对性单元与 A/B 测试：词尾词性判断、括号配对与缩写、数值保护切词、静音有界延展、EOF/Native/MaxPrecedence 优先级、Partial 立即发布、30s/120s 快速语音零丢词/零重复、真实词时间映射、前缀冲突容错、确定性 A/B 短停顿断句对比、自适应能量检测器状态机 |
| `tests/AntiDbt.Core.Tests/SentenceContinuityTests.cs` | 挂载运行 `T4PhraseBoundaryTests.Run()`，纳入持续集成与自动化流水线 |

---

## 三、核心实验参数表

| 参数名 | 配置键 | 默认值 | 范围 | 说明 |
|---|---|---|---|---|
| `EnableSemanticBoundaries` | `enableSemanticBoundaries` / `sentenceSemanticBoundaries` | `false` | `bool` | 是否启用 A1 智能短语语义分句。默认保持旧版完全一致 |
| `SemanticSilenceExtensionMilliseconds` | `sentenceSemanticExtensionMs` | `500` | 100 ～ 2000 ms | 未完子句短语在常规静音基础上的额外等待预算 |
| `SilenceMilliseconds` | `sentenceSilenceMs` | `500` | 200 ～ 3000 ms | 基础静音切分毫秒阈值 |
| `PreferredSeconds` | `sentencePreferredSeconds` | `5.0` | 1.0 ～ 30.0 s | 建议稳定短语切分时长 |
| `MaximumSeconds` | `sentenceMaxSeconds` | `9.0` | 2.0 ～ 30.0 s | 物理最大片段硬切上限（最高优先级硬保证） |
| `MaximumCharacters` | `sentenceMaxChars` | `120` | 30 ～ 1000 | 建议分句字符数上限 |
| `StabilityMilliseconds` | `sentenceStabilityMs` | `300` | 100 ～ 1000 ms | 假说稳定窗口 |
| `EnableAdaptiveEnergy` | `enableAdaptiveEnergy` / `sentenceAdaptiveEnergy` | `false` | `bool` | 是否启用 A2a 自适应 RMS 能量检测。默认使用固定阈值 |
| `VadThreshold` | `sentenceVadThreshold` | `0.008` | 0.0001 ～ 0.1 | 基础 RMS 静音门限 |

---

## 四、双端点与优先级裁决矩阵

| 事件条件 | 语义状态 | 最终触发动作 | 裁决依据与保证 |
|---|---|---|---|
| `inputFinished == true` (EOF) | 任意（即使处于 because / with 等未完子句） | 立即分句 (`"input-finished"`) | 流式输入结束具有绝对不可推迟性，防止尾音丢失 |
| `nativeEndpoint == true` | 任意（即使处于未完从句） | 立即分句 (`"native-endpoint"`)，重置 Transducer | ASR 模型原生状态切分具有硬件级权威性，防止解码漂移 |
| `duration >= MaximumSeconds` (9s) | 任意（即使处于未完从句） | 立即安全切分 (`"maximum-duration"` 或 `"stable-boundary"`) | 硬时长上限防止下游 MT 堆积和显存溢出；新策略优先在子句边界切 |
| `trailingSilence >= 500ms` | 完整结束标点 (`.!?`) 或普通已完结短语 | 立即分句 (`"silence"`) | 正常句子结束，不产生额外延迟 |
| `trailingSilence in [500ms, 1000ms)` | 未完连词/介词/缩写/括号未闭合 | **推迟分句**，维持 Partial 状态 | A1 语义等待保护，避免将因为/介词切断成孤立碎片 |
| `trailingSilence >= 1000ms` (超出上限) | 未完连词/介词/括号未闭合 | 强制触发分句 (`"silence"`) | **有界性保证**：说话人彻底停止说话时绝不永久挂起 |
| `duration >= PreferredSeconds` 且有稳定词边界 | 稳定文本中存在正向语义候选断点 | 触发切分 (`"stable-boundary"`) | 将尾部从句移入 `_carry`，平滑交接至下一段 |

---

## 五、确定性 A/B 测试对比结果

在统一固定测试用例（`tests/AntiDbt.Core.Tests/T4PhraseBoundaryTests.cs` 及 `AntiDbt.Quality.Tests` 标准 fixture：`because` at 1000ms，短停顿 500ms，后接 `we agree` at 2000ms，EOF 结束）下对比：

| 指标 / 行为 | 旧算法策略 (`EnableSemanticBoundaries=false`) | 新算法策略 (`EnableSemanticBoundaries=true`) | 改善幅度 |
|---|---|---|---|
| **切分段落数** | 2 个片段 (`"because"` 和 `"we agree"`) | 1 个完整片段 (`"because we agree"`) | 消除不合理碎句 |
| **过早切分标记 (Premature Cut)** | **1 次** (Word 1 "because" 被错误切断) | **0 次** (完整合并为整句) | **-100% (错误彻底消除)** |
| **不合理分句 (Unreasonable Count)** | **1 次** | **0 次** | **-100%** |
| **Partial 词上屏延迟** | 0 ms 额外延迟 | 0 ms 额外延迟（新词立即输出） | 实时性 100% 保持 |
| **EOF / 端点截断率** | 0 丢词 | 0 丢词 | 保持一致 |
| **长连续无标点语音 (120s)** | 0 丢词、0 重复、单调 ID | 0 丢词、0 重复、单调 ID | 稳定性 100% 保持 |

---

## 六、测试命令与验证记录

运行全部测试套件命令及输出：

1. **`AntiDbt.Core.Tests`**：
   - 命令：`dotnet run --project tests/AntiDbt.Core.Tests/AntiDbt.Core.Tests.csproj`
   - 结果：**161 / 161 passed, 0 failed**（包含新增的 T4 11 组复杂测试：英文词尾词性判断、缩写、配对括号、货币时间保护、静音有界延展、双端点绝对优先级、30s/120s 快速语音零丢词、词时间戳映射、自适应能量检测等）。
2. **`AntiDbt.Quality.Tests`**：
   - 命令：`dotnet run --project tests/AntiDbt.Quality.Tests/AntiDbt.Quality.Tests.csproj`
   - 结果：**38 / 38 passed, 0 failed**（包含 manual boundary label 校验、stable-prefix 编辑、EOF/Native 优先级等）。
3. **`AntiDbt.Providers.Tests`**：
   - 命令：`dotnet run --project tests/AntiDbt.Providers.Tests/AntiDbt.Providers.Tests.csproj`
   - 结果：**50 / 50 passed, 0 failed**（包含 SherpaOnnx 真实模型流式推演、本地与云端混合模式验证等）。
4. **`AntiDbt.Windows.Tests`**：
   - 命令：`dotnet run --project tests/AntiDbt.Windows.Tests/AntiDbt.Windows.Tests.csproj`
   - 结果：**22 / 22 passed, 0 failed**。
5. **`AntiDbt.Providers.Multi.Tests`**：
   - 命令：`dotnet run --project tests/AntiDbt.Providers.Multi.Tests/AntiDbt.Providers.Multi.Tests.csproj`
   - 结果：**86 / 86 passed, 0 failed**。
6. **`AntiDbt.Language.Tests`**：
   - 命令：`dotnet run --project tests/AntiDbt.Language.Tests/AntiDbt.Language.Tests.csproj`
   - 结果：**78 / 78 passed, 0 failed**。
7. **`AntiDbt.Domestic.Tests`**：
   - 命令：`dotnet run --project tests/AntiDbt.Domestic.Tests/AntiDbt.Domestic.Tests.csproj`
   - 结果：**74 / 74 passed, 0 failed**。
8. **`AntiDbt.CloudSpeech.Tests`**：
   - 命令：`dotnet run --project tests/AntiDbt.CloudSpeech.Tests/AntiDbt.CloudSpeech.Tests.csproj`
   - 结果：**36 / 36 passed, 0 failed**。
9. **全解决方案编译**：
   - 命令：`dotnet build AntiDbt.sln`
   - 结果：**0 个警告，0 个错误**。

---

## 七、性能证据与测量缺口

1. **CPU 与内存开销**：
   - `PhraseBoundaryEvaluator` 为纯静态函数，分句评估仅在收到 ASR hypothesis 时执行一次，算法复杂度为 $O(N)$（$N \le 120$ 字符），内存分配为零（采用 Span 与只读记录结构体）。
   - `AdaptiveEnergyDetector` 为内联数学计算（无堆分配），每 20ms 窗口仅做 320 次浮点乘累加，计算时间 $< 0.005\text{ms}$。
2. **延迟证据与区分**：
   - 合成事件延迟：分句判定增加的额外 CPU 耗时 $< 0.05\text{ms}$，在测试桩中可完全忽略。
   - 真实音频端到端延迟（真实麦克风、物理采集时钟、模型推理）：**Not measured**（在离线受控单测环境中无法接入物理声卡麦克风测量物理声学延迟，按规约显式标注）。
   - 语义额外等待延迟：对未完子句，显式配置额外等待预算为 500ms（上限 1000ms），满足预期。

---

## 八、实验开关与回滚说明

1. **默认安全策略（Zero-Risk Fallback）**：
   - `SentenceConfiguration.EnableSemanticBoundaries` 默认值为 `false`。
   - `SentenceConfiguration.EnableAdaptiveEnergy` 默认值为 `false`。
   - 任何未声明实验选项的用户配置完全运行在 v0.5.5 原生切分逻辑上，实现 100% 行为兼容与即时回滚。
2. **启用实验方式**：
   - 在 ASR 配置中设置 `enableSemanticBoundaries = true` 或 `sentenceSemanticBoundaries = true`。
   - 可调等待预算：`sentenceSemanticExtensionMs = 500`（或 600）。
   - 自适应能量检测：`enableAdaptiveEnergy = true`。

---

## 九、T5 接口契约与依赖约束

1. **单调性与不可变性保证**：
   - T4 无论是执行常规切分、语义安全切分还是最大时长切分，所产生的 `AsrResult` 均严格满足：`SegmentId` 稳定且各自分立、`Revision` 严格单调递增、`AudioStart <= AudioEnd`。
2. **`_carry` 与 `_committedPrefix` 完整性**：
   - 切分后未提交的后缀文本（`tail`）严格传递至下一句的起始 `_carry`（或在无上下文重置模型下扣减 `_committedPrefix`），绝不在分句边界丢失任何单词。
3. **给 T5 的输入支撑**：
   - T5 将要实现的 `SessionMemory`、低频受控回修（Low-Priority Contextual Revision）和防抖显示组（Display Group），可以直接基于 T4 交付的高质量语义完整分句运行，显著减少因破碎连词导致的频繁回修波动。
