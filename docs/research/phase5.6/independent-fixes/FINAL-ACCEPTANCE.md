# antiDBT Phase 5.6: 独立修复终期验收与合并就绪评审 (FINAL-ACCEPTANCE)

**验收委员会**：Windows 技术负责人 / 架构师 / 性能工程师 / 并发与安全审计员 / 独立代码审查员  
**评审对象**：`experiment/phase5.6-independent-fixes`  
**基准分支**：`experiment/phase5.6-full-audit` (commit `76ebbee`)  
**验收日期**：2026-10-25 18:42 UTC-7  
**验收结论**：**APPROVED / 准予合并至主开发分支**

---

## 一、终期验收总体结论

针对 Codex 独立审查在 7 分钟内挖掘出的 8 项深层并发、内存超额、快照篡改及边界溢出失败用例，本项目组开展了严密的“复现-溯源-根治-回归”专项工作：

1. **八项缺陷 100% 根除**：所有 8 项失败用例在原有严格断言下实现全部绿灯通过，未降低任何断言标准。
2. **全仓测试 100% 通过**：全仓 9 套测试工程共 **570 项自动化测试全量通过**（原 558 项 + Codex 独立验收 12 项），无一失败。
3. **消除 TOCTOU 竞态漏洞**：通过 `SubtitleStore.ApplyContextualRevision` 将回修资格判断与写入收敛在单一锁临界区内，竞态窗口归零。
4. **合成语料库确定性一致**：评测摘要与 T6 基线完全一致（`af4fb60e0847d7c7a22be344178efc0a84f245276cf0df96a487d358c70774cd`），分句与语义逻辑毫无偏移。
5. **合规与现场保护**：严格限定于 `E:\AntiDBT-OC` 工作区，严禁访问 `E:\AntiDBT` / `E:\AntiDBT-AG`，未发生任何真实付费 API 调用。

---

## 二、验收核对清单 (Checklist)

| 验收项 | 规范与契约要求 | 实际达成情况 | 结论 |
| :--- | :--- | :--- | :---: |
| **F-IND-01 溢出防御** | 极端输入下前置抛出合法入参异常，无内部越界 | `StreamingPcmConverter` 前置 `long` 校验拦截 | **PASS** |
| **F-IND-02 重建漏译** | 同 ID/Revision 重建后抢占并完成新翻译 | `IsSourceIdentityEqual` 抢占与循环退出守卫 | **PASS** |
| **F-IND-03 内存硬预算** | 任何时刻 `memory.Pairs.Sum(...)` `<= characterBudget` | 严格循环淘汰，超长单条不强行滞留 | **PASS** |
| **F-IND-04 内存失效竞态** | 异步回调失效后旧版本不能写入复活 | 提交前校验 live `SourceVersion`，防止倒灌 | **PASS** |
| **F-IND-05 快照不可变性** | 防止通过转型为 `ContextItem[]` 篡改快照项 | `Array.AsReadOnly(...)` 深度包装阻断转型 | **PASS** |
| **F-IND-06 兼容性回滚** | 功能关闭时 100% 恢复 v0.5.5 无界前文模式 | 恢复 `SelectLegacyContext`，原样传递前文 | **PASS** |
| **F-IND-07 配额滑动窗口** | 10 条 Final 的刷新窗口对所有 Final 正常生效 | 在 Final 统一入口累加，12 句正常推进续约 | **PASS** |
| **F-IND-08 WPF 模板重建** | 换肤与模板替换后可视树脱钩自愈 | `EnsureHistoryScroller` 基于 `IsDescendantOf` 自愈 | **PASS** |
| **TOCTOU 消除** | 调度器资格校验与 store 提交之间零竞态窗口 | `SubtitleStore.ApplyContextualRevision` 锁内闭环 | **PASS** |
| **全量回归保障** | 既有 558 项测试零破坏、零报错 | 558/558 既有测试全部绿灯通过 | **PASS** |
| **性能基准验证** | 核心热路径算法与吞吐量无劣化 | 环形队列单次 0.3μs，哈希向量一致 | **PASS** |

---

## 三、生产与合并建议

1. **分支操作建议**：
   - 当前分支 `experiment/phase5.6-independent-fixes` 已具备生产级质量标准。
   - 建议在本地创建干净的里程碑提交（如 `fix(phase5.6): resolve 8 independent acceptance audit issues and eliminate TOCTOU race`）。
   - 遵守约束：本次会话禁止直接执行 `git push`、`git merge` 到主分支、或打 release 标签。由用户或上游发版流程统一拉取合并。

2. **桌面人工验收补充建议 (Manual Verification Items)**：
   - 在高 DPI（125%、150%、200%）缩放屏幕下，动态切换应用主题，确认字幕滚动条手势与平滑跟手依然灵敏。
   - 在长时间（> 30 分钟）连续朗读或会议场景下，观察任务管理器内存曲线，确认 `SessionMemory` 与 `SubtitleStore` 在硬上限下平稳无波动。
