using AiInput.Windows.Context;

namespace AiInput.Windows.Polish;

public sealed class PassThroughTextPolisher : ITextPolisher
{
    private EventHandler<PolishProgressEventArgs>? _progressChanged;

    public string DisabledReason(PolishTaskKind taskKind) => "当前使用的是直通润色器。";

    public event EventHandler<PolishProgressEventArgs>? ProgressChanged
    {
        add => _progressChanged += value;
        remove => _progressChanged -= value;
    }

    public Task<string> PolishAsync(string text, IReadOnlyList<ContextCacheEntry> context, CancellationToken cancellationToken)
    {
        return Task.FromResult(text);
    }

    public Task<string> TransformAsync(string text, string systemPrompt, IReadOnlyList<ContextCacheEntry> context, CancellationToken cancellationToken)
    {
        return Task.FromResult(text);
    }

    public Task<string> TransformAsync(string text, string systemPrompt, PolishTaskKind taskKind, IReadOnlyList<ContextCacheEntry> context, CancellationToken cancellationToken)
    {
        return Task.FromResult(text);
    }
}
