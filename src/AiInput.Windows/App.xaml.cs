using System.Net.Http;
using System.Windows;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;
using AiInput.Windows.Context;
using AiInput.Windows.Controllers;
using AiInput.Windows.Hotkeys;
using AiInput.Windows.Hotword;
using AiInput.Windows.Polish;
using AiInput.Windows.Speech;
using AiInput.Windows.TextInjection;

namespace AiInput.Windows;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private HttpClient? _httpClient;
    private HotwordAgentRunner? _learner;
    private GlobalHotkeyService? _hotkeyService;
    private WhisperServerManager? _whisperServerManager;
    private LocalAsrServerManager? _localAsrServerManager;

    protected override void OnStartup(StartupEventArgs e)
    {
        ConfigureLocalEnvironment();

        _instanceMutex = new Mutex(true, "Local\\AiInput.Windows.SingleInstance", out var isFirstInstance);
        if (!isFirstInstance)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown();
            return;
        }

        base.OnStartup(e);

        AppOptions options;
        try { options = AppOptions.Load(); }
        catch (Exception ex)
        {
            MessageBox.Show("无法读取个人设置。请检查 private/settings.json。\n" +
                SettingsFile.ErrorText(ex), "语音输入", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        var runtimeSettings = new RuntimeSettings(options);
        var directConnection = new DirectConnectionWithDnsCache(Path.Combine(AppLocalPaths.CacheDirectory, "asr-dns-cache.json"));
        _httpClient = new HttpClient(directConnection.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        _hotkeyService = new GlobalHotkeyService();
        _whisperServerManager = new WhisperServerManager();
        _localAsrServerManager = new LocalAsrServerManager(_httpClient);

        var contextCache = new JsonlContextCache(options.ContextCache);
        var audioCapture = AudioCaptureFactory.Create(options.Audio);
        var audioCaptureFactory = new Func<IAudioCapture>(() => audioCapture);
        var speechOptionsFactory = new Func<SpeechOptions>(runtimeSettings.GetSpeechOptions);

        // 热词走独立 JSON 文件（hotwords.json），不再塞 appsettings.json。
        // 只有阿里云 Qwen-Audio-3.x-ASR-Flash 系列会读；其他 provider 拿到也不看。
        var hotwordStore = new HotwordStore();
        var transcriptionFactory = new Func<ITranscriptionEngine>(() => TranscriptionEngineFactory.Create(runtimeSettings.GetSpeechOptions(), hotwordStore, _httpClient, _whisperServerManager, _localAsrServerManager));

        var polisher = TextPolisherFactory.Create(runtimeSettings, options.ContextCache, _httpClient);
        // Learning uses only explicitly polished pairs. Its streamed response must not appear as live captions.
        _learner = new HotwordAgentRunner(new HotwordAgent(hotwordStore,
            TextPolisherFactory.Create(runtimeSettings, options.ContextCache, _httpClient)));
        var punctuationRestoreClient = new PunctuationRestoreClient(options.PunctuationRestore, _httpClient);
        var injector = new ClipboardTextInjector(options.Injection);
        var controller = new VoiceInputController(audioCaptureFactory, speechOptionsFactory, transcriptionFactory, polisher, punctuationRestoreClient, injector, contextCache, options, hotwordStore, _learner);
        if (audioCapture is MicrophoneAudioCapture microphone)
            microphone.RecordingInterrupted += (_, reason) => Dispatcher.InvokeAsync(() => controller.RecordingInterruptedAsync(reason));
        directConnection.StatusChanged += (_, message) => controller.ReportSpeechConnectionStatus(message);
        directConnection.DiagnosticReported += (_, message) => controller.RecordSpeechConnectionDiagnostic(message);

        var window = new MainWindow(options, runtimeSettings, _hotkeyService, _whisperServerManager, _localAsrServerManager, controller);
        MainWindow = window;
        if (e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase))
            window.WindowState = WindowState.Minimized;
        window.Show();
        controller.ReportSpeechConnectionStatus("直连网络已就绪；启用 DNS 缓存、最多双 IP 建连和逐 IP 诊断日志。");

        _ = Task.Run(async () =>
        {
            try
            {
                await AsrProfileSwitcher.ApplyAsync(runtimeSettings.GetSpeechOptions(), _whisperServerManager, _localAsrServerManager, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _whisperServerManager.ReportStatus($"本地 ASR 常驻服务启动失败：{ex.Message}");
            }
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _hotkeyService?.Dispose();
        _whisperServerManager?.Dispose();
        _localAsrServerManager?.Dispose();
        _learner?.Dispose();
        _httpClient?.Dispose();
        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static void ConfigureLocalEnvironment()
    {
        var home = Environment.GetEnvironmentVariable("AI_INPUT_HOME");
        if (string.IsNullOrWhiteSpace(home))
        {
            home = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Environment.SetEnvironmentVariable("AI_INPUT_HOME", home);
        }

        var cacheRoot = Path.Combine(home, "cache");
        var tempRoot = AppLocalPaths.TempDirectory;
        var modelCacheRoot = Path.Combine(cacheRoot, "model-cache");
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(modelCacheRoot);

        SetEnvironmentVariableIfMissing("TEMP", tempRoot);
        SetEnvironmentVariableIfMissing("TMP", tempRoot);
        SetEnvironmentVariableIfMissing("XDG_CACHE_HOME", modelCacheRoot);
        SetEnvironmentVariableIfMissing("HF_HOME", Path.Combine(modelCacheRoot, "huggingface"));
        SetEnvironmentVariableIfMissing("HF_HUB_CACHE", Path.Combine(modelCacheRoot, "huggingface", "hub"));
        SetEnvironmentVariableIfMissing("HUGGINGFACE_HUB_CACHE", Path.Combine(modelCacheRoot, "huggingface", "hub"));
        SetEnvironmentVariableIfMissing("TRANSFORMERS_CACHE", Path.Combine(modelCacheRoot, "huggingface", "transformers"));
        SetEnvironmentVariableIfMissing("MODELSCOPE_CACHE", Path.Combine(modelCacheRoot, "modelscope"));
        SetEnvironmentVariableIfMissing("TORCH_HOME", Path.Combine(modelCacheRoot, "torch"));
        SetEnvironmentVariableIfMissing("FUNASR_HOME", Path.Combine(modelCacheRoot, "funasr"));
        SetEnvironmentVariableIfMissing("PIP_CACHE_DIR", Path.Combine(modelCacheRoot, "pip"));
        SetEnvironmentVariableIfMissing("PYTHONPYCACHEPREFIX", Path.Combine(cacheRoot, "pycache"));
    }

    private static void SetEnvironmentVariableIfMissing(string name, string value)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }
}
