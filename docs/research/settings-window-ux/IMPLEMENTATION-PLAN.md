# Settings window UX implementation plan

**Goal:** Implement the supplied settings UX specification without changing Phase 5.6 ASR, MT or scheduling logic.
**Baseline:** local audit/phase5.6-final-merge-gate at ebc7e52; initially clean. Independent branch fix/settings-window-ux.
**Architecture:** Unowned single-instance modeless WPF settings window. Explicit opacity-preview and asynchronous-save callbacks replace Owner and DialogResult. Current AppSettings/provider profile formats and encrypted persistence remain unchanged.
**Design:** Retain DesktopTheme palettes, Segoe UI / Microsoft YaHei UI and 13px body type. 760×560 preferred size, monitor WorkArea converted from physical pixels to WPF DIPs, small bounded minimums; fixed 126px left navigation, scrollable right pane, fixed save/cancel footer. No large promotional heading. Provider common fields are service, credentials, model, endpoint and explicit connection/sample testing; capability-dependent advanced controls in closed expanders. Existing fields and all eight pages retained. Chinese, English and Japanese labels.

## Work slices and interfaces
1. SettingsWindow.cs + DesktopTheme.cs: compact layout, monitor bounds, provider advanced groups and cleanup. Introduce constructor optional `Action<double>? previewOpacity = null` and `Func<AppSettings, Task>? saveSettings = null`; `internal bool Saved { get; private set; }`; save awaits callback then marks Saved and closes; failure remains open with sanitized error. `TestSave()` retains result-only behavior for existing contract smoke. On close cancel requests, clear secret controls and draft profiles; Result retains settings only after a save. Preview uses explicit callback, never Owner. Host owns rollback by reapplying current settings theme on close.
2. MainWindow.cs: track settingsWindow, open via Show() without Owner; repeated explicit open activates existing window (restore minimized first). Wire preview and save callbacks; close settings before async main shutdown; rollback preview on canceled close using latest saved settings. Do not disable main topmost preference. Add host lifecycle smoke helpers only following existing conventions.
3. DesktopSmoke.cs + new SettingsWindowUxSmoke.cs: behavior-based checks for compact bounds, pin isolation, single instance, cancel/window close rollback, saved reopen, profiles, dynamic field groups, navigation, resize/footer/scroll structure and cancellation; existing DPAPI tests cover storage. Capture actual WPF images. Add tests before implementation where feasible; first observed red is oversized initial window in artifacts/settings-window-ux/red.
4. Integration: focused desktop build and actual WPF smoke, unified verify-all suite plus additional solution test executables not covered by that script. Distinguish unavailable real-provider/native prerequisites from failures. No real paid network calls.
5. Deliver IMPLEMENTATION-REPORT.md with root causes, files, lifecycle/config compatibility, exact exercised results, manual Alt+Tab/DWM/multimonitor/DPI/input checklist and risks. Publish local Windows Release files only, no push/merge/tag/release.

## Review focus
- Topmost owner propagation and late activation after asynchronous operations.
- Unsaved profile credentials must not mutate original or leak through exceptions/status.
- Endpoint authority changes still clear credentials; model changes clear declarations.
- Close during outstanding diagnostics cannot update disposed/closed UI or retain revealed secrets.
- Main capture and controls stay usable with settings open; cancel restores latest saved opacity.

## Execution
- [x] Inspect local status/history and create branch.
- [x] Run failing compact-size WPF regression before product edits.
- [x] Implement disjoint settings and host slices, parent owns test integration and verification.
- [x] Run focused smoke and all automated suites; review; fix evidence-backed issues.
- [x] Record report and build local Release acceptance executable.

## Completion checkpoint
- Unified suite: 12/12; Debug WPF: 290/290; Quality: 38/38; serial IndependentAcceptance: 12/12; MergeGate: 400/400.
- Final self-contained Release executable launched successfully; packaged WPF smoke: 290/290.
- Normal packaged application also exercised through Windows UIAutomation InvokePattern: Settings opened, Cancel closed it, main remained alive; application then closed. Generated default package settings removed.
- Independent host/layout reviewers' important findings addressed; scoped re-reviews clean.
- Manual desktop focus, actual target DPI modes, multimonitor and human input remain required, as recorded in IMPLEMENTATION-REPORT.md.
- Branch and all source changes preserved locally; no commit, push, merge, tag or remote MCP action.
