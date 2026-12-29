using System.Text.RegularExpressions;

namespace AiInput.Windows.Configuration;

/// <summary>A user's optional, local-only correction with surrounding context.</summary>
public sealed class ContextRule
{
    public string Pattern { get; set; } = "";
    public string Replacement { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Enabled { get; set; } = true;
    private Regex? _compiled;

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Pattern) || string.IsNullOrWhiteSpace(Replacement))
            throw new InvalidDataException("上下文纠错需要匹配规则和替换内容。");
        try
        {
            _compiled = new Regex(Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(250));
        }
        catch (ArgumentException)
        {
            throw new InvalidDataException("上下文纠错表达式无效。");
        }
    }

    public string Apply(string text)
    {
        if (!Enabled) return text;
        if (_compiled?.ToString() != Pattern) Validate();
        return _compiled!.Replace(text, Replacement);
    }
}
