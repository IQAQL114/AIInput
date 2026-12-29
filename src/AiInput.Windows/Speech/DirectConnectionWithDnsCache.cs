using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace AiInput.Windows.Speech;

/// <summary>
/// Direct connections with a bounded cache of previously connected DNS addresses.
/// Only DNS failures activate the cache. The HTTP URI, Host header and TLS target stay unchanged.
/// </summary>
public sealed class DirectConnectionWithDnsCache
{
    private static readonly TimeSpan MaximumCacheAge = TimeSpan.FromHours(24);
    private static readonly HttpRequestOptionsKey<ConnectionAddress> AddressKey = new("AiInput.DirectConnectionAddress");
    private readonly object _cacheGate = new();
    private readonly string _cachePath;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _dnsTimeout;
    private readonly Dictionary<string, List<CachedAddress>> _cache;
    private readonly Func<Socket, IPEndPoint, CancellationToken, ValueTask> _connect;

    public DirectConnectionWithDnsCache(
        string cachePath,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        TimeSpan? dnsTimeout = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<Socket, IPEndPoint, CancellationToken, ValueTask>? connect = null)
    {
        _cachePath = Path.GetFullPath(cachePath);
        _resolve = resolve ?? Dns.GetHostAddressesAsync;
        _dnsTimeout = dnsTimeout ?? TimeSpan.FromSeconds(2);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _connect = connect ?? ((socket, endpoint, token) => socket.ConnectAsync(endpoint, token));
        _cache = File.Exists(_cachePath)
            ? JsonSerializer.Deserialize<Dictionary<string, List<CachedAddress>>>(File.ReadAllText(_cachePath, Encoding.UTF8))
                ?? throw new InvalidDataException($"DNS 缓存内容为空：{_cachePath}")
            : new Dictionary<string, List<CachedAddress>>(StringComparer.OrdinalIgnoreCase);

        foreach (var entries in _cache.Values)
        {
            foreach (var entry in entries)
            {
                _ = IPAddress.Parse(entry.Address);
            }
        }
    }

    public event EventHandler<string>? StatusChanged;
    public event EventHandler<string>? DiagnosticReported;

    public SocketsHttpHandler CreateHandler() => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectCallback = ConnectAsync,
        PlaintextStreamFilter = (context, _) =>
        {
            // This runs after TLS authentication for HTTPS/WSS. Never promote an address on certificate failure.
            if (context.InitialRequestMessage.Options.TryGetValue(AddressKey, out var address))
            {
                DiagnosticReported?.Invoke(this, $"网络诊断 id={address.ConnectionId} HTTP传输已建立 host={address.Host} ip={address.Address} tls={(context.InitialRequestMessage.RequestUri?.Scheme is "https" or "wss" ? "validated" : "not-used")}");
                if (address.CanCache)
                {
                    Remember(address.Host, address.Address);
                }
                if (address.UsingCache)
                {
                    StatusChanged?.Invoke(this, $"DNS 缓存直连已建立：{address.Host} → {address.Address}");
                }
            }
            return ValueTask.FromResult(context.PlaintextStream);
        }
    };

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host.ToLowerInvariant();
        var connectionId = Guid.NewGuid().ToString("N")[..8];
        var dnsClock = Stopwatch.StartNew();
        DiagnosticReported?.Invoke(this, $"网络诊断 id={connectionId} DNS 开始 host={host}");
        IPAddress[] addresses;
        var usingCache = false;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            dnsCts.CancelAfter(_dnsTimeout);
            try
            {
                addresses = await _resolve(host, dnsCts.Token).WaitAsync(_dnsTimeout, cancellationToken);
                if (addresses.Length == 0)
                {
                    throw new SocketException((int)SocketError.NoData);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is SocketException or TimeoutException or OperationCanceledException)
            {
                dnsCts.Cancel();
                addresses = GetCachedAddresses(host);
                if (addresses.Length == 0)
                {
                    throw new HttpRequestException($"DNS 解析失败，且没有 24 小时内成功连接的缓存 IP：{host}", ex);
                }

                usingCache = true;
                DiagnosticReported?.Invoke(this, $"网络诊断 id={connectionId} DNS 失败 host={host} elapsedMs={dnsClock.ElapsedMilliseconds} reason={ex.GetType().Name}: {ex.Message}");
                StatusChanged?.Invoke(this, $"DNS 解析异常，正在使用本机缓存 IP 直连：{host}（{ex.GetType().Name}）");
            }
        }

        DiagnosticReported?.Invoke(this, $"网络诊断 id={connectionId} 候选 source={(usingCache ? "cache" : "dns")} host={host} elapsedMs={dnsClock.ElapsedMilliseconds} ips={string.Join(",", addresses.Select(address => address.ToString()))}");
        using var dialCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var slots = new SemaphoreSlim(2);
        var failures = new ConcurrentBag<Exception>();
        var winner = new TaskCompletionSource<(Socket Socket, IPAddress Address)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = addresses.Distinct().Select((address, index) => DialAsync(address, index)).ToArray();
        var allAttempts = Task.WhenAll(attempts);
        try
        {
            await Task.WhenAny(winner.Task, allAttempts);
            if (winner.Task.IsCompletedSuccessfully) dialCts.Cancel();
            await allAttempts;
            cancellationToken.ThrowIfCancellationRequested();
            if (winner.Task.IsCompletedSuccessfully)
            {
                var connected = await winner.Task;
                context.InitialRequestMessage.Options.Set(AddressKey,
                    new ConnectionAddress(host, connected.Address, !usingCache && literal is null, usingCache, connectionId));
                return new NetworkStream(connected.Socket, ownsSocket: true);
            }
        }
        catch
        {
            dialCts.Cancel();
            try { await allAttempts; }
            finally { if (winner.Task.IsCompletedSuccessfully) winner.Task.Result.Socket.Dispose(); }
            throw;
        }

        throw new HttpRequestException(
            usingCache ? $"DNS 不可用，缓存 IP 也无法直连：{host}" : $"DNS 已解析，但目标 IP 无法直连：{host}",
            new AggregateException(failures));

        async Task DialAsync(IPAddress address, int index)
        {
            Socket? socket = null;
            var entered = false;
            var clock = new Stopwatch();
            try
            {
                if (index > 0) await Task.Delay(TimeSpan.FromMilliseconds(250 * index), dialCts.Token);
                await slots.WaitAsync(dialCts.Token);
                entered = true;
                clock.Start();
                DiagnosticReported?.Invoke(this, $"网络诊断 id={connectionId} TCP 开始 ip={address}:{context.DnsEndPoint.Port} source={(usingCache ? "cache" : "dns")} timeoutMs=5000");
                socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(dialCts.Token);
                connectCts.CancelAfter(TimeSpan.FromSeconds(5));
                await _connect(socket, new IPEndPoint(address, context.DnsEndPoint.Port), connectCts.Token);
                dialCts.Token.ThrowIfCancellationRequested();
                DiagnosticReported?.Invoke(this, $"网络诊断 id={connectionId} TCP 成功 ip={address}:{context.DnsEndPoint.Port} elapsedMs={clock.ElapsedMilliseconds}");
                if (winner.TrySetResult((socket, address))) socket = null;
            }
            catch (OperationCanceledException) when (dialCts.IsCancellationRequested)
            {
                if (entered) DiagnosticReported?.Invoke(this, $"网络诊断 id={connectionId} TCP 取消 ip={address} elapsedMs={clock.ElapsedMilliseconds} reason={(cancellationToken.IsCancellationRequested ? "caller-cancelled" : "another-ip-connected")}");
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                var error = ex is SocketException socketError ? socketError.SocketErrorCode.ToString() : "TimedOut";
                var nativeError = ex is SocketException native ? native.NativeErrorCode.ToString() : "n/a";
                DiagnosticReported?.Invoke(this, $"网络诊断 id={connectionId} TCP 失败 ip={address}:{context.DnsEndPoint.Port} elapsedMs={clock.ElapsedMilliseconds} error={error} nativeError={nativeError} message={ex.Message}");
                failures.Add(new IOException($"TCP {address}:{context.DnsEndPoint.Port} {error}（{clock.ElapsedMilliseconds}ms）", ex));
            }
            finally
            {
                socket?.Dispose();
                if (entered) slots.Release();
            }
        }
    }

    private IPAddress[] GetCachedAddresses(string host)
    {
        lock (_cacheGate)
        {
            var now = _utcNow();
            return _cache.TryGetValue(host, out var entries)
                ? entries.Where(entry => now >= entry.LastConnectedUtc && now - entry.LastConnectedUtc <= MaximumCacheAge)
                    .Select(entry => IPAddress.Parse(entry.Address)).ToArray()
                : [];
        }
    }

    private void Remember(string host, IPAddress address)
    {
        try
        {
            lock (_cacheGate)
            {
                var now = _utcNow();
                if (!_cache.TryGetValue(host, out var entries))
                {
                    entries = [];
                    _cache.Add(host, entries);
                }

                entries.RemoveAll(entry => entry.Address == address.ToString() || now - entry.LastConnectedUtc > MaximumCacheAge);
                entries.Insert(0, new CachedAddress(address.ToString(), now));
                if (entries.Count > 4)
                {
                    entries.RemoveRange(4, entries.Count - 4);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
                var temporaryPath = _cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_cache), Encoding.UTF8);
                    File.Move(temporaryPath, _cachePath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusChanged?.Invoke(this, $"DNS 缓存保存失败：{ex.Message}");
        }
    }

    private sealed record CachedAddress(string Address, DateTimeOffset LastConnectedUtc);
    private sealed record ConnectionAddress(string Host, IPAddress Address, bool CanCache, bool UsingCache, string ConnectionId);
}
