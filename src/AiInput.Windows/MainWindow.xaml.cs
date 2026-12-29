using System.Diagnostics;
using System.Globalization;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;
using AiInput.Windows.Controllers;
using AiInput.Windows.Hotkeys;
using AiInput.Windows.Hotword;
using AiInput.Windows.Models;
using AiInput.Windows.Native;
using AiInput.Windows.Speech;

namespace AiInput.Windows;

public partial class MainWindow : Window
{
    private readonly AppOptions _options;
    private readonly RuntimeSettings _runtimeSettings;
    private readonly GlobalHotkeyService _hotkeys;
    private readonly WhisperServerManager _whisperServerManager;
    private readonly LocalAsrServerManager _localAsrServerManager;
    private readonly VoiceInputController _controller;
    private bool _initializing = true;
    private bool _closing;
    private bool _inOperation;
    private bool _voiceActive;
    private readonly Stopwatch _elapsed = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly CancellationTokenSource _shutdown = new();
    private ExplanationWindow? _explanationWindow;
    private StatusOverlayWindow? _statusOverlayWindow;

    public MainWindow(AppOptions options, RuntimeSettings runtimeSettings, GlobalHotkeyService hotkeys, WhisperServerManager whisperServerManager, LocalAsrServerManager localAsrServerManager, VoiceInputController controller)
    {
        _options = options;
        _runtimeSettings = runtimeSettings;
        _hotkeys = hotkeys;
        _whisperServerManager = whisperServerManager;
        _localAsrServerManager = localAsrServerManager;
        _controller = controller;

        InitializeComponent();

        ConfigText.Text = $"配置文件：{_options.ConfigPath}";
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        RawKey.Text = _options.Hotkeys.Raw;
        PolishedKey.Text = _options.Hotkeys.Polished;
        GistKey.Text = _options.Hotkeys.SpeechGist;
        ExplainKey.Text = _options.Hotkeys.ClipboardExplain;
        ActiveModelText.Text = _runtimeSettings.SelectedSpeechProfile;
        StatusText.Text = "按一次开始录音，再按一次结束";
        _timer.Tick += OnTimer;
        if (_controller.Learner is { } learner) learner.Reported += OnLearningReport;
        InitializeRuntimeSettingsUi();
        if (SpeechCredential(_runtimeSettings.GetSpeechOptions()) is string key &&
            (key == "" || SecretResolver.IsEnvironment(key) && SecretResolver.Resolve(key) == ""))
            StatusText.Text = "首次使用请点击「编辑模型」，设置识别密钥后保存。";

        _controller.StatusChanged += OnControllerStatusChanged;
        _controller.TranscriptPreviewChanged += OnTranscriptPreviewChanged;
        _controller.ExplanationReady += OnExplanationReady;
        _whisperServerManager.StatusChanged += OnControllerStatusChanged;
        _localAsrServerManager.StatusChanged += OnControllerStatusChanged;
        SourceInitialized += OnSourceInitialized;
        Closing += (_, e) =>
        {
            if (DirtyText.Text.Length > 0 && MessageBox.Show(this, "仍有未保存的设置。放弃并退出？", "语音输入",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                e.Cancel = true;
        };
        Closed += OnClosed;
    }

    private AppOptions _draft = null!;
    private WordMode _wordMode;
    private bool _dialogOpen;

    private void InitializeRuntimeSettingsUi()
    {
        _initializing = true;
        try
        {
            _draft = SettingsFile.Copy(_options);
            BindModels();
            var microphones = MicrophoneDeviceService.ListDevices();
            MicrophoneComboBox.ItemsSource = microphones;
            MicrophoneComboBox.SelectedItem = microphones.FirstOrDefault(d => d.DeviceNumber == _options.Audio.MicrophoneDeviceNumber);
            if (MicrophoneComboBox.SelectedItem is null)
                MicrophoneComboBox.Text = "已配置的麦克风不可用";
            AutoPaste.IsChecked = _draft.Injection.AutoPaste;
            KeepClipboard.IsChecked = _draft.Injection.KeepTranscriptInClipboard;
            AutoPolish.IsChecked = _draft.AutoPolish.Enabled;
            AutoLearn.IsChecked = _draft.AsrHotwords.AutoLearn;
            SecondsBox.Text = _draft.AutoPolish.MinimumDurationSeconds.ToString(CultureInfo.CurrentCulture);
            CharactersBox.Text = _draft.AutoPolish.MinimumCharacters.ToString();
            MaxRecording.Text = _draft.Audio.ToggleMaxSeconds.ToString();
            RecordingCount.Text = _draft.Audio.RetainedRecordingCount.ToString();
            HistoryEnabled.IsChecked = _draft.ContextCache.Enabled;
            SaveRaw.IsChecked = _draft.ContextCache.SaveRawTranscript;
            HistoryCount.Text = _draft.ContextCache.MaxEntries.ToString();
            SegmentAudio.IsChecked = _draft.SpeechOutput.AutoSegmentLongAudio;
            ArabicNumbers.IsChecked = _draft.SpeechOutput.ConvertChineseNumbersToArabic;
            GistPrompt.Text = _draft.SemanticActions.SpeechGistPrompt;
            ExplainPrompt.Text = _draft.SemanticActions.ClipboardExplainPrompt;
            ShowRecordingLimit();
            RefreshCapabilities();
            RefreshHotwordInfo();
            DirtyText.Text = "";
        }
        finally { _initializing = false; }
    }

    private void ShowRecordingLimit()
    {
        var limit = _options.Audio.ToggleMaxSeconds;
        var durationLabel = limit % 60 == 0 ? $"{limit / 60} 分钟" : $"{limit} 秒";
        LimitText.Text = limit > 0 ? $"单次录音上限 {durationLabel}，达到上限时仅复制。" : "再次按下语音快捷键结束录音。";
    }

    private void BindModels()
    {
        var before = _initializing;
        _initializing = true;
        try
        {
            SpeechProfileComboBox.ItemsSource = _draft.SpeechProfiles.Keys.ToArray();
            SpeechProfileComboBox.SelectedItem = _draft.Runtime.SelectedSpeechProfile;
            PolishProfileComboBox.ItemsSource = _draft.PolishProfiles.Keys.ToArray();
            PolishProfileComboBox.SelectedItem = _draft.Runtime.SelectedPolishProfile;
            GistProfileComboBox.ItemsSource = _draft.PolishProfiles.Keys.ToArray();
            GistProfileComboBox.SelectedItem = _draft.Runtime.SelectedGistProfile;
            RefreshCapabilities();
            RefreshTextProfiles();
        }
        finally { _initializing = before; }
    }

    private void RefreshCapabilities()
    {
        var name = SpeechProfileComboBox.SelectedItem as string;
        EditSpeech.IsEnabled = name is not null;
        if (name is null)
        {
            SpeechHint.Text = "请选择识别模型。";
            StreamBadge.Text = PolishBadge.Text = HotwordBadge.Text = "—";
            BuiltInRow.Visibility = Visibility.Collapsed;
            return;
        }
        var speech = _draft.SpeechProfiles[name];
        var model = speech.BailianAsr;
        BuiltInRow.Visibility = speech.IsMessageModel && model.StreamingEnabled && !model.StreamingPreviewOnly
            ? Visibility.Visible : Visibility.Collapsed;
        BuiltInPolish.IsChecked = model.RealtimeDisfluencyRemovalEnabled;
        StreamBadge.Text = speech.StreamingDescription(SegmentAudio.IsChecked == true);
        StreamBadge.ToolTip = speech.IsBailian && model.StreamingEnabled ? model.RealtimeModel : StreamBadge.Text;
        PolishBadge.Text = speech.PolishDescription(model.RealtimeDisfluencyRemovalEnabled);
        HotwordBadge.Text = speech.IsBailian && (!model.StreamingEnabled || model.RealtimeProtocol == "dashscope-native")
            ? "支持热词" : "无即时热词";
        var key = SpeechCredential(speech);
        var summary = speech.Provider switch
        {
            "bailian-asr" => model.StreamingEnabled ? model.RealtimeModel : model.Model,
            "online" => speech.Online.Model,
            "deepseek-asr" => "DeepSeek ASR",
            "whisper-server" => "Whisper · " + speech.WhisperServer.Host + " · " + speech.WhisperServer.Port,
            "local-asr-server" => speech.LocalAsrServer.Provider + " · " + speech.LocalAsrServer.Host + " · " + speech.LocalAsrServer.Port,
            _ => "外部识别命令"
        };
        SpeechHint.Text = key is null ? summary : summary + "   ·   " + ModelEditor.KeyStatus(key);
    }

    private static string? SpeechCredential(SpeechOptions speech) => speech.Provider switch
    {
        "bailian-asr" => speech.BailianAsr.ApiKey,
        "online" => speech.Online.ApiKey,
        "deepseek-asr" => speech.DeepSeekAsr.ApiKey,
        _ => null
    };

    private void RefreshTextProfiles()
    {
        var previous = _initializing;
        _initializing = true;
        try
        {
            string Summary(PolishOptions? p)
            {
                if (p is null) return "请选择文字模型。";
                string state = !p.Enabled ? "已停用" : !p.RequireApiKey && p.ApiKey == "" ? "无需密钥" : ModelEditor.KeyStatus(p.ApiKey);
                return $"{p.Model}   ·   {(p.ApiFormat == "responses" ? "Responses" : "Chat Completions")}   ·   " +
                    $"{(p.Stream ? "流式" : "非流式")}   ·   {state}";
            }
            var polish = _draft.PolishProfiles.GetValueOrDefault(_draft.Runtime.SelectedPolishProfile);
            var gist = _draft.PolishProfiles.GetValueOrDefault(_draft.Runtime.SelectedGistProfile);
            EditPolish.IsEnabled = PolishPrompt.IsEnabled = polish != null;
            EditGist.IsEnabled = gist != null;
            PolishSummary.Text = Summary(polish);
            GistSummary.Text = Summary(gist);
            PolishPrompt.Text = polish?.SystemPrompt ?? "";
        }
        finally { _initializing = previous; }
    }

    private void Option_Click(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        if (sender == BuiltInPolish && SpeechProfileComboBox.SelectedItem is string name)
            _draft.SpeechProfiles[name].BailianAsr.RealtimeDisfluencyRemovalEnabled = BuiltInPolish.IsChecked == true;
        if (sender == BuiltInPolish || sender == SegmentAudio) RefreshCapabilities();
        MarkSettingsDirty();
    }

    private void SpeechProfileComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || SpeechProfileComboBox.SelectedItem is not string name) return;
        _draft.Runtime.SelectedSpeechProfile = name;
        RefreshCapabilities();
        MarkSettingsDirty();
    }

    private void TextProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || sender is not ComboBox { SelectedItem: string name }) return;
        if (sender == PolishProfileComboBox) _draft.Runtime.SelectedPolishProfile = name;
        else _draft.Runtime.SelectedGistProfile = name;
        RefreshTextProfiles();
        MarkSettingsDirty();
    }

    private void PolishPrompt_Changed(object sender, TextChangedEventArgs e)
    {
        if (_initializing || PolishProfileComboBox.SelectedItem is not string name) return;
        _draft.PolishProfiles[name].SystemPrompt = PolishPrompt.Text;
        MarkSettingsDirty();
    }

    private void MicrophoneComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => MarkSettingsDirty();
    private void Setting_Changed(object sender, TextChangedEventArgs e) => MarkSettingsDirty();

    private void MarkSettingsDirty()
    {
        if (_initializing) return;
        DirtyText.Text = "尚未保存";
        StatusText.Text = "点击「保存设置」后生效";
    }

    private void Model_Click(object sender, RoutedEventArgs e)
    {
        if (_inOperation || _controller.RecordingMode is not null || _dialogOpen || sender is not Button { Tag: string action }) return;
        var speech = action.StartsWith("Speech", StringComparison.Ordinal);
        var gist = action.StartsWith("Gist", StringComparison.Ordinal);
        var runtime = _draft.Runtime;
        var old = action.EndsWith("New", StringComparison.Ordinal) ? null : speech
            ? runtime.SelectedSpeechProfile : gist ? runtime.SelectedGistProfile : runtime.SelectedPolishProfile;
        var editor = new ModelEditor(_draft, speech, old) { Owner = this };
        if (!ShowEditor(editor)) return;
        var replacement = editor.Deleted ? "" : editor.ResultName;
        if (speech)
        {
            if (!editor.CreateNew && old != replacement) _draft.SpeechProfiles.Remove(old!);
            if (!editor.Deleted) _draft.SpeechProfiles[replacement] = editor.Speech;
            runtime.SelectedSpeechProfile = replacement;
        }
        else
        {
            if (!editor.CreateNew && old != replacement)
            {
                _draft.PolishProfiles.Remove(old!);
                if (runtime.SelectedPolishProfile == old) runtime.SelectedPolishProfile = replacement;
                if (runtime.SelectedGistProfile == old) runtime.SelectedGistProfile = replacement;
            }
            if (!editor.Deleted) _draft.PolishProfiles[replacement] = editor.Polish;
            if (gist) runtime.SelectedGistProfile = replacement;
            else runtime.SelectedPolishProfile = replacement;
        }
        BindModels();
        MarkSettingsDirty();
        if (editor.Deleted) StatusText.Text = "配置已移出列表。请为受影响的用途重新选择模型。";
    }

    private bool ShowEditor(Window editor)
    {
        _dialogOpen = true;
        try { return editor.ShowDialog() == true; }
        finally { _dialogOpen = false; }
    }

    private void RefreshHotwordInfo()
    {
        if (_draft is null) return;
        var store = _controller.Hotwords;
        var all = store.All;
        var active = all.Count(w => w.IsActive);
        HotwordInfoText.Text = store.LoadError is null
            ? $"{active} 个热词生效 · {all.Count - active} 个观察中"
            : "词表读取失败 · 请检查个人目录中的 hotwords.json";
        HotwordInfoText.ToolTip = store.FilePath;
        TermsMode.Style = FindStyle(_wordMode == WordMode.Terms);
        CorrectionsMode.Style = FindStyle(_wordMode == WordMode.Replace);
        ContextMode.Style = FindStyle(_wordMode == WordMode.Rules);
        Style FindStyle(bool current) => (Style)FindResource(current ? "Primary" : "Quiet");
        var (label, detail, scale, help) = _wordMode switch
        {
            WordMode.Terms => ("热词", "别名 / 备注", "权重", "热词提示识别模型优先采用指定写法。保存后下次录音生效。"),
            WordMode.Replace => ("固定纠错", "改为", "类型", "按词组在本机替换。两栏相同可保护原词，点击「保存设置」生效。"),
            _ => ("上下文规则", "匹配表达式", "替换为", "按顺序执行的本机正则规则。点击「保存设置」生效。")
        };
        NewEntry.Content = "＋ 添加" + label;
        EntryTitle.Text = _wordMode == WordMode.Replace ? "识别成" : _wordMode == WordMode.Rules ? "描述" : "热词";
        EntryDetail.Text = detail;
        EntryValue.Text = scale;
        EntryHelp.Text = help;
        ReloadHotwordsButton.Visibility = _wordMode == WordMode.Terms ? Visibility.Visible : Visibility.Collapsed;
        NewEntry.IsEnabled = _wordMode != WordMode.Terms || store.LoadError == null;
        IEnumerable<WordRow> rows = _wordMode switch
        {
            WordMode.Terms => all.Select(w => new WordRow(w.Term,
                string.Join(" · ", new[] { string.Join("，", w.Aliases), w.Note }.Where(s => !string.IsNullOrWhiteSpace(s))),
                w.Weight.ToString(), w.IsActive ? (w.Source == "manual" ? "手动" : "已生效") : $"观察 {w.HitStreak}/3", w)),
            WordMode.Replace => _draft.Injection.WordReplacements.Select(p =>
                new WordRow(p.Key, p.Value, p.Key == p.Value ? "保护" : "替换", "本机", p.Key)),
            _ => _draft.Injection.ContextRules.Select(r => new WordRow(
                r.Description.Length == 0 ? "自定义规则" : r.Description, r.Pattern, r.Replacement, r.Enabled ? "已启用" : "停用", r))
        };
        var search = WordSearch.Text.Trim();
        var shown = rows.Where(r => search == "" || r.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            r.Detail.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            r.Value.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        var selected = (WordsList.SelectedItem as WordRow)?.Title;
        WordsList.ItemsSource = shown;
        WordsList.SelectedItem = shown.FirstOrDefault(r => r.Title == selected);
        WordCount.Text = $"共 {shown.Length} 条";
        NoWords.Text = search.Length == 0 ? $"暂无{label}，点击右上角添加" : "没有匹配的词条";
        NoWords.Visibility = shown.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        WordSelection_Changed(null, null);
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => RefreshHotwordInfo();
    private void WordSelection_Changed(object? sender, SelectionChangedEventArgs? e)
    {
        if (EditEntry != null && DeleteEntry != null)
            EditEntry.IsEnabled = DeleteEntry.IsEnabled = WordsList.SelectedItem is WordRow;
    }

    private void WordMode_Click(object sender, RoutedEventArgs e)
    {
        _wordMode = Enum.Parse<WordMode>((string)((Button)sender).Tag);
        WordSearch.Clear();
        RefreshHotwordInfo();
    }

    private void NewEntry_Click(object sender, RoutedEventArgs e) => ShowWordEditor(null);
    private void EditEntry_Click(object sender, RoutedEventArgs e)
    {
        if (WordsList.SelectedItem is WordRow row) ShowWordEditor(row);
    }
    private void EditEntry_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(WordsList, source) is ListBoxItem)
            EditEntry_Click(sender, e);
    }

    private void ShowWordEditor(WordRow? row)
    {
        if (_inOperation || _controller.RecordingMode != null) return;
        var dialog = new WordEditor(_wordMode, row, _controller.Hotwords, _draft.Injection) { Owner = this };
        if (ShowEditor(dialog))
        {
            WordSearch.Clear();
            if (_wordMode != WordMode.Terms) MarkSettingsDirty();
            else StatusText.Text = "热词已保存，下次录音生效";
        }
        RefreshHotwordInfo();
    }

    private void DeleteEntry_Click(object sender, RoutedEventArgs e)
    {
        if (WordsList.SelectedItem is not WordRow row) return;
        _dialogOpen = true;
        try
        {
            var text = _wordMode == WordMode.Terms ? "确认从个人词表移除这个热词？立即生效。" : "确认删除这条纠错规则？保存设置后生效。";
            if (MessageBox.Show(this, text, "删除词条", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (_wordMode == WordMode.Terms)
            {
                if (!_controller.Hotwords.Remove(row.Title)) throw new InvalidDataException("原词条已变更，请重新加载。");
                StatusText.Text = "热词已删除";
            }
            else
            {
                if (_wordMode == WordMode.Replace) _draft.Injection.WordReplacements.Remove(row.Title);
                else _draft.Injection.ContextRules.Remove((ContextRule)row.Source);
                MarkSettingsDirty();
            }
        }
        catch (Exception ex) { StatusText.Text = SettingsFile.ErrorText(ex); }
        finally { _dialogOpen = false; RefreshHotwordInfo(); }
    }

    private void ReloadHotwordsButton_Click(object sender, RoutedEventArgs e)
    {
        _controller.Hotwords.Load();
        RefreshHotwordInfo();
        StatusText.Text = _controller.Hotwords.LoadError is null ? "已重新加载个人词表" : HotwordInfoText.Text;
    }

    private void OnLearningReport(object? sender, string report)
    {
        if (_closing) return;
        AppendLog(report);
        RefreshHotwordInfo();
    }

    private void OpenPrivate_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(AppLocalPaths.PrivateDirectory) { UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = SettingsFile.ErrorText(ex); }
    }

    private void ReadSettings()
    {
        static int Count(TextBox control, string label, int minimum = 0)
        {
            if (!int.TryParse(control.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < minimum)
                throw new InvalidDataException($"{label}应为不小于 {minimum} 的整数。");
            return n;
        }
        if (!double.TryParse(SecondsBox.Text.Trim(), NumberStyles.AllowDecimalPoint,
            CultureInfo.CurrentCulture, out var seconds) || !double.IsFinite(seconds) || seconds < 0)
            throw new InvalidDataException("自动润色时长应为非负数。");
        _draft.AutoPolish.Enabled = AutoPolish.IsChecked == true;
        _draft.AutoPolish.MinimumDurationSeconds = seconds;
        _draft.AutoPolish.MinimumCharacters = Count(CharactersBox, "自动润色字数");
        _draft.AsrHotwords.AutoLearn = AutoLearn.IsChecked == true;
        _draft.Audio.ToggleMaxSeconds = Count(MaxRecording, "录音上限");
        _draft.Audio.RetainedRecordingCount = Count(RecordingCount, "录音保留数");
        if (MicrophoneComboBox.SelectedItem is MicrophoneDeviceInfo device)
            _draft.Audio.MicrophoneDeviceNumber = device.DeviceNumber;
        _draft.Injection.AutoPaste = AutoPaste.IsChecked == true;
        _draft.Injection.KeepTranscriptInClipboard = KeepClipboard.IsChecked == true;
        if (!_draft.Injection.KeepTranscriptInClipboard) _draft.Injection.RestoreClipboardText = true;
        _draft.ContextCache.Enabled = HistoryEnabled.IsChecked == true;
        _draft.ContextCache.SaveRawTranscript = SaveRaw.IsChecked == true;
        _draft.ContextCache.MaxEntries = Count(HistoryCount, "历史条数", 1);
        _draft.SpeechOutput.AutoSegmentLongAudio = SegmentAudio.IsChecked == true;
        _draft.SpeechOutput.ConvertChineseNumbersToArabic = ArabicNumbers.IsChecked == true;
        _draft.SemanticActions.SpeechGistPrompt = GistPrompt.Text.Trim();
        _draft.SemanticActions.ClipboardExplainPrompt = ExplainPrompt.Text.Trim();
        if (_draft.SemanticActions.SpeechGistPrompt == "" || _draft.SemanticActions.ClipboardExplainPrompt == "")
            throw new InvalidDataException("请填写省流和剪贴板解释的提示词。");
    }

    private async void SaveSettingsButton_Click(object sender, RoutedEventArgs e) => await CommitAsync(false);
    private async void ReloadSettings_Click(object sender, RoutedEventArgs e) => await CommitAsync(true);

    internal async Task CommitAsync(bool reload)
    {
        if (_inOperation || _controller.IsBusy || _controller.RecordingMode != null || _dialogOpen) return;
        _inOperation = true;
        SetButtonsEnabled(false);
        try
        {
            if (reload)
            {
                if (DirtyText.Text.Length > 0 && MessageBox.Show(this, "放弃未保存的设置，重新读取磁盘上的内容？",
                    "重新加载设置", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;
                var next = SettingsFile.Load(_options.ConfigPath, create: false);
                if (!SameStartupSettings(_options, next))
                    throw new InvalidDataException("快捷键或录音设备格式已更改。请重启应用加载这些设置。");
                _options.SavedJson = next.SavedJson;
                _draft = next;
                _controller.Hotwords.Load();
            }
            else
            {
                ReadSettings();
                SettingsFile.Save(_options, _draft);
            }

            if (!_draft.AsrHotwords.AutoLearn || reload ||
                _draft.Runtime.SelectedGistProfile != _options.Runtime.SelectedGistProfile ||
                _draft.PolishProfiles[_draft.Runtime.SelectedGistProfile].BaseUrl !=
                    _options.PolishProfiles[_options.Runtime.SelectedGistProfile].BaseUrl)
                _controller.Learner?.Reset();
            _runtimeSettings.Apply(_draft);
            InitializeRuntimeSettingsUi();
            ActiveModelText.Text = _runtimeSettings.SelectedSpeechProfile;
            try
            {
                await AsrProfileSwitcher.ApplyAsync(_runtimeSettings.GetSpeechOptions(),
                    _whisperServerManager, _localAsrServerManager, _shutdown.Token);
                StatusText.Text = reload ? "设置已重新加载" : "设置已保存并生效";
                if (_controller.Hotwords.LoadError != null) StatusText.Text += " · 个人词表加载失败";
                AppendLog(StatusText.Text);
            }
            catch (Exception ex) when (!_closing)
            {
                StatusText.Text = "设置已载入，但识别服务未就绪，请查看运行日志";
                AppendLog(ex.Message);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = (reload ? "重新加载失败 · " : "保存失败 · ") + SettingsFile.ErrorText(ex);
            AppendLog(StatusText.Text);
        }
        finally
        {
            _inOperation = false;
            if (!_closing) SetButtonsEnabled(true);
        }
    }

    private static bool SameStartupSettings(AppOptions a, AppOptions b) =>
        a.Hotkeys.Raw == b.Hotkeys.Raw && a.Hotkeys.Polished == b.Hotkeys.Polished &&
        a.Hotkeys.SpeechGist == b.Hotkeys.SpeechGist && a.Hotkeys.ClipboardExplain == b.Hotkeys.ClipboardExplain &&
        a.Audio.SampleRate == b.Audio.SampleRate && a.Audio.Channels == b.Audio.Channels &&
        a.Audio.MaxSeconds == b.Audio.MaxSeconds && a.Audio.Provider == b.Audio.Provider &&
        a.Audio.InboxDirectory == b.Audio.InboxDirectory;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        _hotkeys.Attach(hwnd);
        _hotkeys.Pressed += OnHotkeyPressed;

        RegisterHotkey(HotkeyAction.Polished, _options.Hotkeys.Polished);
        RegisterHotkey(HotkeyAction.Raw, _options.Hotkeys.Raw);
        RegisterHotkey(HotkeyAction.SpeechGist, _options.Hotkeys.SpeechGist);
        RegisterHotkey(HotkeyAction.ClipboardExplain, _options.Hotkeys.ClipboardExplain);
    }

    private void RegisterHotkey(HotkeyAction action, string gestureText)
    {
        if (!HotkeyGesture.TryParse(gestureText, out var gesture))
        {
            AppendLog($"快捷键无效：{GetActionLabel(action)} = {gestureText}");
            return;
        }

        try
        {
            _hotkeys.Register(action, gesture);
            AppendLog($"已注册快捷键：{GetActionLabel(action)} = {gesture}");
        }
        catch (Exception ex)
        {
            AppendLog($"注册快捷键失败：{GetActionLabel(action)} ({gestureText})：{ex.Message}");
        }
    }

    private void OnHotkeyPressed(object? sender, HotkeyPressedEventArgs e)
    {
        var targetWindow = e.TargetWindow;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (e.Action == HotkeyAction.ClipboardExplain)
            {
                await ExplainClipboardAsync();
                return;
            }

            await RunModeAsync(ToInputMode(e.Action), targetWindow);
        });
    }

    private async void PolishedButton_Click(object sender, RoutedEventArgs e)
    {
        await RunModeAsync(InputMode.Polished, ForegroundWindow.CaptureExternal());
    }

    private async void RawButton_Click(object sender, RoutedEventArgs e)
    {
        await RunModeAsync(InputMode.Raw, ForegroundWindow.CaptureExternal());
    }

    private async void GistButton_Click(object sender, RoutedEventArgs e)
    {
        await RunModeAsync(InputMode.SpeechGist, ForegroundWindow.CaptureExternal());
    }

    private async void ExplainButton_Click(object sender, RoutedEventArgs e)
    {
        await ExplainClipboardAsync();
    }

    private async Task RunModeAsync(InputMode mode, nint targetWindow)
    {
        if (_closing || _inOperation || _dialogOpen || _controller.IsBusy) return;
        if (_controller.RecordingMode is null && SpeechCredential(_runtimeSettings.GetSpeechOptions()) is string key)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(SecretResolver.Resolve(key)))
                    throw new InvalidDataException("请先在「识别与输入」中编辑模型并设置 API 密钥。");
            }
            catch (InvalidDataException ex)
            {
                StatusText.Text = ex.Message;
                EnsureStatusOverlay().Begin(targetWindow != 0 ? targetWindow : new WindowInteropHelper(this).Handle);
                EnsureStatusOverlay().Notify(ex.Message);
                return;
            }
        }
        _inOperation = true;
        SetButtonsEnabled(false);
        var starting = _controller.RecordingMode is null;
        _voiceActive = true;
        try
        {
            if (starting)
            {
                EnsureStatusOverlay().Begin(targetWindow != 0 ? targetWindow : new WindowInteropHelper(this).Handle);
                ActivityText.Text = "正在连接";
            }
            else
            {
                _timer.Stop();
                ActivityText.Text = "正在处理";
            }
            await _controller.RunOnceAsync(mode, targetWindow, _shutdown.Token);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception ex)
        {
            StatusText.Text = "失败：" + ex.Message;
            AppendLog(StatusText.Text);
        }
        finally
        {
            _inOperation = false;
            if (!_closing)
            {
                if (_controller.RecordingMode is not null)
                {
                    _elapsed.Restart();
                    _timer.Start();
                    ActivityText.Text = "录音中";
                }
                else
                {
                    EndVoice();
                }
                SetButtonsEnabled(true);
                RefreshHotwordInfo();
            }
        }
    }

    private async void OnTimer(object? sender, EventArgs e)
    {
        if (!_voiceActive || _inOperation || _controller.RecordingMode is not InputMode mode) return;
        var elapsed = _elapsed.Elapsed;
        _statusOverlayWindow?.SetElapsed(elapsed);
        ActivityText.Text = $"录音中  {(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
        var remaining = _options.Audio.ToggleMaxSeconds - (int)elapsed.TotalSeconds;
        if (remaining is > 0 and <= 15) _statusOverlayWindow?.SetStatus($"还剩 {remaining} 秒，到时自动复制");
        if (_options.Audio.ToggleMaxSeconds > 0 && elapsed.TotalSeconds >= _options.Audio.ToggleMaxSeconds)
        {
            AppendLog("已达到录音时限，自动结束并复制文字。");
            await RunModeAsync(mode, 0);
        }
    }

    private void EndVoice()
    {
        _voiceActive = false;
        _timer.Stop();
        _elapsed.Reset();
        ActivityText.Text = "就绪";
        var message = StatusText.Text;
        if (message.StartsWith("完成：", StringComparison.Ordinal) || message == "已取消")
            _statusOverlayWindow?.SetIdle();
        else
            _statusOverlayWindow?.Notify(message);
    }

    private async Task ExplainClipboardAsync()
    {
        if (_closing || _inOperation || _dialogOpen || _controller.RecordingMode is not null) return;
        _inOperation = true;
        SetButtonsEnabled(false);
        try { await _controller.ExplainClipboardAsync(_shutdown.Token); }
        finally
        {
            _inOperation = false;
            SetButtonsEnabled(true);
        }
    }

    private static InputMode ToInputMode(HotkeyAction action)
    {
        return action switch
        {
            HotkeyAction.Polished => InputMode.Polished,
            HotkeyAction.SpeechGist => InputMode.SpeechGist,
            _ => InputMode.Raw
        };
    }

    private static string GetActionLabel(HotkeyAction action)
    {
        return action switch
        {
            HotkeyAction.Polished => "润色输入",
            HotkeyAction.Raw => "原文输入",
            HotkeyAction.SpeechGist => "省流表达",
            HotkeyAction.ClipboardExplain => "解释剪贴板",
            _ => action.ToString()
        };
    }

    private void OnExplanationReady(object? sender, string explanation)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_closing) return;
            if (_explanationWindow is null)
            {
                _explanationWindow = new ExplanationWindow { Owner = this };
                _explanationWindow.Closed += (_, _) => _explanationWindow = null;
            }

            _explanationWindow.SetText(explanation);
            if (!_explanationWindow.IsVisible)
            {
                _explanationWindow.Show();
            }
            _explanationWindow.Activate();
        });
    }

    private void OnControllerStatusChanged(object? sender, string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => OnControllerStatusChanged(sender, message));
            return;
        }
        if (_closing) return;
        AppendLog(message);
        if (sender != _controller || message.StartsWith("直连网络已就绪", StringComparison.Ordinal)) return;
        if (!_voiceActive && !_inOperation) return;
        StatusText.Text = message;
        if (!_voiceActive) return;
        _statusOverlayWindow?.SetStatus(message);
        if (!_inOperation && _controller.RecordingMode is null)
        {
            EndVoice();
            SetButtonsEnabled(true);
        }
    }

    private void OnTranscriptPreviewChanged(object? sender, string text)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => OnTranscriptPreviewChanged(sender, text));
            return;
        }
        if (!_closing && _voiceActive) _statusOverlayWindow?.SetTranscriptPreview(text);
    }

    private StatusOverlayWindow EnsureStatusOverlay() => _statusOverlayWindow ??= new StatusOverlayWindow();

    private void SetButtonsEnabled(bool enabled)
    {
        var mode = _controller.RecordingMode;
        PolishedButton.IsEnabled = RawButton.IsEnabled = GistButton.IsEnabled = enabled;
        ExplainButton.IsEnabled = SaveSettingsButton.IsEnabled = ReloadSettingsButton.IsEnabled =
            SettingsTabs.IsEnabled = enabled && mode is null;
        RawLabel.Text = mode == InputMode.Raw ? "结束录音" : "原文输入";
        PolishedLabel.Text = mode == InputMode.Polished ? "结束录音" : "润色输入";
        GistLabel.Text = mode == InputMode.SpeechGist ? "结束录音" : "省流表达";
    }

    private void AppendLog(string message)
    {
        if (_closing) return;
        if (LogTextBox.Text.Length > 48000)
        {
            var first = LogTextBox.Text.IndexOf('\n', 12000);
            LogTextBox.Text = first < 0 ? string.Empty : LogTextBox.Text[(first + 1)..];
        }
        LogTextBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {(message.Length <= 1500 ? message : message[..1500] + "…")}{Environment.NewLine}");
        LogTextBox.ScrollToEnd();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closing = true;
        _timer.Stop();
        _timer.Tick -= OnTimer;
        _shutdown.Cancel();
        _shutdown.Dispose();
        if (_controller.Learner is { } learner) learner.Reported -= OnLearningReport;
        _statusOverlayWindow?.Close();
        _explanationWindow?.Close();
        _controller.StatusChanged -= OnControllerStatusChanged;
        _controller.TranscriptPreviewChanged -= OnTranscriptPreviewChanged;
        _controller.ExplanationReady -= OnExplanationReady;
        _whisperServerManager.StatusChanged -= OnControllerStatusChanged;
        _localAsrServerManager.StatusChanged -= OnControllerStatusChanged;
        _hotkeys.Pressed -= OnHotkeyPressed;
        _hotkeys.Dispose();
    }
}
