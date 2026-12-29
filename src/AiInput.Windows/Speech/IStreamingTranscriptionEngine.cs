namespace AiInput.Windows.Speech;

public interface IStreamingTranscriptionEngine : ITranscriptionEngine
{
    bool SupportsStreaming { get; }
}
