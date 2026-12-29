using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AiInput.Windows.Configuration;
using AiInput.Windows.Context;
using AiInput.Windows.Hotword;
using AiInput.Windows.Models;
using AiInput.Windows.Polish;

internal static class SettingsChecks
{
    public static async Task RunAsync(Action<bool, string> check, string home)
    {
        var options = AppOptions.Load();
        var path = Path.Combine(home, "private", "settings.json");
        var defaults = File.ReadAllText(path);
        check(options.ConfigPath == path && options.SpeechProfiles.Count == 2 &&
              !options.AutoPolish.Enabled && !options.AsrHotwords.AutoLearn && !options.ContextCache.Enabled &&
              options.Injection.WordReplacements.Count == 0 && options.Injection.ContextRules.Count == 0,
              "first run uses public defaults and a private settings file");

        var draft = SettingsFile.Copy(options);
        var key = Guid.NewGuid().ToString("N");
        var secured = SecretResolver.Protect(key);
        var profile = draft.PolishProfiles[draft.Runtime.SelectedPolishProfile];
        profile.ApiKey = secured;
        profile.Model = "example-text";
        profile.SystemPrompt = "只做标点整理";
        profile.Enabled = false;
        draft.PolishProfiles["摘要"] = new PolishOptions
        {
            Provider = "openai-compatible", ApiKey = secured, Model = "example-summary", Stream = false,
            IncludeRecentContext = false, SystemPrompt = "提炼重点"
        };
        draft.Runtime.SelectedGistProfile = "摘要";
        draft.SpeechProfiles[draft.Runtime.SelectedSpeechProfile].BailianAsr.RealtimeModel = "example-message";
        draft.Injection.WordReplacements.Add("飞行期", "飞行器");
        draft.Injection.ContextRules.Add(new() { Pattern = "文(档)", Replacement = "稿$1" });
        SettingsFile.Save(options, draft);
        var restored = AppOptions.Load();
        check(!File.ReadAllText(path).Contains(key) && SecretResolver.Resolve(restored.PolishProfiles["摘要"].ApiKey) == key,
            "DPAPI round trip leaves no literal API key in settings");
        check(restored.PolishProfiles[restored.Runtime.SelectedPolishProfile].SystemPrompt == "只做标点整理" &&
            restored.Injection.WordReplacements.Count == 1 && restored.Injection.ContextRules.Count == 1 &&
            restored.SpeechProfiles[restored.Runtime.SelectedSpeechProfile].BailianAsr.RealtimeModel == "example-message",
            "selected model, prompt and local corrections survive restart");

        var runtime = new RuntimeSettings(options);
        runtime.Apply(draft);
        check(runtime.GetSpeechOptions().BailianAsr.RealtimeModel == "example-message" &&
              runtime.GetPolishOptions(PolishTaskKind.Gist).Model == "example-summary",
              "committed model selection is visible without process restart");
        var handler = new CaptureHandler();
        using var http = new HttpClient(handler);
        var polisher = new OpenAiCompatibleTextPolisher(runtime, new ContextCacheOptions { Enabled = true }, http);
        check(polisher.DisabledReason(PolishTaskKind.Polish) != "" && polisher.DisabledReason(PolishTaskKind.Gist) == "",
            "a disabled polish model does not block the separately configured summary model");
        var context = new[] { new ContextCacheEntry { RawTranscript = "history-marker", OutputText = "history-output" } };
        foreach (var format in new[] { "chat-completions", "responses" })
        {
            var summary = options.PolishProfiles["摘要"];
            summary.ApiFormat = format;
            foreach (var include in new[] { false, true })
            {
                summary.IncludeRecentContext = include;
                await polisher.TransformAsync("current-marker", "system-marker", PolishTaskKind.Gist, context, default);
                check(handler.Body.Contains("history-marker") == include && handler.Body.Contains("current-marker") &&
                      handler.Body.Contains("example-summary") && handler.Body.Contains("system-marker") &&
                      !handler.Body.Contains(key) && handler.Token == key,
                      $"{format} sends history only with explicit inclusion ({include})");
            }
        }

        var cache = new JsonlContextCache(options.ContextCache);
        var history = Path.Combine(home, "private", "cache", "context-cache.jsonl");
        await cache.AppendAsync(InputMode.Raw, "raw", "result", default);
        check(!File.Exists(history), "history disabled prevents new entries");
        options.ContextCache.Enabled = true;
        await cache.AppendAsync(InputMode.Raw, "raw", "result", default);
        check(File.Exists(history) && (await cache.GetRecentAsync(default)).Single().RawTranscript == "",
            "history is local and honors the raw transcript preference");
        options.ContextCache.Enabled = false;
        check((await cache.GetRecentAsync(default)).Count == 0, "disabling history also stops reading older entries");

        var external = File.ReadAllText(path) + " ";
        File.WriteAllText(path, external);
        var blocked = false;
        try { SettingsFile.Save(options, draft); } catch (IOException) { blocked = true; }
        check(blocked && File.ReadAllText(path) == external, "concurrent settings edit cannot be silently overwritten");
        foreach (var invalid in new[] { "{}", defaults.Replace("env:DASHSCOPE_API_KEY", key),
                     defaults.Replace("https://api.openai.com/v1", "https://example.org/?token=deleted"),
                     defaults.Replace("\"SchemaVersion\": 1", "\"SchemaVersion\": 2") })
        {
            var rejected = false;
            try { SettingsFile.Parse(invalid); } catch (InvalidDataException) { rejected = true; }
            check(rejected, "unsupported or unsafe configuration rejected");
        }

        var words = new HotwordStore();
        words.UpsertManual(null, "演示词", 10, "用法", ["示例别名"]);
        check(words.BuildVocabulary()["演示词"] == 10 && !words.BuildStreamingContext().Contains("示例别名"),
            "manual term is live and only the preferred spelling reaches ASR");
        words.UpsertManual("演示词", "演示热词", 8, "已编辑", []);
        var duplicate = false;
        try { words.UpsertManual(null, "演示热词", 11, "", []); } catch (InvalidDataException) { duplicate = true; }
        check(new HotwordStore().BuildVocabulary()["演示热词"] == 8 && duplicate, "manual edits persist and duplicates are rejected");
        check(words.Remove("演示热词") && new HotwordStore().All.Count == 0, "manual deletion persists");

        var current = File.ReadAllText(path);
        File.WriteAllText(path, "{");
        try { AppOptions.Load(); } catch (JsonException) { }
        check(File.ReadAllText(path) == "{", "malformed private settings are not reset");
        File.WriteAllText(path, current);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string Body = "", Token = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Body = await request.Content!.ReadAsStringAsync(token);
            Token = request.Headers.Authorization?.Parameter ?? "";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"ok"}}],"output_text":"ok"}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
