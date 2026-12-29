using AiInput.Windows.Configuration;
using NAudio.Wave;

namespace AiInput.Windows.Audio;

public sealed class MicrophoneAudioCapture : IToggleAudioCapture, IPcmAudioChunkSource
{
    private readonly AudioOptions _options;
    private readonly object _sync = new();
    private volatile WaveInEvent? _capture;
    private WaveFileWriter? _writer;
    private TaskCompletionSource? _completion;
    private bool _stopRequested;
    private string _outputPath = string.Empty;
    private DateTimeOffset _startedAt;

    public MicrophoneAudioCapture(AudioOptions options)
    {
        _options = options;
    }

    public string Name => "麦克风录音";

    public bool IsRecording => _capture is not null;

    public PcmAudioFormat PcmFormat => new(
        Math.Max(8000, _options.SampleRate),
        16,
        Math.Clamp(_options.Channels, 1, 2));

    public event EventHandler<PcmAudioChunkEventArgs>? PcmChunkAvailable;
    public event EventHandler<string>? RecordingInterrupted;

    public async Task<AudioCaptureResult> CaptureOnceAsync(CancellationToken cancellationToken)
    {
        await StartAsync(cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _options.MaxSeconds)), cancellationToken);
        return await StopAsync(cancellationToken);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_capture is not null)
            {
                return Task.CompletedTask;
            }

            if (WaveIn.DeviceCount <= 0)
            {
                throw new InvalidOperationException("未检测到可用麦克风。请检查 Windows 麦克风权限和输入设备。");
            }

            var deviceNumber = ResolveDeviceNumber(_options.MicrophoneDeviceNumber);
            _outputPath = Path.Combine(AppLocalPaths.RecordingsDirectory, $"mic-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.wav");
            _startedAt = DateTimeOffset.UtcNow;

            var waveFormat = new WaveFormat(Math.Max(8000, _options.SampleRate), Math.Clamp(_options.Channels, 1, 2));
            var capture = new WaveInEvent();
            try
            {
                capture.DeviceNumber = deviceNumber;
                capture.WaveFormat = waveFormat;
                capture.BufferMilliseconds = 100;
                _writer = new WaveFileWriter(_outputPath, waveFormat);
                _completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _capture = capture;
                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += OnRecordingStopped;
                capture.StartRecording();
            }
            catch
            {
                ReleaseCapture(capture);
                throw;
            }

            return Task.CompletedTask;
        }
    }

    public async Task<AudioCaptureResult> StopAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource completion;
        string outputPath;
        DateTimeOffset startedAt;
        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_capture is null || _completion is null)
            {
                throw new InvalidOperationException("当前没有正在录音的麦克风会话。");
            }

            var capture = _capture;
            completion = _completion;
            outputPath = _outputPath;
            startedAt = _startedAt;
            if (!_stopRequested)
            {
                _stopRequested = true;
                try
                {
                    capture.StopRecording();
                }
                catch
                {
                    ReleaseCapture(capture);
                    throw;
                }
            }
        }

        await completion.Task.WaitAsync(cancellationToken);
        var duration = DateTimeOffset.UtcNow - startedAt;
        if (_options.RetainedRecordingCount > 0) PruneOldRecordings(outputPath);
        return new AudioCaptureResult(outputPath, duration);
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        lock (_sync)
        {
            if (e.BytesRecorded <= 0 || sender is not WaveInEvent capture ||
                !ReferenceEquals(capture, _capture) || _writer is null)
            {
                return;
            }

            _writer.Write(e.Buffer, 0, e.BytesRecorded);
            PcmChunkAvailable?.Invoke(this, new PcmAudioChunkEventArgs(e.Buffer.AsSpan(0, e.BytesRecorded).ToArray()));
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        var error = e.Exception;
        lock (_sync)
        {
            if (sender is not WaveInEvent capture || !ReferenceEquals(capture, _capture))
            {
                return;
            }

            var completion = _completion!;
            var requested = _stopRequested;
            try
            {
                ReleaseCapture(capture);
            }
            catch (Exception ex)
            {
                error = error is null ? ex : new AggregateException(error, ex);
            }

            if (requested)
            {
                if (error is null)
                {
                    completion.TrySetResult();
                }
                else
                {
                    completion.TrySetException(error);
                }

                return;
            }
        }

        RecordingInterrupted?.Invoke(this, error?.Message ?? "麦克风录音意外停止。");
    }

    private void ReleaseCapture(WaveInEvent capture)
    {
        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        var writer = _writer;
        _writer = null;
        _completion = null;
        _stopRequested = false;
        _capture = null;
        try
        {
            capture.Dispose();
        }
        finally
        {
            writer?.Dispose();
        }
    }

    private static int ResolveDeviceNumber(int configured)
    {
        if (configured >= 0 && configured < WaveIn.DeviceCount)
        {
            return configured;
        }

        return 0;
    }

    private void PruneOldRecordings(string currentFilePath)
    {
        var retainedCount = Math.Max(1, _options.RetainedRecordingCount);
        var currentFullPath = Path.GetFullPath(currentFilePath);
        var files = Directory
            .EnumerateFiles(AppLocalPaths.RecordingsDirectory, "mic-*.wav")
            .Select(path => new FileInfo(path))
            .Where(file => file.Length > 0)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ToList();

        PruneEmptyRecordings(currentFullPath);

        foreach (var file in files.Skip(retainedCount))
        {
            if (Path.GetFullPath(file.FullName).Equals(currentFullPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                file.Delete();
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void PruneEmptyRecordings(string currentFullPath)
    {
        foreach (var filePath in Directory.EnumerateFiles(AppLocalPaths.RecordingsDirectory, "mic-*.wav"))
        {
            var file = new FileInfo(filePath);
            if (file.Length > 0 || Path.GetFullPath(file.FullName).Equals(currentFullPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                file.Delete();
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
