# antiDBT Windows 全仓架构与质量系统性评估 (ARCHITECTURE-REVIEW)

**评估对象**：`E:\AntiDBT-OC`（当前工作分支 `experiment/phase5.6-full-audit`）  
**评估角色**：技术负责人、性能工程师、安全审计员、QA 负责人与独立代码审查员  
**评估时间**：2026-10-25 12:45 UTC-7  

---

## 1. 架构全景与分层关系

antiDBT 采用清晰的分层解耦架构：
1. **`AntiDbt.Core`**：跨平台核心领域层。包含字幕存储 (`SubtitleStore`)、投影排版 (`SubtitleProjection`)、分句策略 (`StreamingSentenceManager`、`PhraseBoundaryEvaluator`、`AdaptiveEnergyDetector`)、翻译调度与会话记忆 (`TranslationScheduler`、`SessionMemory`、`ContextSelector`、`UserGlossary`)、管道编排 (`CaptionPipeline`) 及基础监控指标 (`LatencyMonitor`、`CaptionDiagnostics`)。
2. **`AntiDbt.Windows`**：Windows 平台特定实现。包含 WASAPI 回环音频采集 (`WasapiAudioSource`)、实时 PCM 重采样与环形缓冲 (`StreamingPcmConverter`、`PcmRing`)、Windows DPAPI 密钥安全存储 (`WindowsSettingsStorage`)。
3. **`AntiDbt.Desktop`**：WPF 桌面客户端界面。包含无边框透明置顶窗口 (`MainWindow`)、自适应排版、点击穿透热键 (`Ctrl+Alt+T`)、多语言设置与 Provider 选择对话框 (`SettingsDialog`)。
4. **`AntiDbt.Providers` / `Multi` / `Domestic` / `CloudSpeech`**：可插拔的 ASR 与 MT 服务适配器。包含本地 Sherpa-ONNX 流式识别器、在线云端识别器以及 DeepL、OpenAI、Groq、Google、Azure、Baidu、Aliyun 等翻译提供商适配器。
5. **`AntiDbt.Quality`**：脱机基准评测体系。提供 WER/CER 规范化评分、脱机重放评测与确定性验证。

---

## 2. 核心模块深度审计

### 模块 A：实时音频与 ASR (Audio & ASR)

#### 1. WASAPI 回环采集与生命周期 (`WasapiAudioSource`)
- **实现优势**：
  - 基于 NAudio 的 `WasapiLoopbackCapture` 实现了对系统音频的高效回环录制。
  - 支持 `CaptureStopped` 事件监听，能在设备断开、音频驱动重启时通过 `TaskCompletionSource` 安全捕获异常并通知上层管道。
  - 音频块采用带背压的有界 `Channel<AudioChunk>(capacity: 50, BoundedChannelFullMode.DropOldest)`，防止内存无界上涨。
- **发现的性能与稳定性瓶颈**：
  - **PcmRing 逐字节取模写入**：`PcmRing.Write` 与 `Read` 采用逐字节 `foreach` 循环，并在每个字节上执行 `% buffer.Length` 取模运算。在高频音频流下造成大量不必要的 CPU 周期消耗。
  - **StreamingPcmConverter 逐帧内存分配**：每次音频采集回调（约 10~20ms 一次）都会通过 `using var output = new MemoryStream();` 分配流对象并调用 `output.ToArray()`，造成持续的 Gen 0 GC 压力。

#### 2. Sherpa-ONNX 流式识别与端点 (`SherpaOnnxStreamingAsrProvider`)
- **实现优势**：
  - 支持 Zipformer / Paraformer 等多种流式模型配置。
  - 具备独立的时间线锚点跟踪与分块注入逻辑，支持原生端点检测与主动排空。
- **稳定性保障**：
  - 在 EOF 阶段注入 9,600 个静音采样以保证尾部语音完整排空，避免最后几个单词丢失。
  - 模型加载具有清晰的前置校验，缺失模型文件时抛出语义明确的异常而非引发原生崩溃。

---

### 模块 B：分句与字幕状态 (Sentence Splitting & Subtitle State)

#### 1. 语义分句引擎 (`StreamingSentenceManager` & `PhraseBoundaryEvaluator`)
- **实现优势**：
  - 融合了纯规则稳定短语评分（A1 规则：连词、介词、助动词边界降权，标点符号、句子边界提权）与无模型自适应能量检测（A2a 规则：动态噪声底与回滞门限）。
  - 双端点协调：当 ASR 原生端点到达时立即触发分句；当文本处于未完短语（如以 "because"、"with" 结尾）时，在安全时延预算内短暂等待语义完整。
  - 保留稳定前缀与 carry 机制，保证分句切分过程中原文无丢词、无重复。

#### 2. 字幕存储与并发安全 (`SubtitleStore`)
- **实现优势**：
  - 线程安全：所有内部状态变更均受 `_sync` 锁保护。
  - 会话隔离：支持单调递增的 `SessionId`，切换会话时立即拒绝旧会话的回调。
  - 墓碑机制：对删除的 Provisional 片段维护单调版本墓碑，杜绝延迟到达的旧翻译污染新条目。
  - 有界历史：严格限制最大历史记录数量（默认 2,000 条），超出时自动淘汰最旧条目。
- **发现的性能瓶颈**：
  - **Partial 高频排序退化**：在 `ApplySource` 中，无论是否仅为当前片段的 Partial 文本增量更新，均无条件调用 `_rows.Sort(TranscriptOrder.Compare)`。在长会话状态下每秒数十次排序，存在严重的无谓计算与锁争用风险。

#### 3. 字幕投影与排版 (`SubtitleProjection`)
- **实现优势**：
  - 分离紧凑视图 (`Compact`) 与展开视图 (`Expanded`)，满足实时跟读与历史回顾双重诉求。
  - 智能段落合并：相邻时间段无明显停顿的语句自动聚合为段落；检测到大于静音阈值的停顿或明显终结标点时自动开启新段落。
  - 语言感知空格：中日韩 (CJK) 字符间不插入额外空格，韩语保留词间空格，西文按词边界规范补充空格。

---

### 模块 C：机器翻译与并发调度 (MT & Concurrency)

#### 1. 统一翻译生命周期与配额护栏 (`TranslationScheduler`)
- **实现优势**：
  - **并发槽位护栏**：采用严格的 2 个并发任务槽位限制，底层未完成请求上限 16，杜绝无界并发轰炸外部服务。
  - **优先级抢占**：Final 优先于 Partial，首译优先于后台回修。
  - **身份冻结与校验**：所有翻译请求绑定 `SessionId`、`SegmentId`、`SourceVersion`、`AttemptId`、`ContextFingerprint` 与 `TermsVersion`。当源文修正或会话切换后，返回的旧翻译被确定性拒绝，杜绝过时译文覆写。
  - **防闪烁交接**：回修期间保留当前可见译文，仅在更优翻译成功就绪后原子替换，失败或取消时不抹除已有字幕。

#### 2. 有界上下文与术语一致性 (`ContextSelector` & `UserGlossary`)
- **实现优势**：
  - 上下文选择仅提取同会话且已稳定的历史 Final，字符与条数严格有界（默认最多 4 条、1,200 字符）。
  - 严格遵守词边界截断，截断时明确标记。
  - 术语库仅匹配实际命中的词条，大小写与词边界处理准确。
  - Provider 能力透明降级：支持 DeepL 原生上下文与术语接口；OpenAI/Groq 注入结构化约束；不支持的 Provider 自动安全降级，不构造伪造 API 字段。

---

### 模块 D：WPF 桌面客户端体验与稳定性 (Desktop & UI)

#### 1. 调度安全与防闪烁
- **实现优势**：
  - 所有后台事件向 UI 的通知均通过 `Dispatcher.InvokeAsync` 进行，且设置了 `renderQueued` 节流门限，避免高频 ASR 事件淹没 WPF 消息队列。
  - 自定义无边框窗口支持 8 方向边缘拖拽缩放 (`WM_NCHITTEST`)。
  - 全局热键 `Ctrl+Alt+T` 支持一键切换窗口鼠标穿透（`WS_EX_TRANSPARENT`），方便全屏观影或会议悬浮。
- **发现的渲染瓶颈**：
  - **FindScroller 递归遍历**：在 `Render()` 中生成诊断日志时，每次都调用 `FindScroller(history)` 递归遍历视觉树，在高频刷新时产生不必要的 Dispatcher 开销。

---

### 模块 E：工程质量、隐私与安全合规 (Engineering & Privacy)

#### 1. 密钥安全与隐私防护
- **实现优势**：
  - Windows 平台使用 `ProtectedData` (DPAPI) 加密存储所有 API Key 与 Token，绝不在磁盘以明文保存。
  - 日志中绝不打印敏感密钥、完整 Authorization 头部或全量用户私密内容。
  - 任何源文本与上下文均作为不可信数据输入，禁止提升为系统控制指令。
- **代码整洁与质量**：
  - 全仓 0 警告、0 错误。
  - 556 个自动化测试用例脱机全通，具有极高的回归防护能力。

---

## 3. 总体架构结论

antiDBT Windows 现存架构在并发控制、状态机严密性、生命周期管理与安全隔离方面具备工业级水平。  
当前主要的优化空间集中在**音频采集与字幕存储的热路径微性能优化**（如避免逐字节循环、减少 GC 分配、消除非必要的全量重排序、缓存 UI 视觉树节点），实施这些优化将进一步降低 CPU 与内存开销，提升长会话运行的极致平滑度。
