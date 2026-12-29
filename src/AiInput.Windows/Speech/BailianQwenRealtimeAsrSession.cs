using System.Net.WebSockets;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;

namespace AiInput.Windows.Speech;

/// <summary>
/// 阿里云百炼 Qwen 实时语音识别会话（OpenAI Realtime 风格协议）。
///
/// 走 wss://dashscope.aliyuncs.com/api-ws/v1/realtime?model=qwen3-asr-flash-realtime，
/// 这是纯 ASR 模型（modalities 只有 text，不会生成助手回复）：
///   客户端 → session.update → input_audio_buffer.append（base64 PCM）→ input_audio_buffer.commit
///   服务端 → session.created/updated → input_audio_buffer.speech_started/stopped
///          → conversation.item.input_audio_transcription.text（增量：text 已定 + stash 未定）
///          → conversation.item.input_audio_transcription.completed（整句 transcript）
///
/// 注意：qwen-audio-*-realtime 那几个是「对话式」模型（会自带语音回复），
/// 不适合听写；要选 Qwen 系就用 qwen3-asr-flash-realtime。
///
/// 与 <see cref="BailianRealtimeAsrSession"/>（paraformer 原生协议）的区别：
/// 那边服务端有明确的 task-finished 收尾事件，这边靠「commit 之后安静下来」判断收尾，
/// 所以收尾用的是静默窗口而不是结束事件。
/// </summary>
public sealed class BailianQwenRealtimeAsrSession : IProgressiveTranscriptionSession
{
    private const string DefaultEndpoint = "wss://dashscope.aliyuncs.com/api-ws/v1/realtime";
    private const string DefaultModel = "qwen3-asr-flash-realtime";
    private static readonly TimeSpan QuietWindow = TimeSpan.FromMilliseconds(1200);

    private readonly object _sync = new();
    private readonly BailianAsrOptions _options;
    private readonly PcmAudioFormat _format;
    private readonly string _language;
    private readonly string _apiKey;
    private readonly ClientWebSocket _socket = new();
    private readonly HttpMessageInvoker _httpInvoker;
    private readonly BoundedPcmQueue _pcmChunks;
    private readonly CancellationTokenSource _lifetimeCts;
    private readonly TaskCompletionSource _sessionReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StringBuilder _completedText = new();
    private readonly int _bytesPerSecond;

    private Task? _sendLoop;
    private Task? _receiveLoop;
    private string _currentText = string.Empty;
    private int _completedItems;
    private TimeSpan _audioDuration;
    private DateTimeOffset _lastTranscriptionAt = DateTimeOffset.MinValue;
    private int _completedItemsAtCommit;
    private DateTimeOffset _commitAt = DateTimeOffset.MinValue;
    private Exception? _failure;
    private bool _completed;
    private bool _commitSent;

    private BailianQwenRealtimeAsrSession(
        BailianAsrOptions options,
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

    public static async Task<BailianQwenRealtimeAsrSession> StartAsync(
        BailianAsrOptions options,
        PcmAudioFormat format,
        string language,
        HttpMessageInvoker httpInvoker,
        CancellationToken cancellationToken)
    {
        var session = new BailianQwenRealtimeAsrSession(options, format, language, httpInvoker, cancellationToken);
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
        // 主动提交一次，把还没成段的音频推进识别。
        await SendCommitAsync(cancellationToken);

        // 关闭 VAD 时必须等本次提交之后的定稿。启用 VAD 时，所有分段可能早已定稿。
        while (true)
        {
            await Task.Delay(100, cancellationToken);
            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_failure is not null)
                {
                    throw new InvalidOperationException($"实时识别中断（{_failure.Message}）。", _failure);
                }

                if (_commitAt == DateTimeOffset.MinValue || _completedItems == 0 || _currentText.Length > 0)
                {
                    continue;
                }

                var afterCommit = _completedItems > _completedItemsAtCommit;
                if (!afterCommit && !_options.RealtimeServerVadEnabled)
                {
                    continue;
                }

                // 给紧随定稿而来的尾句留出时间。提交之前的静默不计入等待。
                var lastAt = _lastTranscriptionAt > _commitAt ? _lastTranscriptionAt : _commitAt;
                var window = afterCommit ? TimeSpan.FromMilliseconds(400) : QuietWindow;
                if (DateTimeOffset.UtcNow - lastAt >= window)
                {
                    return _completedText.ToString().Trim();
                }
            }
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
        var baseEndpoint = string.IsNullOrWhiteSpace(_options.RealtimeEndpoint)
            ? DefaultEndpoint
            : _options.RealtimeEndpoint.Trim();
        var model = string.IsNullOrWhiteSpace(_options.RealtimeModel)
            ? DefaultModel
            : _options.RealtimeModel.Trim();
        var endpoint = baseEndpoint.Contains('?', StringComparison.Ordinal)
            ? $"{baseEndpoint}&model={Uri.EscapeDataString(model)}"
            : $"{baseEndpoint}?model={Uri.EscapeDataString(model)}";

        _socket.Options.SetRequestHeader("Authorization", "bearer " + _apiKey);
        _socket.Options.CollectHttpResponseDetails = true;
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
        await SendJsonAsync(BuildSessionUpdate(model), cancellationToken);

        try
        {
            await _sessionReady.Task.WaitAsync(connectTimeout, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException("等待阿里云实时识别会话就绪超时。", ex);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("等待阿里云实时识别 session.updated 时取消。", ex, cancellationToken);
        }

        _sendLoop = SendLoopAsync(_lifetimeCts.Token);
    }

    private string BuildSessionUpdate(string model)
    {
        var session = new Dictionary<string, object?>
        {
            ["input_audio_format"] = "pcm",
            ["sample_rate"] = Math.Max(8000, _format.SampleRate)
        };

        var transcription = new Dictionary<string, object?>();
        var language = NormalizeLanguage(_options.RealtimeLanguageHints, _language);
        if (language.Length > 0)
        {
            transcription["language"] = language;
        }

        session["input_audio_transcription"] = transcription;

        // 关键：默认关掉服务端 VAD。
        // VAD 一开，800ms 静音就把句子定稿，口述时句中的自然停顿会让
        // 断句点落在词中间。
        // 关掉之后整段录音作为单个 item 提交，模型拿到完整上下文，输出与整段模型一致，
        // 而增量文本仍然会流式回来，实时字幕不受影响。
        session["turn_detection"] = _options.RealtimeServerVadEnabled
            ? new Dictionary<string, object?>
            {
                ["type"] = "server_vad",
                ["threshold"] = 0.5,
                ["silence_duration_ms"] = 800
            }
            : null;

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "session.update",
            ["session"] = session
        });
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

                var message = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["type"] = "input_audio_buffer.append",
                    ["audio"] = Convert.ToBase64String(chunk)
                });

                await SendJsonAsync(message, cancellationToken);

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

        var type = root.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
            ? typeElement.GetString() ?? string.Empty
            : string.Empty;

        switch (type)
        {
            case "session.created":
            case "session.updated":
                _sessionReady.TrySetResult();
                return;

            case "conversation.item.input_audio_transcription.text":
                ApplyIncremental(root);
                return;

            case "conversation.item.input_audio_transcription.completed":
                ApplyCompleted(root);
                return;

            case "error":
                Fail(new InvalidOperationException($"阿里云实时识别返回错误：{DescribeError(root)}"));
                return;

            default:
                return;
        }
    }

    private void ApplyIncremental(JsonElement root)
    {
        // text 是这一句已经定下来的部分，stash 是会继续变的尾巴，拼起来才是当前全句。
        var committed = root.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String
            ? textElement.GetString() ?? string.Empty
            : string.Empty;
        var stash = root.TryGetProperty("stash", out var stashElement) && stashElement.ValueKind == JsonValueKind.String
            ? stashElement.GetString() ?? string.Empty
            : string.Empty;

        Publish(committed + stash);
    }

    private void ApplyCompleted(JsonElement root)
    {
        var transcript = root.TryGetProperty("transcript", out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? string.Empty
            : string.Empty;

        lock (_sync)
        {
            _completedText.Append(transcript);
            _currentText = string.Empty;
            _completedItems++;
            _lastTranscriptionAt = DateTimeOffset.UtcNow;
        }

        Publish(string.Empty);
    }

    private void Publish(string currentText)
    {
        string combined;
        int items;
        TimeSpan duration;
        lock (_sync)
        {
            if (currentText.Length > 0)
            {
                _currentText = currentText;
            }

            _lastTranscriptionAt = DateTimeOffset.UtcNow;
            combined = _completedText.ToString() + _currentText;
            items = _completedItems;
            duration = _audioDuration;
        }

        if (combined.Length == 0)
        {
            return;
        }

        TranscriptUpdated?.Invoke(this, new ProgressiveTranscriptionUpdate(combined, items, duration));
    }

    private async Task SendCommitAsync(CancellationToken cancellationToken)
    {
        int completedBeforeSend;
        lock (_sync)
        {
            if (_commitSent)
            {
                return;
            }

            _commitSent = true;
            completedBeforeSend = _completedItems;
        }

        if (_socket.State != WebSocketState.Open)
        {
            throw new InvalidOperationException("实时识别连接已断开，无法提交录音。", _failure);
        }

        await SendJsonAsync(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "input_audio_buffer.commit"
        }), cancellationToken);

        lock (_sync)
        {
            // 发送期间的定稿在 VAD 下可能属于前一句，关闭 VAD 时则可能是本次提交的快速响应。
            _completedItemsAtCommit = _options.RealtimeServerVadEnabled ? _completedItems : completedBeforeSend;
            _commitAt = DateTimeOffset.UtcNow;
        }
    }

    private static string NormalizeLanguage(string configured, string language)
    {
        var first = (configured ?? string.Empty)
            .Split(new[] { ',', ';', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(first))
        {
            return first;
        }

        return language switch
        {
            "zh" or "cn" or "Chinese" or "zh-CN" => "zh",
            "en" or "English" => "en",
            _ => string.Empty
        };
    }

    private static string DescribeError(JsonElement root)
    {
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            var code = error.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String
                ? codeElement.GetString()
                : null;
            if (code is { Length: > 0 and <= 48 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-'))
                return code;
        }

        return "服务端拒绝了请求。";
    }

    private async Task SendJsonAsync(string json, CancellationToken cancellationToken)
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

        _sessionReady.TrySetException(exception);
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
