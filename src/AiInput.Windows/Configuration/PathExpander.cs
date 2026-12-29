using System.Text.RegularExpressions;

namespace AiInput.Windows.Configuration;

public static partial class PathExpander
{
    public static string Expand(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var expanded = Environment.ExpandEnvironmentVariables(value);
        if (expanded.StartsWith("~", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            expanded = home + expanded[1..];
        }

        return DuplicateSlashRegex().Replace(expanded, "\\");
    }

    [GeneratedRegex("\\\\+")]
    private static partial Regex DuplicateSlashRegex();
}
