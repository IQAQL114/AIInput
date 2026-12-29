using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;

namespace AiInput.Windows.Speech;

/// <summary>
/// DeepSeek 官方语音识别（整段，非流式）。
/// POST {BaseUrl}/v1/tools/asr，multipart 的 file 字段，返回 {"text": "..."}。
/// 限制：16 位 PCM WAV / Ogg Opus，单文件 ≤8 MiB、≤120 秒；没有语种参数，服务端自动识别。
/// </summary>
public sealed class DeepSeekAsrTranscriptionEngine : ITranscriptionEngine
{
    private const long MaxFileBytes = 8L * 1024 * 1024;
    private static readonly TimeSpan MaxAudioDuration = TimeSpan.FromSeconds(120);

    private readonly DeepSeekAsrOptions _options;
    private readonly HttpClient _httpClient;
    private readonly string _apiKey;

    public DeepSeekAsrTranscriptionEngine(DeepSeekAsrOptions options, HttpClient httpClient)
    {
        _options = options;
        _httpClient = httpClient;
        _apiKey = SecretResolver.Resolve(options.ApiKey);
    }

    public string Name => "DeepSeek ASR";

    public async Task<string> TranscribeAsync(AudioCaptureResult audio, string language, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            throw new InvalidOperationException("DeepSeek ASR 的 API Key 未配置。");
        }

        if (!File.Exists(audio.FilePath))
        {
            throw new InvalidOperationException($"录音文件不存在：{audio.FilePath}");
        }

        var fileInfo = new FileInfo(audio.FilePath);
        if (fileInfo.Length > MaxFileBytes)
        {
            throw new InvalidOperationException(
                $"DeepSeek ASR 单文件上限 8 MiB，当前 {fileInfo.Length / 1024.0 / 1024.0:F1} MiB。");
        }

        if (audio.Duration > MaxAudioDuration)
        {
            throw new InvalidOperationException(
                $"DeepSeek ASR 单次最长 120 秒，当前 {audio.Duration.TotalSeconds:F0} 秒。");
        }

        var baseUrl = _options.BaseUrl.TrimEnd('/');
        var endpoint = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? baseUrl + "/tools/asr"
            : baseUrl + "/v1/tools/asr";

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        await using var stream = File.OpenRead(audio.FilePath);
        using var content = new MultipartFormDataContent();
        using var fileContent = new StreamContent(stream);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        content.Add(fileContent, "file", Path.GetFileName(audio.FilePath));
        request.Content = content;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds)));
        using var response = await _httpClient.SendAsync(request, timeoutCts.Token);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(DescribeFailure((int)response.StatusCode));
        }

        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("text", out var textElement) ||
            textElement.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException("DeepSeek ASR 返回内容缺少 text 字段。");
        }

        return (textElement.GetString() ?? string.Empty).Trim();
    }

    private static string DescribeFailure(int statusCode)
    {
        var hint = statusCode switch
        {
            400 => "音频不是 16 位 PCM WAV / Ogg Opus，或缺少 file 字段",
            408 => "上传超时（10 分钟）",
            413 => "文件超过 8 MiB",
            429 => "账号并发请求数超限",
            503 => "服务繁忙",
            504 => "识别超时",
            _ => "未知错误"
        };

        return $"DeepSeek ASR 失败：HTTP {statusCode}（{hint}）";
    }
}
