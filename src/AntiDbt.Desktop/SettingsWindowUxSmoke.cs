using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AntiDbt.Core;
using AntiDbt.Providers;
using AntiDbt.Windows;

namespace AntiDbt.Desktop;

internal static class SettingsWindowUxSmoke
{
    internal static async Task ProductAsync(Action<string, bool> check)
    {
        var main = new MainWindow(testMode: true) { TestHotkeyConflict = true };
        main.Show();
        try
        {
            await Idle(main);
            var cards = Array.Empty<Button>();
            _ = main.Dispatcher.InvokeAsync(() =>
            {
                var welcome = main.OwnedWindows.Cast<Window>().Single();
                cards = Elements<Button>(welcome).Where(b => b.Tag is SetupPath).ToArray();
                var demo = cards.FirstOrDefault(b => Equals(b.Tag, SetupPath.Demo));
                if (demo == null) welcome.Close();
                else demo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }, DispatcherPriority.ApplicationIdle);
            main.ShowWelcome();
            await Idle(main);
            check("P1.3 welcome has all three paths", cards.Select(c => c.Tag).OfType<SetupPath>().Distinct().Count() == 3);
            var store = main.TestStore;
            var session = store.CurrentSession;
            check("P1.3 demo bypasses credentials", session > 0 && main.TestRunning && main.TestSettingsWindow == null);
            foreach (var mode in new[] { TranslationMode.Fast, TranslationMode.Economy, TranslationMode.Stable })
            {
                var item = main.ContextMenu!.Items.OfType<MenuItem>().SelectMany(m => m.Items.OfType<MenuItem>())
                    .Single(m => Equals(m.Tag, mode));
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Idle(main);
                check($"P1.3 {mode} preserves capture", main.TestSettings.Translation.Mode == mode &&
                    store.CurrentSession == session && main.TestRunning);
            }
            await main.TestStopCaptureAsync();
            await main.ChooseSetupAsync(SetupPath.Local);
            var local = main.TestSettingsWindow!;
            await Idle(local);
            check("P1.3 local preflight and shortcut conflict", local.TestSelectedPage == "语音识别" &&
                local.TestAsr.Id == "SherpaOnnx" && local.TestGuideStatus.Length > 0 && local.TestShortcutStatus.Contains("占用"));
            local.Close();
            await main.ChooseSetupAsync(SetupPath.Cloud);
            var cloud = main.TestSettingsWindow!;
            await Idle(cloud);
            await cloud.TestSaveAsync();
            check("P1.3 cloud rejects missing credentials", cloud.TestSelectedPage == "语音识别" && cloud.TestError.Length > 0);
            cloud.TestAsr.Select("VolcengineAsr2");
            cloud.TestAsr.Set("ApiKey", "fixture");
            await cloud.TestSaveAsync();
            check("P1.3 speech validation leads to translation", cloud.TestSelectedPage == "翻译服务");
            cloud.TestTranslation.Select("OpenAiCompatible");
            cloud.TestTranslation.Set("ApiKey", "fixture");
            cloud.TestTranslation.Set("Model", "fixture");
            cloud.TestBackup("DeepL").Set("ApiKey", "backup-fixture");
            cloud.TestSave();
            check("P1.3 backup credentials isolated", cloud.Result.Translation.Provider == "OpenAiCompatible" &&
                cloud.Result.TranslationProfiles["DeepL"].ApiKey == "backup-fixture" && cloud.Result.Translation.ApiKey == "fixture");
            await cloud.TestSaveAsync();
            check("P1.3 translation validation leads to languages", cloud.TestSelectedPage == "常规");
            cloud.Close();
            main.TestConfigure(LanguageSettings.Select(main.TestSettings, "en", "en"));
            var id = store.BeginSession(false);
            var row = store.ApplySource(id, new("missing", 1, "Hello", true, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"))!;
            store.ApplyTranslationError(id, "missing", 1, "timeout");
            await main.RepairAsync();
            var repaired = store.Snapshot().Single(s => s.SessionId == id);
            check("P1.3 stopped batch preserves timeline", repaired.TranslationText == "Hello" && repaired.TranslationError == null &&
                repaired.TranscriptStart == row.TranscriptStart && repaired.AudioEnd == row.AudioEnd && !main.TestRunning);
        }
        finally { await main.CloseAsync(); }
    }

    static async Task Idle(Window window) => await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    static IEnumerable<T> Elements<T>(DependencyObject root) where T : DependencyObject
    {
        var visited = new HashSet<DependencyObject>();
        foreach (var node in Walk(root, visited)) if (node is T match) yield return match;
    }
    static IEnumerable<DependencyObject> Walk(DependencyObject root, HashSet<DependencyObject> visited)
    {
        if (!visited.Add(root)) yield break;
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var node in Walk(child, visited)) yield return node;
        if (root is Visual)
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var node in Walk(VisualTreeHelper.GetChild(root, i), visited)) yield return node;
    }
    static Button SaveButton(SettingsWindow window) => Elements<Button>(window).Single(x => x.IsDefault);
    static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static async Task UntilAsync(Window window, Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) { deadline.Token.ThrowIfCancellationRequested(); await Idle(window); await Task.Delay(10, deadline.Token); }
    }
    static void Capture(Window window, string path)
    {
        window.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(path); encoder.Save(stream);
    }

    const int GwlExStyle = -20;
    const long WsExTopmost = 0x00000008;
    const uint GwOwner = 4;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", ExactSpelling = true)]
    static extern IntPtr GetWindowLongPtr64(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", ExactSpelling = true)]
    static extern int GetWindowLong32(IntPtr window, int index);
    [DllImport("user32.dll", ExactSpelling = true)]
    static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll", ExactSpelling = true)]
    static extern IntPtr SetActiveWindow(IntPtr window);
    [DllImport("user32.dll", ExactSpelling = true)]
    static extern IntPtr GetActiveWindow();

    static void CheckWindowLevel(Window window, bool topmost, string stage, Action<string, bool> check)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var style = handle == IntPtr.Zero ? 0 : IntPtr.Size == 8
            ? GetWindowLongPtr64(handle, GwlExStyle).ToInt64()
            : GetWindowLong32(handle, GwlExStyle);
        check($"{stage}: WPF topmost remains {topmost}", window.Topmost == topmost);
        check($"{stage}: native WS_EX_TOPMOST remains {topmost}", handle != IntPtr.Zero && ((style & WsExTopmost) != 0) == topmost);
        check($"{stage}: WPF and native owner remain absent", window.Owner is null && handle != IntPtr.Zero && GetWindow(handle, GwOwner) == IntPtr.Zero);
    }

    static async Task ActivateProbeAsync(Window probe, MainWindow caption, SettingsWindow settings, string stage, Action<string, bool> check)
    {
        if (!probe.IsVisible) probe.Show();
        var handle = new WindowInteropHelper(probe).Handle;
        // Foreground activation is subject to the user's foreground-lock policy. Exercise
        // thread-local activation deterministically; real application switching stays manual.
        SetActiveWindow(handle);
        await Idle(probe);
        check($"{stage}: ordinary unowned probe becomes thread-active", GetActiveWindow() == handle);
        CheckWindowLevel(probe, false, $"{stage} probe", check);
        CheckWindowLevel(caption, true, $"{stage} caption", check);
        CheckWindowLevel(settings, false, $"{stage} settings", check);
    }

    internal static async Task RunAsync(MainWindow main, string directory, Action<string, bool> check)
    {
        var before = main.TestSettings;
        check("caption is pinned before settings interaction", main.Topmost && main.TestSettings.Topmost);
        CheckWindowLevel(main, true, "caption before settings", check);
        var probe = new Window { Title = "antiDBT window-level smoke probe", Width = 240, Height = 120 };
        try
        {
            await main.TestApplySettingsResultAsync(before with { Topmost = false });
            await Idle(main);
            check("Topmost=false unpins caption on settings apply", !main.Topmost && !main.TestSettings.Topmost);
            CheckWindowLevel(main, false, "caption after Topmost=false", check);
            await main.TestApplySettingsResultAsync(before);
            await Idle(main);
            check("Topmost=true re-pins caption on settings apply", main.Topmost && main.TestSettings.Topmost);
            await main.TestOpenSettingsAsync();
            var first = main.TestSettingsWindow!;
            await Idle(first);
            CheckWindowLevel(main, true, "caption after settings open", check);
            CheckWindowLevel(first, false, "settings first show", check);
            first.SetCurrentValue(Window.TopmostProperty, true);
            await Idle(first);
            CheckWindowLevel(first, false, "settings policy rejects accidental promotion", check);
            first.SetCurrentValue(Window.TopmostProperty, false);
            await ActivateProbeAsync(probe, main, first, "ordinary window activation after settings open", check);
            await main.TestOpenSettingsAsync();
            check("settings repeated open reuses single modeless instance", ReferenceEquals(first, main.TestSettingsWindow) && main.IsEnabled && first.IsVisible);
            check("settings pin and owner isolated from pinned caption preference", first.Owner is null && !first.Topmost && main.Topmost && main.TestSettings.Topmost);
            CheckWindowLevel(main, true, "caption after singleton reopen", check);
            CheckWindowLevel(first, false, "settings singleton reopen", check);
            main.Hide(); await Idle(first);
            CheckWindowLevel(main, true, "caption hidden", check);
            CheckWindowLevel(first, false, "settings while caption hidden", check);
            check("hiding caption leaves unowned settings visible", first.IsVisible);
            main.Show(); await Idle(main);
            CheckWindowLevel(main, true, "caption shown again", check);
            first.Hide(); await Idle(main);
            CheckWindowLevel(main, true, "caption while settings hidden", check);
            CheckWindowLevel(first, false, "settings hidden", check);
            first.Show(); await Idle(first);
            check("settings show after hide preserves tracked singleton", ReferenceEquals(first, main.TestSettingsWindow) && first.IsVisible && main.IsVisible);
            await ActivateProbeAsync(probe, main, first, "ordinary window activation after hide and show", check);
            first.WindowState = WindowState.Minimized;
            await Idle(first);
            check("settings minimizes without minimizing caption", first.WindowState == WindowState.Minimized && main.WindowState == WindowState.Normal && main.IsVisible);
            CheckWindowLevel(main, true, "caption while settings minimized", check);
            CheckWindowLevel(first, false, "settings minimized independently", check);
            await main.TestOpenSettingsAsync(); await Idle(first);
            check("explicit reopen restores existing minimized settings", ReferenceEquals(first, main.TestSettingsWindow) && first.WindowState == WindowState.Normal);
            CheckWindowLevel(main, true, "caption after settings restore", check);
            CheckWindowLevel(first, false, "settings restored by singleton reopen", check);
            main.WindowState = WindowState.Minimized; await Idle(first);
            check("minimizing caption leaves unowned settings independent", first.WindowState == WindowState.Normal && first.IsVisible && first.Owner is null && !first.Topmost);
            await ActivateProbeAsync(probe, main, first, "ordinary window activation while caption minimized", check);
            var settingsHandle = new WindowInteropHelper(first).Handle;
            SetActiveWindow(settingsHandle); await Idle(first);
            check("settings reactivates independently while caption remains minimized", GetActiveWindow() == settingsHandle && first.WindowState == WindowState.Normal && main.WindowState == WindowState.Minimized);
            CheckWindowLevel(main, true, "caption minimized during independent settings activation", check);
            CheckWindowLevel(first, false, "settings independently reactivated", check);
            main.WindowState = WindowState.Normal; await Idle(main);
            CheckWindowLevel(main, true, "caption restored", check);
            CheckWindowLevel(first, false, "settings after caption restore", check);
            first.TestOpacity(25); await Idle(main);
            check("unowned settings explicit opacity preview reaches main", Math.Abs(((SolidColorBrush)main.Resources["Surface"]).Color.A - 64) <= 1);
            first.TestTranslation.Set("ApiKey", "synthetic-unsaved-key");
            var token = first.TestLifetimeToken;
            first.Close(); await Idle(main);
            check("cancel preserves configuration and rolls back live opacity while caption stays pinned", main.Topmost && main.TestSettings.Topmost && main.TestSettings.BackgroundOpacity == before.BackgroundOpacity && main.TestSettings.Translation.ApiKey == before.Translation.ApiKey && Math.Abs(((SolidColorBrush)main.Resources["Surface"]).Color.A - Math.Max(1, Math.Round(before.BackgroundOpacity * 255))) <= 1);
            check("close releases host reference and cancels settings lifetime", main.TestSettingsWindow is null && token.IsCancellationRequested && !first.Saved);
            CheckWindowLevel(main, true, "caption after settings cancel", check);
            await main.TestOpenSettingsAsync();
            check("closed settings creates fresh draft on reopen", !ReferenceEquals(first, main.TestSettingsWindow) && main.TestSettingsWindow!.TestTranslation.Get("ApiKey") == before.Translation.ApiKey);
            var reopened = main.TestSettingsWindow!;
            await Idle(reopened);
            await ActivateProbeAsync(probe, main, reopened, "ordinary window activation after settings close and reopen", check);
            reopened.TestOpacity(55);
            Click(SaveButton(reopened));
            await UntilAsync(main, () => main.TestSettingsWindow is null);
            check("host modeless save applies opacity without promoting settings or unpinning caption", reopened.Saved && !reopened.Topmost && reopened.Owner is null && main.TestSettings.BackgroundOpacity == .55 && main.TestSettings.Topmost && main.Topmost);
            await main.TestOpenSettingsAsync();
            check("host reopen loads saved opacity", main.TestSettingsWindow!.TestOpacitySlider.Value == 55);
            var concurrentDraft = main.TestSettingsWindow!;
            await Idle(concurrentDraft);
            CheckWindowLevel(main, true, "caption after saved settings reopen", check);
            CheckWindowLevel(concurrentDraft, false, "settings after saved settings reopen", check);
            await main.TestApplySettingsResultAsync(main.TestSettings with { Topmost = false, FontSize = "large", ShowSource = !main.TestSettings.ShowSource });
            var latestSource = main.TestSettings.ShowSource;
            check("concurrent Topmost=false unpins caption while settings stays ordinary", !main.TestSettings.Topmost && !main.Topmost && !concurrentDraft.Topmost && concurrentDraft.Owner is null);
            await Idle(concurrentDraft);
            CheckWindowLevel(main, false, "caption after concurrent Topmost=false apply", check);
            CheckWindowLevel(concurrentDraft, false, "settings after concurrent preference apply", check);
            concurrentDraft.TestOpacity(60);
            Click(SaveButton(concurrentDraft));
            await UntilAsync(main, () => main.TestSettingsWindow is null);
            check("unrelated settings save preserves concurrent Topmost, font and source changes", !main.TestSettings.Topmost && !main.Topmost && main.TestSettings.FontSize == "large" && main.TestSettings.ShowSource == latestSource && main.TestSettings.BackgroundOpacity == .60);
            await main.TestOpenSettingsAsync();
            Click(Elements<Button>(main.TestSettingsWindow).Single(x => x.IsCancel));
            check("cancel button closes the tracked settings window", main.TestSettingsWindow is null);
            await Idle(main);
            CheckWindowLevel(main, false, "caption after settings lifecycle", check);
        }
        finally { probe.Close(); main.TestSettingsWindow?.Close(); main.TestConfigure(before); main.WindowState = WindowState.Normal; if (!main.IsVisible) main.Show(); }

        foreach (var language in new[] { "zh-Hans", "en", "ja" })
        {
            var window = new SettingsWindow(before with { UiLanguage = language });
            window.Show(); await Idle(window);
            CheckWindowLevel(window, false, $"settings {language} standalone show", check);
            try
            {
                check($"settings {language} opens as an independent ordinary window", window.Owner is null && !window.Topmost && window.IsVisible && window.ActualWidth > 0 && window.ActualHeight > 0);
                foreach (var page in new[] { "常规", "语音识别", "翻译服务", "音频", "外观", "网络与代理", "高级", "关于" })
                {
                    window.TestPage(page); await Idle(window);
                    check($"settings {language} navigation selects {page}", window.TestSelectedPage == page && window.TestScroller.IsVisible && window.TestScroller.ViewportHeight > 0);
                }
                window.TestPage("翻译服务");
                var editor = window.TestTranslation;
                foreach (var descriptor in ProviderDescriptors.Translation)
                {
                    editor.Select(descriptor.Id);
                    check($"settings MT {descriptor.Id} retains all supported fields", descriptor.Fields.Where(x => x.Key != "Language").All(x => editor.Get(x.Key) is not null));
                    if (descriptor.Id == "DeepL")
                    {
                        bool unsupported = false; try { editor.Get("Model"); } catch (KeyNotFoundException) { unsupported = true; }
                        check("DeepL does not expose unsupported model field", unsupported);
                    }
                }
                foreach (var descriptor in ProviderDescriptors.Asr)
                {
                    window.TestAsr.Select(descriptor.Id);
                    check($"settings ASR {descriptor.Id} retains all supported fields", descriptor.Fields.Where(x => x.Key != "Language").All(x => window.TestAsr.Get(x.Key) is not null));
                }
                editor.Select("OpenAiCompatible");
                await Idle(window);
                var expanders = Elements<Expander>(window).ToArray();
                check($"settings {language} advanced configuration initially collapsed", expanders.Length >= 2 && expanders.All(x => !x.IsExpanded));
                editor.Set("Model", "ux-draft-model"); editor.Set("ApiKey", "synthetic-ux-key"); editor.Set("modelLanguages", "en,ja");
                editor.Select("DeepL"); editor.Set("ApiKey", "synthetic-deepl-draft"); editor.Select("OpenAiCompatible");
                check("unsaved provider switch preserves model language and isolated keys", editor.Get("Model") == "ux-draft-model" && editor.Get("ApiKey") == "synthetic-ux-key" && editor.Get("modelLanguages") == "en,ja");
                editor.ToggleSecret("ApiKey");
                check("credential remains masked except explicit reveal", editor.IsSecret("ApiKey") && editor.VisibleSecret("ApiKey") == "synthetic-ux-key");
                editor.HideSecrets();
                Capture(window, Path.Combine(directory, $"settings-ux-{language}-common.png"));
                foreach (var expander in expanders) expander.IsExpanded = true;
                window.Width = 540; window.Height = 360; await Idle(window);
                await Task.Delay(350);
                await Idle(window);
                check($"P1.3 {language} compact navigation frees form width", !window.TestNavigation.IsPaneOpen &&
                    window.TestScroller.ActualWidth >= window.ActualWidth - 90);
                var rows = Elements<SettingsFieldRow>(window.TestScroller).Where(r => r.IsVisible).ToArray();
                check($"P1.3 {language} small window labels fit", rows.Length > 0 &&
                    window.TestScroller.ExtentWidth <= window.TestScroller.ViewportWidth + 1 && rows.All(r =>
                    {
                        if (r.Child is not StackPanel p || p.Children[0] is not TextBlock label || label.ActualWidth <= 0) return false;
                        var probe = new TextBlock { Text = label.Text, TextWrapping = TextWrapping.Wrap, FontSize = label.FontSize,
                            FontFamily = label.FontFamily, FontWeight = label.FontWeight };
                        probe.Measure(new Size(label.ActualWidth, double.PositiveInfinity));
                        return label.TextWrapping == TextWrapping.Wrap && label.ActualHeight + 2 >= probe.DesiredSize.Height;
                    }));
                var save = SaveButton(window); var point = save.TranslatePoint(new Point(0, 0), window);
                var navigation = window.TestNavigation;
                var navBefore = navigation.TranslatePoint(new Point(0, 0), window);
                check($"settings {language} resize keeps footer and inner scroll usable", point.Y >= 0 && point.Y + save.ActualHeight <= window.ActualHeight && save.ActualWidth > 0 && window.TestScroller.ScrollableHeight > 0 && window.TestScroller.ViewportWidth > 100);
                window.TestScroller.ScrollToBottom(); await Idle(window);
                check($"settings {language} navigation fixed while content scrolls", navigation.TranslatePoint(new Point(0, 0), window) == navBefore && window.TestScroller.VerticalOffset > 0);
                Capture(window, Path.Combine(directory, $"settings-ux-{language}-small-advanced.png"));
                window.Width = 820; window.Height = 600; window.TestScroller.ScrollToTop(); await Idle(window);
                Capture(window, Path.Combine(directory, $"settings-ux-{language}-advanced.png"));
            }
            finally { window.Close(); }
        }
        UiText.CurrentLanguage = before.UiLanguage;
        await SaveRoundTripAsync(before, directory, check);
        await CancelDiagnosticAsync(before, check);
        await SaveDuringCaptureAsync(before, check, cancelWhileStopping: true);
        await SaveDuringCaptureAsync(before, check, cancelWhileStopping: false);
        var committing = new SettingsWindow(before);
        committing.Show(); await Idle(committing);
        check("settings accepts commit only while live", committing.BeginCommit());
        committing.Close();
        check("storage commit defers close and rollback", committing.IsVisible && !committing.Saved);
        committing.EndCommit(); committing.Close();
        check("close works after storage commit completes", !committing.IsVisible && !committing.BeginCommit());

        var shutdownMain = new MainWindow(testMode: true);
        check("new caption is pinned immediately at construction", shutdownMain.Topmost && shutdownMain.TestSettings.Topmost);
        shutdownMain.Show(); await Idle(shutdownMain);
        check("caption remains pinned after initialization", shutdownMain.Topmost && shutdownMain.TestSettings.Topmost);
        CheckWindowLevel(shutdownMain, true, "new caption after initialization", check);
        await shutdownMain.TestOpenSettingsAsync();
        var shutdownSettings = shutdownMain.TestSettingsWindow!;
        await Idle(shutdownSettings);
        CheckWindowLevel(shutdownMain, true, "shutdown caption with settings open", check);
        CheckWindowLevel(shutdownSettings, false, "shutdown settings", check);
        var shutdownToken = shutdownSettings.TestLifetimeToken;
        shutdownSettings.BeginCommit();
        await shutdownMain.CloseAsync();
        check("main shutdown closes unowned settings and cancels diagnostics lifetime", !shutdownSettings.IsVisible && shutdownToken.IsCancellationRequested && shutdownMain.TestSettingsWindow is null);
        UiText.CurrentLanguage = before.UiLanguage;
    }

    static async Task SaveRoundTripAsync(AppSettings before, string directory, Action<string, bool> check)
    {
        var path = Path.Combine(Path.GetFullPath(directory), "temporary-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        SettingsWindow? window = null;
        try
        {
            var store = new SettingsStore(path);
            await store.SaveAsync(before);
            var diskBefore = await File.ReadAllTextAsync(Path.Combine(path, "settings.json"));
            var pending = new SettingsWindow(before, saveSettings: value => store.SaveAsync(value));
            pending.Show(); pending.TestTranslation.Set("ApiKey", "synthetic-canceled-storage-key"); pending.Close();
            check("cancel never persists draft changes", diskBefore == await File.ReadAllTextAsync(Path.Combine(path, "settings.json")));
            window = new SettingsWindow(before, saveSettings: value => store.SaveAsync(value));
            window.Show(); await Idle(window);
            var editor = window.TestTranslation;
            editor.Select("OpenAiCompatible"); editor.Set("Model", "ux-saved-model"); editor.Set("ApiKey", "synthetic-saved-key"); editor.Set("modelLanguages", "en,ja");
            window.TestLanguage("en", "ja"); window.TestOpacity(65); window.TestTheme("Light");
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            Click(SaveButton(window)); await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check("modeless Save closes with accepted result", window.Saved && !window.IsVisible && window.Result.Translation.Model == "ux-saved-model");
            var loaded = await store.LoadAsync();
            var text = await File.ReadAllTextAsync(Path.Combine(path, "settings.json"));
            check("settings disk roundtrip preserves model languages theme opacity and encrypted key", loaded.Translation.ApiKey == "synthetic-saved-key" && loaded.Translation.Options["modelLanguages"] == "en,ja" && loaded.Theme == "Light" && loaded.BackgroundOpacity == .65 && loaded.TargetLanguage == "ja" && !text.Contains("synthetic-saved-key"));
            var reopened = new SettingsWindow(loaded);
            check("saved configuration reopens without loss or plaintext reveal", reopened.TestTranslation.Get("Model") == "ux-saved-model" && reopened.TestTranslation.Get("ApiKey") == "synthetic-saved-key" && reopened.TestTranslation.VisibleSecret("ApiKey") == "");
            reopened.Close();
            window = new SettingsWindow(before, saveSettings: _ => Task.FromException(new IOException("synthetic-secret-must-not-leak")));
            window.Show(); Click(SaveButton(window)); await Idle(window);
            check("save failure remains open without exposing exception secrets", window.IsVisible && !window.Saved && !Elements<TextBlock>(window).Any(x => x.Text.Contains("synthetic-secret-must-not-leak")));
        }
        finally { window?.Close(); Directory.Delete(path, true); }
    }

    static async Task CancelDiagnosticAsync(AppSettings before, Action<string, bool> check)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var config = ProviderDescriptors.DefaultTranslation("OpenAiCompatible") with
        { Endpoint = $"http://127.0.0.1:{port}/v1", ApiKey = "synthetic-loopback-only", Model = "ux-model", Options = new() { ["allowLocalHttp"] = "true" } };
        var window = new SettingsWindow(before with { Translation = config });
        window.Show(); window.TestPage("翻译服务"); await Idle(window);
        try
        {
            var button = Elements<Button>(window.TestTranslation.Panel).Single(x => Equals(x.Content, UiText.BtnTestConnectionSample));
            var accepted = listener.AcceptTcpClientAsync();
            Click(button);
            using var client = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
            var stream = client.GetStream();
            var header = new List<byte>();
            var singleByte = new byte[1];
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (header.Count < 4 || header[^4] != 13 || header[^3] != 10 || header[^2] != 13 || header[^1] != 10)
            {
                if (await stream.ReadAsync(singleByte, deadline.Token) == 0) throw new IOException("Diagnostic disconnected before request headers");
                header.Add(singleByte[0]);
            }
            var token = window.TestLifetimeToken;
            window.Close();
            var disconnected = await stream.ReadAsync(singleByte, deadline.Token) == 0;
            check("closing settings cancels real pending loopback diagnostic before response", token.IsCancellationRequested && disconnected && !window.IsVisible);
            check("close scrubs credential controls and revealed views", window.TestTranslation.Get("ApiKey") == "" && window.TestTranslation.VisibleSecret("ApiKey") == "");
        }
        finally { window.Close(); listener.Stop(); }
    }

    static async Task SaveDuringCaptureAsync(AppSettings before, Action<string, bool> check, bool cancelWhileStopping)
    {
        var main = new MainWindow(testMode: true);
        main.Show(); await Idle(main);
        var original = LanguageSettings.Select(before, "en", "en");
        original = original with { Asr = ProviderDescriptors.DefaultAsr("GroqWhisper") with { ApiKey = "synthetic-local-fixture", Language = "en" } };
        main.TestConfigure(original);
        ControlledAudio? first = null, second = null;
        int starts = 0;
        main.TestPipelineFactory = (settings, store) =>
        {
            var audio = new ControlledAudio(blockStop: starts == 0 && cancelWhileStopping, blockStart: starts == 1 && !cancelWhileStopping);
            if (starts++ == 0) first = audio; else second = audio;
            return new CaptionPipeline(audio, new DemoAsrProvider(), new DemoTranslationProvider(), settings, store);
        };
        try
        {
            await main.TestStartAsync();
            check("controlled settings scenario begins with active capture", main.TestRunning && first is not null);
            await main.TestOpenSettingsAsync();
            var draft = main.TestSettingsWindow!;
            draft.TestTranslation.Select(original.Translation.Provider == "DeepL" ? "AzureTranslator" : "DeepL");
            draft.TestTranslation.Set("ApiKey", "synthetic-new-profile");
            draft.TestOpacity(35);
            var save = draft.TestSaveAsync();
            if (cancelWhileStopping)
            {
                await first!.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                draft.Close();
                first.ReleaseStop.TrySetResult();
                await save.WaitAsync(TimeSpan.FromSeconds(5));
                check("cancel during capture stop restores previous capture without saving draft", main.TestRunning && starts == 2 && main.TestSettings.Translation.Provider == original.Translation.Provider && main.TestSettings.BackgroundOpacity == original.BackgroundOpacity && !draft.Saved);
            }
            else
            {
                await UntilAsync(main, () => second is not null);
                await second!.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await save.WaitAsync(TimeSpan.FromSeconds(5));
                check("save commits and closes before asynchronous audio readiness without losing saved opacity", draft.Saved && !draft.IsVisible && main.TestRunning && main.TestSettings.BackgroundOpacity == .35 && Math.Abs(((SolidColorBrush)main.Resources["Surface"]).Color.A - 89) <= 1);
                second.ReleaseStart.TrySetResult();
            }
        }
        finally
        {
            first?.ReleaseStop.TrySetResult(); second?.ReleaseStart.TrySetResult();
            main.TestSettingsWindow?.ForceClose(); await main.CloseAsync();
        }
    }

    sealed class ControlledAudio : IAudioSource
    {
        readonly DemoAudioSource inner = new();
        internal TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ControlledAudio(bool blockStop, bool blockStart)
        {
            if (!blockStop) ReleaseStop.SetResult();
            if (!blockStart) ReleaseStart.SetResult();
        }
        public string Name => "Controlled local settings fixture";
        public async Task StartAsync(CancellationToken token) { StartEntered.TrySetResult(); await ReleaseStart.Task.WaitAsync(token); await inner.StartAsync(token); }
        public IAsyncEnumerable<AudioChunk> ReadChunksAsync(CancellationToken token) => inner.ReadChunksAsync(token);
        public async Task StopAsync(CancellationToken token) { StopEntered.TrySetResult(); await ReleaseStop.Task.WaitAsync(token); await inner.StopAsync(token); }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
