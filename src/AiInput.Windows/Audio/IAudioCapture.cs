namespace AiInput.Windows.Audio;

public interface IAudioCapture
{
    string Name { get; }

    Task<AudioCaptureResult> CaptureOnceAsync(CancellationToken cancellationToken);
}
