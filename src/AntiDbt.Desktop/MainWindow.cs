using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AntiDbt.Core;
using AntiDbt.Providers;
using AntiDbt.Windows;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace AntiDbt.Desktop;

public sealed partial class MainWindow : Window
{
    readonly SettingsStore settingsStore = new(Path.Combine(AppContext.BaseDirectory, "data"));
    readonly bool persistSettings;
    AppSettings settings = ProviderCatalog.DefaultSettings();
    readonly SubtitleStore store;
    readonly SubtitleRenderCache renderCache = new();
    readonly ObservableCollection<SubtitleParagraph> paragraphs = new();
    double historyFont;
    bool historyShowSource;
    CaptionPipeline? pipeline;
    SettingsWindow? settingsWindow;
    readonly SemaphoreSlim actionGate = new(1, 1);
    bool settingsSavePending, demoActive, initialized;
    bool closing, allowClose, expanded, follow = true, renderQueued, userResized, pipelineCleanupFailed, hotkeyRegistered, hotkeyRegistrationFailed;
    long lastAudibleTicks;
    PipelineState currentPipelineState = PipelineState.Stopped;
    long lastDroppedChunks;
    public LatencyMonitor UiRenderLatency { get; } = new();

    readonly TextBox source = CaptionText(new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)));
    readonly TextBox target = CaptionText(Brushes.White);
    static TextBox CaptionText(Brush brush) => new()
    {
        IsReadOnly = true,
        IsReadOnlyCaretVisible = false,
        Background = Brushes.Transparent,
        BorderThickness = new Thickness(0),
        Padding = new Thickness(0),
        Margin = new Thickness(0),
        Foreground = brush,
        TextWrapping = TextWrapping.Wrap,
        AcceptsReturn = true,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };

    // Compact Top-Right Status Badge
    string statusMessage = "准备就绪 · 点击开始采集系统音频";
    readonly Border statusDot = new()
    {
        Width = 7,
        Height = 7,
        CornerRadius = new CornerRadius(3.5),
        Background = new SolidColorBrush(Color.FromRgb(158, 158, 158)),
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 5, 0)
    };
    readonly TextBlock statusText = new()
    {
        Text = "未开始",
        FontSize = 11,
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = Brushes.Gray
    };
    readonly TextBlock noticeIcon = new()
    {
        Margin = new Thickness(5, 0, 0, 0), Foreground = Brushes.Orange,
        VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
    };
    readonly StackPanel statusBadge = new()
    {
        Orientation = Orientation.Horizontal,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(6, 0, 6, 0),
        ToolTip = "准备就绪 · 点击开始采集系统音频"
    };

    readonly Button start = new() { Content = "开始" }, expand = new() { Content = "展开" };
    readonly Button sourceBtn = new() { Content = "原文" }, fontBtn = new() { Content = "字号" }, settingsBtn = new() { Content = "⚙" }, closeBtn = new() { Content = "×" };
    readonly TextBlock langTitle = new() { FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
    readonly TextBlock sourceBoxLabel = new(), targetBoxLabel = new();
    readonly TextBlock providerNoticeText = new() { TextWrapping = TextWrapping.Wrap };
    readonly Button swap = new() { Content = "⇄" };
    readonly Button bottom = new()
    {
        Content = "↓ 回到底部",
        Visibility = Visibility.Collapsed,
        Padding = new Thickness(10, 4, 10, 4),
        Cursor = Cursors.Hand,
        ToolTip = "有新的字幕，点击滚动回最新内容"
    };
    readonly ListBox history = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = Brushes.White, HorizontalContentAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
    ScrollViewer? historyScroller;
    ScrollViewer? EnsureHistoryScroller()
    {
        if (historyScroller is null || !historyScroller.IsDescendantOf(history))
            historyScroller = FindScroller(history);
        return historyScroller;
    }
    readonly StackPanel compact = new() { Margin = new Thickness(4, 10, 4, 8) };
    readonly ScrollViewer sourceViewport = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
    readonly ScrollViewer targetViewport = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };

    // Integrated Language Trigger & Popup
    readonly Button languageTrigger = new()
    {
        Content = "自动检测 → 中文 ▾",
        ToolTip = "选择字幕语言方向",
        Padding = new Thickness(8, 3, 8, 3),
        Margin = new Thickness(2, 0, 2, 0),
        VerticalAlignment = VerticalAlignment.Center
    };
    readonly Popup languagePopup = new()
    {
        StaysOpen = false,
        AllowsTransparency = true,
        Placement = PlacementMode.Bottom
    };
    readonly LanguagePicker sourceLanguage = new(), targetLanguage = new();

    internal Func<AppSettings, SubtitleStore, CaptionPipeline>? TestPipelineFactory { get; set; }
    readonly DispatcherTimer monitor = new() { Interval = TimeSpan.FromSeconds(1) };

    public MainWindow(bool testMode = false)
    {
        persistSettings = !testMode;
        settings = LanguageSettings.Upgrade(settings);
        UiText.CurrentLanguage = settings.UiLanguage;
        store = new(settings.MaxHistory > 0 ? settings.MaxHistory : 2000);
        Resources["BoolToVis"] = new BooleanToVisibilityConverter();
        DesktopTheme.Apply(this, settings.Theme, settings.BackgroundOpacity);

        Title = UiText.AppTitle;
        Width = 680;
        MinWidth = 520;
        MinHeight = 88;
        MaxWidth = 2400;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 1600;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.CanResize;
        Foreground = Brushes.White;

        var border = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 8, 12, 10),
            BorderThickness = new Thickness(1)
        };
        border.SetResourceReference(Border.BackgroundProperty, "Surface");
        border.SetResourceReference(Border.BorderBrushProperty, "Stroke");
        Content = border;

        border.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is not Button && e.OriginalSource is not TextBox && e.OriginalSource is not ScrollViewer && e.OriginalSource is not ListBoxItem)
            {
                try { DragMove(); } catch (InvalidOperationException) { }
            }
        };

        var grid = new Grid();
        border.Child = grid;
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); // Row 0: Top Toolbar
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); // Row 1: Subtitle Viewport Area (dynamically adapts and fills 100% available space)

        // Assemble statusBadge
        statusBadge.Children.Add(statusDot);
        statusBadge.Children.Add(statusText);
        statusBadge.Children.Add(noticeIcon);

        // Top Toolbar
        var toolbar = new DockPanel { MinHeight = 30, LastChildFill = false };
        var toolbarContainer = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 3, 6, 3),
            Margin = new Thickness(0, 0, 0, 6)
        };
        toolbarContainer.SetResourceReference(Border.BackgroundProperty, "ToolbarBackground");
        toolbarContainer.SetResourceReference(Border.BorderBrushProperty, "ToolbarStroke");
        toolbarContainer.BorderThickness = new Thickness(1);
        toolbarContainer.Child = toolbar;
        Grid.SetRow(toolbarContainer, 0);
        grid.Children.Add(toolbarContainer);

        // Right side: Close button & Status Indicator
        closeBtn.MinWidth = 24;
        closeBtn.MinHeight = 22;
        closeBtn.Padding = new Thickness(5, 1, 5, 1);
        closeBtn.Margin = new Thickness(4, 0, 0, 0);
        closeBtn.VerticalAlignment = VerticalAlignment.Center;
        closeBtn.FontSize = 11;
        closeBtn.Cursor = Cursors.Hand;
        var closeCt = new ControlTemplate(typeof(Button));
        var closeFrame = new FrameworkElementFactory(typeof(Border), "frame");
        closeFrame.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        closeFrame.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        closeFrame.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
        closeFrame.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Button.BorderThicknessProperty));
        closeFrame.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
        var closeContent = new FrameworkElementFactory(typeof(ContentPresenter));
        closeContent.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        closeContent.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        closeFrame.AppendChild(closeContent);
        closeCt.VisualTree = closeFrame;
        var closeHoverTrigger = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
        closeHoverTrigger.Setters.Add(new Setter(Button.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C))));
        closeHoverTrigger.Setters.Add(new Setter(Button.BorderBrushProperty, new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C))));
        closeHoverTrigger.Setters.Add(new Setter(Button.ForegroundProperty, Brushes.White));
        closeCt.Triggers.Add(closeHoverTrigger);
        closeBtn.Template = closeCt;
        closeBtn.Click += (_, _) => Close();
        DockPanel.SetDock(closeBtn, Dock.Right);
        toolbar.Children.Add(closeBtn);

        DockPanel.SetDock(statusBadge, Dock.Right);
        toolbar.Children.Add(statusBadge);

        // Left side: Title
        var title = new TextBlock
        {
            Text = "antiDBT",
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 6, 0)
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        DockPanel.SetDock(title, Dock.Left);
        toolbar.Children.Add(title);

        static Border Divider() => new()
        {
            Width = 1,
            Height = 14,
            Background = new SolidColorBrush(Color.FromRgb(0x55, 0x57, 0x5B)),
            Opacity = 0.50,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0)
        };

        var div1 = Divider();
        DockPanel.SetDock(div1, Dock.Left);
        toolbar.Children.Add(div1);

        // Language Trigger Button in Toolbar
        languageTrigger.SetResourceReference(Button.BackgroundProperty, "LanguageBox");
        languageTrigger.SetResourceReference(Button.ForegroundProperty, "Ink");
        languageTrigger.SetResourceReference(Button.BorderBrushProperty, "ButtonBorder");
        DockPanel.SetDock(languageTrigger, Dock.Left);
        toolbar.Children.Add(languageTrigger);
        var div2 = Divider();
        DockPanel.SetDock(div2, Dock.Left);
        toolbar.Children.Add(div2);

        // Actions: Start, Expand, Source, FontSize, Settings
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(actions, Dock.Left);
        toolbar.Children.Add(actions);

        void Tool(Button b, Action action)
        {
            b.VerticalAlignment = VerticalAlignment.Center;
            b.Padding = new Thickness(7, 2, 7, 2);
            b.Margin = new Thickness(2, 0, 2, 0);
            b.FontSize = 12;
            actions.Children.Add(b);
            b.Click += (_, _) => action();
        }
        Tool(start, async () => await ToggleCaptureAsync());
        Tool(expand, () => SetExpanded(!expanded));
        Tool(sourceBtn, async () => await RunActionAsync(async () => { settings = settings with { ShowSource = !settings.ShowSource }; Render(); await SaveSettingsAsync(); }));
        Tool(fontBtn, async () => await RunActionAsync(async () => { settings = settings with { FontSize = settings.FontSize == "small" ? "medium" : settings.FontSize == "medium" ? "large" : "small" }; Render(); await SaveSettingsAsync(); }));
        Tool(settingsBtn, async () => await OpenSettingsAsync());

        // Language Popup Card
        languagePopup.PlacementTarget = languageTrigger;
        var langPanel = new StackPanel { Width = 370 };
        langTitle.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        langPanel.Children.Add(langTitle);

        var langGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        langGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        langGrid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        langGrid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });

        var sourceBox = new StackPanel();
        sourceBoxLabel.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        sourceBoxLabel.Margin = new Thickness(0, 0, 0, 4);
        sourceBox.Children.Add(sourceBoxLabel);
        sourceBox.Children.Add(sourceLanguage);

        var targetBox = new StackPanel();
        targetBoxLabel.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        targetBoxLabel.Margin = new Thickness(0, 0, 0, 4);
        targetBox.Children.Add(targetBoxLabel);
        targetBox.Children.Add(targetLanguage);

        swap.VerticalAlignment = VerticalAlignment.Bottom;
        swap.Margin = new Thickness(8, 0, 8, 4);
        swap.Padding = new Thickness(8, 6, 8, 6);

        langGrid.Children.Add(sourceBox);
        langGrid.Children.Add(swap);
        langGrid.Children.Add(targetBox);
        Grid.SetColumn(swap, 1);
        Grid.SetColumn(targetBox, 2);
        langPanel.Children.Add(langGrid);

        providerNoticeText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        providerNoticeText.FontSize = 11.5;
        providerNoticeText.Margin = new Thickness(0, 4, 0, 0);
        langPanel.Children.Add(providerNoticeText);

        var langCard = DesktopTheme.Card(langPanel, new Thickness(14));
        langCard.Margin = new Thickness(0);
        langCard.Resources.MergedDictionaries.Add(Resources);
        languagePopup.Child = langCard;

        languageTrigger.Click += (_, _) =>
        {
            languagePopup.IsOpen = !languagePopup.IsOpen;
            if (languagePopup.IsOpen)
                RefreshLanguages();
        };
        sourceLanguage.Selected += async id =>
        {
            languagePopup.IsOpen = false;
            await ApplyLanguageAsync(id, settings.TargetLanguage);
        };
        targetLanguage.Selected += async id =>
        {
            languagePopup.IsOpen = false;
            await ApplyLanguageAsync(settings.SourceLanguage, id);
        };
        swap.Click += async (_, _) =>
        {
            await SwapLanguagesAsync();
        };

        grid.Children.Add(languagePopup);

        // Subtitle Viewports
        grid.Children.Add(compact);
        Grid.SetRow(compact, 1);
        sourceViewport.Content = source;
        targetViewport.Content = target;
        compact.Children.Add(sourceViewport);
        compact.Children.Add(targetViewport);

        // History Subtitle View (Used in both Compact and Expanded modes)
        history.MaxHeight = 76;
        history.Height = double.NaN;
        history.VerticalAlignment = VerticalAlignment.Stretch;
        history.HorizontalAlignment = HorizontalAlignment.Stretch;
        history.Margin = new Thickness(4, 4, 4, 4);
        ScrollViewer.SetHorizontalScrollBarVisibility(history, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(history, ScrollBarVisibility.Auto);
        VirtualizingPanel.SetIsVirtualizing(history, true);
        VirtualizingPanel.SetVirtualizationMode(history, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(history, ScrollUnit.Pixel);
        ScrollViewer.SetCanContentScroll(history, true);

        var itemStyle = new Style(typeof(ListBoxItem));
        itemStyle.Setters.Add(new Setter(ListBoxItem.BackgroundProperty, Brushes.Transparent));
        itemStyle.Setters.Add(new Setter(ListBoxItem.BorderThicknessProperty, new Thickness(0)));
        itemStyle.Setters.Add(new Setter(ListBoxItem.PaddingProperty, new Thickness(0, 1, 0, 1)));
        itemStyle.Setters.Add(new Setter(ListBoxItem.FocusVisualStyleProperty, null));
        var ct = new ControlTemplate(typeof(ListBoxItem));
        ct.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
        itemStyle.Setters.Add(new Setter(ListBoxItem.TemplateProperty, ct));
        history.ItemContainerStyle = itemStyle;

        history.ItemsSource = paragraphs;

        history.PreviewMouseWheel += (_, e) =>
        {
            historyScroller = EnsureHistoryScroller();
            var scroller = historyScroller;
            if (scroller is null)
                return;

            var size = settings.FontSize == "small" ? 16 : settings.FontSize == "large" ? 32 : 20;
            var line = size == 16 ? 24 : size == 32 ? 44 : 28;
            double lineStep = Math.Max(26.0, line * 1.15); // ~30-34px per 120 delta (about 1 to 1.5 lines)
            double delta = -(e.Delta / 120.0) * lineStep;

            double targetOffset = Math.Clamp(scroller.VerticalOffset + delta, 0, scroller.ScrollableHeight);
            scroller.ScrollToVerticalOffset(targetOffset);
            e.Handled = true;
        };

        history.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0 && Math.Abs(e.VerticalChange) > 0)
            {
                follow = e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 12;
            }
            else if (follow && (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0))
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ScrollBottom);
            }
            bottom.Visibility = !follow && paragraphs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }));
        grid.Children.Add(history);
        Grid.SetRow(history, 1);

        // Back to Bottom Button (Overlay pinned at bottom-right of subtitle viewport)
        bottom.HorizontalAlignment = HorizontalAlignment.Right;
        bottom.VerticalAlignment = VerticalAlignment.Bottom;
        bottom.Margin = new Thickness(0, 0, 18, 12);
        Panel.SetZIndex(bottom, 10);
        bottom.Click += (_, _) => { follow = true; ScrollBottom(); };
        grid.Children.Add(bottom);
        Grid.SetRow(bottom, 1);

        // Context Menu
        RebuildContextMenu();

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                if (Keyboard.FocusedElement is TextBox text && text.SelectionLength > 0)
                    return;
                CopyCaption();
                e.Handled = true;
            }
        };

        SizeChanged += (_, e) =>
        {
            if (e.HeightChanged || e.WidthChanged)
            {
                if (SizeToContent == SizeToContent.Manual)
                {
                    userResized = true;
                    history.MaxHeight = double.PositiveInfinity;
                    history.Height = double.NaN;
                }
                if (follow)
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ScrollBottom);
            }
        };

        store.Changed += QueueRender;
        Loaded += async (_, _) => await InitializeAsync();
        Closing += OnClosing;
        monitor.Tick += (_, _) =>
        {
            if (currentPipelineState == PipelineState.Error ||
                (pipeline is not null && !pipeline.Completion.IsCompleted && currentPipelineState == PipelineState.Listening))
            {
                UpdateStatusDisplay();
            }
        };
        monitor.Start();
        ApplyTheme();
        ApplyUiLanguage();
        RefreshLanguages();
        Render();
    }

    async Task InitializeAsync()
    {
        try
        {
            IsEnabled = false;
            bool firstRun = persistSettings && !File.Exists(Path.Combine(AppContext.BaseDirectory, "data", "settings.json"));
            var loaded = persistSettings ? await settingsStore.LoadAsync() : new AppSettings();
            settings = LanguageSettings.Upgrade(string.IsNullOrEmpty(loaded.Asr.Provider) ? ProviderCatalog.DefaultSettings() : loaded);
            store.MaxHistory = settings.MaxHistory > 0 ? settings.MaxHistory : 2000;
            UiText.CurrentLanguage = settings.UiLanguage;
            ApplyTheme();
            ApplyUiLanguage();
            RefreshLanguages();
            var work = SystemParameters.WorkArea;
            Left = Math.Clamp(settings.WindowLeft ?? work.Left + (work.Width - Width) / 2, work.Left, Math.Max(work.Left, work.Right - Width));
            Top = Math.Clamp(settings.WindowTop ?? work.Bottom - 260, work.Top, Math.Max(work.Top, work.Bottom - 250));
            if (settingsStore.Warning is not null)
                Notify("设置无法读取或解密，已保护原文件。可在设置中备份后重新保存。");
            Render();
            initialized = true;
            if (settings.ClickThroughKey != "T") RegisterShortcut();
            if (firstRun && settingsStore.Warning is null && !closing)
                _ = Dispatcher.InvokeAsync(ShowWelcome);
        }
        catch { Notify("设置读取失败，已暂停自动保存，请检查配置文件。"); }
        finally { IsEnabled = !closing; }
    }

    async Task<bool> SaveSettingsAsync(AppSettings? value = null, bool recoveryConfirmed = false)
    {
        if (!persistSettings)
            return true;
        try
        {
            if (!initialized || (settingsStore.Warning is not null && !recoveryConfirmed))
            {
                Notify("原设置文件受保护，未自动保存。请在设置中确认备份后保存。");
                return false;
            }
            if (recoveryConfirmed)
                await settingsStore.SaveWithRecoveryBackupAsync(value ?? settings);
            else
                await settingsStore.SaveAsync(value ?? settings);
            return true;
        }
        catch
        {
            Notify("设置保存失败，请检查软件目录写入权限");
            return false;
        }
    }

    async Task RunActionAsync(Func<Task> action)
    {
        if (closing || !actionGate.Wait(0))
            return;
        start.IsEnabled = false;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            if (!pipelineCleanupFailed)
                Notify(ex is InvalidOperationException ? ex.Message : "操作失败，请检查音频资源或服务配置后重试");
        }
        finally
        {
            start.IsEnabled = !closing;
            actionGate.Release();
        }
    }

    Task OpenSettingsAsync() => OpenSettingsCoreAsync();

    Task OpenSettingsCoreAsync()
    {
        if (closing)
            return Task.CompletedTask;
        if (settingsWindow is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return Task.CompletedTask;
        }

        var openingSettings = settings;
        SettingsWindow? window = null;
        window = new SettingsWindow(openingSettings, ApplyLiveOpacity,
            value => SaveSettingsFromWindowAsync(window!, openingSettings, value));
        window.CheckShortcut = ShortcutAvailable;
        window.RefreshShortcut();
        settingsWindow = window;
        window.Closed += (_, _) =>
        {
            if (!ReferenceEquals(settingsWindow, window))
                return;
            settingsWindow = null;
            if (!window.Saved)
                ApplyTheme();
        };
        window.Show();
        return Task.CompletedTask;
    }

    async Task SaveSettingsFromWindowAsync(SettingsWindow window, AppSettings openingSettings, AppSettings value)
    {
        if (closing || !ReferenceEquals(settingsWindow, window) || settingsSavePending)
            throw new OperationCanceledException();
        settingsSavePending = true;
        try
        {
            await actionGate.WaitAsync();
            try
            {
                if (closing || !ReferenceEquals(settingsWindow, window))
                    throw new OperationCanceledException();
                start.IsEnabled = false;
                await ApplySettingsResultAsync(MergeSettingsDraft(openingSettings, value, settings), window);
            }
            finally
            {
                start.IsEnabled = !closing;
                actionGate.Release();
            }
        }
        finally
        {
            settingsSavePending = false;
        }
    }

    internal async Task ApplySettingsResultAsync(AppSettings newSettings, SettingsWindow? origin = null)
    {
        if (closing || (origin is not null && !ReferenceEquals(settingsWindow, origin)))
            throw new OperationCanceledException();
        var wasRunning = pipeline is not null && !pipeline.Completion.IsCompleted;
        var pipelineChanged = HasPipelineConfigChanged(settings, newSettings);
        var languageChanged = settings.SourceLanguage != newSettings.SourceLanguage ||
            settings.Asr.Language != newSettings.Asr.Language || settings.TargetLanguage != newSettings.TargetLanguage;
        var resumeLive = wasRunning && !demoActive;
        if ((languageChanged || (pipelineChanged && resumeLive)) &&
            ProviderLanguages.ValidateSettings(newSettings, credentials: resumeLive) is { } problem)
            throw new ArgumentException(problem);
        bool recover = origin is not null && settingsStore.Warning is not null;
        if (recover && MessageBox.Show(origin!, "原设置无法读取或解密。是否备份原文件为 settings.json.*.bak 并保存当前设置？",
            "恢复设置", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            throw new OperationCanceledException();
        if (pipelineChanged) batchStop?.Cancel();
        if (pipelineChanged && wasRunning)
            await StopCaptureCoreAsync(StopReason.Reconfigure);
        if (closing || (origin is not null && !ReferenceEquals(settingsWindow, origin)))
        {
            if (!closing && pipelineChanged && resumeLive)
                await StartConfiguredPipelineAsync();
            throw new OperationCanceledException();
        }
        if (origin is not null && !origin.BeginCommit())
            throw new OperationCanceledException();
        bool persisted = false;
        try
        {
            if (!await SaveSettingsAsync(newSettings, recover))
                throw new IOException();
            persisted = true;
            bool shortcutChanged = settings.ClickThroughKey != newSettings.ClickThroughKey;
            settings = newSettings;
            if (shortcutChanged || !hotkeyRegistered) RegisterShortcut();
            if (closing)
                throw new OperationCanceledException();
            store.MaxHistory = settings.MaxHistory > 0 ? settings.MaxHistory : 2000;
            if (pipelineChanged && languageChanged && !resumeLive)
                store.BeginSession();
            UiText.CurrentLanguage = settings.UiLanguage;
            ApplyTheme();
            ApplyUiLanguage();
            RefreshLanguages();
            Render();

            if (!pipelineChanged)
                return;
            if (resumeLive)
                await StartConfiguredPipelineAsync(languageChanged);
            else
                Notify("设置已保存 · 点击开始");
        }
        catch
        {
            if (!persisted && !closing && pipelineChanged && resumeLive)
                await StartConfiguredPipelineAsync();
            throw;
        }
        finally { origin?.EndCommit(); }
    }

    static AppSettings MergeSettingsDraft(AppSettings opening, AppSettings draft, AppSettings latest)
    {
        var sourceChanged = draft.SourceLanguage != opening.SourceLanguage;
        var targetChanged = draft.TargetLanguage != opening.TargetLanguage;
        var sourceId = sourceChanged ? draft.SourceLanguage : latest.SourceLanguage;
        var asr = AsrDraftEqual(opening.Asr, draft.Asr) ? latest.Asr : draft.Asr;
        if (asr.Language != sourceId)
            asr = asr with { Language = sourceId };
        var translation = TranslationConfigsEqual(opening.Translation, draft.Translation) ? latest.Translation : draft.Translation;

        Dictionary<string, AsrConfiguration>? asrProfiles = null;
        foreach (var (id, profile) in draft.AsrProfiles)
        {
            var original = opening.AsrProfiles.GetValueOrDefault(id) ?? (opening.Asr.Provider == id ? opening.Asr : null);
            if (AsrDraftEqual(original, profile))
                continue;
            asrProfiles ??= new(latest.AsrProfiles);
            asrProfiles[id] = profile;
        }
        if (!Equals((asrProfiles ?? latest.AsrProfiles).GetValueOrDefault(asr.Provider), asr))
        {
            asrProfiles ??= new(latest.AsrProfiles);
            asrProfiles[asr.Provider] = asr;
        }

        Dictionary<string, TranslationConfiguration>? translationProfiles = null;
        foreach (var (id, profile) in draft.TranslationProfiles)
        {
            var original = opening.TranslationProfiles.GetValueOrDefault(id) ??
                (opening.Translation.Provider == id ? opening.Translation : null);
            if (TranslationConfigsEqual(original, profile))
                continue;
            translationProfiles ??= new(latest.TranslationProfiles);
            translationProfiles[id] = profile;
        }
        if (!Equals((translationProfiles ?? latest.TranslationProfiles).GetValueOrDefault(translation.Provider), translation))
        {
            translationProfiles ??= new(latest.TranslationProfiles);
            translationProfiles[translation.Provider] = translation;
        }

        translation = translation with { Mode = latest.Translation.Mode };
        if (translationProfiles is not null) translationProfiles[translation.Provider] = translation;
        var merged = latest with
        {
            ClickThroughKey = draft.ClickThroughKey != opening.ClickThroughKey ? draft.ClickThroughKey : latest.ClickThroughKey,
            UiLanguage = draft.UiLanguage != opening.UiLanguage ? draft.UiLanguage : latest.UiLanguage,
            Theme = draft.Theme != opening.Theme ? draft.Theme : latest.Theme,
            FallbackTranslationProviderId = draft.FallbackTranslationProviderId != opening.FallbackTranslationProviderId ? draft.FallbackTranslationProviderId : latest.FallbackTranslationProviderId,
            FallbackEnabled = draft.FallbackEnabled != opening.FallbackEnabled ? draft.FallbackEnabled : latest.FallbackEnabled,
            FallbackCostConsent = draft.FallbackCostConsent != opening.FallbackCostConsent ? draft.FallbackCostConsent : latest.FallbackCostConsent,
            Asr = asr,
            Translation = translation,
            AsrProfiles = asrProfiles ?? latest.AsrProfiles,
            TranslationProfiles = translationProfiles ?? latest.TranslationProfiles,
            SourceLanguage = sourceId,
            TargetLanguage = targetChanged ? draft.TargetLanguage : latest.TargetLanguage,
            FontSize = draft.FontSize != opening.FontSize ? draft.FontSize : latest.FontSize,
            ShowSource = draft.ShowSource != opening.ShowSource ? draft.ShowSource : latest.ShowSource,
            Topmost = draft.Topmost != opening.Topmost ? draft.Topmost : latest.Topmost,
            AudioDeviceId = draft.AudioDeviceId != opening.AudioDeviceId ? draft.AudioDeviceId : latest.AudioDeviceId,
            BackgroundOpacity = draft.BackgroundOpacity != opening.BackgroundOpacity ? draft.BackgroundOpacity : latest.BackgroundOpacity
        };
        return sourceChanged || targetChanged
            ? LanguageSettings.Select(merged, merged.SourceLanguage, merged.TargetLanguage)
            : merged;
    }

    static bool AsrDraftEqual(AsrConfiguration? a, AsrConfiguration? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        // SourceLanguage owns the active language; a stale draft must not undo a main-window language switch.
        return a.Provider == b.Provider && a.ApiKey == b.ApiKey &&
            a.Endpoint == b.Endpoint && a.Model == b.Model &&
            DictionariesEqual(a.Options, b.Options) && DictionariesEqual(a.Secrets, b.Secrets);
    }

    internal static bool HasPipelineConfigChanged(AppSettings a, AppSettings b)
    {
        if (a.AudioDeviceId != b.AudioDeviceId) return true;
        if (a.SourceLanguage != b.SourceLanguage) return true;
        if (a.TargetLanguage != b.TargetLanguage) return true;
        if (a.FallbackEnabled != b.FallbackEnabled) return true;
        if (a.FallbackCostConsent != b.FallbackCostConsent) return true;
        if (a.FallbackTranslationProviderId != b.FallbackTranslationProviderId) return true;

        if (a.Asr.Provider != b.Asr.Provider ||
            a.Asr.ApiKey != b.Asr.ApiKey ||
            a.Asr.Endpoint != b.Asr.Endpoint ||
            a.Asr.Model != b.Asr.Model ||
            a.Asr.Language != b.Asr.Language ||
            !DictionariesEqual(a.Asr.Options, b.Asr.Options) ||
            !DictionariesEqual(a.Asr.Secrets, b.Asr.Secrets))
            return true;

        if (!TranslationConfigsEqual(a.Translation, b.Translation))
            return true;

        if (b.FallbackEnabled && !string.IsNullOrEmpty(b.FallbackTranslationProviderId))
        {
            a.TranslationProfiles.TryGetValue(b.FallbackTranslationProviderId, out var backupA);
            b.TranslationProfiles.TryGetValue(b.FallbackTranslationProviderId, out var backupB);
            if (!TranslationConfigsEqual(backupA, backupB))
                return true;
        }

        return false;
    }

    static bool TranslationConfigsEqual(TranslationConfiguration? a, TranslationConfiguration? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.Provider == b.Provider &&
               a.ApiKey == b.ApiKey &&
               a.Endpoint == b.Endpoint &&
               a.Model == b.Model &&
               a.DebounceMilliseconds == b.DebounceMilliseconds &&
               a.TimeoutSeconds == b.TimeoutSeconds &&
               a.ContextSentences == b.ContextSentences &&
               a.ContextCharacterBudget == b.ContextCharacterBudget &&
               a.EnableContextAwareTranslation == b.EnableContextAwareTranslation &&
               a.SemanticWaitMilliseconds == b.SemanticWaitMilliseconds &&
               GlossaryEqual(a.Glossary, b.Glossary) &&
               DictionariesEqual(a.Options, b.Options) &&
               DictionariesEqual(a.Secrets, b.Secrets);
    }

    static bool GlossaryEqual(List<GlossaryEntry>? x, List<GlossaryEntry>? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x is null || y is null) return false;
        if (x.Count != y.Count) return false;
        for (int i = 0; i < x.Count; i++)
            if (x[i] != y[i]) return false;
        return true;
    }

    static bool DictionariesEqual(Dictionary<string, string>? x, Dictionary<string, string>? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x is null || y is null) return false;
        if (x.Count != y.Count) return false;
        foreach (var (k, v) in x)
        {
            if (!y.TryGetValue(k, out var vy) || v != vy) return false;
        }
        return true;
    }

    internal void ApplyLiveOpacity(double opacity)
    {
        DesktopTheme.Apply(this, settings.Theme, opacity);
    }

    Task ToggleCaptureAsync() => RunActionAsync(async () =>
    {
        if (pipeline is not null && !pipeline.Completion.IsCompleted)
        {
            await StopCaptureCoreAsync(StopReason.UserStop);
            return;
        }
        if (ProviderLanguages.ValidateSettings(settings) is { } validation)
        {
            SetStatus(validation, PipelineState.Error);
            await OpenSettingsCoreAsync();
            return;
        }
        await StartConfiguredPipelineAsync();
    });

    async Task StartPipelineAsync(IAudioSource audio, IAsrProvider asr, ITranslationProvider translator, bool clearOnReady = false, bool demo = false)
    {
        if (pipeline is not null)
        {
            SetStatus("前次资源尚未释放，正在尝试清理…", PipelineState.Stopping);
            try
            {
                await pipeline.DisposeAsync();
                pipeline = null;
                demoActive = false;
                pipelineCleanupFailed = false;
            }
            catch (Exception ex)
            {
                pipelineCleanupFailed = true;
                SetStatus($"前次音频或服务资源无法释放: {ex.Message}，禁止重复启动", PipelineState.Error);
                throw new InvalidOperationException("Previous pipeline failed to clean up.", ex);
            }
        }
        batchStop?.Cancel();
        demoActive = demo;
        pipeline = new(audio, asr, translator, settings, store) { ClearStoreOnStart = clearOnReady };
        await StartPipelineInstanceAsync(pipeline);
    }

    async Task StartPipelineInstanceAsync(CaptionPipeline current)
    {
        if (pipeline is not null && !ReferenceEquals(pipeline, current))
        {
            if (pipelineCleanupFailed || !pipeline.Completion.IsCompleted)
            {
                SetStatus("前次资源释放失败，禁止启动新管线", PipelineState.Error);
                throw new InvalidOperationException("Previous pipeline failed to clean up.");
            }
        }
        pipeline = current;
        current.StatusChanged += s => Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(current, pipeline))
                return;
            SetStatus(s.Message, s.State, s.DroppedChunks);
        });
        current.AudioLevelChanged += level =>
        {
            if (level > 0.005)
                Interlocked.Exchange(ref lastAudibleTicks, DateTimeOffset.UtcNow.Ticks);
        };
        Interlocked.Exchange(ref lastAudibleTicks, 0);
        await current.StartAsync();
        if (demoActive) demoSessions.Add(current.UserSessionId);
    }

    async Task StopCaptureCoreAsync(StopReason reason = StopReason.UserStop)
    {
        Interlocked.Exchange(ref lastAudibleTicks, 0);
        batchStop?.Cancel();
        if (pipeline is null)
            return;
        var previous = pipeline;
        try
        {
            if (reason == StopReason.Reconfigure)
            {
                store.BeginSession(false);
                await previous.StopAsync(StopReason.Reconfigure);
                await previous.DisposeAsync();
            }
            else
            {
                await previous.StopAsync(reason);
                await previous.DisposeAsync();
            }
            if (ReferenceEquals(previous, pipeline))
            {
                pipeline = null;
                demoActive = false;
                pipelineCleanupFailed = false;
            }
            SetStatus("准备就绪 · 点击开始采集系统音频", PipelineState.Stopped);
            if (reason == StopReason.UserStop && previous.TailIncomplete)
                Notify("已停止，尾部识别或翻译未完成，请检查最后几句。");
        }
        catch (Exception ex)
        {
            pipelineCleanupFailed = true;
            SetStatus($"停止或清理异常: {ex.Message}，请重试停止或检查配置", PipelineState.Error);
            throw;
        }
    }

    async Task StartConfiguredPipelineAsync(bool clearOnReady = false)
    {
        if (pipelineCleanupFailed && pipeline is not null)
        {
            SetStatus("前次资源尚未释放，正在尝试强制清理…", PipelineState.Stopping);
            try
            {
                await pipeline.DisposeAsync();
                pipeline = null;
                demoActive = false;
                pipelineCleanupFailed = false;
            }
            catch (Exception ex)
            {
                SetStatus($"前次音频或服务资源无法释放: {ex.Message}，禁止重复启动", PipelineState.Error);
                throw new InvalidOperationException($"前次音频或服务资源无法释放: {ex.Message}，禁止重复启动", ex);
            }
        }

        if (TestPipelineFactory is { } factory)
        {
            var next = factory(settings, store);
            next.ClearStoreOnStart = clearOnReady;
            demoActive = false;
            await StartPipelineInstanceAsync(next);
        }
        else
            await StartPipelineAsync(new WasapiAudioSource(settings.AudioDeviceId), ProviderCatalog.CreateAsr(settings.Asr), ProviderCatalog.CreateTranslator(settings), clearOnReady);
    }

    internal Task ApplyLanguageAsync(string sourceId, string targetId) => RunActionAsync(async () =>
    {
        var candidate = LanguageSettings.Select(settings, sourceId, targetId);
        if (ProviderLanguages.ValidateSettings(candidate, credentials: !demoActive) is { } invalid)
        {
            RefreshLanguages();
            Notify(invalid);
            return;
        }
        var resumeLive = !demoActive && pipeline is not null && !pipeline.Completion.IsCompleted;
        if (!await SaveSettingsAsync(candidate))
        {
            RefreshLanguages();
            return;
        }
        await StopCaptureCoreAsync(StopReason.Reconfigure);
        settings = candidate;
        RefreshLanguages();
        if (resumeLive)
            await StartConfiguredPipelineAsync(clearOnReady: true);
        else
        {
            store.BeginSession();
            Render();
            Notify(LanguageRegistry.Same(settings.SourceLanguage, settings.TargetLanguage) ? "同语言直通 · 无需翻译服务调用" : "语言已更新 · 点击开始");
        }
    });

    internal Task SwapLanguagesAsync()
    {
        if (settings.SourceLanguage == "auto")
        {
            Notify("自动检测不能作为目标语言，请先明确选择源语言。");
            return Task.CompletedTask;
        }
        return ApplyLanguageAsync(settings.TargetLanguage, settings.SourceLanguage);
    }

    void RefreshLanguages()
    {
        sourceLanguage.Configure(settings.SourceLanguage, ProviderLanguages.AsrChoices(settings.Asr), settings.RecentLanguages);
        targetLanguage.Configure(settings.TargetLanguage, ProviderLanguages.TargetChoices(settings.Translation), settings.RecentLanguages, settings.Translation.Provider is "GroqLlm" or "OpenAiCompatible");
        var s = LanguageRegistry.Find(settings.SourceLanguage)?.Name ?? settings.SourceLanguage;
        var t = LanguageRegistry.Find(settings.TargetLanguage)?.Name ?? settings.TargetLanguage;
        languageTrigger.Content = $"{s} → {t}  ▾";
        languageTrigger.ToolTip = UiText.CurrentLanguage switch
        {
            "en" => $"Current: {s} → {t} (Click to change)",
            "ja" => $"現在の言語: {s} → {t}（クリックして変更）",
            _ => $"当前语言：{s} → {t}（点击更改）"
        };
    }

    void ApplyTheme()
    {
        Topmost = settings.Topmost;
        DesktopTheme.Apply(this, settings.Theme, settings.BackgroundOpacity);
        source.SetResourceReference(Control.ForegroundProperty, "Muted");
        target.SetResourceReference(Control.ForegroundProperty, "Ink");
        history.SetResourceReference(Control.ForegroundProperty, "Ink");
        history.ItemTemplate = null;
    }

    void ApplyUiLanguage()
    {
        Title = UiText.AppTitle;
        expand.Content = expanded ? UiText.Collapse : UiText.Expand;
        expand.ToolTip = expanded ? UiText.CollapseTip : UiText.ExpandTip;
        sourceBtn.Content = UiText.SourceBtn;
        sourceBtn.ToolTip = UiText.SourceBtnTip;
        fontBtn.Content = UiText.FontBtn;
        fontBtn.ToolTip = UiText.FontBtnTip;
        settingsBtn.Content = "⚙";
        settingsBtn.ToolTip = UiText.SettingsBtnTip;
        closeBtn.ToolTip = UiText.CloseBtnTip;
        bottom.Content = UiText.BackToBottom;
        bottom.ToolTip = UiText.BackToBottomTip;
        swap.ToolTip = UiText.SwapLanguagesTip;
        langTitle.Text = UiText.LangTitle;
        sourceBoxLabel.Text = UiText.SourceBoxLabel;
        targetBoxLabel.Text = UiText.TargetBoxLabel;
        providerNoticeText.Text = UiText.ProviderNoticeText;
        RebuildContextMenu();
        UpdateStatusDisplay();
    }

    void RebuildContextMenu()
    {
        var menu = new ContextMenu();
        MenuItem demo = new() { Header = UiText.MenuDemo };
        demo.Click += async (_, _) => await StartDemoAsync();
        menu.Items.Add(demo);
        MenuItem clickThrough = new() { Header = ShortcutText(UiText.MenuClickThrough), IsCheckable = true, IsChecked = isClickThrough,
            IsEnabled = hotkeyRegistered || isClickThrough, ToolTip = hotkeyRegistered ? null : ShortcutText(UiText.TipHotkeyRegisterFailed) };
        ToolTipService.SetShowOnDisabled(clickThrough, true);
        clickThrough.Click += (_, _) => ToggleClickThrough();
        menu.Items.Add(clickThrough);
        AddQuickActions(menu);

        menu.Items.Add(new Separator());

        MenuItem copy = new() { Header = UiText.MenuCopy };
        copy.Click += (_, _) => CopyCaption();
        menu.Items.Add(copy);

        var exportItem = new MenuItem { Header = UiText.MenuExportSubtitles };
        var srtItem = new MenuItem { Header = UiText.ExportSrt };
        srtItem.Click += (_, _) => ExportSubtitles("srt");
        exportItem.Items.Add(srtItem);
        var vttItem = new MenuItem { Header = UiText.ExportVtt };
        vttItem.Click += (_, _) => ExportSubtitles("vtt");
        exportItem.Items.Add(vttItem);
        var txtItem = new MenuItem { Header = UiText.ExportTxt };
        txtItem.Click += (_, _) => ExportSubtitles("txt");
        exportItem.Items.Add(txtItem);
        menu.Items.Add(exportItem);

        MenuItem clear = new() { Header = UiText.MenuClearHistory };
        clear.Click += (_, _) =>
        {
            batchStop?.Cancel();
            store.Clear();
            paragraphs.Clear();
            source.Text = "";
            target.Text = "";
            Notify("字幕记录已清空");
        };
        menu.Items.Add(clear);

        menu.Items.Add(new Separator());

        MenuItem exit = new() { Header = UiText.MenuExit };
        exit.Click += async (_, _) => await CloseAsync();
        menu.Items.Add(exit);

        ContextMenu = menu;
    }

    public Task StartDemoAsync() => RunActionAsync(async () =>
    {
        await StopCaptureCoreAsync(StopReason.Reconfigure);
        await StartPipelineAsync(new DemoAudioSource(), new DemoAsrProvider(), new DemoTranslationProvider(), demo: true);
        SetStatus("本地演示 · 合成字幕，无音频采集或网络请求", PipelineState.Listening);
    });

    void QueueRender()
    {
        if (Dispatcher.HasShutdownStarted)
            return;
        lock (store)
        {
            if (renderQueued)
                return;
            renderQueued = true;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            lock (store)
                renderQueued = false;
            Render();
        });
    }

    public void SetExpanded(bool value)
    {
        expanded = value;
        userResized = false;
        expand.Content = value ? UiText.Collapse : UiText.Expand;
        expand.ToolTip = value ? UiText.CollapseTip : UiText.ExpandTip;
        SizeToContent = SizeToContent.Height;
        var size = settings.FontSize == "small" ? 16 : settings.FontSize == "large" ? 32 : 20;
        var line = size == 16 ? 24 : size == 32 ? 44 : 28;
        if (value)
        {
            history.MaxHeight = 360;
            history.Height = double.NaN;
        }
        else
        {
            history.MaxHeight = Math.Max(76, line * 3.4);
            history.Height = double.NaN;
        }
        Render();
    }

    void Render()
    {
        var size = settings.FontSize == "small" ? 16 : settings.FontSize == "large" ? 32 : 20;
        var line = size == 16 ? 24 : size == 32 ? 44 : 28;
        source.FontSize = size * 0.85;
        target.FontSize = size;
        target.FontWeight = FontWeights.SemiBold;
        TextBlock.SetLineHeight(source, line);
        TextBlock.SetLineHeight(target, line);
        sourceViewport.MaxHeight = targetViewport.MaxHeight = line * 2;
        sourceViewport.Visibility = settings.ShowSource ? Visibility.Visible : Visibility.Collapsed;

        if (!userResized)
        {
            if (expanded)
            {
                history.MaxHeight = 360;
                history.Height = double.NaN;
            }
            else
            {
                history.MaxHeight = Math.Max(76, line * 3.4);
                history.Height = double.NaN;
            }
        }
        else
        {
            history.MaxHeight = double.PositiveInfinity;
            history.Height = double.NaN;
        }

        int first = renderCache.Refresh(store);
        var rows = renderCache.Rows;
        var text = renderCache.Compact;
        source.Text = text.Source.Length > 0 ? text.Source : UiText.PlaceholderSource;
        target.Text = text.Source.Length > 0 && text.Translation.Length > 0 ? text.Translation : (rows.Count > 0 ? "" : UiText.PlaceholderTarget);

        compact.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        history.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var updated = renderCache.Paragraphs;
        for (int i = Math.Min(first, paragraphs.Count); i < updated.Count; i++)
        {
            if (i >= paragraphs.Count)
            {
                paragraphs.Add(updated[i]);
            }
            else if (paragraphs[i].SessionId == updated[i].SessionId)
            {
                if (!Equals(paragraphs[i], updated[i]))
                {
                    paragraphs[i].UpdateFrom(updated[i]);
                }
            }
            else
            {
                paragraphs[i] = updated[i];
            }
        }
        while (paragraphs.Count > updated.Count)
            paragraphs.RemoveAt(paragraphs.Count - 1);

        if (rows.Count > 0)
        {
            var latest = rows[^1];
            var elapsed = Stopwatch.GetElapsedTime(latest.ReceivedTimestamp);
            if (elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(1))
            {
                UiRenderLatency.Record(elapsed);
                if (pipeline is not null && !pipeline.Completion.IsCompleted)
                {
                    pipeline.UiRenderLatency.Record(elapsed);
                }
            }
        }

        if (history.ItemTemplate is null || historyFont != size || historyShowSource != settings.ShowSource)
        {
            history.ItemTemplate = ParagraphTemplate(size, line, settings.ShowSource);
            historyFont = size;
            historyShowSource = settings.ShowSource;
            historyScroller = null;
        }
        historyScroller = EnsureHistoryScroller();
        CaptionDiagnostics.Record("ui", "render", store.CurrentSession, text.SegmentId, text.Revision,
            text.Source.Length, text.Translation.Length, rows.Count,
            $"expanded={expanded};follow={follow};history={history.Visibility};paragraphs={paragraphs.Count};offset={historyScroller?.VerticalOffset:F1}",
            sourceText: text.Source, translationText: text.Translation);

        if (follow)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ScrollBottom);

        bottom.Visibility = !follow && paragraphs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        if (!expanded)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                sourceViewport.ScrollToBottom();
                targetViewport.ScrollToBottom();
            });

        UpdateStatusDisplay();
    }

    DataTemplate ParagraphTemplate(double size, double line, bool showSource)
    {
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(StackPanel.MarginProperty, new Thickness(2, 4, 2, 4));
        void Add(string property, double s, Brush brush)
        {
            var text = new FrameworkElementFactory(typeof(TextBox));
            text.SetBinding(TextBox.TextProperty, new System.Windows.Data.Binding(property) { Mode = BindingMode.OneWay });
            text.SetValue(TextBox.IsReadOnlyProperty, true);
            text.SetValue(TextBox.IsReadOnlyCaretVisibleProperty, false);
            text.SetValue(TextBox.BackgroundProperty, Brushes.Transparent);
            text.SetValue(TextBox.BorderThicknessProperty, new Thickness(0));
            text.SetValue(TextBox.PaddingProperty, new Thickness(0));
            text.SetValue(TextBox.MarginProperty, new Thickness(0));
            text.SetValue(TextBox.FontSizeProperty, s);
            text.SetValue(TextBlock.LineHeightProperty, line);
            text.SetValue(TextBox.TextWrappingProperty, TextWrapping.Wrap);
            text.SetValue(TextBox.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
            text.SetValue(TextBox.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
            if (property == nameof(SubtitleParagraph.Translation))
                text.SetBinding(TextBox.OpacityProperty, new System.Windows.Data.Binding(nameof(SubtitleParagraph.TranslationOpacity)));
            text.SetResourceReference(TextBox.ForegroundProperty, property == nameof(SubtitleParagraph.Source) ? "Muted" : "Ink");
            panel.AppendChild(text);
        }
        if (showSource)
            Add(nameof(SubtitleParagraph.Source), size * 0.85, Brushes.Gray);
        Add(nameof(SubtitleParagraph.Translation), size, Brushes.White);

        var errorPanel = new FrameworkElementFactory(typeof(StackPanel));
        errorPanel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        errorPanel.SetValue(StackPanel.MarginProperty, new Thickness(0, 2, 0, 0));
        errorPanel.SetBinding(StackPanel.VisibilityProperty, new System.Windows.Data.Binding(nameof(SubtitleParagraph.HasError)) { Converter = (System.Windows.Data.IValueConverter)FindResource("BoolToVis") });

        var errText = new FrameworkElementFactory(typeof(TextBlock));
        errText.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(SubtitleParagraph.ErrorDisplay)));
        errText.SetValue(TextBlock.FontSizeProperty, 11.5);
        errText.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(229, 115, 115)));
        errText.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        errorPanel.AppendChild(errText);

        var retryBtn = new FrameworkElementFactory(typeof(Button));
        retryBtn.SetValue(Button.ContentProperty, UiText.Retry);
        retryBtn.SetValue(Button.FontSizeProperty, 11d);
        retryBtn.SetValue(Button.PaddingProperty, new Thickness(6, 1, 6, 1));
        retryBtn.SetValue(Button.MarginProperty, new Thickness(6, 0, 0, 0));
        retryBtn.SetValue(Button.VerticalAlignmentProperty, VerticalAlignment.Center);
        retryBtn.SetBinding(UIElement.IsEnabledProperty, new Binding(nameof(SubtitleParagraph.CanRetry)));
        retryBtn.AddHandler(Button.ClickEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is FrameworkElement fe && fe.DataContext is SubtitleParagraph p && p.CanRetry)
                RetryTranslation(p.SessionId, p.SegmentId, p.Revision);
        }));
        errorPanel.AppendChild(retryBtn);

        panel.AppendChild(errorPanel);
        return new() { VisualTree = panel };
    }

    internal bool RetryTranslation(long session, string segmentId, int revision)
    {
        if (pipeline is not null && !pipeline.Completion.IsCompleted)
            return pipeline.RetryTranslation(session, segmentId, revision);
        return false;
    }

    void ScrollBottom()
    {
        if (!follow)
            return;
        historyScroller = EnsureHistoryScroller();
        var scroller = historyScroller;
        if (scroller is not null)
            scroller.ScrollToBottom();
        else if (history.Items.Count > 0)
            history.ScrollIntoView(history.Items[history.Items.Count - 1]);
        bottom.Visibility = Visibility.Collapsed;
    }

    void Notify(string message)
    {
        operationNotice = message;
        UpdateStatusDisplay();
    }

    string? operationNotice;
    void SetStatus(string message, PipelineState state, long dropped = 0)
    {
        operationNotice = null;
        statusMessage = message;
        currentPipelineState = state;

        lastDroppedChunks = dropped;
        UpdateStatusDisplay();
    }

    void UpdateStatusDisplay()
    {
        var hasTranslationError = paragraphs.Any(p => p.HasError && (store.CurrentSession == 0 || p.SessionId == store.CurrentSession));
        var effectiveState = currentPipelineState;

        var tip = operationNotice is null ? statusMessage : statusMessage + " · " + operationNotice;
        if (lastDroppedChunks > 0)
            tip += $" · 已丢弃 {lastDroppedChunks} 个过期音频块";

        if (effectiveState == PipelineState.Listening)
        {
            if (hasTranslationError)
            {
                statusDot.Background = new SolidColorBrush(Color.FromRgb(255, 179, 0)); // Amber #FFB300
                statusText.Text = UiText.StatusTranslationError;
                statusText.Foreground = new SolidColorBrush(Color.FromRgb(255, 179, 0));
                start.Content = UiText.Stop;
                tip += " · " + UiText.TipUnfinishedTranslationError;
            }
            else
            {
                statusDot.Background = new SolidColorBrush(Color.FromRgb(76, 175, 80)); // Green #4CAF50
                statusText.Text = UiText.StatusListening;
                statusText.Foreground = new SolidColorBrush(Color.FromRgb(76, 175, 80));
                start.Content = UiText.Stop;
            }

            var lastAudible = Interlocked.Read(ref lastAudibleTicks);
            if (lastAudible == 0 || DateTimeOffset.UtcNow.Ticks - lastAudible > TimeSpan.FromSeconds(3).Ticks)
            {
                tip += " · " + UiText.TipNoAudioSignal;
            }
        }
        else
        {
            switch (effectiveState)
            {
                case PipelineState.Connecting:
                    statusDot.Background = new SolidColorBrush(Color.FromRgb(255, 193, 7)); // Yellow #FFC107
                    statusText.Text = UiText.StatusConnecting;
                    statusText.Foreground = new SolidColorBrush(Color.FromRgb(255, 193, 7));
                    start.Content = UiText.Stop;
                    break;
                case PipelineState.Retrying:
                    statusDot.Background = new SolidColorBrush(Color.FromRgb(255, 152, 0)); // Orange #FF9800
                    statusText.Text = UiText.StatusRetrying;
                    statusText.Foreground = new SolidColorBrush(Color.FromRgb(255, 152, 0));
                    start.Content = UiText.Stop;
                    break;
                case PipelineState.Stopping:
                    statusDot.Background = new SolidColorBrush(Color.FromRgb(200, 200, 200));
                    statusText.Text = UiText.StatusStopping;
                    statusText.Foreground = Brushes.Gray;
                    start.Content = UiText.Stop;
                    break;
                case PipelineState.Error:
                    statusDot.Background = new SolidColorBrush(Color.FromRgb(244, 67, 54)); // Red #F44336
                    statusText.Text = UiText.StatusError;
                    statusText.Foreground = new SolidColorBrush(Color.FromRgb(244, 67, 54));
                    start.Content = pipeline is not null && !pipeline.Completion.IsCompleted ? UiText.Stop : UiText.Retry;
                    break;
                case PipelineState.Stopped:
                default:
                    statusDot.Background = new SolidColorBrush(Color.FromRgb(158, 158, 158));
                    statusText.Text = UiText.StatusIdle;
                    statusText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                    start.Content = UiText.Start;
                    break;
            }
        }
        if (hotkeyRegistrationFailed)
            tip += " · " + ShortcutText(UiText.TipHotkeyRegisterFailed);
        noticeIcon.Text = hotkeyRegistrationFailed ? "⚠" : "ⓘ";
        noticeIcon.Visibility = hotkeyRegistrationFailed || operationNotice is not null ? Visibility.Visible : Visibility.Collapsed;
        statusBadge.ToolTip = tip;
    }

    public async Task CloseAsync()
    {
        if (allowClose || closing)
            return;
        closing = true;
        batchStop?.Cancel();
        settingsWindow?.ForceClose();
        monitor.Stop();
        IsEnabled = false;
        try
        {
            await actionGate.WaitAsync();
            await StopCaptureCoreAsync(StopReason.Shutdown);
            if (persistSettings && initialized && settingsStore.Warning is null)
            {
                settings = settings with
                {
                    WindowLeft = Left,
                    WindowTop = Top
                };
                await SaveSettingsAsync();
            }
        }
        catch { SetStatus("关闭时音频资源释放异常", PipelineState.Error); }
        finally
        {
            actionGate.Release();
            if (hotkeyRegistered && PresentationSource.FromVisual(this) is HwndSource src)
            {
                try
                {
                    if (!UnregisterHotKey(src.Handle, HOTKEY_ID_CLICKTHROUGH))
                    {
                        int err = Marshal.GetLastWin32Error();
                        CaptionDiagnostics.Record("ui", "hotkey-unregister-failed", detail: $"Win32Error={err}");
                    }
                }
                catch (Exception ex)
                {
                    CaptionDiagnostics.Record("ui", "hotkey-unregister-failed", detail: ex.Message);
                }
                hotkeyRegistered = false;
            }
            allowClose = true;
            if (!Dispatcher.HasShutdownStarted)
            {
                try { Close(); } catch { }
            }
        }
    }

    async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (allowClose)
            return;
        e.Cancel = true;
        if (closing)
            return;
        await CloseAsync();
    }

    void CopyCaption()
    {
        try
        {
            var p = history.SelectedItem as SubtitleParagraph ?? SubtitleProjection.Compact(store.Snapshot(), store.CurrentSession);
            Clipboard.SetText(p.Source + Environment.NewLine + p.Translation);
        }
        catch { Notify("无法写入剪贴板，请重试"); }
    }

    bool isClickThrough;

    public void ToggleClickThrough() => SetClickThrough(!isClickThrough);

    public void SetClickThrough(bool enable)
    {
        if (enable && !hotkeyRegistered)
        {
            Notify(ShortcutText(UiText.TipHotkeyRegisterFailed));
            return;
        }
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var style = GetWindowLongEx(hwnd, GWL_EXSTYLE).ToInt64();
        if (style == 0 && Marshal.GetLastWin32Error() != 0)
        {
            Notify(UiText.ClickThroughFailed);
            return;
        }
        var requested = enable ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT;
        var previous = SetWindowLongEx(hwnd, GWL_EXSTYLE, new IntPtr(requested));
        if (previous == IntPtr.Zero && Marshal.GetLastWin32Error() != 0)
        {
            RebuildContextMenu();
            Notify(UiText.ClickThroughFailed);
            return;
        }
        isClickThrough = enable;
        RebuildContextMenu();
        Notify(enable ? ShortcutText(UiText.ClickThroughEnabled) : UiText.ClickThroughDisabled);
    }

    void ExportSubtitles(string format)
    {
        try
        {
            var rows = store.Snapshot();
            if (rows.Count == 0)
            {
                Notify(UiText.ExportNoSubtitles);
                return;
            }

            var defaultName = $"subtitles_{DateTime.Now:yyyyMMdd_HHmmss}.{format.ToLowerInvariant()}";
            var filter = format.ToLowerInvariant() switch
            {
                "srt" => "SubRip Subtitle (*.srt)|*.srt|All Files (*.*)|*.*",
                "vtt" => "WebVTT Subtitle (*.vtt)|*.vtt|All Files (*.*)|*.*",
                _ => "Plain Text (*.txt)|*.txt|All Files (*.*)|*.*"
            };

            var sfd = new Microsoft.Win32.SaveFileDialog
            {
                FileName = defaultName,
                Filter = filter,
                DefaultExt = "." + format.ToLowerInvariant()
            };

            if (sfd.ShowDialog(this) == true)
            {
                string content = format.ToLowerInvariant() switch
                {
                    "srt" => SubtitleExporter.ToSrt(rows, includeProvisional: false),
                    "vtt" => SubtitleExporter.ToVtt(rows, includeProvisional: false),
                    _ => SubtitleExporter.ToText(rows, includeProvisional: false)
                };

                File.WriteAllText(sfd.FileName, content, System.Text.Encoding.UTF8);
                Notify(string.Format(UiText.ExportSuccess, Path.GetFileName(sfd.FileName)));
            }
        }
        catch (Exception ex)
        {
            Notify("导出字幕失败: " + ex.Message);
        }
    }

    internal bool TestHotkeyConflict { get; init; }
    internal void TestExportEmpty() => ExportSubtitles("srt");
    internal bool TestClickThrough => isClickThrough;
    internal void TestSetClickThrough(bool enable) => SetClickThrough(enable);

    internal AppSettings TestSettings => settings;
    internal void TestConfigure(AppSettings value) { settings = LanguageSettings.Upgrade(value); ApplyTheme(); RefreshLanguages(); Render(); }
    internal Task TestStartAsync() => RunActionAsync(() => StartConfiguredPipelineAsync());
    internal Task TestStopCaptureAsync(StopReason reason = StopReason.UserStop) => RunActionAsync(() => StopCaptureCoreAsync(reason));
    internal Task TestToggleCaptureAsync() => ToggleCaptureAsync();
    internal bool TestPipelineCleanupFailed => pipelineCleanupFailed;
    internal string TestStatus => operationNotice ?? statusMessage;
    internal bool TestRunning => pipeline is not null && !pipeline.Completion.IsCompleted;
    internal LanguagePicker TestSourcePicker => sourceLanguage;
    internal LanguagePicker TestTargetPicker => targetLanguage;
    internal SubtitleStore TestStore => store;
    internal string TestSource => source.Text;
    internal string TestTarget => target.Text;
    internal int TestHistoryCount => history.Items.Count;
    internal IReadOnlyList<SubtitleParagraph> TestVisibleParagraphs => paragraphs.ToArray();
    internal LatencyMonitor TestUiLatency => UiRenderLatency;
    internal bool TestFollowing => follow;
    internal ScrollViewer? TestScroller => EnsureHistoryScroller();
    internal double TestCompactOffset => Math.Max(sourceViewport.VerticalOffset, EnsureHistoryScroller()?.VerticalOffset ?? 0);
    internal ListBox TestHistory => history;
    internal Button TestBottomButton => bottom;
    internal string TestStatusText => statusText.Text;
    internal string TestStatusTip => statusBadge.ToolTip as string ?? "";
    internal string TestStartButtonContent => start.Content as string ?? "";
    internal Task TestOpenSettingsAsync() => OpenSettingsAsync();
    internal SettingsWindow? TestSettingsWindow => settingsWindow;
    internal void TestOpenSettingsCancel()
    {
        _ = OpenSettingsAsync();
        settingsWindow?.Close();
    }
    internal void TestOnAudioLevelChanged(double level)
    {
        if (level > 0.005)
            Interlocked.Exchange(ref lastAudibleTicks, DateTimeOffset.UtcNow.Ticks);
    }
    internal Task TestApplySettingsResultAsync(AppSettings newSettings) => ApplySettingsResultAsync(newSettings);
    internal void TestSetAudibleTicks(long ticks) => Interlocked.Exchange(ref lastAudibleTicks, ticks);
    internal void TestUpdateStatusDisplay() => UpdateStatusDisplay();
    internal void TestSetFollowing(bool value) => follow = value;
    internal void TestScrollBottom() => ScrollBottom();
    internal void TestSetUserResized(bool value)
    {
        userResized = value;
        if (value)
        {
            SizeToContent = SizeToContent.Manual;
            history.MaxHeight = double.PositiveInfinity;
            history.Height = double.NaN;
        }
    }

    internal static ScrollViewer? FindScroller(DependencyObject element)
    {
        if (element is ScrollViewer viewer)
            return viewer;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var found = FindScroller(VisualTreeHelper.GetChild(element, i));
            if (found is not null)
                return found;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    const int WM_NCHITTEST = 0x0084;
    const int WM_SIZING = 0x0214;
    const int WM_HOTKEY = 0x0312;
    const int HOTKEY_ID_CLICKTHROUGH = 9001;
    const uint MOD_ALT = 0x0001;
    const uint MOD_CONTROL = 0x0002;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int GWL_EXSTYLE = -20;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr", SetLastError = true)]
    static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
    static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
    static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
    static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    static IntPtr GetWindowLongEx(IntPtr hWnd, int nIndex)
    {
        if (IntPtr.Size == 8)
            return GetWindowLongPtr64(hWnd, nIndex);
        return new IntPtr(GetWindowLong32(hWnd, nIndex));
    }

    static IntPtr SetWindowLongEx(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
    {
        if (IntPtr.Size == 8)
            return SetWindowLongPtr64(hWnd, nIndex, dwNewLong);
        return new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
    }

    const int HTLEFT = 10;
    const int HTRIGHT = 11;
    const int HTTOP = 12;
    const int HTTOPLEFT = 13;
    const int HTTOPRIGHT = 14;
    const int HTBOTTOM = 15;
    const int HTBOTTOMLEFT = 16;
    const int HTBOTTOMRIGHT = 17;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
            RegisterShortcut();
        }
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID_CLICKTHROUGH)
        {
            ToggleClickThrough();
            handled = true;
            return IntPtr.Zero;
        }
        if (msg == WM_SIZING)
        {
            userResized = true;
            if (SizeToContent != SizeToContent.Manual)
                SizeToContent = SizeToContent.Manual;
            history.MaxHeight = double.PositiveInfinity;
            history.Height = double.NaN;
        }
        else if (msg == WM_NCHITTEST)
        {
            if (GetWindowRect(hwnd, out RECT rect))
            {
                long val = lParam.ToInt64();
                short screenX = unchecked((short)(val & 0xFFFF));
                short screenY = unchecked((short)((val >> 16) & 0xFFFF));
                int x = screenX - rect.Left;
                int y = screenY - rect.Top;
                int w = rect.Right - rect.Left;
                int h = rect.Bottom - rect.Top;

                const int border = 7;
                const int corner = 14;

                bool isLeft = x < border;
                bool isRight = x >= w - border;
                bool isTop = y < border;
                bool isBottom = y >= h - border;

                if (x < corner && y < corner) { handled = true; return (IntPtr)HTTOPLEFT; }
                if (x >= w - corner && y < corner) { handled = true; return (IntPtr)HTTOPRIGHT; }
                if (x < corner && y >= h - corner) { handled = true; return (IntPtr)HTBOTTOMLEFT; }
                if (x >= w - corner && y >= h - corner) { handled = true; return (IntPtr)HTBOTTOMRIGHT; }

                if (isLeft) { handled = true; return (IntPtr)HTLEFT; }
                if (isRight) { handled = true; return (IntPtr)HTRIGHT; }
                if (isTop) { handled = true; return (IntPtr)HTTOP; }
                if (isBottom) { handled = true; return (IntPtr)HTBOTTOM; }
            }
        }
        return IntPtr.Zero;
    }
}
