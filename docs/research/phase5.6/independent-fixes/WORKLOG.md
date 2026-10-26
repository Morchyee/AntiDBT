# antiDBT Phase 5.6: 独立审查专项修复日志 (WORKLOG)

**执行定位**：antiDBT Windows 技术负责人、并发安全审计员、性能工程师与独立代码审查员  
**主工作目录**：`E:\AntiDBT-OC`（严格遵守隔离原则，绝不触碰 `E:\AntiDBT` / `E:\AntiDBT-AG`）  
**基线检出点**：`76ebbee`  
**当前分支**：`experiment/phase5.6-independent-fixes`  
**启动时间**：2026-10-25 18:16 UTC-7  
**完成时间**：2026-10-25 18:42 UTC-7  

---

## 一、阶段推进清单

- [x] **第一阶段：接管审查现场**（完成 `HANDOFF.md`，现场状态干净，锁定分支）
- [x] **第二阶段：建立独立验收工程并复现 8 项失败**（完成 `BUG-REPRODUCTION.md`）
- [x] **第三阶段：系统修复与并发原子性审查**（完成 `FIX-REPORT.md` 与 `CONCURRENCY-REVIEW.md`）
- [x] **第四阶段：强化自动化验证与全量回归**（完成 `REGRESSION-RESULTS.md`）
- [x] **第五阶段：再次独立深度审查与最终验收**（完成 `FINAL-ACCEPTANCE.md`）

---

## 二、详细操作日志

### 2026-10-25 18:16 - 现场保护与接管
- 核对工作目录，确认处于干净状态。
- 从 `experiment/phase5.6-full-audit` 创建并检出独立修复分支 `experiment/phase5.6-independent-fixes`。
- 检索并读取 Codex 历史会话日志，定位到中断前新增的独立验收测试工程及源码。
- 在 `tests/AntiDbt.IndependentAcceptance/` 重建工程，加入 `AntiDbt.sln`。
- 完成 `docs/research/phase5.6/independent-fixes/HANDOFF.md`。

### 2026-10-25 18:20 - 缺陷复现
- 补齐 Codex 中断未存的第 8 项测试 `revision-quota-counts-all-finals`。
- 运行 `dotnet run --project tests/AntiDbt.IndependentAcceptance/AntiDbt.IndependentAcceptance.csproj`。
- 准确复现全部 8 项失败：
  1. `pcm-large-output-rejected-before-writing` -> 溢出窄化导致数组越界未受控异常。
  2. `scheduler-clear-recreate-same-revision-source-version` -> 同 ID/Revision 重建后任务漏译。
  3. `memory-hard-character-budget-single-oversized-pair` -> 2000 字符单条句对突破 100 字符硬预算。
  4. `memory-source-update-during-translation-notification` -> store.Changed 回调失效后旧版本内存复活。
  5. `context-snapshot-is-actually-immutable` -> 转型为 ContextItem[] 直接就地篡改文本。
  6. `context-off-restores-legacy-unbounded-input` -> 关闭新功能后仍被强行截断至 5 字符。
  7. `revision-quota-counts-all-finals` -> 滑动窗口漏计正常 Final，12 句后配额无法续约。
  8. `wpf-control-template-rebuild-invalidates-cache` -> 模板重建后缓存指向脱钩的旧 ScrollViewer。
- 完成 `docs/research/phase5.6/independent-fixes/BUG-REPRODUCTION.md`。

### 2026-10-25 18:27 - 逐项根治与 TOCTOU 消除
- **F-IND-01**：在 `AudioSources.cs` 中增加前置 `long` 样本数及数组上限校验，抛出合法 `ArgumentOutOfRangeException`。
- **F-IND-03**：在 `SessionMemory.cs` 中解除单条保护，硬预算超额时严格循环淘汰并清理实体。
- **F-IND-05**：在 `TranslationContext.cs` 中使用 `Array.AsReadOnly(...)` 深度包装，阻断可变转型。
- **F-IND-08**：在 `MainWindow.cs` 中引入 `EnsureHistoryScroller()`，每次基于 `IsDescendantOf` 检测自愈。
- **TOCTOU 消除**：在 `SubtitleStore.cs` 中增加 `ApplyContextualRevision`，在持有 `_sync` 锁内闭环执行依赖与版本校验。
- **F-IND-02 & F-IND-04**：在 `TranslationScheduler.cs` 中引入 `IsSourceIdentityEqual` 抢占与退出守卫，记录内存前比对 live `SourceVersion`。
- **F-IND-06**：在 `TranslationScheduler.cs` 中当 `!EnableContextAwareTranslation` 时恢复 `SelectLegacyContext`。
- **F-IND-07**：在 `TranslationScheduler.Schedule` 的 Final 统一入口统计 `recentFinalsCount`，滑动窗口平稳推进。
- 再次执行 `AntiDbt.IndependentAcceptance`：**12/12 全部通过，0 失败！**

### 2026-10-25 18:37 - 全量回归测试与基准验证
- 运行全仓 9 套测试工程：
  - `AntiDbt.Core.Tests`: 173/173 PASS
  - `AntiDbt.Quality.Tests`: 38/38 PASS
  - `AntiDbt.Providers.Tests`: 50/50 PASS
  - `AntiDbt.Windows.Tests`: 23/23 PASS
  - `AntiDbt.Providers.Multi.Tests`: 86/86 PASS
  - `AntiDbt.Language.Tests`: 78/78 PASS
  - `AntiDbt.Domestic.Tests`: 74/74 PASS
  - `AntiDbt.CloudSpeech.Tests`: 36/36 PASS
  - `AntiDbt.IndependentAcceptance`: 12/12 PASS
  - **总计：570/570 全量绿灯！**
- 执行合成语料库质量评估：确定性摘要 `af4fb60e0847d7c7a22be344178efc0a84f245276cf0df96a487d358c70774cd`，与 T6 完全一致。
- 执行性能基准压测 `--bench`：环形队列 10,000 次耗时 3.23ms（0.32μs/op），16 组 PCM 哈希向量 bit-level 匹配。

### 2026-10-25 18:41 - 终期报告与交付
- 完成 `FIX-REPORT.md`。
- 完成 `CONCURRENCY-REVIEW.md`。
- 完成 `REGRESSION-RESULTS.md`。
- 完成 `FINAL-ACCEPTANCE.md`。
- 本地代码与文档准备就绪。
