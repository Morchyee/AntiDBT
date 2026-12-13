using System.Windows;
using System.Windows.Controls;
using AntiDbt.Core;
using AntiDbt.Providers;
using AntiDbt.Windows;
using Ui = Wpf.Ui.Controls;

namespace AntiDbt.Desktop;

public sealed partial class SettingsWindow
{
    readonly ComboBox shortcut = new() { DisplayMemberPath = "Label", SelectedValuePath = "Key" };
    readonly TextBlock shortcutStatus = new() { TextWrapping = TextWrapping.Wrap };
    readonly StackPanel backupHost = new();
    ProviderEditor? backupEditor;
    SetupPath? guide;
    int guideStep;
    readonly TextBlock guideStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 10) };
    internal Func<string, bool>? CheckShortcut { get; set; }

    internal string TestGuideStatus => guideStatus.Text;
    internal string TestShortcutStatus => shortcutStatus.Text;
    internal ProviderEditor TestBackup(string id)
    {
        backup.SelectedValue = id;
        EditBackup();
        return backupEditor!;
    }

    void AddShortcut(Panel parent)
    {
        shortcut.ItemsSource = Enumerable.Range('A', 26).Select(n => new { Key = ((char)n).ToString(), Label = $"Ctrl+Alt+{(char)n}" });
        shortcut.SelectedValue = original.ClickThroughKey;
        if (shortcut.SelectedIndex < 0) shortcut.SelectedValue = "T";
        Field(parent, Text("鼠标穿透与恢复 · 全局快捷键","Click-through and restore · Global shortcut","透過切替 · グローバルショートカット"), shortcut);
        parent.Children.Add(shortcutStatus);
        shortcut.SelectionChanged += (_, _) => RefreshShortcut();
    }

    internal void RefreshShortcut()
    {
        if (shortcut.SelectedValue is not string key || CheckShortcut == null) return;
        shortcutStatus.Text = CheckShortcut(key)
            ? Text("快捷键可用，保存后生效","Available after saving","保存後に有効")
            : Text("快捷键已被占用，请选择其他字母。注册失败时将禁用穿透。","Shortcut unavailable. Choose another letter. Click-through requires a registered key.","使用中です。別のキーを選択してください。");
    }

    void CloseBackup()
    {
        backupEditor?.Snapshot();
        backupEditor?.DisposeDraft();
        backupEditor = null;
        backupHost.Children.Clear();
    }

    void AddBackupEditor(Panel parent)
    {
        var edit = new Ui.Button { Content = Text("编辑备用服务凭据","Edit backup credentials","予備サービスを編集") };
        parent.Children.Add(edit);
        parent.Children.Add(backupHost);
        backup.SelectionChanged += (_, _) => CloseBackup();
        edit.Click += (_, _) => EditBackup();
    }

    internal void EditBackup()
    {
        if (backup.SelectedValue is not string id || id == mt.Id)
        {
            error.Text = Text("请选择与主服务不同的备用服务","Choose a different backup service","別のサービスを選択してください");
            return;
        }
        CloseBackup();
        backupEditor = new ProviderEditor(this, false, id);
        backupEditor.LockProvider();
        backupHost.Children.Add(backupEditor.Panel);
        backupHost.BringIntoView();
    }

    internal async Task StartGuideAsync(SetupPath path)
    {
        guide = path;
        guideStep = 0;
        if (guideStatus.Parent is Panel old) old.Children.Remove(guideStatus);
        pages["语音识别"].Children.Insert(0, guideStatus);
        NavigatePage("语音识别");
        if (path == SetupPath.Cloud)
        {
            guideStatus.Text = Text("1 / 3 · 选择识别服务并填写凭据。使用连接测试可验证服务。","1 / 3 · Choose speech recognition and enter credentials. Use the connection test to verify.","1 / 3 · 音声認識を設定し、接続テストを実行できます。");
            saveButton.Content = Text("下一步","Next","次へ");
            return;
        }
        asr.Select("SherpaOnnx");
        if (sourceId == "auto") sourceId = "en";
        targetId = sourceId;
        fallback.IsChecked = false;
        SyncLanguages();
        guideStatus.Text = Text("正在检查模型与播放设备…","Checking model and playback device…","モデルと再生機器を確認中…");
        var issue = await CheckLocalAsync(asrProfiles[asr.Id], devices.SelectedValue as string);
        if (!closed && guide == path)
            guideStatus.Text = issue ?? Text("模型文件与设备就绪。仅显示原文，保存后点击开始。","Model files and device ready. Save and start for source captions.","準備完了。保存して開始してください。");
    }

    static Task<string?> CheckLocalAsync(AsrConfiguration config, string? device) => Task.Run<string?>(() =>
    {
        var issues = new List<string>();
        try { _ = SherpaOnnxStreamingAsrProvider.Session.BuildConfig(config); }
        catch (Exception) { issues.Add(Text("请指定包含 tokens.txt 和 ONNX 文件的模型目录","Choose the model folder containing tokens.txt and ONNX files","モデルフォルダーを指定してください")); }
        try
        {
            if (!WasapiAudioSource.ListDevices().Any(d => string.IsNullOrEmpty(device) ? d.IsDefault : d.Id == device))
                issues.Add(UiText.AudioCannotEnumerate);
        }
        catch (Exception) { issues.Add(UiText.AudioCannotEnumerate); }
        return issues.Count == 0 ? null : string.Join(" · ", issues);
    });

    async Task<bool> ValidateGuideAsync(AppSettings value)
    {
        if (value.ClickThroughKey != original.ClickThroughKey && CheckShortcut?.Invoke(value.ClickThroughKey) == false)
            throw new ArgumentException(Text("快捷键冲突，请在常规中更换快捷键","Shortcut conflict. Choose another in General.","キーが使用中です。"));
        if (backupEditor != null)
        {
            var profile = mtProfiles[backupEditor.Id];
            ValidateEndpoint(profile.Provider, profile.Endpoint, profile.Options);
        }
        if (guide == null) return true;
        if (guide == SetupPath.Local)
        {
            if (value.Asr.Provider != "SherpaOnnx" || !LanguageRegistry.Same(value.SourceLanguage, value.TargetLanguage))
                throw new ArgumentException(Text("本地识别请选择 SherpaOnnx，源语言和目标语言设为相同","Choose SherpaOnnx and matching languages","SherpaOnnx と同じ言語を選択してください"));
            var issue = await CheckLocalAsync(value.Asr, value.AudioDeviceId);
            if (closed) return false;
            if (issue != null) { guideStatus.Text = issue; error.Text = issue; return false; }
            return true;
        }
        if (guideStep == 0)
        {
            if (ProviderDescriptors.Validate(value.Asr) is { } problem) throw new ArgumentException(problem);
            guideStep++;
            NavigatePage("翻译服务");
            error.Text = Text("2 / 3 · 设置翻译并测试连接","2 / 3 · Set up and test translation","2 / 3 · 翻訳設定と接続テスト");
            return false;
        }
        if (guideStep == 1)
        {
            if (ProviderDescriptors.Validate(value.Translation) is { } problem) throw new ArgumentException(problem);
            guideStep++;
            NavigatePage("常规");
            saveButton.Content = Text("保存","Save","保存");
            error.Text = Text("3 / 3 · 确认语言后保存","3 / 3 · Confirm languages and save","3 / 3 · 言語を確認して保存");
            return false;
        }
        if (LanguageRegistry.Same(value.SourceLanguage, value.TargetLanguage))
            throw new ArgumentException(Text("翻译需要不同的源语言和目标语言","Choose different languages for translation","別の言語を選択してください"));
        if (ProviderLanguages.ValidateSettings(value) is { } invalid) throw new ArgumentException(invalid);
        return true;
    }
}
