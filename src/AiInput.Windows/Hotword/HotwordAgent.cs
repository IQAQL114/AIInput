using System.Text;
using System.Text.Json;
using AiInput.Windows.Context;
using AiInput.Windows.Polish;

namespace AiInput.Windows.Hotword;

/// <summary>
/// 从启用后收集的润色文本对中提取候选热词。
///
/// 沙盒设计（重要）：
///   Agent 只是一次 HTTP 调用，只能返回一段文本。
///   它没有任何文件系统、命令执行、网络以外的权限。
///   就算模型输出被污染、想越权，也没有能力做到 —— 能力边界在协议层，不在 prompt 里。
///   落盘前还要过 HotwordStore.MergeAgentSuggestions 的硬校验。
/// </summary>
public sealed class HotwordAgent
{
    private readonly HotwordStore _store;
    private readonly ITextPolisher _polisher;
    private readonly object _sync = new();

    private string _lastReport = string.Empty;

    public HotwordAgent(HotwordStore store, ITextPolisher polisher)
    {
        _store = store;
        _polisher = polisher;
    }

    /// <summary>每 20 条跑一轮。</summary>
    public int EntriesPerRun { get; set; } = 20;

    /// <summary>下一条有效文本到来时，已满 2 小时且积累至少 6 条可提前提取。</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(2);

    /// <summary>时间轮触发所需的最小新增条数。</summary>
    public int MinEntriesForTimeRun { get; set; } = 6;

    public string LastReportText
    {
        get { lock (_sync) { return _lastReport; } }
    }

    public async Task<HotwordAgentResult> RunAsync(
        IReadOnlyList<ContextCacheEntry> fresh,
        CancellationToken cancellationToken)
    {
        if (fresh.Count < MinEntriesForTimeRun)
        {
            SetReport("新增只有 " + fresh.Count + " 条，不足 " + MinEntriesForTimeRun + " 条，跳过。");
            return new HotwordAgentResult(false, Array.Empty<HotwordEntry>(), LastReportText);
        }

        var prompt = BuildPrompt(fresh);
        if (string.IsNullOrWhiteSpace(prompt))
        {
            SetReport("这批记录都没有被润色过，没有可提炼的信息。");
            return new HotwordAgentResult(false, Array.Empty<HotwordEntry>(), LastReportText);
        }

        var disabled = _polisher.DisabledReason(PolishTaskKind.Gist);
        if (disabled.Length != 0)
            return new HotwordAgentResult(false, Array.Empty<HotwordEntry>(), disabled);

        string raw;
        try
        {
            raw = await _polisher.TransformAsync(
                prompt, BuildSystemPrompt(), PolishTaskKind.Gist, Array.Empty<ContextCacheEntry>(), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetReport("调用失败：" + ex.Message);
            return new HotwordAgentResult(false, Array.Empty<HotwordEntry>(), LastReportText);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var suggestions = ParseSuggestions(raw).Where(s =>
            s.Term.Length >= 2 && s.Term.All(c => char.IsLetterOrDigit(c) || c is '-' or '+' or '.') &&
            fresh.Any(e => e.OutputText.Contains(s.Term, StringComparison.OrdinalIgnoreCase) &&
                !e.RawTranscript.Contains(s.Term, StringComparison.OrdinalIgnoreCase)));
        // Only use candidates seen in a corrected output. Never transform text based on a guessed alias.
        var accepted = _store.MergeAgentSuggestions(suggestions.Select(s => new HotwordEntry
        {
            Term = s.Term, Weight = s.Weight, Confidence = s.Confidence
        }));

        SetReport(accepted.Count > 0
            ? "分析 " + fresh.Count + " 条记录，新增 " + accepted.Count + " 条热词：" + string.Join("、", accepted.Select(x => x.Term))
            : "分析 " + fresh.Count + " 条记录，没有新增热词。");
        return new HotwordAgentResult(true, accepted, LastReportText);
    }

    private string BuildSystemPrompt()
    {
        var q = '\u0022';
        var sb = new StringBuilder();
        sb.AppendLine("你是语音识别的纠错词典提炼器。用户给你若干条语音转写原文和它被 LLM 润色后的结果。");
        sb.AppendLine("请判断：两者差异里，哪些属于「语音识别听错了」而不是「口语本来就那样」。");
        sb.AppendLine();
        sb.AppendLine("只输出 JSON 数组，不要解释，不要 markdown 代码块。格式：");
        sb.AppendLine("[{" + q + "term" + q + ":" + q + "正确写法" + q + "," + q + "aliases" + q + ":[" + q + "常见误识别1" + q + "]," + q + "weight" + q + ":8," + q + "confidence" + q + ":0.9," + q + "note" + q + ":" + q + "简短释义" + q + "}]");
        sb.AppendLine();
        sb.AppendLine("硬性要求：");
        sb.AppendLine("1. term 必须是你在 fixed 结果里真实看到过的词，不许推测、不许编造。");
        sb.AppendLine("2. 只有当 asr 的读音与 fixed 的字明显不同（如同音近音错字）时才收录。");
        sb.AppendLine("3. 标点、分段、语气词、繁简差异不算识别错误，不要收录。");
        sb.AppendLine("4. confidence 取 0 到 1 表示把握程度，低于 0.75 会被系统丢弃。");
        sb.AppendLine("5. 最多 8 条，没有把握就输出空数组。宁缺毋滥。");
        sb.AppendLine("6. 纯口语表达（比如抽风、扯淡）不是识别错误，不要收录。");
        return sb.ToString();
    }

    private string BuildPrompt(IReadOnlyList<ContextCacheEntry> fresh)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<transcripts>");
        foreach (var e in fresh)
        {
            var raw = (e.RawTranscript ?? string.Empty).Trim();
            if (raw.Length == 0)
            {
                continue;
            }

            var output = (e.OutputText ?? string.Empty).Trim();
            if (string.Equals(raw, output, StringComparison.Ordinal))
            {
                continue;
            }

            sb.AppendLine("<item>");
            sb.AppendLine("<asr>" + raw.ReplaceLineEndings(" ") + "</asr>");
            sb.AppendLine("<fixed>" + output.ReplaceLineEndings(" ") + "</fixed>");
            sb.AppendLine("</item>");
        }

        sb.AppendLine("</transcripts>");

        var result = sb.ToString();
        return result.Contains("<item>", StringComparison.Ordinal) ? result : string.Empty;
    }

    /// <summary>只接受严格 JSON 数组，容错剥 markdown 围栏。解析失败返回空，不猜。</summary>
    public static List<HotwordEntry> ParseSuggestions(string raw)
    {
        var list = new List<HotwordEntry>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return list;
        }

        var text = raw.Trim();
        var fence = text.IndexOf("```", StringComparison.Ordinal);
        if (fence >= 0)
        {
            var close = text.IndexOf("```", fence + 3, StringComparison.Ordinal);
            text = close > fence ? text.Substring(fence + 3, close - fence - 3) : text.Substring(fence + 3);
            text = text.Trim();
            if (text.StartsWith("json", StringComparison.OrdinalIgnoreCase))
            {
                text = text.Substring(4).Trim();
            }
        }

        var start = text.IndexOf('[', StringComparison.Ordinal);
        var last = text.LastIndexOf(']');
        if (start < 0 || last <= start)
        {
            return list;
        }

        text = text.Substring(start, last - start + 1);

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var term = GetString(item, "term");
                if (string.IsNullOrWhiteSpace(term))
                {
                    continue;
                }

                var aliases = new List<string>();
                if (item.TryGetProperty("aliases", out var aliasEl) && aliasEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var x in aliasEl.EnumerateArray())
                    {
                        var s = x.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            aliases.Add(s.Trim());
                        }
                    }
                }

                var confidence = 0.5;
                if (item.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number)
                {
                    c.TryGetDouble(out confidence);
                }

                var weight = 8;
                if (item.TryGetProperty("weight", out var wt) && wt.ValueKind == JsonValueKind.Number)
                {
                    wt.TryGetInt32(out weight);
                }

                list.Add(new HotwordEntry
                {
                    Term = term.Trim(),
                    Aliases = aliases,
                    Weight = weight,
                    Confidence = confidence,
                    Note = GetString(item, "note"),
                    Source = "agent"
                });
            }
        }
        catch (JsonException)
        {
            return new List<HotwordEntry>();
        }

        return list.Take(8).ToList();
    }

    private static string GetString(JsonElement el, string name)
    {
        return el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;
    }

    private void SetReport(string message)
    {
        lock (_sync)
        {
            _lastReport = message;
        }
    }
}

public readonly record struct HotwordAgentResult(bool Ran, IReadOnlyList<HotwordEntry> Accepted, string Report);