# Phase 5.6 自主研发持续工作记录 (WORKLOG)

**工作目录**：`E:\AntiDBT-AG`  
**研发分支**：`experiment/phase5.6-core-upgrade`  
**基线提交**：`155cf38` (feat(phase5.6): T1 baseline - quality evaluation harness, tests, and handoff documentation)  
**当前状态**：安全暂停（准备跨 Agent 接力至 OpenCode）

---

## 里程碑 0：环境隔离、分支建立与总体规划 (2026-10-25T17:08:00Z)

- **当前分支**：`experiment/phase5.6-core-upgrade`
- **最新安全提交**：`155cf38`
- **已完成任务**：
  1. 确认 Git 工作树与 T1 成果完好无损，严格保护原 Codex 工作区 `E:\AntiDBT` 未被触碰。
  2. 从 `dev` 切出独立实验分支 `experiment/phase5.6-core-upgrade`。
  3. 配置本地 Git 用户信息并创建 T1 基线保护提交（41 文件，无任何私有凭据或密钥）。
  4. 创建 `docs/research/phase5.6/autonomous/` 目录，编写并交付总体研发计划 `MASTER-PLAN.md`。
- **当前代码修改范围**：
  - 新建 `docs/research/phase5.6/autonomous/MASTER-PLAN.md`
  - 新建 `docs/research/phase5.6/autonomous/WORKLOG.md`
- **实际测试结果**：
  - `git status`：工作树干净。
  - 主解决方案 13 个项目构建状态正常。
- **尚未解决的问题**：
  - T2 翻译请求生命周期双轨制尚未统一。
  - T3 缺乏有界上下文选择器与术语表机制。
  - T4 500ms 静音可能引起未完短语早切。
  - T5 缺乏受控单次回修机制与会话记忆。
- **下一步明确操作**：
  - 启动 T2 研发：统一 `TranslationScheduler` 的请求生命周期、`Attempt` 票据与 `SourceVersion` 资格校验，防范并发竞态与过期覆写。

---

## 里程碑 1：T2 核心实现与全量回归验证 (2026-10-25T17:17:00Z)

- **当前分支**：`experiment/phase5.6-core-upgrade`
- **已完成且验证的任务**：
  1. `SubtitleStore.ApplyTranslation` 与 `ApplyTranslationError` 增加 `SourceVersion` 资格校验重载：当 `sourceVersion > 0` 且与存储中的 `old.SourceVersion` 不一致时，主动拒绝过期结果写入，并记录诊断日志 `reject-source-version-mismatch`。向后兼容 `sourceVersion = 0`。
  2. `TranslationScheduler` 统一翻译任务生命周期抽象：
     - 定义统一枚举 `JobKind` (`Regular`, `ContextualRevision`, `DisplayGroupRevision`)。
     - 统一任务状态模型 `Job`（包含 `TargetSourceVersion`, `LookaheadSegmentId`, `LookaheadSourceVersion`, `DisplayGroupTicket`, `Context`, `LookaheadText`）。
     - 统一管理所有在途任务：`jobs` 字典键扩展为 `(long SessionId, string SegmentId, JobKind Kind)`，彻底消灭孤儿任务。
  3. 彻底重构普通翻译与回修翻译的双轨机制：
     - 原 `TryTriggerContextualRevision` 产生的游离 `Task.Run` 被收编入受管理的跟踪管道中，受统一 `Job` 状态、并发槽位控制与取消信号管理。
     - 增加回修历史记录上限保护（500 项上限自动重置），杜绝长时间运行下的内存泄漏。
  4. 严格限制物理翻译并发槽位与请求记账：
     - 引入 `ExecuteTranslateWithAccountingAsync` 机制，将普通请求与回修请求纳入统一的并发计数保护（上限 16），无论成功、超时或异常均通过 `Interlocked` 计数与原子延续确保槽位 100% 释放。
  5. 优化槽位调度优先级：
     - 当槽位释放时，优先唤醒用户急迫的普通 Final 翻译任务（`JobKind.Regular && IsFinal`），其次为普通 Interim 翻译，背景回修任务具有最低优先级。
  6. 强化取消语义与会话清理：
     - `CancelSegment` 一次性取消该分段下的所有任务类别（Regular, ContextualRevision, DisplayGroupRevision）。
     - `CancelPending` 与 `DisposeAsync` 取消所有在途任务并清空回修追踪缓存。
- **实际测试结果**：
  - `AntiDbt.sln` 13 个项目全部编译成功（0 警告，0 错误）。
  - `AntiDbt.Core.Tests` 125/125 单元与回归测试全部通过（0 失败）。
  - `AntiDbt.Quality.Tests` 38/38 评测与质量基线测试全部通过（0 失败）。
- **尚未解决的问题**：
  - T2 针对多版本并发抢占与极限并发超时的独立集成测试尚未编写（目前已通过原有 125 个核心测试验证兼容性）。
  - T3 有界上下文选择器与术语表机制尚未开始。
  - T4 智能语义分句器尚未开始。
  - T5 有界会话记忆与受控回修尚未开始。
- **下一步明确操作**：
  - 执行安全暂停，生成 `AG-TO-OPENCODE-HANDOFF.md` 交接文档，将工作交接给 OpenCode 继续。

---

## 里程碑 2：安全暂停与跨 Agent 交接准备 (2026-10-25T17:18:00Z)

- **当前分支**：`experiment/phase5.6-core-upgrade`
- **操作内容**：
  1. 按照安全暂停指令，停止启动任何新的开发任务或实验。
  2. 保护 `E:\AntiDBT` 未作任何改动。
  3. 创建详细跨 Agent 接力文档 `docs/research/phase5.6/autonomous/AG-TO-OPENCODE-HANDOFF.md`。
  4. 验证当前工作区构建及测试状态稳定。
