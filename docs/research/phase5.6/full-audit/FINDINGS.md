# antiDBT T6: 缺陷、风险与性能瓶颈清单 (FINDINGS)

**维护规范**：每项问题均具备唯一标识符 (ID)、所属模块、严重度 (P0~P3)、证据状态 (Confirmed / Probable / Hypothesis)、代码坐标、现象分析、复现方式、修复方案及预期收益。

---

## 缺陷与性能瓶颈总览表

| 问题编号 | 严重度 | 证据状态 | 所属模块 | 代码坐标 | 核心问题描述 |
| :--- | :---: | :---: | :--- | :--- | :--- |
| **F-001** | **P1** | **Confirmed** | `AntiDbt.Windows` | `AudioSources.cs:85-94, 103-106` | `PcmRing` 逐字节循环取模读写导致高音频 CPU 开销 |
| **F-002** | **P1** | **Confirmed** | `AntiDbt.Windows` | `AudioSources.cs:31-67` | `StreamingPcmConverter` 每帧分配 `MemoryStream` 引发持续 GC 压力 |
| **F-003** | **P1** | **Confirmed** | `AntiDbt.Core` | `SubtitleStore.cs:247` | `ApplySource` 在高频 Partial 刷新时无条件执行全量 $O(N \log N)$ 排序 |
| **F-004** | **P2** | **Confirmed** | `AntiDbt.Desktop` | `MainWindow.cs:1030, 1391-1402` | `Render()` 每一帧递归遍历视觉树获取 `FindScroller` 偏移量 |
| **F-005** | **P2** | **Probable** | `AntiDbt.Core` | `SubtitleProjection.cs:72-130` | 展开视图在长会话状态下全量重算历史段落导致内存分配 |
| **F-006** | **P3** | **Probable** | `AntiDbt.Windows` | `WindowsSettingsStorage.cs:35-48` | 配置写入缺乏临时文件原子替换保障 |

---

## 详细条目说明

### F-001: PcmRing 逐字节取模读写性能瓶颈
- **严重度**：P1
- **状态**：**Confirmed**（代码静态确认 + 性能分析确认）
- **代码坐标**：`src/AntiDbt.Windows/AudioSources.cs` 第 80-108 行
- **现象分析**：
  - `PcmRing.Write(ReadOnlySpan<byte> data)`：
    ```csharp
    foreach (var b in data)
    {
        if (count == buffer.Length)
        {
            head = (head + 1) % buffer.Length;
            count--;
        }
        buffer[(head + count) % buffer.Length] = b;
        count++;
    }
    ```
  - `PcmRing.Read(int length)`：
    ```csharp
    for (int i = 0; i < length; i++)
        result[i] = buffer[(head + i) % buffer.Length];
    ```
  - 在实时音频采集下（每秒 32,000 字节），音频线程每秒执行数万次取模计算与字节搬运，极大增加了音频采集线程的上下文开销与 CPU 负载。
- **复现/验证方式**：在 `AntiDbt.Windows.Tests` 的音频吞吐测试或大块写入基准中观察每百万字节写入耗时。
- **修复方案**：
  - 环形缓冲区的写入与读取本质上仅由“到数组末尾的一段”和“折返到数组开头的一段”（最多 2 段）组成。
  - 使用 `Span<T>.CopyTo` 或 `Buffer.BlockCopy` 进行双段内存块搬运；溢出丢弃时直接通过标量计算调整 `head` 与 `count`。
- **预期收益**：PcmRing 读写性能提升 10~20 倍，消除音频线程的 CPU 尖峰。

---

### F-002: StreamingPcmConverter 每帧高频分配 MemoryStream 引发 GC 压力
- **严重度**：P1
- **状态**：**Confirmed**（代码静态确认 + 内存分配分析确认）
- **代码坐标**：`src/AntiDbt.Windows/AudioSources.cs` 第 31 行与第 67 行
- **现象分析**：
  - 每次 WASAPI 音频数据包到达（通常为 10~20ms 间隔），`StreamingPcmConverter.Convert` 均执行：
    ```csharp
    using var output = new MemoryStream();
    ...
    return output.ToArray();
    ```
  - 这意味着每秒产生 50~100 次 `MemoryStream` 实例分配及其内部缓冲区的动态扩展与 `ToArray()` 拷贝，在长时间运行中导致持续不断的 Gen 0 垃圾回收。
- **复现/验证方式**：通过 .NET 内存分析或脱机回环密集调用 `Convert` 观察分配字节数。
- **修复方案**：
  - 预估或精确计算输出 16kHz 16-bit 采样的最大字节数：`int maxSamples = (int)((data.Length / format.BlockAlign * 16000L + phase) / format.SampleRate) + 2;`
  - 使用单一紧凑字节数组或定长复用缓冲填充，最后裁剪为精确大小或返回确切切片，避免 `MemoryStream` 的分配与动态扩容。
- **预期收益**：单次转换分配减少 >50%，消除无谓的流管理对象分配，缓解 GC 压力。

---

### F-003: SubtitleStore.ApplySource 在 Partial 刷新时无条件全量排序
- **严重度**：P1
- **状态**：**Confirmed**（代码静态确认 + 算法复杂度分析）
- **代码坐标**：`src/AntiDbt.Core/SubtitleStore.cs` 第 247 行
- **现象分析**：
  - 代码在每条字幕（包括高频 Partial）更新后无条件调用：
    `_rows.Sort(TranscriptOrder.Compare);`
  - 流式 ASR 中，用户说话过程中每秒会有 5~10 次 Partial 更新当前末尾句段，时间戳完全不变，更新原地生效（`_rows[index] = row`）。
  - 在会话积累到几百甚至上限 2,000 条字幕时，每次 Partial 到达都要对这 2,000 条数据执行一次 $O(N \log N)$ 排序（约 20,000 次对象比较），且持有 `_sync` 锁，造成严重的锁争用与 CPU 浪费。
- **复现/验证方式**：创建具有 2,000 条字幕的 Store，密集触发 1,000 次末尾 Partial 更新，测量累计耗时。
- **修复方案**：
  - 增加有序性快速判断路径：
    1. 若为末尾更新或原地更新 (`index >= 0`)，且与前驱/后继的时间戳相对顺序未变，则直接跳过排序。
    2. 若为新条目追加 (`index == -1`)，且 `row.TranscriptStart >= _rows[^1].TranscriptStart`，直接追加即可保持有序，无需全量排序。
    3. 仅在真正乱序插入或时间戳向前跃迁时执行 `_rows.Sort`。
- **预期收益**：Partial 更新场景下排序开销由 $O(N \log N)$ 降至 $O(1)$，长会话 Partial 吞吐性能提升数十倍。

---

### F-004: MainWindow.Render 每一帧递归遍历视觉树
- **严重度**：P2
- **状态**：**Confirmed**（代码静态确认）
- **代码坐标**：`src/AntiDbt.Desktop/MainWindow.cs` 第 1030 行与第 1391-1402 行
- **现象分析**：
  - 在 `Render()` 格式化诊断日志信息时：
    `offset={FindScroller(history)?.VerticalOffset:F1}`
  - `FindScroller` 使用递归函数遍历 WPF VisualTree。
  - 在高频字幕刷新时，每次渲染都会在 UI 线程同步递归深度遍历 `history` (`ListBox`) 的所有子可视元素，浪费 UI 调度线程时间。
- **复现/验证方式**：长列表状态下高频触发 Render，分析 UI 线程在 VisualTreeHelper 上的耗时。
- **修复方案**：
  - 在窗口类中维护缓存字段 `_cachedHistoryScroller`。
  - 首次成功查找到后保存引用；在模板变化前直接复用该引用，避免重复递归遍历。
- **预期收益**：UI 线程 Render 耗时降低，消除无谓的可视树遍历。

---

### F-005: 展开视图长会话重构历史段落
- **严重度**：P2
- **状态**：**Probable**
- **代码坐标**：`src/AntiDbt.Core/SubtitleProjection.cs` 第 72-130 行
- **现象分析**：
  - 当展开视图处于打开状态时，每次字幕变更均从第 0 项全量扫描至第 2,000 项重新组合段落。
- **建议**：未来可考虑增量段落缓存；由于目前默认折叠（Compact）模式仅取末尾数条，影响有限，可作为后续架构演进项。

---

### F-006: 配置写入缺乏临时文件原子替换保障
- **严重度**：P3
- **状态**：**Probable**
- **代码坐标**：`src/AntiDbt.Windows/WindowsSettingsStorage.cs` 第 35-48 行
- **现象分析**：
  - 配置保存时直接通过 `File.WriteAllBytes` 覆写原文件。如果在断电或异常崩溃的极瞬间写入，存在配置被截断的潜在风险。
- **建议**：改用写入临时文件后执行 `File.Move(..., overwrite: true)` 原子替换。
