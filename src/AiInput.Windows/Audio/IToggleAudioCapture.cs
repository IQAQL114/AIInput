namespace AiInput.Windows.Audio;

public interface IToggleAudioCapture : IAudioCapture
{
    bool IsRecording { get; }

    Task StartAsync(CancellationToken cancellationToken);

    Task<AudioCaptureResult> StopAsync(CancellationToken cancellationToken);
}
