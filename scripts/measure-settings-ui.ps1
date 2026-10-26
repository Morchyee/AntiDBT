param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [int]$Rounds = 5
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class SettingsCaptureNative {
 [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left,Top,Right,Bottom; }
 [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h,out Rect r);
 [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h,IntPtr dc,uint flags);
 [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
 [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);
 [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h,int attr,out int value,int size);
}
'@
$null = [SettingsCaptureNative]::SetThreadDpiAwarenessContext([IntPtr]::new(-4))
$Executable = (Resolve-Path $Executable).Path
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$null = New-Item -ItemType Directory -Path $OutputDirectory -Force
$package = Split-Path $Executable -Parent
$settingsPath = Join-Path $package 'data/settings.json'
$existingSettings = if (Test-Path $settingsPath) { [IO.File]::ReadAllBytes($settingsPath) } else { $null }
$process = $null
function Wait-Until([scriptblock]$condition, [int]$seconds = 15) {
    $end = [DateTime]::UtcNow.AddSeconds($seconds)
    do { $value = & $condition; if ($value) { return $value }; Start-Sleep -Milliseconds 16 } while ([DateTime]::UtcNow -lt $end)
    throw 'UI state readiness deadline exceeded'
}
function Get-AppWindow([bool]$settings) {
    $condition = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty,$process.Id),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Window))
    $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,$condition)
    foreach ($window in $windows) {
        $isSettings = $window.Current.Name -match 'Settings|设置|設定'
        if ($isSettings -eq $settings) { return $window }
    }
    return $null
}
function Get-Named($root,[string]$name) {
    return $root.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty,$name))
}
function Invoke-Element($element) {
    $pattern = $null
    if ($element.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern,[ref]$pattern)) { $pattern.Select(); return }
    if ($element.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)) { $pattern.Invoke(); return }
    throw 'Element does not expose selectable/invokable pattern'
}
function Select-Page($window,[string]$name) {
    foreach ($item in (Get-Named $window $name)) {
        $pattern = $null
        if ($item.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern,[ref]$pattern)) { $pattern.Select(); return }
        if ($item.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)) { $pattern.Invoke(); return }
        if ($item.Current.AutomationId -like 'SettingsPage-*' -and $item.Current.IsKeyboardFocusable) {
            $item.SetFocus()
            [Windows.Forms.SendKeys]::SendWait(' ')
            return
        }
    }
    throw "Navigation unavailable: $name"
}
function Capture-Window($window,[string]$name) {
    $null = $process.WaitForInputIdle(3000)
    Start-Sleep -Milliseconds 150 # screenshot settle only; excluded from measured latencies
    $handle = [IntPtr]::new($window.Current.NativeWindowHandle)
    $rect = [SettingsCaptureNative+Rect]::new()
    $null = [SettingsCaptureNative]::GetWindowRect($handle,[ref]$rect)
    $bitmap = [Drawing.Bitmap]::new($rect.Right-$rect.Left,$rect.Bottom-$rect.Top)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $dc = $graphics.GetHdc()
    try { if (![SettingsCaptureNative]::PrintWindow($handle,$dc,2)) { throw 'PrintWindow failed' } }
    finally { $graphics.ReleaseHdc($dc); $graphics.Dispose() }
    try { $bitmap.Save((Join-Path $OutputDirectory "$name.png"),[Drawing.Imaging.ImageFormat]::Png) }
    finally { $bitmap.Dispose() }
}
function Set-Theme($window,[string]$theme) {
    Select-Page $window '外观'
    $null = $process.WaitForInputIdle(3000)
    $combos = $window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::ComboBox))
    foreach ($combo in $combos) {
        $selection = $null
        if (!$combo.TryGetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern,[ref]$selection)) { continue }
        $selected = $selection.Current.GetSelection()
        if (!$selected.Count -or $selected[0].Current.Name -notin @('System','Dark','Light')) { continue }
        $expand = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $expand.Expand()
        $item = Wait-Until { foreach ($candidate in (Get-Named $window $theme)) { $p = $null; if ($candidate.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern,[ref]$p)) { return $candidate } }; return $null }
        Invoke-Element $item
        $expand.Collapse()
        return
    }
    throw 'Theme selector unavailable'
}
try {
    $startup = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process -FilePath $Executable -PassThru
    $main = Wait-Until { Get-AppWindow $false }
    $null = $process.WaitForInputIdle(5000)
    $startup.Stop()
    $process.Refresh()
    $memoryBefore = @{ privateBytes=$process.PrivateMemorySize64; workingSetBytes=$process.WorkingSet64 }
    $opens = [Collections.Generic.List[double]]::new()
    $window = $null
    for ($i=0; $i -lt $Rounds; $i++) {
        $button = (Get-Named $main '⚙') | Select-Object -First 1
        if (!$button) { throw 'Main settings button unavailable' }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        Invoke-Element $button
        $window = Wait-Until { Get-AppWindow $true }
        $null = $process.WaitForInputIdle(5000)
        $clock.Stop(); $opens.Add($clock.Elapsed.TotalMilliseconds)
        if ($i -lt $Rounds-1) {
            $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
            $null = Wait-Until { !(Get-AppWindow $true) }
        }
    }
    $main.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).SetWindowVisualState([Windows.Automation.WindowVisualState]::Minimized)
    $process.Refresh()
    $memoryAfter = @{ privateBytes=$process.PrivateMemorySize64; workingSetBytes=$process.WorkingSet64 }
    $navigation = [Collections.Generic.List[object]]::new()
    foreach ($page in @('常规','语音识别','翻译服务','音频','外观','网络与代理','高级','关于')) {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        Select-Page $window $page
        $null = $process.WaitForInputIdle(3000)
        $clock.Stop()
        $navigation.Add(@{ page=$page; milliseconds=$clock.Elapsed.TotalMilliseconds })
    }
    foreach ($theme in @('Dark','Light')) {
        Set-Theme $window $theme
        foreach ($page in @('常规','翻译服务','语音识别','外观')) {
            Select-Page $window $page
            Capture-Window $window "$theme-$page"
        }
    }
    $handle = [IntPtr]::new($window.Current.NativeWindowHandle)
    $darkState = 0; $darkResult = [SettingsCaptureNative]::DwmGetWindowAttribute($handle,20,[ref]$darkState,4)
    $files = @(Get-ChildItem -LiteralPath $package -Recurse -File | Where-Object { $_.FullName -notmatch '[\\/]data[\\/]' })
    $sorted = @($opens | Sort-Object)
    $result = [ordered]@{
        executable=$Executable; timestamp=[DateTimeOffset]::Now.ToString('O'); rounds=$Rounds
        methodology='UIAutomation invoke/select through process-scoped native UI, WaitForInputIdle; includes automation and IPC overhead, not pure dispatcher latency. First open is fresh-process, not cold disk cache. Screenshot settle delay excluded.'
        startupToMainMs=$startup.Elapsed.TotalMilliseconds; settingsOpenMs=@($opens); settingsOpenMedianMs=$sorted[[int][Math]::Floor($sorted.Count/2)]
        memoryBeforeSettings=$memoryBefore; memoryAfterSettings=$memoryAfter; navigation=@($navigation)
        windowPhysicalBounds=@{ x=$window.Current.BoundingRectangle.X; y=$window.Current.BoundingRectangle.Y; width=$window.Current.BoundingRectangle.Width; height=$window.Current.BoundingRectangle.Height }
        dpi=[SettingsCaptureNative]::GetDpiForWindow($handle); lastCapturedTheme='Light'; dwmDarkAttribute=@{ hresult=$darkResult; value=$darkState }
        packageBytes=($files | Measure-Object Length -Sum).Sum; packageFileCount=$files.Count
        desktopDllBytes=(Get-Item (Join-Path $package 'antiDBT.dll')).Length
        images='PrintWindow PW_RENDERFULLCONTENT including real caption/chrome; automation capture, not human approval'
    }
    $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'measurements.json') -Encoding utf8
    $result | ConvertTo-Json -Depth 8
} finally {
    if ($process -and !$process.HasExited) {
        $window = Get-AppWindow $true
        if ($window) { try { $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close() } catch {} }
        $main = Get-AppWindow $false
        if ($main) { try { $main.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close() } catch {} }
        if (!$process.WaitForExit(10000)) { $process.Kill() }
    }
    if ($null -ne $existingSettings) { [IO.File]::WriteAllBytes($settingsPath,$existingSettings) }
    elseif (Test-Path $settingsPath) { Remove-Item -LiteralPath $settingsPath }
}
