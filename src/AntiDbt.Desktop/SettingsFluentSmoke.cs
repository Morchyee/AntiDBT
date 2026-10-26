using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using AntiDbt.Core;
using AntiDbt.Providers;
using AntiDbt.Windows;

namespace AntiDbt.Desktop;

internal static class SettingsFluentSmoke
{
    static async Task Idle(Window window) => await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    internal static async Task RunAsync(MainWindow main, string directory, Action<string, bool> check)
    {
        var mainSurface = main.Resources["Surface"];
        var mainInk = main.Resources["Ink"];
        var window = new SettingsWindow(main.TestSettings);
        window.Show(); await Idle(window);
        try
        {
            var chrome = WindowChrome.GetWindowChrome(window);
            check("Fluent window uses real resizable nontransparent WindowChrome", window.ExtendsContentIntoTitleBar && !window.AllowsTransparency && chrome is not null && chrome.ResizeBorderThickness.Left > 0);
            check("Fluent titlebar exposes actual minimize maximize and close parts", new[] { "PART_MinimizeButton", "PART_MaximizeButton", "PART_CloseButton" }.All(name => window.TestTitleBar.Template.FindName(name, window.TestTitleBar) is FrameworkElement { IsVisible: true }));
            var translationItem = (SettingsNavigationItem)window.TestNavigation.MenuItems[2]!;
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(translationItem)!;
            var invoke = (System.Windows.Automation.Provider.IInvokeProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke);
            invoke.Invoke(); await Idle(window);
            check("Fluent navigation activates the real page through accessible InvokePattern", window.TestSelectedPage == "翻译服务" && window.TestScroller.IsVisible);
            var dictionaries = window.Resources.MergedDictionaries.ToArray();
            foreach (var theme in new[] { "Dark", "Light", "Dark", "Light" })
            {
                window.TestTheme(theme); await Idle(window);
                int hr = DwmGetWindowAttribute(new WindowInteropHelper(window).Handle, 20, out int dark, sizeof(int));
                check($"{theme} updates this HWND DWM dark mode", hr == 0 && dark == (theme == "Dark" ? 1 : 0));
                check($"{theme} retains local resource dictionary instances", dictionaries.SequenceEqual(window.Resources.MergedDictionaries));
                check($"{theme} does not mutate caption window resources", ReferenceEquals(mainSurface, main.Resources["Surface"]) && ReferenceEquals(mainInk, main.Resources["Ink"]));
                window.TestPage("常规"); await Idle(window);
                var title = ((Panel)window.TestScroller.Content).Children.OfType<TextBlock>().First();
                var foreground = ((SolidColorBrush)title.Foreground).Color;
                check($"{theme} navigation content resolves matching Fluent foreground", theme == "Dark" ? foreground.R > 180 : foreground.R < 100);
                var background = ((SolidColorBrush)window.Background).Color;
                check($"{theme} rebinds window background after Fluent source initialization", theme == "Dark" ? background.R < 70 : background.R > 230);
            }
            foreach (double scale in new[] { 1d, 1.25, 1.5, 2d })
            {
                // Exercise DIP budgets at common scale factors, not a claim that OS DPI was changed.
                window.Width = Math.Min(820, 1366 / scale); window.Height = Math.Min(600, 728 / scale);
                window.TestPage("翻译服务"); await Idle(window);
                check($"DPI budget {scale * 100:0}% keeps content and titlebar allocated", window.TestScroller.ViewportWidth > 250 && window.TestScroller.ViewportHeight > 150 && window.TestTitleBar.ActualWidth <= window.ActualWidth);
                check($"DPI budget {scale * 100:0}% uses appropriate navigation density", window.TestNavigation.IsPaneOpen == (window.ActualWidth >= 700));
            }
            window.Width = 820; window.Height = 600;
            window.WindowState = WindowState.Maximized; await Idle(window);
            check("Fluent window accepts maximize state", window.WindowState == WindowState.Maximized);
            window.WindowState = WindowState.Normal; await Idle(window);
            check("Fluent window restores with visible caption controls", window.WindowState == WindowState.Normal && window.TestTitleBar.IsVisible);
        }
        finally { window.Close(); }
        await FieldsRoundTripAsync(main.TestSettings, directory, check);
    }

    static async Task FieldsRoundTripAsync(AppSettings settings, string directory, Action<string, bool> check)
    {
        var expected = new Dictionary<(bool Asr, string Id, string Field), string>();
        var window = new SettingsWindow(settings);
        var temporary = Path.Combine(Path.GetFullPath(directory), "fluent-field-roundtrip-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (bool asr in new[] { true, false })
            {
                var editor = asr ? window.TestAsr : window.TestTranslation;
                foreach (var descriptor in asr ? ProviderDescriptors.Asr : ProviderDescriptors.Translation)
                {
                    editor.Select(descriptor.Id);
                    foreach (var field in descriptor.Fields.Where(f => f.Key is "Endpoint" or "Model"))
                    {
                        string value = field.Key == "Endpoint" ? editor.Get(field.Key).TrimEnd('/') + "/settings-smoke" : "synthetic-model";
                        editor.Set(field.Key, value); expected[(asr, descriptor.Id, field.Key)] = value;
                    }
                    foreach (var field in descriptor.Fields.Where(f => f.Key is not ("Endpoint" or "Model" or "Language")))
                    {
                        var old = editor.Get(field.Key);
                        string value = field.Secret ? "synthetic-field-" + descriptor.Id + "-" + field.Key
                            : field.Choices is { Length: > 0 } ? field.Choices.Last()
                            : int.TryParse(old, out int integer) ? (integer + 1).ToString(CultureInfo.InvariantCulture)
                            : double.TryParse(old, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? (number + .1).ToString(CultureInfo.InvariantCulture)
                            : "synthetic-field-" + field.Key;
                        editor.Set(field.Key, value); expected[(asr, descriptor.Id, field.Key)] = value;
                    }
                    editor.Snapshot();
                }
            }
            window.TestLanguage("en", "ja"); window.TestTheme("Light"); window.TestOpacity(70); window.TestSave();
            var store = new SettingsStore(temporary);
            await store.SaveAsync(window.Result);
            var loaded = await store.LoadAsync();
            foreach (var ((asr, id, field), expectedValue) in expected)
            {
                string actual;
                if (asr)
                {
                    var c = loaded.AsrProfiles[id]; actual = Value(field, c.ApiKey, c.Endpoint, c.Model, c.Options, c.Secrets);
                }
                else
                {
                    var c = loaded.TranslationProfiles[id]; actual = Value(field, c.ApiKey, c.Endpoint, c.Model, c.Options, c.Secrets);
                }
                check($"Fluent edited {(asr ? "ASR" : "MT")} {id}/{field} survives encrypted persistence", actual == expectedValue);
            }
            var disk = await File.ReadAllTextAsync(Path.Combine(temporary, "settings.json"));
            check("Fluent full field roundtrip stores no synthetic secret plaintext", !disk.Contains("synthetic-field-VolcengineAsr2-ApiKey", StringComparison.Ordinal) && !disk.Contains("synthetic-field-GoogleCloudSpeech-serviceAccountJson", StringComparison.Ordinal));
            check("Fluent field roundtrip keeps global language theme and opacity", loaded.SourceLanguage == "en" && loaded.TargetLanguage == "ja" && loaded.Theme == "Light" && loaded.BackgroundOpacity == .7);
        }
        finally { window.Close(); if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
    }
    static string Value(string field, string key, string endpoint, string model, Dictionary<string, string> options, Dictionary<string, string> secrets) => field switch
    {
        "ApiKey" => key, "Endpoint" => endpoint, "Model" => model,
        _ => secrets.TryGetValue(field, out var secret) ? secret : options.GetValueOrDefault(field, "")
    };
}
