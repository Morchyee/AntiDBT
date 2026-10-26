using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AntiDbt.Core;
using AntiDbt.Providers;
using AntiDbt.Windows;

namespace AntiDbt.Desktop;

internal static class SettingsWindowUxSmoke
{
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

    internal static async Task RunAsync(MainWindow main, string directory, Action<string, bool> check)
    {
        var before = main.TestSettings;
        var previousTopmost = main.Topmost;
        try
        {
            main.TestConfigure(before with { Topmost = true }); main.Topmost = true;
            await main.TestOpenSettingsAsync();
            var first = main.TestSettingsWindow!;
            await Idle(first);
            await main.TestOpenSettingsAsync();
            check("settings repeated open reuses single modeless instance", ReferenceEquals(first, main.TestSettingsWindow) && main.IsEnabled && first.IsVisible);
            check("settings pin and owner isolated from pinned caption preference", first.Owner is null && !first.Topmost && main.Topmost && main.TestSettings.Topmost);
            first.WindowState = WindowState.Minimized;
            await main.TestOpenSettingsAsync(); await Idle(first);
            check("explicit reopen restores existing minimized settings", ReferenceEquals(first, main.TestSettingsWindow) && first.WindowState == WindowState.Normal);
            first.TestOpacity(25); await Idle(main);
            check("unowned settings explicit opacity preview reaches main", Math.Abs(((SolidColorBrush)main.Resources["Surface"]).Color.A - 64) <= 1);
            first.TestTranslation.Set("ApiKey", "synthetic-unsaved-key");
            var token = first.TestLifetimeToken;
            first.Close(); await Idle(main);
            check("cancel preserves configuration and rolls back live opacity", main.TestSettings.BackgroundOpacity == before.BackgroundOpacity && main.TestSettings.Translation.ApiKey == before.Translation.ApiKey && Math.Abs(((SolidColorBrush)main.Resources["Surface"]).Color.A - Math.Max(1, Math.Round(before.BackgroundOpacity * 255))) <= 1);
            check("close releases host reference and cancels settings lifetime", main.TestSettingsWindow is null && token.IsCancellationRequested && !first.Saved);
            await main.TestOpenSettingsAsync();
            check("closed settings creates fresh draft on reopen", !ReferenceEquals(first, main.TestSettingsWindow) && main.TestSettingsWindow!.TestTranslation.Get("ApiKey") == before.Translation.ApiKey);
            var reopened = main.TestSettingsWindow!;
            reopened.TestOpacity(55);
            Click(SaveButton(reopened));
            await UntilAsync(main, () => main.TestSettingsWindow is null);
            check("host modeless save applies opacity without disabling caption topmost", reopened.Saved && main.TestSettings.BackgroundOpacity == .55 && main.TestSettings.Topmost && main.Topmost);
            await main.TestOpenSettingsAsync();
            check("host reopen loads saved opacity", main.TestSettingsWindow!.TestOpacitySlider.Value == 55);
            var concurrentDraft = main.TestSettingsWindow!;
            await main.TestApplySettingsResultAsync(main.TestSettings with { Topmost = false, FontSize = "large", ShowSource = !main.TestSettings.ShowSource });
            var latestSource = main.TestSettings.ShowSource;
            concurrentDraft.TestOpacity(60);
            Click(SaveButton(concurrentDraft));
            await UntilAsync(main, () => main.TestSettingsWindow is null);
            check("unrelated settings save preserves concurrent host pin font and source changes", !main.TestSettings.Topmost && !main.Topmost && main.TestSettings.FontSize == "large" && main.TestSettings.ShowSource == latestSource && main.TestSettings.BackgroundOpacity == .60);
            await main.TestOpenSettingsAsync();
            Click(Elements<Button>(main.TestSettingsWindow).Single(x => x.IsCancel));
            check("cancel button closes the tracked settings window", main.TestSettingsWindow is null);
        }
        finally { main.TestSettingsWindow?.Close(); main.TestConfigure(before); main.Topmost = previousTopmost; }

        foreach (var language in new[] { "zh-Hans", "en", "ja" })
        {
            var window = new SettingsWindow(before with { UiLanguage = language });
            window.Show(); await Idle(window);
            try
            {
                check($"settings {language} bounded initial window", window.Width <= 820 && window.Height <= 600 && window.ActualWidth > 0 && window.ActualHeight > 0);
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
        shutdownMain.Show(); await Idle(shutdownMain);
        await shutdownMain.TestOpenSettingsAsync();
        var shutdownSettings = shutdownMain.TestSettingsWindow!;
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
