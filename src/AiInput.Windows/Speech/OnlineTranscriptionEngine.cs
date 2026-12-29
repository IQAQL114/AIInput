using System.Net.Http;
using System.Net.Http.Headers;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;

namespace AiInput.Windows.Speech;

public sealed class OnlineTranscriptionEngine : IStreamingTranscriptionEngine
{
    private readonly OnlineTranscriptionOptions _options;
    private readonly HttpClient _httpClient;
    private readonly string _apiKey;

    public OnlineTranscriptionEngine(OnlineTranscriptionOptions options, HttpClient httpClient)
    {
        _options = options;
        _httpClient = httpClient;
        _apiKey = SecretResolver.Resolve(options.ApiKey);
    }

    public string Name => "Online transcription";
    public bool SupportsStreaming => false;

    public async Task<string> TranscribeAsync(AudioCaptureResult audio, string language, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            throw new InvalidOperationException("Online transcription API key is not configured.");
        }

        var endpoint = _options.BaseUrl.TrimEnd('/') + "/audio/transcriptions";
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        await using var stream = File.OpenRead(audio.FilePath);
        using var content = new MultipartFormDataContent();
        using var fileContent = new StreamContent(stream);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(fileContent, "file", Path.GetFileName(audio.FilePath));
        content.Add(new StringContent(_options.Model), "model");
        content.Add(new StringContent("text"), "response_format");
        if (!string.IsNullOrWhiteSpace(language))
        {
            content.Add(new StringContent(language), "language");
        }

        request.Content = content;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.TimeoutSeconds)));
        using var response = await _httpClient.SendAsync(request, timeoutCts.Token);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Online transcription failed: {(int)response.StatusCode}");
        }

        return body;
    }
}
