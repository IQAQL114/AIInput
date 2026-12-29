using System.Net.WebSockets;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;
using AiInput.Windows.Hotword;

namespace AiInput.Windows.Speech;

/// <summary>
/// 阿里云百炼（DashScope）实时语音识别会话 —— 真流式，不是本地切段重发。
///
/// 走 DashScope 原生 WebSocket 事件流：
///   wss://dashscope.aliyuncs.com/api-ws/v1/inference
///   客户端 → run-task（JSON）→ 二进制 PCM 帧（持续）→ finish-task（JSON）
///   服务端 → task-started → result-generated（增量句子，多次）→ task-finished / task-failed
///
/// 与 <see cref="ProgressiveLocalAsrSession"/> 的区别：那边是把录音按停顿切成一段段
/// WAV 再反复调整段识别接口，本质是「假流式」；这里录音还在进行时就把 100ms 的 PCM
/// 小块直接推给服务端，服务端边收边回吐增量文本，所以左上角字幕可以边说边刷。
///
/// 收尾策略：<see cref="CompleteAsync"/> 只在整条链路都正常时返回文本。
/// 一旦中途出过任何错（连接断、task-failed、发送失败），就抛异常让上层回退到
/// 整段识别 —— 录音文件还在，不会白录，也不会只拿到半截文本。
/// </summary>
public sealed class BailianRealtimeAsrSession : IProgressiveTranscriptionSession
{
    private const string DefaultEndpoint = "wss://dashscope.aliyuncs.com/api-ws/v1/inference";
    private const string DefaultRealtimeModel = "paraformer-realtime-v2";

    private readonly object _sync = new();
    private readonly BailianAsrOptions _options;
    private readonly HotwordStore _hotwords;
    private readonly PcmAudioFormat _format;
    private readonly string _language;
    private readonly string _apiKey;
    private readonly ClientWebSocket _socket = new();
    private readonly HttpMessageInvoker _httpInvoker;
    private readonly BoundedPcmQueue _pcmChunks;
    private readonly CancellationTokenSource _lifetimeCts;
    private readonly TaskCompletionSource _taskStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _taskFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StringBuilder _finalized = new();
    private readonly string _taskId = Guid.NewGuid().ToString("N");
    private readonly int _bytesPerSecond;

    private Task? _sendLoop;
    private Task? _receiveLoop;
    private string _partial = string.Empty;
    private int _completedSentences;
    private TimeSpan _audioDuration;
    private Exception? _failure;
    private bool _completed;
    private bool _finishSent;

    private BailianRealtimeAsrSession(
        BailianAsrOptions options,
        HotwordStore hotwords,
        PcmAudioFormat format,
        string language,
        HttpMessageInvoker httpInvoker,
        CancellationToken cancellationToken)
    {
        if (format.BitsPerSample != 16)
        {
            throw new InvalidOperationException($"实时识别只支持 16 位 PCM，当前是 {format.BitsPerSample} 位。");
        }

        if (format.Channels is < 1 or > 2)
        {
            throw new InvalidOperationException($"实时识别只支持单声道或双声道，当前是 {format.Channels} 声道。");
        }

        _options = options;
        _httpInvoker = httpInvoker;
        _hotwords = hotwords;
        _format = format;
        _language = language ?? string.Empty;
        _bytesPerSecond = Math.Max(8000, format.SampleRate) * 2;
        _apiKey = SecretResolver.Resolve(options.ApiKey);
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            throw new InvalidOperationException("百炼语音识别的 API Key 未配置。");
        }

        _pcmChunks = new BoundedPcmQueue(_bytesPerSecond);
        _lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    public event EventHandler<ProgressiveTranscriptionUpdate>? TranscriptUpdated;

    /// <summary>连上服务端并等 task-started；任何一步失败都会抛异常（上层据此回退整段识别）。</summary>
    public static async Task<BailianRealtimeAsrSession> StartAsync(
        BailianAsrOptions options,
        HotwordStore hotwords,
        PcmAudioFormat format,
        string language,
        HttpMessageInvoker httpInvoker,
        CancellationToken cancellationToken)
    {
        var session = new BailianRealtimeAsrSession(options, hotwords, format, language, httpInvoker, cancellationToken);
        try
        {
            await session.ConnectAsync(cancellationToken);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public void AddPcm(byte[] pcmBytes)
    {
        if (pcmBytes.Length == 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_completed)
            {
                throw new InvalidOperationException("实时识别会话已经结束。");
            }

            if (_failure is not null)
            {
                throw new InvalidOperationException("实时识别已经失败。", _failure);
            }

            _pcmChunks.Add(NormalizeChunk(pcmBytes));
        }
    }

    public async Task<string> CompleteAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (!_completed)
            {
                _completed = true;
                _pcmChunks.Complete();
            }

            _pcmChunks.ThrowIfOverflowed();
        }

        var seconds = Math.Max(3, _options.RealtimeFinishTimeoutSeconds);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            if (_sendLoop is not null)
            {
                await _sendLoop.WaitAsync(deadline.Token);
            }

            deadline.Token.ThrowIfCancellationRequested();
            return await FinishAsync(deadline.Token);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested && !_lifetimeCts.IsCancellationRequested)
        {
            _socket.Abort();
            _lifetimeCts.Cancel();
            throw new TimeoutException($"实时识别收尾超时（{seconds} 秒，包含音频发送、提交和结果等待）。", ex);
        }
    }

    private async Task<string> FinishAsync(CancellationToken cancellationToken)
    {
        await SendFinishTaskAsync(cancellationToken);
        await _taskFinished.Task.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (_failure is not null)
            {
                throw new InvalidOperationException(
                    $"实时识别中断（{_failure.Message}），已回退到整段识别。",
                    _failure);
            }

            if (_partial.Length > 0)
            {
                _finalized.Append(_partial);
                _partial = string.Empty;
            }

            return _finalized.ToString().Trim();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (!_completed)
            {
                _completed = true;
                _pcmChunks.Complete();
            }
        }

        _lifetimeCts.Cancel();

        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
            }
        }
        catch
        {
            // 关不干净就强拆，别让退出流程卡住。
            try
            {
                _socket.Abort();
            }
            catch
            {
            }
        }

        foreach (var task in new[] { _sendLoop, _receiveLoop })
        {
            if (task is null)
            {
                continue;
            }

            try
            {
                await task;
            }
            catch
            {
            }
        }

        _socket.Dispose();
        _lifetimeCts.Dispose();
    }

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        var endpoint = string.IsNullOrWhiteSpace(_options.RealtimeEndpoint)
            ? DefaultEndpoint
            : _options.RealtimeEndpoint.Trim();

        _socket.Options.SetRequestHeader("Authorization", "bearer " + _apiKey);
        _socket.Options.CollectHttpResponseDetails = true;
        if (_options.RealtimeDataInspectionEnabled)
        {
            _socket.Options.SetRequestHeader("X-DashScope-DataInspection", "enable");
        }

        _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);

        var connectTimeout = TimeSpan.FromSeconds(Math.Max(3, _options.RealtimeConnectTimeoutSeconds));
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            connectCts.CancelAfter(connectTimeout);
            try
            {
                await _socket.ConnectAsync(new Uri(endpoint), _httpInvoker, connectCts.Token);
            }
            catch (OperationCanceledException ex)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("阿里云实时识别在网络/WebSocket 握手阶段取消。", ex, cancellationToken);
                }

                throw new TimeoutException($"连接阿里云实时识别超时（网络/WebSocket 握手阶段，{connectTimeout.TotalSeconds:F0} 秒）：{endpoint}", ex);
            }
            catch (WebSocketException ex)
            {
                throw ProgressiveConnectionRetry.WebSocketFailure(_socket, ex, endpoint);
            }
        }

        _receiveLoop = ReceiveLoopAsync(_lifetimeCts.Token);
        await SendTextAsync(BuildRunTaskMessage(), cancellationToken);

        try
        {
            await _taskStarted.Task.WaitAsync(connectTimeout, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException("等待阿里云实时识别 task-started 超时。", ex);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("等待阿里云实时识别 task-started 时取消。", ex, cancellationToken);
        }

        _sendLoop = SendLoopAsync(_lifetimeCts.Token);
    }

    private async Task SendLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var chunk in _pcmChunks.ReadAllAsync(cancellationToken))
            {
                if (_socket.State != WebSocketState.Open)
                {
                    throw new InvalidOperationException("实时识别连接已断开。");
                }

                await _socket.SendAsync(
                    new ArraySegment<byte>(chunk),
                    WebSocketMessageType.Binary,
                    true,
                    cancellationToken);

                lock (_sync)
                {
                    _audioDuration += TimeSpan.FromSeconds((double)chunk.Length / _bytesPerSecond);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var frame = new MemoryStream();

        try
        {
            while (!cancellationToken.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                frame.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        Fail(new InvalidOperationException(
                            $"实时识别连接被服务端关闭：{_socket.CloseStatus} {_socket.CloseStatusDescription}"));
                        return;
                    }

                    frame.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                HandleServerMessage(Encoding.UTF8.GetString(frame.GetBuffer(), 0, (int)frame.Length));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void HandleServerMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(text);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return;
        }

        var eventName = string.Empty;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("header", out var header) &&
            header.ValueKind == JsonValueKind.Object &&
            header.TryGetProperty("event", out var eventElement) &&
            eventElement.ValueKind == JsonValueKind.String)
        {
            eventName = eventElement.GetString() ?? string.Empty;
        }

        switch (eventName)
        {
            case "task-started":
                _taskStarted.TrySetResult();
                return;

            case "result-generated":
                ApplyResult(root);
                return;

            case "task-finished":
                _taskFinished.TrySetResult();
                return;

            case "task-failed":
                Fail(new InvalidOperationException($"阿里云实时识别返回 task-failed：{DescribeFailure(root)}"));
                return;

            default:
                return;
        }
    }

    private void ApplyResult(JsonElement root)
    {
        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Object ||
            !output.TryGetProperty("sentence", out var sentence) || sentence.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var text = sentence.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String
            ? textElement.GetString() ?? string.Empty
            : string.Empty;
        var sentenceEnd = sentence.TryGetProperty("sentence_end", out var endElement) &&
                          endElement.ValueKind == JsonValueKind.True;

        string combined;
        int sentences;
        TimeSpan duration;
        lock (_sync)
        {
            if (sentenceEnd)
            {
                _finalized.Append(text);
                _partial = string.Empty;
                _completedSentences++;
            }
            else
            {
                // 未定句的增量结果会不断被替换，不能累加，否则字幕会重复。
                _partial = text;
            }

            combined = _finalized.ToString() + _partial;
            sentences = _completedSentences;
            duration = _audioDuration;
        }

        if (combined.Length == 0)
        {
            return;
        }

        TranscriptUpdated?.Invoke(this, new ProgressiveTranscriptionUpdate(combined, sentences, duration));
    }

    private async Task SendFinishTaskAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_finishSent)
            {
                return;
            }

            _finishSent = true;
        }

        if (_socket.State != WebSocketState.Open)
        {
            throw new InvalidOperationException("实时识别连接已断开，无法提交录音。", _failure);
        }

        var message = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["header"] = new Dictionary<string, object?>
            {
                ["action"] = "finish-task",
                ["task_id"] = _taskId
            },
            ["payload"] = new Dictionary<string, object?>
            {
                ["input"] = new Dictionary<string, object?>()
            }
        });

        try
        {
            await SendTextAsync(message, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fail(ex);
        }
    }

    private string BuildRunTaskMessage()
    {
        var parameters = new Dictionary<string, object?>
        {
            ["format"] = "pcm",
            ["sample_rate"] = Math.Max(8000, _format.SampleRate),
            ["punctuation_prediction_enabled"] = _options.RealtimePunctuationPredictionEnabled,
            ["inverse_text_normalization_enabled"] = _options.RealtimeInverseTextNormalizationEnabled,
            ["disfluency_removal_enabled"] = _options.RealtimeDisfluencyRemovalEnabled,
            ["intermediate_result_enabled"] = _options.RealtimeIntermediateResultEnabled
        };

        var hints = ParseLanguageHints(_options.RealtimeLanguageHints);
        if (hints.Length > 0)
        {
            parameters["language_hints"] = hints;
        }

        // 即时热词：官方支持 Qwen-Audio-3.x-ASR-Flash-Streaming 等模型。
        // 格式是「词 -> 权重」字典；空着就一个字段都不发。
        var vocabulary = _hotwords.BuildVocabulary();
        if (vocabulary.Count > 0)
        {
            parameters["vocabulary"] = vocabulary;
        }

        // 上下文增强走 input.context。注意必须是消息数组：
        // 实测传字符串服务端会先 task-started 再回 CLIENT_ERROR。
        var contextText = _hotwords.BuildStreamingContext();

        var input = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(contextText))
        {
            input["context"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["content"] = new object[]
                    {
                        new Dictionary<string, object?> { ["text"] = contextText }
                    }
                }
            };
        }

        var model = string.IsNullOrWhiteSpace(_options.RealtimeModel)
            ? DefaultRealtimeModel
            : _options.RealtimeModel.Trim();

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["header"] = new Dictionary<string, object?>
            {
                ["action"] = "run-task",
                ["task_id"] = _taskId,
                ["streaming"] = "duplex"
            },
            ["payload"] = new Dictionary<string, object?>
            {
                ["task_group"] = "audio",
                ["task"] = "asr",
                ["function"] = "recognition",
                ["model"] = model,
                ["parameters"] = parameters,
                ["input"] = input
            }
        });
    }

    private string[] ParseLanguageHints(string configured)
    {
        var hints = (configured ?? string.Empty)
            .Split(new[] { ',', ';', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (hints.Length > 0)
        {
            return hints;
        }

        // 配置里没写就退回 profile 的 Language（"zh" / "Chinese" 之类都能用）。
        return _language switch
        {
            "zh" or "cn" or "Chinese" or "zh-CN" => new[] { "zh" },
            "en" or "English" => new[] { "en" },
            "ja" or "Japanese" => new[] { "ja" },
            "ko" or "Korean" => new[] { "ko" },
            "yue" or "Cantonese" => new[] { "yue" },
            _ => Array.Empty<string>()
        };
    }

    private static string DescribeFailure(JsonElement root)
    {
        if (root.TryGetProperty("header", out var header) && header.ValueKind == JsonValueKind.Object)
        {
            var code = header.TryGetProperty("error_code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String
                ? codeElement.GetString()
                : null;
            if (code is { Length: > 0 and <= 48 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-'))
                return code;
        }

        return "服务端拒绝了请求。";
    }

    private async Task SendTextAsync(string json, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await _socket.SendAsync(
            new ArraySegment<byte>(bytes),
            WebSocketMessageType.Text,
            true,
            cancellationToken);
    }

    private void Fail(Exception exception)
    {
        lock (_sync)
        {
            _failure ??= exception;
        }

        _taskStarted.TrySetException(exception);
        _taskFinished.TrySetException(exception);
    }

    /// <summary>服务端只吃单声道 PCM；录音是双声道时在这里平均成单声道。</summary>
    private byte[] NormalizeChunk(byte[] pcmBytes)
    {
        if (_format.Channels <= 1)
        {
            return pcmBytes;
        }

        var channels = _format.Channels;
        var frames = pcmBytes.Length / (2 * channels);
        if (frames == 0)
        {
            return Array.Empty<byte>();
        }

        var mono = new byte[frames * 2];
        for (var frame = 0; frame < frames; frame++)
        {
            var sum = 0;
            for (var channel = 0; channel < channels; channel++)
            {
                var offset = (frame * channels + channel) * 2;
                sum += (short)(pcmBytes[offset] | (pcmBytes[offset + 1] << 8));
            }

            var value = (short)(sum / channels);
            mono[frame * 2] = (byte)(value & 0xFF);
            mono[frame * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }

        return mono;
    }
}
