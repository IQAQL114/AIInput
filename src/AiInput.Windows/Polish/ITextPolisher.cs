using AiInput.Windows.Context;

namespace AiInput.Windows.Polish;

public interface ITextPolisher
{
    string DisabledReason(PolishTaskKind taskKind);

    event EventHandler<PolishProgressEventArgs>? ProgressChanged;

    Task<string> PolishAsync(string text, IReadOnlyList<ContextCacheEntry> context, CancellationToken cancellationToken);

    Task<string> TransformAsync(string text, string systemPrompt, IReadOnlyList<ContextCacheEntry> context, CancellationToken cancellationToken);

    Task<string> TransformAsync(string text, string systemPrompt, PolishTaskKind taskKind, IReadOnlyList<ContextCacheEntry> context, CancellationToken cancellationToken);
}

public sealed class PolishProgressEventArgs : EventArgs
{
    public PolishProgressEventArgs(string text)
    {
        Text = text;
    }

    public string Text { get; }
}

public enum PolishTaskKind
{
    Polish,
    Gist,
    ClipboardExplain
}
