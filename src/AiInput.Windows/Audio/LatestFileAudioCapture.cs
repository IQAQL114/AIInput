using AiInput.Windows.Configuration;

namespace AiInput.Windows.Audio;

public sealed class LatestFileAudioCapture : IAudioCapture
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav",
        ".mp3",
        ".m4a",
        ".flac"
    };

    private readonly AudioOptions _options;

    public LatestFileAudioCapture(AudioOptions options)
    {
        _options = options;
    }

    public string Name => "Latest audio file";

    public Task<AudioCaptureResult> CaptureOnceAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var inbox = PathExpander.Expand(_options.InboxDirectory);
        if (!Directory.Exists(inbox))
        {
            throw new DirectoryNotFoundException($"Audio inbox does not exist: {inbox}");
        }

        var latest = Directory.EnumerateFiles(inbox)
            .Where(path => SupportedExtensions.Contains(Path.GetExtension(path)))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(latest))
        {
            throw new FileNotFoundException($"No supported audio file found in {inbox}");
        }

        return Task.FromResult(new AudioCaptureResult(latest, TimeSpan.Zero));
    }
}
