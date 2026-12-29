using System.Text;

namespace AiInput.Windows.Polish;

/// <summary>
/// 离题守卫：判断模型输出是不是"照着原文改"还是"跑偏了"。
///
/// 移植自 OpenLoaf/OpenSpeech 的 src-tauri/src/ai_refine/postprocess.rs，
/// 连同他们线上事故沉淀下来的阈值一起搬。
///
/// 核心思路：只比对**内容字符集合**（字母/数字/汉字），
/// 标点和空白不算、中英大小写归一、阿拉伯数字与中文数字归为同一类，
/// 这样「五点三」→「5.3」这种正常 ITN 不会被误判成离题。
/// </summary>
public sealed class DriftGuard
{
    // ── 阈值（照搬 OpenSpeech）──
    private const int PrefixHoldContentChars = 16;   // 前 16 个内容字先 hold 再判断
    private const float PrefixReleaseMaxNovel = 0.3f; // 放行门槛必须比终判严，判不准就 hold
    private const int HistoryFragmentMinChars = 12;
    private const float NovelRatio = 0.5f;
    private const float DroppedRatio = 0.5f;
    private const int MinOutputContentChars = 4;
    private const float ExpansionRatio = 2.0f;
    private const int MinOutputContentCharsZeroOverlap = 2;
    private const float TruncationMaxExpansion = 0.35f;
    private const float TruncationDroppedRatio = 0.6f;
    private const int SubstitutionMinSharedPrefix = 2;
    private const float SubstitutionMaxExpansion = 0.5f;
    private const float HistoryEchoMinNovel = 0.5f;
    private const int HistoryEchoMinSubstringChars = 4;

    private readonly string _userText;
    private readonly string _userKey;
    private readonly string[] _historyKeys;
    private readonly HashSet<string> _hotwordTerms;
    private readonly bool _enabled;

    private string _emitted = string.Empty;
    private bool _released = false;

    public DriftGuard(string userText, IEnumerable<string>? historySources = null, IEnumerable<string>? hotwordTerms = null, bool enabled = true)
    {
        _userText = userText ?? string.Empty;
        _userKey = ContentKey(_userText);
        _enabled = enabled;
        _historyKeys = (historySources ?? Enumerable.Empty<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(ContentKey)
            .Where(k => k.Length > 0)
            .ToArray();

        // 只豁免完整命中的热词。逐字母匹配会放过词表外的英文内容。
        _hotwordTerms = new HashSet<string>(
            (hotwordTerms ?? Enumerable.Empty<string>())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim()),
            StringComparer.OrdinalIgnoreCase);
    }

    public bool Released => _released;
    public string Emitted => _emitted;

    /// <summary>流式喂入 delta，返回本次可以放行的文本（未放行时返回空串）。</summary>
    public string Push(string delta)
    {
        if (!_enabled || string.IsNullOrEmpty(delta))
        {
            return string.Empty;
        }

        _emitted += delta;
        if (_released)
        {
            return delta;
        }

        if (ContentChars(_emitted).Count < PrefixHoldContentChars)
        {
            return string.Empty;
        }

        // 前缀判定：偏了就继续 hold 到流结束，判不准的代价只是这条不逐字上屏
        var (novel, _) = Ratios(_emitted);
        if (novel < PrefixReleaseMaxNovel && !CopiesHistoryFragment(_emitted))
        {
            _released = true;
            return _emitted;
        }

        return string.Empty;
    }

    public DriftVerdict Finalize(string fullOutput)
    {
        if (!_enabled)
        {
            return DriftVerdict.Ok(fullOutput);
        }

        var output = (fullOutput ?? string.Empty).Trim();
        if (output.Length == 0)
        {
            return DriftVerdict.FellBack("模型没有返回内容");
        }

        if (_userKey.Length == 0)
        {
            return DriftVerdict.Ok(output);
        }

        var outputChars = ContentChars(output);
        if (outputChars.Count < MinOutputContentCharsZeroOverlap)
        {
            return DriftVerdict.Ok(output);
        }

        var outputKey = ContentKey(output);
        var (novel, dropped) = Ratios(output);
        var outputCount = outputChars.Count;
        var expansion = (float)outputCount / Math.Max(1, _userKey.Length);

        // 1) 改写：大量新字 + 大量丢字或大幅膨胀
        if (novel > NovelRatio && (dropped > DroppedRatio || expansion > ExpansionRatio) &&
            outputCount >= MinOutputContentChars)
        {
            return FellBack("改写离题", novel, dropped, expansion);
        }

        // 2) 抄 history：模型把上下文里的话当成了这次的输出
        if (_historyKeys.Length > 0 && EchoesHistory(outputKey, novel))
        {
            return FellBack("抄写了历史内容", novel, dropped, expansion);
        }

        // 3) 抄 history 片段：前面像样，中间或结尾拼进一句 history
        if (_historyKeys.Length > 0 && CopiesHistoryFragment(output))
        {
            return FellBack("拼接了历史片段", novel, dropped, expansion);
        }

        // 4) 零重叠短输出：「制作组制作手机 UI」→「特写」
        if (novel >= 0.999f && dropped >= 0.999f && outputCount >= MinOutputContentCharsZeroOverlap)
        {
            return FellBack("输出与原文零重叠", novel, dropped, expansion);
        }

        // 5) 截头换尾：开头像、后面全换
        if (outputCount < _userKey.Length * SubstitutionMaxExpansion && dropped > DroppedRatio &&
            novel > 0 && SharesPrefix(output, SubstitutionMinSharedPrefix))
        {
            return FellBack("截头换尾", novel, dropped, expansion);
        }

        // 6) 截断：输出是原文的严格前缀且砍掉了大半
        if (_userKey.StartsWith(outputKey, StringComparison.Ordinal) && outputKey.Length > 0 &&
            expansion < TruncationMaxExpansion && dropped > TruncationDroppedRatio)
        {
            return FellBack("内容被截断", novel, dropped, expansion);
        }

        return DriftVerdict.Ok(output, novel, dropped, expansion);
    }

    private DriftVerdict FellBack(string reason, float novel = 0, float dropped = 0, float expansion = 0)
    {
        return DriftVerdict.FellBack(reason, novel, dropped, expansion);
    }

    private (float Novel, float Dropped) Ratios(string output)
    {
        var userChars = new HashSet<char>(ContentChars(_userText));
        var outChars = new HashSet<char>(ContentChars(output));

        if (userChars.Count == 0)
        {
            return (0f, 0f);
        }

        var novel = outChars.Count(c => !userChars.Contains(c)) / (float)outChars.Count;
        var dropped = userChars.Count(c => !outChars.Contains(c)) / (float)userChars.Count;
        return (novel, dropped);
    }

    private bool EchoesHistory(string outputKey, float novel)
    {
        if (_historyKeys.Length == 0 || outputKey.Length < HistoryEchoMinSubstringChars)
        {
            return false;
        }

        foreach (var h in _historyKeys)
        {
            if (h == outputKey ||
                (outputKey.Length >= HistoryEchoMinSubstringChars && h.Contains(outputKey, StringComparison.Ordinal)) ||
                (h.Length >= HistoryEchoMinSubstringChars && outputKey.Contains(h, StringComparison.Ordinal)))
            {
                if (novel >= HistoryEchoMinNovel ||
                    (novel > 0 && DroppedRatio > 0 && new HashSet<char>(ContentChars(outputKey)).Except(new HashSet<char>(ContentChars(h))).Count() > 0))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool CopiesHistoryFragment(string output)
    {
        if (_historyKeys.Length == 0)
        {
            return false;
        }

        var chars = ContentChars(output);
        if (chars.Count < HistoryFragmentMinChars)
        {
            return false;
        }

        var outputSet = new HashSet<char>(chars);
        for (var i = 0; i + HistoryFragmentMinChars <= chars.Count; i++)
        {
            var window = new string(chars.Skip(i).Take(HistoryFragmentMinChars).ToArray());
            if (_userKey.Contains(window, StringComparison.Ordinal))
            {
                continue; // 用户自己也说了这段
            }

            foreach (var h in _historyKeys)
            {
                if (h.Contains(window, StringComparison.Ordinal))
                {
                    var outside = chars.Where((c, idx) => idx < i || idx >= i + HistoryFragmentMinChars)
                        .Any(c => !outputSet.Contains(c));
                    _ = outside;
                    return true;
                }
            }
        }

        return false;
    }

    private bool SharesPrefix(string output, int minChars)
    {
        var a = ContentChars(_userText);
        var b = ContentChars(output);
        var n = Math.Min(minChars, Math.Min(a.Count, b.Count));
        for (var i = 0; i < n; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return n >= minChars;
    }

    /// <summary>
    /// 内容键：只保留字母/数字/汉字，小写化，阿拉伯数字与中文数字归一到阿拉伯数字。
    /// 用来做集合比对，避免标点/格式差异干扰判定。
    /// </summary>
    private static string ContentKey(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in NormalizeDigits(text))
        {
            var cls = ContentCharClass(c);
            if (cls != 0)
            {
                sb.Append(cls);
            }
        }

        return sb.ToString();
    }

    private static List<char> ContentChars(string text)
    {
        return NormalizeDigits(text)
            .Select(c => ContentCharClass(c))
            .Where(c => c != 0)
            .ToList();
    }

    /// <summary>中文数字与阿拉伯数字归一，防止「五点三」被当成离题。</summary>
    private static string NormalizeDigits(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        var chineseNumerals = "零〇一二三四五六七八九十百千万亿两";
        foreach (var c in text)
        {
            if (chineseNumerals.IndexOf(c) >= 0)
            {
                sb.Append(c == '十' ? '1' : c == '百' ? '1' : c == '千' ? '1' : c == '万' ? '1' : c == '亿' ? '1' : c);
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static char ContentCharClass(char c)
    {
        if (c is >= 'a' and <= 'z')
        {
            return c;
        }

        if (c is >= 'A' and <= 'Z')
        {
            return (char)(c - 'A' + 'a');
        }

        if (c is >= '0' and <= '9')
        {
            return c;
        }

        if (c is >= '一' and <= '鿿')
        {
            return c;
        }

        return '\0';
    }
}

public readonly record struct DriftStats(float Novel, float Dropped, float Expansion)
{
    public bool Near => Novel <= 0.5f && Dropped <= 0.5f && Expansion <= 2.0f;
}

public readonly record struct DriftVerdict(
    string Text,
    bool FellBackToUserText,
    string Reason,
    DriftStats Stats)
{
    public static DriftVerdict Ok(string text, float novel = 0, float dropped = 0, float expansion = 0)
        => new(text, false, string.Empty, new DriftStats(novel, dropped, expansion));

    public static DriftVerdict FellBack(string reason, float novel = 0, float dropped = 0, float expansion = 0)
        => new(string.Empty, true, reason, new DriftStats(novel, dropped, expansion));
}
