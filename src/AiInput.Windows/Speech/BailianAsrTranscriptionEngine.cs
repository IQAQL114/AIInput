using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;
using AiInput.Windows.Hotword;

namespace AiInput.Windows.Speech;

/// <summary>
/// 阿里云百炼（DashScope）语音识别引擎。
///
/// 注意：Qwen-Audio-3.0-ASR-Flash 不支持 OpenAI 兼容模式
/// (/compatible-mode/v1/chat/completions 会返回 "format is empty")，
/// 必须走原生 multimodal-generation 接口，并把音频格式放在 parameters.format 里。
/// 音频以 data URI 的 base64 形式内联提交。
/// </summary>
public sealed class BailianAsrTranscriptionEngine : IStreamingTranscriptionEngine, IProgressiveTranscriptionEngine
{
    private readonly BailianAsrOptions _options;
    private readonly HotwordStore _hotwords;
    private readonly HttpClient _httpClient;
    private readonly string _apiKey;

    public BailianAsrTranscriptionEngine(BailianAsrOptions options, HotwordStore hotwords, HttpClient httpClient)
    {
        _options = options;
        _hotwords = hotwords;
        _httpClient = httpClient;
        _apiKey = SecretResolver.Resolve(options.ApiKey);
    }

    public string Name => "阿里云百炼语音识别";

    public bool SupportsStreaming => SupportsProgressiveTranscription;

    public bool SupportsProgressiveTranscription => _options.StreamingEnabled;

    public bool UseStreamingForPreviewOnly => _options.StreamingPreviewOnly;

    // 与会话内部的最低时限一致，避免外层先取消而丢失实际失败原因。
    public int ProgressiveConnectAttempts => Math.Max(1, _options.RealtimeConnectAttempts);

    public TimeSpan ProgressiveConnectTimeout =>
        TimeSpan.FromSeconds(Math.Max(3, _options.RealtimeConnectTimeoutSeconds));

    /// <summary>
    /// 真流式：录音过程中就把 PCM 推给 DashScope 的 WebSocket 实时接口，
    /// 边识别边把增量文本吐给上层（左上角字幕）。
    /// </summary>
    public async Task<IProgressiveTranscriptionSession> StartProgressiveTranscriptionAsync(
        PcmAudioFormat format,
        string language,
        CancellationToken cancellationToken)
    {
        if (!SupportsProgressiveTranscription)
        {
            throw new InvalidOperationException("百炼语音识别的实时流式模式未启用。");
        }

        return _options.RealtimeProtocol.Trim().ToLowerInvariant() switch
        {
            "qwen-realtime" or "qwen" or "openai-realtime" =>
                // qwen3-asr-flash-realtime 不在即时热词支持列表里，不传热词。
                await BailianQwenRealtimeAsrSession.StartAsync(_options, format, language, _httpClient, cancellationToken),
            _ => await BailianRealtimeAsrSession.StartAsync(_options, _hotwords, format, language, _httpClient, cancellationToken)
        };
    }

    /// <summary>整段识别：录音结束后一次性提交，作为流式失败时的兜底。</summary>
    public async Task<string> TranscribeAsync(AudioCaptureResult audio, string language, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            throw new InvalidOperationException("百炼语音识别的 API Key 未配置。");
        }

        var audioBytes = await File.ReadAllBytesAsync(audio.FilePath, cancellationToken);
        var format = string.IsNullOrWhiteSpace(_options.Format) ? "wav" : _options.Format.Trim();
        var dataUri = $"data:audio/{format};base64,{Convert.ToBase64String(audioBytes)}";

        // 上下文增强：非实时走 input.messages，在音频前面加一段说明。
        // 优先用户自定义的 context，否则用词表自动生成。
        var content = new List<object?>();
        var contextText = _hotwords.BuildStreamingContext();
        if (!string.IsNullOrWhiteSpace(contextText))
        {
            content.Add(new Dictionary<string, object?> { ["text"] = contextText });
        }

        content.Add(new Dictionary<string, object?> { ["audio"] = dataUri });

        var parameters = new Dictionary<string, object?> { ["format"] = format };

        // 即时热词：DashScope 要求「词 -> 权重」字典。只有已转正的词，空着就不发这个字段。
        var vocabulary = _hotwords.BuildVocabulary();
        if (vocabulary.Count > 0)
        {
            parameters["vocabulary"] = vocabulary;
        }

        var payload = new Dictionary<string, object?>
        {
            ["model"] = _options.Model,
            ["input"] = new Dictionary<string, object?>
            {
                ["messages"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["role"] = "user",
                        ["content"] = content.ToArray()
                    }
                }
            },
            ["parameters"] = parameters
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, _options.BaseUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        request.Content = new StringContent(
            JsonSerializer.Serialize(payload),
            Encoding.UTF8,
            "application/json");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds)));
        using var response = await _httpClient.SendAsync(request, timeoutCts.Token);
        var body = await response.Content.ReadAsStringAsync(timeoutCts.Token);

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            var message = $"百炼语音识别请求失败，HTTP {status}。";

            if (status is >= 400 and < 500)
            {
                // 请求或音频本身的问题：重试和重启都没有意义。
                throw new AsrInputException(message);
            }

            throw new InvalidOperationException(message);
        }

        return ExtractTranscription(body);
    }

    /// <summary>
    /// 解析 DashScope 的嵌套响应。不同模型/版本的结构略有差异，
    /// 这里递归地把可用的文本片段拼起来：
    /// output.output.sentence.text / output.output.text / output.text / ...
    /// </summary>
    private static string ExtractTranscription(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (root.TryGetProperty("output", out var output))
            {
                if (output.TryGetProperty("output", out var inner))
                {
                    var nested = ExtractTextFrom(inner);
                    if (!string.IsNullOrWhiteSpace(nested))
                    {
                        return nested;
                    }
                }

                var direct = ExtractTextFrom(output);
                if (!string.IsNullOrWhiteSpace(direct))
                {
                    return direct;
                }
            }

            return ExtractTextFrom(root);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"无法解析百炼语音识别响应：{ex.Message}", ex);
        }
    }

    private static string ExtractTextFrom(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
            {
                var builder = new StringBuilder();
                foreach (var item in element.EnumerateArray())
                {
                    builder.Append(ExtractTextFrom(item));
                }

                return builder.ToString();
            }

            case JsonValueKind.Object:
            {
                if (element.TryGetProperty("sentence", out var sentence))
                {
                    var sentenceText = ExtractTextFrom(sentence);
                    if (!string.IsNullOrWhiteSpace(sentenceText))
                    {
                        return sentenceText;
                    }
                }

                if (element.TryGetProperty("transcription", out var transcription))
                {
                    var transcriptionText = ExtractTextFrom(transcription);
                    if (!string.IsNullOrWhiteSpace(transcriptionText))
                    {
                        return transcriptionText;
                    }
                }

                if (element.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                {
                    return text.GetString() ?? string.Empty;
                }

                return string.Empty;
            }

            case JsonValueKind.String:
                return element.GetString() ?? string.Empty;

            default:
                return string.Empty;
        }
    }
}
