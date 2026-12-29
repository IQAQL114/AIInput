using AiInput.Windows.Context;

namespace AiInput.Windows.Hotword;

/// <summary>Collect only newly polished pairs while opted in. Never read back the rolling context file.</summary>
public sealed class HotwordAgentRunner(HotwordAgent agent) : IDisposable
{
    private readonly Queue<ContextCacheEntry> _pending = new();
    private DateTimeOffset _since;
    private CancellationTokenSource? _running;
    public event EventHandler<string>? Reported;

    // Called on the app dispatcher after a successful foreground operation.
    public void Observe(string raw, string polished)
    {
        if (raw == polished || string.IsNullOrWhiteSpace(polished)) return;
        if (_pending.Count == 0) _since = DateTimeOffset.UtcNow;
        _pending.Enqueue(new ContextCacheEntry
        {
            RawTranscript = raw[..Math.Min(raw.Length, 800)],
            OutputText = polished[..Math.Min(polished.Length, 800)]
        });
        if (_pending.Count > 60) _pending.Dequeue();
        if (_running is not null || (_pending.Count < agent.EntriesPerRun &&
            (_pending.Count < agent.MinEntriesForTimeRun || DateTimeOffset.UtcNow - _since < agent.Interval))) return;

        var batch = _pending.ToArray();
        _pending.Clear();
        _running = new CancellationTokenSource();
        _ = LearnAsync(batch, _running);
    }

    private async Task LearnAsync(ContextCacheEntry[] batch, CancellationTokenSource request)
    {
        try
        {
            var result = await agent.RunAsync(batch, request.Token);
            if (!request.IsCancellationRequested) Reported?.Invoke(this, result.Report);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Reported?.Invoke(this, "热词提炼失败 · " + ex.GetType().Name);
        }
        finally
        {
            if (_running == request) _running = null;
            request.Dispose();
        }
    }

    public void Reset()
    {
        _pending.Clear();
        _running?.Cancel();
    }

    public void Dispose() => Reset();
}
