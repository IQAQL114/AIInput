using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AiInput.Windows.Configuration;

namespace AiInput.Windows;

public partial class ModelEditor : Window
{
    private static readonly string[] SpeechKinds =
        ["bailian-asr", "online", "deepseek-asr", "local-asr-server", "whisper-server", "offline-command"];
    private static readonly string[] SpeechLabels =
        ["阿里云百炼", "兼容接口 · 听写", "DeepSeek ASR", "本地 ASR 服务", "Whisper 服务", "本地命令"];
    private static readonly string[] TextKinds = ["openai-compatible", "deepseek"];
    private static readonly string[] TextLabels = ["OpenAI 兼容", "DeepSeek"];
    private readonly bool _speech;
    private readonly string? _original;
    private readonly string[] _names;
    private readonly List<Action> _apply = new();
    private readonly Dictionary<string, Control> _fields = new();
    private string _previousKey = "";
    private string _previousService = "";
    private bool _loading = true;
    private bool _copy;
    public string ResultName { get; private set; } = "";
    public bool Deleted { get; private set; }
    public bool CreateNew => _original is null || _copy;
    public SpeechOptions Speech { get; private set; } = new();
    public PolishOptions Polish { get; private set; } = new();
    internal T Field<T>(string name) where T : Control => (T)_fields[name];

    public ModelEditor(AppOptions draft, bool speech, string? original)
    {
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 12);
        _speech = speech;
        _original = original;
        _names = speech ? draft.SpeechProfiles.Keys.ToArray() : draft.PolishProfiles.Keys.ToArray();
        if (speech)
        {
            Speech = original is null ? NewSpeech("bailian-asr") : SettingsFile.Copy(draft.SpeechProfiles[original]);
            Provider.ItemsSource = SpeechLabels;
            Provider.SelectedIndex = Array.IndexOf(SpeechKinds, Speech.Provider);
        }
        else
        {
            Polish = original is null ? NewPolish("openai-compatible") : SettingsFile.Copy(draft.PolishProfiles[original]);
            Provider.ItemsSource = TextLabels;
            Provider.SelectedIndex = Array.IndexOf(TextKinds, Polish.Provider);
        }

        ProfileName.Text = original ?? "";
        Provider.IsEnabled = CreateNew;
        Actions.Visibility = CreateNew ? Visibility.Collapsed : Visibility.Visible;
        Remove.IsEnabled = _names.Length > 1;
        ParametersTitle.Text = speech ? "识别参数" : "生成参数";
        _loading = false;
        BuildForm();
    }

    private static SpeechOptions NewSpeech(string provider)
    {
        var speech = new SpeechOptions { Provider = provider };
        switch (provider)
        {
            case "online": speech.Online.ApiKey = ""; break;
            case "deepseek-asr": speech.DeepSeekAsr.ApiKey = ""; break;
            case "bailian-asr":
                speech.BailianAsr = new()
                {
                    ApiKey = "", Model = "qwen-audio-3.1-asr-flash", StreamingEnabled = true,
                    RealtimeModel = "qwen-audio-3.1-asr-flash-message", RealtimeIntermediateResultEnabled = true,
                    RealtimeDisfluencyRemovalEnabled = true, StreamingPreviewOnly = false
                };
                break;
        }
        return speech;
    }

    private static PolishOptions NewPolish(string provider) => new()
    {
        Provider = provider, ApiKey = "",
        Model = provider == "deepseek" ? "deepseek-chat" : "gpt-4o-mini",
        BaseUrl = provider == "deepseek" ? "https://api.deepseek.com" : "https://api.openai.com/v1"
    };

    private void Provider_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || Provider.SelectedIndex < 0) return;
        if (_speech) Speech = NewSpeech(SpeechKinds[Provider.SelectedIndex]);
        else Polish = NewPolish(TextKinds[Provider.SelectedIndex]);
        BuildForm();
    }

    private void BuildForm()
    {
        _apply.Clear();
        _fields.Clear();
        foreach (var panel in new[] { Connection, Parameters, Extra }) panel.Children.Clear();
        Problem.Visibility = Visibility.Collapsed;
        DialogHeading.Text = Title = (CreateNew ? "新建" : "编辑") + (_speech ? "识别模型" : "文字模型");
        DialogSubtitle.Text = "先应用到设置，再点主窗口的「保存设置」生效。";
        if (_speech) BuildSpeechFields();
        else BuildPolishFields();
        Advanced.Visibility = Extra.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ConfigureKey();
    }

    private void ConfigureKey()
    {
        Credentials.Visibility = Visibility.Collapsed;
        KeyValue.Clear();
        EnvironmentName.Clear();
        _previousService = Service();
        _previousKey = _speech ? Speech.Provider switch
        {
            "bailian-asr" => Speech.BailianAsr.ApiKey,
            "online" => Speech.Online.ApiKey,
            "deepseek-asr" => Speech.DeepSeekAsr.ApiKey,
            _ => ""
        } : Polish.ApiKey;
        if (_previousService.Length == 0) return;
        Credentials.Visibility = Visibility.Visible;
        var hasOld = !CreateNew && _previousKey.Length != 0;
        KeyMode.ItemsSource = hasOld
            ? new[] { "保留原凭据", "输入新密钥", "环境变量", "清除凭据" }
            : new[] { "输入新密钥", "环境变量", "暂不配置" };
        if (SecretResolver.IsEnvironment(_previousKey) && hasOld)
            EnvironmentName.Text = _previousKey[4..];
        KeyState.Text = hasOld ? KeyStatus(_previousKey) : "未配置";
        KeyMode.SelectedIndex = hasOld && SecretResolver.IsEnvironment(_previousKey) &&
            SecretResolver.Resolve(_previousKey).Length == 0 ? 1 : 0;
        UpdateKeyInput();
    }

    internal static string KeyStatus(string key)
    {
        if (key.Length == 0) return "未配置密钥";
        if (SecretResolver.IsEnvironment(key))
            return string.IsNullOrWhiteSpace(SecretResolver.Resolve(key)) ? "环境变量未设置" : "使用环境变量";
        try { _ = SecretResolver.Resolve(key); return "已加密保存"; }
        catch (InvalidDataException) { return "密钥需重新录入"; }
    }

    private void KeyMode_Changed(object sender, SelectionChangedEventArgs e) => UpdateKeyInput();

    private void UpdateKeyInput()
    {
        var mode = KeyMode.SelectedItem as string;
        var input = mode == "输入新密钥";
        var env = mode == "环境变量";
        KeyValue.Visibility = input ? Visibility.Visible : Visibility.Collapsed;
        EnvironmentName.Visibility = env ? Visibility.Visible : Visibility.Collapsed;
        KeyMessage.Visibility = !input && !env ? Visibility.Visible : Visibility.Collapsed;
        KeyMessage.Text = mode == "保留原凭据"
            ? (SecretResolver.IsEnvironment(_previousKey) ? _previousKey[4..] : "沿用加密保存的密钥")
            : "此配置将不再使用密钥。";
        KeyHint.Text = input && !CreateNew && SecretResolver.IsEnvironment(_previousKey)
            ? $"留空沿用环境变量 {_previousKey[4..]}。输入新密钥后由 Windows 加密保存。"
            : input ? "仅当前 Windows 账户可解密。复制模型不会带走密钥。"
            : env ? "填写环境变量名，例如 ASR_API_KEY。请勿在这里粘贴密钥。"
            : "更改服务地址后需重新指定凭据。";
    }

    private string Service() => !_speech ? Polish.BaseUrl : Speech.Provider switch
    {
        "online" => Speech.Online.BaseUrl,
        "deepseek-asr" => Speech.DeepSeekAsr.BaseUrl,
        "bailian-asr" => Speech.BailianAsr.BaseUrl + "\n" + Speech.BailianAsr.RealtimeEndpoint,
        _ => ""
    };

    private string ReadKey()
    {
        switch (KeyMode.SelectedItem as string)
        {
            case "保留原凭据":
                if (Service() != _previousService)
                    throw new InvalidDataException("服务地址已改变，请重新选择凭据来源。");
                return _previousKey;
            case "输入新密钥":
                if (KeyValue.Password.Length == 0 && !CreateNew && Service() == _previousService &&
                    SecretResolver.IsEnvironment(_previousKey)) return _previousKey;
                return SecretResolver.Protect(KeyValue.Password);
            case "环境变量":
                var key = "env:" + EnvironmentName.Text.Trim();
                if (!SecretResolver.IsEnvironment(key)) throw new InvalidDataException("请输入有效的环境变量名称。");
                return key;
            case "清除凭据" or "暂不配置": return "";
            default: throw new InvalidDataException("请选择凭据来源。");
        }
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ResultName = ProfileName.Text.Trim();
            ProfileValidation.Name(ResultName);
            if (_names.Any(n => (CreateNew || n != _original) &&
                n.Equals(ResultName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("配置名称已存在，请换一个名称。");
            foreach (var apply in _apply) apply();
            if (_speech)
            {
                ProfileValidation.Speech(Speech);
                switch (Speech.Provider)
                {
                    case "bailian-asr": Speech.BailianAsr.ApiKey = ReadKey(); break;
                    case "online": Speech.Online.ApiKey = ReadKey(); break;
                    case "deepseek-asr": Speech.DeepSeekAsr.ApiKey = ReadKey(); break;
                }
            }
            else
            {
                ProfileValidation.Polish(Polish);
                Polish.ApiKey = ReadKey();
            }
            KeyValue.Clear();
            DialogResult = true;
        }
        catch (Exception ex) { ShowProblem(SettingsFile.ErrorText(ex)); }
    }

    private void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        _copy = true;
        if (Speech.Provider == "online") Speech.Online.ApiKey = "";
        else Speech.Online = new();
        if (Speech.Provider == "bailian-asr") Speech.BailianAsr.ApiKey = "";
        else Speech.BailianAsr = new();
        if (Speech.Provider == "deepseek-asr") Speech.DeepSeekAsr.ApiKey = "";
        else Speech.DeepSeekAsr = new();
        Polish.ApiKey = "";
        ProfileName.Text = _original + " 副本";
        DialogHeading.Text = Title = _speech ? "复制识别模型" : "复制文字模型";
        Actions.Visibility = Visibility.Collapsed;
        ConfigureKey();
        ProfileName.SelectAll();
        ProfileName.Focus();
        EditorScroll.ScrollToTop();
        Problem.Visibility = Visibility.Collapsed;
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (CreateNew || _names.Length <= 1) return;
        if (MessageBox.Show(this, "从设置中删除「" + _original + "」？保存设置后生效。", "删除配置",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Deleted = true;
        DialogResult = true;
    }

    private void ShowProblem(string message)
    {
        Problem.Text = message;
        Problem.Visibility = Visibility.Visible;
    }

    private TextBox Input(Panel panel, string label, string value, Action<string> apply, bool multiline = false)
    {
        panel.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Caption") });
        var field = new TextBox { Text = value };
        if (value.Length > 54 && !multiline)
        {
            field.TextWrapping = TextWrapping.Wrap;
            field.Height = double.NaN;
            field.MinHeight = 36;
            field.MaxHeight = 86;
            field.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        if (multiline) field.Style = (Style)FindResource("Memo");
        AutomationProperties.SetName(field, label);
        panel.Children.Add(field);
        _fields.Add(label, field);
        _apply.Add(() => apply(field.Text.Trim()));
        return field;
    }

    private void Number(Panel panel, string label, int value, Action<int> apply)
    {
        Input(panel, label, value.ToString(CultureInfo.InvariantCulture), s =>
        {
            if (!int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                throw new InvalidDataException(label + "应为非负整数。");
            apply(number);
        });
    }

    private void Choice(Panel panel, string label, string value, string[] options, Action<string> apply)
    {
        panel.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Caption") });
        var field = new ComboBox { ItemsSource = options, SelectedItem = value };
        AutomationProperties.SetName(field, label);
        panel.Children.Add(field);
        _fields.Add(label, field);
        _apply.Add(() => apply(field.SelectedItem as string ?? throw new InvalidDataException("请选择" + label + "。")));
    }

    private CheckBox Switch(Panel panel, string label, bool value, Action<bool> apply)
    {
        var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var field = new CheckBox { IsChecked = value };
        AutomationProperties.SetName(field, label);
        DockPanel.SetDock(field, Dock.Right);
        row.Children.Add(field);
        row.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(row);
        _fields.Add(label, field);
        _apply.Add(() => apply(field.IsChecked == true));
        return field;
    }

    private void Files(List<string> files, Action<List<string>> apply) =>
        Input(Extra, "依赖文件 · 每行一个路径", string.Join(Environment.NewLine, files), text =>
            apply(text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()), true);

    private void BuildSpeechFields()
    {
        var p = Speech;
        switch (p.Provider)
        {
            case "bailian-asr":
                var a = p.BailianAsr;
                Input(Connection, "整段识别地址", a.BaseUrl, v => a.BaseUrl = v);
                Input(Connection, "整段模型 ID", a.Model, v => a.Model = v);
                var stream = Switch(Parameters, "实时流式识别", a.StreamingEnabled, v => a.StreamingEnabled = v);
                var realtime = new StackPanel();
                Parameters.Children.Add(realtime);
                void DisplayStream() => realtime.Visibility = stream.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
                stream.Click += (_, _) => DisplayStream();
                DisplayStream();
                Input(realtime, "实时模型 ID", a.RealtimeModel, v => a.RealtimeModel = v);
                Input(realtime, "实时服务地址", a.RealtimeEndpoint, v => a.RealtimeEndpoint = v);
                Choice(realtime, "实时协议", a.RealtimeProtocol, ["dashscope-native", "qwen-realtime"], v => a.RealtimeProtocol = v);
                Switch(realtime, "流式仅预览，结束时再整段识别一次", a.StreamingPreviewOnly, v => a.StreamingPreviewOnly = v);
                Switch(realtime, "请求中间字幕 · 原生协议", a.RealtimeIntermediateResultEnabled, v => a.RealtimeIntermediateResultEnabled = v);
                Switch(realtime, "去除口头停顿与重复 · 原生协议", a.RealtimeDisfluencyRemovalEnabled, v => a.RealtimeDisfluencyRemovalEnabled = v);
                Switch(Extra, "服务端静音断句 · Qwen 实时协议", a.RealtimeServerVadEnabled, v => a.RealtimeServerVadEnabled = v);
                Switch(Extra, "预测标点", a.RealtimePunctuationPredictionEnabled, v => a.RealtimePunctuationPredictionEnabled = v);
                Switch(Extra, "数字规范化", a.RealtimeInverseTextNormalizationEnabled, v => a.RealtimeInverseTextNormalizationEnabled = v);
                Input(Extra, "实时语言提示", a.RealtimeLanguageHints, v => a.RealtimeLanguageHints = v);
                Number(Extra, "连接尝试次数", a.RealtimeConnectAttempts, v => a.RealtimeConnectAttempts = v);
                Number(Extra, "连接时限（秒）", a.RealtimeConnectTimeoutSeconds, v => a.RealtimeConnectTimeoutSeconds = v);
                Number(Extra, "收尾时限（秒）", a.RealtimeFinishTimeoutSeconds, v => a.RealtimeFinishTimeoutSeconds = v);
                Number(Extra, "请求时限（秒）", a.TimeoutSeconds, v => a.TimeoutSeconds = v);
                break;
            case "online":
                Input(Connection, "API 基础地址 · 自动追加 /audio/transcriptions", p.Online.BaseUrl, v => p.Online.BaseUrl = v);
                Input(Connection, "模型 ID", p.Online.Model, v => p.Online.Model = v);
                Number(Parameters, "请求时限（秒）", p.Online.TimeoutSeconds, v => p.Online.TimeoutSeconds = v);
                break;
            case "deepseek-asr":
                Input(Connection, "API 基础地址 · 自动追加 /v1/tools/asr", p.DeepSeekAsr.BaseUrl, v => p.DeepSeekAsr.BaseUrl = v);
                Number(Parameters, "请求时限（秒）", p.DeepSeekAsr.TimeoutSeconds, v => p.DeepSeekAsr.TimeoutSeconds = v);
                Parameters.Children.Add(new TextBlock { Text = "此接口由服务端选择模型，使用整段音频。", Style = (Style)FindResource("Hint") });
                break;
            case "local-asr-server":
                var s = p.LocalAsrServer;
                Input(Connection, "主机", s.Host, v => s.Host = v);
                Number(Connection, "端口", s.Port, v => s.Port = v);
                Input(Connection, "识别后端", s.Provider, v => s.Provider = v);
                Switch(Parameters, "自动启动指定的本机程序", s.AutoStart, v => s.AutoStart = v);
                Input(Parameters, "运行程序", s.ExecutablePath, v => s.ExecutablePath = v);
                Input(Parameters, "服务脚本", s.ScriptPath, v => s.ScriptPath = v);
                Input(Parameters, "模型路径", s.ModelPath, v => s.ModelPath = v);
                Switch(Parameters, "分段识别", s.ProgressiveStreamingEnabled, v => s.ProgressiveStreamingEnabled = v);
                Input(Extra, "启动参数", s.Arguments, v => s.Arguments = v, true);
                Input(Extra, "设备", s.Device, v => s.Device = v);
                Input(Extra, "数据类型", s.DType, v => s.DType = v);
                Input(Extra, "服务语言", s.Language, v => s.Language = v);
                Input(Extra, "识别路径", s.TranscribePath, v => s.TranscribePath = v);
                Input(Extra, "健康检查路径", s.HealthPath, v => s.HealthPath = v);
                Files(s.RequiredFiles, v => s.RequiredFiles = v);
                Number(Extra, "请求时限（秒）", s.RequestTimeoutSeconds, v => s.RequestTimeoutSeconds = v);
                break;
            case "whisper-server":
                var w = p.WhisperServer;
                Input(Connection, "主机", w.Host, v => w.Host = v);
                Number(Connection, "端口", w.Port, v => w.Port = v);
                Switch(Parameters, "自动启动指定的本机程序", w.AutoStart, v => w.AutoStart = v);
                Input(Parameters, "运行程序", w.ExecutablePath, v => w.ExecutablePath = v);
                Input(Parameters, "模型路径", w.ModelPath, v => w.ModelPath = v);
                Input(Extra, "启动参数", w.Arguments, v => w.Arguments = v, true);
                Input(Extra, "识别路径", w.InferencePath, v => w.InferencePath = v);
                Input(Extra, "识别提示词", w.InitialPrompt, v => w.InitialPrompt = v, true);
                Files(w.RequiredFiles, v => w.RequiredFiles = v);
                Number(Extra, "请求时限（秒）", w.RequestTimeoutSeconds, v => w.RequestTimeoutSeconds = v);
                break;
            case "offline-command":
                var c = p.OfflineCommand;
                Input(Connection, "运行程序", c.ExecutablePath, v => c.ExecutablePath = v);
                Input(Parameters, "命令参数", c.Arguments, v => c.Arguments = v, true);
                Input(Parameters, "输出文件", c.OutputTextFile, v => c.OutputTextFile = v);
                Files(c.RequiredFiles, v => c.RequiredFiles = v);
                Number(Extra, "请求时限（秒）", c.TimeoutSeconds, v => c.TimeoutSeconds = v);
                break;
        }
        if (p.Provider != "deepseek-asr")
            Input(Parameters, "识别语言", p.Language, v => p.Language = v);
    }

    private void BuildPolishFields()
    {
        var p = Polish;
        Input(Connection, "API 基础地址", p.BaseUrl, v => p.BaseUrl = v);
        Input(Connection, "模型 ID", p.Model, v => p.Model = v);
        Choice(Connection, "接口格式", p.ApiFormat, ["chat-completions", "responses"], v => p.ApiFormat = v);
        Switch(Parameters, "启用此模型", p.Enabled, v => p.Enabled = v);
        Switch(Parameters, "流式显示生成结果", p.Stream, v => p.Stream = v);
        Switch(Parameters, "允许发送近期转写历史", p.IncludeRecentContext, v => p.IncludeRecentContext = v);
        Switch(Parameters, "润色偏离原意时保留原文", p.DriftGuardEnabled, v => p.DriftGuardEnabled = v);
        Input(Parameters, "润色提示词 · 省流和解释使用各自的提示词", p.SystemPrompt, v => p.SystemPrompt = v, true);
        Switch(Extra, "此服务需要 API 密钥", p.RequireApiKey, v => p.RequireApiKey = v);
        var think = new[] { "default", "enabled", "disabled" };
        if (p.Provider == "deepseek" || p.Model.StartsWith("deepseek-", StringComparison.OrdinalIgnoreCase))
            Choice(Extra, "思考模式", p.ThinkingType == "" ? "default" : p.ThinkingType, think,
                v => p.ThinkingType = v == "default" ? "" : v);
        Choice(Extra, "推理强度", p.ReasoningEffort == "" ? "default" : p.ReasoningEffort,
            ["default", "minimal", "low", "medium", "high", "xhigh", "max"],
            v => p.ReasoningEffort = v == "default" ? "" : v);
        Number(Extra, "输出 Token 上限 · 0 为不指定", p.MaxCompletionTokens, v => p.MaxCompletionTokens = v);
        Input(Extra, "温度", p.Temperature.ToString(CultureInfo.CurrentCulture), v =>
        {
            if (!double.TryParse(v, NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out var value))
                throw new InvalidDataException("请填写有效的温度。");
            p.Temperature = value;
        });
        Number(Extra, "请求时限（秒）", p.TimeoutSeconds, v => p.TimeoutSeconds = v);
        Switch(Extra, "发送提示缓存标识", p.SendPromptCacheKey, v => p.SendPromptCacheKey = v);
        Input(Extra, "提示缓存标识", p.PromptCacheKey, v => p.PromptCacheKey = v);
    }
}
