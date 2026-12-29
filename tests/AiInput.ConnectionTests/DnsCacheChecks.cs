using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using AiInput.Windows.Audio;
using AiInput.Windows.Configuration;
using AiInput.Windows.Hotword;
using AiInput.Windows.Speech;

static class DnsCacheChecks
{
    public static async Task RunAsync(Action<bool, string> check, string home)
    {
        var cachePath = Path.Combine(home, "verified-dns.json");
        var now = DateTimeOffset.UtcNow;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=bailian.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("bailian.test");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var generatedCertificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        // Schannel needs an imported key rather than CreateSelfSigned's ephemeral key.
        using var certificate = new X509Certificate2(generatedCertificate.Export(X509ContentType.Pfx));
        var receivedHeaders = new List<string>();
        await using var server = new LoopbackServer(async (client, _, token) =>
        {
            using var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
            var headers = await LoopbackServer.ReadHeadersAsync(tls, token);
            lock (receivedHeaders) receivedHeaders.Add(headers);
            var status = headers.StartsWith("GET /unauthorized ") ? "401 Unauthorized" : "200 OK";
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"), token);
        });
        var uri = new Uri($"https://bailian.test:{new Uri(server.Endpoint).Port}/test");

        HttpClient Client(DirectConnectionWithDnsCache connection)
        {
            var handler = connection.CreateHandler();
            check(!handler.UseProxy && handler.SslOptions.RemoteCertificateValidationCallback is null,
                "direct cache transport disables proxies and keeps native certificate validation");
            var trust = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck
            };
            trust.CustomTrustStore.Add(certificate);
            handler.SslOptions.CertificateChainPolicy = trust;
            return new HttpClient(handler);
        }

        using (var client = Client(new(cachePath, (_, _) => Task.FromResult(new[] { IPAddress.Loopback }))))
        {
            using var response = await client.GetAsync(uri);
            check(response.IsSuccessStatusCode && File.Exists(cachePath), "successful DNS and TLS persist a usable IP cache");
        }

        Task<IPAddress[]> BrokenDns(string _, CancellationToken __) =>
            Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
        var recovery = new DirectConnectionWithDnsCache(cachePath, BrokenDns);
        var statuses = new List<string>();
        recovery.StatusChanged += (_, message) => statuses.Add(message);
        var cacheBeforeRecovery = await File.ReadAllTextAsync(cachePath);
        using (var client = Client(recovery))
        {
            using var response = await client.GetAsync(uri);
            check(response.IsSuccessStatusCode && statuses.Any(x => x.Contains("缓存直连已建立")),
                "a fresh client survives HostNotFound using the persisted IP cache over valid TLS");
            check(receivedHeaders.Last().Contains("Host: bailian.test:"), "cached IP keeps the original Host header and TLS server name");
        }
        check(await File.ReadAllTextAsync(cachePath) == cacheBeforeRecovery,
            "using cached IPs does not extend their 24h validity");

        var slowDns = new DirectConnectionWithDnsCache(cachePath, async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [];
        }, dnsTimeout: TimeSpan.FromMilliseconds(100));
        using (var client = Client(slowDns))
        {
            var timer = Stopwatch.StartNew();
            using var response = await client.GetAsync(uri);
            check(response.IsSuccessStatusCode && timer.ElapsedMilliseconds is >= 90 and < 2500,
                "DNS timeout switches to cached IP within its own budget");
        }

        var connectionsBefore = server.Connections;
        using (var client = Client(new(cachePath, BrokenDns, utcNow: () => now.AddHours(25))))
        {
            try { using var response = await client.GetAsync(uri); throw new Exception("Expired cache was used"); }
            catch (HttpRequestException) { }
            check(server.Connections == connectionsBefore, "expired cached IPs are never used");
        }
        using (var client = Client(new(Path.Combine(home, "empty-cache.json"), BrokenDns)))
        {
            try { using var response = await client.GetAsync(uri); throw new Exception("Cold DNS failure was hidden"); }
            catch (HttpRequestException) { }
            check(server.Connections == connectionsBefore, "DNS failure with no verified cache reports failure without invented IPs");
        }

        using (var client = Client(new(cachePath, async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [];
        })))
        {
            using var cancelled = new CancellationTokenSource(25);
            try { using var response = await client.GetAsync(uri, cancelled.Token); throw new Exception("Caller cancellation was ignored"); }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
            check(server.Connections == connectionsBefore, "caller cancellation never activates the cached route");
        }

        var badCertificateCache = Path.Combine(home, "bad-certificate-cache.json");
        using (var client = Client(new(badCertificateCache, (_, _) => Task.FromResult(new[] { IPAddress.Loopback }))))
        {
            var mismatch = new Uri($"https://wrong.test:{uri.Port}/test");
            try { using var response = await client.GetAsync(mismatch); throw new Exception("Certificate name mismatch was accepted"); }
            catch (HttpRequestException) { }
            check(!File.Exists(badCertificateCache), "certificate name mismatch is rejected and cannot promote an IP to the cache");
        }

        var raceCache = Path.Combine(home, "racing-cache.json");
        var raceSeed = JsonNode.Parse(cacheBeforeRecovery)!;
        var blocked = raceSeed["bailian.test"]![0]!.DeepClone();
        blocked["Address"] = "127.0.0.2";
        raceSeed["bailian.test"]!.AsArray().Insert(0, blocked);
        await File.WriteAllTextAsync(raceCache, raceSeed.ToJsonString());
        var blockedCancelled = false;
        var racing = new DirectConnectionWithDnsCache(raceCache, BrokenDns, connect: async (socket, endpoint, token) =>
        {
            if (endpoint.Address.ToString() == "127.0.0.2")
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { blockedCancelled = token.IsCancellationRequested; }
            }
            else await socket.ConnectAsync(endpoint, token);
        });
        var raceDiagnostics = new List<string>();
        racing.DiagnosticReported += (_, message) => { lock (raceDiagnostics) raceDiagnostics.Add(message); };
        using (var client = Client(racing))
        {
            using var deadline = new CancellationTokenSource(3000);
            var timer = Stopwatch.StartNew();
            var requestCount = receivedHeaders.Count;
            using var response = await client.GetAsync(uri, deadline.Token);
            check(response.IsSuccessStatusCode && timer.ElapsedMilliseconds < 1500 && blockedCancelled,
                "an unresponsive first cached IP cannot hold up a working second IP; the losing attempt is cancelled");
            check(receivedHeaders.Count == requestCount + 1 && raceDiagnostics.Any(x => x.Contains("TCP 开始 ip=127.0.0.2")) &&
                raceDiagnostics.Any(x => x.Contains("TCP 成功 ip=127.0.0.1")),
                "racing IPs makes only one HTTP request and records each candidate separately");
        }

        var activeDials = 0;
        var maximumDials = 0;
        var dialCount = 0;
        var dialGate = new object();
        var bounded = new DirectConnectionWithDnsCache(Path.Combine(home, "bounded-cache.json"),
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("127.0.0.2"), IPAddress.Parse("127.0.0.3"), IPAddress.Loopback }),
            connect: async (socket, endpoint, token) =>
            {
                lock (dialGate) { activeDials++; dialCount++; maximumDials = Math.Max(maximumDials, activeDials); }
                try
                {
                    if (endpoint.Address.ToString() == "127.0.0.2")
                    {
                        await Task.Delay(700, token);
                        throw new SocketException((int)SocketError.TimedOut);
                    }
                    if (endpoint.Address.ToString() == "127.0.0.3") await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    else await socket.ConnectAsync(endpoint, token);
                }
                finally { lock (dialGate) activeDials--; }
            });
        using (var client = Client(bounded))
        {
            using var deadline = new CancellationTokenSource(3000);
            using var response = await client.GetAsync(uri, deadline.Token);
            check(response.IsSuccessStatusCode && maximumDials == 2 && dialCount == 3 && activeDials == 0,
                "no more than two candidate IPs connect at once and all losing attempts finish");
        }

        var refusedDiagnostics = new List<string>();
        var refused = new DirectConnectionWithDnsCache(Path.Combine(home, "refused-cache.json"),
            (_, _) => Task.FromResult(new[] { IPAddress.Loopback, IPAddress.Parse("127.0.0.2") }),
            connect: (_, _, _) => ValueTask.FromException(new SocketException((int)SocketError.ConnectionRefused)));
        refused.DiagnosticReported += (_, message) => { lock (refusedDiagnostics) refusedDiagnostics.Add(message); };
        using (var client = Client(refused))
        {
            try { using var response = await client.GetAsync(uri); throw new Exception("Refused connections were hidden"); }
            catch (HttpRequestException) { }
            check(refusedDiagnostics.Count(x => x.Contains("TCP 失败") && x.Contains("error=ConnectionRefused") && x.Contains("nativeError=")) == 2,
                "failed candidates retain per-IP socket codes, native codes and durations");
        }

        var healthy = new DirectConnectionWithDnsCache(cachePath, (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
        var healthyEvents = new List<string>();
        healthy.StatusChanged += (_, message) => healthyEvents.Add(message);
        using (var client = Client(healthy))
        {
            using var response = await client.GetAsync(new Uri(uri, "/unauthorized"));
            check(response.StatusCode == HttpStatusCode.Unauthorized && healthyEvents.Count == 0,
                "HTTP authentication errors do not activate cached IP fallback");
        }

        foreach (var protocol in new[] { "dashscope-native", "qwen-realtime" })
        {
            await using var wsServer = new LoopbackServer(async (client, _, token) =>
            {
                using var socket = await LoopbackServer.UpgradeAsync(client, token);
                await LoopbackServer.ReceiveTextAsync(socket, token);
                if (protocol == "dashscope-native")
                {
                    await LoopbackServer.SendAsync(socket, "{\"header\":{\"event\":\"task-started\"}}", token);
                    await LoopbackServer.FinishNativeTaskAsync(socket, token);
                }
                else
                {
                    await LoopbackServer.SendAsync(socket, "{\"type\":\"session.updated\"}", token);
                    while (await LoopbackServer.ReceiveTextAsync(socket, token) is { } text)
                    {
                        if (text.Contains("input_audio_buffer.commit"))
                            await LoopbackServer.SendAsync(socket, "{\"type\":\"conversation.item.input_audio_transcription.completed\",\"transcript\":\"连接回归测试。\"}", token);
                    }
                }
            });
            using var client = new HttpClient(new DirectConnectionWithDnsCache(cachePath, BrokenDns).CreateHandler());
            var options = new BailianAsrOptions
            {
                ApiKey = SecretResolver.Protect("test-only"), StreamingEnabled = true, RealtimeProtocol = protocol,
                RealtimeEndpoint = $"ws://bailian.test:{new Uri(wsServer.Endpoint).Port}/asr",
                RealtimeModel = "test-model", RealtimeConnectTimeoutSeconds = 3
            };
            var engine = new BailianAsrTranscriptionEngine(options, new HotwordStore(Path.Combine(home, "private", "hotwords.json")), client);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await using var session = await engine.StartProgressiveTranscriptionAsync(new PcmAudioFormat(16000, 16, 1), "zh", deadline.Token);
            session.AddPcm(new byte[3200]);
            var transcript = await session.CompleteAsync(deadline.Token);
            check(transcript == "连接回归测试。", protocol + " WebSocket uses the shared direct IP cache and completes transcription during DNS failure");
        }
    }
}
