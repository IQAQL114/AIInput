using System.Diagnostics;
using System.Text;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;

namespace AiInput.Windows.Speech;

public sealed class ExternalCommandTranscriptionEngine : IStreamingTranscriptionEngine
{
    private readonly OfflineCommandOptions _options;

    public ExternalCommandTranscriptionEngine(OfflineCommandOptions options)
    {
        _options = options;
    }

    public string Name => "Offline command";
    public bool SupportsStreaming => false;

    public async Task<string> TranscribeAsync(AudioCaptureResult audio, string language, CancellationToken cancellationToken)
    {
        var executable = PathExpander.Expand(_options.ExecutablePath);
        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new InvalidOperationException("Offline ASR executable is not configured.");
        }

        var outputStem = Path.Combine(AppLocalPaths.AsrOutputDirectory, Path.GetFileNameWithoutExtension(audio.FilePath) + "-" + Guid.NewGuid().ToString("N"));

        if (ShouldValidateExecutablePath(executable) && !File.Exists(executable))
        {
            throw new FileNotFoundException(
                $"离线 ASR 可执行文件不存在：{executable}。请检查识别模型配置里的路径。",
                executable);
        }

        foreach (var requiredFile in _options.RequiredFiles)
        {
            var path = ExpandTemplate(requiredFile, audio.FilePath, language, outputStem);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException(
                    $"离线 ASR 依赖文件不存在：{path}。请检查识别模型配置里的路径。",
                    path);
            }
        }

        var arguments = ExpandTemplate(_options.Arguments, audio.FilePath, language, outputStem);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                WorkingDirectory = AppLocalPaths.HomeDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start offline ASR process.");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await WaitForExitAsync(process, cancellationToken);
        var stdout = await stdoutTask;
        await stderrTask;

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"本地识别命令失败，退出代码 {process.ExitCode}。");
        }

        var outputTextFile = ExpandTemplate(_options.OutputTextFile, audio.FilePath, language, outputStem);
        if (!string.IsNullOrWhiteSpace(outputTextFile) && File.Exists(outputTextFile))
        {
            return await File.ReadAllTextAsync(outputTextFile, Encoding.UTF8, cancellationToken);
        }

        return stdout;
    }

    private async Task WaitForExitAsync(Process process, CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Process may have already exited between cancellation and kill.
            }

            throw new TimeoutException($"Offline ASR timed out after {timeout.TotalSeconds:0} seconds.");
        }
    }

    private static string ExpandTemplate(string template, string audioPath, string language, string outputStem)
    {
        return PathExpander.Expand(template)
            .Replace("{audioQuoted}", Quote(audioPath), StringComparison.OrdinalIgnoreCase)
            .Replace("{audioPathQuoted}", Quote(audioPath), StringComparison.OrdinalIgnoreCase)
            .Replace("{outputStemQuoted}", Quote(outputStem), StringComparison.OrdinalIgnoreCase)
            .Replace("{audio}", audioPath, StringComparison.OrdinalIgnoreCase)
            .Replace("{audioPath}", audioPath, StringComparison.OrdinalIgnoreCase)
            .Replace("{language}", language, StringComparison.OrdinalIgnoreCase)
            .Replace("{outputStem}", outputStem, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldValidateExecutablePath(string executable)
    {
        return Path.IsPathFullyQualified(executable)
            || executable.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || executable.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string Quote(string value)
    {
        return "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}
