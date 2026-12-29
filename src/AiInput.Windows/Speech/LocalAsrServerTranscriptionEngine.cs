using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;

namespace AiInput.Windows.Speech;

public sealed class LocalAsrServerTranscriptionEngine : IStreamingTranscriptionEngine, IProgressiveTranscriptionEngine
{
    private readonly SpeechOptions _speechOptions;
    private readonly HttpClient _httpClient;
    private readonly LocalAsrServerManager _serverManager;

    public LocalAsrServerTranscriptionEngine(SpeechOptions speechOptions, HttpClient httpClient, LocalAsrServerManager serverManager)
    {
        _speechOptions = speechOptions;
        _httpClient = httpClient;
        _serverManager = serverManager;
    }

    public string Name => "本地 ASR 常驻服务";
    public bool SupportsStreaming => SupportsProgressiveTranscription;
    public bool SupportsProgressiveTranscription => _speechOptions.LocalAsrServer.ProgressiveStreamingEnabled;

    // 本地模型就是拿整段录音跑的，切段只是为了避免一次吃太长音频，
    // 不存在「流式比整段差」的问题，所以最终文本直接用流式累积结果。
    public bool UseStreamingForPreviewOnly => false;

    // 本地常驻服务首次启动要加载模型（可能几十秒），不能套云端那种 2 秒丢包超时。
    public int ProgressiveConnectAttempts => 1;

    public TimeSpan ProgressiveConnectTimeout => Timeout.InfiniteTimeSpan;

    public async Task<string> TranscribeAsync(AudioCaptureResult audio, string language, CancellationToken cancellationToken)
    {
        if (_speechOptions.LocalAsrServer.AutoStart)
            await _serverManager.EnsureStartedAsync(_speechOptions, cancellationToken);

        var options = _speechOptions.LocalAsrServer;
        var audioBytes = await File.ReadAllBytesAsync(audio.FilePath, cancellationToken);
        return await TranscribeBytesAsync(audioBytes, Path.GetFileName(audio.FilePath), cancellationToken);
    }

    public async Task<IProgressiveTranscriptionSession> StartProgressiveTranscriptionAsync(
        PcmAudioFormat format,
        string language,
        CancellationToken cancellationToken)
    {
        if (!SupportsProgressiveTranscription)
        {
            throw new InvalidOperationException("当前语音配置未启用渐进识别。");
        }

        if (_speechOptions.LocalAsrServer.AutoStart)
            await _serverManager.EnsureStartedAsync(_speechOptions, cancellationToken);
        return new ProgressiveLocalAsrSession(
            format,
            _speechOptions.LocalAsrServer,
            TranscribeBytesAsync,
            cancellationToken);
    }

    private async Task<string> TranscribeBytesAsync(byte[] audioBytes, string fileName, CancellationToken cancellationToken)
    {
        var options = _speechOptions.LocalAsrServer;
        if (options.AudioPreprocessingEnabled)
        {
            var preprocessing = AsrAudioPreprocessor.ProcessWave(audioBytes, options);
            audioBytes = preprocessing.WaveBytes;
            _serverManager.ReportStatus(
                $"音频预处理：{options.AudioHighPassHz:0}Hz 高通，增益 {preprocessing.AppliedGainDb:+0.0;-0.0;0.0}dB，" +
                $"有效语音 {preprocessing.InputActiveRmsDbfs:0.0} -> {preprocessing.OutputActiveRmsDbfs:0.0}dBFS，" +
                $"限幅 {preprocessing.LimitedSamplePercent:0.000}%");
        }

        try
        {
            return await SendTranscribeRequestAsync(audioBytes, fileName, cancellationToken);
        }
        catch (AsrInputException)
        {
            // The audio itself was rejected (too short, silent, invalid WAV, ...).
            // Restarting the model cannot change that, so surface it immediately
            // instead of burning a full cold start on every stray short clip.
            throw;
        }
        catch (Exception ex) when (_speechOptions.LocalAsrServer.AutoStart && ex is not OperationCanceledException)
        {
            // The resident ASR service may have died or wedged (OOM, a crashed
            // worker, a dropped connection). Restart it once and retry so the user
            // does not get a stuck "transcribing" state for the whole request timeout.
            _serverManager.ReportStatus($"本地 ASR 常驻服务异常（{ex.Message}），正在重启后重试…");
            await _serverManager.StopAsync(cancellationToken);
            await _serverManager.EnsureStartedAsync(_speechOptions, cancellationToken);

            try
            {
                return await SendTranscribeRequestAsync(audioBytes, fileName, cancellationToken);
            }
            catch (AsrInputException)
            {
                throw;
            }
        }
    }

    private async Task<string> SendTranscribeRequestAsync(byte[] audioBytes, string fileName, CancellationToken cancellationToken)
    {
        var options = _speechOptions.LocalAsrServer;

        using var request = new HttpRequestMessage(HttpMethod.Post, LocalAsrServerManager.BuildUri(options, options.TranscribePath));
        using var content = new MultipartFormDataContent();
        using var fileContent = new ByteArrayContent(audioBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        content.Add(fileContent, "file", fileName);
        request.Content = content;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.RequestTimeoutSeconds)));
        using var response = await _httpClient.SendAsync(request, timeoutCts.Token);
        var body = await response.Content.ReadAsStringAsync(timeoutCts.Token);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            if (status is >= 400 and < 500)
            {
                // 4xx means the request/audio was rejected, not that the service is broken.
                throw new AsrInputException($"音频请求被拒绝，HTTP {status}。");
            }

            throw new InvalidOperationException($"本地 ASR 常驻服务识别失败：{status}");
        }

        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("text", out var text) ? text.GetString() ?? string.Empty : string.Empty;
    }

}

/// <summary>
/// 本地 ASR 服务拒绝了上传的音频本身（录音过短、无有效语音、WAV 损坏等）。
/// 重启模型无法解决这类问题，调用方应直接把消息呈现给用户。
/// </summary>
public sealed class AsrInputException : InvalidOperationException
{
    public AsrInputException(string message) : base(message)
    {
    }
}
