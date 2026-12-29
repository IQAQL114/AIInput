using AiInput.Windows.Configuration;

namespace AiInput.Windows.Speech;

public static class AsrProfileSwitcher
{
    public static async Task ApplyAsync(
        SpeechOptions options,
        WhisperServerManager whisperServerManager,
        LocalAsrServerManager localAsrServerManager,
        CancellationToken cancellationToken)
    {
        var provider = options.Provider.Trim();
        if (provider.Equals("whisper-server", StringComparison.OrdinalIgnoreCase))
        {
            await localAsrServerManager.StopAsync(cancellationToken);
            await whisperServerManager.ApplySpeechOptionsAsync(options, cancellationToken);
            return;
        }

        if (provider.Equals("local-asr-server", StringComparison.OrdinalIgnoreCase))
        {
            await whisperServerManager.StopAsync(cancellationToken);
            await localAsrServerManager.ApplySpeechOptionsAsync(options, cancellationToken);
            return;
        }

        await whisperServerManager.StopAsync(cancellationToken);
        await localAsrServerManager.StopAsync(cancellationToken);
    }
}
