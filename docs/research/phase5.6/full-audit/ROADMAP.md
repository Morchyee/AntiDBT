# antiDBT 架构演进与技术路线图 (ROADMAP)

**规划基准**：antiDBT Windows 5.6 T6 审计与优化成果  
**规划维度**：性能调优、音频管道、AI 模型集成、架构演进与跨平台愿景  

---

## 1. 近期规划：v0.5.7 稳定版与性能收敛 (1~2 个迭代)

### 1.1 性能与稳定性成果合并
- **目标**：将 T6 验证通过的 4 项热路径优化（`PcmRing` 双段内存块拷贝、`StreamingPcmConverter` 无流对象重采样、`SubtitleStore` 排序快速路径、`MainWindow` 视觉树滚动节点缓存）合并至主干。
- **配置持久化原子化**：在 `WindowsSettingsStorage` 中引入临时文件写入与 `File.Move(..., overwrite: true)` 原子替换机制，消除极限崩溃下的配置损坏风险。
- **脱机质量基准 CI 化**：将 `AntiDbt.Quality` 脱机合成回放集成到本地预提交钩子或 GitHub Actions 流程中，持续守护确定性语义摘要不变。

### 1.2 本地离线 ASR 模型增强
- **目标**：丰富 Sherpa-ONNX 离线模型生态。
- **内容**：提供便捷的离线模型包下载指引与校验工具，支持更多轻量高效的流式模型（如 Paraformer、SenseVoice、Whisper-tiny 流式量化版本），在完全无网环境下提供高可用字幕。

---

## 2. 中期规划：v0.6.0 深度架构演进 (1~2 个季度)

### 2.1 展开视图段落增量排版 (`SubtitleProjection.Expanded`)
- **现状**：展开视图在长会话（上限 2,000 条）状态下每次字幕刷新均全量重算历史段落。
- **演进方向**：
  - 引入增量段落构建器 (`IncrementalParagraphBuilder`)。
  - 仅重新计算尾部 1~2 个活跃段落，已归档的历史段落保持不可变缓存，显著降低展开视图下的 CPU 与内存重分频次。

### 2.2 WASAPI 设备多路选择与声学监控
- **现状**：客户端默认抓取当前 Windows 默认回环设备。
- **演进方向**：
  - 在“设置”弹窗中增加“音频源选择”下拉框，列出所有可用 WASAPI 播放设备及麦克风输入设备。
  - 支持单应用回环采集（WASAPI Process-Loopback Capture，Windows 10 2004+ 原生支持），仅捕获会议软件或播放器声音，不受系统提示音干扰。
  - 在主窗口状态栏增加微型实时音量电平表（Peak Meter），直观展示声音输入强度。

### 2.3 语义分句深度融合 (A1/A2a + 神经 VAD)
- **演进方向**：
  - 在纯规则稳定短语（A1）与自适应能量（A2a）基础上，探索可选接入轻量级 Silero-VAD，在低功耗下精确辨识人声起始与呼吸停顿，进一步收窄软边界等待窗口。

---

## 3. 远期规划：v1.0.0 跨平台与全离线生态 (年度规划)

### 3.1 跨平台桌面客户端探索
- **现状**：核心层 `AntiDbt.Core` 与 `AntiDbt.Quality` 已经实现完全跨平台（纯 .NET 10，零 Windows/WPF 依赖）。
- **演进方向**：
  - 基于 Avalonia UI 或 .NET MAUI 构建跨平台前端，支持 macOS（基于 CoreAudio）与 Linux（基于 PipeWire/PulseAudio）。
  - 保持 100% 复用 `SubtitleStore`、`TranslationScheduler`、`SessionMemory`、`PhraseBoundaryEvaluator` 等全部经过实战检验的核心领域状态机。

### 3.2 离线端到端同传与大模型上下文增强
- **演进方向**：
  - 支持本地轻量端侧大模型（如 Qwen2.5-3B-Instruct / Phi-3.5 量化版）作为翻译引擎，借助 DirectML 或 llama.cpp 实现零网络流出、极致隐私保护的本地实时翻译。
  - 借助端侧模型的大上下文窗口，无缝接入 T3/T5 规范的有界会话记忆与术语库，达到媲美商业云端 API 的上下文连贯性与专业词汇准确度。
