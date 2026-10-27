# antiDBT Settings UI 2.0：Fluent UI 重构实施与验收报告

日期：2026-10-26  
分支：`refactor/settings-fluent-ui`  
基线提交：`58fae24dfe33a8a908e0d0ae56119385becbb2c4`（上一轮 UX 与生命周期修复已本地提交保留）

> 2026-10-27 紧急纠正与重做说明：此前任务错误理解修改对象，误将设置窗口写死为单一切换失效的浅灰，导致明暗主题切换失效，而真正需要去蓝色的主翻译窗口（MainWindow）却未被修改。本次紧急修复已完全恢复 SettingsWindow 的 Dark/Light/System 动态主题切换与持久化，并将 MainWindow 整体重做为石墨深灰半透明 Fluent 风格（#252629/#2B2D30/#3D3F43/#383A3E/#55575B/#F0F0F1/#B7B9BE），彻底消除所有蓝色残余。
---

## 1. 重构前主要问题（用户反馈与实机排查）

用户实机截图与上一轮修复后的视觉审计暴露出以下核心缺陷：

1. **深色模式下标题栏白边/浅色严重割裂**：标准 WPF Window 在 Windows 11 下默认由 DWM 绘制浅色非客户区标题栏，与深色界面产生强烈视觉断层。
2. **控件风格陈旧**：原 ComboBox、CheckBox、Button、Slider 采用传统 WPF/WinForms 扁平灰色风格，缺乏现代控件的深度、内边距与交互状态。
3. **表单纵向堆叠**：整个右侧页面类似旧式表单，所有控件无限制横向拉伸占满全宽，信息密度与可读性差。
4. **左侧导航缺乏层次**：纯文字列表导航，没有图标、选中指示符及视窗折叠支持。
5. **DPI 与尺寸失调**：在 168 DPI（175% 缩放）下实际物理尺寸高达 1330×980，小屏幕易出现内容溢出或局部拥挤。

---

## 2. 技术选型理由与架构

### 2.1 选用组件库：WPF-UI 4.3.0

- **官方仓库**：https://github.com/lepoco/wpfui （MIT 许可证）
- **官方文档**：https://wpfui.lepo.co/
- **选型理由**：
  1. 完整实现 Windows 11 Fluent Design 2 规范，原生提供 `FluentWindow`、`TitleBar`、`NavigationView`、`ToggleSwitch` 等控件。
  2. 原生支持 `net10.0-windows7.0` TFM，不需要额外的跨版本适配垫片。
  3. 纯原生 WPF 实现，无 WebView2、Electron 或其他重型运行时，不引入浏览器进程。
  4. 支持无边框内容延伸到标题栏（`ExtendsContentIntoTitleBar = true`）与原生 DWM 深浅色模式。

### 2.2 架构隔离与原则

- **禁止全局主题污染**：官方 `ApplicationThemeManager.Apply()` 会全局修改 `Application.MainWindow` 的背景色与资源。antiDBT 的主窗口为透明悬浮字幕窗口，绝不能被全局深浅色画刷破坏。因此在 `SettingsFluentTheme.cs` 中实现**仅作用于设置窗口自身的局部 `ThemesDictionary` + `ControlsDictionary`**，主字幕窗口资源完全隔离不受影响。
- **业务逻辑零侵入**：ASR 引擎、翻译算法、并发调度、DPAPI 凭据加密、双语管线及 Phase 5.6 验收成果完全不动，仅重构设置窗口的表现层与控件绑定。

---

## 3. 依赖与许可证检查

| 项目 | 详情 |
|---|---|
| NuGet 包 | `WPF-UI` 4.3.0、`WPF-UI.Abstractions` 4.3.0 |
| 许可证 | MIT License（Leszek Pomianowski & WPF UI Contributors） |
| 二次分发依赖 | `sbaeumlisberger/VirtualizingWrapPanel` 2.0.6 (MIT)<br>`microsoft/fluentui-system-icons` 1.1.242 (MIT)<br>`dotnet/wpf` 8.0 (MIT)<br>`microsoft/microsoft-ui-xaml` 3.0 (MIT)<br>`microsoft/segoe-fluent-icons-font` 3.0 |
| 商业与开源合规 | 全部使用宽松 MIT / Microsoft 开源授权，已完整登记到 `THIRD-PARTY-NOTICES.md`。 |

---

## 4. 设计系统与视觉规范

### 4.1 窗口与色彩体系

- **基础尺寸**：首选 820 × 600 WPF DIP（在 175% 缩放下物理像素为 1435 × 1050），最小尺寸 460 × 340 DIP，首开居中并自动受当前显示器可用工作区（WorkArea）与任务栏限制。
- **设置窗口固定浅灰**：主背景 `#F3F4F6`、内容卡片 `#FAFAFB`、选中背景 `#E1E4E8`、边框 `#D6D9DE`、主要文字 `#30343A`、次要文字 `#66707A`、主要按钮 `#59616B`、按钮文字 `#FFFFFF`。导航、输入焦点、下拉框、开关及按钮悬停/按下均使用局部中性灰资源；操作系统高对比度模式优先使用系统可访问性配色。
- **主题隔离**：设置窗口不再跟随字幕的 Dark/Light/System 选项，也不使用 Acrylic 背景；不修改字幕窗口的透明度或主题资源。
- **标题栏统一**：使用 `ui:TitleBar` 替换 Windows 原生浅色标题栏。通过 `DwmSetWindowAttribute(DWMWA_USE_IMMERSIVE_DARK_MODE, 20)` 与设置窗口自身背景色保持 100% 一致，彻底消除白边与颜色割裂。保留原生最小化、最大化/还原、关闭按钮与 Windows 11 Snap Layout 对齐网格。

### 4.2 导航体系（NavigationView）

- 左侧使用标准 Fluent `NavigationView`，宽度 180 DIP；窗口宽度低于 700 DIP 时自动收缩为 48 DIP 紧凑图标模式。
- 每页使用 Fluent `SymbolRegular` 统一线框图标：
  - 常规：`Settings24`
  - 语音识别：`Mic24`
  - 翻译服务：`Translate24`
  - 音频：`Speaker224`
  - 外观：`PaintBrush24`
  - 网络与代理：`Globe24`
  - 高级：`Options24`
  - 关于：`Info24`（底部菜单项）
- 页面切换使用无闪烁的即时内容切换，不使用引起卡顿的过度位移动画。

### 4.3 表单重构（SettingsFieldRow）

- 彻底抛弃旧式纵向长表单。每个配置项包装为 Fluent 卡片行（`SettingsFieldRow`）：
  - 左侧：配置项标题与说明文字，字体 13px，自动换行。
  - 右侧：交互控件，最大宽度限制为 340 DIP，避免无意义横向拉伸。
  - 窄屏响应：当行宽低于 370 DIP 时控件自动折行至下方，防止文字被压缩截断。
- **控件现代化**：
  - 显示原文、备用翻译启用及费用确认使用 `ui:ToggleSwitch`；字幕置顶为固定窗口策略，不再提供关闭置顶的设置项。
  - 语言选择改用左右双列卡片布局（`源语言` 与 `目标语言`），紧凑清晰。
  - 下拉框使用 Fluent 风格圆角 ComboBox。
  - 密钥输入框采用圆角 PasswordBox，密码字符掩码，提供“显示/隐藏”及“重新输入”紧凑按钮。
- **翻译服务常用区与高级区**：
  - 常用区仅保留：翻译服务选择、API Key、模型、Endpoint（如适用）、连接测试与样例翻译按钮、状态反馈。
  - 兼容预设、语言声明、模型拉取、DeepL 缓存刷新、文档链接及计费说明收纳至默认折叠的 `Expander` 高级区。

### 4.4 底部固定操作栏

- 底部固定 52 DIP 高度操作栏，独立于右侧页面滚动区域，保证任何页面深度下保存与取消均立即可见。
- 左侧显示实时状态说明（“修改在保存后应用”/错误提示），右侧放置次要按钮“取消”与主要操作强调按钮“保存”（`Appearance = Primary`）。

---

## 5. 修改文件清单

| 文件 | 变更说明 |
|---|---|
| `src/AntiDbt.Desktop/AntiDbt.Desktop.csproj` | 引入 `WPF-UI` 4.3.0 正式依赖 |
| `src/AntiDbt.Desktop/SettingsWindow.cs` | 继承 `Wpf.Ui.Controls.FluentWindow`，切换为 partial 类，迁移事件处理与字段同步 |
| `src/AntiDbt.Desktop/SettingsShell.cs` | **新增**：负责 `ui:TitleBar`、`ui:NavigationView` 页面分发、响应式折叠、底部操作栏与 `SettingsFieldRow` 卡片布局 |
| `src/AntiDbt.Desktop/SettingsFluentTheme.cs` | **新增**：负责局部 `ThemesDictionary` + `ControlsDictionary` 应用、DWM 深浅色属性更新与强调色令牌注入 |
| `src/AntiDbt.Desktop/SettingsNavigationItem.cs` | **新增**：包装 `NavigationViewItem` 并扩展 UIAutomation `IInvokeProvider` 激活能力 |
| `src/AntiDbt.Desktop/DesktopTheme.cs` | 设置窗口主题调用委派至 `SettingsFluentTheme`，清理旧版手写覆盖模板 |
| `src/AntiDbt.Desktop/DesktopSmoke.cs` | 增加 FluentWindow 类型检查与新冒烟套件入口 |
| `src/AntiDbt.Desktop/SettingsWindowUxSmoke.cs` | 适配 FluentWindow / NavigationView 结构，验证单实例、透明度回滚与异步取消 |
| `src/AntiDbt.Desktop/SettingsFluentSmoke.cs` | **新增**：深浅色切换、DWM 属性 20、DPI 预算缩放、全部字段加密往返测试 |
| `THIRD-PARTY-NOTICES.md` | 补充 WPF-UI 4.3.0 及其内嵌组件的 MIT 开源许可声明 |
| `scripts/measure-settings-ui.ps1` | **新增**：基于原生 UIAutomation 与 PrintWindow 的真实窗口截图与性能测量脚本 |

---

## 6. 功能与安全性兼容性验证

- [x] **全 Provider 字段保留**：6 种 ASR、8 种 MT Provider 及其所有专用字段（包括布尔选项、高级参数）均完整保留，动态字段根据 Provider 属性按需渲染。
- [x] **凭据安全与加密**：API Key 与敏感字段（如 Google 服务账户 JSON、阿里云 AccessKey Secret）仅使用 PasswordBox 掩码，切换主机/协议自动清除凭据，取消不写盘，落盘通过 Windows DPAPI 加密存储。
- [x] **即时透明度预览与回滚**：滑动透明度滑块即时调整主字幕窗口背景透明度；点击取消或直接关闭窗口，透明度 100% 恢复为之前保存的数值。
- [x] **非模态与单实例生命周期**：设置窗口打开时不锁定主窗口，重复点击设置按钮激活既有窗口并恢复最小化，关闭时取消在途网络探测。
- [x] **三语支持**：中文、英文、日文界面下所有导航标签、字段标签、能力提示与操作按钮均提供清晰翻译。

---

## 7. 自动化测试结果

### 7.1 统一验证套件（`scripts/verify-all.ps1`）

```text
==========================================================
 antiDBT Phase 5.3 Unified Verification Suite
 Commit: 58fae24dfe33a8a908e0d0ae56119385becbb2c4 (refactor/settings-fluent-ui)
 Target: net10.0 (net10.0-windows)
 SDK:    10.0.403
 Output: E:\AntiDBT-OC\artifacts\settings-fluent-ui\full-verification
==========================================================

[1/8] Compiling AntiDbt.sln (using dotnet, target: net10.0)... -> Build succeeded.
Running Core [OfflineUnit]... -> Core: PASS (24.28s)
Running Windows [PlatformWindows]... -> Windows: PASS (0.35s)
Running CloudSpeech [SdkContracts]... -> CloudSpeech: PASS (0.26s)
Running CloudSpeech.NativeSmoke [SdkNativeLoad]... -> CloudSpeech.NativeSmoke: PASS (0.15s)
Running Providers [ProviderContracts]... -> Providers: PASS (4.21s)
Running Providers.Multi [ProviderMockFactory]... -> Providers.Multi: PASS (6.83s)
Running Providers.Multi.Localhost [LocalhostCombinations]... -> Providers.Multi.Localhost: PASS (7.57s)
Running Language [LanguageRegistry]... -> Language: PASS (3.77s)
Running Domestic [DomesticLoopback]... -> Domestic: PASS (4.85s)
Running Domestic.Offline [DomesticOffline]... -> Domestic.Offline: PASS (1.59s)
Running Desktop.Smoke [WpfAutomation]... -> Desktop.Smoke: PASS (29.95s)
Running Diagnostics.Performance [SyntheticPerformance]... -> Diagnostics.Performance: PASS (3.5s)

==========================================================
 All 12 Verification Suites Passed Successfully!
 Summary: E:\AntiDBT-OC\artifacts\settings-fluent-ui\full-verification\verification-summary.json
==========================================================
```

### 7.2 附加测试套件

| 套件 | 运行命令 | 结果 | 说明 |
|---|---|---|---|
| `Quality.Tests` | `dotnet run --project tests/AntiDbt.Quality.Tests --no-restore` | **38/38 PASS** | ASR 与文本质量度量不变 |
| `IndependentAcceptance` | `dotnet run --project tests/AntiDbt.IndependentAcceptance --no-build` | **12/12 PASS** | 环形缓冲区、内存、模板重建等独立验收通过 |
| `MergeGate.Audit` | `dotnet run --project tests/AntiDbt.MergeGate.Audit --no-restore -- 100` | **400/400 PASS** | 4 个并发调度场景各 100 次重复无一失败 |
| `Desktop.Smoke (Release)` | `antiDBT.exe --smoke-test ...` | **416/416 PASS** | 最终 Release 包实机启动并通过全部 416 项断言 |

---

## 8. 实测性能对比数据（基于 `measure-settings-ui.ps1` 原生 UIAutomation 实机采集）

> 数据源：
> - 重构前：`docs/research/settings-fluent-ui/evidence/before/measurements.json`
> - 重构后：`docs/research/settings-fluent-ui/evidence/after/measurements.json`
> 测量方式：相同脚本在同一台 Windows 11 设备上启动独立 Release 可执行程序，通过 UIAutomation 执行 5 轮窗口打开/关闭与 8 页导航切换，记录操作系统级内存与计时。包含 IPC 与自动化开销，非编造数据。

| 指标 | 重构前（原生手写模板） | 重构后（WPF-UI 4.3.0） | 差异分析 |
|---|---|---|---|
| **冷启动至主界面** | 795.4 ms | 685.8 ms | 基本一致（轻微波动在正常范围） |
| **设置窗口打开耗时（中位数）** | 125.3 ms | 161.6 ms | +36.3 ms（加载 Fluent 控件模板与主题字典所需轻微开销） |
| **设置窗口初次打开耗时** | 194.6 ms | 332.4 ms | +137.8 ms（初次解析 Fluent XAML 资源字典） |
| **主程序未开设置时内存（Private）** | 89.4 MB | 87.5 MB | 基本持平（设置资源按需加载） |
| **打开设置后内存（Private）** | 174.0 MB | 198.2 MB | +24.2 MB（WPF-UI 控件资源、主题字典及字体字形缓存） |
| **打开设置后工作集（Working Set）** | 238.9 MB | 264.9 MB | +26.0 MB |
| **发布包总大小（全自包含 win-x64）** | 180.8 MB (451 文件) | 187.4 MB (453 文件) | +6.6 MB（主要为 `Wpf.Ui.dll` 6.3 MB 与 Fluent 图标资产） |
| **主程序 DLL 大小（antiDBT.dll）** | 348.2 KB | 370.7 KB | +22.5 KB |

### 8.1 页面切换响应耗时（导航切换中位数）

| 页面 | 重构前耗时 | 重构后耗时 |
|---|---|---|
| 常规 | 96.9 ms | 285.0 ms（首次挂载页面） |
| 语音识别 | 81.3 ms | 76.2 ms |
| 翻译服务 | 106.1 ms | 113.4 ms |
| 音频 | 106.0 ms | 72.1 ms |
| 外观 | 101.0 ms | 62.6 ms |
| 网络与代理 | 120.1 ms | 61.8 ms |
| 高级 | 98.5 ms | 76.5 ms |
| 关于 | 197.3 ms | 62.6 ms |

**性能结论**：虽然引入组件库使得设置打开后的内存占用增加了约 24 MB、初次打开时间增加了约 130 ms，但后续页面切换均在 **60 ~ 110 ms** 之间，交互流畅无卡顿，且未打开设置窗口时主字幕程序内存完全不受影响。

---

## 9. 视觉对比实机截图清单

本轮实机截屏包含真实 Windows 非客户区标题栏、阴影及边框（保存在 `docs/research/settings-fluent-ui/evidence/`）：

| 场景 | 重构前截图 | 重构后 Fluent 截图 |
|---|---|---|
| **深色 · 常规** | `evidence/before/Dark-常规.png` | `evidence/after/Dark-常规.png` |
| **深色 · 翻译服务** | `evidence/before/Dark-翻译服务.png` | `evidence/after/Dark-翻译服务.png` |
| **深色 · 外观** | `evidence/before/Dark-外观.png` | `evidence/after/Dark-外观.png` |
| **深色 · 语音识别** | `evidence/before/Dark-语音识别.png` | `evidence/after/Dark-语音识别.png` |
| **浅色 · 常规** | `evidence/before/Light-常规.png` | `evidence/after/Light-常规.png` |
| **浅色 · 翻译服务** | `evidence/before/Light-翻译服务.png` | `evidence/after/Light-翻译服务.png` |
| **浅色 · 外观** | `evidence/before/Light-外观.png` | `evidence/after/Light-外观.png` |
| **浅色 · 语音识别** | `evidence/before/Light-语音识别.png` | `evidence/after/Light-语音识别.png` |
| **小屏折叠态 (日文)** | - | `artifacts/settings-fluent-ui/focused/settings-ux-ja-small-advanced.png` |
| **英文界面 (OpenAI兼容)** | - | `artifacts/settings-fluent-ui/focused/settings-ux-en-common.png` |

---

## 10. Release 交付版本信息

已生成独立的 Windows x64 自包含 Release 测试包：

- **可执行文件绝对路径**：  
  `E:\AntiDBT-OC\publish\settings-fluent-ui-win-x64\antiDBT.exe`
- **配套主程序库路径**：  
  `E:\AntiDBT-OC\publish\settings-fluent-ui-win-x64\antiDBT.dll`

### 关键二进制哈希值

| 文件名 | SHA-256 校验码 | 字节大小 |
|---|---|---|
| `antiDBT.exe` | `AF794C6B80A5142FFAE59F88709E90FD79FB4D1C681447817A32E3AE927D13FB` | 162,816 字节 |
| `antiDBT.dll` | `4445CB3D4DB19525AFAF206D4DB04853D2B338BCF7617B7912AF5A56A773736E` | 370,688 字节 |
| `Wpf.Ui.dll` | `966176695819E39752211DF271A53CEE7DF91F55A5E20EF9BF61FC7220FCAA1A` | 6,565,888 字节 |

> **运行提示**：此版本为自包含文件夹形式分发，运行时请保留整个 `publish/settings-fluent-ui-win-x64` 目录，勿仅复制单独的 exe。

---

## 11. 实机人工验收步骤（Manual Verification Required）

自动化测试虽然覆盖了 416 项功能断言，但真实 DWM 视觉与键鼠体验必须由人工复核：

1. **标题栏与主题测试**：
   - 打开设置，检查标题栏、内容、最小化/最大化/关闭按钮均为浅灰体系；保存的 Dark/Light/System 选项只改变字幕主题。
   - 用实际鼠标及键盘检查导航、按钮、ToggleSwitch、ComboBox、输入框的选中、悬停、按下、焦点和禁用状态无意外蓝色；高对比度模式允许使用系统强调色。
2. **Windows 11 Snap Layouts 贴靠**：
   - 将鼠标悬停在标题栏的最大化按钮上，确认系统 Snap 布局网格能正常弹出并能响应点击贴靠。
3. **窗口拖拽与调整大小**：
   - 拖拽标题栏空白处移动窗口。
   - 拖拽窗口四周边框调整大小，将窗口缩小至 700 DIP 以下，观察左侧导航栏是否自动优雅收缩为仅图标模式。
4. **表单输入体验**：
   - 在“翻译服务”选择 OpenAI Compatible 服务，尝试在 API Key 输入框输入字符，确认掩码显示；点击“显示”确认明文可见，再次点击“隐藏”恢复掩码。
   - 切换页面再切回，确认未保存内容不丢失。
5. **实时透明度与取消**：
   - 在“外观”页面拖动背景不透明度滑块至 30%，观察主字幕窗口背景是否实时半透明。
   - 点击“取消”按钮关闭设置窗口，确认主字幕窗口背景立即恢复为修改前的透明度。
6. **非模态与焦点切换**：
   - 打开设置窗口，切换至浏览器打字，确认设置窗口不会强制抢夺焦点。
   - 再次点击主界面的齿轮按钮，确认已有设置窗口被激活，不会重复弹出新窗口。

---

## 12. 未解决问题与技术说明

1. **WPF UI 4.3.0 高对比度资源**：官方包中的 `ThemesDictionary.Theme = HighContrast` 会错误索取不存在的 `HighContrast.xaml`；本实现通过直接绑定包内合法的 `HCBlack.xaml` / `HCWhite.xaml` 资源予以规避。
2. **窗口背景透明度与毛玻璃**：为了保证低性能集成显卡与复杂桌面环境下的稳定性和清晰度，窗口背景采用 Fluent 标准的不透明层级画刷，未强行开启可能导致闪烁的 Acrylic/Mica 背景模糊。
3. **Git 交付状态**：当前所有代码与证据均保留在本地 `refactor/settings-fluent-ui` 分支，未执行自动 push、merge、正式发布或打标签操作。

---

## 13. 2026-10-27 紧急修复：纠正修改对象、恢复设置明暗主题、重做 MainWindow 石墨灰

### 1. 错误定位与撤销恢复

- **改错对象根因**：此前上一次任务错误将“替换蓝色 UI / 中性灰色”理解为针对设置窗口，在 `SettingsFluentTheme.cs` 中硬编码了 `#F3F4F6` 静态画刷字典，强制锁死为固定浅灰色，直接导致原有的浅色（Light）、深色（Dark）、跟随系统（System）主题切换彻底失效。而真正保留深蓝底色和浅蓝按钮的主翻译窗口（MainWindow）却未被修改。
- **恢复设置窗口黑白主题机制**：已完全撤销在 `SettingsFluentTheme.cs` 中的硬编码静态画刷覆盖，恢复基于 WPF-UI 4.3.0 `Theme/Dark.xaml`、`Theme/Light.xaml`、`HCBlack.xaml`、`HCWhite.xaml` 的局部主题字典切换机制。明暗模式随下拉选项或系统设置动态重载，实时更新 DWM 标题栏深浅模式属性（`DWMWA_USE_IMMERSIVE_DARK_MODE`），并在关闭重开、重启程序后正确保存与恢复。
- **撤销脆弱测试断言**：在 `SettingsFluentSmoke.cs` 中移除了上一轮强绑硬编码浅灰色的 `PaletteStatesAsync`，恢复并强化了对 Dark/Light/Dark/Light 反复切换、DWM 标题栏同步、前景色/背景色极性、资源隔离不污染主窗口的完整自动化回归断言。

### 2. MainWindow 整体石墨灰半透明重做

彻底改造翻译主窗口（MainWindow）全套视觉层级，替换原有 `#171D29` 深蓝底色、`#232C3D` 蓝黑卡片、`#83B5FF` 亮蓝 Accent 及 `#3B4960` 蓝灰描边：

- **主窗口背景与透明度**：使用中性石墨深灰 `#252629` 配合 `BackgroundOpacity` 实现真正的 WPF 半透明（默认 80%~90%，alpha 204~230）。无白边、无闪烁。
- **外层边框与圆角**：`CornerRadius = 12`，边框采用中性石墨描边 `#55575B`。
- **顶部工具栏**：采用专用容器包装，背景采用中性深灰 `#2B2D30`，圆角 `8`，描边 `#3E4044`。
- **顶部语言选择框**：触发按钮采用 `#383A3E` 底色，文字 `#F0F0F1`，描边 `#55575B`，悬停 `#505257`。下拉弹出面板卡片背景采用 `#2B2D30`，搜索框采用 `#383A3E`，列表项悬停与选中均采用 `#505257` 中性高亮，彻底消除原有 `#BBD7FF` 浅蓝高亮。
- **操作按钮群**：开始、展开、原文、字号、设置等工具按钮底色采用 `#3D3F43`，文字 `#F0F0F1`，描边 `#55575B`，圆角 `6`；悬停为 `#505257`（描边 `#6A6C72`），按下为 `#333538`（透明度 0.85），焦点外圈采用 `#8E9298` 中性灰，禁用状态半透明，完全去除蓝色。
- **右上角控制按钮**：关闭按钮“×”居右停靠，悬停采用 Fluent 标题栏红 `#C42B1C`（白色文字），按下 `#A61C10`。状态指示徽章未开始时使用 `#9E9E9E` 灰点加 `#B7B9BE` 次要文字。
- **字幕显示区域**：原文次要文字采用 `#B7B9BE`，译文主要文字采用加粗 `#F0F0F1`，历史滚动条采用 `#70747A` 滑块中性高亮，无任何蓝色着色。

### 3. 置顶与窗口生命周期

- **翻译主窗口**：维持 `TopmostProperty` 元数据强制约束（默认值与 CoerceCallback 恒为 `true`）。
- **设置窗口**：维持 `TopmostProperty` 元数据强制约束（默认值与 CoerceCallback 恒为 `false`）。
- **层级关系**：设置窗口打开时不赋予 `Owner`，使用非模态 `Show()`，保持单实例，允许正常最小化并被其他普通程序覆盖，不采用循环 Activate 抢夺焦点。

### 4. 自动化验证与构建数据

| 验证项 | 测试命令 / 方式 | 结果 |
|---|---|---|
| **全解决方案 Release 编译** | `dotnet build AntiDbt.sln -c Release -m:1 -p:UseSharedCompilation=false` | **通过** (0 警告, 0 错误) |
| **Desktop win-x64 构建** | `dotnet build src/AntiDbt.Desktop/AntiDbt.Desktop.csproj -c Release -r win-x64 -p:UseSharedCompilation=false` | **通过** (0 警告, 0 错误) |
| **统一离线与平台验证套件** | `pwsh -NoProfile -File scripts/verify-all.ps1 -ArtifactsDir artifacts/final-verify-unified` | **12/12 套件通过** |
| **桌面 WPF 自动化测试** | `Desktop.Smoke` (`desktop-smoke.json`) | **562/562 断言全部通过** |
| **设置窗口反复切换明暗主题** | `SettingsFluentSmoke` (Dark/Light/Dark/Light DWM 属性 20、前景背景亮度) | **全部通过** |
| **置顶与非置顶原生层级回归** | `SettingsWindowUxSmoke` (`WS_EX_TOPMOST`、`GW_OWNER`、独立最小化恢复) | **全部通过** |
| **原生 UIAutomation 真实切换** | `measure-settings-ui.ps1` 驱动设置切换 Dark 与 Light 并 PrintWindow 截图 | **通过** (已产出 Dark/Light 全页截图) |
| **win-x64 Release 二进制冒烟** | `dotnet src/.../win-x64/antiDBT.dll --smoke-test ...` | **562/562 断言全部通过** |
| **Quality 合约与评测测试** | `dotnet run --project tests/AntiDbt.Quality.Tests -c Release` | **38/38 通过** |
| **独立验收测试** | `dotnet run --project tests/AntiDbt.IndependentAcceptance -c Release` | **12/12 通过** |
| **并发门禁审计** | `dotnet run --project tests/AntiDbt.MergeGate.Audit -c Release -- 100 ...` | **400/400 通过** |

### 5. 截图与视觉产物清单

- **翻译主窗口（MainWindow）**：
  - `artifacts/desktop-smoke-verify/desktop-compact.png`：紧凑模式下的石墨深灰半透明主窗口截图。
  - `artifacts/desktop-smoke-verify/desktop-expanded.png`：展开历史记录模式下的石墨深灰半透明主窗口截图。
- **设置窗口（SettingsWindow）主题切换**：
  - `artifacts/settings-ui-theme-verify/Dark-常规.png`：设置窗口在深色模式下的标准 Fluent UI 截图。
  - `artifacts/settings-ui-theme-verify/Dark-翻译服务.png`：深色模式服务配置页。
  - `artifacts/settings-ui-theme-verify/Light-常规.png`：设置窗口在浅色模式下的标准 Fluent UI 截图。
  - `artifacts/settings-ui-theme-verify/Light-翻译服务.png`：浅色模式服务配置页。

### 6. 人工桌面交互确认项（未在自动化中代替）

1. 在真实 Windows 桌面上切换浏览器、IDE、资源管理器，确认翻译主窗口持续处于最上层，不会抢夺打字焦点。
2. 打开设置窗口，切换其他应用程序，确认设置窗口能够正常沉入普通应用下方，而主字幕窗口依然置顶。
3. 在设置窗口“外观”页面中手动将主题从深色切换至浅色、再切换至跟随系统，确认界面颜色平滑切换，无白色残影。
