using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using AntiDbt.Core;
using AntiDbt.Providers;
using Ui = Wpf.Ui.Controls;

namespace AntiDbt.Desktop;

internal enum SetupPath { Demo, Local, Cloud }

public sealed partial class MainWindow
{
    readonly HashSet<long> demoSessions = [];
    CancellationTokenSource? batchStop;

    static string Label(string zh, string en, string ja) =>
        UiText.CurrentLanguage switch { "en" => en, "ja" => ja, _ => zh };

    internal void ShowWelcome()
    {
        if (closing) return;
        if (settingsWindow != null) { settingsWindow.Activate(); return; }
        var panel = new StackPanel { Margin = new Thickness(24) };
        var dialog = new Ui.FluentWindow
        {
            Owner = this, Title = "antiDBT", Width = Math.Min(460, SystemParameters.WorkArea.Width),
            Height = Math.Min(406, SystemParameters.WorkArea.Height), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        DesktopTheme.Apply(dialog, settings.Theme);
        panel.Children.Add(new TextBlock { Text = Label("开始使用 antiDBT", "Get started", "使い方を選択"), FontSize = 23,
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) });
        void Choice(SetupPath path, string title, string description)
        {
            var card = new StackPanel();
            card.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold });
            card.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Opacity = .8 });
            var button = new Ui.Button { Tag = path, Content = card, HorizontalContentAlignment = HorizontalAlignment.Left,
                HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 4, 0, 4), Padding = new Thickness(14) };
            button.Click += async (_, _) => { dialog.Close(); await ChooseSetupAsync(path); };
            panel.Children.Add(button);
        }
        Choice(SetupPath.Demo, Label("立即体验","Try a demo","デモを試す"),
            Label("本地演示，无需 API Key，不采集音频","Offline samples, no key or audio capture","キー不要、録音なしのローカルデモ"));
        Choice(SetupPath.Local, Label("本地识别","Local captions","ローカル認識"),
            Label("检查离线模型和播放设备，仅显示原文","Check model and playback device. Source only.","モデルと再生機器を確認し、原文のみ表示"));
        Choice(SetupPath.Cloud, Label("云端翻译","Cloud translation","クラウド翻訳"),
            Label("依次设置识别、翻译与语言。云服务可能收费。","Set up recognition, translation and languages. Charges may apply.","認識・翻訳・言語を設定。料金が発生する場合があります。"));
        dialog.ShowDialog();
    }

    internal async Task ChooseSetupAsync(SetupPath path)
    {
        if (path == SetupPath.Demo) { await StartDemoAsync(); return; }
        await OpenSettingsCoreAsync();
        if (settingsWindow != null) await settingsWindow.StartGuideAsync(path);
    }

    static string ModeLabel(TranslationMode mode) => mode switch
    {
        TranslationMode.Fast => Label("极速 · 适合游戏和直播", "Fast · Gaming and live streams", "高速 · ゲーム・配信"),
        TranslationMode.Economy => Label("省流 · 仅译定稿，减少费用", "Economy · Final captions only", "節約 · 確定字幕のみ"),
        _ => Label("稳定 · 适合课程和会议", "Stable · Classes and meetings", "安定 · 授業・会議")
    };

    internal Task SwitchModeAsync(TranslationMode mode) => RunActionAsync(async () =>
    {
        var next = settings.Translation with { Mode = mode };
        var candidate = settings with { Translation = next,
            TranslationProfiles = new(settings.TranslationProfiles) { [next.Provider] = next } };
        if (await SaveSettingsAsync(candidate))
        {
            settings = candidate;
            pipeline?.SetTranslationMode(mode);
            Notify(ModeLabel(mode));
        }
        RebuildContextMenu();
    });

    void AddQuickActions(ContextMenu menu)
    {
        var modes = new MenuItem { Header = Label("运行模式","Mode","モード") + " · " + ModeLabel(settings.Translation.Mode) };
        foreach (var mode in Enum.GetValues<TranslationMode>())
        {
            var choice = new MenuItem { Header = ModeLabel(mode), Tag = mode, IsCheckable = true, IsChecked = settings.Translation.Mode == mode };
            choice.Click += async (_, _) => await SwitchModeAsync(mode);
            modes.Items.Add(choice);
        }
        menu.Items.Add(modes);
        var repair = new MenuItem { Header = batchStop == null
            ? Label("批量补译缺失字幕（可能收费）","Translate missing captions (charges may apply)","未翻訳字幕を一括翻訳（有料の場合あり）")
            : Label("取消补译","Cancel batch","一括翻訳を中止") };
        repair.Click += async (_, _) => await RepairAsync();
        menu.Items.Add(repair);
        var welcome = new MenuItem { Header = Label("使用向导","Setup guide","設定ガイド") };
        welcome.Click += (_, _) => ShowWelcome();
        menu.Items.Add(welcome);
    }

    internal async Task RepairAsync()
    {
        if (batchStop != null) { batchStop.Cancel(); return; }
        if (closing || actionGate.CurrentCount == 0) return;
        var rows = store.Snapshot().Where(r => !demoSessions.Contains(r.SessionId) &&
            !string.IsNullOrWhiteSpace(r.SourceText) && r.TranslationText.Length == 0).ToArray();
        if (rows.Length == 0) { Notify(Label("没有待补译字幕","No missing translations","未翻訳字幕なし")); return; }
        using var stop = new CancellationTokenSource();
        batchStop = stop;
        RebuildContextMenu();
        Notify(Label("正在补译","Translating","翻訳中") + $" · {rows.Length}");
        try
        {
            int done;
            if (pipeline is { Completion.IsCompleted: false } current && !demoActive)
                done = await current.BackfillAsync(rows, stop.Token);
            else
            {
                if (demoActive) { Notify(Label("请先停止演示","Stop the demo first","デモを停止してください")); return; }
                await using var scheduler = new TranslationScheduler(store, ProviderCatalog.CreateTranslator(settings),
                    settings.Translation, settings.TargetLanguage);
                done = await scheduler.BackfillAsync(rows, stop.Token);
            }
            stop.Token.ThrowIfCancellationRequested();
            Notify(Label("补译完成","Batch complete","翻訳完了") + $" · {done}/{rows.Length}" +
                (done < rows.Length ? Label(" · 部分跳过或失败，请检查服务状态"," · Skipped or failed rows remain"," · 未完了あり") : ""));
        }
        catch (OperationCanceledException) { Notify(Label("已取消补译","Batch cancelled","翻訳を中止しました")); }
        catch (Exception) { Notify(Label("补译失败，请检查翻译配置","Check translation settings","翻訳設定を確認してください")); }
        finally { batchStop = null; if (!closing) RebuildContextMenu(); }
    }

    string ShortcutText(string text) => text.Replace("Ctrl+Alt+T", "Ctrl+Alt+" + settings.ClickThroughKey);

    bool ShortcutAvailable(string key)
    {
        if (key == settings.ClickThroughKey && hotkeyRegistered) return true;
        if (TestHotkeyConflict || PresentationSource.FromVisual(this) is not HwndSource src) return false;
        const int probe = HOTKEY_ID_CLICKTHROUGH + 1;
        if (!RegisterHotKey(src.Handle, probe, MOD_CONTROL | MOD_ALT, key[0])) return false;
        return UnregisterHotKey(src.Handle, probe);
    }

    void RegisterShortcut()
    {
        if (PresentationSource.FromVisual(this) is not HwndSource src) return;
        if (isClickThrough) SetClickThrough(false);
        if (hotkeyRegistered) UnregisterHotKey(src.Handle, HOTKEY_ID_CLICKTHROUGH);
        hotkeyRegistered = !TestHotkeyConflict && settings.ClickThroughKey is [>= 'A' and <= 'Z'] &&
            RegisterHotKey(src.Handle, HOTKEY_ID_CLICKTHROUGH, MOD_CONTROL | MOD_ALT, settings.ClickThroughKey[0]);
        hotkeyRegistrationFailed = !hotkeyRegistered;
        RebuildContextMenu();
        UpdateStatusDisplay();
    }
}
