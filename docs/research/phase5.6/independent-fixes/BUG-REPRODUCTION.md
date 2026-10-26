# antiDBT Phase 5.6: 独立审查发现缺陷的完整复现报告 (BUG-REPRODUCTION)

**复现环境**：
- **操作系统**：Microsoft Windows 11 X64 (10.0.26300)
- **运行时 / SDK**：.NET 10.0.13 (SDK 10.0.402)
- **基线提交点**：`76ebbee` (`feat(phase5.6): T6 windows deep evaluation, optimizations, and independent acceptance`)
- **分支**：`experiment/phase5.6-independent-fixes`
- **复现测试工程**：`tests/AntiDbt.IndependentAcceptance/AntiDbt.IndependentAcceptance.csproj`
- **复现执行命令**：`dotnet run --project tests/AntiDbt.IndependentAcceptance/AntiDbt.IndependentAcceptance.csproj --no-build`

---

## 一、复现测试结果摘要

在 12 项高烈度、确定性独立验收测试中，4 项通过，**8 项稳定复现失败**（包含 Codex 首次执行中失败的 7 项，以及其因额度中断前准备加入的第 8 项配额更新用例）：

```json
{
  "total": 12,
  "failed": 8,
  "passed": 4
}
```

---

## 二、逐项失败明细与根因剖析

### 1. 缺陷一：采样率极端溢出导致 PCM 输出计算越界 (F-IND-01)
- **测试名称**：`pcm-large-output-rejected-before-writing`
- **失败报错**：`Output size wrapped and write failed late: ArgumentOutOfRangeException`
- **复现代码**：
  ```csharp
  new StreamingPcmConverter(new WaveFormat(1, 16, 1)).Convert(new byte[536872]);
  ```
- **根因分析**：
  在 `src/AntiDbt.Windows/AudioSources.cs` 中：
  ```csharp
  int maxSamples = (int)(((long)(complete / format.BlockAlign) * 16000L + phase) / format.SampleRate) + 4;
  byte[] output = new byte[maxSamples * 2];
  ```
  当输入极端采样率（如 1 Hz）及较大音频块时，`maxSamples` 乘积计算出数百亿乃至溢出 `int` 范围；或 `maxSamples * 2` 发生带符号整数溢出回绕（如 4,294,976,000 乘以 2 发生负数溢出或回绕），导致前置分配了不匹配的较小缓冲区；随后在内层循环写入 `output.AsSpan(outPos)` 时因越界抛出内部未捕获的 `ArgumentOutOfRangeException`，属于典型的**前置参数边界与整数溢出校验缺失**。应当在前置阶段计算溢出保护并在超出合理音频块大小或内存预算时显式拒绝。

---

### 2. 缺陷二：同 ID / 同 Revision 清空重建后译文漏译 (F-IND-02)
- **测试名称**：`scheduler-clear-recreate-same-revision-source-version`
- **失败报错**：`replacement never translated: calls=1, translation=''`
- **复现代码**：
  1. 调度翻译 `store.ApplySource(session, Source("reuse", 1, "old."))`
  2. Provider 执行中（模拟异步网络延迟）
  3. 执行 `store.Clear()` 清空字幕，紧接着同一 session 中再次到达同名同版本源文 `store.ApplySource(session, Source("reuse", 1, "new."))`
  4. 慢请求返回时由于旧请求被放弃，但新请求由于 `_inFlight` 或版本去重判定未能重新触发翻译，导致新文本永远没有翻译 (`calls=1`)。
- **根因分析**：
  在 `TranslationScheduler` 与 `SubtitleStore` 之间：
  - `store.Clear()` 虽然清空了 `SubtitleStore._rows`，但 `TranslationScheduler` 的 `_inFlight`、`_lastAttempt` 字典未将已清空段落的在途任务正确重置。
  - 当新的同 ID 段落到达时，调度器认为该 segment/revision 正在在途中或已经调度过，去重逻辑误拦截了该新源文的翻译调度。
  - 属于 **`store.Clear()` 与调度器在途状态脱节导致的漏译缺陷**。

---

### 3. 缺陷三：SessionMemory 单项超大键值对击穿字符预算 (F-IND-03)
- **测试名称**：`memory-hard-character-budget-single-oversized-pair`
- **失败报错**：`2000 characters retained under a 100-character hard budget`
- **复现代码**：
  ```csharp
  var memory = new SessionMemory(characterBudget: 100);
  memory.RecordBilingual(1, "a", 1, 1, new string('A', 1000), new string('B', 1000), "en->zh", "route");
  ```
- **根因分析**：
  在 `src/AntiDbt.Core/SessionMemory.cs` 中：
  ```csharp
  _pairs.Add(item);
  _usedCharacters += item.SourceText.Length + item.TranslationText.Length;
  EvictOverBudget();
  ```
  在 `EvictOverBudget` 中，淘汰循环条件是：
  ```csharp
  while (_pairs.Count > 1 && _usedCharacters > _characterBudget)
  {
      var oldest = _pairs[0];
      _pairs.RemoveAt(0);
      _usedCharacters -= oldest.SourceText.Length + oldest.TranslationText.Length;
  }
  ```
  当单条记录本身的字符数（2,000）就已经超过整个预算上限（100）时，`_pairs.Count > 1` 的保护防止了把最后仅剩的一条也淘汰掉；但结果就是这单条超大记录直接击穿了预算！更严重的是，若是不可靠或恶意的超长翻译，会无限占用内存。单条记录也必须受字符预算限制（截断或拒绝过大单项）。

---

### 4. 缺陷四：SessionMemory 在回调中失效后被异步完成回写死灰复燃 (F-IND-04)
- **测试名称**：`memory-source-update-during-translation-notification`
- **失败报错**：`old source resurrected in memory after invalidation`
- **复现代码**：
  源文 a (SourceVersion 1) 翻译完成触发 `store.Changed` 回调时，下游监听者立即推送源文修正 a (SourceVersion 2) 并调用 `scheduler.Memory.InvalidateSegment(session, "a", updated.SourceVersion)`。但随后调度器的慢路径后续完成代码仍以过时的 SourceVersion 1 写入了 `SessionMemory`，导致旧版本在记忆库中“死灰复燃”。
- **根因分析**：
  在 `TranslationScheduler` 的翻译完成流程中，向 `SessionMemory.RecordBilingual` 写入的时机或版本校验缺乏对当前最新 `SourceVersion` 的二次原子核验。如果在这短暂间隙（如 `Changed` 事件回调引发源文修正），`InvalidateSegment` 刚清除旧记忆，后续代码就无条件把已过时的 `SourceVersion 1` 写入记忆库。

---

### 5. 缺陷五：TranslationContextSnapshot 暴露内部可变数组引发上下文篡改 (F-IND-05)
- **测试名称**：`context-snapshot-is-actually-immutable`
- **失败报错**：`IReadOnlyList exposes mutable array while fingerprint stays unchanged`
- **复现代码**：
  ```csharp
  var snapshot = TranslationContextSelector.Select(store.Snapshot(), row, 4, 1200).ToSnapshot();
  if (snapshot.Items is ContextItem[] mutable) mutable[0] = mutable[0] with { Text = "tampered" };
  Check(snapshot.Items[0].Text == "original.", "...");
  ```
- **根因分析**：
  `TranslationContextSnapshot` 声明的 `Items` 属性虽然返回 `IReadOnlyList<ContextItem>`，但在底层直接赋值了原生数组 `ContextItem[]`。外部调用者通过模式匹配 `is ContextItem[] mutable` 强转后即可直接修改数组元素，导致不可变快照的内容被异步篡改，但 `ContextFingerprint` 保持不变，造成严重的安全与缓存错乱隐患。应当使用 `ReadOnlyCollection<T>`、`ImmutableArray<T>` 或只读包装。

---

### 6. 缺陷六：全功能开关关闭时未恢复 v0.5.5 无界兼容输入 (F-IND-06)
- **测试名称**：`context-off-restores-legacy-unbounded-input`
- **失败报错**：`all feature switches off still changes previous context (5/1306 chars)`
- **复现代码**：
  配置 `Config()`（`EnableContextAwareTranslation = false`, `EnableContextualRevision = false`, `EnableSessionMemory = false`）时，输入 1,300 字符的历史前文，预期 v0.5.5 的无界前文原样传递，但实际上传递的前文被强制截断为 5 字符（`seen!.Context.Single().Length == 5`）。
- **根因分析**：
  在功能开关关闭时，`TranslationScheduler` 在组装 `TranslationRequest.Context` 时，仍强制走入了新版的 `TranslationContextSelector` 截断逻辑，或者将旧版的直接提取上一句文本的逻辑给破坏了，导致 v0.5.5 原有的前文完整传入行为丢失。

---

### 7. 缺陷七：上下文回修配额滑动窗口未统计常规 Finals (F-IND-07)
- **测试名称**：`revision-quota-counts-all-finals`
- **失败报错**：`quota did not renew after twelve intervening Finals: revisions=2`
- **复现代码**：
  第 1 次 pair 回修 -> 第 2 次 pair 回修（已达每 10 条 Final 最多 2 次配额）-> 连续输入 12 条普通 Final -> 第 3 次 pair 回修。
  预期：经过 12 条普通 Final 后，滑动窗口中已无旧回修记录，第 3 次回修应当成功，总回修数 `revisions == 3`。
  实测：`revisions == 2`，第 3 次回修被配额错误拦截。
- **根因分析**：
  `TranslationScheduler` 的 `_recentFinalTimestamps` 滑动窗口只在发生上下文回修时记录，而在普通正常 Final 到达时没有计入滑动窗口，导致窗口内的“每 10 条 Final”计数永远无法被常规 Final 稀释推进！

---

### 8. 缺陷八：WPF ControlTemplate 重建导致 ScrollViewer 缓存悬挂 (F-IND-08)
- **测试名称**：`wpf-control-template-rebuild-invalidates-cache`
- **失败报错**：`cached ScrollViewer points to detached old template`
- **复现代码**：
  ```csharp
  history.Template = Template(); history.ApplyTemplate(); scroll.Invoke(window, null);
  // 重建模板
  history.Template = Template(); history.ApplyTemplate(); scroll.Invoke(window, null);
  var live = find.Invoke(null, new object[] { history });
  var cached = type.GetProperty("TestScroller")!.GetValue(window);
  Check(ReferenceEquals(cached, live));
  ```
- **根因分析**：
  T6 引入的 `historyScroller` 缓存仅在 `history.ItemTemplate` 变化时置空；但当 `history.Template`（控件自身的 ControlTemplate）发生改变并重新 `ApplyTemplate()` 时，`historyScroller` 依然指向已被分离（detached）的旧 `ScrollViewer` 节点，导致滚动操作全部失效在死节点上。必须在控件模板变化（或通过监听 ListBox/Template 变化）时使缓存自动失效。

---

### 9. 专项并发安全：TOCTOU 竞态检查
- **审查目标**：`TranslationScheduler` 的上下文回修资格检查 (`ValidateRevisionEligibility`) 与 `SubtitleStore.ApplyTranslation` 之间是否存在状态漂移。
- **现状机制分析**：
  - `ValidateRevisionEligibility` 在调度器工作线程中执行，读取 `store.Snapshot()` 确认目标段落未被修改、前后文未漂移。
  - 随后调用 `store.ApplyTranslation(session, ...)` 写入。
  - 在 `SubtitleStore.ApplyTranslation` 内部，已有 `if (row.SourceVersion != sourceVersion) return false;` 的检查。
  - 但需要深度审查：回修请求提交时，如果目标段落发生重新分句合并、已被加入 `TranslationDisplayGroup` 或已被更新的 Final 确认，`ApplyTranslation` 是否可能在失去回修资格后依然将旧回修译文提交上去？这一机制将在系统修复阶段与并发审查报告中作为核心专项展开。
