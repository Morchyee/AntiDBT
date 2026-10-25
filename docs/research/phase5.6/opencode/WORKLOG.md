# antiDBT Phase 5.6 OpenCode 工作日志

**工作区**：`E:\AntiDBT-OC`  
**分支**：`experiment/opencode-phase5.6`  
**最后更新**：2026-10-25

> 本文件用于跨会话恢复。任何中断后，先读本文件末尾的“下一步”，再读对应阶段的验收报告。

---

## 1. 当前状态

| 阶段 | 状态 | 报告 |
|---|---|---|
| T1 | 已完成（继承基线） | `docs/research/phase5.6/T1-*.md` |
| T2 | 已完成，待 checkpoint 提交 | `docs/research/phase5.6/opencode/T2-ACCEPTANCE.md` |
| T3 | 进行中 | 待生成 |
| T4 | 未开始 | — |
| T5 | 未开始 | — |

### 基线

- 分支：`experiment/opencode-phase5.6`
- T2 起始提交：`e12809d`
- 工作区：干净（T2 修改提交前）
- 既有测试：Core 125、Quality 38 全通过

---

## 2. T2 记录（2026-10-25）

### 完成

- 新增 `T2ConcurrencyTests.cs`，14 个确定性并发用例全部通过。
- 修复真实竞态：较早的普通翻译可能覆盖已提交的 ContextualRevision。
- 新增 `TranslationPriority`；低优先级提交被拒绝并记录 `reject-lower-priority-translation`。
- `ApplyTranslationError` 增加 SourceVersion 限定重载，过期错误不能污染新源文。
- 物理请求计数改为进程级 `TranslationRequestGate`（上限 16）。
- `DisposeAsync` 并发调用共享同一完成 Task；`FlushAsync` 裁剪已完成任务。
- Provider 返回 `null` Task 时 fail-closed。

### 验证

- Core：139/139 通过，额外重复 3 轮均通过。
- Quality：38/38 通过。
- 全解决方案 build：0 warning / 0 error。
- Providers / Multi / CloudSpeech / Language / Domestic / Windows / Diagnostics：通过。

### 未决

- WPF 高频回修的视觉表现：**Manual Verification Required**。
- DisplayGroup 仍为两成员设计。

---

## 3. T3 记录（进行中）

### 计划

1. 在 Core 增加 `GlossaryEntry`、`UserGlossary` / `TerminologyService`：
   - 精确词边界、默认大小写不敏感、可配置大小写敏感。
   - 术语指纹确定性。
2. 增加有界上下文选择器：
   - 默认预算 1200 字符。
   - 优先保留最近相邻 Final 句与包含术语的 Final 句。
   - 保持时间顺序输出。
3. 在 `TranslationConfiguration` 增加术语表与上下文字符预算配置。
4. `TranslationRequest` 携带命中的术语，`HttpTranslationProvider` 将术语结构化注入 System Prompt。
5. 新增 `ContextFingerprint` 与版本化缓存键，术语或上下文变化必须导致缓存失效。
6. 添加 Core 测试与 Provider 提示测试，运行全量回归。

### 下一步

- 实现 T3 代码与测试（见上）。
- 完成后写 `T3-ACCEPTANCE.md`，更新本日志，创建本地 checkpoint。
- 然后进入 T4（`PhraseBoundaryEvaluator` 与 `StreamingSentenceManager`）。

---

## 4. 恢复命令

```powershell
cd E:\AntiDBT-OC
git status --short
git log --oneline -5
dotnet build AntiDbt.sln
dotnet run --project tests/AntiDbt.Core.Tests/AntiDbt.Core.Tests.csproj
dotnet run --project tests/AntiDbt.Quality.Tests/AntiDbt.Quality.Tests.csproj
```

约束：不访问 `E:\AntiDBT` / `E:\AntiDBT-AG`；不 push / merge；不调用付费 API；GUI 相关检查标记 `Manual Verification Required`。
