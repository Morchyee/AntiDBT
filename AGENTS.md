# AGENTS.md — antiDBT (`AntiDBT-OC`) 项目上下文

`antiDBT`（`antiDBT Realtime Subtitles`）是一个面向 Windows 桌面的**系统音频实时语音识别（ASR）与字幕翻译浮窗应用**（当前版本 `0.5.5-beta.4`）。

## 1. 技术栈与 .NET 10 环境

- **SDK / 运行时**：.NET 10（`global.json` 指定 `10.0.402`，`rollForward: latestFeature`），`Directory.Build.props` 开启 `Nullable`、`ImplicitUsings`、`LangVersion: latest` 与 `MSBuildEnableWorkloadResolver=false`。
- **桌面 UI 框架**：WPF（`net10.0-windows`，输出 `antiDBT.exe`）+ `WPF-UI 4.3.0`（用于设置窗口 Fluent UI 导航与主题）。
- **核心第三方依赖**：
  - `NAudio.Wasapi 2.3.0`：Windows WASAPI Loopback 系统音频采集。
  - `org.k2fsa.sherpa.onnx 1.13.8`：本地离线流式 ASR 推理。
  - `Microsoft.CognitiveServices.Speech 1.52.0`、`Google.Cloud.Speech.V2 1.8.0`：Azure / Google 云端流式语音识别。
  - `AlibabaCloud.SDK.Alimt20181012 2.4.2`：阿里云机器翻译。

## 2. 5 个核心工程职责

| 工程 | 目标框架 | 职责 |
| :--- | :--- | :--- |
| `src/AntiDbt.Core` | `net10.0` | 核心契约（`IAudioSource` / `IAsrProvider` / `ITranslationProvider` / `AppSettings`）、`CaptionPipeline`、`TranslationScheduler`、`SubtitleStore`、断句/术语/会话记忆与遥测诊断（无平台与 UI 依赖） |
| `src/AntiDbt.Windows` | `net10.0-windows` | `WasapiAudioSource` / `WaveFileAudioSource`（16kHz PCM 重采样与环形缓冲）以及 `SettingsStore`（DPAPI 加密持久化） |
| `src/AntiDbt.CloudSpeech` | `net10.0` | `AzureSpeechProvider` 与 `GoogleSpeechProvider` 官方 SDK 流式会话封装及原生资源加载 |
| `src/AntiDbt.Providers` | `net10.0` | `ProviderCatalog`、`ProviderDescriptors` 与各 ASR/翻译服务商实现（火山 2.0、SherpaOnnx、Hybrid、Groq Whisper、百度、阿里云、DeepL、Azure、Google、OpenAI 兼容 LLM） |
| `src/AntiDbt.Desktop` | `net10.0-windows` | `App` 入口、`MainWindow` 无边框置顶字幕浮窗、`SettingsWindow` Fluent 设置界面、主题/多语言文案与 `--smoke-test` 冒烟入口 |

## 3. 核心链路：音频采集 → ASR → 翻译 → 渲染

1. **启动触发**：`App.OnStartup` 启动 `MainWindow`，点击工具栏“开始”触发 `MainWindow.StartConfiguredPipelineAsync()`，构造 `WasapiAudioSource`、`IAsrProvider`、`ITranslationProvider` 并运行 `CaptionPipeline.StartAsync()`。
2. **连接与采集**：`CaptionPipeline.RunAsync` 先建立 `IAsrSession` 连接（12 秒超时），再启动 `WasapiAudioSource`；`StreamingPcmConverter` 将系统音频重采样为 16kHz 16-bit 单声道 PCM，经 `PcmRing` 按 6400 字节（200ms）切块，由 `CaptureAsync` 过滤超长纯静音后写入 `BoundedAudioQueue`，发送循环持续送入 `IAsrSession.SendAudioAsync`（支持断线重连与指数退避）。
3. **识别与入库**：`CaptionPipeline.ReadResultsAsync` 消费 `AsrResult`（支持原子批处理、Partial/Final/Deleted），写入 `SubtitleStore` 并记录 ASR 延迟。
4. **翻译调度**：`TranslationScheduler.Schedule` 执行防抖、上下文窗口裁剪、`TerminologyService` 术语保护、`SessionMemory` 会话记忆、缓存命中与物理并发租约控制，再调用 `ITranslationProvider.TranslateAsync`（同语种走 `PassthroughTranslationProvider`，开启兜底时包裹 `FallbackTranslationProvider`）。
5. **UI 渲染**：译文写回 `SubtitleStore` 触发 `store.Changed` → `MainWindow.QueueRender()` → `Render()` 经 `SubtitleProjection` 投影为紧凑浮窗或展开历史列表。全局热键 `Ctrl+Alt+T` 切换鼠标穿透，`Ctrl+C` 复制当前字幕。

## 4. DPAPI 配置规范

- **存储路径**：`AppContext.BaseDirectory/data/settings.json`，由 `SettingsStore` 通过 `SemaphoreSlim` 串行读写；写入先落 `.tmp` 并 `Flush(true)` 后 `File.Move(..., overwrite: true)` 原子替换。
- **凭据隔离与加密**：`AsrConfiguration` 与 `TranslationConfiguration` 的 `ApiKey`、`Secrets` 均标记 `[JsonIgnore]`。保存时将所有当前配置及 `AsrProfiles` / `TranslationProfiles` 的密钥打包为 `Secrets`，使用 Windows DPAPI（`CryptProtectData`，CurrentUser 作用域 + `CRYPTPROTECT_UI_FORBIDDEN`）加密为 Base64 字符串存入 `Envelope(Version=2, Settings, ProtectedSecrets)`，并在加解密后通过 `CryptographicOperations.ZeroMemory` / `Marshal.WriteByte` 清零明文内存。
- **校验与绑定**：加载时校验 `Endpoint` 的 origin 绑定（`CheckBinding`）；若解密或校验失败则设置 `Warning` 并回退默认配置。

## 5. 构建与测试命令

> 注意：`tests/` 下的测试工程均为 `OutputType=Exe` 的控制台程序（目标框架 `net10.0` / `net10.0-windows`），非 xUnit/NUnit 适配器工程；且 `scripts/test.ps1` 中部分路径仍残留旧版 `net9.0` 字样，实际应使用 `net10.0`。

- **构建整个解决方案**：
  ```powershell
  dotnet build AntiDbt.sln -m:1 -p:UseSharedCompilation=false
  ```
- **运行单个测试工程**（示例：`AntiDbt.Core.Tests`、`AntiDbt.Windows.Tests`、`AntiDbt.Providers.Tests` 等）：
  ```powershell
  dotnet run --project tests/AntiDbt.Core.Tests/AntiDbt.Core.Tests.csproj --no-build
  dotnet run --project tests/AntiDbt.Windows.Tests/AntiDbt.Windows.Tests.csproj --no-build
  dotnet run --project tests/AntiDbt.Providers.Tests/AntiDbt.Providers.Tests.csproj --no-build
  ```
- **桌面 UI 冒烟测试**：
  ```powershell
  dotnet run --project src/AntiDbt.Desktop/AntiDbt.Desktop.csproj --no-build -- --smoke-test artifacts/desktop-smoke
  ```
