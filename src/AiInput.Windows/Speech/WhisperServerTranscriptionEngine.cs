using System.Net.Http;
using System.Net.Http.Headers;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;

namespace AiInput.Windows.Speech;

public sealed class WhisperServerTranscriptionEngine : IStreamingTranscriptionEngine
{
    private readonly SpeechOptions _speechOptions;
    private readonly HttpClient _httpClient;
    private readonly WhisperServerManager _serverManager;

    public WhisperServerTranscriptionEngine(SpeechOptions speechOptions, HttpClient httpClient, WhisperServerManager serverManager)
    {
        _speechOptions = speechOptions;
        _httpClient = httpClient;
        _serverManager = serverManager;
    }

    public string Name => "Whisper 常驻服务";
    public bool SupportsStreaming => false;

    public async Task<string> TranscribeAsync(AudioCaptureResult audio, string language, CancellationToken cancellationToken)
    {
        if (_speechOptions.WhisperServer.AutoStart)
            await _serverManager.EnsureStartedAsync(_speechOptions, cancellationToken);

        var options = _speechOptions.WhisperServer;
        var endpoint = new UriBuilder
        {
            Scheme = "http",
            Host = options.Host,
            Port = options.Port,
            Path = options.InferencePath.TrimStart('/')
        }.Uri;

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        await using var stream = File.OpenRead(audio.FilePath);
        using var content = new MultipartFormDataContent();
        using var fileContent = new StreamContent(stream);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        content.Add(fileContent, "file", Path.GetFileName(audio.FilePath));
        content.Add(new StringContent(options.Temperature.ToString(System.Globalization.CultureInfo.InvariantCulture)), "temperature");
        content.Add(new StringContent(options.TemperatureIncrement.ToString(System.Globalization.CultureInfo.InvariantCulture)), "temperature_inc");
        content.Add(new StringContent(Math.Max(1, options.BeamSize).ToString()), "beam_size");
        content.Add(new StringContent(Math.Max(1, options.BestOf).ToString()), "best_of");
        content.Add(new StringContent(options.SuppressNonSpeech ? "true" : "false"), "suppress_non_speech");
        if (!string.IsNullOrWhiteSpace(options.InitialPrompt))
        {
            content.Add(new StringContent(options.InitialPrompt), "prompt");
        }

        content.Add(new StringContent("text"), "response_format");
        request.Content = content;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.RequestTimeoutSeconds)));
        using var response = await _httpClient.SendAsync(request, timeoutCts.Token);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Whisper 常驻服务识别失败：{(int)response.StatusCode}");
        }

        return body;
    }
}
