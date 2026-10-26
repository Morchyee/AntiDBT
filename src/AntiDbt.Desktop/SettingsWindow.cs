using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using AntiDbt.Core;
using AntiDbt.Providers;
using AntiDbt.Windows;
using static AntiDbt.Desktop.SettingsProviderText;
namespace AntiDbt.Desktop;
public sealed class SettingsWindow : Window
{
    readonly AppSettings original;
    readonly CancellationTokenSource lifetime = new();
    readonly Action<double>? previewOpacity;
    readonly Func<AppSettings, Task>? saveSettings;
    readonly Button saveButton = new();
    bool closed, saving, committing, forceClose;
    readonly Dictionary<string, AsrConfiguration> asrProfiles;
    readonly Dictionary<string, TranslationConfiguration> mtProfiles;
    readonly ProviderEditor asr, mt;
    readonly LanguagePicker sourceLanguage = new(), targetLanguage = new();
    string sourceId, targetId;
    readonly ComboBox font = new(), devices = new(), theme = new(), backup = new() { DisplayMemberPath = "DisplayName", SelectedValuePath = "Id" }, uiLanguage = new() { DisplayMemberPath = "DisplayName", SelectedValuePath = "Code" };
    readonly Slider opacity = new() { Minimum = 0, Maximum = 100, TickFrequency = 5, IsSnapToTickEnabled = true, SmallChange = 5, LargeChange = 10, Margin = new Thickness(0, 0, 12, 0) };
    readonly TextBlock opacityLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold, MinWidth = 45 };
    readonly TextBox debounce = new(), timeout = new(), context = new();
    readonly CheckBox source = new() { Content = "显示识别原文" }, pin = new() { Content = "窗口置顶" }, fallback = new() { Content = "启用备用翻译（主服务失败时）" }, consent = new() { Content = "我确认备用服务可能产生额外费用" };
    readonly TextBlock error = new() { Foreground = Brushes.OrangeRed, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    readonly ListBox navigation = new() { BorderThickness = new Thickness(0), Margin = new Thickness(0, 0, 12, 0) };
    readonly Dictionary<string, StackPanel> pages = new();
    readonly ScrollViewer scroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    public AppSettings Result { get; private set; }
    internal bool Saved { get; private set; }
    public SettingsWindow(AppSettings settings, Action<double>? previewOpacity = null, Func<AppSettings, Task>? saveSettings = null)
    {
        this.previewOpacity = previewOpacity; this.saveSettings = saveSettings;
        original = Result = LanguageSettings.Upgrade(settings); settings = original; sourceId = settings.SourceLanguage; targetId = settings.TargetLanguage;
        UiText.CurrentLanguage = settings.UiLanguage ?? "zh-Hans";
        asrProfiles = new(settings.AsrProfiles); mtProfiles = new(settings.TranslationProfiles);
        asrProfiles[settings.Asr.Provider] = settings.Asr; mtProfiles[settings.Translation.Provider] = settings.Translation;
        Title = UiText.CurrentLanguage switch { "en" => "antiDBT · Settings", "ja" => "antiDBT · 設定", _ => "antiDBT · 设置" };
        Width = 760; Height = 560; MinWidth = 420; MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.Manual; ResizeMode = ResizeMode.CanResize;
        DesktopTheme.Apply(this, settings.Theme);
        navigation.SetResourceReference(ItemsControl.ItemTemplateProperty, "SettingsWrappedText");
        ScrollViewer.SetHorizontalScrollBarVisibility(navigation, ScrollBarVisibility.Disabled);
        ApplyMonitorBounds(true);
        SourceInitialized += (_, _) => ApplyMonitorBounds(true);
        LocationChanged += (_, _) => { if (IsLoaded && !closed) ApplyMonitorBounds(false); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(new Action(() => { if (!closed) ApplyMonitorBounds(false, true); }));
        Deactivated += (_, _) => { asr?.HideSecrets(); mt?.HideSecrets(); };
        Closing += (_, e) => { if (committing && !forceClose) e.Cancel = true; };
        Closed += (_, _) =>
        {
            closed = true; lifetime.Cancel();
            asr?.DisposeDraft(); mt?.DisposeDraft(); asrProfiles.Clear(); mtProfiles.Clear();
        };
        var root = new DockPanel { Margin = new Thickness(12) }; Content = root;
        var bottom = new StackPanel { Margin = new Thickness(0, 8, 0, 0) }; DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom); bottom.Children.Add(error);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }; bottom.Children.Add(actions);
        var cancel = new Button { Content = UiText.BtnCancel, IsCancel = true }; cancel.Click += (_, _) => Close(); actions.Children.Add(cancel);
        saveButton.Content = UiText.BtnSaveSettings; saveButton.IsDefault = true;
        saveButton.Click += async (_, _) => await SaveAsync(); actions.Children.Add(saveButton);
        var body = new Grid(); body.ColumnDefinitions.Add(new() { Width = new GridLength(126) }); body.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); root.Children.Add(body);
        body.Children.Add(navigation); body.Children.Add(scroller); Grid.SetColumn(scroller, 1); ScrollRelay.Attach(scroller);
        var pageHost = new Grid(); scroller.Content = pageHost;
        foreach (var canonical in new[] { "常规", "语音识别", "翻译服务", "音频", "外观", "网络与代理", "高级", "关于" })
        {
            var page = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 12, 0) };
            pages[canonical] = page; pageHost.Children.Add(page);
            var disp = GetNavDisplayName(canonical);
            navigation.Items.Add(disp);
        }
        navigation.SelectionChanged += (_, _) => SelectPage(navigation.SelectedItem as string ?? "常规");
        asr = new ProviderEditor(this, true, settings.Asr.Provider); mt = new ProviderEditor(this, false, settings.Translation.Provider);
        pages["语音识别"].Children.Add(DesktopTheme.Card(asr.Panel)); pages["翻译服务"].Children.Add(DesktopTheme.Card(mt.Panel));
        var languages = Card(pages["常规"], UiText.CardLanguageAndWindow);
        Field(languages, UiText.FieldSourceLanguage, sourceLanguage); Field(languages, UiText.FieldTargetLanguage, targetLanguage);
        sourceLanguage.Selected += id => { sourceId = id; SyncLanguages(); }; targetLanguage.Selected += id => { targetId = id; SyncLanguages(); };
        source.Content = UiText.CheckboxShowSource; pin.Content = UiText.CheckboxTopmost;
        source.IsChecked = settings.ShowSource; pin.IsChecked = settings.Topmost; languages.Children.Add(source); languages.Children.Add(pin);
        var check = new Button { Content = UiText.BtnCheckConfig, HorizontalAlignment = HorizontalAlignment.Left }; languages.Children.Add(check);
        check.Click += (_, _) => { try { var value = BuildResult(); error.Text = ProviderLanguages.ValidateSettings(value) is null ? UiText.ConfigValidMsg : Text("请检查服务、语言和必填字段。", "Check providers, languages and required fields.", "サービス、言語、必須項目を確認してください。"); } catch (ArgumentException e) { error.Text = e.Message; } };
        Note(languages, UiText.NoteLanguagePreserve);
        var backupCard = Advanced(pages["翻译服务"], UiText.CardBackupTranslation);
        fallback.Content = UiText.CheckboxFallbackEnable;
        consent.Content = UiText.CheckboxFallbackConsent;
        fallback.IsChecked = settings.FallbackEnabled; consent.IsChecked = settings.FallbackCostConsent;
        backupCard.Children.Add(fallback); backupCard.Children.Add(consent);
        backup.ItemsSource = ProviderDescriptors.Translation.Select(d => new { d.Id, DisplayName = ProviderName(d) }); backup.SelectedValue = settings.FallbackTranslationProviderId;
        Field(backupCard, UiText.FieldBackupProvider, backup);
        Note(backupCard, UiText.NoteBackupFallback);
        var audio = Card(pages["音频"], UiText.CardSystemAudio); devices.DisplayMemberPath = "Name"; devices.SelectedValuePath = "Id";
        devices.Items.Add(new AudioDevice("", UiText.AudioDefaultDevice, true));
        try { foreach (var device in WasapiAudioSource.ListDevices()) devices.Items.Add(device); } catch { Note(audio, UiText.AudioCannotEnumerate); }
        devices.SelectedValue = settings.AudioDeviceId; if (devices.SelectedIndex < 0) devices.SelectedIndex = 0; Field(audio, UiText.FieldAudioPlaybackDevice, devices);
        Note(audio, UiText.NoteAudioCapture);
        var appearance = Card(pages["外观"], UiText.CardThemeAndFont);
        foreach (var (code, disp) in UiText.SupportedLanguages)
            uiLanguage.Items.Add(new { Code = code, DisplayName = $"{disp} ({code})" });
        uiLanguage.SelectedValue = UiText.NormalizeLanguage(settings.UiLanguage);
        if (uiLanguage.SelectedIndex < 0) uiLanguage.SelectedIndex = 0;
        Field(appearance, UiText.FieldUiLanguage, uiLanguage);
        foreach (var value in new[] { "System", "Dark", "Light" }) theme.Items.Add(value); theme.SelectedItem = settings.Theme; Field(appearance, UiText.FieldTheme, theme);
        theme.SelectionChanged += (_, _) => DesktopTheme.Apply(this, theme.SelectedItem as string ?? "System");
        foreach (var value in new[] { "small", "medium", "large" }) font.Items.Add(value); font.SelectedItem = settings.FontSize; Field(appearance, UiText.FieldFontSize, font);
        opacity.Value = Math.Round(Math.Clamp(settings.BackgroundOpacity, 0.0, 1.0) * 100.0);
        opacityLabel.Text = $"{(int)opacity.Value}%";
        opacityLabel.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        var opacityBox = new DockPanel { Margin = new Thickness(0, 4, 0, 12) };
        DockPanel.SetDock(opacityLabel, Dock.Right);
        opacityBox.Children.Add(opacityLabel);
        opacityBox.Children.Add(opacity);
        opacity.ValueChanged += (_, e) =>
        {
            var val = (int)Math.Round(e.NewValue);
            opacityLabel.Text = $"{val}%";
            if (!closed) previewOpacity?.Invoke(val / 100.0);
        };
        Field(appearance, UiText.FieldOpacity, opacityBox);
        Note(appearance, UiText.NoteOpacity);
        var network = Card(pages["网络与代理"], UiText.CardNetworkProxy);
        Note(network, UiText.NoteNetworkProxy1);
        Note(network, UiText.NoteNetworkProxy2);
        var advanced = Card(pages["高级"], UiText.CardAdvanced);
        Field(advanced, UiText.FieldDebounce, debounce); debounce.Text = settings.Translation.DebounceMilliseconds.ToString();
        Field(advanced, UiText.FieldTimeout, timeout); timeout.Text = settings.Translation.TimeoutSeconds.ToString();
        Field(advanced, UiText.FieldContext, context); context.Text = settings.Translation.ContextSentences.ToString();
        var about = Card(pages["关于"], UiText.CardAbout);
        Note(about, UiText.NoteAbout1);
        Note(about, UiText.NoteAbout2);
        SyncLanguages(); navigation.SelectedIndex = 0;
    }
    static StackPanel Card(Panel page, string title) { var content = new StackPanel(); Heading(content, title); page.Children.Add(DesktopTheme.Card(content, new Thickness(12))); return content; }
    static StackPanel Advanced(Panel parent, string title)
    {
        var content = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        parent.Children.Add(new Expander { Header = title, IsExpanded = false, Content = content, Margin = new Thickness(0, 6, 0, 6) });
        return content;
    }
    static string Text(string zh, string en, string ja) => UiText.CurrentLanguage switch { "en" => en, "ja" => ja, _ => zh };
    void ApplyMonitorBounds(bool center, bool keepVisible = false)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var anchor = handle != IntPtr.Zero ? handle : Application.Current?.MainWindow is { } main ? new WindowInteropHelper(main).Handle : GetForegroundWindow();
        var monitor = MonitorFromWindow(anchor, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var area = SystemParameters.WorkArea;
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double x = dpi.DpiScaleX, y = dpi.DpiScaleY;
            if (GetDpiForMonitor(monitor, 0, out var dx, out var dy) == 0 && dx > 0 && dy > 0) { x = dx / 96.0; y = dy / 96.0; }
            area = new Rect(info.Work.Left / x, info.Work.Top / y, (info.Work.Right - info.Work.Left) / x, (info.Work.Bottom - info.Work.Top) / y);
        }
        MinWidth = Math.Min(420, area.Width); MinHeight = Math.Min(300, area.Height);
        MaxWidth = area.Width; MaxHeight = area.Height;
        Width = Math.Min(Width, area.Width); Height = Math.Min(Height, area.Height);
        if (center) { Left = area.Left + (area.Width - Width) / 2; Top = area.Top + (area.Height - Height) / 2; }
        else if (keepVisible) { Left = Math.Clamp(Left, area.Left, area.Right - Width); Top = Math.Clamp(Top, area.Top, area.Bottom - Height); }
    }
    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int kind, out uint dpiX, out uint dpiY);
    static string GetNavDisplayName(string canonical) => canonical switch
    {
        "常规" => UiText.NavGeneral,
        "语音识别" => UiText.NavAsr,
        "翻译服务" => UiText.NavMt,
        "音频" => UiText.NavAudio,
        "外观" => UiText.NavAppearance,
        "网络与代理" => UiText.NavNetwork,
        "高级" => UiText.NavAdvanced,
        "关于" => UiText.NavAbout,
        _ => canonical
    };
    static string GetCanonicalPageKey(string name) => name switch
    {
        "常规" or "General" or "一般" => "常规",
        "语音识别" or "Speech Recognition" or "音声認識" => "语音识别",
        "翻译服务" or "Translation" or "翻訳サービス" => "翻译服务",
        "音频" or "Audio" or "オーディオ" => "音频",
        "外观" or "Appearance" or "外観" => "外观",
        "网络与代理" or "Network" or "ネットワーク" => "网络与代理",
        "高级" or "Advanced" or "詳細設定" => "高级",
        "关于" or "About" or "情報" => "关于",
        _ => name
    };
    void SelectPage(string name)
    {
        var canonical = GetCanonicalPageKey(name);
        foreach (var pair in pages) pair.Value.Visibility = pair.Key == canonical ? Visibility.Visible : Visibility.Collapsed;
        scroller.ScrollToTop();
    }
    void SyncLanguages()
    {
        asr.Snapshot(); mt.Snapshot();
        asrProfiles[asr.Id] = asrProfiles[asr.Id] with { Language = sourceId };
        sourceLanguage.Configure(sourceId, ProviderLanguages.AsrChoices(asrProfiles[asr.Id]), original.RecentLanguages);
        targetLanguage.Configure(targetId, ProviderLanguages.TargetChoices(mtProfiles[mt.Id]), original.RecentLanguages, mt.Id is "OpenAiCompatible" or "GroqLlm");
    }
    Dictionary<string, string> Read(string id, bool isAsr)
    {
        if (isAsr) { var c = asrProfiles.GetValueOrDefault(id) ?? ProviderDescriptors.DefaultAsr(id); return Values(c.ApiKey, c.Endpoint, c.Model, c.Language, c.Options, c.Secrets); }
        var mt = mtProfiles.GetValueOrDefault(id) ?? ProviderDescriptors.DefaultTranslation(id); return Values(mt.ApiKey, mt.Endpoint, mt.Model, "", mt.Options, mt.Secrets);
    }
    static Dictionary<string, string> Values(string key, string endpoint, string model, string language, Dictionary<string, string> options, Dictionary<string, string> secrets)
    {
        var values = new Dictionary<string, string>(options); foreach (var pair in secrets) values[pair.Key] = pair.Value;
        values["ApiKey"] = key; values["Endpoint"] = endpoint; values["Model"] = model; values["Language"] = language; return values;
    }
    void Write(string id, bool isAsr, Dictionary<string, string> v)
    {
        var d = ProviderDescriptors.Find(id, isAsr);
        if (isAsr)
        {
            var c = asrProfiles.GetValueOrDefault(id) ?? ProviderDescriptors.DefaultAsr(id); var (options, secrets) = Dictionaries(d, v, c.Options, c.Secrets);
            asrProfiles[id] = c with { ApiKey = v.GetValueOrDefault("ApiKey", ""), Endpoint = v.GetValueOrDefault("Endpoint", ""), Model = v.GetValueOrDefault("Model", ""), Language = sourceId, Options = options, Secrets = secrets };
        }
        else
        {
            var c = mtProfiles.GetValueOrDefault(id) ?? ProviderDescriptors.DefaultTranslation(id); var (options, secrets) = Dictionaries(d, v, c.Options, c.Secrets);
            mtProfiles[id] = c with { ApiKey = v.GetValueOrDefault("ApiKey", ""), Endpoint = v.GetValueOrDefault("Endpoint", ""), Model = v.GetValueOrDefault("Model", ""), Options = options, Secrets = secrets };
        }
    }
    static (Dictionary<string, string>, Dictionary<string, string>) Dictionaries(ProviderDescriptor d, Dictionary<string, string> values, Dictionary<string, string> oldOptions, Dictionary<string, string> oldSecrets)
    {
        var options = new Dictionary<string, string>(oldOptions); var secrets = values.ContainsKey("__clearSecrets") ? new Dictionary<string, string>() : new Dictionary<string, string>(oldSecrets);
        foreach (var f in d.Fields.Where(f => f.Key is not ("ApiKey" or "Endpoint" or "Model" or "Language"))) (f.Secret ? secrets : options)[f.Key] = values.GetValueOrDefault(f.Key, "");
        return (options, secrets);
    }
    AppSettings BuildResult()
    {
        asr.Snapshot(); mt.Snapshot();
        ValidateEndpoint(asr.Id, asrProfiles[asr.Id].Endpoint, asrProfiles[asr.Id].Options);
        ValidateEndpoint(mt.Id, mtProfiles[mt.Id].Endpoint, mtProfiles[mt.Id].Options);
        if (!int.TryParse(debounce.Text, out var delay) || delay < 0 || delay > 2000 || !int.TryParse(timeout.Text, out var seconds) || seconds < 1 || seconds > 120 || !int.TryParse(context.Text, out var count) || count < 0 || count > 12) throw new ArgumentException(Text("请填写有效的合并间隔、超时和上下文句数。", "Enter valid debounce, timeout and context values.", "有効な間隔、タイムアウト、文脈文数を入力してください。"));
        var translation = mtProfiles[mt.Id] with { DebounceMilliseconds = delay, TimeoutSeconds = seconds, ContextSentences = count }; mtProfiles[mt.Id] = translation;
        var selectedUiLang = (uiLanguage.SelectedValue as string) ?? "zh-Hans";
        var value = original with { UiLanguage = selectedUiLang, Asr = asrProfiles[asr.Id], Translation = translation, AsrProfiles = new(asrProfiles), TranslationProfiles = new(mtProfiles), SourceLanguage = sourceId, TargetLanguage = targetId, Theme = theme.SelectedItem as string ?? "System", FallbackEnabled = fallback.IsChecked == true, FallbackCostConsent = consent.IsChecked == true, FallbackTranslationProviderId = backup.SelectedValue as string ?? "", FontSize = font.SelectedItem as string ?? "medium", ShowSource = source.IsChecked == true, Topmost = pin.IsChecked == true, AudioDeviceId = devices.SelectedValue as string ?? "", BackgroundOpacity = opacity.Value / 100.0 };
        return LanguageRegistry.Find(sourceId) is not null && LanguageRegistry.Find(targetId) is not null ? LanguageSettings.Select(value, sourceId, targetId) : value;
    }
    internal void TestSave()
    {
        try { Result = BuildResult(); } catch (ArgumentException e) { error.Text = e.Message; }
    }
    async Task SaveAsync()
    {
        if (closed || saving) return;
        saving = true; saveButton.IsEnabled = false; error.Text = "";
        try
        {
            var value = BuildResult();
            if (saveSettings is not null) await saveSettings(value);
            if (closed) return;
            Result = value; Saved = true; Close();
        }
        catch (ArgumentException) { if (!closed) error.Text = Text("请检查地址、必填字段和高级设置。", "Check endpoints, required fields and advanced settings.", "アドレス、必須項目、詳細設定を確認してください。"); }
        catch (Exception) { if (!closed) error.Text = Text("保存失败，请检查配置和存储权限后重试。", "Save failed. Check configuration and storage permissions, then retry.", "保存できませんでした。設定と保存先の権限を確認してください。"); }
        finally { saving = false; if (!closed) saveButton.IsEnabled = true; }
    }
    internal bool BeginCommit()
    {
        if (closed) return false;
        committing = true;
        ((UIElement)Content).IsEnabled = false;
        error.Text = Text("正在保存…", "Saving…", "保存中…");
        return true;
    }
    internal void EndCommit()
    {
        committing = false;
        if (!closed) { ((UIElement)Content).IsEnabled = true; error.Text = ""; }
    }
    internal void ForceClose() { forceClose = true; Close(); }
    internal Task TestSaveAsync() => SaveAsync();
    internal string TestError => error.Text;
    internal int TestDraftProfileCount => asrProfiles.Count + mtProfiles.Count;
    internal static void TestValidateEndpoint(string providerId, string text, Dictionary<string, string> options) => ValidateEndpoint(providerId, text, options);
    static void ValidateEndpoint(string providerId, string text, Dictionary<string, string> options)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var trimmed = text.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new ArgumentException(Text("接口地址必须是有效的绝对 URL。", "Endpoint must be a valid absolute URL.", "エンドポイントは有効な絶対 URL にしてください。"));
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ArgumentException(Text("接口地址不能包含用户名、查询参数或片段。", "Endpoint must not contain user information, query parameters or fragments.", "エンドポイントにユーザー情報、クエリ、フラグメントは使用できません。"));

        if (providerId == "OpenAiCompatible" && options.GetValueOrDefault("allowLocalHttp") == "true" && uri.Scheme == "http" && uri.IsLoopback)
            return;

        var expectedScheme = providerId == "VolcengineAsr2" ? "wss" : "https";
        if (uri.Scheme != expectedScheme || uri.IsLoopback)
            throw new ArgumentException(Text($"接口地址须使用 {expectedScheme}:// 且不能为本机回环地址；仅兼容服务可明确允许本机 HTTP。", $"Endpoint requires {expectedScheme}:// and must not be loopback; only compatible services can explicitly allow local HTTP.", $"エンドポイントには {expectedScheme}:// が必要です。ローカル HTTP は互換サービスで明示的に許可してください。"));
    }
    static void Heading(Panel p, string text) => p.Children.Add(new TextBlock { Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
    static void Field(Panel p, string label, FrameworkElement control) { p.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }); p.Children.Add(control); }
    static void Note(Panel p, string text) => p.Children.Add(DesktopTheme.Note(text));
    static void OpenLink(string url) { if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https") try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { } }
    internal ProviderEditor TestAsr => asr;
    internal ProviderEditor TestTranslation => mt;
    internal CancellationToken TestLifetimeToken => lifetime.Token;
    internal int TestNavigationCount => navigation.Items.Count;
    internal void TestPage(string name)
    {
        var canonical = GetCanonicalPageKey(name);
        var disp = GetNavDisplayName(canonical);
        foreach (var item in navigation.Items)
        {
            if (item is string s && (s == name || s == disp || s == canonical))
            {
                navigation.SelectedItem = item;
                return;
            }
        }
        navigation.SelectedItem = name;
    }
    internal ScrollViewer TestScroller => scroller;
    internal void TestLanguage(string source, string target) { sourceId = source; targetId = target; SyncLanguages(); }
    internal void TestTheme(string value) => theme.SelectedItem = value;
    internal Slider TestOpacitySlider => opacity;
    internal void TestOpacity(double percent) => opacity.Value = percent;
    internal sealed class ProviderEditor
    {
        readonly SettingsWindow owner;
        readonly bool isAsr;
        readonly ComboBox selector = new() { DisplayMemberPath = "DisplayName", SelectedValuePath = "Id" };
        readonly StackPanel fields = new();
        readonly Dictionary<string, Control> controls = new();
        readonly Dictionary<string, TextBox> visibleSecrets = new();
        readonly Dictionary<string, Button> revealButtons = new();
        readonly TextBlock probeStatus = DesktopTheme.Note("");
        CancellationTokenSource? request;
        string current = "", credentialAuthority = "", declarationModel = "", declarationEndpoint = "";
        bool rendering;
        public StackPanel Panel { get; } = new();
        public string Id => current;
        public string Capability => ProviderDescriptors.Find(current, isAsr).Capability;
        public ProviderEditor(SettingsWindow owner, bool asr, string id)
        {
            this.owner = owner; isAsr = asr;
            selector.ItemsSource = (asr ? ProviderDescriptors.Asr : ProviderDescriptors.Translation).Select(d => new { d.Id, DisplayName = ProviderName(d) });
            Field(Panel, Text("服务", "Service", "サービス"), selector); Panel.Children.Add(fields);
            selector.SelectionChanged += (_, _) => { if (owner.closed || selector.SelectedValue is not string selected) return; Snapshot(); CancelRequests(); HideSecrets(); current = selected; Render(); if (owner.asr is not null && owner.mt is not null) owner.SyncLanguages(); };
            selector.SelectedValue = id;
        }
        public void Select(string id) => selector.SelectedValue = id;
        public void Snapshot()
        {
            if (current.Length == 0 || rendering || owner.closed) return;
            var values = controls.ToDictionary(x => x.Key, x => Get(x.Value)); var endpoint = values.GetValueOrDefault("Endpoint", ""); var authority = Authority(endpoint);
            rendering = true;
            try
            {
                if (!string.Equals(authority, credentialAuthority, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var field in ProviderDescriptors.Find(current, isAsr).Fields.Where(f => f.Secret)) { values[field.Key] = ""; Set(field.Key, ""); }
                    values["ApiKey"] = ""; values["__clearSecrets"] = ""; credentialAuthority = authority; HideSecrets();
                }
                var model = values.GetValueOrDefault("Model", "");
                if (controls.ContainsKey("modelLanguages") && (model != declarationModel || endpoint != declarationEndpoint))
                {
                    Set("modelLanguages", ""); values["modelLanguages"] = "";
                    probeStatus.Text = Text("模型或地址已更改 · 请重新确认语言", "Model or endpoint changed · Reconfirm languages", "モデルまたはアドレスが変更されました · 言語を再確認してください");
                    declarationModel = model; declarationEndpoint = endpoint;
                }
                owner.Write(current, isAsr, values);
            }
            finally { rendering = false; }
        }
        static string Authority(string value) => Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : "";
        public void Set(string key, string value) { var c = controls[key]; if (c is PasswordBox p) p.Password = value; else if (c is ComboBox b) b.Text = value; else ((TextBox)c).Text = value; }
        public string Get(string key) => Get(controls[key]);
        static string Get(Control c) => c is PasswordBox p ? p.Password : c is ComboBox b ? b.Text : ((TextBox)c).Text;
        public bool IsSecret(string key) => controls[key] is PasswordBox;
        public void ClearSecrets()
        {
            if (owner.closed) return;
            Snapshot(); var values = owner.Read(current, isAsr); values["ApiKey"] = "";
            foreach (var key in ProviderDescriptors.Find(current, isAsr).Fields.Where(f => f.Secret).Select(f => f.Key)) values[key] = "";
            values["__clearSecrets"] = ""; owner.Write(current, isAsr, values);
            rendering = true;
            foreach (var control in controls.Values.OfType<PasswordBox>()) control.Clear();
            rendering = false; HideSecrets(); probeStatus.Text = Text("凭据已删除 · 尚未验证", "Credentials removed · Not tested", "認証情報を削除しました · 未検証");
        }
        internal void ToggleSecret(string key)
        {
            if (owner.closed) return;
            var view = visibleSecrets[key]; var control = controls[key];
            if (view.Visibility == Visibility.Visible) { view.Clear(); view.Visibility = Visibility.Collapsed; control.Visibility = Visibility.Visible; revealButtons[key].Content = Text("显示", "Show", "表示"); }
            else { view.Text = Get(key); view.Visibility = Visibility.Visible; control.Visibility = Visibility.Collapsed; revealButtons[key].Content = Text("隐藏", "Hide", "隠す"); }
        }
        internal void HideSecrets() { foreach (var pair in visibleSecrets) { pair.Value.Clear(); pair.Value.Visibility = Visibility.Collapsed; controls[pair.Key].Visibility = Visibility.Visible; revealButtons[pair.Key].Content = Text("显示", "Show", "表示"); } }
        internal string VisibleSecret(string key) => visibleSecrets[key].Text;
        internal void CancelRequests() { request?.Cancel(); request?.Dispose(); request = null; }
        internal void DisposeDraft()
        {
            CancelRequests(); rendering = true; HideSecrets();
            foreach (var control in controls.Values.OfType<PasswordBox>()) control.Clear();
            probeStatus.Text = "";
        }
        void Changed() { if (rendering || owner.closed) return; HideSecrets(); CancelRequests(); probeStatus.Text = Text("配置已修改 · 尚未验证", "Configuration changed · Not tested", "設定が変更されました · 未検証"); Snapshot(); }
        void Render()
        {
            rendering = true;
            HideSecrets();
            foreach (var secret in controls.Values.OfType<PasswordBox>()) secret.Clear();
            if (probeStatus.Parent is Panel previous) previous.Children.Remove(probeStatus);
            fields.Children.Clear(); controls.Clear(); visibleSecrets.Clear(); revealButtons.Clear();
            var d = ProviderDescriptors.Find(current, isAsr); var values = owner.Read(current, isAsr);
            probeStatus.Text = Text("尚未验证 · 不会自动联网", "Not tested · No automatic requests", "未検証 · 自動接続はしません");
            var common = new StackPanel(); fields.Children.Add(common);
            var advanced = Advanced(fields, Text("高级设置与服务信息", "Advanced settings & service information", "詳細設定とサービス情報"));
            Note(advanced, CapabilityNote(d));
            if (!isAsr && d.Id == "OpenAiCompatible")
            {
                var preset = new ComboBox { ItemsSource = ServiceGuides.Presets.Select(p => new { p.Id, Name = PresetName(p) }), DisplayMemberPath = "Name", SelectedValuePath = "Id" };
                Field(advanced, Text("API 预设（清除旧密钥、模型及语言声明）", "API preset (clears credentials, model and languages)", "API プリセット（認証情報・モデル・言語を消去）"), preset);
                preset.SelectionChanged += (_, _) =>
                {
                    if (owner.closed || preset.SelectedValue is not string id) return;
                    Snapshot(); CancelRequests();
                    var config = owner.mtProfiles.GetValueOrDefault(current) ?? ProviderDescriptors.DefaultTranslation(current);
                    owner.mtProfiles[current] = ServiceGuides.ApplyPreset(config, id);
                    HideSecrets(); Render(); owner.SyncLanguages();
                    probeStatus.Text = Text("预设已切换 · 请重新填写凭据和模型", "Preset changed · Enter credentials and model again", "プリセットを変更しました · 認証情報とモデルを再入力してください");
                };
            }
            foreach (var f in d.Fields.Where(f => f.Key != "Language").OrderBy(f => f.Secret || f.Key == "ApiKey" ? 0 : f.Key == "Model" ? 1 : f.Key == "Endpoint" ? 2 : 3))
            {
                var parent = f.Secret || f.Key is "ApiKey" or "Model" or "Endpoint" ? common : advanced;
                Control c = f.Secret ? new PasswordBox() : f.Choices is not null || f.Key == "Model" && d.Id is "OpenAiCompatible" or "GroqLlm" ? new ComboBox { IsEditable = true, ItemsSource = f.Choices } : new TextBox { AcceptsReturn = f.Key == "prompt", TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = f.Key == "prompt" ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden, MaxHeight = f.Key == "prompt" ? 120 : double.PositiveInfinity };
                controls[f.Key] = c; Set(f.Key, values.GetValueOrDefault(f.Key, f.DefaultValue));
                Field(parent, FieldLabel(f, d.Id) + (f.Required ? " *" : ""), c);
                if (f.Secret)
                {
                    var view = new TextBox { IsReadOnly = true, Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap, MaxHeight = 100, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                    visibleSecrets[f.Key] = view; parent.Children.Add(view);
                    var row = new WrapPanel { Margin = new Thickness(0, -4, 0, 4) }; parent.Children.Add(row);
                    var show = new Button { Content = Text("显示", "Show", "表示"), ToolTip = Text("隐藏或离开窗口时清除明文视图", "Plaintext view is cleared when hidden or deactivated", "非表示またはウィンドウを離れると平文表示を消去します") };
                    revealButtons[f.Key] = show; show.Click += (_, _) => ToggleSecret(f.Key); row.Children.Add(show);
                    var reenter = new Button { Content = Text("重新输入", "Re-enter", "再入力") };
                    reenter.Click += (_, _) => { if (owner.closed) return; HideSecrets(); Set(f.Key, ""); c.Focus(); }; row.Children.Add(reenter);
                }
                if (c is TextBox text) text.TextChanged += (_, _) => Changed();
                else if (c is PasswordBox password) password.PasswordChanged += (_, _) => Changed();
                else if (c is ComboBox combo) combo.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => Changed()));
            }
            credentialAuthority = Authority(values.GetValueOrDefault("Endpoint", "")); declarationEndpoint = values.GetValueOrDefault("Endpoint", ""); declarationModel = values.GetValueOrDefault("Model", "");
            if (controls.ContainsKey("modelLanguages"))
            {
                Note(advanced, Text("语言声明以统一语言标识逗号分隔。仅声明你已确认的语言；测试成功不等于质量验收。", "Use comma-separated language IDs. Declare only confirmed languages; a successful request does not prove quality.", "言語 ID をカンマで区切って入力します。確認済み言語のみ指定してください。通信成功は品質保証ではありません。"));
                var confirm = new Button { Content = Text("确认当前源 / 目标语言", "Confirm current source / target languages", "現在の元言語・先言語を確認"), HorizontalAlignment = HorizontalAlignment.Left };
                confirm.Click += (_, _) => { if (owner.closed) return; var ids = Get("modelLanguages").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Concat(new[] { owner.sourceId, owner.targetId }).Where(x => x != "auto").Distinct(); Set("modelLanguages", string.Join(',', ids)); Snapshot(); owner.SyncLanguages(); probeStatus.Text = Text("已按你的确认更新语言声明", "Language declaration updated by your confirmation", "確認に基づいて対応言語を更新しました"); };
                advanced.Children.Add(confirm);
            }
            if (controls.ContainsKey("Endpoint")) Note(advanced, UiText.NoteNetworkProxy2);
            if (d.Fields.Any(f => f.Secret))
            {
                var clear = new Button { Content = Text("删除当前服务全部凭据", "Remove this service's credentials", "このサービスの認証情報を削除"), HorizontalAlignment = HorizontalAlignment.Left };
                clear.Click += (_, _) => ClearSecrets(); advanced.Children.Add(clear);
            }
            var guide = ServiceGuides.For(current); var links = new WrapPanel(); advanced.Children.Add(links);
            void Link(string title, string url) { if (url.Length == 0) return; var b = new Button { Content = title }; b.Click += (_, _) => OpenLink(url); links.Children.Add(b); }
            Link(Text("申请 / 控制台", "Account / console", "登録・コンソール"), guide.ApplicationUrl);
            Link(Text("官方文档", "Documentation", "公式ドキュメント"), guide.DocumentationUrl);
            Link(Text("计费说明", "Billing", "料金"), guide.BillingUrl);
            Note(advanced, GuideNote(d));
            Note(common, Text("仅点击后联网，可能计费；不发送字幕历史。", "Requests run only on click and may incur costs; subtitle history is not sent.", "クリック時のみ通信します。料金が発生する場合があります。字幕履歴は送信しません。"));
            var probes = new WrapPanel(); common.Children.Add(probes);
            AddProbe(probes, isAsr ? UiText.BtnTestConnectionNoAudio : UiText.BtnTestConnectionSample, async token => isAsr ? await ProviderDiagnostics.TestAsrConnectionAsync(owner.asrProfiles[current], owner.sourceId, token) : await ProviderDiagnostics.TestConnectionAsync(owner.mtProfiles[current], owner.sourceId, owner.targetId, token));
            if (!isAsr)
            {
                AddProbe(probes, UiText.BtnTestSampleTranslation, token => ProviderDiagnostics.TestTranslationAsync(owner.mtProfiles[current], owner.sourceId, owner.targetId, token));
                if (d.Id is "GroqLlm" or "OpenAiCompatible")
                    AddProbe(advanced, UiText.BtnFetchModels, async token =>
                    {
                        var models = await ProviderDiagnostics.FetchModelsAsync(owner.mtProfiles[current], token); token.ThrowIfCancellationRequested();
                        if (owner.closed) return new(false, "");
                        if (controls["Model"] is ComboBox c) c.ItemsSource = models.Select(Redact).ToArray();
                        return new(true, "");
                    });
                if (d.Id == "DeepL")
                {
                    var cache = DeepLLanguageCache.Status(owner.mtProfiles.GetValueOrDefault(current) ?? ProviderDescriptors.DefaultTranslation(current));
                    Note(advanced, cache is null ? Text("DeepL：使用文档语言快照；可显式刷新一小时缓存。", "DeepL: documented language snapshot; refresh the one-hour cache explicitly.", "DeepL：公式言語スナップショットを使用。一時間キャッシュは手動更新できます。") : Text($"语言目录 · {cache.Version} · {cache.FetchedAtUtc:O} · {cache.TargetCount}", $"Language catalog · {cache.Version} · {cache.FetchedAtUtc:O} · {cache.TargetCount}", $"言語一覧 · {cache.Version} · {cache.FetchedAtUtc:O} · {cache.TargetCount}"));
                    AddProbe(advanced, UiText.BtnRefreshDeepL, async token => { await DeepLLanguageCache.RefreshAsync(owner.mtProfiles[current], token, true); token.ThrowIfCancellationRequested(); if (!owner.closed) owner.SyncLanguages(); return new(true, ""); });
                }
            }
            common.Children.Add(probeStatus); rendering = false; Snapshot();
        }
        string Redact(string value)
        {
            foreach (var secret in controls.Values.OfType<PasswordBox>().Select(p => p.Password).Where(p => p.Length > 0).OrderByDescending(p => p.Length))
                value = value.Replace(secret, "[redacted]", StringComparison.Ordinal);
            return value;
        }
        void AddProbe(Panel panel, string label, Func<CancellationToken, Task<ProviderProbeResult>> probe)
        {
            var button = new Button { Content = label }; panel.Children.Add(button);
            button.Click += async (_, _) =>
            {
                if (owner.closed) return;
                Snapshot(); CancelRequests(); var active = CancellationTokenSource.CreateLinkedTokenSource(owner.lifetime.Token); request = active;
                button.IsEnabled = false; probeStatus.Text = UiText.RequestingPrompt;
                try
                {
                    var result = await probe(active.Token);
                    if (!owner.closed && !active.IsCancellationRequested && ReferenceEquals(request, active))
                        probeStatus.Text = result.Success
                            ? UiText.RequestSuccessPrompt + Text("仅本次操作通过；不代表语言质量或稳定性。", "This operation passed; language quality and stability are not guaranteed.", "今回の操作は成功しました。言語品質や安定性は未保証です。") + (result.Translation.Length > 0 ? "\n" + Text("公开样例译文：", "Public sample: ", "公開サンプル：") + Redact(result.Translation) : "")
                            : UiText.RequestErrorPrompt + Text("请检查配置、权限、语言支持和网络。", "Check configuration, permissions, language support and network.", "設定、権限、対応言語、ネットワークを確認してください。");
                }
                catch (OperationCanceledException) when (active.IsCancellationRequested) { }
                catch { if (!owner.closed && !active.IsCancellationRequested && ReferenceEquals(request, active)) probeStatus.Text = UiText.RequestErrorPrompt + Text("请求未完成，请检查配置与网络。", "Request failed. Check configuration and network.", "リクエストが完了しませんでした。設定とネットワークを確認してください。"); }
                finally { if (ReferenceEquals(request, active)) request = null; active.Dispose(); if (!owner.closed) button.IsEnabled = true; }
            };
        }
    }
}

