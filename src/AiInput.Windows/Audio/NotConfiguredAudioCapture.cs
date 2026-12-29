namespace AiInput.Windows.Audio;

public sealed class NotConfiguredAudioCapture : IAudioCapture
{
    public string Name => "Not configured";

    public Task<AudioCaptureResult> CaptureOnceAsync(CancellationToken cancellationToken)
    {
        throw new InvalidOperationException("Audio capture is not configured yet. Use provider 'latest-file' for pipeline testing, or implement microphone capture next.");
    }
}
