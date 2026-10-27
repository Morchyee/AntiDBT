using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui.Markup;
using Ui = Wpf.Ui.Controls;

namespace AntiDbt.Desktop;

internal static class SettingsFluentTheme
{
    // All overrides belong to this window, including pages and their popups, never the caption.
    static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(ThemeState), typeof(SettingsFluentTheme), new PropertyMetadata(null));
    static readonly Color BaseColor = Color.FromRgb(0xF3, 0xF4, 0xF6);

    internal static void Apply(SettingsWindow window, string theme)
    {
        window.Dispatcher.VerifyAccess();
        var state = (ThemeState?)window.GetValue(StateProperty);
        if (state is null)
        {
            state = new ThemeState();
            window.SetValue(StateProperty, state);
            window.Resources.MergedDictionaries.Add(state.Themes);
            window.Resources.MergedDictionaries.Add(new ControlsDictionary());
            window.Resources.MergedDictionaries.Add(state.Palette);
            // 4.3.0's pressed template binds the button's Foreground via TemplatedParent,
            // which resolves outside the button. A local style trigger keeps primary text
            // readable without copying the Fluent template or changing secondary buttons.
            var buttons = new Style(typeof(Ui.Button), (Style)window.FindResource(typeof(Ui.Button)));
            var primary = new MultiTrigger();
            primary.Conditions.Add(new Condition(Ui.Button.AppearanceProperty, Ui.ControlAppearance.Primary));
            primary.Conditions.Add(new Condition(UIElement.IsEnabledProperty, true));
            primary.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("AccentButtonForeground")));
            buttons.Triggers.Add(primary);
            window.Resources[typeof(Ui.Button)] = buttons;
            window.Resources["ControlContentThemeFontSize"] = 13d;
            window.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, Yu Gothic UI");
            window.FontSize = 13;
            window.SourceInitialized += OnSourceInitialized;
            window.Closed += OnClosed;
        }

        // The persisted Theme controls the caption only. Settings stays light and opaque unless
        // the OS requests high contrast. 4.3.0 ships HCBlack/HCWhite, not HighContrast.xaml.
        state.HighContrast = SystemParameters.HighContrast;
        bool darkHighContrast = state.HighContrast && IsDarkColor(SystemColors.WindowColor);
        var themeName = state.HighContrast ? (darkHighContrast ? "HCBlack" : "HCWhite") : "Light";
        if (state.ThemeName != themeName)
        {
            state.Themes.Source = new Uri($"pack://application:,,,/Wpf.Ui;component/Resources/Theme/{themeName}.xaml", UriKind.Absolute);
            state.ThemeName = themeName;
        }

        ApplyPalette(state.Palette, state.HighContrast);
        ApplyChrome(window, state);
        foreach (var (alias, token) in new[]
        {
            ("Ink", "TextFillColorPrimaryBrush"), ("Surface", "ApplicationBackgroundBrush"),
            ("Card", "CardBackgroundFillColorDefaultBrush"), ("Stroke", "CardStrokeColorDefaultBrush"),
            ("Muted", "TextFillColorSecondaryBrush"), ("Input", "TextControlBackground"),
            ("Hover", "SubtleFillColorSecondaryBrush"), ("Accent", "AccentFillColorDefaultBrush")
        }) window.Resources[alias] = window.FindResource(token);
    }

    static void ApplyPalette(ResourceDictionary resources, bool highContrast)
    {
        resources.Clear();
        Color surface = highContrast ? SystemColors.WindowColor : BaseColor;
        Color secondary = highContrast ? SystemColors.ControlColor : Color.FromRgb(0xFA, 0xFA, 0xFB);
        Color input = highContrast ? SystemColors.WindowColor : secondary;
        Color selected = highContrast ? SystemColors.HighlightColor : Color.FromRgb(0xE1, 0xE4, 0xE8);
        Color border = highContrast ? SystemColors.WindowTextColor : Color.FromRgb(0xD6, 0xD9, 0xDE);
        Color ink = highContrast ? SystemColors.WindowTextColor : Color.FromRgb(0x30, 0x34, 0x3A);
        Color muted = highContrast ? SystemColors.WindowTextColor : Color.FromRgb(0x66, 0x70, 0x7A);
        Color disabled = highContrast ? SystemColors.GrayTextColor : Color.FromRgb(0x85, 0x8C, 0x95);
        Color accent = highContrast ? SystemColors.HighlightColor : Color.FromRgb(0x59, 0x61, 0x6B);
        Color hover = highContrast ? SystemColors.HighlightColor : Color.FromRgb(0x4F, 0x57, 0x61);
        Color pressed = highContrast ? SystemColors.HighlightColor : Color.FromRgb(0x46, 0x4D, 0x56);
        Color onAccent = highContrast ? SystemColors.HighlightTextColor : Colors.White;
        Color focus = accent;

        resources["ApplicationBackgroundColor"] = surface;
        SetColors(resources, surface, "SolidBackgroundFillColorBase");
        SetColors(resources, secondary, "CardBackgroundFillColorDefault", "CardBackgroundFillColorSecondary", "LayerFillColorDefault");
        SetColors(resources, input, "ControlFillColorDefault", "ControlFillColorInputActive", "AcrylicBackgroundFillColorDefault", "SolidBackgroundFillColorSecondary");
        SetColors(resources, selected, "SubtleFillColorSecondary", "SubtleFillColorTertiary", "ControlFillColorSecondary", "ControlFillColorTertiary");
        SetColors(resources, border, "CardStrokeColorDefault", "ControlStrokeColorDefault", "ControlStrokeColorSecondary", "DividerStrokeColorDefault", "SurfaceStrokeColorDefault");
        SetColors(resources, ink, "TextFillColorPrimary");
        SetColors(resources, highContrast ? onAccent : ink, "TextOnAccentFillColorSelectedText");
        SetColors(resources, muted, "TextFillColorSecondary", "TextFillColorTertiary", "TextPlaceholderColor");
        SetColors(resources, disabled, "TextFillColorDisabled", "AccentTextFillColorDisabled");
        SetColors(resources, onAccent, "TextOnAccentFillColorPrimary", "TextOnAccentFillColorSecondary");
        SetColors(resources, accent, "SystemAccentColor", "SystemAccentColorPrimary", "AccentFillColorDefault", "SystemFillColorAttention");
        SetColors(resources, hover, "SystemAccentColorSecondary", "AccentFillColorSecondary");
        SetColors(resources, pressed, "SystemAccentColorTertiary", "AccentFillColorTertiary");
        SetColors(resources, focus, "KeyboardFocusBorderColor", "FocusStrokeColorOuter");
        SetColors(resources, input, "FocusStrokeColorInner", "ControlFillColorDisabled", "ControlSolidFillColorDefault");
        SetColors(resources, disabled, "AccentFillColorDisabled", "TextOnAccentFillColorDisabled");
        // Many stock Fluent brushes capture StaticResource colors when their dictionary loads.
        // Override those brush tokens too; keep their stock templates, metrics and corner resources.
        SetBrushes(resources, ink, "WindowForeground", "ButtonForeground", "ButtonForegroundPointerOver", "ButtonForegroundPressed",
            "TextControlForeground", "ComboBoxForeground", "ComboBoxItemForeground", "CheckBoxForeground", "ToggleSwitchContentForeground",
            "ToggleButtonForeground", "NavigationViewItemForeground", "NavigationViewItemForegroundPointerOver", "NavigationViewItemForegroundPressed",
            "NavigationViewItemForegroundLeftFluent", "NavigationViewItemForegroundPointerOverLeftFluent", "ListBoxItemForeground", "ListViewItemForeground",
            "ContextMenuForeground", "ToolTipForeground", "CardForeground", "CardForegroundPointerOver");
        SetBrushes(resources, muted, "LabelForeground", "TextControlPlaceholderForeground", "TextControlButtonForeground", "ComboBoxDropDownGlyphForeground",
            "ToggleSwitchKnobFillOff", "ToggleSwitchKnobFillOffPointerOver", "ToggleSwitchKnobFillOffPressed");
        SetBrushes(resources, disabled, "ButtonForegroundDisabled", "TextControlForegroundDisabled", "ComboBoxForegroundDisabled",
            "CheckBoxForegroundUncheckedDisabled", "ToggleSwitchContentForegroundDisabled", "ToggleButtonForegroundDisabled");
        SetBrushes(resources, input, "ButtonBackground", "TextControlBackground", "TextControlBackgroundFocused", "ComboBoxBackground",
            "ComboBoxBackgroundFocused", "ToggleButtonBackground", "CheckBoxBackground", "ToggleSwitchFillOff", "SliderOuterThumbBackground");
        // Stock navigation and combo templates keep the normal foreground on highlighted rows.
        // In high contrast use the OS control surface plus its highlight-colored selection indicator.
        SetBrushes(resources, highContrast ? input : selected, "ButtonBackgroundPointerOver", "TextControlBackgroundPointerOver", "ComboBoxBackgroundPointerOver",
            "ToggleButtonBackgroundPointerOver", "ToggleSwitchFillOffPointerOver", "CheckBoxCheckBackgroundFillUncheckedPointerOver",
            "NavigationViewItemBackgroundSelected", "NavigationViewItemBackgroundSelectedLeftFluent", "NavigationViewItemBackgroundPointerOver",
            "NavigationViewItemBackgroundPressed", "ComboBoxItemBackgroundSelected", "ListViewItemBackgroundPointerOver", "MenuBarItemBackgroundSelected");
        SetBrushes(resources, selected, "ListBoxItemSelectedBackgroundThemeBrush");
        SetBrushes(resources, secondary, "NavigationViewContentBackground", "CardBackground", "CardFooterBackground",
            "ExpanderHeaderBackground", "ExpanderContentBackground");
        SetBrushes(resources, input, "ComboBoxDropDownBackground", "ContextMenuBackground", "FlyoutBackground", "ToolTipBackground", "ScrollBarTrackFillPointerOver");
        SetBrushes(resources, border, "ControlElevationBorderBrush", "TextControlElevationBorderBrush", "AccentControlElevationBorderBrush",
            "CircleElevationBorderBrush", "ComboBoxDropDownBorderBrush", "ContextMenuBorderBrush", "FlyoutBorderBrush", "ToolTipBorderBrush",
            "NavigationViewContentGridBorderBrush", "CheckBoxBorderBrush", "ToggleSwitchStrokeOff", "ToggleSwitchStrokeOffPointerOver",
            "ToggleSwitchStrokeOffPressed", "SliderTrackFill", "SliderTrackFillPointerOver", "SliderTickBarFill",
            "ButtonBorderBrushPressed", "ButtonBorderBrushDisabled", "TextControlBorderBrushDisabled", "ComboBoxBorderBrushDisabled",
            "ToggleButtonBorderBrushDisabled", "ToggleButtonBorderBrushPressed", "CardBorderBrush", "CardBorderBrushPressed",
            "ExpanderHeaderBorderBrush", "ExpanderHeaderBorderPointerOverBrush", "ExpanderHeaderDisabledBorderBrush");
        SetBrushes(resources, accent, "AccentButtonBackground", "ToggleButtonBackgroundChecked", "CheckBoxCheckBackgroundFillChecked",
            "ToggleSwitchFillOn", "ToggleSwitchStrokeOn", "SliderThumbBackground");
        SetBrushes(resources, hover, "AccentButtonBackgroundPointerOver", "ToggleButtonForegroundCheckedPointerOver",
            "CheckBoxCheckBackgroundFillCheckedPointerOver", "ToggleSwitchFillOnPointerOver", "ToggleSwitchStrokeOnPointerOver", "SliderThumbBackgroundPointerOver");
        SetBrushes(resources, pressed, "AccentButtonBackgroundPressed", "ToggleButtonBackgroundCheckedPressed",
            "CheckBoxCheckBackgroundFillCheckedPressed", "ToggleSwitchFillOnPressed", "ToggleSwitchStrokeOnPressed");
        SetBrushes(resources, highContrast ? input : border, "ButtonBackgroundPressed", "ToggleButtonBackgroundPressed",
            "ToggleSwitchFillOffPressed", "CheckBoxCheckBackgroundFillUncheckedPressed");
        SetBrushes(resources, input, "ButtonBackgroundDisabled", "TextControlBackgroundDisabled", "ComboBoxBackgroundDisabled",
            "ToggleButtonBackgroundDisabled", "ToggleSwitchFillOffDisabled", "CardBackgroundDisabled");
        SetBrushes(resources, disabled, "ToggleSwitchFillOnDisabled", "ToggleSwitchStrokeOnDisabled", "ToggleSwitchStrokeOffDisabled",
            "ToggleSwitchKnobFillOffDisabled", "ToggleButtonBackgroundCheckedDisabled",
            "ExpanderHeaderDisabledForeground", "CardForegroundDisabled");
        SetBrushes(resources, ink, "ToggleButtonForegroundPressed", "ExpanderHeaderForeground", "CardForegroundPressed");
        // WPF-UI 4.3.0 calls this hover BACKGROUND token ForegroundCheckedPointerOver.
        // Keep it neutral, but keep the checked button's actual foreground white.
        SetBrushes(resources, onAccent, "AccentButtonForeground", "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed",
            "CheckBoxCheckGlyphForeground", "ToggleButtonForegroundChecked", "ToggleButtonForegroundCheckedPressed", "ToggleSwitchKnobFillOn",
            "ToggleSwitchKnobFillOnPointerOver", "ToggleSwitchKnobFillOnPressed", "ToggleSwitchKnobFillOnDisabled",
            "ToggleButtonForegroundCheckedDisabled");
        SetBrushes(resources, highContrast ? onAccent : ink, "ListBoxItemSelectedForegroundThemeBrush");
        SetBrushes(resources, ink, "ComboBoxItemForegroundSelected");
        SetBrushes(resources, focus, "TextControlFocusedBorderBrush", "ComboBoxBorderBrushFocused", "NavigationViewSelectionIndicatorForeground",
            "ComboBoxItemPillFillBrush", "ListViewItemPillFillBrush", "AccentTextFillColorPrimaryBrush", "AccentTextFillColorSecondaryBrush",
            "AccentTextFillColorTertiaryBrush", "HyperlinkButtonForeground", "HyperlinkButtonForegroundPointerOver", "HyperlinkButtonForegroundPressed");
        SetBrushes(resources, selected, "AccentFillColorSelectedTextBackgroundBrush");
        resources[SystemColors.HighlightBrushKey] = FrozenBrush(highContrast ? SystemColors.HighlightColor : selected);
        resources[SystemColors.HighlightTextBrushKey] = FrozenBrush(highContrast ? onAccent : ink);
        resources[SystemColors.InactiveSelectionHighlightBrushKey] = FrozenBrush(selected);
        resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = FrozenBrush(highContrast ? onAccent : ink);
    }

    static void SetColors(ResourceDictionary resources, Color color, params string[] keys)
    {
        var brush = FrozenBrush(color);
        foreach (string key in keys) { resources[key] = color; resources[key + "Brush"] = brush; }
    }

    static void SetBrushes(ResourceDictionary resources, Color color, params string[] keys)
    {
        var brush = FrozenBrush(color);
        foreach (string key in keys) resources[key] = brush;
    }

    static void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (sender is not SettingsWindow window) return;
        window.SourceInitialized -= OnSourceInitialized;
        var state = (ThemeState)window.GetValue(StateProperty);
        state.Source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        state.Source?.AddHook(OnWindowMessage);
        // None restores WPF-UI's opaque HWND background; reapply this window's own surface after
        // FluentWindow.OnSourceInitialized so the caption's independent theme cannot leak in.
        ApplyChrome(window, state);
        window.Resources["Surface"] = window.FindResource("ApplicationBackgroundBrush");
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
        // Refresh only on OS accessibility/theme changes, never a focus or rendering timer.
        if (message is not (0x001A or 0x031A or 0x031E)) return IntPtr.Zero; // SETTINGCHANGE, THEMECHANGED, DWMCOMPOSITIONCHANGED
        if (HwndSource.FromHwnd(hwnd)?.RootVisual is not SettingsWindow window) return IntPtr.Zero;
        var state = (ThemeState)window.GetValue(StateProperty);
        if (state.RefreshPending || state.Closed) return IntPtr.Zero;
        state.RefreshPending = true;
        _ = window.Dispatcher.InvokeAsync(() =>
        {
            state.RefreshPending = false;
            if (!state.Closed) Apply(window, "Light");
        }, DispatcherPriority.Background);
        return IntPtr.Zero;
    }

    static void ApplyChrome(SettingsWindow window, ThemeState state)
    {
        var handle = new WindowInteropHelper(window).Handle;
        window.WindowBackdropType = Ui.WindowBackdropType.None;
        var background = state.HighContrast ? SystemColors.WindowColor : BaseColor;
        state.Palette["ApplicationBackgroundColor"] = background;
        state.Palette["ApplicationBackgroundBrush"] = FrozenBrush(background);
        state.Palette["WindowBackground"] = state.Palette["ApplicationBackgroundBrush"];
        window.SetResourceReference(Control.BackgroundProperty, "ApplicationBackgroundBrush");
        window.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
        if (handle == IntPtr.Zero) return;
        if (HwndSource.FromHwnd(handle)?.CompositionTarget is { } target)
            target.BackgroundColor = background;

        int immersiveDark = 0;
        _ = DwmSetWindowAttribute(handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref immersiveDark, sizeof(int));
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            int border = -1; // Native resize border and activation behavior, DWMWA_COLOR_DEFAULT.
            int caption = state.HighContrast ? -1 : ColorRef(background);
            int text = state.HighContrast ? -1 : ColorRef(((SolidColorBrush)window.FindResource("TextFillColorPrimaryBrush")).Color);
            _ = DwmSetWindowAttribute(handle, 34 /* DWMWA_BORDER_COLOR */, ref border, sizeof(int));
            _ = DwmSetWindowAttribute(handle, 35 /* DWMWA_CAPTION_COLOR */, ref caption, sizeof(int));
            _ = DwmSetWindowAttribute(handle, 36 /* DWMWA_TEXT_COLOR */, ref text, sizeof(int));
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
        internal readonly ResourceDictionary Palette = new();
        internal HwndSource? Source;
        internal string ThemeName = "";
        internal bool HighContrast;
        internal bool RefreshPending;
        internal bool Closed;
    }
}
