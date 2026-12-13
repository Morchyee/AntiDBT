using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Ui = Wpf.Ui.Controls;

namespace AntiDbt.Desktop;

public sealed partial class SettingsWindow
{
    readonly Dictionary<string, Type> pageTypes = new();
    readonly Dictionary<string, ScrollViewer> pageScrollers = new();
    readonly SettingsPages pageProvider = new();
    readonly Ui.TitleBar titleBar = new();
    string requestedPage = "常规";

    void InitializeShell()
    {
        titleBar.Title = Title;
        titleBar.Height = 40;
        titleBar.ShowClose = titleBar.ShowMaximize = titleBar.ShowMinimize = true;
        AutomationProperties.SetAutomationId(titleBar, "SettingsTitleBar");
        navigation.PaneDisplayMode = Ui.NavigationViewPaneDisplayMode.Left;
        navigation.OpenPaneLength = 180;
        navigation.CompactPaneLength = 48;
        navigation.IsPaneOpen = true;
        navigation.IsPaneToggleVisible = true;
        navigation.IsBackButtonVisible = Ui.NavigationViewBackButtonVisible.Collapsed;
        navigation.IsFooterSeparatorVisible = false;
        navigation.IsTopSeparatorVisible = false;
        navigation.FrameMargin = new Thickness(0);
        navigation.Transition = Wpf.Ui.Animations.Transition.None;
        navigation.TransitionDuration = 0;
        navigation.SetServiceProvider(pageProvider);
        AutomationProperties.SetAutomationId(navigation, "SettingsNavigation");
        AddSection<GeneralSection>("常规", Ui.SymbolRegular.Settings24, Text("语言、字幕显示与窗口行为", "Languages, caption display and window behavior", "言語、字幕表示、ウィンドウの動作"));
        AddSection<SpeechSection>("语音识别", Ui.SymbolRegular.Mic24, Text("选择识别服务，保留各服务的独立配置", "Choose a recognition service with its own configuration", "認識サービスと個別の設定を選択"));
        AddSection<TranslationSection>("翻译服务", Ui.SymbolRegular.Translate24, Text("连接翻译服务并验证当前配置", "Connect a translation service and verify its configuration", "翻訳サービスへの接続と現在の設定の確認"));
        AddSection<AudioSection>("音频", Ui.SymbolRegular.Speaker224, Text("选择要采集的系统播放设备", "Choose the system playback device to capture", "キャプチャするシステム再生デバイスを選択"));
        AddSection<AppearanceSection>("外观", Ui.SymbolRegular.PaintBrush24, Text("界面语言、主题与字幕外观", "Interface language, theme and caption appearance", "表示言語、テーマ、字幕の外観"));
        AddSection<NetworkSection>("网络与代理", Ui.SymbolRegular.Globe24, Text("服务地址、网络与凭据隔离", "Service endpoints, network and credential isolation", "サービスのアドレス、ネットワーク、認証情報の分離"));
        AddSection<AdvancedSection>("高级", Ui.SymbolRegular.Options24, Text("翻译等待、请求超时与上下文", "Translation timing, request timeout and context", "翻訳の待機時間、タイムアウト、コンテキスト"));
        AddSection<AboutSection>("关于", Ui.SymbolRegular.Info24, Text("antiDBT · 实时字幕与翻译", "antiDBT · Live captions and translation", "antiDBT · リアルタイム字幕と翻訳"), footer: true);
        navigation.SelectionChanged += (_, _) =>
        {
            if (navigation.SelectedItem?.TargetPageTag is not string key || !pageScrollers.TryGetValue(key, out var selected)) return;
            if (ActualWidth < 700) navigation.IsPaneOpen = false;
            requestedPage = key;
            scroller = selected;
            scroller.ScrollToTop();
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(titleBar);
        Grid.SetRow(navigation, 1); root.Children.Add(navigation);
        var footer = new Border { Padding = new Thickness(20, 12, 20, 12), BorderThickness = new Thickness(0, 1, 0, 0) };
        footer.SetResourceReference(Border.BackgroundProperty, "ApplicationBackgroundBrush");
        footer.SetResourceReference(Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush");
        var footerGrid = new Grid();
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        error.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        error.Text = Text("修改在保存后应用", "Changes apply when saved", "変更は保存後に適用されます");
        error.Margin = new Thickness(0, 0, 12, 0);
        footerGrid.Children.Add(new ScrollViewer { Content = error, MaxHeight = 60, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = new Ui.Button { Content = UiText.BtnCancel, IsCancel = true, MinWidth = 76, Margin = new Thickness(0, 0, 8, 0) };
        cancel.Click += (_, _) => Close(); actions.Children.Add(cancel);
        saveButton.Content = Text("保存", "Save", "保存"); saveButton.IsDefault = true; saveButton.MinWidth = 88;
        saveButton.Appearance = Ui.ControlAppearance.Primary;
        saveButton.Click += async (_, _) => await SaveAsync(); actions.Children.Add(saveButton);
        Grid.SetColumn(actions, 1); footerGrid.Children.Add(actions); footer.Child = footerGrid;
        Grid.SetRow(footer, 2); root.Children.Add(footer);
        Content = root;
        Loaded += (_, _) => NavigatePage(requestedPage);
        bool? wide = null;
        SizeChanged += (_, _) =>
        {
            bool expanded = ActualWidth >= 700;
            if (wide == expanded) return;
            wide = expanded;
            navigation.IsPaneOpen = expanded;
        };
    }

    void AddSection<T>(string key, Ui.SymbolRegular symbol, string description, bool footer = false)
    {
        var content = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        pages.Add(key, content);
        var page = new StackPanel { Margin = new Thickness(24, 14, 24, 12), MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Stretch };
        page.Children.Add(new TextBlock { Text = GetNavDisplayName(key), TextWrapping = TextWrapping.Wrap, FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        var detail = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 0, 0, 20) };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush"); page.Children.Add(detail);
        page.Children.Add(content);
        var viewer = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false };
        ScrollRelay.Attach(viewer);
        pageScrollers.Add(key, viewer);
        var type = typeof(SettingsSection<T>);
        pageTypes.Add(key, type);
        var section = new SettingsSection<T>(viewer);
        // Frame navigation starts a resource scope; retain this window's local theme without global mutation.
        section.Resources.MergedDictionaries.Add(Resources);
        section.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
        pageProvider.Pages.Add(type, section);
        var item = new SettingsNavigationItem
        {
            Content = GetNavDisplayName(key), TargetPageType = type, TargetPageTag = key,
            Icon = new Ui.SymbolIcon(symbol), ToolTip = GetNavDisplayName(key)
        };
        AutomationProperties.SetName(item, GetNavDisplayName(key));
        AutomationProperties.SetAutomationId(item, "SettingsPage-" + typeof(T).Name);
        (footer ? navigation.FooterMenuItems : navigation.MenuItems).Add(item);
        if (key == "常规") scroller = viewer;
    }

    void NavigatePage(string key)
    {
        if (!pageTypes.TryGetValue(key, out var type)) return;
        requestedPage = key;
        if (IsLoaded) navigation.Navigate(type);
        else scroller = pageScrollers[key];
    }

    static void AddLanguagePair(Panel parent, FrameworkElement source, FrameworkElement target)
    {
        Field(parent, Text("源语言", "Source language", "元の言語"), source);
        Field(parent, Text("目标语言", "Target language", "翻訳先の言語"), target);
    }

    internal Ui.NavigationView TestNavigation => navigation;
    internal Ui.TitleBar TestTitleBar => titleBar;
    internal string TestSelectedPage => requestedPage;
    sealed class SettingsPages : IServiceProvider
    {
        internal Dictionary<Type, object> Pages { get; } = new();
        public object? GetService(Type serviceType) => Pages.GetValueOrDefault(serviceType);
    }
    sealed class SettingsSection<T> : UserControl { internal SettingsSection(UIElement content) => Content = content; }
    sealed class GeneralSection { }
    sealed class SpeechSection { }
    sealed class TranslationSection { }
    sealed class AudioSection { }
    sealed class AppearanceSection { }
    sealed class NetworkSection { }
    sealed class AdvancedSection { }
    sealed class AboutSection { }
}

internal sealed class SettingsFieldRow : Border
{
    internal SettingsFieldRow(string label, FrameworkElement editor)
    {
        Padding = new Thickness(14, 10, 14, 10); Margin = new Thickness(0, 0, 0, 4); CornerRadius = new CornerRadius(5);
        SetResourceReference(BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        var panel = new StackPanel();
        var title = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6), FontSize = 13 };
        AutomationProperties.SetLabeledBy(editor, title);
        editor.Margin = new Thickness(0);
        editor.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (editor is Ui.ToggleSwitch toggle)
        {
            toggle.OnContent = toggle.OffContent = null;
            toggle.HorizontalAlignment = HorizontalAlignment.Left;
        }
        panel.Children.Add(title);
        panel.Children.Add(editor);
        Child = panel;
    }
}
