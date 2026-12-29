namespace AiInput.Windows.Audio;

public sealed record PcmAudioFormat(int SampleRate, int BitsPerSample, int Channels);

public sealed class PcmAudioChunkEventArgs(byte[] data) : EventArgs
{
    public byte[] Data { get; } = data;
}

public interface IPcmAudioChunkSource
{
    PcmAudioFormat PcmFormat { get; }
    event EventHandler<PcmAudioChunkEventArgs>? PcmChunkAvailable;
}
