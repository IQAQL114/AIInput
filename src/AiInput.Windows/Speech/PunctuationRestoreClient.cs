using System.Net.Http;
using System.Text;
using System.Text.Json;
using AiInput.Windows.Configuration;

namespace AiInput.Windows.Speech;

public sealed class PunctuationRestoreClient
{
    private readonly PunctuationRestoreOptions _options;
    private readonly HttpClient _httpClient;

    public PunctuationRestoreClient(PunctuationRestoreOptions options, HttpClient httpClient)
    {
        _options = options;
        _httpClient = httpClient;
    }

    public bool IsEnabled => _options.Enabled && !string.IsNullOrWhiteSpace(_options.BaseUrl);

    public async Task<string> RestoreAsync(string text, CancellationToken cancellationToken)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        var endpoint = _options.BaseUrl.TrimEnd('/') + "/punctuate";
        var payload = JsonSerializer.Serialize(new { text });
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds)));

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (
            timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"标点恢复服务超时（{_options.TimeoutSeconds}s）");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"标点恢复服务失败：{(int)response.StatusCode}");
            }

            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("text", out var textProperty) &&
                textProperty.ValueKind == JsonValueKind.String)
            {
                var restored = textProperty.GetString() ?? string.Empty;
                return string.IsNullOrWhiteSpace(restored) ? text : restored.Trim();
            }
        }

        return text;
    }
}
