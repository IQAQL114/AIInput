using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AiInput.Windows.Configuration;
using AiInput.Windows.Context;

namespace AiInput.Windows.Polish;

public sealed class OpenAiCompatibleTextPolisher : ITextPolisher
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly RuntimeSettings _runtimeSettings;
    private readonly ContextCacheOptions _contextOptions;
    private readonly HttpClient _httpClient;

    public OpenAiCompatibleTextPolisher(RuntimeSettings runtimeSettings, ContextCacheOptions contextOptions, HttpClient httpClient)
    {
        _runtimeSettings = runtimeSettings;
        _contextOptions = contextOptions;
        _httpClient = httpClient;
    }

    public string DisabledReason(PolishTaskKind taskKind)
    {
        var options = _runtimeSettings.GetPolishOptions(taskKind);
        if (!options.Enabled) return "此文字模型已停用。";
        if (!options.RequireApiKey) return "";
        try
        {
            return string.IsNullOrWhiteSpace(SecretResolver.Resolve(options.ApiKey))
                ? "请在「润色与省流」中设置此模型的 API 密钥。" : "";
        }
        catch (InvalidDataException ex) { return ex.Message; }
    }

    public event EventHandler<PolishProgressEventArgs>? ProgressChanged;

    public async Task<string> PolishAsync(string text, IReadOnlyList<ContextCacheEntry> context, CancellationToken cancellationToken)
    {
        var options = _runtimeSettings.GetPolishOptions(PolishTaskKind.Polish);
        return await TransformAsync(text, options.SystemPrompt, PolishTaskKind.Polish, context, cancellationToken);
    }

    public async Task<string> TransformAsync(string text, string systemPrompt, IReadOnlyList<ContextCacheEntry> context, CancellationToken cancellationToken)
    {
        return await TransformAsync(text, systemPrompt, PolishTaskKind.Polish, context, cancellationToken);
    }

    public async Task<string> TransformAsync(string text, string systemPrompt, PolishTaskKind taskKind, IReadOnlyList<ContextCacheEntry> context, CancellationToken cancellationToken)
    {
        var options = _runtimeSettings.GetPolishOptions(taskKind);
        options.SystemPrompt = systemPrompt;
        var apiKey = string.IsNullOrEmpty(options.ApiKey) ? "" : SecretResolver.Resolve(options.ApiKey);
        if (!options.Enabled || (options.RequireApiKey && string.IsNullOrWhiteSpace(apiKey)) || string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        var apiFormat = NormalizeApiFormat(options.ApiFormat);
        var endpoint = options.BaseUrl.TrimEnd('/') + (apiFormat == "responses" ? "/responses" : "/chat/completions");
        var payload = BuildPayload(options, text, context, apiFormat, includePromptCacheKey: ShouldSendPromptCacheKey(options));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));

        var result = await SendAsync(endpoint, apiKey, payload, apiFormat, timeoutCts.Token);

        if (!result.IsSuccess && ShouldRetryWithoutPromptCacheKey(payload, result.Body))
        {
            payload = BuildPayload(options, text, context, apiFormat, includePromptCacheKey: false);
            result = await SendAsync(endpoint, apiKey, payload, apiFormat, timeoutCts.Token);
        }

        if (!result.IsSuccess)
        {
            throw new InvalidOperationException($"润色服务请求失败，HTTP {(int)result.StatusCode}");
        }

        var content = payload.ContainsKey("stream")
            ? result.Body
            : ParseNonStreamingContent(result.Body, apiFormat);

        if (string.IsNullOrWhiteSpace(content))
        {
            return text;
        }

        // 离题守卫：模型跑偏时丢弃它的输出，用原文上屏。
        // 只有听写润色开；翻译/省流/解释的输出本就该与输入不同，开了会被误判。
        if (options.DriftGuardEnabled && taskKind == PolishTaskKind.Polish)
        {
            var history = (options.IncludeRecentContext ? context : Array.Empty<ContextCacheEntry>()).Select(e => (e.OutputText ?? string.Empty).Trim())
                .Where(s => s.Length > 0)
                .ToArray();
            var guard = new DriftGuard(text, history);
            var verdict = guard.Finalize(content);
            if (verdict.FellBackToUserText)
            {
                ProgressChanged?.Invoke(this, new PolishProgressEventArgs(
                    "AI 润色离题已忽略（" + verdict.Reason + "），使用原文。"));
                return text;
            }

            content = verdict.Text;
        }

        return content.Trim();
    }

    private async Task<PolishHttpResult> SendAsync(
        string endpoint,
        string apiKey,
        Dictionary<string, object?> payload,
        string apiFormat,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        var isStreaming = payload.ContainsKey("stream");
        var completionOption = isStreaming ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
        using var response = await _httpClient.SendAsync(request, completionOption, cancellationToken);
        var body = isStreaming && response.IsSuccessStatusCode
            ? await ReadStreamingContentAsync(response, apiFormat, cancellationToken)
            : await response.Content.ReadAsStringAsync(cancellationToken);

        return new PolishHttpResult(response.StatusCode, response.IsSuccessStatusCode, body);
    }

    private static string ParseNonStreamingContent(string body, string apiFormat)
    {
        using var document = JsonDocument.Parse(body);
        if (apiFormat == "responses")
        {
            var root = document.RootElement;
            if (root.TryGetProperty("output_text", out var outputText) && outputText.ValueKind == JsonValueKind.String)
            {
                return outputText.GetString() ?? string.Empty;
            }

            var content = new StringBuilder();
            if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in output.EnumerateArray())
                {
                    if (!item.TryGetProperty("type", out var itemType) || itemType.GetString() != "message" ||
                        !item.TryGetProperty("content", out var parts) || parts.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var part in parts.EnumerateArray())
                    {
                        if (part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                        {
                            content.Append(text.GetString());
                        }
                    }
                }
            }

            return content.ToString();
        }

        return document.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? string.Empty;
    }

    private async Task<string> ReadStreamingContentAsync(HttpResponseMessage response, string apiFormat, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var content = new StringBuilder();
        var progress = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            AppendStreamingLine(content, progress, line, apiFormat);
            ReportProgress(progress.ToString());
        }

        return content.ToString();
    }

    private void ReportProgress(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            ProgressChanged?.Invoke(this, new PolishProgressEventArgs(text));
        }
    }

    private static void AppendStreamingLine(StringBuilder contentBuilder, StringBuilder progressBuilder, string line, string apiFormat)
    {
        line = line.Trim();
        if (line.Length == 0 || line.StartsWith(":", StringComparison.Ordinal))
        {
            return;
        }

        if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var data = line[5..].Trim();
        if (data.Equals("[DONE]", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        if (root.TryGetProperty("error", out _))
        {
            throw new InvalidOperationException("润色服务返回流式错误。");
        }

        if (apiFormat == "responses")
        {
            var eventType = root.TryGetProperty("type", out var type) ? type.GetString() : string.Empty;
            if (eventType == "response.output_text.delta" &&
                root.TryGetProperty("delta", out var responseDelta) && responseDelta.ValueKind == JsonValueKind.String)
            {
                var text = responseDelta.GetString();
                contentBuilder.Append(text);
                progressBuilder.Append(text);
            }
            else if (eventType == "response.failed")
            {
                throw new InvalidOperationException("AI polish streaming response failed: " + root);
            }

            return;
        }

        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
        {
            return;
        }

        var choice = choices[0];
        if (!choice.TryGetProperty("delta", out var delta))
        {
            return;
        }

        if (delta.TryGetProperty("reasoning_content", out var reasoningContent) && reasoningContent.ValueKind == JsonValueKind.String)
        {
            progressBuilder.Append(reasoningContent.GetString());
        }

        if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
        {
            var text = content.GetString();
            contentBuilder.Append(text);
            progressBuilder.Append(text);
        }
    }

    private Dictionary<string, object?> BuildPayload(
        PolishOptions options,
        string text,
        IReadOnlyList<ContextCacheEntry> context,
        string apiFormat,
        bool includePromptCacheKey)
    {
        if (apiFormat == "responses")
        {
            return BuildResponsesPayload(options, text, context, includePromptCacheKey);
        }

        var isDeepSeek = IsDeepSeek(options);
        var payload = new Dictionary<string, object?>
        {
            ["model"] = options.Model,
            ["messages"] = new object[]
            {
                new { role = "system", content = BuildSystemPrompt(options) },
                new { role = "user", content = BuildUserPrompt(text, context, options.IncludeRecentContext) }
            }
        };

        if (!isDeepSeekReasonerAlias(options))
        {
            // 润色是逐字改写任务，温度越高越容易"顺手改写"内容。
            // OpenSpeech 的做法是固定 temperature: 0。
            payload["temperature"] = EffectiveTemperature(options);
        }

        if (options.Stream)
        {
            payload["stream"] = true;
            // 让服务端在流末尾回一帧 usage，才能统计真实 token 消耗。
            payload["stream_options"] = new Dictionary<string, object?> { ["include_usage"] = true };
        }

        if (includePromptCacheKey)
        {
            payload["prompt_cache_key"] = options.PromptCacheKey.Trim();
        }

        if (isDeepSeek)
        {
            AddDeepSeekThinking(payload, options);
            if (options.MaxCompletionTokens > 0)
            {
                payload["max_tokens"] = options.MaxCompletionTokens;
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(options.ReasoningEffort))
            {
                payload["reasoning_effort"] = options.ReasoningEffort.Trim();
            }

            if (options.MaxCompletionTokens > 0)
            {
                payload["max_completion_tokens"] = options.MaxCompletionTokens;
            }
        }

        return payload;
    }

    private Dictionary<string, object?> BuildResponsesPayload(
        PolishOptions options,
        string text,
        IReadOnlyList<ContextCacheEntry> context,
        bool includePromptCacheKey)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = options.Model,
            ["instructions"] = BuildSystemPrompt(options),
            ["input"] = BuildUserPrompt(text, context, options.IncludeRecentContext),
            ["temperature"] = EffectiveTemperature(options),
            ["text"] = new Dictionary<string, object?> { ["verbosity"] = "low" }
        };

        if (options.Stream)
        {
            payload["stream"] = true;
        }

        if (options.MaxCompletionTokens > 0)
        {
            payload["max_output_tokens"] = options.MaxCompletionTokens;
        }

        if (!string.IsNullOrWhiteSpace(options.ReasoningEffort))
        {
            payload["reasoning"] = new Dictionary<string, object?>
            {
                ["effort"] = options.ReasoningEffort.Trim(),
                ["summary"] = "none"
            };
        }

        if (includePromptCacheKey)
        {
            payload["prompt_cache_key"] = options.PromptCacheKey.Trim();
        }

        return payload;
    }

    private string BuildSystemPrompt(PolishOptions options)
    {
        if (!options.IncludeRecentContext)
        {
            return options.SystemPrompt.Trim();
        }

        return options.SystemPrompt.Trim() + "\n如果用户提供 recent_context，它只用于保持术语、称呼、上下文连贯和纠正常见误识别；不要续写、总结或复述历史上下文。只润色 current_transcript 中的内容。对不确定的英文、代码、专有名词保持保守，不要猜成中文。";
    }

    private string BuildUserPrompt(string text, IReadOnlyList<ContextCacheEntry> context, bool includeRecentContext)
    {
        if (!includeRecentContext)
        {
            return text.Trim();
        }

        var builder = new StringBuilder();
        var contextText = BuildRecentContext(context);
        if (!string.IsNullOrWhiteSpace(contextText))
        {
            builder.AppendLine("<recent_context>");
            builder.Append(contextText);
            builder.AppendLine("</recent_context>");
            builder.AppendLine();
        }

        builder.AppendLine("<current_transcript>");
        builder.AppendLine(text.Trim());
        builder.AppendLine("</current_transcript>");
        return builder.ToString();
    }

    private string BuildRecentContext(IReadOnlyList<ContextCacheEntry> context)
    {
        if (!_contextOptions.Enabled || context.Count == 0 || _contextOptions.PromptEntries <= 0)
        {
            return string.Empty;
        }

        var maxCharacters = Math.Max(0, _contextOptions.MaxPromptCharacters);
        if (maxCharacters == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var entry in context.TakeLast(_contextOptions.PromptEntries))
        {
            var raw = entry.RawTranscript.Trim();
            var output = entry.OutputText.Trim();
            if (string.IsNullOrWhiteSpace(raw) && string.IsNullOrWhiteSpace(output))
            {
                continue;
            }

            var next = new StringBuilder();
            next.AppendLine($"- time: {entry.CreatedAt:yyyy-MM-dd HH:mm:ss}Z mode: {entry.Mode}");
            if (!string.IsNullOrWhiteSpace(raw))
            {
                next.AppendLine("  raw: " + raw.ReplaceLineEndings(" "));
            }

            if (!string.IsNullOrWhiteSpace(output))
            {
                next.AppendLine("  output: " + output.ReplaceLineEndings(" "));
            }

            if (builder.Length + next.Length > maxCharacters)
            {
                break;
            }

            builder.Append(next);
        }

        return builder.ToString();
    }

    private bool ShouldSendPromptCacheKey(PolishOptions options)
    {
        return !IsDeepSeek(options) && options.SendPromptCacheKey && !string.IsNullOrWhiteSpace(options.PromptCacheKey);
    }

    private static string NormalizeApiFormat(string value)
    {
        value = value.Trim().ToLowerInvariant();
        return value switch
        {
            "" or "chat" or "chat-completions" => "chat-completions",
            "responses" or "openai-responses" => "responses",
            _ => throw new InvalidOperationException($"Unsupported polish API format: {value}")
        };
    }

    /// <summary>
    /// 润色场景固定用 0 温度：逐字改写任务需要确定性，
    /// 非 0 会让模型"顺手优化"，离题守卫也会更难判定。
    /// </summary>
    private static double EffectiveTemperature(PolishOptions options)
    {
        return options.Temperature <= 0 ? 0 : options.Temperature;
    }

    private static void AddDeepSeekThinking(Dictionary<string, object?> payload, PolishOptions options)
    {
        var thinkingType = NormalizeThinkingType(options.ThinkingType);
        var effort = NormalizeDeepSeekReasoningEffort(options.ReasoningEffort);
        if (string.IsNullOrWhiteSpace(thinkingType) && string.IsNullOrWhiteSpace(effort))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(thinkingType))
        {
            // 润色是逐字改写任务，思考只会让它变慢且更容易跑偏。
            // 以前这里默认 "enabled"，导致名为 -fast 的 profile 实际带着
            // reasoning_effort=low 在思考，是「AI 要想很久」的直接原因。
            // 要思考就显式写 ThinkingType: "enabled"。
            thinkingType = "disabled";
        }

        var thinking = new Dictionary<string, object?>
        {
            ["type"] = thinkingType
        };
        if (!thinkingType.Equals("disabled", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(effort))
        {
            thinking["reasoning_effort"] = effort;
        }

        payload["thinking"] = thinking;
    }

    private static string NormalizeThinkingType(string value)
    {
        value = value.Trim().ToLowerInvariant();
        return value switch
        {
            "on" or "true" or "enabled" => "enabled",
            "off" or "false" or "disabled" => "disabled",
            _ => string.Empty
        };
    }

    private static string NormalizeDeepSeekReasoningEffort(string value)
    {
        value = value.Trim().ToLowerInvariant();
        return value switch
        {
            "low" or "medium" or "high" => "high",
            "xhigh" or "max" => "max",
            _ => string.Empty
        };
    }

    private static bool IsDeepSeek(PolishOptions options)
    {
        return options.Provider.Contains("deepseek", StringComparison.OrdinalIgnoreCase)
            || options.BaseUrl.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase)
            || options.Model.StartsWith("deepseek-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool isDeepSeekReasonerAlias(PolishOptions options)
    {
        return IsDeepSeek(options) && options.Model.Equals("deepseek-reasoner", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldRetryWithoutPromptCacheKey(Dictionary<string, object?> payload, string responseBody)
    {
        if (!payload.ContainsKey("prompt_cache_key"))
        {
            return false;
        }

        var lower = responseBody.ToLowerInvariant();
        return lower.Contains("unsupported parameter", StringComparison.Ordinal)
            && lower.Contains("prompt_cache", StringComparison.Ordinal);
    }

    private sealed record PolishHttpResult(System.Net.HttpStatusCode StatusCode, bool IsSuccess, string Body);
}
