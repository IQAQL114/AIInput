namespace AiInput.Windows.Configuration;

public static class AppLocalPaths
{
    public static string HomeDirectory
    {
        get
        {
            var home = Environment.GetEnvironmentVariable("AI_INPUT_HOME");
            return string.IsNullOrWhiteSpace(home) ? AppContext.BaseDirectory : PathExpander.Expand(home);
        }
    }

    public static string PrivateDirectory => Path.Combine(HomeDirectory, "private");
    public static string SettingsFile => Path.Combine(PrivateDirectory, "settings.json");
    public static string CacheDirectory => EnsureDirectory(Path.Combine(PrivateDirectory, "cache"));

    public static string TempDirectory => EnsureDirectory(Path.Combine(CacheDirectory, "tmp"));

    public static string RecordingsDirectory => EnsureDirectory(Path.Combine(CacheDirectory, "recordings"));

    public static string AsrOutputDirectory => EnsureDirectory(Path.Combine(CacheDirectory, "asr-output"));

    private static string EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }
}
