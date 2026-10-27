using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rectangle = System.Windows.Shapes.Rectangle;
using System.Windows.Shell;
using System.Windows.Threading;
using AntiDbt.Core;
using AntiDbt.Providers;
using AntiDbt.Windows;
using Ui = Wpf.Ui.Controls;

namespace AntiDbt.Desktop;

internal static class SettingsFluentSmoke
{
    static async Task Idle(Window window) => await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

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
            await PaletteStatesAsync(window, check);
            foreach (var theme in new[] { "Dark", "Light", "Dark", "Light" })
            {
                window.TestTheme(theme); await Idle(window);
                check($"{theme} does not mutate caption window resources", ReferenceEquals(mainSurface, main.Resources["Surface"]) && ReferenceEquals(mainInk, main.Resources["Ink"]));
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

    static async Task PaletteStatesAsync(SettingsWindow window, Action<string, bool> check)
    {
        // High contrast deliberately uses the OS palette rather than the fixed neutral colors.
        if (SystemParameters.HighContrast)
        {
            check("High contrast settings retain the OS window surface", ColorIs(window.Background, SystemColors.WindowColor));
            return;
        }

        var surface = Color.FromRgb(0xF3, 0xF4, 0xF6);
        var card = Color.FromRgb(0xFA, 0xFA, 0xFB);
        var selected = Color.FromRgb(0xE1, 0xE4, 0xE8);
        var ink = Color.FromRgb(0x30, 0x34, 0x3A);
        var accent = Color.FromRgb(0x59, 0x61, 0x6B);
        var hwnd = new WindowInteropHelper(window).Handle;
        check("Settings render an opaque light surface without a native backdrop",
            window.WindowBackdropType == Ui.WindowBackdropType.None && window.Opacity == 1 &&
            ColorIs(window.Background, surface) && HwndSource.FromHwnd(hwnd)?.CompositionTarget.BackgroundColor == surface);

        window.TestPage("常规"); await Idle(window);
        var navigation = (SettingsNavigationItem)window.TestNavigation.MenuItems[0]!;
        var navigationBorder = Part<Border>(navigation, "MainBorder");
        var indicator = Part<Rectangle>(navigation, "ActiveRectangle");
        check("Active navigation renders a neutral selected row and indicator",
            navigation.IsActive && ColorIs(navigationBorder.Background, selected) && ColorIs(indicator.Fill, accent));
        SetState(navigationBorder, typeof(UIElement), "IsMouseOverPropertyKey", true);
        check("Navigation hover renders a neutral row", ColorIs(navigationBorder.Background, selected));
        SetState(navigationBorder, typeof(UIElement), "IsMouseOverPropertyKey", false);

        var save = Walk(window).OfType<Ui.Button>().Single(button => button.IsDefault);
        var saveBorder = Part<Border>(save, "ContentBorder");
        check("Primary action renders the specified grey fill and white text",
            ColorIs(saveBorder.Background, accent) && ColorIs(save.Foreground, Colors.White));
        SetState(save, typeof(UIElement), "IsMouseOverPropertyKey", true);
        check("Primary action hover renders a neutral fill", Neutral(saveBorder.Background) && !ColorIs(saveBorder.Background, accent));
        SetState(save, typeof(ButtonBase), "IsPressedPropertyKey", true);
        await Idle(window);
        check("Primary action pressed state renders neutral fill and white text",
            Neutral(saveBorder.Background) && ColorIs(save.Foreground, Colors.White));
        SetState(save, typeof(ButtonBase), "IsPressedPropertyKey", false);
        SetState(save, typeof(UIElement), "IsMouseOverPropertyKey", false);
        save.IsEnabled = false;
        await Idle(window);
        check("Disabled primary action remains neutral", Neutral(saveBorder.Background) && Neutral(save.Foreground));
        save.IsEnabled = true;

        var toggle = Walk(window.TestScroller).OfType<Ui.ToggleSwitch>().First();
        bool? wasChecked = toggle.IsChecked;
        toggle.IsChecked = true;
        await Idle(window);
        check("Enabled toggle renders neutral on fill and white knob",
            ColorIs(Part<Rectangle>(toggle, "ActiveToggleRectangle").Fill, accent) &&
            ColorIs(Part<Rectangle>(toggle, "ActiveToggleEllipse").Fill, Colors.White));
        SetState(toggle, typeof(UIElement), "IsMouseOverPropertyKey", true);
        SetState(toggle, typeof(ButtonBase), "IsPressedPropertyKey", true);
        await Idle(window);
        check("Toggle hover and press stay neutral", Neutral(Part<Rectangle>(toggle, "ActiveToggleRectangle").Fill));
        SetState(toggle, typeof(ButtonBase), "IsPressedPropertyKey", false);
        SetState(toggle, typeof(UIElement), "IsMouseOverPropertyKey", false);
        toggle.IsEnabled = false;
        await Idle(window);
        check("Disabled checked toggle keeps its neutral track and contrasting knob",
            ColorIs(Part<Rectangle>(toggle, "ActiveToggleRectangle").Fill, Color.FromRgb(0x85, 0x8C, 0x95)) &&
            ColorIs(Part<Rectangle>(toggle, "ActiveToggleEllipse").Fill, Colors.White));
        toggle.IsEnabled = true;
        toggle.IsChecked = false;
        await Idle(window);
        check("Off toggle renders a light neutral track", ColorIs(Part<Rectangle>(toggle, "ToggleRectangle").Fill, card));
        toggle.IsChecked = wasChecked;

        window.TestPage("高级"); await Idle(window);
        var input = Walk(window.TestScroller).OfType<TextBox>().First();
        input.Focus(); await Idle(window);
        check("Focused settings input renders a grey focus border and dark text",
            input.IsFocused && ColorIs(Part<Border>(input, "AccentBorder").BorderBrush, accent) && ColorIs(input.Foreground, ink));
        save.Focus();
        SetState(input, typeof(UIElement), "IsMouseOverPropertyKey", true);
        await Idle(window);
        check("Settings input hover is neutral", Neutral(Part<Border>(input, "ContentBorder").Background));
        SetState(input, typeof(UIElement), "IsMouseOverPropertyKey", false);
        window.TestPage("翻译服务");
        window.TestTranslation.Select("OpenAiCompatible");
        await Idle(window);
        var editableCombo = Walk(window.TestScroller).OfType<ComboBox>().First(control => control.IsEditable);
        Part<TextBox>(editableCombo, "PART_EditableTextBox").Focus(); await Idle(window);
        var comboFocus = Part<Border>(editableCombo, "AccentBorder");
        check("Editable combo keyboard focus renders a visible neutral focus border",
            editableCombo.IsKeyboardFocusWithin && comboFocus.IsVisible && ColorIs(comboFocus.BorderBrush, accent));


        window.TestPage("外观"); await Idle(window);
        var combo = Walk(window.TestScroller).OfType<ComboBox>().First();
        combo.IsDropDownOpen = true; await Idle(window);
        var dropDown = Part<Border>(combo, "DropDownBorder");
        var item = (ComboBoxItem)combo.ItemContainerGenerator.ContainerFromIndex(combo.SelectedIndex)!;
        check("Open settings combo renders a light popup and neutral selected-item pill",
            dropDown.IsVisible && ColorIs(dropDown.Background, card) &&
            ColorIs(Part<Rectangle>(item, "ActiveRectangle").Fill, accent) &&
            ColorIs(TextElement.GetForeground(Part<ContentPresenter>(item, "PART_ContentPresenter")), ink));
        combo.IsDropDownOpen = false;
        SetState(combo, typeof(UIElement), "IsMouseOverPropertyKey", true);
        await Idle(window);
        check("Combo hover renders a neutral control surface", Neutral(Part<Border>(combo, "ContentBorder").Background));
        SetState(combo, typeof(UIElement), "IsMouseOverPropertyKey", false);

        // Assert pixels produced by the real window, not just dictionary values. The visible page
        // must contain both opaque surfaces, selected navigation, and the primary button fill.
        window.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(window);
        var pixels = new byte[image.PixelWidth * image.PixelHeight * 4];
        image.CopyPixels(pixels, image.PixelWidth * 4, 0);
        foreach (var (name, color) in new[] { ("main", surface), ("card", card), ("selected", selected), ("primary button", accent) })
        {
            int count = 0;
            for (int i = 0; i < pixels.Length; i += 4)
                if (pixels[i] == color.B && pixels[i + 1] == color.G && pixels[i + 2] == color.R && pixels[i + 3] == 255) count++;
            check($"Rendered settings pixels contain the opaque {name} palette", count > 30);
        }
    }

    static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Walk(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    static T Part<T>(Control control, string name) where T : DependencyObject =>
        (T)(control.Template.FindName(name, control) ?? throw new InvalidOperationException($"Missing Fluent template part {control.GetType().Name}/{name}"));
    static bool ColorIs(Brush? brush, Color expected) => brush is SolidColorBrush { Opacity: 1 } solid && solid.Color == expected;
    static bool Neutral(Brush? brush) => brush is SolidColorBrush solid &&
        Math.Max(solid.Color.R, Math.Max(solid.Color.G, solid.Color.B)) - Math.Min(solid.Color.R, Math.Min(solid.Color.G, solid.Color.B)) <= 24;
    static void SetState(DependencyObject control, Type owner, string name, bool value)
    {
        // Synthetic pointer/press states deterministically exercise the shipped template triggers
        // without clicking Save, moving the user's mouse, or depending on an interactive desktop.
        var key = (DependencyPropertyKey)(owner.GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!);
        control.SetValue(key, value);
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
