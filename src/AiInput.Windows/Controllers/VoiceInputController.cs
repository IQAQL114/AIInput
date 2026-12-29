using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;
using AiInput.Windows.Context;
using AiInput.Windows.Models;
using AiInput.Windows.Hotword;
using AiInput.Windows.Polish;
using AiInput.Windows.Speech;
using AiInput.Windows.TextInjection;
using System.Net.Http;
using System.Diagnostics;
using System.Text;

namespace AiInput.Windows.Controllers;

public sealed class VoiceInputController
{
    private static readonly object ConnectionLogGate = new();
    private static DateOnly _lastLogMaintenance;
    private readonly Func<IAudioCapture> _audioCaptureFactory;
    private readonly Func<SpeechOptions> _speechOptionsFactory;
    private readonly Func<ITranscriptionEngine> _transcriptionEngineFactory;
    private readonly ITextPolisher _polisher;
    private readonly PunctuationRestoreClient _punctuationRestoreClient;
    private readonly ITextInjector _injector;
    private readonly IContextCache _contextCache;
    public HotwordStore Hotwords { get; }
    public HotwordAgentRunner? Learner { get; }
    public InputMode? RecordingMode => _recordingMode;
    public bool IsBusy => _gate.CurrentCount == 0;
    private readonly AppOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private InputMode? _recordingMode;
    private IProgressiveTranscriptionSession? _progressiveSession;
    private bool _progressivePreviewOnly;
    private IPcmAudioChunkSource? _progressiveAudioSource;
    private EventHandler<PcmAudioChunkEventArgs>? _progressiveAudioHandler;
    private EventHandler<ProgressiveTranscriptionUpdate>? _progressiveUpdateHandler;
    private Exception? _progressiveInputError;

    public VoiceInputController(
        Func<IAudioCapture> audioCaptureFactory,
        Func<SpeechOptions> speechOptionsFactory,
        Func<ITranscriptionEngine> transcriptionEngineFactory,
        ITextPolisher polisher,
        PunctuationRestoreClient punctuationRestoreClient,
        ITextInjector injector,
        IContextCache contextCache,
        AppOptions options,
        HotwordStore? hotwords = null,
        HotwordAgentRunner? learner = null)
    {
        _audioCaptureFactory = audioCaptureFactory;
        _speechOptionsFactory = speechOptionsFactory;
        _transcriptionEngineFactory = transcriptionEngineFactory;
        _polisher = polisher;
        _punctuationRestoreClient = punctuationRestoreClient;
        _injector = injector;
        _contextCache = contextCache;
        _options = options;
        Hotwords = hotwords ?? new HotwordStore();
        Learner = learner;
        _polisher.ProgressChanged += (_, e) => ReportTranscriptPreview(e.Text);
    }

    public event EventHandler<string>? StatusChanged;
    public event EventHandler<string>? TranscriptPreviewChanged;
    public event EventHandler<string>? ExplanationReady;

    public async Task RunOnceAsync(InputMode mode, nint targetWindow = 0, CancellationToken cancellationToken = default)
    {
        var audioCapture = _audioCaptureFactory();
        if (audioCapture is IToggleAudioCapture toggleCapture)
        {
            await RunToggleAsync(toggleCapture, mode, targetWindow, cancellationToken);
            return;
        }

        if (!await _gate.WaitAsync(0, cancellationToken))
        {
            Report("正在处理上一条请求");
            return;
        }

        try
        {
            Hotwords.Load();
            if (Hotwords.LoadError is not null) Report("热词加载失败：" + Hotwords.LoadError);
            Report($"获取音频：{audioCapture.Name}");
            var audio = await audioCapture.CaptureOnceAsync(cancellationToken);
            await ProcessAudioAsync(audio, mode, targetWindow, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Report("已取消");
        }
        catch (Exception ex)
        {
            Report($"失败：{ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RunToggleAsync(IToggleAudioCapture audioCapture, InputMode mode, nint targetWindow, CancellationToken cancellationToken)
    {
        if (!audioCapture.IsRecording)
        {
            if (!await _gate.WaitAsync(0, cancellationToken))
            {
                Report("正在处理上一条请求");
                return;
            }

            try
            {
                await CancelProgressiveTranscriptionAsync();
                Hotwords.Load();
                if (Hotwords.LoadError is not null)
                    Report("热词加载失败：" + Hotwords.LoadError);
                Report("正在连接语音识别");
                var progressiveStarted = await TryStartProgressiveTranscriptionAsync(audioCapture, cancellationToken);
                await audioCapture.StartAsync(cancellationToken);
                _recordingMode = mode;
                Report($"正在录音 · {GetModeLabel(mode)}");
                ReportTranscriptPreview(progressiveStarted
                    ? "正在听，等待第一句…"
                    : "本次使用整段识别，结束后显示文字。");
            }
            catch (OperationCanceledException)
            {
                await CancelProgressiveTranscriptionAsync();
                _recordingMode = null;
                Report("已取消");
                throw;
            }
            catch (Exception ex)
            {
                await CancelProgressiveTranscriptionAsync();
                _recordingMode = null;
                Report($"失败：{ex.Message}");
            }
            finally
            {
                _gate.Release();
            }

            return;
        }

        if (!await _gate.WaitAsync(0, cancellationToken))
        {
            Report("正在处理上一条请求");
            return;
        }

        AudioCaptureResult? recorded = null;
        try
        {
            var activeMode = mode;
            // Hotkey service captures the foreground HWND at stop, before any asynchronous work.
            Report("正在结束录音并保存音频");
            var audio = recorded = await audioCapture.StopAsync(cancellationToken);
            _recordingMode = null;
            var progressiveSession = DetachProgressiveTranscription();
            var progressiveInputError = _progressiveInputError;
            _progressiveInputError = null;
            if (progressiveInputError is not null)
            {
                RecordSpeechConnectionDiagnostic($"实时音频管道异常：{ProgressiveConnectionRetry.Describe(progressiveInputError)}");
                if (progressiveSession is not null)
                {
                    try { await progressiveSession.DisposeAsync(); }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        RecordSpeechConnectionDiagnostic("实时管道释放失败：" + ex.Message);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                }

                // 流式管道中途断了（网络抖动、服务端踢连接）。
                // 录音文件已经落盘，退回整段识别，绝不能把这次录音直接丢掉。
                Report($"实时识别管道中断，改用整段识别：{progressiveInputError.Message}");
                await ProcessAudioAsync(audio, activeMode, targetWindow, cancellationToken);
                return;
            }

            if (progressiveSession is null)
            {
                await ProcessAudioAsync(audio, activeMode, targetWindow, cancellationToken);
            }
            else
            {
                ReportAudioDiagnostics(audio.FilePath);
                Report("正在等待实时识别的最后一句");

                string? transcript = null;
                string? streamingProblem = null;
                try
                {
                    transcript = await progressiveSession.CompleteAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    RecordSpeechConnectionDiagnostic($"实时识别收尾异常：{ProgressiveConnectionRetry.Describe(ex)}");
                    streamingProblem = ex.Message;
                }
                finally
                {
                    await progressiveSession.DisposeAsync();
                }

                // 实时模型为了低延迟会按停顿切段，断句常落在词中间，精度明显不如整段模型。
                // 所以默认「流式只负责实时字幕，最终文本由整段模型重新出」。
                var useBatchFinalPass = _progressivePreviewOnly;
                _progressivePreviewOnly = false;

                if (string.IsNullOrWhiteSpace(transcript) || useBatchFinalPass)
                {
                    // 流式一句都没拿到（连不上、key 不对、中途断线），或者要用整段模型定稿：
                    // 都拿同一个录音文件走整段识别，录音不白录，也不会只拿到半截文本。
                    if (string.IsNullOrWhiteSpace(transcript))
                    {
                        Report(streamingProblem is null
                            ? "实时识别没有返回内容，改用整段识别"
                            : $"实时识别未完成，改用整段识别：{streamingProblem}");
                    }
                    else
                    {
                        Report("正在用整段识别定稿");
                    }

                    try
                    {
                        transcript = await TranscribeAudioAsync(audio, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // 整段识别也挂了，就退回用实时字幕的结果，总比什么都没有强。
                        Report($"整段识别失败，改用实时识别结果：{ex.Message}");
                    }
                }

                if (string.IsNullOrWhiteSpace(transcript))
                {
                    Report("实时识别和整段识别都没拿到内容");
                    return;
                }

                await ProcessTranscriptAsync(transcript, audio.Duration, activeMode, targetWindow, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            await CancelProgressiveTranscriptionAsync();
            _recordingMode = null;
            Report("已取消");
        }
        catch (Exception ex)
        {
            await CancelProgressiveTranscriptionAsync();
            _recordingMode = null;
            Report($"失败：{ex.Message}");
        }
        finally
        {
            if (audioCapture is MicrophoneAudioCapture && recorded is not null && _options.Audio.RetainedRecordingCount == 0)
            {
                try { File.Delete(recorded.FilePath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Report("本次录音未能移除，请检查个人目录的文件权限。");
                }
            }
            _gate.Release();
        }
    }

    private async Task ProcessAudioAsync(AudioCaptureResult audio, InputMode mode, nint targetWindow, CancellationToken cancellationToken)
    {
        var transcript = await TranscribeAudioAsync(audio, cancellationToken);
        await ProcessTranscriptAsync(transcript, audio.Duration, mode, targetWindow, cancellationToken);
    }

    private async Task<string> TranscribeAudioAsync(AudioCaptureResult audio, CancellationToken cancellationToken)
    {
        var speechOptions = _speechOptionsFactory();
        var transcriptionEngine = _transcriptionEngineFactory();

        ReportAudioDiagnostics(audio.FilePath);
        // 这里永远是整段识别（流式走 TryStartProgressiveTranscriptionAsync 那条路），
        // 包括流式失败后的回退，所以不要报成「流式处理中」。
        Report($"语音识别处理中：{transcriptionEngine.Name}");

        return await transcriptionEngine.TranscribeAsync(audio, speechOptions.Language, cancellationToken);
    }

    private async Task ProcessTranscriptAsync(
        string transcript,
        TimeSpan audioDuration,
        InputMode mode,
        nint targetWindow,
        CancellationToken cancellationToken)
    {
        var rawTranscript = transcript.Trim();
        ReportTranscriptPreview(rawTranscript);

        if (string.IsNullOrWhiteSpace(rawTranscript))
        {
            Report("语音识别结果为空");
            return;
        }

        transcript = _options.SpeechOutput.ConvertChineseNumbersToArabic
            ? ChineseNumberNormalizer.Apply(rawTranscript)
            : rawTranscript;
        if (!string.Equals(transcript, rawTranscript, StringComparison.Ordinal))
        {
            Report("已将语音中的中文数字转换为阿拉伯数字");
            ReportTranscriptPreview(transcript);
        }

        // 润色前先修正专有名词，减少模型误改。
        // 润色后再应用一次，覆盖润色改写后的文本。
        transcript = PersonalTextNormalizer.Apply(transcript, _options.Injection);

        var normalizedInput = transcript;
        var output = transcript;
        string? polishedPair = null;
        var automaticPolish = ShouldAutoPolish(mode, transcript, audioDuration);
        if (!(mode == InputMode.Polished || mode == InputMode.SpeechGist || automaticPolish) &&
            _punctuationRestoreClient.IsEnabled)
        {
            try
            {
                Report("正在恢复标点");
                transcript = await _punctuationRestoreClient.RestoreAsync(transcript, cancellationToken);
                output = transcript;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Report($"标点恢复服务不可用，按原文输出：{ex.Message}");
            }
        }
        if (mode == InputMode.Polished || mode == InputMode.SpeechGist || automaticPolish)
        {
            var reason = _polisher.DisabledReason(mode == InputMode.SpeechGist ? PolishTaskKind.Gist : PolishTaskKind.Polish);
            if (reason.Length == 0)
            {
                var recentContext = await _contextCache.GetRecentAsync(cancellationToken);
                try
                {
                    if (mode == InputMode.SpeechGist)
                    {
                        Report("AI 正在省流提炼真实意图");
                        output = (await _polisher.TransformAsync(transcript, _options.SemanticActions.SpeechGistPrompt, PolishTaskKind.Gist, recentContext, cancellationToken)).Trim();
                    }
                    else
                    {
                        Report(automaticPolish ? "长语音已自动进入 AI 润色" : "AI 正在润色文本");
                        output = (await _polisher.PolishAsync(transcript, recentContext, cancellationToken)).Trim();
                        if (output != transcript) polishedPair = output;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    output = transcript;
                    Report("AI 润色超时，按原文输出");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    output = transcript;
                    Report($"AI 润色不可用，按原文输出：{ex.Message}");
                }
            }
            else
            {
                Report($"AI 润色未启用：{reason}");
            }
        }

        if (output != normalizedInput)
            output = PersonalTextNormalizer.Apply(output, _options.Injection);
        Report(_options.Injection.AutoPaste ? "正在输出文字" : "正在复制文字");
        var result = await _injector.InsertTextAsync(output, targetWindow, cancellationToken);
        try
        {
            await _contextCache.AppendAsync(mode, rawTranscript, output, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report($"历史记录写入失败：{ex.Message}");
        }
        RecordSpeechConnectionDiagnostic($"识别流程完成：mode={mode} inputCharacters={rawTranscript.Length} outputCharacters={output.Length}");
        try
        {
            if (Hotwords.LoadError is null)
            {
                Hotwords.ObserveTranscript(rawTranscript, _options.AsrHotwords.AutoLearn);
                if (_options.AsrHotwords.AutoLearn && polishedPair is not null)
                    Learner?.Observe(transcript, polishedPair);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report($"热词更新失败：{ex.Message}");
        }

        Report(result == InjectionResult.CopiedOnly
            ? (_options.Injection.AutoPaste && targetWindow != 0 ? "已复制 · 窗口已切换，按 Ctrl+V 粘贴" : "已复制 · 按 Ctrl+V 粘贴")
            : $"完成：已输入 {output.Length} 个字符");
    }

    public async Task RecordingInterruptedAsync(string reason)
    {
        await _gate.WaitAsync();
        try
        {
            if (_recordingMode is null || _audioCaptureFactory() is IToggleAudioCapture { IsRecording: true }) return;
            _recordingMode = null;
            await CancelProgressiveTranscriptionAsync();
            Report("失败：麦克风录音中断 · " + reason);
        }
        finally { _gate.Release(); }
    }

    private bool ShouldAutoPolish(InputMode mode, string transcript, TimeSpan audioDuration)
    {
        if (mode != InputMode.Raw || !_options.AutoPolish.Enabled)
        {
            return false;
        }

        var minimumSeconds = Math.Max(0, _options.AutoPolish.MinimumDurationSeconds);
        var minimumCharacters = Math.Max(0, _options.AutoPolish.MinimumCharacters);
        var characterCount = transcript.Count(character => !char.IsWhiteSpace(character));
        return (minimumSeconds > 0 && audioDuration.TotalSeconds >= minimumSeconds) ||
               (minimumCharacters > 0 && characterCount >= minimumCharacters);
    }

    private async Task<bool> TryStartProgressiveTranscriptionAsync(
        IToggleAudioCapture audioCapture,
        CancellationToken cancellationToken)
    {
        if (audioCapture is not IPcmAudioChunkSource audioSource)
        {
            return false;
        }

        var engine = _transcriptionEngineFactory();
        if (engine is not IProgressiveTranscriptionEngine progressiveEngine ||
            !progressiveEngine.SupportsProgressiveTranscription)
        {
            return false;
        }

        var speechOptions = _speechOptionsFactory();
        var attempts = Math.Max(1, progressiveEngine.ProgressiveConnectAttempts);
        var attemptTimeout = progressiveEngine.ProgressiveConnectTimeout;
        IProgressiveTranscriptionSession? session = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            var connectionClock = Stopwatch.StartNew();
            try
            {
                ReportConnection($"实时识别连接开始：{engine.Name}，第 {attempt}/{attempts} 次，总时限 {attemptTimeout.TotalSeconds:F0} 秒");
                // 单次连接整体限时：DNS、建链和服务端就绪都算在内。
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (attemptTimeout > TimeSpan.Zero && attemptTimeout != Timeout.InfiniteTimeSpan)
                {
                    attemptCts.CancelAfter(attemptTimeout);
                }

                session = await progressiveEngine.StartProgressiveTranscriptionAsync(
                    audioSource.PcmFormat,
                    speechOptions.Language,
                    attemptCts.Token);
                ReportConnection($"实时识别连接成功：第 {attempt}/{attempts} 次，耗时 {connectionClock.ElapsedMilliseconds} 毫秒");
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var failure = ex is OperationCanceledException
                    ? new TimeoutException($"实时识别连接超时（{attemptTimeout.TotalSeconds:F0} 秒，包含网络建链和服务端就绪）", ex)
                    : ex;
                var reason = ProgressiveConnectionRetry.Describe(failure);
                if (attempt >= attempts || !ProgressiveConnectionRetry.IsTransient(failure))
                {
                    ReportConnection($"实时识别连接失败（已尝试 {attempt} 次，耗时 {connectionClock.ElapsedMilliseconds} 毫秒），改用整段识别：{reason}");
                    return false;
                }

                var delay = ProgressiveConnectionRetry.DelayAfterAttempt(attempt);
                ReportConnection($"实时识别连接失败（第 {attempt}/{attempts} 次，耗时 {connectionClock.ElapsedMilliseconds} 毫秒），{delay.TotalSeconds:F1} 秒后重连：{reason}");
                await Task.Delay(delay, cancellationToken);
            }
        }

        if (session is null)
        {
            return false;
        }

        var connectedSession = session;
        EventHandler<PcmAudioChunkEventArgs> audioHandler = (_, e) =>
        {
            if (Volatile.Read(ref _progressiveInputError) is not null) return;
            try
            {
                connectedSession.AddPcm(e.Data);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _progressiveInputError, ex, null);
            }
        };
        EventHandler<ProgressiveTranscriptionUpdate> updateHandler = (_, update) =>
        {
            if (ReferenceEquals(_progressiveSession, connectedSession)) ReportTranscriptPreview(update.Text);
        };

        connectedSession.TranscriptUpdated += updateHandler;
        audioSource.PcmChunkAvailable += audioHandler;
        _progressivePreviewOnly = progressiveEngine.UseStreamingForPreviewOnly;
        _progressiveSession = connectedSession;
        _progressiveAudioSource = audioSource;
        _progressiveAudioHandler = audioHandler;
        _progressiveUpdateHandler = updateHandler;
        _progressiveInputError = null;
        return true;
    }

    private IProgressiveTranscriptionSession? DetachProgressiveTranscription()
    {
        var session = _progressiveSession;
        if (_progressiveAudioSource is not null && _progressiveAudioHandler is not null)
        {
            _progressiveAudioSource.PcmChunkAvailable -= _progressiveAudioHandler;
        }

        if (session is not null && _progressiveUpdateHandler is not null)
        {
            session.TranscriptUpdated -= _progressiveUpdateHandler;
        }

        _progressiveSession = null;
        _progressiveAudioSource = null;
        _progressiveAudioHandler = null;
        _progressiveUpdateHandler = null;
        return session;
    }

    private async Task CancelProgressiveTranscriptionAsync()
    {
        var session = DetachProgressiveTranscription();
        _progressiveInputError = null;
        _progressivePreviewOnly = false;
        if (session is not null)
        {
            try { await session.DisposeAsync(); }
            catch (Exception ex)
            {
                RecordSpeechConnectionDiagnostic("实时会话清理失败：" + ex.Message);
            }
        }
    }

    public async Task ExplainClipboardAsync(CancellationToken cancellationToken = default)
    {
        if (_recordingMode is not null)
        {
            Report("正在录音，请先按语音快捷键结束录音");
            return;
        }

        if (!await _gate.WaitAsync(0, cancellationToken))
        {
            Report("正在处理上一条请求");
            return;
        }

        try
        {
            var clipboardText = TextClipboardReader.GetText();
            if (string.IsNullOrWhiteSpace(clipboardText))
            {
                Report("剪贴板里没有文本");
                return;
            }

            clipboardText = Clip(clipboardText, _options.SemanticActions.MaxClipboardCharacters);
            var reason = _polisher.DisabledReason(PolishTaskKind.Gist);
            if (reason.Length != 0)
            {
                Report($"AI 润色未启用：{reason}");
                return;
            }

            Report("AI 正在解释剪贴板内容");
            var explanation = await _polisher.TransformAsync(
                clipboardText,
                _options.SemanticActions.ClipboardExplainPrompt,
                PolishTaskKind.Gist,
                Array.Empty<ContextCacheEntry>(),
                cancellationToken);
            ExplanationReady?.Invoke(this, explanation.Trim());
            Report("剪贴板解释已生成");
        }
        catch (OperationCanceledException)
        {
            Report("已取消");
        }
        catch (Exception ex)
        {
            Report($"失败：{ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void ReportSpeechConnectionStatus(string message) => ReportConnection(message);
    public void RecordSpeechConnectionDiagnostic(string message) => WriteConnectionLog(message);

    private void ReportConnection(string message)
    {
        StatusChanged?.Invoke(this, message);
        WriteConnectionLog(message);
    }

    private void WriteConnectionLog(string message)
    {
        try
        {
            lock (ConnectionLogGate)
            {
                var logDirectory = Path.Combine(AppLocalPaths.PrivateDirectory, "logs");
                Directory.CreateDirectory(logDirectory);
                var now = DateTime.Now;
                if (_lastLogMaintenance != DateOnly.FromDateTime(now))
                {
                    _lastLogMaintenance = DateOnly.FromDateTime(now);
                    foreach (var path in Directory.EnumerateFiles(logDirectory, "asr-connections-????????.log"))
                    {
                        var name = Path.GetFileNameWithoutExtension(path);
                        if (DateTime.TryParseExact(name, "'asr-connections-'yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None, out var date) && date < now.Date.AddDays(-59) &&
                            (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                            File.Delete(path);
                    }
                }
                // Only connection metadata and errors: no recordings, transcripts or authorization headers.
                File.AppendAllText(Path.Combine(logDirectory, $"asr-connections-{now:yyyyMMdd}.log"),
                    $"[{now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusChanged?.Invoke(this, $"连接诊断日志写入失败：{ex.Message}");
        }
    }

    private void Report(string message)
    {
        if (message.StartsWith("失败：", StringComparison.Ordinal) ||
            message.StartsWith("实时识别管道中断", StringComparison.Ordinal) ||
            message.StartsWith("实时识别未完成", StringComparison.Ordinal) ||
            message.StartsWith("实时识别没有返回内容", StringComparison.Ordinal) ||
            message.StartsWith("实时识别和整段识别都没拿到内容", StringComparison.Ordinal) ||
            message.StartsWith("整段识别失败", StringComparison.Ordinal) ||
            message.StartsWith("语音识别处理中：", StringComparison.Ordinal) ||
            message.StartsWith("AI 润色超时", StringComparison.Ordinal) ||
            message.StartsWith("AI 润色不可用", StringComparison.Ordinal) ||
            message is "正在结束录音并保存音频" or "正在等待实时识别的最后一句" or "正在用整段识别定稿")
        {
            WriteConnectionLog(message);
        }
        StatusChanged?.Invoke(this, message);
    }

    private void ReportTranscriptPreview(string text)
    {
        TranscriptPreviewChanged?.Invoke(this, text);
    }

    private void ReportAudioDiagnostics(string audioPath)
    {
        try
        {
            var diagnostics = WavAudioDiagnosticsReader.Read(audioPath);
            Report(diagnostics.ToStatusText());
            if (diagnostics.DurationSeconds < 0.7)
            {
                Report("录音很短，识别容易乱猜。请确认第二次快捷键不是误触。 ");
            }
            else if (diagnostics.RmsPercent < 0.5)
            {
                Report("录音音量很低，可能麦克风太远、选错设备或系统输入音量太低。 ");
            }
            else if (diagnostics.PeakPercent > 98 || diagnostics.RmsPercent > 18)
            {
                Report("录音音量过高，可能削波爆音或麦克风增强过重，建议降低输入音量/关闭增强。 ");
            }
        }
        catch
        {
            // Diagnostics are best-effort and should not block transcription.
        }
    }

    private static string Clip(string value, int maxCharacters)
    {
        value = value.Trim();
        return maxCharacters > 0 && value.Length > maxCharacters ? value[..maxCharacters] : value;
    }

    private static string GetModeLabel(InputMode mode)
    {
        return mode switch
        {
            InputMode.Polished => "润色输入",
            InputMode.Raw => "原文输入",
            InputMode.SpeechGist => "省流表达",
            _ => mode.ToString()
        };
    }
}
