# antiDBT Phase 5.6: 独立审查发现问题的专项修复报告 (FIX-REPORT)

**责任角色**：Windows 技术负责人 / 性能工程师 / 并发与安全审计员 / 独立代码审查员  
**修复分支**：`experiment/phase5.6-independent-fixes` (基于 `experiment/phase5.6-full-audit` @ `76ebbee`)  
**测试工程**：`tests/AntiDbt.IndependentAcceptance` + 全仓 8 套既有测试工程  
**完成时间**：2026-10-25 18:40 UTC-7  

---

## 一、审查与修复背景

在 antiDBT Phase 5.6 T1～T6 研发完成后，原有 558 项自动化测试全部通过。随后 Codex 开展了高强度、对抗性的独立审查，在 7 分钟内编写了极限时序、破坏性篡改、超额输入与模板动态重构等专项测试，发现了 7 项失败，并在编写第 8 项测试时中断。

本阶段作为接力技术负责人，首先在不修改生产代码的前提下，完全复现了全部 8 项失败；随后逐项追查根因，在保持现有全部并发契约与业务不变性的前提下，实施了最小、精确、零回退的修复，使独立验收套件的 12 项高难测试全部 100% 通过（12/12 通过，0 失败），同时保证既有 558 项测试毫无回归（全仓 570/570 绿灯）。

---

## 二、八项缺陷根因与修复详述

### 1. F-IND-01：极端采样率下 PCM 输出长度溢出
- **缺陷表现**：`StreamingPcmConverter.Convert` 在极低采样率（如 1 Hz）且单次输入较大（536 KB）时，计算预计样本数的乘法溢出 32 位有符号整数上限，未经检查狭化截断，导致内部循环向超出分配长度的数组越界写入，延迟抛出未受控的内部 `ArgumentOutOfRangeException`，而非入参校验异常。
- **定位**：`src/AntiDbt.Windows/AudioSources.cs:31`
- **根因分析**：
  ```csharp
  // 原代码：
  int maxSamples = (int)(((long)(complete / format.BlockAlign) * 16000L + phase) / format.SampleRate) + 4;
  byte[] output = new byte[maxSamples * 2];
  ```
  当 `complete = 536872`、`SampleRate = 1` 时，分子达到 4,294,976,000，强制转换为 `(int)` 产生溢出回绕（变为 8,704），紧接着后续循环写入时在 `outPos` 处发生越界。
- **修复方案**：
  在分配输出缓冲区之前执行严格的 `long` 范围与数组上限前置校验：
  ```csharp
  long totalPhaseUnits = (long)(complete / format.BlockAlign) * 16000L + phase;
  long estimatedSamples = (totalPhaseUnits / format.SampleRate) + 4;
  if (estimatedSamples < 0 || estimatedSamples > 16_000_000 || estimatedSamples * 2 > Array.MaxLength)
  {
      throw new ArgumentOutOfRangeException(nameof(input), "Output PCM size exceeds allowable bounds");
  }
  int maxSamples = (int)estimatedSamples;
  byte[] output = new byte[maxSamples * 2];
  ```
- **验证结果**：测试 `pcm-large-output-rejected-before-writing` 成功捕获参数名为 `input` 的 `ArgumentOutOfRangeException`，前置拦截无越界。

---

### 2. F-IND-02：同 ID / 同 Revision 重建后漏译
- **缺陷表现**：调度器执行过程中，若字幕库被清空重建，随后到达同 ID、同 Revision 但 `SourceText` 不同的新段落（`SourceVersion` 递增），调度器既未抢占正在进行的旧请求，又在旧请求完成时直接退出循环并移除活跃任务，导致新文本永远没有被发起翻译。
- **定位**：`src/AntiDbt.Core/TranslationScheduler.cs:660` 与 `955`
- **根因分析**：
  1. `Schedule` 中抢占条件仅检查了 `segment.Revision != current.Latest.Revision`，未比较源文本或源版本是否发生改变。
  2. `ProcessAsync` 在完成一次翻译并应用到 store 后，检查退出条件仅为：
     `job.Latest.Revision == segment.Revision && job.Latest.IsFinal == segment.IsFinal`
     由于 `job.Latest.Revision` 与旧 `segment.Revision` 相同，调度器误以为任务已经彻底处理完毕，直接 `jobs.Remove(key)` 并 `return`，丢弃了滞留更新的 `job.Latest`。
- **修复方案**：
  1. 在 `Schedule` 中引入完整的源身份比较，只要当前到达段落与调度器最新持有段落不一致，即刻抢占：
     ```csharp
     bool preempt = segment.IsFinal && (!current.Latest.IsFinal || !IsSourceIdentityEqual(segment, current.Latest));
     current.Latest = segment;
     if (preempt) current.Attempt?.Cancel();
     ```
  2. 在 `ProcessAsync` 的循环退出守卫处，使用既有的 `IsSourceIdentityEqual(job.Latest, segment)` 校验：只有当本次完成翻译的段落与 `job.Latest` 的所有关键属性（SessionId、SegmentId、Revision、SourceVersion、SourceText、IsFinal）完全吻合时，才代表任务完成并移除；否则继续下一轮循环翻译最新文本。
- **验证结果**：测试 `scheduler-clear-recreate-same-revision-source-version` 顺利通过，重建段落成功执行第二轮调用并写入 `"NEW"` 译文。

---

### 3. F-IND-03：SessionMemory 超过硬字符预算
- **缺陷表现**：当 `characterBudget` 设为 100 时，存入一条单条长度为 2000 字符的句对，内存仍然全量保存，`memory.Pairs.Sum(...)` 高达 2000，硬预算护栏被穿透。
- **定位**：`src/AntiDbt.Core/SessionMemory.cs:142`
- **根因分析**：
  ```csharp
  // 原代码：
  while (_pairs.Count > 1 && totalChars > _characterBudget)
  {
      _pairs.RemoveAt(0);
      totalChars = TotalCharsLocked();
  }
  ```
  `_pairs.Count > 1` 的保护逻辑阻止了将最后仅剩的一条超大句对淘汰出内存，导致单条超长数据无视配置的硬预算限制。
- **修复方案**：
  将淘汰循环条件调整为严格保证预算 `while (_pairs.Count > 0 && totalChars > _characterBudget)`，并同步清除被淘汰段落关联的实体候选，确保任何时刻内存总字符数严格 `<= _characterBudget`：
  ```csharp
  int totalChars = TotalCharsLocked();
  while (_pairs.Count > 0 && totalChars > _characterBudget)
  {
      var removed = _pairs[0];
      _pairs.RemoveAt(0);
      if (!_pairs.Any(p => p.SegmentId == removed.SegmentId))
          _entities.RemoveAll(x => x.SourceSegmentId == removed.SegmentId);
      totalChars = TotalCharsLocked();
  }
  ```
- **验证结果**：测试 `memory-hard-character-budget-single-oversized-pair` 验证通过，2000 字符句对在 100 字符硬预算下不会超额滞留。

---

### 4. F-IND-04：SessionMemory 异步通知期间旧版本回写复活
- **缺陷表现**：当首个源文本翻译完成触发 `store.ApplyTranslation` 时，在外部订阅者接收到 `store.Changed` 事件并同步提交新源版本（使旧版本失效）后，调度器随后立即无条件将刚刚完成的旧文本写入 `SessionMemory`，使得已被失效的旧内容在内存中“复活”。
- **定位**：`src/AntiDbt.Core/TranslationScheduler.cs:875-880` 与 `507-511`
- **根因分析**：
  `store.ApplyTranslation` 会同步分发 `store.Changed` 回调。在回调中，外部调用了 `store.ApplySource` 和 `memory.InvalidateSegment`，删除了旧版本。然而回调返回后，调度器未检查当前存储中该段落的真实最新版本，直接以旧的局部变量 `segment.SourceVersion` 执行了 `memory.RecordBilingual`。
- **修复方案**：
  在调用 `memory.RecordBilingual` 之前，比对当前存储快照中该段落的最新源版本：
  ```csharp
  var liveSeg = store.Snapshot().FirstOrDefault(x => x.SessionId == segment.SessionId && x.SegmentId == segment.SegmentId);
  if (liveSeg is not null && liveSeg.SourceVersion == segment.SourceVersion)
  {
      memory.RecordBilingual(segment.SessionId, segment.SegmentId, segment.Revision, segment.SourceVersion,
          segment.SourceText, text, segment.Language + "->" + target,
          $"{settings.Provider}:{settings.Model}");
  }
  ```
  同理在 `ProcessRevisionAsync` 中也施加了相同的源版本有效性核对。
- **验证结果**：测试 `memory-source-update-during-translation-notification` 通过，内存中仅保留最新的 `SourceVersion = 2` 与 `"corrected."`，旧源绝无复活。

---

### 5. F-IND-05：ContextSnapshot 浅暴露可变数组破坏不可变性
- **缺陷表现**：`ContextSnapshot.Items` 和 `TranslationContextSelection.Items` 声明为 `IReadOnlyList<ContextItem>`，但底层直接引用的就是内部私有数组 `ContextItem[]`。外部调用者通过模式匹配 `if (snap.Items is ContextItem[] mutable)` 即可绕过只读接口就地修改元素，导致在指纹未变的情况下快照内容被异步篡改。
- **定位**：`src/AntiDbt.Core/TranslationContext.cs:16-38`
- **根因分析**：
  C# 数组 `T[]` 实现了 `IReadOnlyList<T>`，但向下转型为 `T[]` 依然合法且可变。
- **修复方案**：
  在 `ContextSnapshot` 和 `TranslationContextSelection` 的构造函数中，通过 `Array.AsReadOnly(...)` 进行防御性封装，返回真正的 `ReadOnlyCollection<T>`，彻底阻断向下转型为可变数组的可能性：
  ```csharp
  public ContextSnapshot(IReadOnlyList<ContextItem> items, string fingerprint, int characterCount, bool isTruncated = false)
  {
      Items = Array.AsReadOnly((items ?? Array.Empty<ContextItem>()).ToArray());
      Fingerprint = fingerprint;
      CharacterCount = characterCount;
      IsTruncated = isTruncated;
  }
  ```
- **验证结果**：测试 `context-snapshot-is-actually-immutable` 验证通过，篡改尝试无法改变快照项，指纹与内容始终强绑定。

---

### 6. F-IND-06：关闭新功能后未恢复 v0.5.5 无界前文输入
- **缺陷表现**：当 `EnableContextAwareTranslation = false`（全部上下文增强与回修关闭）时，调度器仍然调用了 T3 新增的 `TranslationContextSelector.Select`，对前序上下文强行套用了 1200 字符预算截断和单词边界对齐，导致一条长 1306 字符的合法历史 Final 被裁减至 5 字符，违背了“全部新功能关闭时 100% 恢复 v0.5.5 稳定行为”的可回滚承诺。
- **定位**：`src/AntiDbt.Core/TranslationScheduler.cs:792`
- **根因分析**：
  调度器在组织调度请求时，无条件使用了带有预算截断逻辑的选择器，未区分新老模式分支。
- **修复方案**：
  当 `!settings.EnableContextAwareTranslation` 时，显式恢复 v0.5.5 的无界前文挑选算法 `SelectLegacyContext`，保持不截断前文、不改变原文字符串的完整输入：
  ```csharp
  string[] context;
  TranslationContextSelection? contextSelection = null;
  if (settings.EnableContextAwareTranslation)
  {
      contextSelection = TranslationContextSelector.Select(dispatchSnapshot, segment,
          settings.ContextSentences, settings.ContextCharacterBudget, terminology.Glossary);
      context = contextSelection.Sentences.ToArray();
  }
  else
  {
      context = SelectLegacyContext(dispatchSnapshot, segment, settings.ContextSentences);
  }
  ```
- **验证结果**：测试 `context-off-restores-legacy-unbounded-input` 验证通过，1306 字符前文原样完整传递给底层 Provider。

---

### 7. F-IND-07：回修配额计数漏计正常 Final 句
- **缺陷表现**：配置“每 10 条 Final 最多允许 2 次回修”。当触发了前 2 次回修后，即使中间陆续到达了 12 条完整的正常 Final 句子，第 3 次回修请求依然被配额拦截器拒绝，滑动窗口无法随着正常对话推进而自然刷新。
- **定位**：`src/AntiDbt.Core/TranslationScheduler.cs:251-256`
- **根因分析**：
  `recentFinalsCount++` 仅被安插在 `TryTriggerContextualRevision` 的深层内部，且位于未完结句判断（`IsIncompleteClause`）之后。当到来的 12 条正常 Final 为完整句时，函数在前几行就直接提前返回，导致 `recentFinalsCount` 根本没有被累加，10 条 Final 的刷新窗口永久卡死在历史值。
- **修复方案**：
  将 `recentFinalsCount` 的计数时机前移至所有 Final 段落的统一入口 `Schedule(CaptionSegment segment)` 中：
  ```csharp
  if (segment.IsFinal)
  {
      lock (sync)
      {
          recentFinalsCount++;
          if (recentFinalsCount > 10)
          {
              recentFinalsCount = 1;
              recentRevisionsInWindow = 0;
          }
      }
      TryTriggerContextualRevision(segment);
  }
  ```
  在 `TryTriggerContextualRevision` 内部移除重复自增逻辑，仅保留配额门禁校验。
- **验证结果**：测试 `revision-quota-counts-all-finals` 验证通过，中间经过 12 条正常 Final 句子后，配额按预期成功续约，第 3 次回修成功触发。

---

### 8. F-IND-08：WPF ControlTemplate 动态重建后 ScrollViewer 缓存失效
- **缺陷表现**：当 `history.Template` 被动态替换重建时，MainWindow 内部缓存的 `historyScroller` 仍旧保持着对旧模板中已与可视树脱落的 `ScrollViewer` 实例的引用，导致后续 `ScrollBottom` 与自动跟手操作全部失效，无法滚动到新字幕。
- **定位**：`src/AntiDbt.Desktop/MainWindow.cs:343, 1031, 1121, 1362`
- **根因分析**：
  原代码仅在 `history.ItemTemplate` 或字体改变时显式重置 `historyScroller = null`；当宿主控件 `ListBox.Template` 被替换时，旧 `historyScroller` 不为 null，`??=` 永远不会重新触发查找。
- **修复方案**：
  在 `MainWindow` 内部提供安全的自校验方法 `EnsureHistoryScroller()`，每次访问时通过 `IsDescendantOf(history)` 检查缓存对象是否仍为当前 `history` 的可视子级；若已脱钩，则自动重新查找并更新缓存：
  ```csharp
  ScrollViewer? EnsureHistoryScroller()
  {
      if (historyScroller is null || !historyScroller.IsDescendantOf(history))
          historyScroller = FindScroller(history);
      return historyScroller;
  }
  ```
- **验证结果**：测试 `wpf-control-template-rebuild-invalidates-cache` 验证通过，`TestScroller` 成功指向重建后新实例，脱离旧树的问题彻底解决。

---

## 三、修改影响范围与兼容性结论

| 修改文件 | 变更行数 | 变动性质 | 业务兼容性影响 |
| :--- | :---: | :--- | :--- |
| `src/AntiDbt.Windows/AudioSources.cs` | +8 / -1 | 前置溢出防御校验 | 零破坏；仅拒绝超过物理合理上限的非法样本数 |
| `src/AntiDbt.Core/SessionMemory.cs` | +5 / -1 | 硬字符预算强保障 | 零破坏；消除超预算隐患 |
| `src/AntiDbt.Core/TranslationContext.cs` | +48 / -14 | 只读集合封装 | 零破坏；公开契约 `IReadOnlyList<T>` 保持不变 |
| `src/AntiDbt.Core/SubtitleStore.cs` | +8 / -1 | 原子提交与回修门禁接口 | 零破坏；新增重载，既有所有提交接口 100% 兼容 |
| `src/AntiDbt.Core/TranslationScheduler.cs` | +118 / -35 | 抢占时序、退避与 TOCTOU 安全 | 严格遵循 T2/T3/T5 规范，无界面闪烁、无漏译 |
| `src/AntiDbt.Desktop/MainWindow.cs` | +16 / -5 | 可视树缓存自愈 | 零破坏；解决动态换肤/模板重建下的滚动失效 |
| `AntiDbt.sln` | +15 / -0 | 引入独立验收工程 | 开发期与自动化门禁工程 |

**审查结论**：所有修复均在严格遵守不可变快照、SourceVersion 单调性、会话隔离与零外部计费原则的前提下完成，架构整洁，逻辑自洽。
