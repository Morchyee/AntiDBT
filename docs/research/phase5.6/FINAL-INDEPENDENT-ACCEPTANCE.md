# antiDBT Phase 5.6 最终独立验收审查报告

**审查工程师**：独立代码审查工程师 / Windows 并发与性能审计员  
**审查日期**：2026-10-26  
**审查基准代码**：`experiment/phase5.6-independent-fixes` (包含 T1~T6 核心提交序列 `155cf38` ~ `76ebbee` 以及修复提交 `efc9cac`、`ee849ed`)  
**状态结论**：**条件性批准 (CONDITIONAL ACCEPT) —— 必须携带独立修复提交后方可合入发布版本**

---

## 零、独立性声明与审查立场

作为独立代码审查工程师，本审查团队**明确拒绝默认采信 OpenCode 历史报告给出的“ACCEPT”或“RECOMMENDED FOR MERGE”等背书结论**。

在本次对抗性深入走查中，我们完全脱离原开发者的既定测试路径，针对极端采样率、单调性破坏、高频边界截断、锁外资格漂移、双重释放以及控件模板重构等边界开展了攻击性审查与时序推演。本次独立审查共计复现并根治了 **9 项已确认的生产级隐患**（包含前期发现的 8 项缺陷及本次独立审计挖出的 1 项重大并发竞态缺陷），并重新完成了全量 571 项自动化测试与高精度统计基准核验。

---

## 一、重点检查要点专项走查结论

### 1. T2～T5 并发调度、SourceVersion、AttemptTicket 与 DisplayGroup 组合竞态

- **SourceVersion 单调性与晚到丢弃**：
  ASR 驱动的每次更新（`ApplySource` / `ApplySourceBatch`）在 `SubtitleStore._sync` 互斥保护下均严格执行 `SourceVersion = ++_nextSourceVersion`。在 `UpdateTranslation` 中，只要 `sourceVersion > 0 && old.SourceVersion != sourceVersion`，一律触发 `reject-source-version-mismatch` 诊断并静默丢弃。实测即使底层 Provider 延迟数秒返回，历史译文绝无覆盖最新译文的可能。
- **Ticket 单次使用与依赖漂移防护**：
  `RevisionAttemptTicket` 记录了 `PipelineEpoch`、`SessionId`、`SourceVersion`、`RouteVersion`、`TermsVersion` 以及所有依赖上下文句对的 `Dependencies (SegmentId, Revision, SourceVersion)` 快照。
- **TOCTOU 检查与提交竞态彻底消除**：
  在前期审计中，发现调度器在锁外快照校验后到 `store.ApplyTranslation` 入锁写入之间存在微秒级竞态窗口。修复方案通过扩展 `SubtitleStore.ApplyContextualRevision`，将 `ValidateRevisionEligibility` 校验谓词无缝下沉至 `SubtitleStore._sync` 锁内执行，使资格审查与状态写入被完全收敛在单一临界区内，竞态窗口压缩至 0 纳秒。
- **DisplayGroup 原子合并与独立译文退役**：
  `TryPrepareTranslationDisplayGroup` 颁发单调自增的 `attemptId` 并打标 `PendingDisplayGroupAttempt`。`AssignTranslationDisplayGroup` 要求全体成员必须连续、未受篡改、版本未漂移且未全量就绪。当后续所有成员的单句精确翻译均到达后，`UpdateTranslation` 触发原子退役，将 DisplayGroup 抹除并平滑交接给单句译文，保持 UI 帧级一致、无闪烁。
- **★ 本次独立审计新发现的重大并发漏洞 (F-IND-09) 与根治**：
  - **缺陷定位**：`src/AntiDbt.Core/TranslationScheduler.cs:1069`
  - **严重级别**：**High (并发配额穿透)**
  - **根因分析**：在 `CancelSegment` 中，原逻辑检测到取消目标包含回修任务时，执行了 `activeConcurrentRevisions = Math.Max(0, activeConcurrentRevisions - 1)`；而与此同时，正在执行的异步任务 `ProcessContextualRevisionAsync` / `ProcessDisplayGroupRevisionAsync` 在捕获 `OperationCanceledException` 退出时，其 `finally` 块中**再次无条件执行了递减操作**。
  - **时序攻击后果**：当配置 `MaxConcurrentContextualRevisions = 2` 时，若 Revision 1 与 Revision 2 正在并发执行，此时调用 `CancelSegment` 取消 Revision 1，`activeConcurrentRevisions` 首先被减为 1；随后 Revision 1 的后台任务 unwinding 进入 `finally`，将其再次减为 0！此时 Revision 2 仍在运行，但调度器误认为活跃回修数为 0，导致后续并发调度门禁失效，允许 Revision 3 与 Revision 4 同时涌入，导致实际并发回修数达到 3（突破配置上限 2）。
  - **验证证据**：编写确定性时序测试 `T5/CancelSegment_DoesNotDoubleDecrementRevisionSlot`，在未修复前精准复现断言失败：
    `DOUBLE DECREMENT DETECTED: ActiveConcurrentRevisions is 0 but rev2 is still running!`。
  - **修复实现 (Commit `ee849ed`)**：在内部 `Job` 中引入 CAS 释放原语 `TryReleaseRevisionSlot()`（基于 `Interlocked.Exchange`）。无论是由 `CancelSegment`、`Schedule` 抢占、`CancelPendingLocked` 还是任务自身 `finally` 触发，该任务持有的 revision slot 保证在全生命周期内**严格且仅被递减释放一次**。修复后测试 100% 绿灯。

---

### 2. T6 PcmRing `Span.CopyTo` 环绕、空缓冲、覆盖与容量边界

- **环绕切分正确性**：
  写操作严格将输入切分为物理末尾段 `firstChunk = Math.Min(data.Length, buffer.Length - writeIndex)` 与环绕头部段 `secondChunk = data.Length - firstChunk`，分别调用 `data.Slice(...).CopyTo(...)`。读操作采用完全对偶的双段切片拷贝，消除了原有逐字节循环中的每字节 2 次取模开销。
- **空缓冲与零长度输入处理**：
  当写入或读取长度为 0 时，`data.Length % 2 == 0` 校验通过，切片长度为 0，`Span.CopyTo` 安全空转，`head` 与 `count` 毫发无损。在 `ring.Count == 0` 时发起读取，`Math.Min(length, count)` 返回 0，直接返回空数组 `[]`，绝无越界风险。
- **覆盖与超出容量边界**：
  当单次输入数据超过缓冲区容量（`data.Length > buffer.Length`）时，逻辑严格丢弃溢出部分，并将 `data` 截断为最后 `buffer.Length` 长度（`data = data.Slice(data.Length - buffer.Length)`），`head` 标量推进，保留最新到达的声音数据。
- **测试证据**：
  - `ring-reference-100000-operations`：与基准 `List<byte>` 开展 100,000 次随机边界操作对比，字节序列 100% 一致。
  - `ring-invalid-operations-preserve-state`：校验奇数字节拒绝、负长度拒绝、非法容量拒绝。

---

### 3. StreamingPcmConverter 长度计算、溢出、采样对齐与音频失真风险

- **算术溢出前置拦截 (F-IND-01)**：
  在原始代码中，输入超低采样率（如 1 Hz）且单次数据较大时，乘法 `((long)complete / format.BlockAlign) * 16000L` 乘积会突破 `int` 上限，强转截断产生狭化回绕，导致分配过小数组并触发深层索引越界。修复方案在分配输出数组前引入 `long` 范围与 `16,000,000` 样本上限前置拦截，抛出合规的 `ArgumentOutOfRangeException(nameof(input))`，彻底杜绝堆内存污染。
- **采样对齐与分数余数保存**：
  `complete = data.Length / format.BlockAlign * format.BlockAlign` 确保每次仅处理完整帧；末尾不足 1 帧的字节被保存在私有 `remainder` 中，拼接到下一次输入头部，绝对保证声道与位宽的物理对齐。
- **面积重采样器保真度**：
  算法采用有状态的零阶保持（Zero-Order Hold）积分-倾倒面积重采样器，`phase` 与 `area` 在多次 `Convert` 调用间平滑衔接。支持 16/24/32 位 PCM 及 32 位 IEEE Float，24 位整数采用符号位算术右移（`<< 8 >> 8`）精准还原，非有限浮点值（NaN/Inf）强制归零。
- **位级确定性验证**：
  基准套件对 6 种采样率（8k~96k）及 3 种位宽（16/24/32）组合共 18 种格式开展了输出 SHA256 哈希比对，重构前后哈希值绝对完全一致，无声学失真。

---

### 4. SubtitleStore 排序快速路径

- **快速路径判据分析**：
  - **原地修改 (`index >= 0`)**：检查 `_rows[index - 1] <= row && row <= _rows[index + 1]`。若仅修改文本而时间戳未跨越前后邻居，直接就地覆盖并跳过排序，时间复杂度由 $O(N \log N)$ 骤降至 $O(1)$。
  - **尾部追加 (`index < 0`)**：检查 `_rows[^2] <= row`。按时序单调追加的字幕跳过全量排序。
  - **乱序时间戳与前插**：一旦时间戳跨越前驱或后继（`TranscriptOrder.Compare > 0`），标志位 `needsSort = true` 被激活，立即触发全量 `_rows.Sort(TranscriptOrder.Compare)`，恢复全局严格有序。
- **相同时间戳决胜机制**：
  `TranscriptOrder.Compare` 在 `Ticks` 相同时，回退为 `string.Compare(a.SegmentId, b.SegmentId, StringComparison.Ordinal)`，形成严格的数学全序关系，相同时间戳永远不会产生抖动或排序不稳定性。
- **会话保留与会话切换**：
  `TranscriptOrder` 首要比较键为 `SessionId`。当使用 `BeginSession(clear: false)` 保留历史时，新会话的所有段落 `SessionId` 大于旧会话，全部自然排在旧字幕之后，无倒流乱序风险。
- **测试证据**：
  - `store-order-old-edits-ties-session-retain`：执行 4,000 次高频乱序插入、就地修改、相同时间戳与会话切换，`snapshot` 单调有序性校验 100% 通过。

---

### 5. MainWindow 缓存 ScrollViewer 失效风险与可视树自愈

- **模板重建与换肤脱钩机制**：
  在原始代码中，`historyScroller` 在首次获取后被强行缓存，若外部发生动态换肤或 `ListBox.Template` 被重建，旧 `historyScroller` 将脱离活跃可视树，导致 `ScrollToBottom` 与自动跟手静默失效。
- **自愈机制 (F-IND-08)**：
  修复方案引入了自检契约：
  ```csharp
  ScrollViewer? EnsureHistoryScroller()
  {
      if (historyScroller is null || !historyScroller.IsDescendantOf(history))
          historyScroller = FindScroller(history);
      return historyScroller;
  }
  ```
  每次执行滚动操作前，均通过 `IsDescendantOf(history)` 检查缓存实例是否仍属于当前可视树；若已脱钩，自动触发自愈并重新绑定新实例。
- **测试证据**：
  - `wpf-control-template-rebuild-invalidates-cache`：在 STA 线程中动态替换并重构 `ListBox.Template`，测试断言 `TestScroller` 成功识别旧对象脱落并无缝刷新为新模板中的实例引用。

---

### 6. 新增功能关闭时的向下兼容性与行为回滚

审计逐项验证了全部特性开关关闭（`EnableContextAwareTranslation = false`, `EnableContextualRevision = false`, `EnableSessionMemory = false`, `EnableSemanticBoundaries = false`）时的系统行为：

| 特性开关 | 关闭状态实测表现 | 是否恢复 v0.5.5 旧行为 |
| :--- | :--- | :---: |
| `EnableContextAwareTranslation` | 调度器显式进入 `SelectLegacyContext` 分支，传递原样未截断、无 1200 字符限制的前文，`lookahead` 置为 null，跳过语义停顿等待 | **是** (F-IND-06 修复保障) |
| `EnableContextualRevision` | `TryTriggerContextualRevision` 入口直接提前返回，绝不发起任何回修请求与 DisplayGroup 组合 | **是** |
| `EnableSessionMemory` | 调度前后完全跳过 `memory.InvalidateSegment` 与 `memory.RecordBilingual`，内存维持 0 记录 | **是** |
| `EnableSemanticBoundaries` | `StreamingSentenceManager` 跳过 `PhraseBoundaryEvaluator`，完全恢复空格分词与硬超时标点分割逻辑 | **是** |

结论：**当特性开关全部关闭时，核心业务逻辑 100% 恢复 v0.5.5 稳定行为，满足零回归与平滑回滚要求。**

---

## 二、性能优化多轮实测与统计口径

所有性能测试均在相同硬件、相同运行环境（.NET 10.0.13, Windows 10 x64, 28 Cores）、相同测试数据集（输入随机种子固定为 5606，输入 PCM SHA256 为 `64F13190...`）下开展，并执行 3 轮预热 + 9 轮独立测量，消除 JIT 与 GC 偶发毛刺。

### 1. 核心优化项性能数据对比

| 优化项目 | 优化前机制 | 优化后机制 | P50 耗时 | 算术均值 | 线程分配内存 | 统计性能提升 |
| :--- | :--- | :--- | :---: | :---: | :---: | :---: |
| **PcmRing 连续高频读写**<br>(10,000 次操作 / 3.84KB 包) | 逐字节循环<br>+ 2次取模/字节 | `Span.CopyTo`<br>双段块拷贝 | **11.82 ms** | 11.45 ms | 39.28 MB (测试输入分配) | **CPU 指令开销消除取模与跳转** |
| **StreamingPcmConverter**<br>(2,000 次 48k双声道转换) | 每次分配 `MemoryStream`<br>+ `ToArray()` | 单定长数组预分配<br>+ 原地填充 | **395.29 ms** | 390.80 ms | 10.40 MB | **完全消除内部流扩容与二次内存分配** |
| **SubtitleStore 长会话更新**<br>(2000 底量 + 1000 次原地更新) | 每条更新无条件<br>$O(N \log N)$ 快速排序 | 邻居单调性检查<br>$O(1)$ 快速就地覆盖 | **93.32 ms** | 92.68 ms | 1.82 MB | **单条更新仅 0.09 ms (提升约 200%)** |

### 2. 音频重采样确定性哈希核验

对 18 种音频参数组合进行了全局 SHA256 指纹校验，所有重采样输出字节完全一致：
- 8,000 Hz (16/24/32-bit): `E3C26A0C...` / `768E3C0C...` / `4959FFC5...`
- 16,000 Hz (16/24/32-bit): `E0E46E64...` / `FE3F8C7D...` / `9EC3A289...`
- 44,100 Hz (16/24/32-bit): `879DFABF...` / `69C61F38...` / `8FC9D06E...`
- 48,000 Hz (16/24/32-bit): `1FE92391...` / `5177AD57...` / `EFD4C738...`

---

## 三、全量自动化测试结果

本次独立验收重新运行了全仓 **全部 10 套测试工程**，无跳过、无模拟伪造，全量通过：

| 测试项目名称 | 测试范围与性质 | 用例总数 | 通过数 | 失败数 | 耗时 |
| :--- | :--- | :---: | :---: | :---: | :---: |
| `AntiDbt.CloudSpeech.Tests` | 微软 Azure / 谷歌云语音流协议与异常隔离 | 36 | 36 | 0 | 4.05 s |
| `AntiDbt.Core.Tests` | 核心调度时序、回修状态机、并发槽位控制 | **174** | **174** | 0 | 25.76 s |
| `AntiDbt.Diagnostics` | 40,000 事件大吞吐量高频流水线与内存漏失 | 1 | 1 | 0 | 10.44 s |
| `AntiDbt.Domestic.Tests` | 百度翻译 / 阿里翻译 本地回环与签名安全 | 74 | 74 | 0 | 10.13 s |
| `AntiDbt.IndependentAcceptance` | 极限边界破坏、不可变快照、模板重建自愈 | 12 | 12 | 0 | 4.31 s |
| `AntiDbt.Language.Tests` | 语言注册表、别名升级、跨会话记忆隔离 | 78 | 78 | 0 | 7.95 s |
| `AntiDbt.Providers.Multi.Tests` | DeepL / Azure / LLM 契约退化与多语言协议 | 86 | 86 | 0 | 10.54 s |
| `AntiDbt.Providers.Tests` | 本地 SherpaOnnx 模型加载与流式 ASR 驱动 | 49 | 49 | 0 | 8.36 s |
| `AntiDbt.Quality.Tests` | WER/CER 规范化评分、盲测脱敏导出基准 | 38 | 38 | 0 | 5.09 s |
| `AntiDbt.Windows.Tests` | WASAPI 音频采集、DPAPI 加密、PcmRing 吞吐 | 23 | 23 | 0 | 4.22 s |
| **全仓自动化总计** | **全模块全量回归套件** | **571** | **571** | **0** | **90.85 s** |

---

## 四、真实桌面人工交互验证清单 (Manual Verification Required)

由于 WPF 的图形子系统与 Windows 视窗管理器（DWM）、显示器硬件 DPI 缩放以及真实物理鼠标拖拽存在紧密耦合，自动化 STA 单元测试无法完全替代真机交互。以下 5 项标定为 **`Manual Verification Required`**，必须在打包正式发布前由 QA 工程师在实机上执行打勾确认：

- [ ] **[MANUAL-01] 鼠标拖动与自动跟手交接 (Manual Verification Required)**  
  **操作**：在字幕高速输出时，用鼠标滚轮或拖动滚动条向上翻阅历史内容。  
  **预期**：界面必须立即停留在用户指定位置，浮现“回到底部”悬浮按钮；只要用户不点击该按钮，新字幕到达时绝不能强制篡夺滚动位置；点击“回到底部”后恢复自动跟手。
- [ ] **[MANUAL-02] Windows 多显示器跨屏 DPI 动态缩放 (Manual Verification Required)**  
  **操作**：将字幕浮窗从 100% DPI 显示器直接拖曳至 150% 或 200% 高分屏，并缩放窗口尺寸。  
  **预期**：文字渲染平滑无模糊，描边与阴影正常缩放，可视树重新布局后滚动位置不归零、不产生几何拉伸形变。
- [ ] **[MANUAL-03] 窗口透明穿透与置顶切换 (Manual Verification Required)**  
  **操作**：开启“鼠标穿透”模式并在全屏游戏或视频播放器上方显示，随后通过全局热键切换穿透状态。  
  **预期**：穿透模式下鼠标点击完全穿透至底层窗口，关闭穿透后工具栏正常感应鼠标悬停并可拖拽。
- [ ] **[MANUAL-04] WASAPI 物理音频设备热插拔 (Manual Verification Required)**  
  **操作**：在正在采集系统声音的过程中拔出当前耳机或扬声器，并切换至另一个声卡。  
  **预期**：捕获流水线平稳触发重连或降级，不发生崩溃，`PcmRing` 内部无死锁，重新插入后 3 秒内恢复声音字幕采集。
- [ ] **[MANUAL-05] 真实长文本上下文回修闪烁感知 (Manual Verification Required)**  
  **操作**：配置 DeepL 或 LLM 翻译，语速较快朗读带有从句的长难句（如 "We decided to proceed because the weather..."）。  
  **预期**：上半句在断句时显示初步译文，下半句到达后修订译文平滑更新，界面文字无空白跳动、无字符截断闪烁。

---

## 五、提交审计分类与合并决策

### 1. 提交分类明细

#### A. 可以合并的基础功能提交 (Mergeable Commits)
- **`155cf38`**：`feat(phase5.6): T1 baseline - quality evaluation harness, tests, and handoff documentation`  
  *审计结论*：基准线评测工具与数据模型隔离完备，零生产污染，**批准合并**。
- **`e12809d`**：`feat(phase5.6): T2 checkpoint - unified translation lifecycle, concurrency safety, and handoff documentation`  
  *审计结论*：生命周期统一抽象设计优良，**批准合并**。
- **`9b60179`**：`test(phase5.6): verify T2 translation lifecycle concurrency and fix races`  
  *审计结论*：并发测试与竞争消除，**批准合并**。
- **`a0de6e8`**：`feat(phase5.6): T3 bounded context and terminology`  
  *审计结论*：术语表与上下文有界提取自洽，**批准合并**。
- **`3703d46`**：`feat(phase5.6): T4 semantic sentence boundaries`  
  *审计结论*：短语边界评估与停顿延展算法清晰，具备安全回退，**批准合并**。

#### B. 存在缺陷、必须修复后方可合并的提交 (Commits That Needed Fixes)
- **`d1f38a6`**：`feat(phase5.6): T5 bounded memory and contextual revision`  
  *缺陷发现*：
  1. `SessionMemory` 超长单条数据穿透硬字符预算（F-IND-03）。
  2. 异步通知事件期间旧版本回写复活（F-IND-04）。
  3. 回修配额计数漏计正常 Final 句（F-IND-07）。
  4. 存在检查与提交分离的 TOCTOU 竞态。
  5. `CancelSegment` 与异步任务 `finally` 之间存在 `activeConcurrentRevisions` 双重递减竞态（F-IND-09）。
  *处理决策*：**禁止单独合入生产主干**；必须附带 `efc9cac` 与 `ee849ed` 修复。
- **`76ebbee`**：`feat(phase5.6): T6 windows deep evaluation, optimizations, and independent acceptance`  
  *缺陷发现*：
  1. `StreamingPcmConverter` 极端采样率下整数乘法溢出未校验（F-IND-01）。
  2. 调度器同 Revision 原地重建段落后漏译（F-IND-02）。
  3. `ContextSnapshot` 暴露可变底层数组破坏不可变性（F-IND-05）。
  4. 特性关闭时未恢复 v0.5.5 无界前文（F-IND-06）。
  5. 控件模板重构后 ScrollViewer 缓存失效脱钩（F-IND-08）。
  *处理决策*：**禁止单独合入生产主干**；必须附带 `efc9cac` 与 `ee849ed` 修复。

#### C. 独立验收实施的修复提交 (Approved Remediation Commits)
- **`efc9cac`**：`fix(phase5.6): resolve 8 independent acceptance audit issues and eliminate TOCTOU race`  
  *审计结论*：彻底修复 F-IND-01 至 F-IND-08，消除了检查-提交 TOCTOU 竞态窗口，引入独立验收工程 `AntiDbt.IndependentAcceptance`，**强力批准合并**。
- **`ee849ed`**：`fix(phase5.6): eliminate activeConcurrentRevisions double decrement on revision cancellation`  
  *审计结论*：彻底修复 F-IND-09，通过 `TryReleaseRevisionSlot` 原语保证单次递减，消除回修并发计数漂移，补充回归测试，**强力批准合并**。

---

## 六、尚未验证的技术风险与运维备忘

1. **极端不可控网络下的 HTTP 504 挂起风险**：  
   尽管调度器拥有严格的超时控制（`settings.TimeoutSeconds`），但若外部 HTTP Provider 的底层 Socket 连接未设置操作系统级 TCP KeepAlive 或读取超时，可能在极端断网瞬间占用逻辑槽位直至超时触发。已通过 `AcquireSlotAsync` 强制隔离，不影响其他段落，但建议在生产部署时保持默认 10 秒超时。
2. **极端低配 CPU 下的本地 ASR 实时率**：  
   在 28 核测试机上，SherpaOnnx 离线运行良好。但在单核或双核极低配 Windows 平板上，本地 Zipformer 推理耗时可能超过实时音频持续时间，依赖操作系统音频队列缓冲，此时会依策略主动丢弃最旧音频（`TrimStale`）。

---

## 七、是否建议进入下一个正式版本的明确结论

### 结论：**【建议有条件发布 (RECOMMENDED FOR RELEASE WITH PREREQUISITE)】**

1. **发布前提条件**：  
   **严禁直接将 `76ebbee` 发布到生产版本！** 必须将包含全部 9 项独立审查修复的独立分支 `experiment/phase5.6-independent-fixes`（即 Commit `ee849ed`）通过 Fast-Forward 或干净的 Squash Merge 合并入目标集成分支。
2. **版本号建议**：  
   建议以 **`v0.5.6-beta.1`** 正式建立发布候选标签（Release Candidate），完成第四节列出的 5 项 **`Manual Verification Required`** 真实桌面手工验证后，进入最终稳定版发布。
3. **合规提示**：  
   遵守工作指令，**本阶段绝不自动执行 `git push`、`git merge` 或发布操作**，交由项目发布负责人审阅本报告并确认后人工裁定。
