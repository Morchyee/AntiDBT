# antiDBT 设置窗口 UX 修复实施报告

日期：2026-10-26

## 1. 基线、范围与交付状态

- 从本地干净的 `audit/phase5.6-final-merge-gate` 分支、提交 `ebc7e52cf4009bc11a314583a086c39d06f95e81` 创建 `fix/settings-window-ux`，没有假定 GitHub main 与本地一致。
- 中断后检查并保留所有已有修改，补完未完成的布局和本地化代码；未 reset、覆盖其他分支或使用 GitHub MCP。
- 仅修改桌面设置 UX、主窗口设置交互和对应 WPF 冒烟检查。未启动 Phase 5.7；未修改 Core、Windows、Providers、CloudSpeech 的生产代码、ASR 模型、翻译算法或 Phase 5.6 调度逻辑。
- 已构建并启动本地 Windows x64、自包含 Release 验收包。保留本地分支和修改；没有提交、push、merge、正式发布或版本标签。
- 自动化验证完成；真实桌面焦点、DWM 层级、多屏 DPI 和真人输入验收仍为 **Manual Verification Required**，不能据此报告完全通过人工验收。

## 2. 原问题与根因

1. 原主窗口通过 `new SettingsWindow(settings) { Owner = this }`、`ShowDialog()` 打开设置。模态窗口禁用主窗口；owned-window 的层级受字幕窗口所有权和置顶状态约束。设置与置顶字幕窗口绑定是用户所述层级干扰的代码原因；没有用模拟测试冒充真实 DWM/Alt+Tab 重现。
2. 原窗口硬编码 `980×800`、最小 `680×460`，未按当前显示器工作区限制尺寸。大标题、说明、卡片间距和全部字段顺序堆叠进一步挤占内容空间。
3. 原保存依赖 `DialogResult = true`，透明度预览依赖 `Owner is MainWindow`，不能只把 `ShowDialog()` 换成 `Show()`。
4. 非模态切换后，旧的整份草稿覆盖策略会回退主窗口在设置打开期间保存的置顶、字体、原文和语言修改；异步停止采集期间关闭设置也可能在之后提交已丢弃草稿。此次同时修复这两个新生命周期边界。
5. 布局重构验证期间发现共享状态 TextBlock 在 Provider 重绘后仍属于旧容器；已在重建前从实际父容器移除，避免切换 Provider/API 预设时 WPF 抛出重复父级异常。

## 3. 修改文件

| 文件 | 职责 |
|---|---|
| `src/AntiDbt.Desktop/MainWindow.cs` | 无 Owner 单实例非模态窗口、显式预览/保存回调、最新主窗口状态与草稿差异合并、保存/关闭边界 |
| `src/AntiDbt.Desktop/SettingsWindow.cs` | 紧凑自适应布局、工作区/DPI 限制、常用/高级分组、异步保存状态、请求和敏感视图清理 |
| `src/AntiDbt.Desktop/DesktopTheme.cs` | 仅设置窗口使用的紧凑控件尺寸、文本换行、主题感知导航选中态、键盘焦点边框 |
| `src/AntiDbt.Desktop/SettingsProviderText.cs` | Provider 名称、字段、能力、预设和服务说明的中/英/日本地化 |
| `src/AntiDbt.Desktop/DesktopSmoke.cs` | 初始尺寸回归、新设置窗口场景入口、显式透明度预览回调 |
| `src/AntiDbt.Desktop/SettingsWindowUxSmoke.cs` | 单实例、生命周期、配置安全、Provider 切换、布局和受控异步场景 |
| `docs/research/settings-window-ux/IMPLEMENTATION-PLAN.md` | 本地实施方案、切片接口和约束 |
| 本报告 | 实现证据、命令、人工验收及剩余风险 |

## 4. 新窗口布局与自适应

- 首选尺寸 `760×560` DIPs；允许调整大小，最小尺寸 `420×300`，且最小值也受当前工作区约束。
- 通过 `MonitorFromWindow`、`GetMonitorInfo` 和 `GetDpiForMonitor` 获取当前显示器可用工作区及缩放，将物理像素转换为 WPF DIPs。首开居中；移动、DPI 变化时重新限制最大尺寸，DPI 变化后将窗口收回可用区域。
- 保留已有 PerMonitorV2 manifest；没有新增 UI 框架、WebView、动画或运行时依赖。
- 左侧 126-DIP 导航固定；右侧页面独立垂直滚动；底部错误信息与保存/取消按钮位于滚动区之外。
- 移除大型宣传标题和重复页标题；保留常规、语音识别、翻译服务、音频、外观、网络与代理、高级、关于八页。
- 只为 SettingsWindow 覆盖紧凑样式，不改变字幕窗口控件样式。英文长导航可换行，不出现水平滚动截断；非活动导航选中态仍使用主题色并保持文字可读。
- 翻译服务常用区显示服务选择、该 Provider 实际支持的凭据、模型、Endpoint、连接/样例按钮和状态。不支持的字段不创建，例如 DeepL 不显示模型字段。
- 高级区默认折叠，保留其他 descriptor 字段、模型语言声明及确认、兼容 API 预设、模型列表获取、DeepL 语言缓存刷新、凭据删除、文档及计费信息。备用翻译单独折叠，保留启用、费用同意和已配置 Provider 选择。
- 中、英、日标签及主/备用 Provider 列表名称均保留支持。现有品牌名称不作无意义翻译。

## 5. 窗口生命周期与保存语义

### 打开与激活

- `MainWindow` 持有唯一 `settingsWindow` 引用，使用 `Show()`，不设置 Owner，设置窗口 `Topmost` 保持独立的默认 false。
- 重复点击设置只恢复已最小化实例并显式激活；没有定时激活、失焦抢回焦点或异步操作结束后重新激活的路径。
- 打开设置不再长期占用主窗口 action gate，主界面可同时操作；不改变已保存的字幕置顶偏好。

### 保存与并行主窗口操作

- 保存异步回调由主窗口 action gate 串行保护，避免与采集/语言/主界面配置动作交错提交。
- 在 gate 内将“打开时快照 → 草稿”的已修改字段合并到最新主窗口配置；未编辑的置顶、字体、原文开关及语言保留最新主窗口值。Provider 配置和 profiles 按内容比较，不因新字典实例误判配置变化。
- 外观变化不重启采集；确有管线配置变化才走既有停止/重建路径。
- 停止采集期间若设置被关闭，重新检查来源窗口；不持久化已取消草稿，并在主程序没有关闭时恢复原配置采集。
- 进入存储提交后 `BeginCommit()` 禁用编辑内容并阻止普通关闭，直到保存及主窗口应用回调完成，避免取消回滚和提交竞争。失败时错误信息不包含异常正文或凭据，并允许重试。
- 保留 Core 的既有语义：`CaptionPipeline.StartAsync()` 安排异步连接后返回，不代表音频设备或真实 ASR 已就绪。测试没有更改这个契约，也不将“已安排启动”称为 ASR 质量通过。

### 取消、关闭和清理

- 保存前取消或点关闭不调用 SettingsStore；未保存的透明度由显式回调预览，窗口关闭后按主窗口当前已保存配置恢复。
- 关闭时取消窗口 lifetime 和 Provider 请求，清空 PasswordBox、显式明文视图及草稿 profile 字典。失去焦点也会隐藏并清空明文视图。
- 主窗口关闭使用 `ForceClose()` 绕过提交期普通关闭保护，立即关闭无 Owner 设置窗口并取消请求，再等待既有管线清理及保存流程；不会留下孤立设置窗口。
- 已进入存储提交的保存不承诺可撤销；主程序退出可以等待它完成，不会因此重新打开窗口。

## 6. 配置与凭据兼容性

- AppSettings、ProviderDescriptor、配置版本和 SettingsStore/DPAPI 存储格式不变。
- 保留全部现有 6 个 ASR 和 8 个 MT Provider；全部非全局 Language descriptor 字段仍可编辑，全局语言选择继续驱动 ASR/MT 语言映射。
- 保留每个 Provider 的独立草稿；切换再切回不丢失未保存模型、密钥和语言声明。
- Endpoint 主机/协议/端口改变仍清除凭据；同 authority 的路径变化保留密钥，但模型/路径变化仍清除旧模型语言声明。API 预设切换仍清除旧凭据、模型及语言声明。
- 密钥默认 PasswordBox 掩码；明文只在明确操作后显示，并在隐藏、切换、失焦、关闭时清除。样例/模型目录展示对当前密钥作替换脱敏；联网异常和失败消息采用不含服务器正文及密钥的提示。
- 保留连接测试、公开样例翻译、主备配置、语言、主题、字体、透明度、音频设备及已有高级选项；没有修改 Provider 能力或调用算法。
- 本地验收包不自动复制现有安装的 `data` 或用户密钥。不同安装目录可能使用独立配置目录；这不代表旧配置被删除。本次回读验证在临时 SettingsStore 中完成，没有改写真实用户配置。

## 7. 自动化与运行证据

### 最终结果

| 检查 | 实测结果 | 证据 |
|---|---|---|
| 桌面针对性构建 | 成功，0 警告、0 错误 | 本地 `dotnet build` 输出 |
| 完整解决方案构建与统一自动化 | 12/12 套件通过 | `artifacts/settings-window-ux/full-final/verification-summary.json`、`build.log` |
| Debug 实际 WPF 冒烟 | 290/290 检查通过 | `artifacts/settings-window-ux/full-final/desktop-smoke/desktop-smoke.json` |
| Quality.Tests | 38/38 通过 | 本地命令输出 |
| IndependentAcceptance，单独运行 | 12/12 通过 | 本地命令输出 |
| MergeGate.Audit | 4 场景各 100 次，400/400 通过 | `artifacts/settings-window-ux/mergegate.json` |
| 最终自包含 Release 构建 | 成功 | 本地 `dotnet publish` 输出 |
| 最终 `antiDBT.exe` 实际启动冒烟 | 退出码 0，290/290 检查通过 | `artifacts/settings-window-ux/release-final/desktop-smoke.json` |

统一套件包含 Core、Windows、CloudSpeech、CloudSpeech.NativeSmoke、Providers、Providers.Multi、Providers.Multi.Localhost、Language、Domestic、Domestic.Offline、Desktop.Smoke、Diagnostics.Performance。最后一次备用 Provider 显示名本地化调整后，重新发布并在最终包上完整运行了 WPF 冒烟。

最终包另以普通模式启动，经 Windows UIAutomation `InvokePattern` 实际调用设置与取消按钮：设置打开后被取消关闭，主进程仍存活，随后正常关闭主窗口。该检查通过 WPF 按钮真实调用路径，不仅是 RaiseEvent；它仍是自动化，不是真人鼠标/键盘验收。此次普通启动生成的默认测试配置已删除，没有把它或用户凭据留在验收包中。

### 八类要求的覆盖

| 要求 | 已执行检查 |
|---|---|
| 初始尺寸 | 首选尺寸不超过 760×560，中/英/日实际窗口布局 |
| Topmost 与用户偏好隔离 | 主窗口置顶时设置无 Owner、非 Topmost，保存/取消不暗中清除主窗口偏好 |
| 单实例 | 重复打开复用、已最小化恢复、关闭后新建 |
| 保存/取消/关闭 | 实际按钮、主窗口保存应用、关闭回滚、主程序强制收尾、提交期关闭保护 |
| 配置与凭据保护 | 临时磁盘加密回读、取消不写盘、Provider 草稿独立、Endpoint 隔离、明文清理及异常脱敏 |
| 导航 | 三种 UI 语言下八页逐个切换，只有目标页面可见 |
| Provider 动态字段 | 遍历所有 ASR/MT descriptor，保留支持字段；DeepL 无模型字段；高级区默认折叠 |
| 缩放与滚动结构 | 小尺寸窗口下底部按钮可见、右侧可滚动、左导航位置不随内容滚动；深/浅主题截图 |

额外覆盖：主窗口期间更改置顶/字体/原文后保存无关设置不覆盖新值；停止采集期间取消恢复原采集；保存配置不等待后台音频就绪也不会留下未保存预览。真实 loopback HTTP 请求在服务器不返回响应时关闭设置，观察客户端连接断开，证明不是只检查一个取消标记。

### 命令

```powershell
dotnet build src/AntiDbt.Desktop/AntiDbt.Desktop.csproj --no-restore -m:1 -p:UseSharedCompilation=false
dotnet src/AntiDbt.Desktop/bin/Debug/net10.0-windows/antiDBT.dll --smoke-test artifacts/settings-window-ux/focused
pwsh -NoProfile -File scripts/verify-all.ps1 -SkipRestore -ArtifactsDir artifacts/settings-window-ux/full-final
dotnet run --project tests/AntiDbt.Quality.Tests --no-restore
dotnet run --project tests/AntiDbt.IndependentAcceptance --no-build
dotnet run --project tests/AntiDbt.MergeGate.Audit --no-restore -- 100 artifacts/settings-window-ux/mergegate.json
dotnet publish src/AntiDbt.Desktop/AntiDbt.Desktop.csproj -c Release -r win-x64 --self-contained true --no-restore -p:PublishSingleFile=false -p:UseSharedCompilation=false -m:1 -o publish/settings-window-ux-win-x64
$p = Start-Process -FilePath E:/AntiDBT-OC/publish/settings-window-ux-win-x64/antiDBT.exe -ArgumentList '--smoke-test','E:/AntiDBT-OC/artifacts/settings-window-ux/release-final' -PassThru -Wait
$p.ExitCode
```

### 失败记录与证据边界

- 首次新增尺寸回归在旧 980×800 窗口上按预期失败，证据保留于 `artifacts/settings-window-ux/red`。
- 中断留下缺失本地化辅助方法，恢复后补齐。Provider 重绘重复父级异常已修复并通过全部 Provider 切换测试。
- 开发阶段的“等待音频 StartAsync 就等于主窗口仍在 await 启动”断言不符合 Core 的既有异步契约，已改为验证真实保存/启动语义，没有更改 Core 迎合测试。
- 一个旧 ComboBox popup wheel 检查曾单次失败；未修改其生产滚动逻辑或削弱断言。最终统一套件及 Release 冒烟均通过该检查。
- IndependentAcceptance 与其他套件并行时，`wpf-control-template-rebuild-invalidates-cache` 曾触发 10 秒超时；不与其他 WPF 程序竞争时单独运行 12/12 通过。不能据此证明这个既有超时的根因；保留为环境/时序敏感风险，而非隐藏失败。
- 实际运行环境记录到 DPI `168×168`（175%）。已有 100%、125%、150%、200% 的带 `simulated` 文件名截图是渲染比例检查，不是四种真实系统缩放验收。
- 没有运行付费真实 Provider 请求、真实 ASR 质量评估、真人 Alt+Tab 或多屏操作。质量/并发套件使用既有离线/本地合成场景。

## 8. Manual Verification Required

以下全部待人工执行，不因自动化通过而勾选：

- [ ] 字幕置顶开启：打开设置，切换浏览器/编辑器，确认设置不持续覆盖其他应用，也不自动抢回焦点。
- [ ] 字幕置顶关闭：重复上述操作，确认用户偏好保持；主窗口和设置可以同时操作。
- [ ] 真实 Alt+Tab/任务栏切换：设置可独立切换；后台诊断完成、失败、取消均不抢焦点。
- [ ] 连续点击设置只存在一个实例；最小化后重开恢复原实例；关闭后重开没有旧草稿或明文。
- [ ] 在真实 100%、125%、150%、200% Windows 缩放下检查初始大小、文字、按钮、语言下拉、导航和高级区；小屏和任务栏各停靠边均可访问保存/取消。
- [ ] 在负坐标副屏、混合 DPI 显示器之间移动，检查位置、最大尺寸、DPI 切换以及任务栏工作区约束。
- [ ] 用真实鼠标滚轮/触控板/键盘 Tab、Shift+Tab、Enter、Escape 操作页面、折叠区、ComboBox popup 和滚动区，检查焦点、顺序和边界。
- [ ] 对实际账户配置执行 Provider 切换、保存重开、Endpoint 隔离和备用服务选择；付费连接/样例测试须由用户明确点击并自行确认费用。
- [ ] 调整透明度后取消/点关闭，确认字幕背景恢复；真正保存后重开保持；主窗口期间切换置顶/字体/语言，再保存无关设置不回退这些修改。
- [ ] 诊断请求进行时关闭设置和主程序，确认窗口不残留；存储提交中关闭只在提交结束后生效，退出主程序能强制清理设置窗口。

## 9. 本地验收包

**准确可执行文件路径：**

`E:\AntiDBT-OC\publish\settings-window-ux-win-x64\antiDBT.exe`

这是文件夹形式的 Windows x64 自包含 Release 测试包。运行时保留整个目录，不能只复制 162,816 字节的 apphost EXE；实现位于同目录 `antiDBT.dll`，模型目录及现有用户配置没有自动打包进去。

| 文件 | SHA-256 |
|---|---|
| `antiDBT.exe` | `1F5502863CDF70DF109225857495563361C1382001902661403072D34D683282` |
| `antiDBT.dll` | `C5D43FF5A65814F555D95D4DA506F4E0FC1221964904B6871B95C7E946BEA833` |

最终包的 `antiDBT.exe --smoke-test ...` 已实际启动并退出 0。截图与 JSON 在 `artifacts/settings-window-ux/release-final`。

## 10. 剩余风险

1. 本次不能宣称真人验证通过；DWM/Alt+Tab、混合 DPI 位置转换、极小工作区及真实键鼠交互仍须按上面的清单验收。
2. .NET 字符串及保存后的 AppSettings 必须为实际服务保留凭据；清空控件/草稿不等于保证 GC 堆中所有旧字符串即时安全擦除。
3. 取消会终止本窗口等待/可取消 HTTP 请求；已提交到远端或不支持物理取消的 SDK 请求仍可能完成和计费，保留已有服务说明。
4. 同一字段若用户在主窗口和设置草稿中都明确修改，保存设置草稿的该字段优先；未编辑字段才合并主窗口最新值。
5. WPF 原生 popup/线程初始化检查存在本次观察到的时序敏感性。最终 Debug/Release 均通过，但仍需真实桌面验收，不能把成功的模拟事件当作操作系统层级证明。
