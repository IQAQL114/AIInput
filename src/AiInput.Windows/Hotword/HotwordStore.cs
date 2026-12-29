using System.Text;
using System.Text.Encodings.Web;
using AiInput.Windows.Configuration;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiInput.Windows.Hotword;

public sealed class HotwordChange
{
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public string Action { get; set; } = string.Empty;   // add / promote / demote / remove / skip
    public string Term { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public double Confidence { get; set; }
}

/// <summary>
/// 热词存储。文件是 JSON（人工可读可编辑），Agent 只提建议，真正落盘要过这里的校验。
/// </summary>
public sealed class HotwordStore
{
    public const string DefaultFileName = "hotwords.json";
    private const int MaxWords = 200;
    private const int PromotionStreak = 3;
    private const double MinAgentConfidence = 0.75;

    private static readonly JsonSerializerOptions FileOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _sync = new();
    private readonly string _path;
    private readonly string _logPath;
    private string _context = string.Empty;
    private HotwordFile _file = new();
    private string? _loadedJson;
    public string? LoadError { get; private set; }
    private static readonly JsonSerializerOptions LogOptions = new(FileOptions) { WriteIndented = false };

    /// <summary>用户是否显式写了领域说明（存在 hotwords.json 顶层 context 字段里）。</summary>
    public bool ContextEnabled
    {
        get { lock (_sync) { return !string.IsNullOrWhiteSpace(_context); } }
    }

    public void SetContext(string context)
    {
        lock (_sync)
        {
            _context = (context ?? string.Empty).Trim();
            SaveLocked();
        }
    }

    /// <summary>流式侧用的上下文说明：优先用户自定义，否则用词表自动生成。</summary>
    public string BuildStreamingContext()
    {
        if (ContextEnabled)
        {
            lock (_sync) { return _context; }
        }

        var hint = string.Join("、", Active.Select(w => w.Term));
        return string.IsNullOrWhiteSpace(hint)
            ? string.Empty
            : "以下是用户常说的专有名词，识别时请保持原样：" + Environment.NewLine + hint;
    }

    public HotwordStore(string? path = null)
    {
        _path = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(AppLocalPaths.PrivateDirectory, DefaultFileName)
            : PathExpander.Expand(path);
        _logPath = Path.ChangeExtension(_path, ".log.jsonl");
        Load();
    }

    public string FilePath => _path;
    public string LogPath => _logPath;

    public IReadOnlyList<HotwordEntry> All
    {
        get { lock (_sync) { return _file.Words.ToArray(); } }
    }

    /// <summary>已转正、会发给 ASR 的词。</summary>
    public IReadOnlyList<HotwordEntry> Active
    {
        get { lock (_sync) { return _file.Words.Where(w => w.IsActive).ToArray(); } }
    }

    /// <summary>DashScope 即时热词要的「词 -> 权重」字典。空则不传这个字段。</summary>
    public Dictionary<string, int> BuildVocabulary()
    {
        lock (_sync)
        {
            var dict = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var w in _file.Words.Where(x => x.IsActive && !string.IsNullOrWhiteSpace(x.Term)))
            {
                dict[w.Term.Trim()] = Math.Clamp(w.Weight, 1, 100);
            }

            return dict;
        }
    }

    /// <summary>给润色模型看的说明：词 / 别名 / 释义。空则不传。</summary>
    public string BuildContextHint()
    {
        lock (_sync)
        {
            var active = _file.Words.Where(x => x.IsActive && !string.IsNullOrWhiteSpace(x.Term)).ToArray();
            if (active.Length == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            foreach (var w in active.OrderByDescending(x => x.UseCount).Take(60))
            {
                sb.Append(w.Term);
                if (w.Aliases.Count > 0)
                {
                    sb.Append(" | aliases: ").Append(string.Join(", ", w.Aliases.Where(a => !string.IsNullOrWhiteSpace(a))));
                }

                if (!string.IsNullOrWhiteSpace(w.Note))
                {
                    sb.Append(" | note: ").Append(w.Note);
                }

                sb.AppendLine();
            }

            return sb.ToString().TrimEnd();
        }
    }

    public void Load()
    {
        lock (_sync)
        {
            try
            {
                if (!File.Exists(_path))
                {
                    if (_loadedJson is not null || LoadError is not null) throw new IOException("热词文件已移走。");
                    SaveLocked();
                    return;
                }

                var json = File.ReadAllText(_path, Encoding.UTF8);
                if (json != _loadedJson)
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                        !doc.RootElement.TryGetProperty("version", out var version) ||
                        version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1 ||
                        !doc.RootElement.TryGetProperty("words", out var words) ||
                        words.ValueKind != JsonValueKind.Array)
                        throw new JsonException("热词表缺少 words 数组。");
                    var file = JsonSerializer.Deserialize<HotwordFile>(json, FileOptions)!;
                    if (file.Version != 1 || file.Words.Count > MaxWords ||
                        file.Words.Any(w => w is null || string.IsNullOrWhiteSpace(w.Term) || w.Term.Length > 24 ||
                            w.Weight is < 1 or > 100 || w.Aliases is null || w.Aliases.Any(a => a is null)) ||
                        file.Words.Select(w => w.Term).Distinct(StringComparer.OrdinalIgnoreCase).Count() != file.Words.Count)
                        throw new JsonException("请检查热词表版本、条数及词条内容。");
                    _file = file;
                    _context = file.Context ?? string.Empty;
                    _loadedJson = json;
                }
                LoadError = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _file = new HotwordFile();
                _context = string.Empty;
                _loadedJson = null;
                LoadError = ex.Message;
            }
        }
    }

    public void Save()
    {
        lock (_sync)
        {
            SaveLocked();
        }
    }

    /// <summary>
    /// 合并 Agent 的建议。返回真正新增/更新的词。
    /// 沙盒边界在这里：Agent 只能给出建议，校验不过的一律不落盘。
    /// </summary>
    public IReadOnlyList<HotwordEntry> MergeAgentSuggestions(
        IEnumerable<HotwordEntry> suggestions,
        IReadOnlyList<string>? pendingObservations = null)
    {
        var accepted = new List<HotwordEntry>();
        lock (_sync)
        {
            foreach (var s in suggestions)
            {
                var term = (s.Term ?? string.Empty).Trim();
                if (term.Length is 0 or > 24)
                {
                    LogChange("skip", term, "词长非法", s.Confidence);
                    continue;
                }

                if (term.Any(char.IsControl))
                {
                    LogChange("skip", term, "含控制字符", s.Confidence);
                    continue;
                }

                if (!double.IsFinite(s.Confidence) || s.Confidence > 1 || s.Confidence < MinAgentConfidence)
                {
                    LogChange("skip", term, $"置信度 {s.Confidence:F2} < {MinAgentConfidence:F2}", s.Confidence);
                    continue;
                }

                var existing = _file.Words.FirstOrDefault(x =>
                    string.Equals(x.Term, term, StringComparison.OrdinalIgnoreCase));

                // Repeated suggestions are not independent evidence. Never edit a manual entry.
                if (existing is not null) continue;

                if (_file.Words.Count >= MaxWords)
                {
                    LogChange("skip", term, "词表已满", s.Confidence);
                    continue;
                }

                var entry = new HotwordEntry
                {
                    Term = term,
                    Weight = Math.Clamp(s.Weight <= 0 ? 8 : s.Weight, 1, 100),
                    Aliases = s.Aliases.Where(a => !string.IsNullOrWhiteSpace(a))
                        .Select(a => a.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList(),
                    Note = (s.Note ?? string.Empty).Trim(),
                    Source = "agent",
                    Confidence = s.Confidence,
                    // 自动提炼的词先进观察期，连续命中 PromotionStreak 次才参与识别。
                    HitStreak = 0,
                    Promoted = false
                };

                _file.Words.Add(entry);
                accepted.Add(entry);
                LogChange("add", term, $"来源 Agent，置信度 {s.Confidence:F2}，观察期中", s.Confidence);
            }

            if (accepted.Count > 0)
            {
                SaveLocked();
            }
        }

        _ = pendingObservations;
        return accepted;
    }

    /// <summary>每条新识别跑一次：给观察期里的词累计命中。</summary>
    public void ObserveTranscript(string transcript, bool allowPromotion = true)
    {
        if (string.IsNullOrWhiteSpace(transcript))
        {
            return;
        }

        var changed = false;
        lock (_sync)
        {
            foreach (var w in _file.Words)
            {
                if (w.Promoted)
                {
                    if (transcript.Contains(w.Term, StringComparison.OrdinalIgnoreCase) && w.UseCount < int.MaxValue)
                        w.UseCount++;
                    continue;
                }

                if (!allowPromotion) continue;
                if (transcript.Contains(w.Term, StringComparison.OrdinalIgnoreCase) ||
                    w.Aliases.Any(a => !string.IsNullOrWhiteSpace(a) &&
                                      transcript.Contains(a, StringComparison.OrdinalIgnoreCase)))
                {
                    w.HitStreak++;
                    if (w.HitStreak >= PromotionStreak)
                    {
                        w.Promoted = true;
                        LogChange("promote", w.Term, "连续命中 " + w.HitStreak + " 次，转正", w.Confidence);
                    }

                    changed = true;
                }
                else if (w.HitStreak != 0)
                {
                    w.HitStreak = 0;
                    changed = true;
                }
            }

            if (changed)
            {
                SaveLocked();
            }
        }
    }

    public void UpsertManual(string? original, string term, int weight, string note, IEnumerable<string> aliases)
    {
        term = term.Trim();
        var cleanAliases = aliases.Select(x => x.Trim()).Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (term.Length is 0 or > 24 || term.Any(char.IsControl))
            throw new InvalidDataException("请输入 1 到 24 个字符的热词。");
        if (weight is < 1 or > 100) throw new InvalidDataException("权重范围为 1 到 100。");
        if (cleanAliases.Count > 12 || cleanAliases.Any(a => a.Length > 40 || a.Any(char.IsControl)))
            throw new InvalidDataException("别名最多 12 个，每个不超过 40 字。");
        if (note.Length > 200) throw new InvalidDataException("备注最多 200 字。");
        lock (_sync)
        {
            if (LoadError is not null) throw new IOException(LoadError);
            var existing = original is null ? null : _file.Words.SingleOrDefault(w => w.Term == original);
            if (original is not null && existing is null) throw new InvalidDataException("原词条已更改，请重新加载。");
            if (_file.Words.Any(w => w != existing && w.Term.Equals(term, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("已有同名热词，请编辑现有词条。");
            if (existing is null && _file.Words.Count >= MaxWords)
                throw new InvalidDataException("个人词表最多保存 200 个词条。");
            var item = existing ?? new HotwordEntry();
            item.Term = term;
            item.Weight = weight;
            item.Aliases = cleanAliases;
            item.Note = note.Trim();
            item.Source = "manual";
            item.Promoted = true;
            item.Confidence = 1;
            if (existing is null) _file.Words.Add(item);
            SaveLocked();
        }
    }

    public bool Remove(string term)
    {
        lock (_sync)
        {
            var idx = _file.Words.FindIndex(x => string.Equals(x.Term, term, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return false;
            }

            _file.Words.RemoveAt(idx);
            SaveLocked();
            LogChange("remove", term, "手动删除", 0);
            return true;
        }
    }

    public IReadOnlyList<HotwordChange> ReadLog(int take = 30)
    {
        try
        {
            if (!File.Exists(_logPath))
            {
                return Array.Empty<HotwordChange>();
            }

            return File.ReadLines(_logPath, Encoding.UTF8)
                .Reverse()
                .Take(take)
                .Select(line =>
                {
                    try
                    {
                        return JsonSerializer.Deserialize<HotwordChange>(line, FileOptions);
                    }
                    catch
                    {
                        return null;
                    }
                })
                .Where(x => x is not null)
                .Select(x => x!)
                .ToArray();
        }
        catch
        {
            return Array.Empty<HotwordChange>();
        }
    }

    private void SaveLocked()
    {
        if (LoadError is not null) throw new IOException(LoadError);
        _file.Context = _context;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var json = JsonSerializer.Serialize(_file, FileOptions);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            var current = File.Exists(_path) ? File.ReadAllText(_path, Encoding.UTF8) : null;
            if (current != _loadedJson)
                throw new IOException("热词表刚刚被编辑，已停止写入，请重新加载。");
            File.Move(temp, _path, overwrite: true);
            _loadedJson = json;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _loadedJson = null;
            LoadError = ex.Message;
            _file = new HotwordFile();
            _context = string.Empty;
            throw;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private void LogChange(string action, string term, string reason, double confidence)
    {
        try
        {
            var dir = Path.GetDirectoryName(_logPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var entry = new HotwordChange
            {
                Action = action,
                Term = term,
                Reason = reason,
                Confidence = Math.Round(confidence, 3)
            };
            File.AppendAllText(_logPath, JsonSerializer.Serialize(entry, LogOptions) + Environment.NewLine, Encoding.UTF8);
        }
        catch
        {
        }
    }
}