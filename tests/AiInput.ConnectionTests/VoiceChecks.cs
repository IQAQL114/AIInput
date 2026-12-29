using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;
using AiInput.Windows.Context;
using AiInput.Windows.Controllers;
using AiInput.Windows.Hotword;
using AiInput.Windows.Models;
using AiInput.Windows.Polish;
using AiInput.Windows.Speech;
using AiInput.Windows.TextInjection;
using System.Net.Http;

internal static class VoiceChecks
{
    public static async Task RunAsync(Action<bool, string> check, string home, HttpClient http)
    {
        var terms = new InjectionOptions
        {
            WordReplacements = new() { ["拟音"] = "示例", ["拟音词"] = "拟音词", ["稿费"] = "$1" },
            ContextRules = new() { new ContextRule { Pattern = @"(版本)升及", Replacement = "$1升级" } }
        };
        string Normalize(string text) => PersonalTextNormalizer.Apply(text, terms);
        check(Normalize("拟音，拟音词，稿费") == "示例，拟音词，$1", "literal replacements and protected phrases");
        check(Normalize("版本升及。升及。") == "版本升级。升及。", "a contextual rule affects only the matched phrase");

        nint foreground = 22;
        var clipboard = "";
        var sent = 0;
        var pasteOptions = new InjectionOptions { PasteDelayMilliseconds = 0 };
        var paste = new ClipboardTextInjector(pasteOptions, () => foreground, text => { clipboard = text; return true; }, () => sent++);
        var outcome = await paste.InsertTextAsync("first", 22, default);
        check(outcome == InjectionResult.PasteSent && sent == 1 && clipboard == "first", "unchanged external window receives one paste");
        foreground = 33;
        outcome = await paste.InsertTextAsync("second", 22, default);
        check(outcome == InjectionResult.CopiedOnly && sent == 1 && clipboard == "second", "focus changed after stop leaves only a clipboard copy");
        foreground = 0;
        await paste.InsertTextAsync("panel", 0, default);
        check(sent == 1 && clipboard == "panel", "own panel never receives simulated keystrokes");
        pasteOptions.AutoPaste = false;
        foreground = 33;
        await paste.InsertTextAsync("disabled", 33, default);
        check(sent == 1 && clipboard == "disabled", "copy-only preference skips paste even with stable focus");

        var path = Path.Combine(home, "voice-hotwords.json");
        File.WriteAllText(path, """{"version":1,"context":"","words":[{"term":"蓝天云","weight":12,"aliases":["蓝田云"]}]}""");
        var store = new HotwordStore(path);
        check(store.BuildVocabulary()["蓝天云"] == 12 && !store.BuildStreamingContext().Contains("蓝田云"),
            "camelCase manual terms loaded and misrecognitions excluded from ASR hints");
        var settings = new AppOptions();
        var audio = new Toggle();
        var polish = new FakePolish();
        var injector = new Output();
        var engine = new Batch();
        var controller = new VoiceInputController(() => audio, () => new SpeechOptions(), () => engine,
            polish, new PunctuationRestoreClient(new(), http), injector, new NoOpContextCache(), settings, store);
        settings.Injection.WordReplacements.Add("蓝田云", "蓝天云");
        settings.Injection.WordReplacements.Add("普通词语", "普通词语示例");
        var messages = new List<string>();
        controller.StatusChanged += (_, message) => messages.Add(message);
        async Task Dictate(InputMode mode, nint end)
        {
            await controller.RunOnceAsync(mode, 11);
            await controller.RunOnceAsync(mode, end);
        }
        await Dictate(InputMode.Raw, 22);
        check(injector.Target == 22 && injector.Count == 1 && polish.Calls == 0,
            "a long raw dictation follows the stop HWND and defaults to zero extra polish requests");
        check(injector.Text.StartsWith("蓝天云。晴天。普通词语示例。") && !injector.Text.Contains("蓝田云"),
            "raw dictation applies each correction only once and leaves unrelated phrases intact");
        check(messages.Any(m => m.StartsWith("完成：")) && !messages.Any(m => m.Contains("晴天")),
            "completion status and diagnostic UI omit transcript contents");
        settings.Injection.WordReplacements.Remove("普通词语");
        await Dictate(InputMode.Polished, 0);
        check(injector.Target == 0 && injector.Count == 2 && polish.Calls == 1, "no external target stays zero, manual polish remains available");
        settings.AutoPolish.Enabled = true;
        settings.AutoPolish.MinimumCharacters = 0;
        await Dictate(InputMode.Raw, 33);
        check(polish.Calls == 2, "duration threshold can be enabled independently");
        settings.AutoPolish.MinimumDurationSeconds = 0;
        settings.AutoPolish.MinimumCharacters = 60;
        await Dictate(InputMode.Raw, 33);
        check(polish.Calls == 3, "length threshold can be enabled independently");
        var faults = new FaultEngine();
        var interrupted = new VoiceInputController(() => audio, () => new SpeechOptions(), () => faults, polish,
            new PunctuationRestoreClient(new(), http), injector, new NoOpContextCache(), settings, store);
        var reports = new List<string>();
        interrupted.StatusChanged += (_, message) => reports.Add(message);
        await interrupted.RunOnceAsync(InputMode.Raw, 11);
        audio.Interrupt();
        await interrupted.RecordingInterruptedAsync("unplug");
        check(interrupted.RecordingMode is null && reports.Last().Contains("unplug"), "microphone interruption reported even if session cleanup fails");
        await interrupted.RunOnceAsync(InputMode.Raw, 11);
        var before = injector.Count;
        audio.Emit();
        await interrupted.RunOnceAsync(InputMode.Raw, 22);
        check(injector.Count == before + 1 && injector.Target == 22 && faults.BatchCalls == 1,
            "backlog and concurrent disposal fault still produce one batch result on the next run");
        var json = File.ReadAllText(path).Replace("蓝天云", "新热词");
        File.WriteAllText(path, json);
        await Dictate(InputMode.Raw, 33);
        check(store.BuildVocabulary().ContainsKey("新热词"), "next recording reloads the actual shared vocabulary");
        File.WriteAllText(path, "{");
        store.Load();
        check(store.LoadError != null && File.ReadAllText(path) == "{", "partial editor write is reported without rewriting the dictionary");
        check(store.BuildVocabulary().Count == 0 && store.BuildStreamingContext() == "",
            "a broken dictionary never supplies stale terms to ASR");
        File.WriteAllText(path, json);
        store.Load();
        check(store.LoadError == null && store.BuildVocabulary().Count == 1, "repairing the dictionary restores terms");
        using var learner = new HotwordAgentRunner(new HotwordAgent(store, polish) { EntriesPerRun = 2, MinEntriesForTimeRun = 2 });
        learner.Observe("卡片", "专有词");
        learner.Observe("卡片", "专有词");
        check(store.All.Any(w => w.Term == "专有词" && !w.IsActive) && !store.All.Any(w => w.Term == "凭空新增"),
            "only observed corrections become pending, never unobserved suggestions");
        store.ObserveTranscript("专有词");
        store.ObserveTranscript("专有词");
        store.ObserveTranscript("无关");
        store.ObserveTranscript("专有词");
        store.ObserveTranscript("专有词");
        check(!store.BuildVocabulary().ContainsKey("专有词"), "nonconsecutive matches do not promote a candidate");
        store.ObserveTranscript("专有词");
        check(new HotwordStore(path).BuildVocabulary().ContainsKey("专有词"), "three consecutive observations promote and persist");
        var local = new ProgressiveLocalAsrSession(new(16000, 16, 1), new(), (_, _, _) => Task.FromResult(""), default);
        local.AddPcm(new byte[3200]);
        var failed = false;
        try { await local.CompleteAsync(default); } catch (InvalidOperationException) { failed = true; }
        await local.DisposeAsync();
        check(failed, "local empty final segment is reported once and cleanup succeeds");
        await using var full = new ProgressiveLocalAsrSession(new(16000, 16, 1), new(), (_, _, _) => Task.FromResult("ok"), default);
        var overflow = false;
        try { full.AddPcm(new byte[320002]); } catch (InvalidOperationException) { overflow = true; }
        check(overflow, "backlog over ten seconds fails explicitly");

        foreach (var vad in new[] { false, true })
        {
            await using var server = new LoopbackServer(async (client, _, token) =>
            {
                using var socket = await LoopbackServer.UpgradeAsync(client, token);
                await LoopbackServer.ReceiveTextAsync(socket, token);
                await LoopbackServer.SendAsync(socket, """{"type":"session.updated"}""", token);
                while (await LoopbackServer.ReceiveTextAsync(socket, token) is { } text)
                {
                    if (vad && text.Contains("input_audio_buffer.append"))
                        await LoopbackServer.SendAsync(socket, """{"type":"conversation.item.input_audio_transcription.completed","transcript":"前句。"}""", token);
                    if (!text.Contains("input_audio_buffer.commit")) continue;
                    await Task.Delay(650, token);
                    await LoopbackServer.SendAsync(socket, """{"type":"conversation.item.input_audio_transcription.completed","transcript":"尾句。"}""", token);
                }
            });
            var cloud = new BailianAsrTranscriptionEngine(new()
            {
                ApiKey = SecretResolver.Protect("test"), StreamingEnabled = true, RealtimeServerVadEnabled = vad,
                RealtimeProtocol = "qwen-realtime", RealtimeEndpoint = server.Endpoint,
                RealtimeFinishTimeoutSeconds = 3
            }, store, http);
            using var deadline = new CancellationTokenSource(7000);
            await using var session = await cloud.StartProgressiveTranscriptionAsync(new(16000,16,1), "zh", deadline.Token);
            session.AddPcm(new byte[3200]);
            await Task.Delay(150);
            var final = await session.CompleteAsync(deadline.Token);
            check(final == (vad ? "前句。尾句。" : "尾句。"), $"Qwen delayed final retained with VAD={vad}");
        }
    }

    private sealed class Toggle : IToggleAudioCapture, IPcmAudioChunkSource
    {
        public PcmAudioFormat PcmFormat => new(16000,16,1);
        public event EventHandler<PcmAudioChunkEventArgs>? PcmChunkAvailable;
        public void Emit() => PcmChunkAvailable?.Invoke(this, new(new byte[3200]));
        public void Interrupt() => IsRecording = false;
        public string Name => "test";
        public bool IsRecording { get; private set; }
        public Task StartAsync(CancellationToken token) { IsRecording = true; return Task.CompletedTask; }
        public Task<AudioCaptureResult> StopAsync(CancellationToken token)
        {
            IsRecording = false;
            return Task.FromResult(new AudioCaptureResult("no-device.wav", TimeSpan.FromSeconds(70)));
        }
        public Task<AudioCaptureResult> CaptureOnceAsync(CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class FaultEngine : ITranscriptionEngine, IProgressiveTranscriptionEngine, IProgressiveTranscriptionSession
    {
        public string Name => "fault";
        public bool SupportsProgressiveTranscription => true;
        public bool UseStreamingForPreviewOnly => false;
        public int ProgressiveConnectAttempts => 1;
        public TimeSpan ProgressiveConnectTimeout => TimeSpan.FromSeconds(3);
        public int BatchCalls;
        public event EventHandler<ProgressiveTranscriptionUpdate>? TranscriptUpdated { add { } remove { } }
        public void AddPcm(byte[] bytes) => throw new InvalidOperationException("overflow");
        public Task<string> CompleteAsync(CancellationToken token) => throw new Exception("unexpected completion");
        public ValueTask DisposeAsync() => ValueTask.FromException(new InvalidOperationException("worker fault"));
        public Task<IProgressiveTranscriptionSession> StartProgressiveTranscriptionAsync(PcmAudioFormat format, string language, CancellationToken token)
            => Task.FromResult<IProgressiveTranscriptionSession>(this);
        public Task<string> TranscribeAsync(AudioCaptureResult audio, string language, CancellationToken token)
        {
            BatchCalls++;
            return Task.FromResult("batch");
        }
    }

    private sealed class Batch : ITranscriptionEngine
    {
        public string Name => "test";
        public Task<string> TranscribeAsync(AudioCaptureResult audio, string language, CancellationToken token)
            => Task.FromResult("蓝田云。晴天。普通词语。" + new string('长', 95));
    }

    private sealed class Output : ITextInjector
    {
        public int Count;
        public nint Target;
        public string Text = "";
        public Task<InjectionResult> InsertTextAsync(string text, nint target, CancellationToken token)
        {
            Count++; Target = target; Text = text;
            return Task.FromResult(target != 0 ? InjectionResult.PasteSent : InjectionResult.CopiedOnly);
        }
    }

    private sealed class FakePolish : ITextPolisher
    {
        public string DisabledReason(PolishTaskKind taskKind) => "";
        public event EventHandler<PolishProgressEventArgs>? ProgressChanged { add { } remove { } }
        public int Calls;
        public Task<string> PolishAsync(string text, IReadOnlyList<ContextCacheEntry> context, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(text + "。");
        }
        public Task<string> TransformAsync(string text, string prompt, IReadOnlyList<ContextCacheEntry> context, CancellationToken token)
            => throw new NotSupportedException();
        public Task<string> TransformAsync(string text, string prompt, PolishTaskKind task, IReadOnlyList<ContextCacheEntry> context, CancellationToken token)
            => Task.FromResult("""[{"term":"专有词","confidence":0.95},{"term":"凭空新增","confidence":0.98}]""");
    }
}
