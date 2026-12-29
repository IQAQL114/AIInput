using AiInput.Windows.Audio;

namespace AiInput.Windows.Speech;

public interface ITranscriptionEngine
{
    string Name { get; }

    Task<string> TranscribeAsync(AudioCaptureResult audio, string language, CancellationToken cancellationToken);
}
