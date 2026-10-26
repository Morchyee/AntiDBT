# antiDBT Phase 5.6: 独立审查接管现场记录 (HANDOFF)

**执行定位**：antiDBT Windows 技术负责人、并发安全审计员、性能工程师与独立代码审查员  
**主工作目录**：`E:\AntiDBT-OC`（严格遵守隔离原则，绝不触碰 `E:\AntiDBT` 与 `E:\AntiDBT-AG`）  
**基线检出点**：`76ebbee` (`feat(phase5.6): T6 windows deep evaluation, optimizations, and independent acceptance`)  
**接管分支**：`experiment/phase5.6-independent-fixes`  
**接管时间**：2026-10-25 18:15 UTC-7  

---

## 1. 现场保护与工作区状态检查

1. **Git 分支与检出**：
   - 原工作区在分支 `experiment/phase5.6-full-audit`，HEAD 为 `76ebbee`。
   - 工作树完全干净，无未跟踪冲突或脏工作区。
   - 创建并检出独立修复分支：`experiment/phase5.6-independent-fixes`。
2. **并发写入防护**：
   - 确认当前系统无其他 Agent 处于并发写入状态。
   - 严禁执行 `git reset --hard`、`git clean -fd` 或丢弃未提交测试。

---

## 2. Codex 独立审查发现定位

经溯源分析 Codex 独立审查会话记录（`rollout-2026-10-25T17-42-38-01a175a5-f821-7910-af71-adabe54d5a2a_01a175a8-cb05-7e41-8322-beaf1368d43e.jsonl`），Codex 在构造的独立验收工程 `AntiDbt.IndependentAcceptance` 中执行了 11 项深度边界与并发测试，发现了 **7 项失败**；随后在准备追加第 8 项测试 `revision-quota-counts-all-finals` 时因配额耗尽中断，工具端对 `Program.cs` 的补丁被拒绝（declined）。

### 7 项已复现的失败用例清单

| 序号 | 测试用例名称 | 核心问题域 | 原始断言失败信息 | 严重度 |
| :---: | :--- | :--- | :--- | :---: |
| 1 | `pcm-large-output-rejected-before-writing` | 采样率/长度溢出 | `Output size wrapped and write failed late: ArgumentOutOfRangeException` | P1 |
| 2 | `scheduler-clear-recreate-same-revision-source-version` | 同ID/Revision重建漏译 | `replacement never translated: calls=1, translation=''` | P0 |
| 3 | `memory-hard-character-budget-single-oversized-pair` | SessionMemory超预算 | `2000 characters retained under a 100-character hard budget` | P1 |
| 4 | `memory-source-update-during-translation-notification` | SessionMemory旧版本回写 | `old source resurrected in memory after invalidation` | P1 |
| 5 | `context-snapshot-is-actually-immutable` | 上下文快照可变泄露 | `IReadOnlyList exposes mutable array while fingerprint stays unchanged` | P1 |
| 6 | `context-off-restores-legacy-unbounded-input` | 关闭新功能未恢复v0.5.5输入 | `all feature switches off still changes previous context (5/1306 chars)` | P1 |
| 7 | `wpf-control-template-rebuild-invalidates-cache` | ScrollViewer模板重建缓存失效 | `cached ScrollViewer points to detached old template` | P2 |

### 中断未保存的第 8 项测试
- `revision-quota-counts-all-finals`：验证上下文回修额度在 12 条常规 Final 之后应当更新（配额滑动窗口计数判定）。

### 附加重点并发审查项
- `TranslationScheduler` 的上下文回修资格检查 (`ValidateRevisionEligibility`) 与 `SubtitleStore` 译文提交 (`ApplyTranslation`) 之间是否存在 TOCTOU（Time-of-Check to Time-of-Use）竞态。

---

## 3. 现场接管行动方针

1. **原样移植与复现**：将 Codex 的 `AntiDbt.IndependentAcceptance` 原样移植至 `E:\AntiDBT-OC\tests\AntiDbt.IndependentAcceptance`，并纳入 `AntiDbt.sln`。
2. **确保 100% 稳定复现**：脱机运行并记录真实失败输出，不削弱任何断言。
3. **系统化根因修复**：逐项修复根本原因，保证各功能开关与 v0.5.5 历史兼容契约。
4. **全量回归验收**：主方案构建、原有 558 项测试、新增 12 项独立验收测试及专项并发压力测试全部通过。
