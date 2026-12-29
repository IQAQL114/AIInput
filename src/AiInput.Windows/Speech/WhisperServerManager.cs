using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using AiInput.Windows.Configuration;

namespace AiInput.Windows.Speech;

public sealed class WhisperServerManager : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly StringBuilder _recentError = new();
    private Process? _process;
    private string _runningKey = string.Empty;
    private bool _disposed;

    public event EventHandler<string>? StatusChanged;

    public void ReportStatus(string message)
    {
        Report(message);
    }

    public async Task ApplySpeechOptionsAsync(SpeechOptions options, CancellationToken cancellationToken)
    {
        if (!IsWhisperServerProfile(options) || !options.WhisperServer.AutoStart)
        {
            await StopAsync(cancellationToken);
            return;
        }

        await EnsureStartedAsync(options, cancellationToken);
    }

    public async Task EnsureStartedAsync(SpeechOptions options, CancellationToken cancellationToken)
    {
        if (!IsWhisperServerProfile(options))
        {
            return;
        }

        var serverOptions = options.WhisperServer;
        var key = BuildKey(options);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            if (IsRunning() && string.Equals(_runningKey, key, StringComparison.Ordinal))
            {
                return;
            }

            StopProcess();
            ValidateServerFiles(serverOptions);
            StartProcess(options, key);
        }
        finally
        {
            _gate.Release();
        }

        await WaitForPortAsync(serverOptions, cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            StopProcess();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopProcess();
        _gate.Dispose();
    }

    private void StartProcess(SpeechOptions options, string key)
    {
        var serverOptions = options.WhisperServer;
        var executable = PathExpander.Expand(serverOptions.ExecutablePath);
        var arguments = ExpandTemplate(serverOptions.Arguments, options.Language, serverOptions);
        _recentError.Clear();

        Report("正在启动本地 ASR 常驻服务，首次加载模型会稍慢");
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            },
            EnableRaisingEvents = true
        };

        process.Exited += (_, _) =>
        {
            if (!_disposed)
            {
                Report($"本地 ASR 常驻服务已退出，退出码：{process.ExitCode}");
            }
        };

        if (!process.Start())
        {
            throw new InvalidOperationException("本地 ASR 常驻服务启动失败。");
        }

        _process = process;
        _runningKey = key;
        _ = DrainAsync(process.StandardOutput);
        _ = DrainAsync(process.StandardError, captureError: true);
    }

    private async Task WaitForPortAsync(WhisperServerOptions options, CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(1, options.StartupTimeoutSeconds));
        var deadline = DateTimeOffset.UtcNow + timeout;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var process = _process;
            if (process is not null && process.HasExited)
            {
                throw new InvalidOperationException($"本地 ASR 常驻服务启动后立即退出：{GetRecentError()}");
            }

            try
            {
                using var client = new TcpClient();
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probeCts.CancelAfter(TimeSpan.FromMilliseconds(800));
                await client.ConnectAsync(options.Host, options.Port, probeCts.Token);
                Report($"本地 ASR 常驻服务已就绪：{options.Host}:{options.Port}");
                return;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
            catch (SocketException)
            {
            }

            await Task.Delay(300, cancellationToken);
        }

        throw new TimeoutException($"本地 ASR 常驻服务启动超时：{options.Host}:{options.Port}。{GetRecentError()}");
    }

    private async Task DrainAsync(StreamReader reader, bool captureError = false)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                if (captureError && !string.IsNullOrWhiteSpace(line))
                {
                    lock (_recentError)
                    {
                        _recentError.AppendLine(line);
                        if (_recentError.Length > 4000)
                        {
                            _recentError.Remove(0, _recentError.Length - 4000);
                        }
                    }
                }
            }
        }
        catch
        {
            // Process streams can close while the app is shutting down.
        }
    }

    private void StopProcess()
    {
        var process = _process;
        _process = null;
        _runningKey = string.Empty;

        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                Report("正在停止本地 ASR 常驻服务");
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch
        {
            // Best-effort cleanup on exit or profile switch.
        }
        finally
        {
            process.Dispose();
        }
    }

    private bool IsRunning()
    {
        return _process is { HasExited: false };
    }

    private string GetRecentError()
    {
        lock (_recentError)
        {
            return _recentError.Length == 0 ? "没有更多错误输出。" : _recentError.ToString().Trim();
        }
    }

    private void Report(string message)
    {
        StatusChanged?.Invoke(this, message);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(WhisperServerManager));
        }
    }

    private static bool IsWhisperServerProfile(SpeechOptions options)
    {
        return options.Provider.Equals("whisper-server", StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateServerFiles(WhisperServerOptions options)
    {
        var executable = PathExpander.Expand(options.ExecutablePath);
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
        {
            throw new FileNotFoundException($"本地 ASR 服务程序不存在：{executable}。请检查识别模型配置里的路径。", executable);
        }

        var model = PathExpander.Expand(options.ModelPath);
        if (string.IsNullOrWhiteSpace(model) || !File.Exists(model))
        {
            throw new FileNotFoundException($"本地 ASR 模型不存在：{model}。请检查识别模型配置里的路径。", model);
        }

        foreach (var requiredFile in options.RequiredFiles)
        {
            var path = PathExpander.Expand(requiredFile);
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"本地 ASR 依赖文件不存在：{path}。请检查识别模型配置里的路径。", path);
            }
        }
    }

    private static string BuildKey(SpeechOptions options)
    {
        var serverOptions = options.WhisperServer;
        return string.Join("|",
            PathExpander.Expand(serverOptions.ExecutablePath),
            PathExpander.Expand(serverOptions.ModelPath),
            serverOptions.Host,
            serverOptions.Port,
            serverOptions.Arguments,
            serverOptions.InferencePath,
            serverOptions.InitialPrompt,
            serverOptions.BeamSize,
            serverOptions.BestOf,
            serverOptions.Temperature,
            serverOptions.TemperatureIncrement,
            serverOptions.SuppressNonSpeech,
            options.Language);
    }

    private static string ExpandTemplate(string template, string language, WhisperServerOptions options)
    {
        return PathExpander.Expand(template)
            .Replace("{model}", PathExpander.Expand(options.ModelPath), StringComparison.OrdinalIgnoreCase)
            .Replace("{modelQuoted}", Quote(PathExpander.Expand(options.ModelPath)), StringComparison.OrdinalIgnoreCase)
            .Replace("{host}", options.Host, StringComparison.OrdinalIgnoreCase)
            .Replace("{port}", options.Port.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{language}", language, StringComparison.OrdinalIgnoreCase);
    }

    private static string Quote(string value)
    {
        return "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}
