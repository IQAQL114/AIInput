using System.Text.Json;
using AiInput.Windows.Configuration;
using AiInput.Windows.Models;

namespace AiInput.Windows.Context;

public sealed class JsonlContextCache : IContextCache
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ContextCacheOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonlContextCache(ContextCacheOptions options)
    {
        _options = options;
    }

    public async Task<IReadOnlyList<ContextCacheEntry>> GetRecentAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled || _options.PromptEntries <= 0) return Array.Empty<ContextCacheEntry>();
        var path = PathExpander.Expand(_options.FilePath);
        if (!File.Exists(path))
        {
            return Array.Empty<ContextCacheEntry>();
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var entries = new List<ContextCacheEntry>();
            var lines = await File.ReadAllLinesAsync(path, cancellationToken);
            foreach (var line in lines.Reverse())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var entry = JsonSerializer.Deserialize<ContextCacheEntry>(line, JsonOptions);
                    if (entry is not null && !string.IsNullOrWhiteSpace(entry.OutputText))
                    {
                        entries.Add(entry);
                    }
                }
                catch (JsonException)
                {
                    // Ignore malformed lines so one bad write does not kill input.
                }

                if (entries.Count >= Math.Max(0, _options.PromptEntries))
                {
                    break;
                }
            }

            entries.Reverse();
            return entries;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AppendAsync(InputMode mode, string rawTranscript, string outputText, CancellationToken cancellationToken)
    {
        if (!_options.Enabled || string.IsNullOrWhiteSpace(outputText))
        {
            return;
        }

        var path = PathExpander.Expand(_options.FilePath);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var entry = new ContextCacheEntry
        {
            CreatedAt = DateTimeOffset.UtcNow,
            Mode = mode.ToString(),
            RawTranscript = _options.SaveRawTranscript ? Clip(rawTranscript, _options.MaxEntryCharacters) : string.Empty,
            OutputText = Clip(outputText, _options.MaxEntryCharacters)
        };

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var line = JsonSerializer.Serialize(entry, JsonOptions);
            await File.AppendAllTextAsync(path, line + Environment.NewLine, cancellationToken);
            await PruneAsync(path, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PruneAsync(string path, CancellationToken cancellationToken)
    {
        var maxEntries = Math.Max(1, _options.MaxEntries);
        var lines = await File.ReadAllLinesAsync(path, cancellationToken);
        if (lines.Length <= maxEntries)
        {
            return;
        }

        var kept = lines
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .TakeLast(maxEntries)
            .ToArray();
        await File.WriteAllLinesAsync(path, kept, cancellationToken);
    }

    private static string Clip(string value, int maxCharacters)
    {
        value = value.Trim();
        if (maxCharacters <= 0 || value.Length <= maxCharacters)
        {
            return value;
        }

        return value[..maxCharacters];
    }
}
