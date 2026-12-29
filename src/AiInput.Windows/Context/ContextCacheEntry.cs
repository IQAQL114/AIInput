using AiInput.Windows.Models;

namespace AiInput.Windows.Context;

public sealed class ContextCacheEntry
{
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string Mode { get; set; } = InputMode.Raw.ToString();
    public string RawTranscript { get; set; } = string.Empty;
    public string OutputText { get; set; } = string.Empty;
}
