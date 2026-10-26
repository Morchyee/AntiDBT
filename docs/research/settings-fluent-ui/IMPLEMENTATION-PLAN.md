# antiDBT Settings Fluent UI implementation plan

**Goal:** Replace the settings visual structure with native WPF UI FluentWindow, TitleBar, icon navigation and setting rows, preserving every existing configuration and modeless lifecycle behavior.
**Baseline:** prior local UX work safely committed as 58fae24 on fix/settings-window-ux; new branch refactor/settings-fluent-ui. User explicitly authorizes direct execution and local preservation commits, not remote operations.
**Technology:** WPF-UI 4.3.0 official NuGet package, net10.0-windows7.0 assets plus WPF-UI.Abstractions 4.3.0, MIT. No browser/native runtime added. No engine/config-storage changes.

## Design
- 820×600 DIP preferred size bounded by current monitor WorkArea/DPI; responsive icon-only navigation at narrow width. Window chrome uses FluentWindow+TitleBar with native resize/caption interaction and DWM dark-state updates, not a painted overlay over a native titlebar.
- Local settings-only ThemesDictionary + ControlsDictionary; never globally ApplicationThemeManager.Apply because its documented implementation also changes Application.MainWindow background. Explicitly update this settings HWND's DWM state. No Mica/blur/transition animation: predictable low-cost opaque layered surfaces.
- Fluent surfaces use stock WPF UI dark/light tokens: restrained graphite #202020 / surface #2B2B2B / text #F3F3F3 / muted #BDBDBD; light #F3F3F3 / surface #FBFBFB / text #1A1A1A, accent from Fluent resources. Segoe UI Variable/Segoe UI with CJK fallbacks; 13px controls, 14px labels, 24px page heading; spacing 4/8/12/16/24.
- Left NavigationView uses matching SymbolIcons, a short settings heading and separate About footer; selected accent marker. Right page uses a section title and description followed by horizontal setting rows (label/help left, bounded control right), not full-width stacked labels. Language controls form a paired grid; booleans ToggleSwitch; Provider credentials/model/endpoint bounded-width controls; advanced configurations remain collapsed.
- Footer fixed outside scrolling; status left, Cancel/Save right. Main opacity preview, drafts, endpoint isolation, asynchronous cancellation, commit guard and single instance unchanged.

## Independent file slices
1. Parent: SettingsWindow.cs becomes partial FluentWindow, creates all page rows/provider fields and binds existing events; new SettingsShell.cs handles titlebar/navigation/footer responsive presentation. Parent owns package reference and regression smoke migration.
2. Theme slice: new SettingsFluentTheme.cs owns local theme/control dictionaries, scoped tokens, DWM integration; DesktopTheme.Apply short-circuits settings to it and removes obsolete settings-only handcrafted templates. API `internal static void Apply(SettingsWindow window,string theme)`; preserve legacy Ink/Muted/Surface/Card/Stroke/Accent resources used by existing helpers/tests as mapped Fluent tokens. No engine or main theme mutation.
3. Measurement slice: new scripts/measure-settings-ui.ps1 launches an explicit executable via UIAutomation, records package bytes/private memory/working set/open/navigation round trips and screenshots including real window chrome; use same harness before/after. Baseline executable publish/settings-window-ux-win-x64/antiDBT.exe, output docs/research/settings-fluent-ui/evidence/before. Final path publish/settings-fluent-ui-win-x64/antiDBT.exe, output evidence/after. No real credentials/network provider tests. Preserve and restore package test data; do not touch user data.
4. Parent: adapt existing DesktopSmoke/SettingsWindowUxSmoke/Phase4DesktopSmoke structural expectations to new controls, add theme/chrome/DPI workarea and field edit/save tests. Keep behavior tests, remove obsolete old-layout-size assertions rather than pin incidental visuals.
5. Integration: targeted WPF regression, full scripts/verify-all.ps1 plus Quality.Tests, serial IndependentAcceptance and MergeGate 100 repeats. Publish local self-contained win-x64 Release. Capture deep/light, general/translation/advanced/narrow zh/en/ja surfaces. Actual DWM color, Alt+Tab, Snap layouts and monitor DPI/human interactions remain manually verified; label screenshot/render transforms separately.

## Review focus
- Local theme switch cannot mutate subtitle theme/opacity or leak event subscriptions.
- Navigation must reuse pages, avoid horizontal overflow and retain keyboard focus/accessibility.
- Password controls/drafts/Endpoint-bound credentials and model declarations retain semantics.
- TitleBar real caption buttons, resize border and native Snap hit testing, no AllowsTransparency.
- Cancel/commit/shutdown races remain protected by prior lifecycle implementation.

## Verification and delivery
- Add a failing Fluent/chrome acceptance assertion to existing WPF smoke before product cutover.
- Record observed timings with exact measurement definitions; do not claim improvements from unmeasured assumptions.
- Keep all dependencies pinned, include WPF UI MIT license and third-party notices in local package.
- Deliver IMPLEMENTATION-REPORT.md with links to real screenshots and raw measurements; no fabricated human acceptance.
