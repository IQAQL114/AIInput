using AiInput.Windows.Models;

namespace AiInput.Windows.Context;

public sealed class NoOpContextCache : IContextCache
{
    public Task<IReadOnlyList<ContextCacheEntry>> GetRecentAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult<IReadOnlyList<ContextCacheEntry>>(Array.Empty<ContextCacheEntry>());
    }

    public Task AppendAsync(InputMode mode, string rawTranscript, string outputText, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
