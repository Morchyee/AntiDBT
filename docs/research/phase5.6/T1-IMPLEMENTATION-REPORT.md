# antiDBT Phase 5.6 T1：技术实现与架构设计报告

**报告编写人**：Antigravity（antiDBT Windows 首席工程师 / 软件架构师 / 质量负责人）  
**编制日期**：2026-10-25  
**代码路径**：[tests/AntiDbt.Quality](file:///e:/AntiDBT-AG/tests/AntiDbt.Quality) 及 [tests/AntiDbt.Quality.Tests](file:///e:/AntiDBT-AG/tests/AntiDbt.Quality.Tests)  
**目标**：建立独立、离线优先、确定性、高保真度的真实音频、分句和翻译质量评测基线工具链。

---

## 1. 架构设计与全局设计原则

T1 评测体系在设计之初确立了严格的技术边界，确保评测代码与生产系统完全解耦：

```text
               +-----------------------------+
               |     antiDBT.sln 生产系统    |
               |  (Core / Windows / Desktop  |
               |   Providers / CloudSpeech)  |
               +--------------+--------------+
                              ^
                              | 仅单向只读引用 Core
               +--------------+--------------+
               |     tests/AntiDbt.Quality   |
               |    (独立评测工具与指标库)     |
               +--------------+--------------+
                              ^
                              | 单元测试与验证断言
               +--------------+--------------+
               |  tests/AntiDbt.Quality.Tests |
               |     (38 项全面质量断言)      |
               +-----------------------------+
```

### 1.1 五大核心设计准则

1. **零生产侵入性（Non-invasive）**：
   - 评测工具作为一个独立的 C# / .NET 10 控制台工具（`tests/AntiDbt.Quality`）实现，仅单向引用 `src/AntiDbt.Core`。
   - 严禁修改任何生产分句、ASR 驱动、翻译调度或 WPF 界面逻辑；不将评测工程强行加入主解决方案 `AntiDbt.sln`，避免改变生产构建拓扑。
2. **零新增外部依赖（Zero External Dependencies）**：
   - 完全基于 .NET 10 原生库（`System.Text.Json`、`System.Security.Cryptography`、`System.Text.RegularExpressions`）与既有 Core 契约构建，不拉取第三方测试框架（如 xUnit/NUnit）或外部算法包。
3. **真实与合成严格区分（Truth in Testing）**：
   - 评测数据结构包含显式的证据类别（`EvidenceKind.Synthetic`、`EvidenceKind.RecordedAudio`、`EvidenceKind.RecordedApi`）。
   - 合成夹具仅用于验证评测工具链与算法指标的逻辑正确性；当缺少真实音频或人工金标时，指标严格输出 `Not measured` 或 `N/A`，严禁将合成回放冒充真实模型表现。
4. **结果完全确定性（Deterministic Reproducibility）**：
   - 屏蔽字幕随机生成的 GUID、操作系统差异和执行墙钟时间，将回放结果映射为规范化序号（`s1, s2...`），计算确定性 SHA-256 摘要。
   - 在相同输入下，多次独立执行生成的摘要哈希值必须比特级一致。
5. **安全与隐私白名单（Fail-Closed Security）**：
   - JSON 序列化开启全局反序列化白名单，拒绝任何未知字段；严禁序列化包含 API 密钥或敏感凭据的生产配置。
   - 外部 Provider 装饰器默认处于硬禁用状态（`allowExecution = false`），严防意外发起付费或网络调用。

---

## 2. 模块技术实现详述

### 2.1 T1.1 评测数据体系（Models.cs & BenchmarkJson.cs）

为了支持真实音频采集元数据、多模型 ASR 结果、分句边界标注、多 Provider 译文及时间资源遥测的持久化，设计了版本化的数据契约（Schema Version 1）：

- **`Corpus` & `QualitySample`**：
  - 核心样本容器，包含唯一的 `Id`、场景标签 `Tags`、语言对（`SourceLanguage`、`TargetLanguage`）。
  - `Provenance` 记录数据来源、许可授权（`LicenseOrConsent`）及采集时间戳；针对真实音频强制要求许可声明。
- **音频元数据（`AudioMetadata`）**：
  - 记录音频相对路径、SHA-256 校验和、采样率、声道数及毫秒级音频时长。
- **策略白名单（`AsrPolicy` & `TranslationPolicy`）**：
  - 仅序列化评测必需的白名单参数（如采样率、线程数、端点规则、超时、防抖、上下文条数等），杜绝将包含凭据的 `AppSettings` 反射导出。
- **边界与词项标注（`BoundaryAnnotations` & `TermRule`）**：
  - 支持人工标注的词边界区间（`Acceptable` 与 `Premature`）及评审人信息。
  - 支持专业术语多目标译文规则匹配。
- **数据安全与序列化约束（`BenchmarkJson`）**：
  - 文件体积硬上限 16 MiB，最大样本数限制 1000 项。
  - 使用 `JsonUnmappedMemberHandling.Disallow`：一旦 JSON 中混入未经定义的属性（例如 `apiKey`、`password`），立即拒绝解析并抛出 `JsonException`。
  - 文件写操作采用 `FileMode.CreateNew`，严格防止已有的基线报告被意外覆盖。

### 2.2 T1.2 ASR 质量评测（TextMetrics.cs）

实现了标准化的文本归一化与编辑距离算法：

1. **规范化规则（Normalization `en-v1`）**：
   - 采用 Unicode NFC 标准化形式，将弯引号 `’` 转为标准单引号 `'`，全角/Unicode 减号 `−` 转为 ASCII `-`，统一转换为小写。
   - **保留关键语义信息**：保留缩写词内部单引号（如 `don't`）、带符号的数值（如 `+15`、`-5%`）、带前导小数点的数字（如 `.5`）、时间表达式（`12:30`）、货币符号（`$`, `€`, `¥`）与数学符号（`≥`, `°`）。
   - 过滤与语音识别质量无关的装饰性标点，避免对句末句号、感叹号的不一致切分导致虚假惩罚。
2. **WER / CER 动态规划算法（`Edit<T>`）**：
   - 基于一维滚动数组实现经典的 Levenshtein 动态规划，单次比对预算限制在 25,000,000 单元内，防止长语料导致的内存与 CPU 爆炸。
   - 状态转移明确区分替换（Substitution）、删除（Deletion）与插入（Insertion）：
     $$\text{Distance} = S + D + I$$
     $$\text{WER/CER Rate} = \frac{S + D + I}{\text{Reference Units}}$$
   - **平局处理策略（Tie-breaking）**：当距离相同时，严格按照对角（替换）→ 垂直（删除）→ 水平（插入）的确定性优先级选路，输出稳定的对齐路径。
   - **边界防御**：参考文本为空时，错误率输出 `null`（不伪造除以零的分数），但准确统计插入词数；识别文本为空时，错误率输出 1.0，准确统计删除词数。

### 2.3 T1.3 分句质量评测（ReplayEvaluator.cs）

分句评测基于生产核心组件的完全重放，不走简化模拟逻辑：

1. **生产组件实例化重放**：
   - 直接通过真实 `StreamingSentenceManager` 与 `SubtitleStore` 执行。
   - 支持两种输入流：分句事件流（`SentenceEvents`，模拟流式 ASR 的 Partial/Final 增量输入）与 ASR 批次流（`AsrBatches`，模拟端点或离线切片批次）。
2. **规范化 ID 映射**：
   - 建立内部字典将生产生成的非确定性 Segment ID 投影为 `s1, s2...`，确保输出的 Final 段列表具有确定顺序。
3. **分句边界与人工标注对齐**：
   - 当人工标注存在且 ASR 文本与参考文本对齐时，比对实际 Final 切分点与参考词区间的偏差：
     - 若切分点落在 `Acceptable` 范围内，标记为合理。
     - 若切分点落在 `Premature` 范围内（如因 500 ms 停顿在未完从句处被误切），标记为早切（`PrematureCount`）。
     - 当文本不匹配或无人工标注时，明确输出 `N/A: transcript mismatch` 或 `N/A: no reviewed boundary annotation`。

### 2.4 T1.4 翻译质量评测（TranslationEvaluation.cs & ProviderObserver.cs）

针对机器翻译质量的客观评测设计了多维比对机制：

1. **术语合规与术语漂移（Term Drift）检测**：
   - 根据 `TermRule` 检查译文中是否正确命中了合法的目标译名（支持 CJK 字符包含匹配与西文字词边界精确匹配）。
   - 统计同一策略下同一源术语在不同句子中的目标词变体，若出现多个不同译名（如同时使用“欧艾”与“开放人工智能”），记录为术语漂移。
2. **双盲人工评审机制（Blind Evaluation）**：
   - 提供 `Blind` 导出能力：查找同一句源文本下不同策略或 Provider 生成的译文对。
   - 通过对 `(SampleId + A_Id + B_Id)` 进行 SHA-256 哈希计算确定性奇偶性，随机打乱 A/B 候选顺序，生成剥离 Provider 信息的 `blind-review.json`，并将真实映射关系保存在评审人不可见的 `blind-key.json` 中。
3. **Provider 观察器与安全沙箱（`ProviderObserver`）**：
   - 包装 `ITranslationProvider`，默认 `allowExecution = false`；未显式启用时调用将抛出 `InvalidOperationException`。
   - 每次调用记录精确的单调时钟耗时、不可变的上下文快照；发生异常时仅记录 `Outcome = Failed`，绝不向评测日志中倾倒异常堆栈（避免泄露网络 URL、Token 等秘密）。

### 2.5 T1.5 延迟与资源监测（TimingMetrics.cs & BenchmarkRunner.cs）

1. **单调时钟域严格隔离**：
   - 每个时钟观测值绑定唯一的 `ClockId` 与 `Frequency`。
   - 严格拒绝跨时钟域计算；时间戳逆序（`end < begin`）或负延迟一律输出 `null` 并标记为无效。
   - **时间基准严格分离**：音频时间戳（PCM 偏移）仅用于衡量声学时长与音频切分点，系统单调时钟（Stopwatch Ticks）用于衡量系统端到端首字/首次译文显示延迟与 Final 提交延迟。两者绝对禁止相减或混合。
2. **系统资源探测器（`ResourceProbe`）**：
   - 在评测运行过程中动态采样进程的 CPU 耗时、当前工作集内存（WorkingSet）与峰值内存。
   - 在输出中明确标注 `Scope: Evaluation harness only; not antiDBT UI/ASR/API resource usage`，避免将评测工具的内存消耗误判为 WPF 桌面端的性能表现。

---

## 3. 评测 CLI 工具（Program.cs）

评测工具提供轻量、自包含的命令行接口：

| 子命令 | 参数 | 功能说明 | 限制与安全特性 |
|---|---|---|---|
| `validate` | `INPUT.json` | 静态与动态语义校验 | 验证 Schema v1 规范、检查分句/翻译数据合法性，不输出结果文件 |
| `evaluate` | `INPUT.json OUTPUT.json [--revision REV]` | 执行全量离线评测与回放 | 生成包含回放、指标、资源及确定性 SHA-256 摘要的完整评测结果 JSON |
| `blind` | `INPUT.json OUTPUT_DIR` | 导出双盲评测数据集 | 导出脱敏后的 `blind-review.json` 与映射密钥 `blind-key.json` |

---

## 4. 总结

Phase 5.6 T1 的评测体系已具备生产级的健壮性、完全的离线自闭环能力和零侵入的安全设计。所有代码已在 `tests/AntiDbt.Quality` 目录下就绪，可供后续长期评测任务可靠运行。
