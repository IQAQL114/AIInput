using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AiInput.Windows.Configuration;

public static class SettingsFile
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static T Copy<T>(T value) where T : class =>
        JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value, Json), Json)!;

    public static string ErrorText(Exception error) => error switch
    {
        JsonException e => $"配置格式有误。请检查第 {(e.LineNumber ?? 0) + 1} 行。",
        InvalidDataException or IOException or UnauthorizedAccessException => error.Message,
        _ => "设置无效，请核对配置与文件权限。"
    };

    public static AppOptions Load(string path, bool create = true)
    {
        if (!File.Exists(path) && !create)
            throw new InvalidDataException("设置文件已被移走，请检查个人目录。");
        if (!File.Exists(path))
        {
            var legacy = Path.Combine(AppLocalPaths.HomeDirectory, "config", "appsettings.json");
            if (File.Exists(legacy) || File.Exists(Path.Combine(AppLocalPaths.HomeDirectory, "hotwords.json")))
                throw new InvalidDataException("检测到旧版配置。请先使用 scripts/import-legacy.ps1 导入。");
            using var stream = typeof(SettingsFile).Assembly.GetManifestResourceStream("AiInput.Defaults.json")
                ?? throw new InvalidDataException("程序缺少初始配置。");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var defaults = reader.ReadToEnd();
            Parse(defaults);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(Encoding.UTF8.GetBytes(defaults));
        }
        var text = File.ReadAllText(path, Encoding.UTF8);
        var options = Parse(text);
        options.ConfigPath = path;
        options.SavedJson = text;
        return options;
    }

    internal static AppOptions Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("SchemaVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1)
            throw new InvalidDataException("不支持此配置版本。请导入旧设置或使用匹配的版本。");
        ValidateJson(doc.RootElement);
        if (!doc.RootElement.TryGetProperty("SpeechProfiles", out var speech) || speech.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("缺少识别模型配置。");
        foreach (var entry in speech.EnumerateObject())
        {
            var value = entry.Value;
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("Provider", out var provider) ||
                provider.ValueKind != JsonValueKind.String ||
                !value.TryGetProperty(ProfileValidation.Section(provider.GetString()!), out var section) ||
                section.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("识别模型缺少服务类型或对应参数。");
        }
        var options = JsonSerializer.Deserialize<AppOptions>(json, Json)!;
        Validate(options);
        return options;
    }

    private static void ValidateJson(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Null) throw new InvalidDataException("配置值不能为 null。");
        if (node.ValueKind == JsonValueKind.Array)
            foreach (var child in node.EnumerateArray()) ValidateJson(child);
        if (node.ValueKind != JsonValueKind.Object) return;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in node.EnumerateObject())
        {
            if (!names.Add(field.Name)) throw new InvalidDataException("配置中存在重名字段或配置名称。");
            ValidateJson(field.Value);
        }
    }

    public static void Save(AppOptions current, AppOptions draft)
    {
        Validate(draft);
        var root = JsonSerializer.SerializeToNode(draft, Json)!.AsObject();
        // Keep non-default auxiliary providers even when the profile has been renamed.
        var defaults = JsonSerializer.SerializeToNode(new SpeechOptions(), Json)!.AsObject();
        foreach (var (name, profile) in draft.SpeechProfiles)
        {
            var node = root["SpeechProfiles"]![name]!.AsObject();
            var active = ProfileValidation.Section(profile.Provider);
            foreach (var section in node.Select(p => p.Key).ToArray())
            {
                if (node[section] is not JsonObject || section == active) continue;
                if (JsonNode.DeepEquals(node[section], defaults[section])) node.Remove(section);
            }
        }
        var text = root.ToJsonString(Json) + Environment.NewLine;
        Parse(text);
        var path = current.ConfigPath;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            if (File.ReadAllText(path, Encoding.UTF8) != current.SavedJson)
                throw new IOException("磁盘上的设置已被修改。请重新加载设置后再保存。");
            File.Replace(temp, path, null);
            current.SavedJson = text;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static void Validate(AppOptions options)
    {
        if (options.SpeechProfiles.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.SpeechProfiles.Count ||
            options.PolishProfiles.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.PolishProfiles.Count)
            throw new InvalidDataException("模型配置名称重复。");
        if (options.ContextCache.FilePath != new ContextCacheOptions().FilePath)
            throw new InvalidDataException("历史文件必须位于个人目录的 cache 子目录。");
        var selected = options.Runtime;
        if (!options.SpeechProfiles.ContainsKey(selected.SelectedSpeechProfile) ||
            !options.PolishProfiles.ContainsKey(selected.SelectedPolishProfile) ||
            !options.PolishProfiles.ContainsKey(selected.SelectedGistProfile))
            throw new InvalidDataException("请为语音、润色和省流选择已存在的模型。");
        foreach (var (name, profile) in options.SpeechProfiles)
        {
            ProfileValidation.Name(name);
            ProfileValidation.Speech(profile);
            ProfileValidation.Credential(profile.BailianAsr.ApiKey);
            ProfileValidation.Credential(profile.Online.ApiKey);
            ProfileValidation.Credential(profile.DeepSeekAsr.ApiKey);
        }
        foreach (var (name, profile) in options.PolishProfiles)
        {
            ProfileValidation.Name(name);
            ProfileValidation.Polish(profile);
        }
        if (options.Injection.WordReplacements.Any(p => string.IsNullOrWhiteSpace(p.Key) ||
            string.IsNullOrWhiteSpace(p.Value)))
            throw new InvalidDataException("纠错词和输出内容不能为空。");
        foreach (var rule in options.Injection.ContextRules) rule.Validate();
        if (options.Audio.RetainedRecordingCount < 0 || options.Audio.ToggleMaxSeconds < 0 ||
            options.ContextCache.MaxEntries < 1 || options.ContextCache.PromptEntries < 0)
            throw new InvalidDataException("请检查录音时长、保存数量和历史条数。");
        if (options.AutoPolish.MinimumDurationSeconds < 0 || options.AutoPolish.MinimumCharacters < 0 ||
            options.AutoPolish.Enabled && options.AutoPolish.MinimumDurationSeconds == 0 && options.AutoPolish.MinimumCharacters == 0)
            throw new InvalidDataException("启用自动润色时，时长和字数至少一项需要大于 0。");
    }
}
