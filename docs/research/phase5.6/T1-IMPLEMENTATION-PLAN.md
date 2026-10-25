# Phase 5.6 T1 Implementation Plan

> 执行方式：使用 superpowers:executing-plans 在当前用户指定的 E:\AntiDBT 内实施，不提交 Git。以本文件记录进度。

**Goal:** 提供独立、默认完全离线的字幕质量评测工具与可测试的指标。

**Architecture:** `tests/AntiDbt.Quality` 为仅引用 Core 的控制台工具和指标库；`tests/AntiDbt.Quality.Tests` 沿用现有无测试框架依赖的控制台断言方式。原生产模块不改。JSON 同时保存来源、配置、运行环境和缺测状态。

**Tech Stack:** .NET 10、System.Text.Json、现有 Core，无新增 NuGet 包。

**Spec:** 用户的 T1 要求及 `../PHASE_5_6_SEGMENTATION_TRANSLATION.md` 中 T1。

## 全局约束与评审重点

- 仅 T1；不改 ASR、分句、MT 默认逻辑，不实现 T2～T5。
- 不联网、不调用付费 API、不下载模型或音频；真实结果仅导入，实时 Provider 装饰器必须显式授权执行。
- 合成夹具不代表录音；人工边界未标注不得输出“正确”，缺测值为 null 并带 N/A / Not measured 原因。
- 规范化保留否定词、数值符号/小数/百分比和货币，不作数字拼写等价替换。
- 字幕随机 ID 规范为稳定序号；回放结果与运行时间/资源数据分离后计算确定性摘要。
- 单调时钟仅在同一 clockId 和频率下计算，音频位置只用于音频边界分析。
- 只保存白名单配置，不读取用户设置、密钥或完整异常；未知 JSON 字段拒绝。

## 文件职责与步骤

1. `Models.cs`：版本化语料/回放/人工标注/译文/时钟/环境 DTO；`TextMetrics.cs`：WER/CER 和规范化。
   - [ ] 写断言、运行 RED；实现 GREEN（含空参考、否定、数字、Unicode、插删改）。
2. `ReplayEvaluator.cs`：调用真实 SentenceManager/Store，稳定化 ID，区分内容错误与人工边界评估。
   - [ ] 回放 RED→GREEN，覆盖无标签、错误标签、修正、EOF、端点、最大时长、重复/遗漏。
3. `TranslationEvaluation.cs`、`TimingMetrics.cs`、`ProviderObserver.cs`：术语提示/盲评、同域时间指标、Core 遥测导入及显式执行许可。
   - [ ] 未测/跨时钟/失败 Provider/隐私/计数测试 RED→GREEN。
4. `BenchmarkRunner.cs`、`Program.cs`、`fixtures/*.json`：离线 CLI、结果保存、环境/资源、八类合成场景与真实数据模板。
   - [ ] 端到端 JSON 往返、两次确定性摘要相同、盲评不泄露策略信息、未发生网络调用。
5. 三份交付报告与本计划进度：构建新工具/测试、运行新测试及 Core 必要回归，检查 diff 和可复现结果。
   - [ ] 记录实际命令、退出码、失败与限制；真实音频/API 一律 Not measured。

## 执行记录

- 初始工作树已有未跟踪的 `docs/research/PHASE_5_6_SEGMENTATION_TRANSLATION.md`，保留。
- Ruling: 使用用户指定工作区，新增两个独立测试工程，不修改 solution 和生产工程；直接项目命令保证不拉入不相关依赖。
- Ruling: 不开发真实 API CLI runner；提供离线结果导入和默认拒绝执行的 ITranslationProvider 观察器。没有录音/凭据不阻塞工具交付，也不生成真实分数。
