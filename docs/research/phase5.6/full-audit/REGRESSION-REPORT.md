# antiDBT T6: 全量回归测试与质量验证报告 (REGRESSION-REPORT)

**审查执行**：QA 负责人与独立代码审查员  
**测试模式**：脱机全量自动化测试（零外部网络依赖、零云端计费调用）  
**回归基准**：提交点 `d1f38a6` (T5 Checkpoint)  
**优化验证分支**：`experiment/phase5.6-full-audit`  
**测试时间**：2026-10-25 12:54 UTC-7  

---

## 1. 全套 8 个测试工程执行对比与回归结论

| 序号 | 测试工程 | 测试用例数 | 优化前耗时 (ms) | 优化后耗时 (ms) | 通过率 | 回归状态 |
| :---: | :--- | :---: | :---: | :---: | :---: | :---: |
| 1 | `tests/AntiDbt.Core.Tests` | 173 (+1) | 26,938 ms | 24,468 ms | 100% (173/173) | **通过 / 零回归** |
| 2 | `tests/AntiDbt.Quality.Tests` | 38 | 1,082 ms | 1,080 ms | 100% (38/38) | **通过 / 零回归** |
| 3 | `tests/AntiDbt.Providers.Tests` | 50 | 17,604 ms | 5,181 ms | 100% (50/50) | **通过 / 零回归** |
| 4 | `tests/AntiDbt.Windows.Tests` | 23 (+1) | 3,932 ms | 866 ms | 100% (23/23) | **通过 / 零回归** |
| 5 | `tests/AntiDbt.Providers.Multi.Tests` | 86 | 17,515 ms | 7,390 ms | 100% (86/86) | **通过 / 零回归** |
| 6 | `tests/AntiDbt.Language.Tests` | 78 | 7,841 ms | 4,628 ms | 100% (78/78) | **通过 / 零回归** |
| 7 | `tests/AntiDbt.Domestic.Tests` | 74 | 21,875 ms | 5,467 ms | 100% (74/74) | **通过 / 零回归** |
| 8 | `tests/AntiDbt.CloudSpeech.Tests` | 36 | 13,088 ms | 826 ms | 100% (36/36) | **通过 / 零回归** |
| **合计** | **8 套工程全量测试** | **558** | **109,875 ms** | **49,906 ms** | **100% (558/558)** | **全量通过 / 无任何回归** |

> **回归结论**：优化后的代码在保持 100% 测试通过率的同时，整体测试工程运行耗时从 109.9 秒缩短至 49.9 秒（提速 54.6%），证明内部热路径微优化显著减轻了调度与计算开销。

---

## 2. 质量评测体系确定性一致性验证 (Synthetic Corpus Verification)

执行评测：`dotnet run --project tests/AntiDbt.Quality/AntiDbt.Quality.csproj -- evaluate tests/AntiDbt.Quality/fixtures/synthetic-corpus.json <temp-output>`

- **评测样本数**：8 个标准合成语音/语义事件序列
- **基线确定性摘要**：`af4fb60e0847d7c7a22be344178efc0a84f245276cf0df96a487d358c70774cd`
- **优化后确定性摘要**：`af4fb60e0847d7c7a22be344178efc0a84f245276cf0df96a487d358c70774cd`
- **校验结果**：**完全一致 (Identical)**
- **结论**：`PcmRing`、`StreamingPcmConverter`、`SubtitleStore` 及 `MainWindow` 节点的优化完全没有改变 ASR 与 MT 分句、规范化或文本评估的语义逻辑。

---

## 3. 关键专项验证覆盖情况

### 3.1 并发与时序安全专项 (T2 Concurrency & Race Conditions)
- `SourceVersion` 单调递增与过时译文拒绝机制保持完好。
- 译文乱序到达测试（先完成的后发请求与慢请求竞态）完全通过，绝不过时覆写。
- 忽略物理取消的 Provider（模拟底层 HTTP 仍在持续传输）未能突破 16 未完成请求门限和 2 逻辑并发槽位。

### 3.2 语义上下文与术语一致性专项 (T3 Context & Terminology)
- 上下文有界预算截断严格遵守单词边界，并保留被截断标记。
- 术语命中大小写敏感度与边界测试完全通过。
- Provider 能力透明降级机制运作正常，不支持上下文的 Provider 未被注入非法参数。

### 3.3 语义分句与双端点协同专项 (T4 Sentence Boundaries)
- A1 规则短语评分器运作正常，针对 "because", "the", "with" 等未完词的额外等待在预算内受控生效。
- A2a 自适应能量检测噪声底跟踪与回滞门限无丢词、无截断、无状态漂移。

### 3.4 会话短期记忆与受控回修专项 (T5 Bounded Memory & Controlled Revision)
- 8 点受控回修资格校验 (`ValidateRevisionEligibility`) 100% 生效。
- 仅尾部相邻 Final 可触发最多 1 次上下文回修，成功原子交接，失败保留当前有效字幕，零闪烁。
- 内存条目限制（最多 64 项）与 TTL 淘汰机制运行稳定。

### 3.5 长会话内存与状态持久专项 (T6 Long-Session Stress)
- 在 500 条基准段落加载及 200 次高频尾部 Partial 密集刷新场景下，`SubtitleStore` 保持单调有序且响应平稳。
- 排序快速路径避免了对长历史列表的不必要反复排序，有效消除了 UI 与调度器之间的锁争用。

---

## 4. 未测量项与人工验收项声明

1. **真实物理声学延迟**：脱机环境下标记为 `Not measured`。
2. **外部商业 API 成本与时延**：脱机 Mock 环境下标记为 `Not measured`，严禁产生任何真实付费费用。
3. **真实桌面高分屏与窗口穿透交互**：标记为 `Manual Verification Required`，需依照人工测试清单在实体 Windows 桌面上实操。
