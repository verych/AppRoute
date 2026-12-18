using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AppRoute.Contracts;
using AppRoute.Proxy;

namespace AppRoute.Dns;

public sealed record ResolvedPerAppDnsTarget(
    string ScopeKey,
    ProxyDefinition Proxy,
    ProxyCredentials? Credentials,
    DohEndpointDefinition Endpoint);

public sealed class LocalDnsServer : IAsyncDisposable
{
    private const int MaxCacheEntries = 2048;
    private const int MaxConcurrentQueries = 64;

    private readonly record struct DnsCacheKey(string ScopeKey, string QName, ushort QType, ushort QClass);
    private sealed record DnsCacheEntry(byte[] Wire, DateTimeOffset ExpiresUtc);

    private readonly DnsConfiguration config;
    private readonly ProxyDefinition proxy;
    private readonly ProxyCredentials? credentials;
    private readonly DohClient dohClient;
    private readonly bool ownsDohClient;
    private readonly SplitDnsRule[] splitRules;
    private readonly Action<string>? report;
    private readonly Action<Socket, IPAddress>? beforeUpstreamConnect;
    private readonly Func<IPEndPoint, bool, ResolvedPerAppDnsTarget?>? perAppResolver;
    private readonly SemaphoreSlim concurrency = new(MaxConcurrentQueries, MaxConcurrentQueries);
    private readonly ConcurrentDictionary<DnsCacheKey, DnsCacheEntry> cache = new();

    private UdpClient? v4Udp;
    private UdpClient? v6Udp;
    private TcpListener? v4Tcp;
    private TcpListener? v6Tcp;
    private CancellationTokenSource? runCts;
    private Task? loopTask;

    private long totalQueries;
    private long cacheHits;
    private long dohQueries;
    private long splitDnsQueries;
    private long truncatedUdpReplies;
    private long tcpQueries;
    private long failedQueries;
    private long perAppDnsQueries;

    public LocalDnsServer(
        DnsConfiguration config,
        ProxyDefinition proxy,
        ProxyCredentials? credentials,
        DohClient? dohClient = null,
        Action<string>? report = null,
        Action<Socket, IPAddress>? beforeUpstreamConnect = null,
        Func<IPEndPoint, bool, ResolvedPerAppDnsTarget?>? perAppResolver = null)
    {
        this.config = config ?? throw new ArgumentNullException(nameof(config));
        this.proxy = proxy ?? throw new ArgumentNullException(nameof(proxy));
        this.credentials = credentials;
        this.beforeUpstreamConnect = beforeUpstreamConnect;
        this.perAppResolver = perAppResolver;
        ownsDohClient = dohClient is null;
        this.dohClient = dohClient ?? new DohClient(beforeProxyConnect: beforeUpstreamConnect);
        this.report = report;

        if (config.DohEndpoint is null)
            throw new ArgumentException("DoH endpoint is required for LocalDnsServer.", nameof(config));
        DohClient.ValidateEndpoint(config.DohEndpoint);

        splitRules = (config.SplitDnsRules ?? [])
            .Select(r =>
            {
                if (string.IsNullOrWhiteSpace(r.Suffix) || !IPAddress.TryParse(r.ResolverIp, out _) || r.ResolverPort == 0)
                    throw new ArgumentException("Invalid split DNS rule.", nameof(config));
                var normalized = r.Suffix.Trim().TrimStart('.').TrimEnd('.').ToLowerInvariant();
                return r with { Suffix = normalized };
            })
            .OrderByDescending(static r => r.Suffix.Length)
            .ToArray();
    }

    public ushort ListenPort { get; private set; }
    public bool IsRunning => runCts is not null && !runCts.IsCancellationRequested;

    public void Start()
    {
        if (runCts is not null) throw new InvalidOperationException("LocalDnsServer already started.");

        var requestedPort = config.ListenPort;
        v4Udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, requestedPort));
        var boundPort = (ushort)((IPEndPoint)v4Udp.Client.LocalEndPoint!).Port;
        ListenPort = boundPort;

        v4Tcp = new TcpListener(IPAddress.Loopback, boundPort);
        v4Tcp.Start(64);

        try
        {
            v6Udp = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, boundPort));
        }
        catch (SocketException ex)
        {
            report?.Invoke($"DnsIpv6UdpBindSkipped:{ex.SocketErrorCode}");
        }

        try
        {
            v6Tcp = new TcpListener(IPAddress.IPv6Loopback, boundPort);
            v6Tcp.Start(64);
        }
        catch (SocketException ex)
        {
            report?.Invoke($"DnsIpv6TcpBindSkipped:{ex.SocketErrorCode}");
            v6Tcp = null;
        }

        runCts = new CancellationTokenSource();
        var tasks = new List<Task>
        {
            RunUdpLoopAsync(v4Udp, runCts.Token),
            RunTcpLoopAsync(v4Tcp, runCts.Token)
        };
        if (v6Udp is not null) tasks.Add(RunUdpLoopAsync(v6Udp, runCts.Token));
        if (v6Tcp is not null) tasks.Add(RunTcpLoopAsync(v6Tcp, runCts.Token));
        loopTask = Task.WhenAll(tasks);
    }

    public DnsStatsDto GetStats(int wfpDnsGuardFilters, int snapshotCount) => new(
        config.Mode,
        IsRunning,
        ListenPort,
        wfpDnsGuardFilters,
        Interlocked.Read(ref totalQueries),
        Interlocked.Read(ref cacheHits),
        Interlocked.Read(ref dohQueries),
        Interlocked.Read(ref splitDnsQueries),
        Interlocked.Read(ref truncatedUdpReplies),
        Interlocked.Read(ref tcpQueries),
        Interlocked.Read(ref failedQueries),
        snapshotCount,
        Interlocked.Read(ref perAppDnsQueries));

    public async ValueTask DisposeAsync()
    {
        if (runCts is not null)
        {
            runCts.Cancel();
            v4Udp?.Dispose();
            v6Udp?.Dispose();
            v4Tcp?.Stop();
            v6Tcp?.Stop();
            if (loopTask is not null)
            {
                try { await loopTask; } catch { }
            }
            runCts.Dispose();
            runCts = null;
        }
        if (ownsDohClient)
            dohClient.Dispose();
        concurrency.Dispose();
    }

    private async Task RunUdpLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try { received = await udp.ReceiveAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            _ = Task.Run(() => HandleUdpPacketAsync(udp, received, ct), CancellationToken.None);
        }
    }

    private async Task HandleUdpPacketAsync(UdpClient udp, UdpReceiveResult received, CancellationToken ct)
    {
        if (!await concurrency.WaitAsync(0, ct))
        {
            Interlocked.Increment(ref failedQueries);
            await TrySendUdpAsync(udp, received.RemoteEndPoint,
                DnsMessageCodec.BuildErrorResponse(received.Buffer, DnsMessageCodec.RcodeServFail), ct);
            return;
        }
        try
        {
            if (!DnsMessageCodec.TryParseQuery(received.Buffer, out var info))
            {
                Interlocked.Increment(ref failedQueries);
                await TrySendUdpAsync(udp, received.RemoteEndPoint,
                    DnsMessageCodec.BuildErrorResponse(received.Buffer, DnsMessageCodec.RcodeFormErr), ct);
                return;
            }

            var reply = await ResolveAsync(received.Buffer, info, received.RemoteEndPoint, isTcp: false, ct);
            if (reply.Length > info.ClientUdpPayloadSize)
            {
                Interlocked.Increment(ref truncatedUdpReplies);
                reply = DnsMessageCodec.BuildTruncatedResponse(received.Buffer, reply);
            }
            await TrySendUdpAsync(udp, received.RemoteEndPoint, reply, ct);
        }
        catch (OperationCanceledException) { }
        finally
        {
            concurrency.Release();
        }
    }

    private static async Task TrySendUdpAsync(UdpClient udp, IPEndPoint remote, byte[] payload, CancellationToken ct)
    {
        try { await udp.SendAsync(payload, remote, ct); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    private async Task RunTcpLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            _ = Task.Run(() => HandleTcpClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleTcpClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            if (!await concurrency.WaitAsync(0, ct)) return;
            try
            {
                await using var stream = client.GetStream();
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(5));
                var lenBuf = new byte[2];
                await stream.ReadExactlyAsync(lenBuf, readCts.Token);
                var len = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
                if (len < 12) return;

                var query = new byte[len];
                await stream.ReadExactlyAsync(query, readCts.Token);
                Interlocked.Increment(ref tcpQueries);

                byte[] reply;
                if (!DnsMessageCodec.TryParseQuery(query, out var info))
                {
                    Interlocked.Increment(ref failedQueries);
                    reply = DnsMessageCodec.BuildErrorResponse(query, DnsMessageCodec.RcodeFormErr);
                }
                else
                {
                    var remoteEp = client.Client.RemoteEndPoint as IPEndPoint;
                    reply = await ResolveAsync(query, info, remoteEp, isTcp: true, ct);
                }

                var outLen = new byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(outLen, checked((ushort)reply.Length));
                await stream.WriteAsync(outLen, readCts.Token);
                await stream.WriteAsync(reply, readCts.Token);
                await stream.FlushAsync(readCts.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                concurrency.Release();
            }
        }
    }

    private async Task<byte[]> ResolveAsync(byte[] queryWire, DnsQueryInfo info, IPEndPoint? clientEndpoint, bool isTcp, CancellationToken ct)
    {
        Interlocked.Increment(ref totalQueries);
        var perApp = clientEndpoint is not null ? perAppResolver?.Invoke(clientEndpoint, isTcp) : null;
        var scopeKey = perApp?.ScopeKey ?? "global";
        var key = new DnsCacheKey(scopeKey, info.QName, info.QType, info.QClass);
        var now = DateTimeOffset.UtcNow;
        if (cache.TryGetValue(key, out var cached) && cached.ExpiresUtc > now)
        {
            Interlocked.Increment(ref cacheHits);
            return DnsMessageCodec.RewriteTransactionId(cached.Wire, info.TransactionId);
        }

        using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        queryCts.CancelAfter(TimeSpan.FromSeconds(5));

        var split = perApp is null ? MatchSplitRule(info.QName) : null;
        byte[] response;
        try
        {
            if (perApp is not null)
            {
                Interlocked.Increment(ref perAppDnsQueries);
                Interlocked.Increment(ref dohQueries);
                response = await dohClient.QueryAsync(
                    perApp.Proxy,
                    perApp.Credentials,
                    perApp.Endpoint,
                    queryWire,
                    queryCts.Token);
            }
            else if (split is not null)
            {
                Interlocked.Increment(ref splitDnsQueries);
                response = await ForwardSplitDnsAsync(split, queryWire, queryCts.Token);
            }
            else
            {
                Interlocked.Increment(ref dohQueries);
                response = await dohClient.QueryAsync(
                    proxy,
                    credentials,
                    config.DohEndpoint!,
                    queryWire,
                    queryCts.Token);
            }

            if (response.Length < 12)
                throw new InvalidDataException("Upstream DNS response too short.");

            var ttlSeconds = DnsMessageCodec.ExtractMinTtlSeconds(response);
            var rcode = (byte)(response[3] & 0x0F);
            if (rcode is DnsMessageCodec.RcodeNoError or DnsMessageCodec.RcodeNxDomain)
            {
                if (cache.Count >= MaxCacheEntries) PruneCache(now);
                cache[key] = new DnsCacheEntry(response, now.AddSeconds(ttlSeconds));
            }
            return DnsMessageCodec.RewriteTransactionId(response, info.TransactionId);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ProxyConnectException or InvalidDataException or HttpRequestException or System.Security.Authentication.AuthenticationException)
        {
            Interlocked.Increment(ref failedQueries);
            var tag = split is not null ? "SplitDnsFailed" : "DohQueryFailed";
            report?.Invoke($"{tag}:{ex.GetType().Name}:{ex.Message}");
            // Never fall back to system DNS or public resolver.
            return DnsMessageCodec.BuildErrorResponse(queryWire, DnsMessageCodec.RcodeServFail);
        }
    }

    private SplitDnsRule? MatchSplitRule(string qname)
    {
        foreach (var rule in splitRules)
        {
            if (qname.Equals(rule.Suffix, StringComparison.OrdinalIgnoreCase) ||
                qname.EndsWith("." + rule.Suffix, StringComparison.OrdinalIgnoreCase))
            {
                return rule;
            }
        }
        return null;
    }

    private async Task<byte[]> ForwardSplitDnsAsync(SplitDnsRule rule, byte[] queryWire, CancellationToken ct)
    {
        var ip = IPAddress.Parse(rule.ResolverIp);
        var remote = new IPEndPoint(ip, rule.ResolverPort);
        using var udp = new UdpClient(ip.AddressFamily);
        beforeUpstreamConnect?.Invoke(udp.Client, ip);
        await udp.SendAsync(queryWire, remote, ct);
        var result = await udp.ReceiveAsync(ct);
        if (result.Buffer.Length >= 4 && (result.Buffer[2] & 0x02) != 0)
        {
            // Upstream replied with TC=1; retry over TCP to the same split DNS resolver.
            using var tcp = new TcpClient(ip.AddressFamily);
            beforeUpstreamConnect?.Invoke(tcp.Client, ip);
            await tcp.ConnectAsync(ip, rule.ResolverPort, ct);
            await using var stream = tcp.GetStream();
            var lenBuf = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(lenBuf, checked((ushort)queryWire.Length));
            await stream.WriteAsync(lenBuf, ct);
            await stream.WriteAsync(queryWire, ct);
            await stream.FlushAsync(ct);
            await stream.ReadExactlyAsync(lenBuf, ct);
            var respLen = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
            var tcpResp = new byte[respLen];
            await stream.ReadExactlyAsync(tcpResp, ct);
            return tcpResp;
        }
        return result.Buffer;
    }

    private void PruneCache(DateTimeOffset now)
    {
        foreach (var kv in cache)
        {
            if (kv.Value.ExpiresUtc <= now)
                cache.TryRemove(kv.Key, out _);
        }
        if (cache.Count >= MaxCacheEntries)
            cache.Clear();
    }
}
