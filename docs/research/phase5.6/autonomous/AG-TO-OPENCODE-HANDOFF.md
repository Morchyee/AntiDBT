# antiDBT Phase 5.6 跨 Agent 研发交接文档 (AG-TO-OPENCODE)

**交付时间**：2026-10-25T17:20:00Z  
**交付来源**：Antigravity (AG) 首席系统架构师 / 质量负责人  
**接力目标**：OpenCode 研发 Agent  
**工作目录**：`E:\AntiDBT-AG`  
**基线分支**：`experiment/phase5.6-core-upgrade`  
**基线 HEAD**：`155cf38` (feat(phase5.6): T1 baseline - quality evaluation harness, tests, and handoff documentation)

---

## 一、当前分支与 HEAD 状态

1. **Git 分支**：`experiment/phase5.6-core-upgrade`
   - 从 `dev` 分支 (`b8686fd`) 独立切出，完全隔离于主线。
   - 最新持久化提交：`155cf38`（T1 质量评测基线交付提交，包含 41 个文件）。
2. **工作区状态**：
   - 严格保护原 Codex 工作区 `E:\AntiDBT`，从未被任何操作读取、修改或重置。
   - 所有工作严格位于当前工作区 `E:\AntiDBT-AG`。
   - 已经按照用户安全暂停指令停止启动新的实验。

---

## 二、Phase 5.6 各阶段 (T1～T5) 实际完成进度

| 阶段 | 目标与范围 | 实际完成状态 | 验证结果 |
| :--- | :--- | :--- | :--- |
| **T1** | 真实音频、分句和翻译质量评测基线 | **100% 完成** (已落盘提交) | 38/38 质量测试通过，125/125 核心测试通过，6 份 Markdown 报告交付 |
| **T2** | 统一翻译请求生命周期与并发安全 | **核心代码已完成** (已验证回归) | 13 项目全编译通过，125/125 核心回归测试通过，待补充专用单元测试 |
| **T3** | 有界上下文选择与术语一致性 | **0% 待启动** | 已完成系统架构方案设计 (见 `MASTER-PLAN.md`) |
| **T4** | 智能语义分句器升级 | **0% 待启动** | 已完成分句缺陷场景定位 (见 `MASTER-PLAN.md`) |
| **T5** | 有界会话记忆与受控翻译回修 | **0% 待启动** | 已完成回修边界与内存抑制设计 (见 `MASTER-PLAN.md`) |

---

## 三、已实施的核心架构修改

本轮交接中，AG 已经完成了 T2 阶段最核心的并发安全与生命周期统一重构：

### 1. `src/AntiDbt.Core/SubtitleStore.cs`
- **`SourceVersion` 资格校验**：
  - 新增重载：
    - `ApplyTranslation(long session, string segmentId, int revision, long sourceVersion, string text)`
    - `ApplyTranslationError(long session, string segmentId, int revision, long sourceVersion, string message)`
  - 在原子更新核心 `UpdateTranslation` 中增加了版本匹配校验：
    ```csharp
    if (sourceVersion > 0 && old.SourceVersion != sourceVersion)
    {
        CaptionDiagnostics.Record("translation", "reject-source-version-mismatch", session, segmentId, revision,
            detail: $"expectedVersion={sourceVersion};actualVersion={old.SourceVersion}");
        return false;
    }
    ```
  - **核心效果**：当 ASR 流式识别在翻译在途期间对文本进行了纠正或追加（导致 `SourceVersion` 递增），迟到的旧翻译响应将被存储层主动判定为过期并拒绝写入，彻底消除“旧翻译覆盖新原文”的经典竞态 Bug。
  - **兼容性**：保留原签名（默认 `sourceVersion = 0`），保持对旧模块的完全向后兼容。

### 2. `src/AntiDbt.Core/TranslationScheduler.cs`
- **统一生命周期任务抽象与状态追踪**：
  - 引入统一任务类型枚举：
    ```csharp
    private enum JobKind { Regular, ContextualRevision, DisplayGroupRevision }
    ```
  - 扩展 `Job` 状态模型，承载 `TargetSourceVersion`, `LookaheadSegmentId`, `LookaheadSourceVersion`, `DisplayGroupTicket`, `Context`, `LookaheadText` 等元数据。
  - 将在途任务字典扩展为三元组键：`Dictionary<(long SessionId, string SegmentId, JobKind Kind), Job> jobs`，将原本游离于调度系统之外的 Contextual Revision 和 Display Group 任务纳入受管生命周期中。
- **物理并发槽位严格记账与硬上限防范**：
  - 新增 `ExecuteTranslateWithAccountingAsync` 方法，利用 `Interlocked.Increment(ref outstandingRequests)` 进行全局网络调用记账。
  - 无论正常返回、超时、取消或抛出异常，均通过 `ContinueWith` 原子延续安全递减计数器，物理并发被严格限制在 16 以内，杜绝请求泄露或击垮第三方 API。
- **消除游离 `Task.Run`**：
  - 原 `TryTriggerContextualRevision` 产生的非受控 `Task.Run` 全部被纳入由 `jobs` 字典跟踪的管理通道中，受到同样的并发槽位、超时与取消信号约束。
  - 增加了 `_retranslated` 与 `_translatedWithLookahead` 缓存上限防护（超 500 项自动重置），避免长时间持续运行导致内存溢出。
- **槽位调度优先级**：
  - 重构 `ReleaseSlot()`：优先出队满足用户当前可见的最终翻译（`JobKind.Regular && IsFinal`），其次为普通 Interim，背景回修任务降为最低优先级。
- **彻底的取消语义**：
  - `CancelSegment(session, id)` 同时清理并取消该分段关联的全部三种类型的任务。
  - `CancelPending()` 与 `DisposeAsync()` 具备完整的在途任务取消与缓存清空。

---

## 四、尚未完成的任务清单

接力 Agent（OpenCode）进入后，可直接从以下任务展开：

1. **T2 阶段收尾**：
   - 为 `SubtitleStore` 和 `TranslationScheduler` 编写专门的单元测试（建议放在 `tests/AntiDbt.Core.Tests`）：
     - 验证迟到的 `SourceVersion` 翻译被精确拒绝，且 diagnostics 包含 `reject-source-version-mismatch`。
     - 验证在突发并发情况下，`outstandingRequests` 物理调用计数不超过 16。
     - 验证 `CancelSegment` 能立刻终止正在等待槽位的 Contextual Revision。
2. **T3 阶段：有界上下文选择与术语一致性**：
   - 实现 `BoundedContextSelector`：从历史分段中选择最多 2 句高质量 Final 译文，注入 `TranslateRequest.Context`。
   - 实现 Glossary 术语表匹配机制（大小写不敏感匹配、保护专有名词一致性）。
3. **T4 阶段：智能语义分句器升级**：
   - 解决 `unfinished-short-pause` 基线测试所揭示的缺陷：当尾部为连词（`because`, `and` 等）、介词（`with`, `for` 等）或助动词时，即使静音达到 500ms 也不应提前分句，须等待下一个词或超时兜底（1200ms）。
4. **T5 阶段：有界会话记忆与受控翻译回修**：
   - 建立单次有限回修策略，避免回修产生级联死循环。

---

## 五、当前构建与自动化测试验证结果

所有代码在交接时刻均已通过完整编译与测试套件验证：

| 验证项 | 执行命令 | 结果 | 耗时/备注 |
| :--- | :--- | :--- | :--- |
| **整个解决方案构建** | `dotnet build AntiDbt.sln` | **0 警告，0 错误** | 13 个项目全部编译成功 |
| **核心单元与回归测试** | `dotnet run --project tests/AntiDbt.Core.Tests/AntiDbt.Core.Tests.csproj` | **125/125 PASSED** | 0 failures |
| **质量评测基线测试** | `dotnet run --project tests/AntiDbt.Quality.Tests/AntiDbt.Quality.Tests.csproj` | **38/38 PASSED** | 0 failures |
| **确定性基准重放校验** | `dotnet run --project tests/AntiDbt.Quality/AntiDbt.Quality.csproj -- blind` | **af4fb60e0847...** | 签名稳定且幂等 |

---

## 六、已知问题与技术备忘

1. **换行符问题**：
   - 本工作区位于 Windows 操作系统下，Git 配置可能会报告 `LF will be replaced by CRLF`。请使用支持跨平台的字符替换或 PowerShell 操作，不要强制批量改动全项目换行符。
2. **测试运行方式**：
   - 本项目未集成 xUnit / NUnit 测试发现器，所有测试套件均为独立的 .NET 10 Console 应用程序，通过 `dotnet run --project <路径>` 运行，退出码 0 即为全量通过。
3. **原 Codex 遗留问题已修复清单**：
   - `mcp_config.json` 遗留的旧版键 `serverUrl` 已经在接管初期修复为标准 `url`。
   - Contextual Revision 曾导致的无界线程池任务派发与并发击穿已在 T2 中被消除。

---

## 七、所有未提交/已修改文件概况

当前 Git 工作区涉及的文件清单如下：

### 1. 已修改的源码文件 (Changes not staged)
- `src/AntiDbt.Core/SubtitleStore.cs`：增加 `SourceVersion` 资格校验重载与拒绝逻辑。
- `src/AntiDbt.Core/TranslationScheduler.cs`：统一任务生命周期模型、收编游离 Task、物理并发限流与槽位优先级。

### 2. 新增的自主研发规划与交接文档 (Untracked)
- `docs/research/phase5.6/autonomous/MASTER-PLAN.md`：Phase 5.6 T2～T5 整体架构演进设计书。
- `docs/research/phase5.6/autonomous/WORKLOG.md`：持续更新的工作日志（记录里程碑 0、1、2）。
- `docs/research/phase5.6/autonomous/AG-TO-OPENCODE-HANDOFF.md`：本交接文档。

---

## 八、需要特别保护的代码与安全约束（红线）

接力 Agent **必须无条件遵守** 以下安全限制：

1. **绝对禁止访问 `E:\AntiDBT`**：
   - 只能在当前工作区 `E:\AntiDBT-AG` 开展工作。
   - 严禁对原 Codex 工作区进行读取、修改、重置或清理。
2. **绝对禁止破坏性 Git 操作**：
   - 严禁执行 `git reset --hard`、`git clean -fd` 或丢弃未提交的代码与文档。
3. **禁止推送或污染主线**：
   - 严禁执行 `git push`。
   - 严禁合并到 `dev` 或 `main` 分支。
4. **禁止未经授权调用付费 API**：
   - 严禁在测试中调用真实的外部商业 ASR / 翻译接口（如百度、DeepL、OpenAI 等收费 API），必须使用 Synthetic / Mock Provider 或本地 Sherpa-ONNX。
5. **保护 T1 基线资产**：
   - `tests/AntiDbt.Quality` 与 `tests/AntiDbt.Quality.Tests` 是质量守门员，后续升级不能修改破坏评测逻辑。

---

## 九、新 Agent (OpenCode) 恢复工作的具体步骤

新 Agent 无需阅读历史聊天记录，按照以下标准步骤即可立即投入工作：

### 步骤 1：确认环境与工作区
```powershell
cd E:\AntiDBT-AG
git status
git branch --show-current
# 确认当前处于 experiment/phase5.6-core-upgrade 分支
```

### 步骤 2：验证现有构建与基线测试通过
```powershell
dotnet build AntiDbt.sln
dotnet run --project tests/AntiDbt.Core.Tests/AntiDbt.Core.Tests.csproj
dotnet run --project tests/AntiDbt.Quality.Tests/AntiDbt.Quality.Tests.csproj
# 预期：全部通过，0 警告，0 错误
```

### 步骤 3：阅读顶层设计与工作日志
- 详细阅读：`docs/research/phase5.6/autonomous/MASTER-PLAN.md`
- 详细阅读：`docs/research/phase5.6/autonomous/WORKLOG.md`

### 步骤 4：创建本地检查点提交（建议）
如果 OpenCode 认为当前状态合适，可执行本地基线提交：
```powershell
git add src/AntiDbt.Core/SubtitleStore.cs src/AntiDbt.Core/TranslationScheduler.cs docs/research/phase5.6/autonomous/
git commit -m "feat(phase5.6): T2 core - unified translation lifecycle and concurrency safety"
```

### 步骤 5：继续实施 T2 测试补充或推进 T3/T4/T5
- 优先建议在 `tests/AntiDbt.Core.Tests` 增加测试用例覆盖 `SourceVersion` 晚到丢弃。
- 随后按照 `MASTER-PLAN.md` 中的步骤启动 T3 / T4 / T5 研发。
