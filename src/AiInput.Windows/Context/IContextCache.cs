using AiInput.Windows.Models;

namespace AiInput.Windows.Context;

public interface IContextCache
{
    Task<IReadOnlyList<ContextCacheEntry>> GetRecentAsync(CancellationToken cancellationToken);

    Task AppendAsync(InputMode mode, string rawTranscript, string outputText, CancellationToken cancellationToken);
}
