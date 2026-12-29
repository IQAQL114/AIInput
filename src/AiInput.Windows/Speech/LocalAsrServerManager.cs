using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AiInput.Windows.Configuration;

namespace AiInput.Windows.Speech;

public sealed class LocalAsrServerManager : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _httpClient;
    private readonly StringBuilder _recentError = new();
    private readonly NativeJobObject _jobObject = new();
    private Process? _process;
    private string _runningKey = string.Empty;
    private bool _disposed;

    public LocalAsrServerManager(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public event EventHandler<string>? StatusChanged;

    public void ReportStatus(string message)
    {
        Report(message);
    }

    public async Task ApplySpeechOptionsAsync(SpeechOptions options, CancellationToken cancellationToken)
    {
        if (!IsLocalServerProfile(options) || !options.LocalAsrServer.AutoStart)
        {
            await StopAsync(cancellationToken);
            return;
        }

        await EnsureStartedAsync(options, cancellationToken);
    }

    public async Task EnsureStartedAsync(SpeechOptions options, CancellationToken cancellationToken)
    {
        if (!IsLocalServerProfile(options))
        {
            return;
        }

        if (!options.LocalAsrServer.AutoStart)
        {
            await StopAsync(cancellationToken);
            await WaitForHealthAsync(options.LocalAsrServer, cancellationToken);
            return;
        }

        var key = BuildKey(options);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            if (!IsRunning() || !string.Equals(_runningKey, key, StringComparison.Ordinal))
            {
                StopProcess();

                // Do not stop a process just because it listens on the configured port.
                var existing = await ProbeExistingServerAsync(options.LocalAsrServer, cancellationToken);
                if (existing == ExistingServerState.Healthy)
                {
                    _runningKey = key;
                    Report($"复用已在运行的本地 ASR 服务：{options.LocalAsrServer.Host}:{options.LocalAsrServer.Port}");
                    return;
                }

                if (existing == ExistingServerState.Unhealthy)
                {
                    throw new InvalidOperationException($"端口 {options.LocalAsrServer.Port} 上的服务不可用或模型不匹配，请检查本地服务或换用其他端口。");
                }

                ValidateServerFiles(options.LocalAsrServer);
                StartProcess(options, key);
            }
        }
        finally
        {
            _gate.Release();
        }

        await WaitForHealthAsync(options.LocalAsrServer, cancellationToken);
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
        _jobObject.Dispose();
        _gate.Dispose();
    }

    private void StartProcess(SpeechOptions options, string key)
    {
        var serverOptions = options.LocalAsrServer;
        var executable = PathExpander.Expand(serverOptions.ExecutablePath);
        var arguments = ExpandTemplate(serverOptions.Arguments, serverOptions);
        var pythonLaunch = ResolvePythonLaunch(executable);
        _recentError.Clear();

        Report($"正在预热本地 ASR 常驻服务：{serverOptions.Provider}");
        var startInfo = new ProcessStartInfo
        {
            FileName = pythonLaunch.ExecutablePath,
            Arguments = arguments,
            WorkingDirectory = AppLocalPaths.HomeDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        ApplyMachineCudaPath(startInfo);
        ApplyPythonVirtualEnvironment(startInfo, pythonLaunch);

        var process = new Process
        {
            StartInfo = startInfo,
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

        // 挂进带 KILL_ON_JOB_CLOSE 的作业对象：AIInput 一旦结束（含被强杀），
        // 这个常驻服务会被内核一并回收，不会变成占着端口和显存的孤儿。
        // 对 python 脚本和 crispasr.exe 都适用。
        if (!_jobObject.TryAssign(process.Handle))
        {
            Report("提示：无法把本地 ASR 服务绑定到作业对象，服务进程可能不会随 AIInput 自动退出。");
        }

        _process = process;
        _runningKey = key;
        _ = DrainAsync(process.StandardOutput);
        _ = DrainAsync(process.StandardError, captureError: true);
    }

    private async Task WaitForHealthAsync(LocalAsrServerOptions options, CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(1, options.StartupTimeoutSeconds));
        var deadline = DateTimeOffset.UtcNow + timeout;
        var healthUri = BuildUri(options, options.HealthPath);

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
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                probeCts.CancelAfter(TimeSpan.FromSeconds(2));
                using var response = await _httpClient.GetAsync(healthUri, probeCts.Token);
                if (response.IsSuccessStatusCode)
                {
                    Report($"本地 ASR 常驻服务已就绪：{options.Host}:{options.Port}");
                    return;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
            catch (HttpRequestException)
            {
            }

            await Task.Delay(500, cancellationToken);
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

    private enum ExistingServerState
    {
        /// <summary>端口空闲，可以正常启动。</summary>
        Free,

        /// <summary>端口上已有一个健康的、可直接复用的服务。</summary>
        Healthy,

        /// <summary>端口被占用但对 health 探测没有正常响应，多半是卡死的孤儿进程。</summary>
        Unhealthy
    }

    /// <summary>
    /// 探测目标端口上是否已经存在本地 ASR 服务。
    /// 连不上 = 端口空闲；能连但非 2xx 或超时 = 有东西卡在那里。
    /// </summary>
    private async Task<ExistingServerState> ProbeExistingServerAsync(LocalAsrServerOptions options, CancellationToken cancellationToken)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(TimeSpan.FromSeconds(3));
            using var response = await _httpClient.GetAsync(BuildUri(options, options.HealthPath), probeCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                return ExistingServerState.Unhealthy;
            }

            // 必须确认端口上的服务跑的就是当前 profile 要的 provider/model，
            // 否则「复用」会把 0.6B 的进程当成 1.7B 用。
            var body = await response.Content.ReadAsStringAsync(probeCts.Token);
            return MatchesRequestedProfile(body, options)
                ? ExistingServerState.Healthy
                : ExistingServerState.Unhealthy;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 端口有人在听，但迟迟不回答 —— 判定为卡死的残留服务。
            return ExistingServerState.Unhealthy;
        }
        catch (HttpRequestException)
        {
            return ExistingServerState.Free;
        }
    }

    /// <summary>
    /// 校验 /health 返回的身份是否与当前 profile 一致（provider 与模型目录名）。
    /// 解析不出来时保守地按「不匹配」处理，宁可重启也不冒用错模型的风险。
    /// </summary>
    private static bool MatchesRequestedProfile(string healthBody, LocalAsrServerOptions options)
    {
        try
        {
            using var document = JsonDocument.Parse(healthBody);
            var root = document.RootElement;

            if (root.TryGetProperty("provider", out var provider) &&
                provider.GetString() is { Length: > 0 } actualProvider &&
                !string.Equals(actualProvider, options.Provider, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (root.TryGetProperty("model", out var model) &&
                model.GetString() is { Length: > 0 } actualModel &&
                !string.IsNullOrWhiteSpace(options.ModelPath))
            {
                var expected = Path.GetFileName(options.ModelPath.TrimEnd('\\', '/'));
                var actual = Path.GetFileName(actualModel.TrimEnd('\\', '/'));
                if (expected.Length > 0 &&
                    !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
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
            throw new ObjectDisposedException(nameof(LocalAsrServerManager));
        }
    }

    private static bool IsLocalServerProfile(SpeechOptions options)
    {
        return options.Provider.Equals("local-asr-server", StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateServerFiles(LocalAsrServerOptions options)
    {
        var executable = PathExpander.Expand(options.ExecutablePath);
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
        {
            throw new FileNotFoundException($"本地 ASR 服务程序不存在：{executable}。请在模型编辑器中检查程序路径。", executable);
        }

        var script = PathExpander.Expand(options.ScriptPath);
        if (!string.IsNullOrWhiteSpace(script) && !File.Exists(script))
        {
            throw new FileNotFoundException($"本地 ASR 服务脚本不存在：{script}。", script);
        }

        var model = PathExpander.Expand(options.ModelPath);
        if (string.IsNullOrWhiteSpace(model) || (!Directory.Exists(model) && !File.Exists(model)))
        {
            throw new FileNotFoundException($"本地 ASR 模型不存在：{model}。请检查识别模型配置里的路径。", model);
        }

        foreach (var requiredFile in options.RequiredFiles)
        {
            var path = PathExpander.Expand(requiredFile);
            if (!File.Exists(path) && !Directory.Exists(path) && !IsSatisfiedByShardedSafetensors(path))
            {
                throw new FileNotFoundException($"本地 ASR 依赖不存在：{path}。", path);
            }
        }
    }

    private static bool IsSatisfiedByShardedSafetensors(string requiredPath)
    {
        if (!requiredPath.EndsWith("model.safetensors", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var modelDirectory = Path.GetDirectoryName(requiredPath);
        if (string.IsNullOrWhiteSpace(modelDirectory) || !Directory.Exists(modelDirectory))
        {
            return false;
        }

        var indexPath = Path.Combine(modelDirectory, "model.safetensors.index.json");
        return File.Exists(indexPath)
            && Directory.EnumerateFiles(modelDirectory, "model-*-of-*.safetensors").Any();
    }

    private static string BuildKey(SpeechOptions options)
    {
        var serverOptions = options.LocalAsrServer;
        return string.Join("|",
            PathExpander.Expand(serverOptions.ExecutablePath),
            PathExpander.Expand(serverOptions.ScriptPath),
            serverOptions.Provider,
            PathExpander.Expand(serverOptions.ModelPath),
            serverOptions.Host,
            serverOptions.Port,
            serverOptions.Arguments,
            serverOptions.Device,
            serverOptions.DType,
            serverOptions.Language);
    }

    private static string ExpandTemplate(string template, LocalAsrServerOptions options)
    {
        return PathExpander.Expand(template)
            .Replace("{script}", PathExpander.Expand(options.ScriptPath), StringComparison.OrdinalIgnoreCase)
            .Replace("{provider}", options.Provider, StringComparison.OrdinalIgnoreCase)
            .Replace("{model}", PathExpander.Expand(options.ModelPath), StringComparison.OrdinalIgnoreCase)
            .Replace("{host}", options.Host, StringComparison.OrdinalIgnoreCase)
            .Replace("{port}", options.Port.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{device}", options.Device, StringComparison.OrdinalIgnoreCase)
            .Replace("{dtype}", options.DType, StringComparison.OrdinalIgnoreCase)
            .Replace("{language}", options.Language, StringComparison.OrdinalIgnoreCase)
            // 服务端据此监控父进程，父进程退出后自我了断，避免产生占用端口/显存的孤儿。
            .Replace("{parentPid}", Environment.ProcessId.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
    }

    private sealed record PythonLaunch(string ExecutablePath, string? VirtualEnvironmentRoot, string? SitePackagesPath, string? ScriptsPath);

    private static PythonLaunch ResolvePythonLaunch(string executable)
    {
        var fileName = Path.GetFileName(executable);
        var scriptsPath = Path.GetDirectoryName(executable);
        var venvRoot = scriptsPath is null ? null : Path.GetDirectoryName(scriptsPath);
        if (!IsPythonExecutable(fileName) || scriptsPath is null || venvRoot is null)
        {
            return new PythonLaunch(executable, null, null, null);
        }

        var pyvenvConfigPath = Path.Combine(venvRoot, "pyvenv.cfg");
        if (!File.Exists(pyvenvConfigPath))
        {
            return new PythonLaunch(executable, null, null, null);
        }

        var realExecutable = File.ReadLines(pyvenvConfigPath)
            .Select(line => line.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2 && parts[0].Equals("executable", StringComparison.OrdinalIgnoreCase))
            .Select(parts => parts[1])
            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(realExecutable) || !File.Exists(realExecutable))
        {
            return new PythonLaunch(executable, null, null, null);
        }

        var sitePackages = Path.Combine(venvRoot, "Lib", "site-packages");
        return new PythonLaunch(realExecutable, venvRoot, Directory.Exists(sitePackages) ? sitePackages : null, scriptsPath);
    }

    private static bool IsPythonExecutable(string fileName)
    {
        return fileName.Equals("python.exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("pythonw.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static void ApplyPythonVirtualEnvironment(ProcessStartInfo startInfo, PythonLaunch launch)
    {
        if (string.IsNullOrWhiteSpace(launch.VirtualEnvironmentRoot))
        {
            return;
        }

        startInfo.Environment["VIRTUAL_ENV"] = launch.VirtualEnvironmentRoot;

        if (!string.IsNullOrWhiteSpace(launch.ScriptsPath))
        {
            var existingPath = startInfo.Environment.TryGetValue("PATH", out var path) ? path : Environment.GetEnvironmentVariable("PATH");
            startInfo.Environment["PATH"] = string.IsNullOrWhiteSpace(existingPath)
                ? launch.ScriptsPath
                : launch.ScriptsPath + Path.PathSeparator + existingPath;
        }

        if (!string.IsNullOrWhiteSpace(launch.SitePackagesPath))
        {
            var existingPythonPath = startInfo.Environment.TryGetValue("PYTHONPATH", out var pythonPath)
                ? pythonPath
                : Environment.GetEnvironmentVariable("PYTHONPATH");
            startInfo.Environment["PYTHONPATH"] = string.IsNullOrWhiteSpace(existingPythonPath)
                ? launch.SitePackagesPath
                : launch.SitePackagesPath + Path.PathSeparator + existingPythonPath;
        }

        startInfo.Environment.Remove("PYTHONHOME");
    }

    private static void ApplyMachineCudaPath(ProcessStartInfo startInfo)
    {
        var cudaPath = Environment.GetEnvironmentVariable("CUDA_PATH", EnvironmentVariableTarget.Machine);
        if (string.IsNullOrWhiteSpace(cudaPath))
        {
            return;
        }

        var cudaBin = Path.Combine(cudaPath, "bin");
        var cudaBinX64 = Path.Combine(cudaBin, "x64");
        var existingPath = startInfo.Environment.TryGetValue("PATH", out var path)
            ? path
            : Environment.GetEnvironmentVariable("PATH");
        var cudaPaths = new[] { cudaBinX64, cudaBin }
            .Where(Directory.Exists);
        startInfo.Environment["CUDA_PATH"] = cudaPath;
        startInfo.Environment["PATH"] = string.Join(Path.PathSeparator, cudaPaths.Append(existingPath ?? string.Empty));
    }

    public static Uri BuildUri(LocalAsrServerOptions options, string path)
    {
        return new UriBuilder
        {
            Scheme = "http",
            Host = options.Host,
            Port = options.Port,
            Path = path.TrimStart('/')
        }.Uri;
    }
}
