# antiDBT T6: 全仓实测基准与性能数据 (BASELINE-BENCHMARKS)

**环境信息**：
- **操作系统**：Microsoft Windows 10.0.26300 (Windows 11) X64
- **运行时 / SDK**：.NET 10.0.13 (SDK 10.0.402)
- **处理器**：Intel64 Family 6 Model 183 Stepping 1 (28 逻辑核心)
- **基线提交点**：`d1f38a6` (`feat(phase5.6): T5 bounded memory and contextual revision`)
- **审计分支**：`experiment/phase5.6-full-audit`
- **记录时间**：2026-10-25 12:44 UTC-7

---

## 1. 编译与构建基准

执行命令：`dotnet build AntiDbt.sln -v m`

| 项目 | 实测值 | 说明 |
| :--- | :--- | :--- |
| **完整方案构建耗时 (增量)** | 3,263 ms | 无代码变更时的基准构建 |
| **完整方案构建耗时 (全量/热启动)** | 9,443 ms | 包含 8 个主程序与测试工程 |
| **编译警告数量 (Warnings)** | 0 | 全仓严格遵循零警告规范 |
| **编译错误数量 (Errors)** | 0 | 编译完全成功通过 |

---

## 2. 8 套自动化测试工程脱机执行基准

执行方式：全部 8 套测试工程独立脱机运行，不连接任何真实云端付费 API、不调用真实外部 ASR 模型。

| 序号 | 测试工程 | 测试用例数 | 通过数 | 失败数 | 执行耗时 (ms) | 备注 |
| :---: | :--- | :---: | :---: | :---: | :---: | :--- |
| 1 | `tests/AntiDbt.Core.Tests` | 172 | 172 | 0 | 26,938 ms | 覆盖 T2~T5 调度/状态机/边界/会话记忆 |
| 2 | `tests/AntiDbt.Quality.Tests` | 38 | 38 | 0 | 1,082 ms | WER/CER/Replay/合规断言 |
| 3 | `tests/AntiDbt.Providers.Tests` | 50 | 50 | 0 | 17,604 ms | Provider 生命周期/重试/降级/缓存 |
| 4 | `tests/AntiDbt.Windows.Tests` | 22 | 22 | 0 | 3,932 ms | WASAPI 环形缓冲/DPAPI/生命周期 |
| 5 | `tests/AntiDbt.Providers.Multi.Tests` | 86 | 86 | 0 | 17,515 ms | 多 Provider 路由/Fallback/错误隔离 |
| 6 | `tests/AntiDbt.Language.Tests` | 78 | 78 | 0 | 7,841 ms | 语言配对/术语/多语言映射 |
| 7 | `tests/AntiDbt.Domestic.Tests` | 74 | 74 | 0 | 21,875 ms | 国内各大厂商 Provider 隔离与降级 |
| 8 | `tests/AntiDbt.CloudSpeech.Tests` | 36 | 36 | 0 | 13,088 ms | 云端语音网关模拟与协议护栏 |
| **合计** | **8 套工程全量回归** | **556** | **556** | **0** | **109,875 ms** | **通过率 100.0%** |

---

## 3. 质量评估系统基线 (AntiDbt.Quality Synthetic Corpus)

执行命令：`dotnet run --project tests/AntiDbt.Quality/AntiDbt.Quality.csproj -- evaluate tests/AntiDbt.Quality/fixtures/synthetic-corpus.json <temp-output>`

- **样本数量**：8 个标准合成用例（Covering normal dialogue, punctuation, numbers, currencies, noise, etc.）
- **执行模式**：`OfflineEvaluation`（纯脱机确定性回放，零模型/零云端开销）
- **确定性摘要 (Deterministic Results SHA256)**：`af4fb60e0847d7c7a22be344178efc0a84f245276cf0df96a487d358c70774cd`
- **执行总耗时**：101.8 ms
- **CPU 耗时**：109.4 ms
- **工作集内存 (WorkingSet)**：初始 31.8 MB，峰值 36.4 MB
- **真实声学时延与云端开销**：`Not measured`（脱机回放环境，不产生外部网络请求）

---

## 4. 关键热路径微基准与性能瓶颈现状 (Baseline Profiling)

### 4.1 音频环形缓冲区 (`PcmRing`)
- **实现位置**：`src/AntiDbt.Windows/AudioSources.cs`
- **现状机制**：
  - `Write(ReadOnlySpan<byte> data)`：使用 `foreach (var b in data)` 逐字节循环，每次循环执行 2 次 `% buffer.Length` 取模运算与 `head` 推进。
  - `Read(int length)`：使用 `for (int i = 0; i < length; i++)` 逐字节循环读取。
- **开销特征**：
  - 在标准 16kHz 16-bit 单声道 PCM 流中，每秒产生 32,000 字节，引起 64,000 次取模操作与 32,000 次循环迭代。
  - 属于完全可通过 2 次内存块拷贝 (`Span.CopyTo`) 优化的典型 CPU 周期浪费点。

### 4.2 音频重采样转换器 (`StreamingPcmConverter`)
- **实现位置**：`src/AntiDbt.Windows/AudioSources.cs`
- **现状机制**：
  - `Convert(ReadOnlySpan<byte> input)` 在每次 10~20ms 音频数据回调中执行：
    - `var data = new byte[remainder.Length + input.Length];`
    - `using var output = new MemoryStream();`
    - `output.WriteByte(...)`
    - `remainder = data[complete..];`
    - `return output.ToArray();`
- **开销特征**：
  - 每次音频帧到来均创建 `MemoryStream` 并触发 `ToArray()` 重新分配，高频触发 Gen 0 GC，属于高频音频处理中的典型无谓内存分配。

### 4.3 字幕存储排序开销 (`SubtitleStore.ApplySource`)
- **实现位置**：`src/AntiDbt.Core/SubtitleStore.cs`
- **现状机制**：
  - 无论是否是同一个 Segment 的 Partial 增量更新、无论时间戳是否有序，在每条字幕源文到达时均无条件执行：
    `_rows.Sort(TranscriptOrder.Compare);`
- **开销特征**：
  - 在长会话（上限 2,000 条字幕）且 ASR Partial 频繁推送（每秒 5~10 次）时，每秒进行多次 $O(N \log N)$ 排序（上万次比较操作），不仅浪费 CPU，还延长了锁持有时间。
  - 事实上，Partial 更新仅替换末尾当前条目且时间戳不变，新 Final 到达时间戳也严格单调递增，>99% 的情况下无需全量重新排序。

### 4.4 桌面 UI 树遍历开销 (`MainWindow.Render` & `FindScroller`)
- **实现位置**：`src/AntiDbt.Desktop/MainWindow.cs`
- **现状机制**：
  - `Render()` 方法在每次 ASR 或 MT 更新时被调用，诊断日志生成时无条件调用：
    `offset={FindScroller(history)?.VerticalOffset:F1}`
  - `FindScroller` 递归调用 `VisualTreeHelper.GetChildrenCount` 与 `VisualTreeHelper.GetChild` 遍历完整 WPF 视觉树。
- **开销特征**：
  - WPF 视觉树节点数量较多，且该操作在 UI 调度线程 (Dispatcher) 上同步执行，在高频字幕刷新时给 UI 渲染增加了无意义的遍历开销。

---

## 5. 合规与未测量项声明

1. **真实物理声学延迟**：标注为 `Not measured`（脱机测试无法测量物理麦克风/扬声器回环声学延迟）。
2. **商业云 API 耗时与费用**：标注为 `Not measured`（本阶段全部基于离线 Mock / 仿真网关，杜绝产生实际外部收费）。
3. **人工交互主观体验**：标注为 `Manual Verification Required`（需在真实 Windows 桌面环境中手动验证高分屏缩放、透明穿透与平滑滚动视觉效果）。
