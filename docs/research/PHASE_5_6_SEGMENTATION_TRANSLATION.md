# antiDBT Phase 5.6 技术预研：智能分句与跨句翻译

日期：2026-10-25。范围：Windows、C#/.NET 10、WPF；基线为当前工作树 HEAD `e1f0bf3`，产品发布标记 v0.5.5。

本次仅定向阅读源码、相关历史计划和报告，并核对候选技术的官方资料；未修改业务代码、配置或测试，未构建、运行测试、调用翻译服务或安装依赖。文中“当前行为”为静态代码事实；所有候选参数、资源开销和收益均为设计预期或建议验收目标，未经本项目实测。

## 1. 结论与推荐顺序

最值得实施的三个方向：

1. **无新增依赖的分句决策优化**：保留原文 Partial 实时显示、Final 的不可回退边界，以及 9 秒默认段长上限；在稳定词边界中选择更完整的短语，联动评估本地能量静音和 Sherpa 原生端点。
2. **有预算的上下文与轻量术语表**：优先保留近期相关原文，只发送当前片段命中的术语；使主备 Provider 使用同一份语义输入，并明确能力差异。
3. **翻译尝试所有权与受控回修**：先统一普通/上下文任务的取消、物理调用计数和提交资格，再允许下一句对上一句做一次有界修订。直接沿用 Phase 5.5.5 的排序、Session、SourceVersion 和组合票据机制。

建议先完成真实音频基线和任务所有权，再逐项打开优化开关。长期研究方向是“自适应语音活动检测 + 独立文本边界模型”，先旁路评分，证明增益后再参与分句。暂不引入常驻大模型、Python 侧进程或每个 Partial 都调用 LLM 的方案。

## 2. 当前项目状态与代码证据索引

最近实质提交 `7b88afa`（2026-10-22）包含 Phase 5.5.5 加固和本地英文 Zipformer 模型升级；后两次提交为 README 调整。源码默认版本 beta.4 与正式打包覆盖版本号并存，不影响本次算法预研结论。

架构已经支持“采集 → 流式识别 → 字幕状态 → 独立翻译 → 投影显示”，不必重新开发字幕状态机。历史报告称专项 49 项、Core 125 项及 12 套验证通过；这些数字不是本次执行结果，也不等价于真实 ASR/翻译质量证明。

以下代码位置以当前 HEAD 为准；后文使用 C 编号引用，避免重复列出路径。

| 编号 | 代码位置 | 本次使用的证据 |
|---|---|---|
| C1 | [StreamingSentenceManager.cs](E:/AntiDBT/src/AntiDbt.Core/StreamingSentenceManager.cs:5)，`SentenceConfiguration.From`、`Observe`（约 37 行） | 静音/稳定/长度参数，切分优先级，carry 与前缀，批次输出 |
| C2 | [SherpaOnnxStreamingAsrProvider.cs](E:/AntiDBT/src/AntiDbt.Providers/SherpaOnnxStreamingAsrProvider.cs:146)，`BuildConfig`、`ProcessLoopAsync`（约 274 行） | 原生端点、CPU 线程、能量检测、PCM 时间轴、EOF 排空 |
| C3 | [TimedSherpaRecognizer.cs](E:/AntiDBT/src/AntiDbt.Providers/TimedSherpaRecognizer.cs:24)，`GetResult` | 原生 start_time、token 时间和原始文本边界映射 |
| C4 | [CaptionPipeline.cs](E:/AntiDBT/src/AntiDbt.Core/CaptionPipeline.cs:295)，`ReadResultsAsync`；连接及停止逻辑约 113、164 行 | 批次先提交后调度、generation 切换、有界停止 |
| C5 | [SubtitleStore.cs](E:/AntiDBT/src/AntiDbt.Core/SubtitleStore.cs:4)，`BeginSession`、`ApplySources`、`ApplySource` | 状态身份、Final 保护、SourceVersion、粘性译文 |
| C6 | [SubtitleStore.cs](E:/AntiDBT/src/AntiDbt.Core/SubtitleStore.cs:259)，`TryPrepareTranslationDisplayGroup`、`AssignTranslationDisplayGroup`、`UpdateTranslation`、`IsCompatibleDraft` | 组合票据、原子交接、普通单段提交与草稿兼容规则 |
| C7 | [TranscriptOrder.cs](E:/AntiDBT/src/AntiDbt.Core/TranscriptOrder.cs:5)；[SubtitleProjection.cs](E:/AntiDBT/src/AntiDbt.Core/SubtitleProjection.cs:180) | Session/TranscriptStart/ID 排序，累计音频覆盖，显示分段 |
| C8 | [TranslationScheduler.cs](E:/AntiDBT/src/AntiDbt.Core/TranslationScheduler.cs:97)，`IsIncompleteClause`、`TryTriggerContextualRevision`、`Schedule`、`ProcessAsync` | 英语尾词判断、前瞻等待、普通与回修任务 |
| C9 | [TranslationScheduler.cs](E:/AntiDBT/src/AntiDbt.Core/TranslationScheduler.cs:604)，`AcquireSlotAsync`、`CancelPending`、`FlushAsync`、`SelectContext` | 并发优先级、取消范围、上下文筛选 |
| C10 | [HttpTranslationProvider.cs](E:/AntiDBT/src/AntiDbt.Providers/HttpTranslationProvider.cs:46)，`Build`；[TranslationRoutes.cs](E:/AntiDBT/src/AntiDbt.Providers/TranslationRoutes.cs:23) | 不同服务实际发送的上下文，主备路由 |
| C11 | [Contracts.cs](E:/AntiDBT/src/AntiDbt.Core/Contracts.cs:5)；[ProviderHttp.cs](E:/AntiDBT/src/AntiDbt.Providers/ProviderHttp.cs:15) | ASR/MT 契约、默认翻译参数、HTTP 超时与重试 |
| C12 | [HybridStreamingAsrProvider.cs](E:/AntiDBT/src/AntiDbt.Providers/HybridStreamingAsrProvider.cs:170)，`PumpLocalAsync`、`ProcessFinalJobsAsync` | 本地先发布、云端修正、高 revision Final |
| C13 | [TranslationAccuracyBenchmarkTests.cs](E:/AntiDBT/tests/AntiDbt.Core.Tests/TranslationAccuracyBenchmarkTests.cs:36)，约 112、570 行 | 固定评分与模拟译文，不是真实翻译质量评测 |
| C14 | [Phase 5.5.5 实施计划](E:/AntiDBT/docs/plans/phase5.5.5/IMPLEMENTATION-PLAN.md:1017)；[Round 3 报告](E:/AntiDBT/PHASE-5.5.5-REMEDIATION-ROUND3-REPORT.md:256) | 未统一的请求生命周期和后续研究边界 |

### 2.1 历史文档中的一个重要边界

实施计划明确把以下工作留给后续：普通/contextual attempt 统一所有权、lookahead 依赖版本、同 revision 回包胜负、contextual 取消覆盖、物理 outstanding 计数等。Round 3 报告对 AQ-02/AQ-08 的文字名称与原计划不一致。本报告按**具体代码行为及问题描述**制定任务，不把编号视为已解决范围的可靠代称。

Phase 5.5.5 已提供很强的组合译文一致性保护，但不能据此推导“所有单段上下文请求的生命周期竞态均已解决”。这是扩大回修前必须尊重的范围边界，并非本次运行复现的 Bug 结论。

## 3. 现有算法如何决策

### 3.1 Sherpa 输入、静音与 Partial/Final

C2 默认 CPU、2 个线程、greedy_search。PCM16 转为 16 kHz float，每次送入内部音频队列的子块最多 100 ms；音频队列 128 项、结果队列 256 项，满时等待。这些是容量，不代表通常延迟；不能用“100 ms 子块”直接宣称端到端首字延迟小于 100 ms。

`ProcessLoopAsync` 在块内按最多 320 个采样（16 kHz 下 20 ms）计算 RMS。低于默认 0.008 就累计静音采样，否则归零。随后输入识别器，解码所有 ready 特征，再以已处理音频时间调用 `Observe`。没有神经 VAD，也没有从这里获得说话人或词法置信度。

Sherpa 自身端点同时启用：Rule1 默认 2.4 秒，Rule2 默认 0.5 秒，Rule3 默认 9 秒且受 `MaximumSeconds` 约束。`Observe` 的优先级为：

```text
inputFinished
  > nativeEndpoint
  > 静音达到 500 ms
  > 全文稳定、持续至少 1 s 且句末有 .!?。！？
  > 存在稳定空白边界，且达到 5 s 或 120 字符
  > 达到最大 9 s
  > 文本变化则发布 Partial
```

因此：只修改 `sentenceSilenceMs` 不能保证推迟分句，原生端点可能先到；稳定前缀也不参与否决静音/nativeEndpoint 分支。字符 120 是触发偏好边界的条件，**不是所有情况下的严格文本长度上限**；最大时长分支没有要求 stableLength。

EOF 会额外填充 9600 个零采样用于解码模型前瞻，但这些零样本不计入音频时间，之后输出 Final。不要把这部分解码 padding 作为真实静音或新字幕音频。

### 3.2 稳定前缀和增量切分

C1 保留一个默认 300 ms 的假设历史，以保留下来的较早假设与当前 rawText 的最长公共前缀求 stableLength；它不是词置信度，也不是对窗口内每次假设全部取交集。最新文本与较早文本相同，不代表中间没有摇摆。

优先切分取 stableLength 内最后一个空白位置。没有句法分析，不区分空白前是完整短语还是 `because/the/with`。连续说话到 5 秒后可能在稳定但语义未完的位置提交。C8 的未完句判断位于 MT 调度器，当前并未反馈到 C1。

切分后的尾词通过 `_carry` 保留；支持的 transducer reset 后继续利用编码上下文和未读特征，非 context-reset 路线用 `_committedPrefix` 从累计文本中扣除已提交部分。发现前缀冲突时会记录诊断并等待端点/EOF，不会任意改写已提交历史。

C3 只有在 tokens 拼接与原始 Text 对齐且时间数组长度吻合时，才建立空白字符到绝对词时间的映射。切分找不到可靠词时间时退回 audioEnd。任何新标点或文本规范化都必须保留 raw offset 映射，不能直接把规范化文本的位置拿去切 PCM。

### 3.3 字幕状态、顺序和译文交接

C5/C7 将顺序固定为 `(SessionId, TranscriptStart, SegmentId ordinal)`，后续修订保留原 TranscriptStart；同起点时 ID 提供确定顺序，并不能恢复未知的真实语义先后。

- 更高 revision 可以修正源文，包括更高 revision 的 Final；Final 不接受回退到 Partial，也不能用删除事件拆掉已确认 Final。
- 每次接受源状态变化都会生成新的 SourceVersion，包括合法的同 revision Partial→Final。
- 一批 Final + 新 Partial 通过 BatchSize 和 `ApplySources` 一次发布，再进入 MT 调度，避免撕裂中间态。
- 精确译文、兼容草稿、LastVisibleTranslation 是不同状态。粘性显示不代表当前 revision 已翻译成功。
- `IsCompatibleDraft` 检查前缀词边界、疑问形式、数值续写、否定等；不能为减少闪烁而放宽这些语义保护。
- 组合票据保存完整成员、SourceVersion、邻接关系和 AttemptId；提交时原子重验。合译只在组首显示一次，所有独立精确译文就绪后才原子撤组。

C7 的 Expanded 分段还使用 180 字符和累计覆盖后的 2.5 秒真实间隙；Compact 使用 5 秒间隙。这些属于**显示投影**，不等同于 ASR 句边界或翻译单元，不应联动替换为一个“分句阈值”。

### 3.4 普通翻译、上下文与后续回修

C8/C9 的现状：

| 环节 | 当前策略 | 含义 |
|---|---|---|
| Partial | 固定合并窗口默认 350 ms，不因每次更新重新计时；同片段保留最新状态 | 已避免连续更新无限拖延，但仍可能多次调用 MT |
| Final | 抢占同片段旧 attempt；未完句没有 lookahead 时默认再等 400 ms | 实际等待被夹在 200–1000 ms；Debounce=0 时该等待也为 0 |
| 上下文 | 同 Session、按 TranscriptOrder 在前、非空 Final 源文；默认 4 条，调度侧最多 12 条 | 没有确认译文对照、实体表、话题 TTL 或统一 token 预算 |
| 前瞻 | 取顺序上的下一段，允许是 Partial | 有后文不等于后文已经稳定 |
| 并发 | 普通与 contextual 共用 2 个逻辑槽，等待队列优先 Final | contextual 的 Job 也由 Final 建立，未独立降为低优先级 |
| 容量/缓存 | 普通 jobs 最多 128；缓存最多 128 | 回修任务与 one-shot 集合不完全受普通 jobs 生命周期管理 |
| 超时 | 普通请求有链接 CTS、WaitAsync 和最多 16 个未结束底层调用计数；HTTP 另有总超时与有限重试 | 逻辑任务结束不等于服务端撤销或费用退回 |
| 回修触发 | 新 Final 到达，前一 Final 被尾词规则判为未完，且未用过 lookahead/回修机会 | one-shot 按 Session/Segment 记录，不是完整依赖快照 |

`IsIncompleteClause` 只看句末标点或最后一个英语词；句号直接判完整，尾逗号/分号/冒号等判未完。它能捕获 `because`、介词、限定词等，但识别不到很多“最后一个词看似完整、实际宾语/从句未完”的结构，也没有广泛的非英语语法覆盖。

Provider 实际行为（C10）：

- DeepL：最多最近 4 条前文加 lookahead，整体截至 2000 字符。
- Groq/OpenAI 兼容：提示中放最多配置允许的 8 条前文、前文最多 2000 字符，lookahead 最多 1000 字符；当前非流式接收译文。
- 当前 Azure Translator、Google Basic 构造的请求不发送这些上下文字段。
- 对被硬编码视为不支持 context 的 Provider，回修路径改为把前后两段合并翻译，再提交 display group；并非给原 API 增加 context 参数。
- 备用路由会把相同 TranslationRequest 发给 backup，但各适配器使用的字段不同，因此相同请求并不保证相同上下文效果。

当前普通缓存包含语言、目标语言、源文、前文及 lookahead；未来新增术语/记忆/提示策略后，必须把这些影响译文的版本纳入缓存语义。不能仅沿用原键。

## 4. 当前技术局限与风险判断

| 局限 | 代码依据 | 可能影响；验证边界 |
|---|---|---|
| 静音优先于文本语义 | C1/C2 | 500 ms 的思考停顿也可提交未完从句；实际频率未测 |
| 连续讲话偏好“最后一个稳定空白” | C1 | 5 秒附近容易按长度而非短语边界切分；是否影响译文需真实对照 |
| 音量阈值固定 | C2 | 低音量可能被当静音，背景音乐可能阻止静音；不能宣称已有特定错误率 |
| 原生端点与自定义分句双重控制 | C1/C2 | 单独调一个阈值可能不生效，或同时增加等待 |
| 规范化不等于专名恢复 | TextNormalizer + C1 | 全大写句流会被转成句式大小写，不能靠大小写可靠提取实体 |
| 上下文只按条数选源文 | C9/C10 | 不保证保留指代先行词、上一句译名或关键实体；不同适配器截断预算不同 |
| 回修依赖可能变化 | C8/C6 | 支持 context 的单段回修只以 session/id/revision 提交，未携带 lookahead 身份；同 revision 多 attempt 的新旧胜负尚未统一治理 |
| 取消治理有两条路径 | C8/C9 | contextual 独立 Task/CTS，CancelPending 遍历普通 jobs；统一逻辑槽不等于统一物理调用上限。增加回修前应先治理 |
| 未完句 one-shot 不按源版本区分 | C8 | 机会可能用在不稳定后文，后续可靠上下文到达时不一定再次修订；不建议简单移除限制 |
| 当前质量评测有模拟性质 | C13 | 预设评分、规则译文和关闭等待的耗时不能作为真实质量增益或网络延迟证据 |

以上风险是设计分析，不是本次执行复现或修复结果。尤其不能把“拒绝旧 Session”误认为“同 Session、同 revision、不同上下文请求必然安全”。

## 5. 智能语义分句候选方案

### A1. 现有规则的短语边界与有界延迟优化（首选）

**工作原理**：在 rawText 的稳定词边界内枚举少量候选，以句末标点、停顿、括号配对、缩写/小数保护、尾词未完特征、句长压力评分；在靠近当前尾部的有限窗口选一个较完整的短语边界。连续讲话到 PreferredSeconds 时优先合适边界，允许短暂等待；达到 MaximumSeconds、EOF 或必须服从的原生端点仍强制提交。

稳定性可改为保留窗口内假设的公共前缀，并设置历史条数上限；确认稳定的是文本证据，不是声学置信度。词法策略先仅适配英文，其他语言保留旧算法，不能把英语停用词表直接推广到所有语言。

**依赖与资源预期**：纯 C#，无需新库。文本扫描受候选窗口和历史条数约束，CPU 增量预期低；少量字符串/边界记录，内存可界定，但实际分配须测。除主动选择的等待外，不引入模型或网络等待。

**架构影响**：优先把边界特征提炼为 Core 内纯函数，C1 只消费决策；保留 `SentenceUpdate`、BatchSize、ID/revision 和 carry 行为。禁止 Core 反向依赖 Providers，也不让 `StreamingSentenceManager` 直接依赖整个 MT Scheduler。

**关键风险**：文本规则容易过拟合；稳定前缀更严格会让 Final 变慢；短语内切分需要 raw 字符位置和 C3 词时间对应。当前 Native Rule2=0.5 秒，若需延长短暂停顿，须在实验 profile 同步评估端点设置，不能在收到 nativeEndpoint 后无限忽略 reset。

**适合原因**：改动集中、可开关回滚，直接针对现有“最后空白”策略，复用连续语音和分句交接测试。

### A2. 自适应静音检测 + 文本完成度（分两档）

**工作原理**：先采用无模型版本，维护有界的能量分布/噪声底估计、进入/退出语音的双阈值和 hangover，结合近期语速及文本未完特征选择静音阈值。语义明确可较早确认，未完从句允许更长的短暂停顿；长期连续讲话仍由句长与硬上限控制。

**依赖与资源预期**：A2a 用现有 20 ms RMS，纯 C#；计算量随音频采样线性增长，小型统计状态，预期低开销。先比较 EWMA/有界分位数等实现，不宣称固定 CPU 百分比。

A2b 在 A2a 的噪声误判仍显著时再评估 Silero VAD。官方提供 ONNX 和 8/16 kHz 路径；当前官方 wrapper 在 16 kHz 以 512 个新采样为一帧，即 32 ms，并维护循环状态和上下文拼接。此处 32 ms 是输入窗长，不是项目实测响应时间。[官方实现](https://raw.githubusercontent.com/snakers4/silero-vad/master/src/silero_vad/utils_vad.py)、[项目说明](https://github.com/snakers4/silero-vad)。

**新依赖必要性**：神经 VAD 仅在能量法难区分音乐/噪声与语音时有引入理由。可评估 sherpa 已有封装能力；否则需要受控的 ONNX Runtime .NET 接入、模型权重和版本校验。现有 sherpa 自带原生运行时不代表能无冲突地新增任意 .NET runtime。无需 Python 常驻进程。实际内存应测权重、session、arena 和线程，不把模型文件大小当运行内存。

**架构影响**：C2 计算/消费语音证据，向 C1 传递停顿证据；只影响“何时确认”，初期不据 VAD 丢弃或裁剪 PCM。新 Session 必须重置声学状态。

**风险**：噪声底估计会被持续讲话污染，音乐误判仍存在；额外预缓冲和 hangover 会增加确认等待。神经 VAD 不能判断完整语义，也不能替代识别端点配置。采用适配器、异常回退到旧能量法、先旁路记录再决策。

### A3. 独立轻量文本边界评分器（长期候选）

**工作原理**：以 SaT 较小变体（例如 `sat-3l-sm`）或类似边界分类模型，对有界稳定文本尾部预测边界概率。模型只提出候选，不创建/删除字幕；C1 最终综合稳定性、停顿和最大等待做决策。先在影子模式比较模型边界与人工标注。

SaT 官方仓库提供标点缺失文本的句子切分示例和 ONNX 路径；这是工具能力证据，**不是 Windows/.NET 流式实时性证据**。[官方仓库](https://github.com/segment-any-text/wtpsplit)、[官方 README](https://raw.githubusercontent.com/segment-any-text/wtpsplit/main/README.md)。

**依赖与成本预期**：模型、分词/字符映射、ONNX runtime、后处理与许可清单；没有现成 C# 接入在本项目中得到验证。CPU/内存高于规则法的可能性较大，实际数值未知。只在稳定尾文增长或出现候选停顿时运行，限一个推理任务，替换过期输入；推理超预算则采用规则结果，禁止阻塞 ASR 线程。

**架构影响**：新增可选 `ISentenceBoundaryScorer` 一类隔离接口，先异步旁路，不改 Store。分词位置必须映射回 rawText 和词时间。候选报告限制在近期尾部，不能重切所有 Final 历史。

**风险/适合性**：模型可能在书面语表现好而对 ASR 残缺口语失效；依赖后文的预测会随 Partial 改变，不能当作原生流式模型直接使用。它有望超越英语尾词规则，但是否“轻量到适合默认启用”必须由目标 Windows CPU、冷启动及峰值内存验证。

### A4. 独立标点恢复模型（暂缓默认引入）

恢复标点有助于显示与 A1 候选评分，但标点也会误导 C8：当前句号直接判完整。若未来评估，先把“模型预测标点”作为独立特征，不覆盖 rawText 的时间映射，也不让它绕过最大等待。新增模型与延迟成本应与 A3 对照，不同时叠加两个模型作为第一版。

## 6. 跨句翻译一致性候选方案

### B1. 有预算的上下文选择与提示优化

**原理**：保留最近 1–2 条 Final 的全文，另从较早的有限窗口选择命中实体/主题关键词的句子；总条数、字符和 token 都设上限。第一版无需向量库或 embedding，使用确定性的词项匹配；没有相关句时不强行填满窗口。

LLM 输入结构清楚区分当前待译文本、前文、只供理解的后文和术语约束；指示只输出当前译文，禁止把 lookahead 一并翻译。当前已有类似提示（C10），应优化选择与预算，而不是把这句话再次添加就宣称完成改进。上下文文本按数据处理，不能把其中的指令提升为系统规则。

成本低到中：纯 C# 选择器，增加有界字符串处理；LLM 随输入 token 计费，近期原文优先可减少无关上下文。不能用字符数精确推导不同模型的 token 数；有 tokenizer 则精算，无则用保守预算并记录真实 usage，usage 缺失时标未知。

DeepL 官方说明 context 不作为待译内容，且 context 字符不计翻译字符费用；这不意味着零传输或计算延迟。它还支持 glossary_id，但有明确源语言和语言对约束。[DeepL 官方 API](https://developers.deepl.com/api-reference/translate/request-translation)。

Provider 能力应由适配器/描述符表达，避免 Scheduler 仅根据主 Provider 字符串推断 backup 能力。不支持 context 的适配器可维持现有组合翻译，不能把上下文拼进待译源文再假装其未被翻译。

**收益预期与风险**：改善指代和相关语义的机会较高，不能保证解决长距离指代；错误的相关性筛选可能移除关键前提。保留旧窗口作为回滚策略，通过相同源文、不同上下文的真实盲评判断。

### B2. 轻量术语表与专有名词保护

**原理**：按语言对维护受控字典，含源词、目标名、保持原文、词边界、大小写匹配、用户确认状态及版本。优先人工指定的人名/产品名/技术缩写；自动发现只产生候选，不从单次机器译文自动永久确认。

先用少量词典、最长匹配和词边界，不引入 NER 模型。只发送当前源文或必要近邻命中的术语，避免每条请求携带全表。词形与大小写匹配要区别对待，例如普通词 `apple` 与产品名，不能仅靠全大写特征确认专名。

| Provider 类型 | 建议落地方式 | 一致性边界 |
|---|---|---|
| OpenAI 兼容/Groq LLM | 结构化“命中术语对”与保持原文约束 | 模型仍可能不遵守；记录命中与输出检查结果 |
| DeepL | 第一版使用已配置、经验证的 glossary ID；后续才考虑创建/同步 | 当前适配器尚未发送 glossary_id；不可假定已支持 |
| 当前 Google Basic | 明确标注无原生 glossary 支持 | Google Advanced 的 glossary 不能直接套在当前 Basic 请求上 |
| 其他已接入 MT | 逐个核对契约，支持则映射；不支持则声明限制 | 不伪造参数、不承诺跨服务完全一致 |

Google 的官方 glossary 文档属于 Advanced API，说明了术语字典的用途，但不证明当前客户端 Basic 路线具备该能力。[Google 官方说明](https://docs.cloud.google.com/translate/docs/advanced/glossary)。

**依赖/成本**：初版无需新库，几十至几百项字典的匹配可做上限约束，内存与词条数相关。LLM 只增加命中项 token；原生 glossary 的计费和账号能力应以实际服务合同验证。用户术语作为显式配置保存，自动候选/会话推断默认只在内存中。

**风险**：同形异义、词形变化、错误术语传播。任意占位符替换可能被模型删除/改写；全译文字符串替换可能破坏语法。第一版不采用通用占位符或无边界替换；确需结构化占位时必须对恢复完整性严格校验，失败返回普通译文并标记未满足约束，不能无限自动重试。

### B3. 有界会话记忆与受控译文修订

**原理**：建立同 Session、语言对、路由版本下的短期记忆，保存近期稳定源文、确认译名、有限双语对照及来源身份。初版是结构化实体/术语记录，不另调 LLM 生成自由摘要。话题长停顿或 TTL 到期淘汰，源文更正则失效依赖记录；不能把错误译文滚动总结成“事实”。

只允许当前尾部的前一条 Final，或现有合法相邻显示组，在下一段后文稳定后申请一次语义回修。后文最好是 Final；若采用 Partial，只能使用有稳定证据的前缀并锁定依赖版本，避免每次追加一词就请求。

**建议的初始实验边界（不是现有行为或实测最优值）**：

- 最近源文最多 4 条，总源文字符预算 1200；前瞻最多 400 字符，按词边界截取；其中最近 1–2 句优先。
- 会话实体候选最多 64 条，时间 TTL 5 分钟；每次请求最多 16 个命中术语且术语文本最多 400 字符。显式用户词典另受配置上限约束，不因话题变化自动删用户条目。
- 初版只允许尾部前一句、首次译文后 3 秒以内、同一源内容版本最多一次语义回修；整个 pipeline 同时最多 1 个后台回修任务，并受总 2 个逻辑槽约束。
- 若 3 秒窗口已过、用户正在选择/回看该段、后文不稳定或 API 冷却，保留现译文，跳过自动回修。无法获取可靠交互状态时，默认不改回看历史。
- 初始额外语义回修额度可设为每 10 条 Final 最多 2 次，仅作成本护栏实验值；不得把 quota 视为质量指标。

**显示策略**：请求开始不清空旧译文；只有具备当前提交资格且完整成功的结果才原子替换。新结果与旧结果仅空白等价时不刷新。源文新增否定、数值或发生实质改写必须执行原有兼容/失效规则，不能为了视觉稳定继续把不兼容旧译文标为精确正确。组译文继续等全部独立 Exact 完成再撤组；不得逐字输出新译文后再回滚。

**成本与复杂度**：有限字典与小窗口预期内存低；每次回修增加 API 调用及其源文/上下文 token，不能保证上下文质量提升同时减少总费用。成本控制来自减少不稳定 Partial 调用、命中筛选、缓存和回修额度。实现复杂度、回归风险均高于 B1/B2，需要先完成请求所有权。

## 7. 联合优化方案：原文实时、语义有限等待、译文受控交接

### 7.1 推荐数据流

```text
WASAPI PCM（原音频保留连续时间轴）
  → Sherpa 解码 + 有界声学特征
  → 纯规则边界评分：稳定前缀 / 停顿 / 词法 / 硬上限
  → Partial 立即入 Store；需要切分则 Final + 新 Partial 原子批次
  → 翻译策略：稳定预览 / Final / 必要的单次后文回修
  → 冻结本次 Context + Terms + Source/Lookahead 身份
  → 统一请求队列、超时、取消、物理计数
  → Store 原子校验提交资格
  → 既有 Sticky / DisplayGroup / Exact 交接 → WPF
```

分句粗糙会把术语和从句分到不同请求，单独增加前文不能完全补回；等待整句话又会降低字幕可用性。因此原文 Partial 继续即时显示，MT 仅为值得等待的语义边界等待，不阻塞音频采集/识别。

第一版不要求 ASR 为翻译“等到完整句子”。软边界可延后，硬边界仍交 Final；翻译层可以把相邻已定稿片段视为语义单元。ASR Final 表示该识别片段提交，不应被强行解释为语言学句子完整。

### 7.2 一份共享的额外等待预算

建议实验采用最多 600 ms 的**额外语义等待预算**：相对于旧策略首次愿意提交的软边界开始计时，分句耗掉一部分后，MT 只使用剩余额度。它不包含基础停顿检测、原有去抖、排队、解码和服务响应，不能宣称“总延迟≤600 ms”。

例如原策略在 500 ms 静音触发，实验允许未完短语再等 300 ms，则 MT 不再无条件额外等默认 400 ms，而应使用剩余预算或立即请求。原文 Partial 不等这个预算。当前 SemanticWait 有最低 200 ms 的夹值，未来须用独立的剩余预算逻辑表达，不能仅改配置就假定实现了共享预算。

ASR 决策使用音频时间；MT deadline 使用 Stopwatch 单调时钟。预算从音频锚点映射到请求时钟时必须明确断流/未知时间处理，不能直接相减两种时间。拥塞时已消耗的采集年龄也要计入体验预算；丢样与未知锚点不得伪造零等待。

### 7.3 翻译并发、取消和提交资格

先统一普通/contextual 两条执行路径，再启用更多回修。建议设计示意如下，**不是现有接口或本次实现**：

```csharp
// 概念契约：字段形式在后续实现时决定。
AttemptTicket = {
  PipelineEpoch, SessionId, SegmentId, Revision, SourceVersion,
  AttemptId, Kind, ContextFingerprint, TermsVersion, RouteVersion,
  Dependencies: [前文/后文的 ID + Revision + SourceVersion]
};

// 网络返回后在 Store 一次锁内校验并提交；锁内不 await、不调 Provider。
TryCommitAttempt(ticket, fullTranslation);
```

要求：

1. `SessionId`/Epoch 隔离旧连接和重配置；SourceVersion 防止同 revision 升级、删除重建或源状态变化带来的 ABA。
2. 普通与语义回修使用同一 attempt owner。一个段的普通首译返回时，若已被更新的回修资格替代，不能后写覆盖；旧译文可暂时显示，但不能绕过提交规则升级为精确结果。
3. 提交时重验所有被使用的源文依赖。不能“回包时先查 Store、解锁、再按 revision 写入”，否则检查与写入之间仍存在竞态。
4. 组合显示继续走 C6 的完整成员票据、关系重验和 Exact 优先规则；单段 attempt 票据不能绕过组票据，也不能强行用合译覆盖所有独立 Exact 已完成的组。
5. 总逻辑并发先保持 2；队列顺序为新 Final 首译 > 稳定 Partial 预览 > 后台回修。为避免预览饥饿设置有界老化；回修最多 1 个且可直接丢弃过期工作。每段保留最新待处理快照，队列容量保持有界，溢出先取消低优先级工作。
6. 请求开始前和抢到槽后均检查取消/身份/额度。单次总 deadline 覆盖队列、冷却和调用；重试不能重置总预算。所有路径统一遵守 429、terminal error 和用户既有备用费用同意。
7. 保留现有 16 个底层未结束调用的保护值作为首轮基线，并覆盖全部调用路径。取消后的 Provider 若不合作，底层任务结束前仍占物理计数；达到上限暂停派发。槽释放与物理计数释放分别定义，禁止把 WaitAsync 超时当作远端工作已经停止。
8. CancelSegment/CancelPending/stop/dispose 传播到所有派生 attempt；保持原有有界排空和终态结果政策，取消不承诺服务端撤销计费。

### 7.4 ASR 对旧文本的修正如何进入方案

Partial 内容改变沿用同 ID 的新 revision，不额外追加一条“更正字幕”。发生稳定前缀后退时重新评估候选边界，废弃依赖旧内容的未派发 MT。

本地 Sherpa 已提交的片段不随意重开；混合识别的云端纠正可以用更高 revision 的 Final 更新现有 ID（C12）。它是**源文纠正**，与“同源文、更多上下文改善译文”不同，必须失效相关上下文/缓存/旧 attempt。若跨 Final 的音频重新切分不可避免，属于后续更大协议研究；本阶段不通过删除 Final 实现。

## 8. 候选方案对比

表中“低/中/高”都是相对于当前客户端的**预期增量**，不是测量结果；质量列是潜力判断，不是已证实收益。

| 方案 | 翻译质量改善潜力 | 实时性预期 | CPU | 内存 | API Token/调用成本 | 复杂度 | 回归风险 | 架构兼容性 |
|---|---|---|---|---|---|---|---|---|
| A1 稳定短语规则 | 中，主要减少断句损失 | Partial 不变；Final 有界额外等待 | 低 | 低、有界 | 不直接增加；合并后请求变化需测 | 中 | 中，carry/时间边界敏感 | 高，C1 局部替换 |
| A2a 自适应 RMS | 中，取决于音频条件 | 窗口/hangover 增量需测 | 低 | 低、有界 | 不直接增加 | 中 | 中，阈值污染和端点联动 | 高，C2 侧可隔离 |
| A2b 神经 VAD | 中，改善语音/噪声判断 | 输入分帧及推理增加等待 | 待测，高于纯 RMS 的可能性大 | 模型/session 待测 | 不直接增加 | 中高 | 中高，原生依赖/弱语音 | 中，需可选适配器 |
| A3 文本边界模型 | 中高，多语言/无标点潜力 | 旁路不限关键链路；在线须 deadline | 待测，预期高于规则 | 模型及 tokenizer 待测 | 不直接增加 | 高 | 高，流式域适配/映射 | 中，不碰 Store 可控 |
| B1 窗口/提示预算 | 中，改善相关上下文 | 本地选择低开销；服务时间仍可波动 | 低 | 低、有界 | 可减少无关 token；不保证总费用下降 | 中 | 低中，语义回归需盲评 | 高 |
| B2 命中术语表 | 对已收录术语高；总体未知 | 本地匹配预计低开销 | 低 | 随上限有界 | LLM 少量命中项；服务计费各异 | 中 | 中，歧义/占位失真 | 高，需能力映射 |
| B3 记忆与单次回修 | 中高，依赖后文确有帮助 | 首次显示保持；定稿可能稍后 | 低中 | 低、有界 | 增加回修调用；须额度护栏 | 高 | 高，需全路径 attempt 治理 | 中高，保留票据机制 |

**首先尝试**：A1 + B1 的无依赖实验；B2 先支持用户明确指定的小词表；所有新增异步回修必须以前置的 attempt 治理为门槛。

**长期研究**：A2a → 必要时 A2b，以及 A3 旁路评分。仅在真实音频表明规则收益进入平台期且目标 CPU 预算允许时考虑模型默认启用。

**暂不建议**：每个 Partial 请求 LLM 做分句/翻译；全会话无限拼接；逐句生成自由摘要；全文持续重译；为了降低漏词而每次重建/回放识别流；直接套用通用占位符替换所有实体。原因分别是网络/token 放大、累计等待、错误记忆传播、字幕抖动、PCM 所有权和恢复完整性风险。

## 9. 分阶段开发路线：五个小任务

本节是后续开发建议，本次没有执行任何代码或测试变更。各任务独立开关、单独交付；T2 与 T3 可分别开发，T5 依赖二者，模型实验不进入这轮必做范围。

### T1：建立可回放的分句/翻译基线（P0，中等工作量）

- **模块/方法**：围绕 `StreamingSentenceManager.Observe`、`TranslationScheduler`、`PipelineTelemetry`，扩展未来的测试/评测入口；复用 `SentencePolicyTests`、`SentenceContinuityTests`、`TranslationAccuracyBenchmarkTests` 的调度夹具，但把模拟契约验证与真实质量评测分开。
- **交付范围**：固定版本、授权音频和人工句界/译文评分说明；至少覆盖短停顿未完从句、长句不停顿、低音量/噪声、术语、否定数字、Partial 摇摆、云端 Final 更正八类。保存音频时间轴与事件回放输入、模型/hash、参数、硬件、服务/模型版本和错误样本。
- **验收**：离线事件回放可确定性重现相同结果；真实 ASR 测识别错误率，分句测过早切分/可接受边界与延后分布，翻译做匿名乱序成对评分。分别报告首个原文、首个译文、定稿译文及可见修订次数；API 失败/超时单列，不能只统计成功样本。
- **回归/回滚**：不改变默认策略；不以 C13 的预设分数证明质量。真实服务调用作为显式评测步骤，不加入每次离线单测；未配置凭据明确标为未测。

### T2：统一翻译 attempt 的资格与生命周期（P0，复杂度较高但范围限定）

- **模块/方法**：C8 `Job`、`ProcessAsync`、`TryTriggerContextualRevision`；C9 `CancelSegment/CancelPending/FlushAsync/DisposeAsync/AcquireSlotAsync`；C6 增加单段受保护提交入口；C4 仅接入必要的 epoch/停止通知。
- **交付范围**：引入内部统一调用执行器与单段 attempt 票据；普通及已有 contextual 都经同一取消、deadline、错误/429 和物理计数路径。保持 Provider 的 `Task<string>` 结果和既有组合票据约束，不在此任务增加新回修次数或新模型。
- **验收**：两种完成顺序下旧普通/旧回修均不能覆盖新资格；lookahead/source 同 revision 状态变化时旧回包拒绝；取消后排队任务不再发请求；忽略取消的测试 Provider 下底层计数仍有界；过期拒绝做到零状态修改、零 Changed。stop/dispose 在既有总预算内结束或明确报告超时，不能隐藏悬挂工作。
- **回归/回滚**：复用 Phase555/DisplayGroupRevision/TranscriptOrder/StickyTranslation 的人工可控异步夹具，覆盖清历史、换 Session、ID 复用、split/merge、Exact 双向完成和组票据失效；不添加固定 Sleep 消除竞态。以独立提交/开关隔离，保留旧策略回退路径至验收完成。

### T3：不可变的预算上下文与命中术语（P1，中等工作量）

- **模块/方法**：C9 `SelectContext` 的内部上下文构建器；C11 `TranslationRequest` 以兼容既有调用的可选元数据扩展；C10 `Build`、Provider 描述符及 fallback 能力协商。缓存键纳入 ContextFingerprint、TermsVersion、提示/路由版本。
- **交付范围**：B1 最近原文优先和硬预算，B2 人工小词表；只支持已验证服务字段。首版不开发 glossary 管理平台、不运行自动 NER、不新增免费文本摘要调用。术语存储配置与 UI 可在未来独立扩展，先用受控内部输入完成验证。
- **验收**：同一请求的上下文/术语在 await 期间不可变；主备接收相同规范语义输入；不支持字段明确降级；相同文本在术语版本变化后不能命中旧缓存；自定义提示不能无声覆盖强制的只译当前文本约束。实际服务术语遵从率与 token 增量在 T1 集合上报告，不能承诺 100%。
- **回归/回滚**：保持旧请求构造方式可用，关闭开关等价于原窗口；同语种直通、语言验证、备用服务费用同意保持原有合同。

### T4：稳定短语边界与无模型自适应停顿（P1，中等工作量）

- **模块/方法**：C1 `SentenceConfiguration/Observe`；新增 Core 纯规则特征函数；C2 `BuildConfig/ProcessLoopAsync`；C3 仅在需要时加强 raw offset 校验，不改原生 ABI。
- **交付范围**：先 A1；A2a 以独立实验开关接入。默认旧策略不变。英文实验 profile 联动原生端点与文本停顿，保留 EOF 与默认 9 秒 MaximumSeconds；软边界等待不反复重置。
- **验收**：原文 Partial 不增加人为等待；30/120 秒不停顿夹具词序和词数不丢不重；缩写、小数、括号和 `because/the/with` 样例有明确边界预期；前缀摇摆、无空格文本、词时间缺失、空 EOF、nativeEndpoint 与最大时长同时触发均覆盖。对时间断流不臆造词时间或静默。
- **回归/回滚**：扩展 SentencePolicy/Continuity 和 HybridSentence 测试；Final+Partial 仍一次批次可见、ID/revision 单调；旧模式保留现有 500 ms 静音夹具。新增规则与能量自适应可分别关闭，模型不在本任务引入。

### T5：尾部有界记忆和单次语义回修（P1，依赖 T2/T3）

- **模块/方法**：C8 `TryTriggerContextualRevision/ProcessAsync`，C9 调度优先级及会话清理，C6 单段提交资格与组票据交接；C7 仅消费既有完整状态，必要时通过最小接口接收“正在回看/选择”抑制信号。
- **交付范围**：B3 的结构化记忆、TTL、一次回修、回修 quota 和共享额外等待预算。明确源文更正与同源文语义回修的不同版本规则，不解锁任意历史全文重译。
- **验收**：超过源文/实体/年龄上限立即淘汰；旧 Session 记忆不得注入新请求；首译保留至新结果成功，回修失败/取消不清空译文；相同源内容版本最多一次自动语义回修，回看/选择历史不被自动改写。回修不得挤占已排队 Final 首译，忽略取消时仍受 T2 物理上限保护。
- **回归/回滚**：对上下文改写、路由切换、组成员被删/合并、独立 Exact 先后完成、stop 时回修回包都做逐帧断言。关闭 B3 后仅保留旧调度/已验证首译路径，记忆仅会话内存不形成需迁移的持久数据。

## 10. 验收矩阵与实验门槛

以下是建议目标，需先在 T1 明确硬件和语料，**不是已获得的效果数据**。

| 维度 | 后续验收方式与初始门槛 |
|---|---|
| 正确性硬约束 | 排序、会话隔离、Final 不回退、全批原子发布、组合不重复显示、旧资格拒绝零修改：确定性夹具必须全部满足 |
| 语义质量 | 人工标注同一音频，比较过早分句/术语不一致/指代错误；报告成对胜平负及每类样本，不预设“提升 X%”。关键否定、数字、人名不得新增系统性退化 |
| 原文实时性 | 同机同音频相对旧模式，P95 首字增量初始目标≤100 ms；所有额外等待须可由日志解释，不把模型块长当首字延迟 |
| 译文实时性 | 分别测首译和定稿，记录基础停顿、额外语义等待、队列、服务和上屏；额外语义等待不得超过设定 600 ms 预算及一个决策步长；网络总时延不作固定上限承诺 |
| 连续语音 | 沿用默认最大 9 秒夹具约束与容差；硬时长允许的词时间误差单列，不为了追求整句无限等待 |
| 资源 | 首轮无模型路径可把新增工作集≤10 MiB、平均 CPU 增量≤1 个进程 CPU 百分点作为试验准入预算；明确采样/核数口径。模型方案另设预算，不满足就旁路或不启用 |
| 成本 | 记录请求数、回修数、取消数、实际 input/output usage 或计费字符；缺 usage 标未知。按每分钟同音频比较，不将本地缓存命中当真实远端调用；首轮新增语义回修受 2/10 Final quota 约束 |
| 视觉稳定 | 逐帧验证非空旧译文不会仅因开始请求而消失；精确交接无重复、无撕裂。真实原文语义改写按不兼容策略处理，不用强行保留掩盖错误 |
| 任务上限 | 总逻辑槽 2、后台回修≤1、所有底层未完成调用≤16；队列和记忆有界。定义重试/fallback 子调用计数口径，不能只统计外层 Task |
| 停止/切换 | 保持既有有界 drain；旧 generation/epoch 不可再派发新请求或提交结果；Provider 不合作时报告超时及仍未完成计数 |
| 长时行为 | 至少用小时级事件回放检查集合/缓存/任务稳定，并在真实 Windows 会话测 UI；不以事件模拟替代实际声学与 API 测量 |

真实效果实验应固定音频/模型和设置，先只比较一个变量，再比较 A1+B1/B2 联合效果。测试语料须包括未参与规则调参的保留集；从静态模拟、真实本地音频到真实服务分别报告，不能混为一次“全部通过”。

## 11. 主要实施风险与保护措施

1. **延迟叠加**：ASR 端点、文本等待、MT 去抖和服务冷却均会增加时间。使用共享预算和阶段日志，优先跳过回修而不是阻塞首译。
2. **原生 reset 语义**：项目固定 sherpa 1.13.8。上游同版本 transducer Reset 实现保留音频样本，编码状态行为还受配置和结果分支影响；不能推论到所有模型/版本。保持当前流所有权，任何 reset 调整先跑词数/词时间连续性验证。[固定版本上游源码](https://github.com/k2-fsa/sherpa-onnx/blob/v1.13.8/sherpa-onnx/csrc/online-recognizer-transducer-impl.h)。
3. **不同类别版本混淆**：ASR Revision、SourceVersion、MT AttemptId、Context/Terms/Route 版本职责不同；MT 回修不伪造 ASR revision。新源文必须取消/失效旧依赖，单纯新增后文不触发全历史失效风暴。
4. **组合显示被新单段入口绕过**：保留组票据资格与独立 Exact 的优先关系；失败不可清空组回退。预先定义普通首译与回修资格所有权，再开新入口。
5. **锁顺序与事件重入**：Store 锁内只校验/更新，不等待网络；Changed 在锁外；沿用不在 Scheduler.sync 内跨入 Store 的约束，避免新记忆/票据引入反向锁依赖。
6. **多 Provider 不完全等价**：能力、语言对、计费和模型提示遵从性存在差异，统一的是输入预算与提交合同，不是保证译文风格相同。保留用户对备用调用费用的选择。
7. **术语/记忆污染**：只确认可信词条，错误候选可撤销；新 Session 和语言切换清理推断记忆。研究数据和文本诊断保持显式选择，不默认扩大持久记录。
8. **依赖部署**：首轮无需新包；若引入 Silero/SaT，后续单独核对模型/license、hash、Windows x64 原生库冲突、单线程配置及冷启动。不以官方其他机器的模型性能作为本项目承诺。

## 12. 下一步的具体开发起点

建议下一次开发先做 **T1 真实回放基线 + T2 attempt 所有权的接口与确定性用例设计**，随后实施 T2。A1 的纯规则特征函数、B1 的上下文选择器可独立形成小范围实验，但在 T2 验收前保持新增自动回修关闭。

首轮落地优先无需依赖的 A1、B1、人工 B2；A2a 根据音频证据追加。只有这些方案在真实语料上遇到明确瓶颈，才为 A2b/A3 安排独立模型验证任务。

本次交付只有本报告；上述类型、参数、开关、测试及第三方接入均为后续建议，尚未实施。
