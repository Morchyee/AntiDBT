using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui.Markup;

namespace AntiDbt.Desktop;

internal static class SettingsFluentTheme
{
    // State belongs to the window, not a static window registry or an application-wide theme manager.
    static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(ThemeState), typeof(SettingsFluentTheme), new PropertyMetadata(null));
    static readonly SolidColorBrush DarkInk = FrozenBrush(Color.FromRgb(0xF2, 0xF6, 0xFF));
    static readonly SolidColorBrush LightInk = FrozenBrush(Color.FromRgb(0x18, 0x23, 0x37));

    internal static void Apply(SettingsWindow window, string theme)
    {
        window.Dispatcher.VerifyAccess();
        var state = (ThemeState?)window.GetValue(StateProperty);
        if (state is null)
        {
            state = new ThemeState();
            window.SetValue(StateProperty, state);
            // Keep these instances: a switch replaces only the theme Source, never the controls/templates.
            window.Resources.MergedDictionaries.Add(state.Themes);
            window.Resources.MergedDictionaries.Add(new ControlsDictionary());
            window.Resources["ControlContentThemeFontSize"] = 13d;
            window.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, Yu Gothic UI");
            window.FontSize = 13;
            window.SourceInitialized += OnSourceInitialized;
            window.Closed += OnClosed;
        }

        var highContrast = SystemParameters.HighContrast;
        var dark = highContrast
            ? IsDarkColor(SystemColors.WindowColor)
            : DesktopTheme.IsDark(theme);
        var themeName = highContrast ? (dark ? "HCBlack" : "HCWhite") : (dark ? "Dark" : "Light");
        if (state.ThemeName != themeName)
        {
            // 4.3.0's HighContrast enum points at a nonexistent HighContrast.xaml; use its shipped HC assets.
            state.Themes.Source = new Uri($"pack://application:,,,/Wpf.Ui;component/Resources/Theme/{themeName}.xaml", UriKind.Absolute);
            state.ThemeName = themeName;
        }
        state.Dark = dark;
        state.HighContrast = highContrast;
        state.CurrentTheme = theme;
        ApplyAccent(window.Resources, dark, highContrast);

        // Compatibility resources for shared layout helpers. Stock controls use the Fluent tokens directly.
        window.Resources["Ink"] = highContrast ? SystemColors.WindowTextBrush : dark ? DarkInk : LightInk;
        window.Resources["Surface"] = state.Themes["ApplicationBackgroundBrush"];
        window.Resources["Card"] = state.Themes["CardBackgroundFillColorDefaultBrush"];
        window.Resources["Stroke"] = state.Themes["CardStrokeColorDefaultBrush"];
        window.Resources["Muted"] = state.Themes["TextFillColorSecondaryBrush"];
        window.Resources["Input"] = state.Themes["TextControlBackground"];
        window.Resources["Hover"] = state.Themes["SubtleFillColorSecondaryBrush"];
        window.Resources["Accent"] = window.Resources["AccentFillColorDefaultBrush"];

        // The resource is already opaque before Show/SourceInitialized; no transparent initial frame or blur.
        ApplyChrome(window, state);
    }

    static void ApplyAccent(ResourceDictionary resources, bool dark, bool highContrast)
    {
        // The stock Accent dictionary has light-only defaults. Supply the corresponding local Fluent blue
        // shades instead of invoking ApplicationAccentColorManager, which edits Application.Resources.
        Color primary = highContrast ? SystemColors.HighlightColor : dark ? Color.FromRgb(0x60, 0xCD, 0xFF) : Color.FromRgb(0x00, 0x67, 0xC0);
        Color secondary = highContrast ? primary : dark ? Color.FromRgb(0x98, 0xDE, 0xFF) : Color.FromRgb(0x00, 0x5F, 0xB8);
        Color tertiary = highContrast ? primary : dark ? Color.FromRgb(0xC2, 0xEB, 0xFF) : Color.FromRgb(0x00, 0x57, 0xA8);
        resources["SystemAccentColorPrimary"] = primary;
        resources["SystemAccentColorSecondary"] = secondary;
        resources["SystemAccentColorTertiary"] = tertiary;
        resources["SystemAccentColorPrimaryBrush"] = FrozenBrush(primary);
        resources["SystemAccentColorSecondaryBrush"] = FrozenBrush(secondary);
        resources["SystemAccentColorTertiaryBrush"] = FrozenBrush(tertiary);
        // Stock AccentButtonBackground and ToggleSwitch brushes reference Color keys, not Brush keys.
        // These are normally initialized by ApplicationAccentColorManager.UpdateColorResources.
        Color fillSecondary = Color.FromArgb(229, primary.R, primary.G, primary.B);
        Color fillTertiary = Color.FromArgb(204, primary.R, primary.G, primary.B);
        resources["AccentFillColorDefault"] = primary;
        resources["AccentFillColorSecondary"] = fillSecondary;
        resources["AccentFillColorTertiary"] = fillTertiary;
        resources["AccentFillColorDefaultBrush"] = resources["SystemAccentColorPrimaryBrush"];
        resources["AccentFillColorSecondaryBrush"] = FrozenBrush(fillSecondary);
        resources["AccentFillColorTertiaryBrush"] = FrozenBrush(fillTertiary);
        resources["AccentTextFillColorPrimaryBrush"] = resources["SystemAccentColorPrimaryBrush"];
        resources["AccentTextFillColorSecondaryBrush"] = resources["SystemAccentColorSecondaryBrush"];
        resources["AccentTextFillColorTertiaryBrush"] = resources["SystemAccentColorTertiaryBrush"];
    }

    static void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (sender is not SettingsWindow window) return;
        window.SourceInitialized -= OnSourceInitialized;
        var state = (ThemeState)window.GetValue(StateProperty);
        state.Source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        state.Source?.AddHook(OnWindowMessage);
        ApplyChrome(window, state);
    }

    static void OnClosed(object? sender, EventArgs e)
    {
        if (sender is not SettingsWindow window) return;
        var state = (ThemeState)window.GetValue(StateProperty);
        state.Closed = true;
        state.Source?.RemoveHook(OnWindowMessage);
    }

    static IntPtr OnWindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message is not (0x001A or 0x031A)) return IntPtr.Zero; // WM_SETTINGCHANGE, WM_THEMECHANGED
        if (HwndSource.FromHwnd(hwnd)?.RootVisual is not SettingsWindow window) return IntPtr.Zero;
        var state = (ThemeState?)window.GetValue(StateProperty);
        if (state is null || state.RefreshPending || state.Closed) return IntPtr.Zero;
        state.RefreshPending = true;
        _ = window.Dispatcher.InvokeAsync(() =>
        {
            state.RefreshPending = false;
            if (!state.Closed) Apply(window, state.CurrentTheme);
        }, DispatcherPriority.Background);
        return IntPtr.Zero;
    }

    static void ApplyChrome(SettingsWindow window, ThemeState state)
    {
        // FluentWindow's None-backdrop initialization restores a concrete Background brush and
        // replaces the dynamic expression. Restore it after source creation and on every switch.
        window.SetResourceReference(Control.BackgroundProperty, "ApplicationBackgroundBrush");
        window.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var background = ((SolidColorBrush)window.FindResource("ApplicationBackgroundBrush")).Color;
        if (HwndSource.FromHwnd(handle)?.CompositionTarget is { } target)
            target.BackgroundColor = background;

        // Documented DWMWINDOWATTRIBUTE values, readable by DwmGetWindowAttribute in integration tests.
        // Unsupported attributes return an HRESULT on older Windows; no fallback caption is painted.
        int immersiveDark = state.Dark && !state.HighContrast ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref immersiveDark, sizeof(int));
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            // Retain the native resize border and OS activation/accent behavior, never DWMWA_COLOR_NONE.
            int border = -1; // DWMWA_COLOR_DEFAULT
            int caption = state.HighContrast ? -1 : ColorRef(background);
            int text = state.HighContrast ? -1 : ColorRef(((SolidColorBrush)window.FindResource("TextFillColorPrimaryBrush")).Color);
            _ = DwmSetWindowAttribute(handle, 34 /* DWMWA_BORDER_COLOR */, ref border, sizeof(int));
            _ = DwmSetWindowAttribute(handle, 35 /* DWMWA_CAPTION_COLOR */, ref caption, sizeof(int));
            _ = DwmSetWindowAttribute(handle, 36 /* DWMWA_TEXT_COLOR */, ref text, sizeof(int));
        }
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
        {
            int backdrop = 1; // DWMSBT_NONE, not DWMSBT_AUTO
            _ = DwmSetWindowAttribute(handle, 38 /* DWMWA_SYSTEMBACKDROP_TYPE */, ref backdrop, sizeof(int));
        }
    }

    static int ColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);
    static bool IsDarkColor(Color color) => 299 * color.R + 587 * color.G + 114 * color.B < 128000;
    static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    sealed class ThemeState
    {
        internal readonly ThemesDictionary Themes = new();
        internal string ThemeName = "";
        internal string CurrentTheme = "System";
        internal bool Dark;
        internal bool HighContrast;
        internal bool RefreshPending;
        internal bool Closed;
        internal HwndSource? Source;
    }
}
