using System.Text.RegularExpressions;
using AiInput.Windows.Configuration;

namespace AiInput.Windows.TextInjection;

public static class PersonalTextNormalizer
{
    // Equal source and destination protect a phrase from shorter rules.
    public static string Apply(string text, InjectionOptions options)
    {
        var replacements = options.WordReplacements;
        if (replacements.Count == 0 && options.ContextRules.Count == 0) return text;
        var protectedTerms = new List<(string Term, string Token)>();
        var output = text;
        foreach (var (key, value) in replacements.OrderByDescending(pair => pair.Key.Length))
        {
            if (key != value) continue;
            var token = "\uE000" + Guid.NewGuid().ToString("N") + "\uE001";
            output = ReplaceLiteral(output, key, token);
            protectedTerms.Add((key, token));
        }

        foreach (var rule in options.ContextRules) output = rule.Apply(output);
        foreach (var (key, value) in replacements)
        {
            if (key != value) output = ReplaceLiteral(output, key, value);
        }
        foreach (var (term, token) in protectedTerms) output = output.Replace(token, term, StringComparison.Ordinal);
        return output;
    }

    private static string ReplaceLiteral(string text, string key, string replacement)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidDataException("纠错词不能为空。");
        if (!text.Contains(key, StringComparison.OrdinalIgnoreCase)) return text;
        return Regex.Replace(text, $@"(?<![A-Za-z0-9]){Regex.Escape(key)}(?![A-Za-z0-9])",
            _ => replacement, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}
