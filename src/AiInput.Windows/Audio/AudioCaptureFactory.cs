using AiInput.Windows.Configuration;

namespace AiInput.Windows.Audio;

public static class AudioCaptureFactory
{
    public static IAudioCapture Create(AudioOptions options)
    {
        return options.Provider.Trim().ToLowerInvariant() switch
        {
            "microphone" => new MicrophoneAudioCapture(options),
            "latest-file" => new LatestFileAudioCapture(options),
            _ => new NotConfiguredAudioCapture()
        };
    }

    public static IAudioCapture Create(SpeechOptions speechOptions, AudioOptions audioOptions)
    {
        return audioOptions.Provider.Trim().ToLowerInvariant() switch
        {
            "microphone" => new MicrophoneAudioCapture(audioOptions),
            "latest-file" => new LatestFileAudioCapture(audioOptions),
            _ => new NotConfiguredAudioCapture()
        };
    }
}
