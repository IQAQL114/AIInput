using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;
using AiInput.Windows.Context;
using AiInput.Windows.Controllers;
using AiInput.Windows.Hotword;
using AiInput.Windows.Models;
using AiInput.Windows.Polish;
using AiInput.Windows.Speech;
using AiInput.Windows.TextInjection;
using NAudio.Wave;

if (args.Length == 3 && args[0] is "--live" or "--live-dns-failure")
{
    var home = args[1];
    var audioPath = args[2];
    // Explicit opt-in: send one existing recording to the already configured provider.
    Environment.SetEnvironmentVariable("AI_INPUT_HOME", Path.GetFullPath(home));
    var options = AppOptions.Load();
    var speech = options.SpeechProfiles[options.Runtime.SelectedSpeechProfile];
    if (speech.Provider != "bailian-asr") throw new InvalidOperationException("The selected provider is not Bailian.");
    var directConnection = new DirectConnectionWithDnsCache(
        Path.Combine(AppLocalPaths.CacheDirectory, "asr-dns-cache.json"),
        resolve: args[0] == "--live-dns-failure"
            ? (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound))
            : null);
    directConnection.StatusChanged += (_, message) => Console.WriteLine("LIVE " + message);
    directConnection.DiagnosticReported += (_, message) => Console.WriteLine("LIVE " + message);
    using var liveHttp = new HttpClient(directConnection.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
    var engine = new BailianAsrTranscriptionEngine(speech.BailianAsr, new HotwordStore(), liveHttp);
    using var reader = new WaveFileReader(audioPath);
    var format = new PcmAudioFormat(reader.WaveFormat.SampleRate, reader.WaveFormat.BitsPerSample, reader.WaveFormat.Channels);
    var timer = Stopwatch.StartNew();
    await using var session = await engine.StartProgressiveTranscriptionAsync(format, speech.Language, deadline.Token);
    Console.WriteLine($"LIVE task-started in {timer.ElapsedMilliseconds} ms; model={speech.BailianAsr.RealtimeModel}");
    var buffer = new byte[3200];
    int read;
    while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
    {
        session.AddPcm(buffer[..read]);
        await Task.Delay(100, deadline.Token);
    }
    var transcript = await session.CompleteAsync(deadline.Token);
    if (string.IsNullOrWhiteSpace(transcript)) throw new InvalidOperationException("The live service returned no transcript.");
    Console.WriteLine($"LIVE recognized {reader.TotalTime.TotalSeconds:F1}s audio, {transcript.Length} characters, completed in {timer.ElapsedMilliseconds} ms; transcript omitted.");
    return;
}
if (args.Length != 0) throw new ArgumentException("Usage: no args for local tests; --live or --live-dns-failure <app home> <existing WAV> for one provider test.");

var checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    checks++;
    Console.WriteLine("PASS " + message);
}

var testHome = Path.Combine(Path.GetTempPath(), "asr-connection-tests-" + Guid.NewGuid().ToString("N"));
// This harness never opens a microphone, injects text, or calls an external service.
Environment.SetEnvironmentVariable("AI_INPUT_HOME", testHome);
using var http = new HttpClient();

VoiceInputController Controller(TrackingEngine engine, TestAudio audio, List<string> statuses)
{
    var controller = new VoiceInputController(() => audio, () => new SpeechOptions(), () => engine,
        new PassThroughTextPolisher(), new PunctuationRestoreClient(new(), http),
        new RejectInjector(), new NoOpContextCache(), new AppOptions());
    controller.StatusChanged += (_, message) => statuses.Add(message);
    return controller;
}

TrackingEngine CloudEngine(LoopbackServer server, string protocol = "dashscope-native") => new(
    new BailianAsrTranscriptionEngine(new BailianAsrOptions
    {
        ApiKey = SecretResolver.Protect("test-only"), StreamingEnabled = true, StreamingPreviewOnly = false,
        RealtimeEndpoint = server.Endpoint, RealtimeProtocol = protocol,
        RealtimeModel = "test-model", RealtimeConnectTimeoutSeconds = 2,
        RealtimeConnectAttempts = 3
    }, new HotwordStore(Path.Combine(testHome, "private", "hotwords.json")), http));

Check(!ProgressiveConnectionRetry.IsTransient(new InvalidOperationException("invalid model")), "model errors are not retried");
Check(!ProgressiveConnectionRetry.IsTransient(new HttpRequestException("unauthorized", null, HttpStatusCode.Unauthorized)), "HTTP 401 is not retried");
Check(!ProgressiveConnectionRetry.IsTransient(new HttpRequestException("certificate", new AuthenticationException())), "TLS certificate errors are not retried");
Check(ProgressiveConnectionRetry.IsTransient(new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable)), "HTTP 503 permits a bounded retry");

foreach (var stage in new[] { "handshake", "task-started" })
{
    await using var server = new LoopbackServer(async (client, _, token) =>
    {
        if (stage == "handshake") await Task.Delay(2250, token);
        using var socket = await LoopbackServer.UpgradeAsync(client, token);
        await LoopbackServer.ReceiveTextAsync(socket, token);
        if (stage == "task-started") await Task.Delay(2250, token);
        await LoopbackServer.SendAsync(socket, "{\"header\":{\"event\":\"task-started\"}}", token);
        await LoopbackServer.FinishNativeTaskAsync(socket, token);
    });
    var engine = CloudEngine(server);
    var audio = new TestAudio();
    var statuses = new List<string>();
    Check(engine.ProgressiveConnectTimeout == TimeSpan.FromSeconds(3), "legacy 2s setting has the same 3s floor as the session");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    await Controller(engine, audio, statuses).RunOnceAsync(InputMode.Raw, cancellationToken: deadline.Token);
    Check(audio.IsRecording && engine.Session is not null && server.Connections == 1,
        stage + " taking over 2s starts on the first connection");
    audio.Emit(new byte[3200]);
    var transcript = await engine.Session!.CompleteAsync(deadline.Token);
    Check(transcript == "连接回归测试。", stage + " session still sends audio and receives its final transcript");
    await engine.Session.DisposeAsync();
}

foreach (var protocol in new[] { "dashscope-native", "qwen-realtime" })
{
    await using var server = new LoopbackServer(async (client, _, token) =>
    {
        await LoopbackServer.ReadHeadersAsync(client.GetStream(), token);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token);
    });
    var engine = CloudEngine(server, protocol);
    var statuses = new List<string>();
    await Controller(engine, new TestAudio(), statuses).RunOnceAsync(InputMode.Raw);
    Check(server.Connections == 1 && engine.Attempts == 1, protocol + " HTTP 401 makes only one request");
    Check(statuses.Any(x => x.Contains("HTTP 401") && x.Contains("已尝试 1 次")), protocol + " preserves HTTP status and actual attempt count");
}

await using (var server = new LoopbackServer(async (client, attempt, token) =>
{
    if (attempt == 1)
    {
        await LoopbackServer.ReadHeadersAsync(client.GetStream(), token);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token);
        return;
    }
    using var socket = await LoopbackServer.UpgradeAsync(client, token);
    await LoopbackServer.ReceiveTextAsync(socket, token);
    await LoopbackServer.SendAsync(socket, "{\"header\":{\"event\":\"task-started\"}}", token);
    await LoopbackServer.FinishNativeTaskAsync(socket, token);
}))
{
    var engine = CloudEngine(server);
    var clock = Stopwatch.StartNew();
    await Controller(engine, new TestAudio(), new()).RunOnceAsync(InputMode.Raw);
    Check(server.Connections == 2 && engine.Session is not null && clock.ElapsedMilliseconds >= 500,
        "HTTP 503 recovers after a delayed second request");
    await engine.Session!.DisposeAsync();
}

await using (var server = new LoopbackServer(async (client, _, token) =>
{
    using var socket = await LoopbackServer.UpgradeAsync(client, token);
    await LoopbackServer.ReceiveTextAsync(socket, token);
    await LoopbackServer.SendAsync(socket,
        "{\"header\":{\"event\":\"task-failed\",\"error_code\":\"InvalidParameter\",\"error_message\":\"invalid model\"}}", token);
    await LoopbackServer.ReceiveTextAsync(socket, token);
}))
{
    var engine = CloudEngine(server);
    var statuses = new List<string>();
    await Controller(engine, new TestAudio(), statuses).RunOnceAsync(InputMode.Raw);
    Check(server.Connections == 1 && statuses.Any(x => x.Contains("InvalidParameter")), "task-failed is reported once without reconnecting");
}

{
    var engine = new TrackingEngine(new AlwaysTimeoutEngine());
    var statuses = new List<string>();
    var clock = Stopwatch.StartNew();
    await Controller(engine, new TestAudio(), statuses).RunOnceAsync(InputMode.Raw);
    Check(engine.Attempts == 3 && clock.ElapsedMilliseconds >= 1500, "repeated timeouts stop after three attempts with backoff");
    Check(statuses.Last(x => x.Contains("连接失败")).Contains("已尝试 3 次"), "retry exhaustion reports the true attempt count");
}

{
    var engine = new TrackingEngine(new AlwaysTimeoutEngine());
    var audio = new TestAudio();
    using var cancellation = new CancellationTokenSource(100);
    try { await Controller(engine, audio, new()).RunOnceAsync(InputMode.Raw, cancellationToken: cancellation.Token); }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    Check(engine.Attempts == 1 && !audio.IsRecording, "cancellation during backoff never starts another request or recording");
}

await SettingsChecks.RunAsync(Check, testHome);
await VoiceChecks.RunAsync(Check, testHome, http);
await DnsCacheChecks.RunAsync(Check, testHome);
Console.WriteLine($"{checks} checks passed; no external network, microphone, or text injection used.");

sealed class TrackingEngine(ITranscriptionEngine inner) : ITranscriptionEngine, IProgressiveTranscriptionEngine
{
    private readonly IProgressiveTranscriptionEngine _progressive = (IProgressiveTranscriptionEngine)inner;
    public int Attempts { get; private set; }
    public IProgressiveTranscriptionSession? Session { get; private set; }
    public string Name => inner.Name;
    public bool SupportsProgressiveTranscription => _progressive.SupportsProgressiveTranscription;
    public bool UseStreamingForPreviewOnly => _progressive.UseStreamingForPreviewOnly;
    public int ProgressiveConnectAttempts => _progressive.ProgressiveConnectAttempts;
    public TimeSpan ProgressiveConnectTimeout => _progressive.ProgressiveConnectTimeout;
    public async Task<IProgressiveTranscriptionSession> StartProgressiveTranscriptionAsync(PcmAudioFormat format, string language, CancellationToken token)
    {
        Attempts++;
        return Session = await _progressive.StartProgressiveTranscriptionAsync(format, language, token);
    }
    public Task<string> TranscribeAsync(AudioCaptureResult audio, string language, CancellationToken token) =>
        throw new Exception("Unexpected batch request in connection test");
}

sealed class AlwaysTimeoutEngine : ITranscriptionEngine, IProgressiveTranscriptionEngine
{
    public string Name => "test";
    public bool SupportsProgressiveTranscription => true;
    public bool UseStreamingForPreviewOnly => false;
    public int ProgressiveConnectAttempts => 3;
    public TimeSpan ProgressiveConnectTimeout => TimeSpan.FromSeconds(3);
    public Task<IProgressiveTranscriptionSession> StartProgressiveTranscriptionAsync(PcmAudioFormat format, string language, CancellationToken token) =>
        throw new TimeoutException("test network timeout");
    public Task<string> TranscribeAsync(AudioCaptureResult audio, string language, CancellationToken token) => throw new NotSupportedException();
}

sealed class TestAudio : IToggleAudioCapture, IPcmAudioChunkSource
{
    public string Name => "test audio";
    public bool IsRecording { get; private set; }
    public PcmAudioFormat PcmFormat => new(16000, 16, 1);
    public event EventHandler<PcmAudioChunkEventArgs>? PcmChunkAvailable;
    public void Emit(byte[] bytes) => PcmChunkAvailable?.Invoke(this, new(bytes));
    public Task StartAsync(CancellationToken token) { IsRecording = true; return Task.CompletedTask; }
    public Task<AudioCaptureResult> StopAsync(CancellationToken token) => throw new NotSupportedException();
    public Task<AudioCaptureResult> CaptureOnceAsync(CancellationToken token) => throw new NotSupportedException();
}

sealed class RejectInjector : ITextInjector
{
    public Task<InjectionResult> InsertTextAsync(string text, nint window, CancellationToken token) => throw new Exception("Unexpected text injection in connection test");
}

sealed class LoopbackServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _clients = new();
    private readonly Task _accept;
    public string Endpoint { get; }
    public int Connections { get; private set; }

    public LoopbackServer(Func<TcpClient, int, CancellationToken, Task> handle)
    {
        _listener.Start();
        Endpoint = $"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/asr";
        _accept = AcceptAsync(handle);
    }

    private async Task AcceptAsync(Func<TcpClient, int, CancellationToken, Task> handle)
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var attempt = ++Connections;
                _clients.Add(HandleAsync(client, attempt, handle));
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task HandleAsync(TcpClient client, int attempt, Func<TcpClient, int, CancellationToken, Task> handle)
    {
        using (client)
        {
            try { await handle(client, attempt, _stop.Token); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (WebSocketException) { /* The client aborts after a failed or completed task. */ }
            catch (IOException) { /* The client can close without a WebSocket close handshake. */ }
        }
    }

    public static async Task<string> ReadHeadersAsync(Stream stream, CancellationToken token)
    {
        var bytes = new byte[1];
        var header = new StringBuilder();
        while (header.Length < 16384)
        {
            if (await stream.ReadAsync(bytes, token) == 0) throw new IOException("Missing HTTP headers");
            header.Append((char)bytes[0]);
            if (header.Length >= 4 && header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)) return header.ToString();
        }
        throw new IOException("HTTP headers too large");
    }

    public static async Task<WebSocket> UpgradeAsync(TcpClient client, CancellationToken token)
    {
        var stream = client.GetStream();
        var headers = await ReadHeadersAsync(stream, token);
        var key = headers.Split("\r\n").Single(x => x.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':', 2)[1].Trim();
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n"), token);
        return WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(30));
    }

    public static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[16384];
        using var frame = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", token);
                return null;
            }
            frame.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return result.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(frame.ToArray()) : string.Empty;
    }

    public static Task SendAsync(WebSocket socket, string text, CancellationToken token) =>
        socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, token);

    public static async Task FinishNativeTaskAsync(WebSocket socket, CancellationToken token)
    {
        while (await ReceiveTextAsync(socket, token) is { } text)
        {
            if (text.Length == 0) continue;
            using var message = JsonDocument.Parse(text);
            if (message.RootElement.GetProperty("header").GetProperty("action").GetString() != "finish-task") continue;
            await SendAsync(socket, "{\"header\":{\"event\":\"result-generated\"},\"payload\":{\"output\":{\"sentence\":{\"text\":\"连接回归测试。\",\"sentence_end\":true}}}}", token);
            await SendAsync(socket, "{\"header\":{\"event\":\"task-finished\"}}", token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        await _accept;
        await Task.WhenAll(_clients);
        _stop.Dispose();
    }
}
