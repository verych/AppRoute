using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using AppRoute.Contracts;
using AppRoute.Core;
using AppRoute.DriverControl;
using AppRoute.Proxy;

namespace AppRoute.Wintun;

public sealed class WintunTunnelEngine : IAsyncDisposable
{
    public const string DefaultAdapterName = "AppRoute-TUN";
    public const string DefaultTunnelType = "AppRoute";
    public const string FirewallRuleName = "AppRoute Wintun Relay Inbound";
    public static readonly Guid DefaultAdapterGuid = new("9d4e71c2-5b84-4e9f-a316-2c8f7d901b45");
    public static readonly IPAddress TunnelIpv4 = IPAddress.Parse("172.19.0.1");
    public static readonly IPAddress PeerIpv4 = IPAddress.Parse("172.19.0.2");
    public static readonly IPAddress TunnelIpv6 = IPAddress.Parse("fdfe:dcba:9876::1");
    public static readonly IPAddress PeerIpv6 = IPAddress.Parse("fdfe:dcba:9876::2");

    private const int MaxActiveWorkers = 64;
    private const int MaxPendingSockets = 512;
    private const int MaxProxyUdpSessions = 256;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;
    private const int ErrorNoMoreItems = 259;

    private sealed record RuntimePolicyState(
        CompiledPolicy Policy,
        IReadOnlyDictionary<Guid, ProxyCredentials> Credentials,
        ulong Generation,
        bool FailClosed,
        ushort[] LocalProxyPorts);

    private sealed class ManagedConnectionEntry(
        ulong connectionId,
        uint processId,
        string? processName,
        Guid ruleId,
        Guid proxyId,
        string destination,
        ulong generation,
        DateTimeOffset startedUtc,
        CancellationTokenSource cts)
    {
        public ulong ConnectionId { get; } = connectionId;
        public uint ProcessId { get; } = processId;
        public string? ProcessName { get; } = processName;
        public Guid RuleId { get; } = ruleId;
        public Guid ProxyId { get; } = proxyId;
        public string Destination { get; } = destination;
        public ulong Generation { get; } = generation;
        public DateTimeOffset StartedUtc { get; } = startedUtc;
        public CancellationTokenSource Cts { get; } = cts;
        public long BytesSent;
        public long BytesReceived;

        public ActiveConnectionDto ToDto(string status = "Active", DateTimeOffset? endedUtc = null) => new(
            ConnectionId,
            ProcessId,
            RuleId,
            ProxyId,
            Destination,
            Generation,
            StartedUtc,
            Interlocked.Read(ref BytesSent),
            Interlocked.Read(ref BytesReceived),
            Protocol: "TCP",
            Status: status,
            ProcessName: ProcessName,
            EndedUtc: endedUtc);
    }

    private sealed class UdpNatSession : IDisposable
    {
        public UdpNatSession(bool isIpv6, ushort clientPort, Socket socket, uint boundIfIndex, string? processName, string? executablePath)
        {
            IsIpv6 = isIpv6;
            ClientPort = clientPort;
            Socket = socket;
            LastBoundIfIndex = boundIfIndex;
            ProcessName = processName;
            ExecutablePath = executablePath;
            LastActivityTicks = DateTime.UtcNow.Ticks;
        }

        public bool IsIpv6 { get; }
        public ushort ClientPort { get; }
        public Socket Socket { get; }
        public string? ProcessName { get; }
        public string? ExecutablePath { get; }
        public uint LastBoundIfIndex;
        public long LastActivityTicks;

        public void Dispose() => Socket.Dispose();
    }

    private sealed class RouteTrafficBucket
    {
        public long BytesSent;
        public long BytesReceived;
        public long AllTimeBytesSent;
        public long AllTimeBytesReceived;
        public long TotalConnections;
        public int ActiveFlows;
    }

    private sealed class AppTrafficBucket(string processName, string? executablePath)
    {
        public string ProcessName { get; } = processName;
        public volatile string? ExecutablePath = executablePath;
        public volatile string? LastRouteName;
        public long BytesSent;
        public long BytesReceived;
        public long ProxiedBytes;
        public long DirectBytes;
        public long AllTimeBytesSent;
        public long AllTimeBytesReceived;
        public long AllTimeProxiedBytes;
        public long AllTimeDirectBytes;
        public int ActiveFlows;
    }

    private sealed record PersistedRouteTotals(string RouteKey, long TodaySent, long TodayReceived, long AllTimeSent, long AllTimeReceived);
    private sealed record PersistedAppTotals(
        string ProcessName,
        string? ExecutablePath,
        string? LastRouteName,
        long TodaySent,
        long TodayReceived,
        long TodayProxied,
        long TodayDirect,
        long AllTimeSent,
        long AllTimeReceived,
        long AllTimeProxied,
        long AllTimeDirect);
    private sealed record PersistedTrafficTotals(string DateKey, PersistedRouteTotals[] Routes, PersistedAppTotals[] Apps);

    private sealed class ProxyUdpNatSession : IAsyncDisposable
    {
        public ProxyUdpNatSession(
            ulong connectionId,
            bool isIpv6,
            ushort clientPort,
            uint processId,
            string? processName,
            Guid ruleId,
            Guid proxyId,
            string initialDestination,
            ulong generation,
            Socks5UdpAssociateSession socksSession)
        {
            ConnectionId = connectionId;
            IsIpv6 = isIpv6;
            ClientPort = clientPort;
            ProcessId = processId;
            ProcessName = processName;
            RuleId = ruleId;
            ProxyId = proxyId;
            Destination = initialDestination;
            Generation = generation;
            StartedUtc = DateTimeOffset.UtcNow;
            SocksSession = socksSession;
            LastActivityTicks = DateTime.UtcNow.Ticks;
        }

        public ulong ConnectionId { get; }
        public bool IsIpv6 { get; }
        public ushort ClientPort { get; }
        public uint ProcessId { get; }
        public string? ProcessName { get; }
        public Guid RuleId { get; }
        public Guid ProxyId { get; }
        public volatile string Destination;
        public ulong Generation { get; }
        public DateTimeOffset StartedUtc { get; }
        public Socks5UdpAssociateSession SocksSession { get; }
        public long LastActivityTicks;
        public long BytesSent;
        public long BytesReceived;

        public ActiveConnectionDto ToDto(string status = "Active", DateTimeOffset? endedUtc = null) => new(
            ConnectionId,
            ProcessId,
            RuleId,
            ProxyId,
            Destination,
            Generation,
            StartedUtc,
            Interlocked.Read(ref BytesSent),
            Interlocked.Read(ref BytesReceived),
            Protocol: "UDP",
            Status: status,
            ProcessName: ProcessName,
            EndedUtc: endedUtc);

        public ValueTask DisposeAsync() => SocksSession.DisposeAsync();
    }

    private readonly Action<string>? report;
    private readonly ProxyConnector proxyConnector = new();
    private readonly ProcessTreeResolver processResolver = new();
    private readonly ConcurrentDictionary<ulong, ManagedConnectionEntry> managedConnections = new();
    private readonly ConcurrentQueue<ActiveConnectionDto> recentConnections = new();
    private readonly ConcurrentDictionary<(bool IsIpv6, ushort ClientPort), UdpNatSession> directUdpSessions = new();
    private readonly ConcurrentDictionary<(bool IsIpv6, ushort ClientPort), ProxyUdpNatSession> proxyUdpSessions = new();
    private readonly ConcurrentDictionary<(bool IsIpv6, ushort ClientPort), byte> proxyUdpOpening = new();
    private readonly ConcurrentDictionary<(bool IsIpv6, ushort LocalPort), UdpOwnerCacheEntry> udpOwnerCache = new();
    private readonly RouteTrafficBucket directRouteTraffic = new();
    private readonly ConcurrentDictionary<Guid, RouteTrafficBucket> proxyRouteTraffic = new();
    private readonly ConcurrentDictionary<string, AppTrafficBucket> appTrafficBuckets = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxAppTrafficBuckets = 256;
    private readonly object trafficDayRolloverLock = new();
    private int currentTrafficDayKey = GetTodayKey();
    private readonly object routeRepairLock = new();
    private long nextUdpConnectionId = 0x4000_0000_0000_0000L;

    private const int MaxRecentConnections = 1000;
    private const int MaxUdpOwnerCacheEntries = 16384;
    private const int MaxQueuedUdpPackets = 4096;
    private const int MaxQueuedIcmpPackets = 256;
    private const int MaxConcurrentIcmpProbes = 32;
    private const long RelayErrorReportIntervalMs = 10_000;
    private static readonly long UdpOwnerCacheTtlTicks = TimeSpan.FromSeconds(2).Ticks;
    private static readonly long UdpNegativeCacheTtlTicks = TimeSpan.FromMilliseconds(250).Ticks;

    // Caches the per-port UDP owner lookup and whether that process matches any rule in the active policy:
    // resolving the owner PID dumps the UDP table and walks the process tree, which is far too expensive
    // to repeat for every datagram on the single packet thread.
    private sealed record UdpOwnerCacheEntry(
        bool Found,
        uint ProcessId,
        ResolvedProcessInfo? Process,
        ulong PolicyGeneration,
        bool HasRuleMatch,
        long CachedTicks);

    // Packet-thread-only counters for policy evaluation cost (reported with WintunSlowPacketLoop).
    private long statEvalCount, statEvalTicks, statEvalMaxTicks;

    // Rate-limiting state for relay I/O and socket errors so bursty peer resets never flood Event Log.
    private readonly object relayErrorLock = new();
    private long lastRelayIoErrorTick = long.MinValue / 2;
    private int suppressedRelayIoErrors;
    private long lastRelaySocketErrorTick = long.MinValue / 2;
    private int suppressedRelaySocketErrors;

    // Cache of local loopback proxy listener PIDs/paths so Global TUN (Proxy/Block) never loops or blocks the local proxy engine itself.
    private readonly object localProxyBypassLock = new();
    private HashSet<uint> localProxyListenerPids = [];
    private HashSet<string> localProxyExePaths = new(StringComparer.OrdinalIgnoreCase);
    private long localProxyBypassCachedTicks;
    private static readonly long LocalProxyBypassCacheTtlTicks = TimeSpan.FromSeconds(2).Ticks;

    private Channel<(UdpForwardPacket Packet, byte[] Payload)>? udpQueue;
    private Task? udpTask;
    private Channel<(IcmpForwardPacket Packet, byte[] IcmpBytes)>? icmpQueue;
    private Task? icmpTask;
    private readonly SemaphoreSlim icmpConcurrency = new(MaxConcurrentIcmpProbes, MaxConcurrentIcmpProbes);

    private WintunLibrary? library;
    private WintunAdapter? adapter;
    private WintunSession? session;
    private WfpDynamicTunnelGuard? dynamicGuard;
    private PacketNatEngine? natEngine;
    private Socket? listenerV4;
    private Socket? listenerV6;
    private CancellationTokenSource? runCts;
    private Thread? packetLoopThread;
    private Task? relayTask;
    private Task? cleanupTask;
    private RuntimePolicyState runtimeState;
    private bool firewallRuleAdded;
    private bool routesAdded;
    private bool eventsSubscribed;
    private bool disposed;

    public WintunTunnelEngine(Action<string>? report = null)
    {
        this.report = report;
        var empty = PolicyCompiler.Compile(new PolicyDefinition(1, [], []));
        runtimeState = new RuntimePolicyState(empty, new Dictionary<Guid, ProxyCredentials>(), 1, false, []);
    }

    public ulong AdapterLuid => adapter?.Luid ?? 0;
    public uint AdapterIndex { get; private set; }
    public ushort RelayPortV4 { get; private set; }
    public ushort RelayPortV6 { get; private set; }
    public bool IsRunning => runCts is not null && !runCts.IsCancellationRequested && session is not null;
    public int ActiveManagedConnections => managedConnections.Count + proxyUdpSessions.Count;

    public (bool Conflict, string? Detail) GetVpnConflictStatus() =>
        IpHelperNative.DetectForeignVpnConflict(AdapterLuid);

    public ResolvedProcessInfo? ResolveLocalClientProcess(bool isIpv6, bool isTcp, IPAddress localAddress, ushort localPort)
    {
        var addrBytes = localAddress.GetAddressBytes();
        uint pid;
        var found = isTcp
            ? IpHelperNative.TryResolveTcpOwnerPid(isIpv6, addrBytes, localPort, addrBytes, 0, out pid)
            : IpHelperNative.TryResolveUdpOwnerPid(isIpv6, addrBytes, localPort, out pid);
        if (!found || pid is 0 or 4) return null;
        return processResolver.Resolve(pid);
    }

    public DriverStatus GetStatusSnapshot()
    {
        var state = Volatile.Read(ref runtimeState);
        var nat = natEngine;
        return new DriverStatus(
            Generation: state.Generation,
            LiveRoutes: checked((uint)((nat?.ActiveFlowCount ?? 0) + proxyUdpSessions.Count)),
            Rules: checked((uint)(state.Policy.RuleCount + (state.Policy.HasNonDirectDefaultRoute ? 1 : 0))),
            TrackedFlows: unchecked((ulong)(nat?.TrackedFlows ?? 0)),
            AbortedFlows: unchecked((ulong)(nat?.AbortedFlows ?? 0)),
            UntrackedFlows: 0,
            KernelMatches: unchecked((ulong)(nat?.MatchedRuleFlows ?? 0)),
            WatchdogTimeouts: 0,
            RelayRevocations: 0,
            RelayHealthy: IsRunning && !state.FailClosed);
    }

    private void RecordRecentConnection(ActiveConnectionDto closed)
    {
        recentConnections.Enqueue(closed);
        while (recentConnections.Count > MaxRecentConnections)
            recentConnections.TryDequeue(out _);
    }

    private (string? ProcessName, string? ExecutablePath) ResolveProcessNameAndPath(uint pid)
    {
        if (pid is 0 or 4) return (null, null);
        try
        {
            var info = processResolver.Resolve(pid);
            var exe = info?.Identity.ExecutablePath;
            if (!string.IsNullOrWhiteSpace(exe))
                return (Path.GetFileName(exe), exe);
        }
        catch { }
        return (null, null);
    }

    private string? ResolveShortProcessName(uint pid) => ResolveProcessNameAndPath(pid).ProcessName;

    private AppTrafficBucket? GetOrAddAppBucket(string? processName, string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        if (appTrafficBuckets.TryGetValue(processName, out var existing))
        {
            if (existing.ExecutablePath is null && !string.IsNullOrWhiteSpace(executablePath))
                existing.ExecutablePath = executablePath;
            return existing;
        }
        if (appTrafficBuckets.Count >= MaxAppTrafficBuckets)
        {
            var victim = appTrafficBuckets
                .Where(static kv => Volatile.Read(ref kv.Value.ActiveFlows) <= 0)
                .OrderBy(static kv => Interlocked.Read(ref kv.Value.BytesSent) + Interlocked.Read(ref kv.Value.BytesReceived))
                .FirstOrDefault();
            if (!string.IsNullOrEmpty(victim.Key))
                appTrafficBuckets.TryRemove(victim.Key, out _);
        }
        return appTrafficBuckets.GetOrAdd(processName, static (k, path) => new AppTrafficBucket(k, path), executablePath);
    }

    private static int GetTodayKey()
    {
        var now = DateTime.Now;
        return now.Year * 10000 + now.Month * 100 + now.Day;
    }

    private void EnsureTrafficDayCurrent()
    {
        var today = GetTodayKey();
        if (Volatile.Read(ref currentTrafficDayKey) == today) return;
        lock (trafficDayRolloverLock)
        {
            if (currentTrafficDayKey == today) return;
            currentTrafficDayKey = today;
            Interlocked.Exchange(ref directRouteTraffic.BytesSent, 0);
            Interlocked.Exchange(ref directRouteTraffic.BytesReceived, 0);
            foreach (var kv in proxyRouteTraffic)
            {
                Interlocked.Exchange(ref kv.Value.BytesSent, 0);
                Interlocked.Exchange(ref kv.Value.BytesReceived, 0);
            }
            foreach (var kv in appTrafficBuckets)
            {
                Interlocked.Exchange(ref kv.Value.BytesSent, 0);
                Interlocked.Exchange(ref kv.Value.BytesReceived, 0);
                Interlocked.Exchange(ref kv.Value.ProxiedBytes, 0);
                Interlocked.Exchange(ref kv.Value.DirectBytes, 0);
            }
        }
    }

    private void RecordProxyBytes(Guid proxyId, AppTrafficBucket? appBucket, long sent, long received)
    {
        EnsureTrafficDayCurrent();
        var bucket = proxyRouteTraffic.GetOrAdd(proxyId, static _ => new RouteTrafficBucket());
        if (sent > 0)
        {
            Interlocked.Add(ref bucket.BytesSent, sent);
            Interlocked.Add(ref bucket.AllTimeBytesSent, sent);
        }
        if (received > 0)
        {
            Interlocked.Add(ref bucket.BytesReceived, received);
            Interlocked.Add(ref bucket.AllTimeBytesReceived, received);
        }
        if (appBucket is not null)
        {
            var state = Volatile.Read(ref runtimeState);
            if (state.Policy.Proxies.TryGetValue(proxyId, out var def))
                appBucket.LastRouteName = def.Name;
            if (sent > 0)
            {
                Interlocked.Add(ref appBucket.BytesSent, sent);
                Interlocked.Add(ref appBucket.AllTimeBytesSent, sent);
            }
            if (received > 0)
            {
                Interlocked.Add(ref appBucket.BytesReceived, received);
                Interlocked.Add(ref appBucket.AllTimeBytesReceived, received);
            }
            var delta = sent + received;
            if (delta > 0)
            {
                Interlocked.Add(ref appBucket.ProxiedBytes, delta);
                Interlocked.Add(ref appBucket.AllTimeProxiedBytes, delta);
            }
        }
    }

    private void RecordDirectBytes(AppTrafficBucket? appBucket, long sent, long received)
    {
        EnsureTrafficDayCurrent();
        if (sent > 0)
        {
            Interlocked.Add(ref directRouteTraffic.BytesSent, sent);
            Interlocked.Add(ref directRouteTraffic.AllTimeBytesSent, sent);
        }
        if (received > 0)
        {
            Interlocked.Add(ref directRouteTraffic.BytesReceived, received);
            Interlocked.Add(ref directRouteTraffic.AllTimeBytesReceived, received);
        }
        if (appBucket is not null)
        {
            if (string.IsNullOrEmpty(appBucket.LastRouteName))
                appBucket.LastRouteName = "Direct";
            if (sent > 0)
            {
                Interlocked.Add(ref appBucket.BytesSent, sent);
                Interlocked.Add(ref appBucket.AllTimeBytesSent, sent);
            }
            if (received > 0)
            {
                Interlocked.Add(ref appBucket.BytesReceived, received);
                Interlocked.Add(ref appBucket.AllTimeBytesReceived, received);
            }
            var delta = sent + received;
            if (delta > 0)
            {
                Interlocked.Add(ref appBucket.DirectBytes, delta);
                Interlocked.Add(ref appBucket.AllTimeDirectBytes, delta);
            }
        }
    }

    public TrafficSnapshotDto GetTrafficSnapshot()
    {
        EnsureTrafficDayCurrent();
        var state = Volatile.Read(ref runtimeState);
        var proxyNames = state.Policy.Proxies;

        var directSent = Interlocked.Read(ref directRouteTraffic.BytesSent);
        var directRecv = Interlocked.Read(ref directRouteTraffic.BytesReceived);
        var directAllSent = Interlocked.Read(ref directRouteTraffic.AllTimeBytesSent);
        var directAllRecv = Interlocked.Read(ref directRouteTraffic.AllTimeBytesReceived);
        var directActive = Math.Max(0, Volatile.Read(ref directRouteTraffic.ActiveFlows)) + directUdpSessions.Count;
        var directConns = Interlocked.Read(ref directRouteTraffic.TotalConnections);

        var routes = new List<RouteTrafficDto>
        {
            new("DIRECT", "Direct", IsDirect: true, directSent, directRecv, directActive, directConns, directAllSent, directAllRecv)
        };

        long proxiedSent = 0;
        long proxiedRecv = 0;
        long proxiedAllSent = 0;
        long proxiedAllRecv = 0;
        var proxiedActiveTotal = 0;

        foreach (var kv in proxyRouteTraffic)
        {
            var sent = Interlocked.Read(ref kv.Value.BytesSent);
            var recv = Interlocked.Read(ref kv.Value.BytesReceived);
            var allSent = Interlocked.Read(ref kv.Value.AllTimeBytesSent);
            var allRecv = Interlocked.Read(ref kv.Value.AllTimeBytesReceived);
            var active = Math.Max(0, Volatile.Read(ref kv.Value.ActiveFlows));
            var conns = Interlocked.Read(ref kv.Value.TotalConnections);
            proxiedSent += sent;
            proxiedRecv += recv;
            proxiedAllSent += allSent;
            proxiedAllRecv += allRecv;
            proxiedActiveTotal += active;

            var name = proxyNames.TryGetValue(kv.Key, out var def) ? def.Name : kv.Key.ToString("D")[..8];
            routes.Add(new RouteTrafficDto(kv.Key.ToString("D"), name, IsDirect: false, sent, recv, active, conns, allSent, allRecv));
        }

        foreach (var kv in proxyNames)
        {
            if (!proxyRouteTraffic.ContainsKey(kv.Key))
                routes.Add(new RouteTrafficDto(kv.Key.ToString("D"), kv.Value.Name, IsDirect: false, 0, 0, 0, 0, 0, 0));
        }

        var orderedRoutes = routes
            .OrderByDescending(static r => r.BytesSent + r.BytesReceived)
            .ThenByDescending(static r => r.AllTimeBytesSent + r.AllTimeBytesReceived)
            .ThenByDescending(static r => r.ActiveFlows)
            .ThenBy(static r => r.IsDirect ? 0 : 1)
            .ToArray();

        var topApps = appTrafficBuckets.Values
            .Select(static b => new AppTrafficDto(
                b.ProcessName,
                b.ExecutablePath,
                Interlocked.Read(ref b.BytesSent),
                Interlocked.Read(ref b.BytesReceived),
                Interlocked.Read(ref b.ProxiedBytes),
                Interlocked.Read(ref b.DirectBytes),
                Math.Max(0, Volatile.Read(ref b.ActiveFlows)),
                Interlocked.Read(ref b.AllTimeBytesSent),
                Interlocked.Read(ref b.AllTimeBytesReceived),
                Interlocked.Read(ref b.AllTimeProxiedBytes),
                Interlocked.Read(ref b.AllTimeDirectBytes),
                b.LastRouteName))
            .Where(static a => a.BytesSent + a.BytesReceived > 0 || a.AllTimeBytesSent + a.AllTimeBytesReceived > 0 || a.ActiveFlows > 0)
            .OrderByDescending(static a => a.BytesSent + a.BytesReceived)
            .ThenByDescending(static a => a.AllTimeBytesSent + a.AllTimeBytesReceived)
            .ThenByDescending(static a => a.ActiveFlows)
            .Take(64)
            .ToArray();

        return new TrafficSnapshotDto(
            DateTimeOffset.UtcNow,
            TotalBytesSent: directSent + proxiedSent,
            TotalBytesReceived: directRecv + proxiedRecv,
            ProxiedBytesSent: proxiedSent,
            ProxiedBytesReceived: proxiedRecv,
            DirectBytesSent: directSent,
            DirectBytesReceived: directRecv,
            ActiveDirectFlows: directActive,
            ActiveProxiedFlows: Math.Max(proxiedActiveTotal, managedConnections.Count + proxyUdpSessions.Count),
            Routes: orderedRoutes,
            TopApps: topApps,
            AllTimeTotalSent: directAllSent + proxiedAllSent,
            AllTimeTotalReceived: directAllRecv + proxiedAllRecv,
            AllTimeProxiedBytes: proxiedAllSent + proxiedAllRecv,
            AllTimeDirectBytes: directAllSent + directAllRecv);
    }

    public void LoadTrafficState(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            var data = JsonSerializer.Deserialize<PersistedTrafficTotals>(json);
            if (data is null) return;
            var todayStr = DateTime.Now.ToString("yyyy-MM-dd");
            var isSameDay = string.Equals(data.DateKey, todayStr, StringComparison.Ordinal);

            if (data.Routes is not null)
            {
                foreach (var r in data.Routes)
                {
                    if (string.Equals(r.RouteKey, "DIRECT", StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Exchange(ref directRouteTraffic.AllTimeBytesSent, Math.Max(0, r.AllTimeSent));
                        Interlocked.Exchange(ref directRouteTraffic.AllTimeBytesReceived, Math.Max(0, r.AllTimeReceived));
                        if (isSameDay)
                        {
                            Interlocked.Exchange(ref directRouteTraffic.BytesSent, Math.Max(0, r.TodaySent));
                            Interlocked.Exchange(ref directRouteTraffic.BytesReceived, Math.Max(0, r.TodayReceived));
                        }
                    }
                    else if (Guid.TryParse(r.RouteKey, out var pid))
                    {
                        var b = proxyRouteTraffic.GetOrAdd(pid, static _ => new RouteTrafficBucket());
                        Interlocked.Exchange(ref b.AllTimeBytesSent, Math.Max(0, r.AllTimeSent));
                        Interlocked.Exchange(ref b.AllTimeBytesReceived, Math.Max(0, r.AllTimeReceived));
                        if (isSameDay)
                        {
                            Interlocked.Exchange(ref b.BytesSent, Math.Max(0, r.TodaySent));
                            Interlocked.Exchange(ref b.BytesReceived, Math.Max(0, r.TodayReceived));
                        }
                    }
                }
            }

            if (data.Apps is not null)
            {
                foreach (var a in data.Apps.Take(128))
                {
                    if (string.IsNullOrWhiteSpace(a.ProcessName)) continue;
                    var b = GetOrAddAppBucket(a.ProcessName, a.ExecutablePath);
                    if (b is null) continue;
                    b.LastRouteName = a.LastRouteName;
                    Interlocked.Exchange(ref b.AllTimeBytesSent, Math.Max(0, a.AllTimeSent));
                    Interlocked.Exchange(ref b.AllTimeBytesReceived, Math.Max(0, a.AllTimeReceived));
                    Interlocked.Exchange(ref b.AllTimeProxiedBytes, Math.Max(0, a.AllTimeProxied));
                    Interlocked.Exchange(ref b.AllTimeDirectBytes, Math.Max(0, a.AllTimeDirect));
                    if (isSameDay)
                    {
                        Interlocked.Exchange(ref b.BytesSent, Math.Max(0, a.TodaySent));
                        Interlocked.Exchange(ref b.BytesReceived, Math.Max(0, a.TodayReceived));
                        Interlocked.Exchange(ref b.ProxiedBytes, Math.Max(0, a.TodayProxied));
                        Interlocked.Exchange(ref b.DirectBytes, Math.Max(0, a.TodayDirect));
                    }
                }
            }
        }
        catch { }
    }

    public string ExportTrafficStateJson()
    {
        EnsureTrafficDayCurrent();
        var routeList = new List<PersistedRouteTotals>
        {
            new("DIRECT",
                Interlocked.Read(ref directRouteTraffic.BytesSent),
                Interlocked.Read(ref directRouteTraffic.BytesReceived),
                Interlocked.Read(ref directRouteTraffic.AllTimeBytesSent),
                Interlocked.Read(ref directRouteTraffic.AllTimeBytesReceived))
        };
        foreach (var kv in proxyRouteTraffic)
        {
            var allS = Interlocked.Read(ref kv.Value.AllTimeBytesSent);
            var allR = Interlocked.Read(ref kv.Value.AllTimeBytesReceived);
            if (allS + allR <= 0) continue;
            routeList.Add(new PersistedRouteTotals(
                kv.Key.ToString("D"),
                Interlocked.Read(ref kv.Value.BytesSent),
                Interlocked.Read(ref kv.Value.BytesReceived),
                allS,
                allR));
        }

        var appList = appTrafficBuckets.Values
            .Select(static b => new PersistedAppTotals(
                b.ProcessName,
                b.ExecutablePath,
                b.LastRouteName,
                Interlocked.Read(ref b.BytesSent),
                Interlocked.Read(ref b.BytesReceived),
                Interlocked.Read(ref b.ProxiedBytes),
                Interlocked.Read(ref b.DirectBytes),
                Interlocked.Read(ref b.AllTimeBytesSent),
                Interlocked.Read(ref b.AllTimeBytesReceived),
                Interlocked.Read(ref b.AllTimeProxiedBytes),
                Interlocked.Read(ref b.AllTimeDirectBytes)))
            .Where(static a => a.AllTimeSent + a.AllTimeReceived > 0)
            .OrderByDescending(static a => a.AllTimeSent + a.AllTimeReceived)
            .Take(128)
            .ToArray();

        return JsonSerializer.Serialize(new PersistedTrafficTotals(
            DateTime.Now.ToString("yyyy-MM-dd"),
            routeList.ToArray(),
            appList));
    }

    public void ResetTrafficStats()
    {
        Interlocked.Exchange(ref directRouteTraffic.BytesSent, 0);
        Interlocked.Exchange(ref directRouteTraffic.BytesReceived, 0);
        Interlocked.Exchange(ref directRouteTraffic.AllTimeBytesSent, 0);
        Interlocked.Exchange(ref directRouteTraffic.AllTimeBytesReceived, 0);
        Interlocked.Exchange(ref directRouteTraffic.TotalConnections, 0);
        foreach (var kv in proxyRouteTraffic)
        {
            Interlocked.Exchange(ref kv.Value.BytesSent, 0);
            Interlocked.Exchange(ref kv.Value.BytesReceived, 0);
            Interlocked.Exchange(ref kv.Value.AllTimeBytesSent, 0);
            Interlocked.Exchange(ref kv.Value.AllTimeBytesReceived, 0);
            Interlocked.Exchange(ref kv.Value.TotalConnections, 0);
        }
        foreach (var kv in appTrafficBuckets)
        {
            Interlocked.Exchange(ref kv.Value.BytesSent, 0);
            Interlocked.Exchange(ref kv.Value.BytesReceived, 0);
            Interlocked.Exchange(ref kv.Value.ProxiedBytes, 0);
            Interlocked.Exchange(ref kv.Value.DirectBytes, 0);
            Interlocked.Exchange(ref kv.Value.AllTimeBytesSent, 0);
            Interlocked.Exchange(ref kv.Value.AllTimeBytesReceived, 0);
            Interlocked.Exchange(ref kv.Value.AllTimeProxiedBytes, 0);
            Interlocked.Exchange(ref kv.Value.AllTimeDirectBytes, 0);
        }
    }

    public ActiveConnectionDto[] GetActiveConnections()
    {
        var activeTcp = managedConnections.Values.Select(static e => e.ToDto());
        var activeUdp = proxyUdpSessions.Values.Select(static s => s.ToDto());
        var recent = recentConnections.ToArray();
        return activeTcp
            .Concat(activeUdp)
            .Concat(recent)
            .OrderByDescending(static d => string.Equals(d.Status, "Active", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(static d => d.StartedUtc)
            .ToArray();
    }

    public bool TryDisconnect(ulong connectionId)
    {
        if (managedConnections.TryGetValue(connectionId, out var entry))
        {
            try
            {
                entry.Cts.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        foreach (var kv in proxyUdpSessions)
        {
            if (kv.Value.ConnectionId == connectionId && proxyUdpSessions.TryRemove(kv.Key, out var udpSession))
            {
                RecordRecentConnection(udpSession.ToDto("Closed", DateTimeOffset.UtcNow));
                _ = udpSession.DisposeAsync();
                return true;
            }
        }
        return false;
    }

    public int DisconnectStaleConnections(Func<ActiveConnectionDto, bool> shouldDisconnect)
    {
        ArgumentNullException.ThrowIfNull(shouldDisconnect);
        var count = 0;
        foreach (var entry in managedConnections.Values)
        {
            if (!shouldDisconnect(entry.ToDto())) continue;
            try
            {
                entry.Cts.Cancel();
                count++;
            }
            catch (ObjectDisposedException) { }
        }
        natEngine?.InvalidateFlows(flow =>
            flow.Decision.Action == RouteAction.Proxy &&
            flow.Decision.RuleId is not null &&
            flow.Decision.ProxyId is not null &&
            shouldDisconnect(new ActiveConnectionDto(
                flow.FlowId,
                flow.ProcessId,
                flow.Decision.RuleId.Value,
                flow.Decision.ProxyId.Value,
                $"{flow.OriginalDestination}:{flow.OriginalDestinationPort}",
                flow.Decision.Generation,
                DateTimeOffset.UtcNow,
                0,
                0)));

        foreach (var kv in proxyUdpSessions)
        {
            var s = kv.Value;
            var dto = new ActiveConnectionDto(0, s.ProcessId, s.RuleId, s.ProxyId, "udp", s.Generation, DateTimeOffset.UtcNow, 0, 0);
            if (shouldDisconnect(dto) && proxyUdpSessions.TryRemove(kv.Key, out var removed))
                _ = removed.DisposeAsync();
        }
        return count;
    }

    public void BindUpstreamSocket(Socket socket, IPAddress destination)
    {
        var luid = AdapterLuid;
        if (luid == 0) return;
        IpHelperNative.BindSocketToPhysicalInterface(socket, destination, luid);
    }

    private bool TryBindUpstreamSocket(Socket socket, IPAddress destination, ref uint lastBoundIfIndex)
    {
        var luid = AdapterLuid;
        if (luid == 0) return true;
        return IpHelperNative.TryBindSocketToPhysicalInterface(socket, destination, luid, ref lastBoundIfIndex);
    }

    public void BindUpstreamSocketForProxy(Socket socket, ProxyDefinition proxy)
    {
        var luid = AdapterLuid;
        var dest = IPAddress.Parse(proxy.ConnectAddress ?? proxy.Host.Trim('[', ']'));
        IpHelperNative.BindSocketForProxy(socket, dest, proxy, luid);
    }

    public void Start(string? wintunDllPath = null)
    {
        if (IsRunning) throw new InvalidOperationException("WintunTunnelEngine is already running.");

        try
        {
            library = new WintunLibrary(wintunDllPath);
            adapter = library.CreateOrOpenAdapter(DefaultAdapterName, DefaultTunnelType, DefaultAdapterGuid);
            AdapterIndex = IpHelperNative.LuidToIndex(adapter.Luid);

            ConfigureTunnelAddresses(adapter.Luid);

            listenerV4 = CreateBoundListener(TunnelIpv4);
            RelayPortV4 = (ushort)((IPEndPoint)listenerV4.LocalEndPoint!).Port;

            try
            {
                listenerV6 = CreateBoundListener(TunnelIpv6);
                RelayPortV6 = (ushort)((IPEndPoint)listenerV6.LocalEndPoint!).Port;
            }
            catch (Exception ex)
            {
                report?.Invoke($"WintunIpv6ListenerSkipped:{ex.Message}");
                listenerV6 = null;
                RelayPortV6 = 0;
            }

            EnsureInboundFirewallRule();

            natEngine = new PacketNatEngine(
                TunnelIpv4,
                PeerIpv4,
                TunnelIpv6,
                PeerIpv6,
                RelayPortV4,
                RelayPortV6);

            dynamicGuard = new WfpDynamicTunnelGuard();
            session = adapter.StartSession();

            EnsureTunnelRoutesIntact();
            routesAdded = true;

            runCts = new CancellationTokenSource();
            var ct = runCts.Token;

            SubscribeEnvironmentEvents();

            packetLoopThread = new Thread(() => RunPacketLoop(ct))
            {
                Name = "AppRoute-Wintun-PacketLoop",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            udpQueue = Channel.CreateBounded<(UdpForwardPacket, byte[])>(new BoundedChannelOptions(MaxQueuedUdpPackets)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropWrite
            });
            udpTask = Task.Run(() => RunUdpForwardLoopAsync(udpQueue.Reader, ct));

            icmpQueue = Channel.CreateBounded<(IcmpForwardPacket, byte[])>(new BoundedChannelOptions(MaxQueuedIcmpPackets)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropWrite
            });
            icmpTask = Task.Run(() => RunIcmpForwardLoopAsync(icmpQueue.Reader, ct));

            packetLoopThread.Start();

            relayTask = RunRelayAcceptLoopAsync(ct);
            cleanupTask = RunCleanupLoopAsync(ct);
        }
        catch
        {
            StopCore();
            throw;
        }
    }

    public void UpdatePolicy(
        CompiledPolicy compiled,
        PolicyDefinition rawPolicy,
        IReadOnlyDictionary<Guid, ProxyCredentials> credentials,
        ulong generation)
    {
        ArgumentNullException.ThrowIfNull(compiled);
        ArgumentNullException.ThrowIfNull(rawPolicy);
        ArgumentNullException.ThrowIfNull(credentials);

        var localProxyPorts = rawPolicy.Proxies
            .Where(static p => IPAddress.TryParse(p.ConnectAddress ?? p.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip))
            .Select(static p => p.Port)
            .Distinct()
            .ToArray();

        Volatile.Write(ref runtimeState, new RuntimePolicyState(compiled, credentials, generation, FailClosed: false, localProxyPorts));
        lock (localProxyBypassLock) { localProxyBypassCachedTicks = 0; }

        var proxyMap = rawPolicy.Proxies.ToDictionary(static p => p.Id);
        var proxyExePaths = rawPolicy.Rules
            .Where(static r => r.Action == RouteAction.Proxy)
            .Select(static r => Path.GetFullPath(r.ExecutablePath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var udpAllowedExePaths = rawPolicy.Rules
            .Where(r => r.Action == RouteAction.Proxy &&
                        r.AllowUdp &&
                        r.ProxyId.HasValue &&
                        proxyMap.TryGetValue(r.ProxyId.Value, out var p) &&
                        p.Protocol == ProxyProtocol.Socks5 &&
                        p.EnableUdpAssociate)
            .Select(static r => Path.GetFullPath(r.ExecutablePath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        dynamicGuard?.SyncTunnelPermits(AdapterLuid, proxyExePaths, udpAllowedExePaths);
        DisconnectStaleConnections(conn => !compiled.ContainsProxyRule(conn.RuleId, conn.ProxyId));
        if (compiled.DefaultRouteAction is RouteAction.Block or RouteAction.Proxy)
        {
            // Tear down existing direct TCP/UDP flows from non-exempt processes when global Block (Kill Switch)
            // or global Proxy (TUN) activates so browsers/apps immediately stop reusing old direct sockets.
            natEngine?.InvalidateFlows(flow =>
                flow.Decision.Action is RouteAction.Direct or RouteAction.SystemDefault &&
                flow.Decision.Reason != "LocalProxyBypass" &&
                flow.Decision.Reason != "ExplicitRule" &&
                flow.Decision.Reason != "InheritedRule");

            foreach (var kv in directUdpSessions)
            {
                if (directUdpSessions.TryRemove(kv.Key, out var udp))
                    try { udp.Dispose(); } catch { }
            }
        }
    }

    public void EnterFailClosed(PolicyDefinition? policy, ulong generation)
    {
        var compiled = policy is not null
            ? PolicyCompiler.Compile(policy)
            : PolicyCompiler.Compile(new PolicyDefinition(Math.Max(1, generation), [], []));
        Volatile.Write(ref runtimeState,
            new RuntimePolicyState(compiled, new Dictionary<Guid, ProxyCredentials>(), generation, FailClosed: true, []));

        dynamicGuard?.ClearPermits();
        DisconnectStaleConnections(_ => true);
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        StopCore();
        if (relayTask is not null)
        {
            try { await relayTask; } catch { }
        }
        if (cleanupTask is not null)
        {
            try { await cleanupTask; } catch { }
        }
        if (udpTask is not null)
        {
            try { await udpTask; } catch { }
        }
        if (icmpTask is not null)
        {
            try { await icmpTask; } catch { }
        }
        icmpConcurrency.Dispose();
    }

    private void ConfigureTunnelAddresses(ulong luid)
    {
        IpHelperNative.ConfigureInterface(luid, IpHelperNative.AfInet, mtu: 1500, metric: 1);
        IpHelperNative.AddUnicastAddress(luid, TunnelIpv4, 30);

        try
        {
            IpHelperNative.ConfigureInterface(luid, IpHelperNative.AfInet6, mtu: 1500, metric: 1);
            IpHelperNative.AddUnicastAddress(luid, TunnelIpv6, 126);
        }
        catch (Exception ex)
        {
            report?.Invoke($"WintunIpv6InitSkipped:{ex.Message}");
        }
    }

    private void EnsureTunnelRoutesIntact()
    {
        lock (routeRepairLock)
        {
            var ad = adapter;
            if (ad is null) return;
            try
            {
                IpHelperNative.AddRoute(ad.Luid, IPAddress.Parse("0.0.0.0"), 1, PeerIpv4, metric: 1);
                IpHelperNative.AddRoute(ad.Luid, IPAddress.Parse("128.0.0.0"), 1, PeerIpv4, metric: 1);
                if (listenerV6 is not null)
                {
                    try
                    {
                        IpHelperNative.AddRoute(ad.Luid, IPAddress.Parse("::"), 1, PeerIpv6, metric: 1);
                        IpHelperNative.AddRoute(ad.Luid, IPAddress.Parse("8000::"), 1, PeerIpv6, metric: 1);
                    }
                    catch (Exception ex)
                    {
                        report?.Invoke($"WintunIpv6RouteSkipped:{ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                report?.Invoke($"WintunRouteRepairError:{ex.Message}");
            }
        }
    }

    private void SubscribeEnvironmentEvents()
    {
        if (eventsSubscribed) return;
        eventsSubscribed = true;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    private void UnsubscribeEnvironmentEvents()
    {
        if (!eventsSubscribed) return;
        eventsSubscribed = false;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (!IsRunning) return;
        IpHelperNative.InvalidateRouteCache();
        report?.Invoke("NetworkAddressChanged:ReverifyingTunnelRoutes");
        EnsureTunnelRoutesIntact();
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!IsRunning || !e.IsAvailable) return;
        IpHelperNative.InvalidateRouteCache();
        report?.Invoke("NetworkAvailable:ReverifyingTunnelRoutes");
        EnsureTunnelRoutesIntact();
    }

    private void OnPowerResumeDetected()
    {
        if (!IsRunning) return;
        IpHelperNative.InvalidateRouteCache();
        report?.Invoke("PowerResume:ReverifyingTunnelRoutes");
        processResolver.ClearCache();
        var ad = adapter;
        if (ad is not null)
        {
            try { ConfigureTunnelAddresses(ad.Luid); } catch { }
            EnsureTunnelRoutesIntact();
        }
    }

    private void StopCore()
    {
        UnsubscribeEnvironmentEvents();

        try { dynamicGuard?.ClearPermits(); } catch { }
        try { dynamicGuard?.Dispose(); } catch { }
        dynamicGuard = null;

        try { runCts?.Cancel(); } catch { }
        udpQueue?.Writer.TryComplete();
        icmpQueue?.Writer.TryComplete();
        udpOwnerCache.Clear();

        if (routesAdded && adapter is not null)
        {
            routesAdded = false;
            try { IpHelperNative.DeleteRouteIgnoreMissing(adapter.Luid, IPAddress.Parse("0.0.0.0"), 1, PeerIpv4); } catch { }
            try { IpHelperNative.DeleteRouteIgnoreMissing(adapter.Luid, IPAddress.Parse("128.0.0.0"), 1, PeerIpv4); } catch { }
            try { IpHelperNative.DeleteRouteIgnoreMissing(adapter.Luid, IPAddress.Parse("::"), 1, PeerIpv6); } catch { }
            try { IpHelperNative.DeleteRouteIgnoreMissing(adapter.Luid, IPAddress.Parse("8000::"), 1, PeerIpv6); } catch { }
        }

        try { listenerV4?.Dispose(); } catch { }
        try { listenerV6?.Dispose(); } catch { }
        listenerV4 = null;
        listenerV6 = null;

        foreach (var kv in directUdpSessions)
        {
            if (directUdpSessions.TryRemove(kv.Key, out var udp))
                try { udp.Dispose(); } catch { }
        }
        foreach (var kv in proxyUdpSessions)
        {
            if (proxyUdpSessions.TryRemove(kv.Key, out var pudp))
                try { _ = pudp.DisposeAsync(); } catch { }
        }

        foreach (var kv in managedConnections)
        {
            try { kv.Value.Cts.Cancel(); } catch { }
        }

        try { session?.Dispose(); } catch { }
        session = null;

        if (packetLoopThread is not null && packetLoopThread.IsAlive)
            packetLoopThread.Join(TimeSpan.FromSeconds(2));
        packetLoopThread = null;

        try { adapter?.Dispose(); } catch { }
        adapter = null;
        try { library?.Dispose(); } catch { }
        library = null;

        if (firewallRuleAdded)
        {
            firewallRuleAdded = false;
            TryRemoveInboundFirewallRule();
        }
    }

    private unsafe void RunPacketLoop(CancellationToken ct)
    {
        var activeSession = session;
        var nat = natEngine;
        if (activeSession is null || nat is null) return;

        var waitEvent = activeSession.ReadWaitEvent;
        var workBuffer = new byte[WintunLibrary.MaxIpPacketSize];
        var rstBuffer = new byte[64];
        long lastReceiveErrorReport = long.MinValue / 2;
        var receiveErrorsSuppressed = 0;
        var statWindowStart = Environment.TickCount64;
        var statTableRefreshesStart = IpHelperNative.TableRefreshCount;
        long statPackets = 0, statTicks = 0, statMaxTicks = 0, statWaits = 0, statTimeouts = 0, statWaitTicks = 0;

        while (!ct.IsCancellationRequested)
        {
            if (!activeSession.TryReceivePacket(out var packetPtr, out var packetSize, out var err))
            {
                if (err == ErrorNoMoreItems)
                {
                    var waitStart = Stopwatch.GetTimestamp();
                    var wait = WaitForSingleObject(waitEvent, 100);
                    statWaits++;
                    statWaitTicks += Stopwatch.GetTimestamp() - waitStart;
                    if (wait == WaitTimeout) statTimeouts++;
                    if (wait is WaitObject0 or WaitTimeout) continue;
                    if (ct.IsCancellationRequested) break;
                    continue;
                }
                if (ct.IsCancellationRequested) break;
                receiveErrorsSuppressed++;
                var now = Environment.TickCount64;
                if (now - lastReceiveErrorReport >= 5000)
                {
                    report?.Invoke($"WintunReceiveError:{err} count={receiveErrorsSuppressed}");
                    lastReceiveErrorReport = now;
                    receiveErrorsSuppressed = 0;
                }
                Thread.Sleep(50);
                continue;
            }

            var packetStart = Stopwatch.GetTimestamp();
            try
            {
                var len = (int)packetSize;
                if (len <= 0 || len > workBuffer.Length) continue;
                new ReadOnlySpan<byte>(packetPtr, len).CopyTo(workBuffer);
                var packetSpan = workBuffer.AsSpan(0, len);

                var action = nat.ProcessPacket(
                    packetSpan,
                    EvaluatePacketPolicy,
                    rstBuffer,
                    out var rstLen,
                    out var udpFwd,
                    out var icmpFwd);

                switch (action)
                {
                    case PacketAction.InjectRewritten:
                        activeSession.TrySendPacket(packetSpan);
                        break;

                    case PacketAction.HoldSyn:
                        StartDirectPreconnect(nat, activeSession, packetSpan.ToArray(), ct);
                        break;

                    case PacketAction.InjectRst when rstLen > 0:
                        activeSession.TrySendPacket(rstBuffer.AsSpan(0, rstLen));
                        break;

                    case PacketAction.ForwardUdp:
                        // Socket work for UDP runs on its own worker so TCP packets never queue behind it.
                        var payload = workBuffer.AsSpan(udpFwd.PayloadOffset, udpFwd.PayloadLength).ToArray();
                        udpQueue?.Writer.TryWrite((udpFwd, payload));
                        break;

                    case PacketAction.ForwardIcmp:
                        // Forward ICMP Echo Requests (ping / tracert) asynchronously without stalling TCP/UDP.
                        var icmpBytes = workBuffer.AsSpan(icmpFwd.IcmpOffset, icmpFwd.IcmpLength).ToArray();
                        icmpQueue?.Writer.TryWrite((icmpFwd, icmpBytes));
                        break;
                }

                var elapsed = Stopwatch.GetTimestamp() - packetStart;
                statPackets++;
                statTicks += elapsed;
                if (elapsed > statMaxTicks) statMaxTicks = elapsed;
                var nowTicks = Environment.TickCount64;
                if (nowTicks - statWindowStart >= 10_000)
                {
                    var maxMs = statMaxTicks * 1000.0 / Stopwatch.Frequency;
                    var avgUs = statTicks * 1_000_000.0 / Stopwatch.Frequency / Math.Max(1, statPackets);
                    var busyRatio = statTicks / (double)Stopwatch.Frequency / ((nowTicks - statWindowStart) / 1000.0);
                    // Report only real trouble: the loop saturated or a single packet stalled it noticeably.
                    if (busyRatio >= 0.5 || maxMs >= 250)
                    {
                        var evalAvgUs = statEvalTicks * 1_000_000.0 / Stopwatch.Frequency / Math.Max(1, statEvalCount);
                        var evalMaxMs = statEvalMaxTicks * 1000.0 / Stopwatch.Frequency;
                        var busyMs = statTicks * 1000.0 / Stopwatch.Frequency;
                        var waitMs = statWaitTicks * 1000.0 / Stopwatch.Frequency;
                        var tableRefreshes = IpHelperNative.TableRefreshCount - statTableRefreshesStart;
                        report?.Invoke(
                            $"WintunSlowPacketLoop packets={statPackets} avgUs={avgUs:F0} maxMs={maxMs:F0} busyMs={busyMs:F0} " +
                            $"evals={statEvalCount} evalAvgUs={evalAvgUs:F0} evalMaxMs={evalMaxMs:F0} " +
                            $"tableRefreshes={tableRefreshes} waits={statWaits} timeouts={statTimeouts} waitMs={waitMs:F0}");
                    }
                    statWindowStart = nowTicks;
                    statTableRefreshesStart = IpHelperNative.TableRefreshCount;
                    statPackets = 0;
                    statTicks = 0;
                    statMaxTicks = 0;
                    statWaits = 0;
                    statTimeouts = 0;
                    statWaitTicks = 0;
                    statEvalCount = 0;
                    statEvalTicks = 0;
                    statEvalMaxTicks = 0;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                report?.Invoke($"WintunPacketLoopError:{ex.GetType().Name}");
            }
            finally
            {
                activeSession.ReleaseReceivePacket(packetPtr);
            }
        }
    }

    private (uint ProcessId, long CreationTime, PolicyDecision Decision) EvaluatePacketPolicy(
        bool isIpv6,
        ReadOnlySpan<byte> localAddr,
        ushort localPort,
        ReadOnlySpan<byte> remoteAddr,
        ushort remotePort,
        TransportProtocol protocol)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            return EvaluatePacketPolicyCore(isIpv6, localAddr, localPort, remoteAddr, remotePort, protocol);
        }
        finally
        {
            var elapsed = Stopwatch.GetTimestamp() - start;
            statEvalCount++;
            statEvalTicks += elapsed;
            if (elapsed > statEvalMaxTicks) statEvalMaxTicks = elapsed;
        }
    }

    // Outbound packets from AppRoute.Service itself can only enter the Wintun adapter if interface
    // binding failed or no non-tunnel route exists; relaying them back as Direct would cause an
    // infinite self-loop. Always block them immediately (local relay return packets are handled
    // before policy evaluation in PacketNatEngine).
    internal static PolicyDecision EvaluateSelfProcessDecision(ulong generation) =>
        new(RouteAction.Block, null, null, generation, "SelfProcessLoopGuard");

    private (uint ProcessId, long CreationTime, PolicyDecision Decision) EvaluatePacketPolicyCore(
        bool isIpv6,
        ReadOnlySpan<byte> localAddr,
        ushort localPort,
        ReadOnlySpan<byte> remoteAddr,
        ushort remotePort,
        TransportProtocol protocol)
    {
        var state = Volatile.Read(ref runtimeState);
        var selfPid = (uint)Environment.ProcessId;
        uint pid;
        bool found;
        ResolvedProcessInfo? proc = null;
        var procResolved = false;

        if (protocol == TransportProtocol.Tcp)
        {
            found = IpHelperNative.TryResolveTcpOwnerPid(isIpv6, localAddr, localPort, remoteAddr, remotePort, out pid);
        }
        else
        {
            var key = (isIpv6, localPort);
            var now = DateTime.UtcNow.Ticks;
            if (udpOwnerCache.TryGetValue(key, out var cached) &&
                (now - cached.CachedTicks) < (cached.Found ? UdpOwnerCacheTtlTicks : UdpNegativeCacheTtlTicks))
            {
                if (!cached.Found || cached.ProcessId is 0 or 4)
                    return (0, 0, EvaluateFallbackForUnknownPid(state, protocol));
                if (cached.ProcessId == selfPid)
                    return (selfPid, 0, EvaluateSelfProcessDecision(state.Generation));
                if (cached.Process is null)
                    return (cached.ProcessId, 0, EvaluateFallbackForUnknownPid(state, protocol, "ProcessExited"));

                if (cached.PolicyGeneration == state.Generation)
                {
                    if (!cached.HasRuleMatch)
                    {
                        return (cached.ProcessId, cached.Process.Identity.CreationTimeTicks,
                            new PolicyDecision(RouteAction.SystemDefault, null, null, state.Generation, "NoMatchingRule"));
                    }
                }
                else
                {
                    var hasRuleMatch = state.Policy.HasAnyRuleForProcess(cached.Process.Identity, cached.Process.VerifiedAncestors);
                    udpOwnerCache[key] = cached with { PolicyGeneration = state.Generation, HasRuleMatch = hasRuleMatch };
                    if (!hasRuleMatch)
                    {
                        return (cached.ProcessId, cached.Process.Identity.CreationTimeTicks,
                            new PolicyDecision(RouteAction.SystemDefault, null, null, state.Generation, "NoMatchingRule"));
                    }
                }

                found = true;
                pid = cached.ProcessId;
                proc = cached.Process;
                procResolved = true;
            }
            else
            {
                found = IpHelperNative.TryResolveUdpOwnerPid(isIpv6, localAddr, localPort, out pid);
                var hasRuleMatch = false;
                if (found && pid is not (0 or 4) && pid != selfPid)
                {
                    proc = processResolver.Resolve(pid);
                    if (proc is not null)
                        hasRuleMatch = state.Policy.HasAnyRuleForProcess(proc.Identity, proc.VerifiedAncestors);
                }
                procResolved = true;
                if (udpOwnerCache.Count >= MaxUdpOwnerCacheEntries)
                    PruneUdpOwnerCache(now);
                udpOwnerCache[key] = new UdpOwnerCacheEntry(found, pid, proc, state.Generation, hasRuleMatch, now);

                if (found && pid is not (0 or 4) && pid != selfPid && proc is not null && !hasRuleMatch)
                {
                    return (pid, proc.Identity.CreationTimeTicks,
                        new PolicyDecision(RouteAction.SystemDefault, null, null, state.Generation, "NoMatchingRule"));
                }
            }
        }

        if (!found || pid is 0 or 4)
            return (0, 0, EvaluateFallbackForUnknownPid(state, protocol));

        if (pid == selfPid)
            return (pid, 0, EvaluateSelfProcessDecision(state.Generation));

        if (!procResolved)
            proc = processResolver.Resolve(pid);
        if (proc is null)
            return (pid, 0, EvaluateFallbackForUnknownPid(state, protocol, "ProcessExited"));

        // Auto-exempt local loopback proxy listener processes (e.g. StrangeVPN, xray, Nekoray) from
        // global All Applications Proxy/Block rules so they never loop or lock out proxied apps.
        if (state.Policy.HasNonDirectDefaultRoute &&
            state.LocalProxyPorts.Length > 0 &&
            !state.Policy.HasExplicitRuleForProcess(proc.Identity, proc.VerifiedAncestors) &&
            IsLocalProxyProcess(pid, proc, state.LocalProxyPorts))
        {
            return (pid, proc.Identity.CreationTimeTicks,
                new PolicyDecision(RouteAction.Direct, null, null, state.Generation, "LocalProxyBypass"));
        }

        if (!state.Policy.HasAnyRuleForProcess(proc.Identity, proc.VerifiedAncestors))
            return (pid, proc.Identity.CreationTimeTicks, new PolicyDecision(RouteAction.SystemDefault, null, null, state.Generation, "NoMatchingRule"));

        var dstIp = new IPAddress(remoteAddr);
        var decision = state.Policy.Evaluate(new ConnectionRequest(
            proc.Identity,
            proc.VerifiedAncestors,
            dstIp,
            remotePort,
            protocol));

        // If this process has domain-conditioned rules (IncludeOnly or Exclude), defer TCP evaluation to
        // HandleAcceptedTcpAsync (so we always peek TLS SNI / HTTP Host before routing or pre-connecting)
        // and drop QUIC (UDP 443) so browsers cleanly fall back to TCP TLS 443 where SNI inspection works.
        if (state.Policy.HasDomainRulesForProcess(proc.Identity, proc.VerifiedAncestors))
        {
            if (protocol == TransportProtocol.Tcp)
            {
                decision = new PolicyDecision(RouteAction.SystemDefault, null, null, state.Generation, "DeferredForDomainInspection");
            }
            else if (protocol == TransportProtocol.Udp && remotePort == 443)
            {
                decision = new PolicyDecision(RouteAction.Block, null, null, state.Generation, "QuicDeferredToTcpForDomainRules");
            }
        }

        if (state.FailClosed && decision.Action == RouteAction.Proxy)
        {
            return (pid, proc.Identity.CreationTimeTicks,
                new PolicyDecision(RouteAction.Block, decision.RuleId, null, state.Generation, "ServiceFailClosed"));
        }

        return (pid, proc.Identity.CreationTimeTicks, decision with { Generation = state.Generation });
    }

    private static PolicyDecision EvaluateFallbackForUnknownPid(
        RuntimePolicyState state,
        TransportProtocol protocol,
        string defaultReason = "SystemOrUnknownPid")
    {
        if (!state.Policy.HasNonDirectDefaultRoute)
            return new PolicyDecision(RouteAction.SystemDefault, null, null, state.Generation, defaultReason);

        var decision = state.Policy.EvaluateDefaultRouteOnly(protocol);
        if (state.FailClosed && decision.Action == RouteAction.Proxy)
            return new PolicyDecision(RouteAction.Block, decision.RuleId, null, state.Generation, "ServiceFailClosed");
        return decision with { Generation = state.Generation };
    }

    private bool IsLocalProxyProcess(uint pid, ResolvedProcessInfo? proc, ushort[] localProxyPorts)
    {
        var now = DateTime.UtcNow.Ticks;
        HashSet<uint> pids;
        HashSet<string> paths;
        lock (localProxyBypassLock)
        {
            if (now - localProxyBypassCachedTicks >= LocalProxyBypassCacheTtlTicks)
            {
                var resolvedPids = IpHelperNative.ResolveListeningTcpPids(localProxyPorts);
                var resolvedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var listenerPid in resolvedPids)
                {
                    var info = processResolver.Resolve(listenerPid);
                    if (!string.IsNullOrWhiteSpace(info?.Identity.ExecutablePath))
                        resolvedPaths.Add(info.Identity.ExecutablePath);
                }
                localProxyListenerPids = resolvedPids;
                localProxyExePaths = resolvedPaths;
                localProxyBypassCachedTicks = now;
            }
            pids = localProxyListenerPids;
            paths = localProxyExePaths;
        }

        if (pids.Contains(pid))
            return true;
        if (proc is not null && paths.Contains(proc.Identity.ExecutablePath))
            return true;
        return false;
    }

    private void PruneUdpOwnerCache(long nowTicks)
    {
        foreach (var kv in udpOwnerCache)
        {
            var ttl = kv.Value.Found ? UdpOwnerCacheTtlTicks : UdpNegativeCacheTtlTicks;
            if ((nowTicks - kv.Value.CachedTicks) >= ttl)
                udpOwnerCache.TryRemove(kv.Key, out _);
        }
        if (udpOwnerCache.Count >= MaxUdpOwnerCacheEntries)
            udpOwnerCache.Clear();
    }

    private static readonly TimeSpan DirectConnectTimeout = TimeSpan.FromSeconds(10);

    // Connects upstream first and only then lets the app's SYN reach the relay listener. On failure the app
    // gets a RST right away, so it can try its next address (IPv6 -> IPv4 fallback) as it would without us.
    private void StartDirectPreconnect(PacketNatEngine nat, WintunSession activeSession, byte[] heldSyn, CancellationToken ct)
    {
        var isIpv6 = (heldSyn[0] >> 4) == 6;
        var l4Offset = isIpv6 ? 40 : (heldSyn[0] & 0x0F) * 4;
        var clientPort = (ushort)((heldSyn[l4Offset] << 8) | heldSyn[l4Offset + 1]);
        if (!nat.TryGetTcpFlow(isIpv6, clientPort, out var flow) || flow.ConnectState != TcpNatFlow.ConnectPending)
            return;

        _ = Task.Run(async () =>
        {
            var target = flow.OriginalDestination;
            var sock = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                BindUpstreamSocket(sock, target);
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeout.CancelAfter(DirectConnectTimeout);
                    await sock.ConnectAsync(new IPEndPoint(target, flow.OriginalDestinationPort), timeout.Token);
                }

                if (flow.Closed || flow.Revoked)
                {
                    sock.Dispose();
                    return;
                }
                Volatile.Write(ref flow.PreconnectedSocket, sock);
                flow.ConnectState = TcpNatFlow.ConnectReady;
                Volatile.Write(ref flow.LastActivityTicks, DateTime.UtcNow.Ticks);
                activeSession.TrySendPacket(heldSyn);
            }
            catch
            {
                sock.Dispose();
                flow.ConnectState = TcpNatFlow.ConnectNotHeld;
                flow.Closed = true;
                if (ct.IsCancellationRequested) return;
                var rst = new byte[80];
                var rstLen = nat.BuildRstForHeldSyn(flow, heldSyn, rst);
                if (rstLen > 0)
                    activeSession.TrySendPacket(rst.AsSpan(0, rstLen));
            }
        }, CancellationToken.None);
    }

    private async Task RunUdpForwardLoopAsync(ChannelReader<(UdpForwardPacket Packet, byte[] Payload)> reader, CancellationToken ct)
    {
        try
        {
            var selfPid = (uint)Environment.ProcessId;
            await foreach (var (udp, payload) in reader.ReadAllAsync(ct))
            {
                // The service's own datagrams reaching the tunnel means interface binding did not apply;
                // relaying them again would only feed them back into the tunnel.
                if (udp.ProcessId == selfPid)
                    continue;
                try
                {
                    if (udp.Decision.Action == RouteAction.Proxy)
                        ForwardUdpViaSocks5(udp, payload, ct);
                    else
                        ForwardUdpDirect(udp, payload, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    report?.Invoke($"WintunUdpForwardError:{ex.GetType().Name}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void ForwardUdpViaSocks5(UdpForwardPacket udp, byte[] payload, CancellationToken ct)
    {
        var state = Volatile.Read(ref runtimeState);
        if (state.FailClosed || udp.Decision.RuleId is null || udp.Decision.ProxyId is null)
            return;

        var key = (udp.IsIpv6, udp.SourcePort);
        if (proxyUdpSessions.TryGetValue(key, out var existing))
        {
            if (existing.SocksSession.IsAlive && existing.Generation == state.Generation)
            {
                Volatile.Write(ref existing.LastActivityTicks, DateTime.UtcNow.Ticks);
                existing.Destination = $"{udp.DestinationAddress}:{udp.DestinationPort}";
                try
                {
                    var sent = existing.SocksSession.SendDatagram(udp.DestinationAddress, udp.DestinationPort, payload);
                    if (sent > 0) Interlocked.Add(ref existing.BytesSent, payload.Length);
                }
                catch { }
                return;
            }
            if (proxyUdpSessions.TryRemove(key, out var dead))
            {
                RecordRecentConnection(dead.ToDto("Closed", DateTimeOffset.UtcNow));
                _ = dead.DisposeAsync();
            }
        }

        if (proxyUdpSessions.Count >= MaxProxyUdpSessions || !proxyUdpOpening.TryAdd(key, 1))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var chain = state.Policy.GetProxyChain(udp.Decision)
                    .Where(static p => p.Protocol == ProxyProtocol.Socks5 && p.EnableUdpAssociate)
                    .ToArray();
                Socks5UdpAssociateSession? opened = null;
                ProxyDefinition? chosen = null;

                foreach (var proxy in chain)
                {
                    state.Credentials.TryGetValue(proxy.Id, out var creds);
                    if (proxy.HasCredentials != (creds is not null)) continue;
                    try
                    {
                        opened = await Socks5UdpAssociateSession.OpenAsync(
                            proxy,
                            creds,
                            beforeControlConnect: sock => BindUpstreamSocketForProxy(sock, proxy),
                            beforeUdpBind: sock => BindUpstreamSocketForProxy(sock, proxy),
                            ct);
                        chosen = proxy;
                        break;
                    }
                    catch (ProxyConnectException ex)
                    {
                        report?.Invoke($"UdpAssociateFailed:{ex.Reason}");
                    }
                }

                if (opened is null || chosen is null)
                    return; // Fail-closed: NEVER fall back to Direct UDP!

                var udpConnId = unchecked((ulong)Interlocked.Increment(ref nextUdpConnectionId));
                var wrapped = new ProxyUdpNatSession(
                    udpConnId,
                    udp.IsIpv6,
                    udp.SourcePort,
                    udp.ProcessId,
                    ResolveShortProcessName(udp.ProcessId),
                    udp.Decision.RuleId.Value,
                    chosen.Id,
                    $"{udp.DestinationAddress}:{udp.DestinationPort}",
                    state.Generation,
                    opened);
                if (!proxyUdpSessions.TryAdd(key, wrapped))
                {
                    await wrapped.DisposeAsync();
                    return;
                }

                try
                {
                    var sent = opened.SendDatagram(udp.DestinationAddress, udp.DestinationPort, payload);
                    if (sent > 0)
                    {
                        Interlocked.Add(ref wrapped.BytesSent, payload.Length);
                        var appBucket = GetOrAddAppBucket(wrapped.ProcessName, null);
                        RecordProxyBytes(wrapped.ProxyId, appBucket, payload.Length, 0);
                    }
                }
                catch { }

                var routeBucket = proxyRouteTraffic.GetOrAdd(wrapped.ProxyId, static _ => new RouteTrafficBucket());
                Interlocked.Increment(ref routeBucket.TotalConnections);
                Interlocked.Increment(ref routeBucket.ActiveFlows);
                try
                {
                    await RunProxyUdpReceiveLoopAsync(key, wrapped, ct);
                }
                finally
                {
                    Interlocked.Decrement(ref routeBucket.ActiveFlows);
                }
            }
            finally
            {
                proxyUdpOpening.TryRemove(key, out _);
            }
        }, ct);
    }

    private async Task RunProxyUdpReceiveLoopAsync((bool IsIpv6, ushort ClientPort) key, ProxyUdpNatSession natSession, CancellationToken ct)
    {
        var recvBuf = new byte[65535];
        var pktBuf = new byte[65535];
        try
        {
            while (!ct.IsCancellationRequested && natSession.SocksSession.IsAlive)
            {
                var item = await natSession.SocksSession.ReceiveDatagramAsync(recvBuf, ct);
                if (item is null) break;

                Volatile.Write(ref natSession.LastActivityTicks, DateTime.UtcNow.Ticks);
                var nat = natEngine;
                var activeSession = session;
                if (nat is null || activeSession is null) break;

                var (srcAddr, srcPort, payload) = item.Value;
                if (natSession.IsIpv6 && srcAddr.AddressFamily != AddressFamily.InterNetworkV6) continue;
                if (!natSession.IsIpv6 && srcAddr.AddressFamily != AddressFamily.InterNetwork) continue;

                var len = nat.BuildUdpReplyPacket(
                    natSession.IsIpv6,
                    srcAddr,
                    srcPort,
                    natSession.ClientPort,
                    payload,
                    pktBuf);
                if (len > 0)
                {
                    Interlocked.Add(ref natSession.BytesReceived, payload.Length);
                    var appBucket = GetOrAddAppBucket(natSession.ProcessName, null);
                    RecordProxyBytes(natSession.ProxyId, appBucket, 0, payload.Length);
                    activeSession.TrySendPacket(pktBuf.AsSpan(0, len));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        finally
        {
            if (proxyUdpSessions.TryRemove(key, out var removed))
            {
                RecordRecentConnection(removed.ToDto("Closed", DateTimeOffset.UtcNow));
                await removed.DisposeAsync();
            }
        }
    }

    private void ForwardUdpDirect(UdpForwardPacket udp, ReadOnlySpan<byte> payload, CancellationToken ct)
    {
        var key = (udp.IsIpv6, udp.SourcePort);
        if (!directUdpSessions.TryGetValue(key, out var natSession))
        {
            var af = udp.IsIpv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
            var sock = new Socket(af, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                sock.Bind(new IPEndPoint(udp.IsIpv6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
                uint boundIfIndex = 0;
                if (!TryBindUpstreamSocket(sock, udp.DestinationAddress, ref boundIfIndex))
                {
                    sock.Dispose();
                    return;
                }
                var (udpProcName, udpExePath) = ResolveProcessNameAndPath(udp.ProcessId);
                natSession = new UdpNatSession(udp.IsIpv6, udp.SourcePort, sock, boundIfIndex, udpProcName, udpExePath);
                if (!directUdpSessions.TryAdd(key, natSession))
                {
                    natSession.Dispose();
                    if (!directUdpSessions.TryGetValue(key, out natSession)) return;
                }
                else
                {
                    Interlocked.Increment(ref directRouteTraffic.TotalConnections);
                    _ = Task.Run(() => RunDirectUdpReceiveLoopAsync(key, natSession, ct), ct);
                }
            }
            catch
            {
                sock.Dispose();
                return;
            }
        }

        Volatile.Write(ref natSession.LastActivityTicks, DateTime.UtcNow.Ticks);
        try
        {
            var boundIfIndex = natSession.LastBoundIfIndex;
            if (!TryBindUpstreamSocket(natSession.Socket, udp.DestinationAddress, ref boundIfIndex))
                return;
            natSession.LastBoundIfIndex = boundIfIndex;
            natSession.Socket.SendTo(payload, SocketFlags.None, new IPEndPoint(udp.DestinationAddress, udp.DestinationPort));
            var appBucket = GetOrAddAppBucket(natSession.ProcessName, natSession.ExecutablePath);
            RecordDirectBytes(appBucket, payload.Length, 0);
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task RunDirectUdpReceiveLoopAsync((bool IsIpv6, ushort ClientPort) key, UdpNatSession natSession, CancellationToken ct)
    {
        var recvBuf = new byte[65535];
        var pktBuf = new byte[65535];
        EndPoint remoteEp = new IPEndPoint(natSession.IsIpv6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await natSession.Socket.ReceiveFromAsync(recvBuf, SocketFlags.None, remoteEp, ct);
                Volatile.Write(ref natSession.LastActivityTicks, DateTime.UtcNow.Ticks);
                if (result.ReceivedBytes <= 0 || result.RemoteEndPoint is not IPEndPoint sender) continue;

                var nat = natEngine;
                var activeSession = session;
                if (nat is null || activeSession is null) break;

                var srcAddr = sender.Address;
                if (!natSession.IsIpv6 && srcAddr.IsIPv4MappedToIPv6) srcAddr = srcAddr.MapToIPv4();
                var len = nat.BuildUdpReplyPacket(
                    natSession.IsIpv6,
                    srcAddr,
                    (ushort)sender.Port,
                    natSession.ClientPort,
                    recvBuf.AsSpan(0, result.ReceivedBytes),
                    pktBuf);
                if (len > 0)
                {
                    var appBucket = GetOrAddAppBucket(natSession.ProcessName, natSession.ExecutablePath);
                    RecordDirectBytes(appBucket, 0, result.ReceivedBytes);
                    activeSession.TrySendPacket(pktBuf.AsSpan(0, len));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        finally
        {
            if (directUdpSessions.TryRemove(key, out var removed))
                removed.Dispose();
        }
    }

    private async Task RunIcmpForwardLoopAsync(
        ChannelReader<(IcmpForwardPacket Packet, byte[] IcmpBytes)> reader,
        CancellationToken ct)
    {
        try
        {
            await foreach (var (icmp, icmpBytes) in reader.ReadAllAsync(ct))
            {
                var state = Volatile.Read(ref runtimeState);
                // SOCKS5 cannot tunnel ICMP. Forward directly via the physical NIC only when global routing is Direct
                // so Global Proxy (TUN) and Global Block (Kill Switch) never leak the host's real IP via ping/tracert.
                if (state.FailClosed ||
                    state.Policy.DefaultRouteAction is not (RouteAction.Direct or RouteAction.SystemDefault))
                {
                    continue;
                }

                if (icmpBytes.Length < 8 || !icmpConcurrency.Wait(0))
                    continue;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await ForwardIcmpProbeAsync(icmp, icmpBytes, ct);
                    }
                    finally
                    {
                        try { icmpConcurrency.Release(); } catch (ObjectDisposedException) { }
                    }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ForwardIcmpProbeAsync(IcmpForwardPacket icmp, byte[] icmpBytes, CancellationToken ct)
    {
        var reqId = BinaryPrimitives.ReadUInt16BigEndian(icmpBytes.AsSpan(4, 2));
        var reqSeq = BinaryPrimitives.ReadUInt16BigEndian(icmpBytes.AsSpan(6, 2));

        var af = icmp.IsIpv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        var proto = icmp.IsIpv6 ? ProtocolType.IcmpV6 : ProtocolType.Icmp;
        using var sock = new Socket(af, SocketType.Raw, proto);
        try
        {
            sock.Bind(new IPEndPoint(icmp.IsIpv6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
            uint boundIfIndex = 0;
            if (!TryBindUpstreamSocket(sock, icmp.DestinationAddress, ref boundIfIndex))
                return;

            sock.Ttl = icmp.Ttl > 0 ? icmp.Ttl : (short)64;
            if (!icmp.IsIpv6 && icmp.DontFragment)
                sock.DontFragment = true;

            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(4));

            await sock.SendToAsync(icmpBytes, SocketFlags.None, new IPEndPoint(icmp.DestinationAddress, 0), probeCts.Token);

            var recvBuf = new byte[4096];
            var outBuf = new byte[4096];
            EndPoint anyRemote = new IPEndPoint(icmp.IsIpv6 ? IPAddress.IPv6Any : IPAddress.Any, 0);

            while (!probeCts.IsCancellationRequested)
            {
                var res = await sock.ReceiveFromAsync(recvBuf, SocketFlags.None, anyRemote, probeCts.Token);
                if (res.ReceivedBytes <= 0) continue;

                var nat = natEngine;
                var activeSession = session;
                if (nat is null || activeSession is null) break;

                if (!icmp.IsIpv6)
                {
                    if (!TryMatchIcmpV4Reply(
                            recvBuf.AsSpan(0, res.ReceivedBytes),
                            icmp.DestinationAddress,
                            reqId,
                            reqSeq,
                            out var replySrc,
                            out var replyTtl,
                            out var icmpOffset,
                            out var icmpLen))
                    {
                        continue;
                    }

                    var pktLen = nat.BuildIcmpReplyPacket(
                        isIpv6: false,
                        replySrc,
                        replyTtl,
                        recvBuf.AsSpan(icmpOffset, icmpLen),
                        outBuf);
                    if (pktLen > 0)
                        activeSession.TrySendPacket(outBuf.AsSpan(0, pktLen));
                    break;
                }
                else
                {
                    if (res.RemoteEndPoint is not IPEndPoint senderEp)
                        continue;

                    if (!TryMatchIcmpV6Reply(
                            recvBuf.AsSpan(0, res.ReceivedBytes),
                            senderEp.Address,
                            icmp.DestinationAddress,
                            reqId,
                            reqSeq))
                    {
                        continue;
                    }

                    var pktLen = nat.BuildIcmpReplyPacket(
                        isIpv6: true,
                        senderEp.Address,
                        ttl: 64,
                        recvBuf.AsSpan(0, res.ReceivedBytes),
                        outBuf);
                    if (pktLen > 0)
                        activeSession.TrySendPacket(outBuf.AsSpan(0, pktLen));
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    internal static bool TryMatchIcmpV4Reply(
        ReadOnlySpan<byte> rawIpv4Packet,
        IPAddress expectedTarget,
        ushort requestId,
        ushort requestSeq,
        out IPAddress replySource,
        out byte replyTtl,
        out int icmpOffset,
        out int icmpLength)
    {
        replySource = IPAddress.None;
        replyTtl = 64;
        icmpOffset = 0;
        icmpLength = 0;

        if (rawIpv4Packet.Length < 28 || (rawIpv4Packet[0] >> 4) != 4)
            return false;

        var ihl = (rawIpv4Packet[0] & 0x0F) * 4;
        var totalLen = BinaryPrimitives.ReadUInt16BigEndian(rawIpv4Packet.Slice(2, 2));
        if (ihl < 20 || totalLen < ihl + 8 || totalLen > rawIpv4Packet.Length || rawIpv4Packet[9] != 1)
            return false;

        var icmp = rawIpv4Packet.Slice(ihl, totalLen - ihl);
        var type = icmp[0];

        if (type == 0) // Echo Reply
        {
            var id = BinaryPrimitives.ReadUInt16BigEndian(icmp.Slice(4, 2));
            var seq = BinaryPrimitives.ReadUInt16BigEndian(icmp.Slice(6, 2));
            if (id != requestId || seq != requestSeq)
                return false;

            var src = new IPAddress(rawIpv4Packet.Slice(12, 4));
            if (!src.Equals(expectedTarget))
                return false;

            replySource = src;
            replyTtl = rawIpv4Packet[8];
            icmpOffset = ihl;
            icmpLength = icmp.Length;
            return true;
        }

        if (type is 3 or 11 && icmp.Length >= 8 + 20 + 8 && (icmp[8] >> 4) == 4) // Dest Unreachable / Time Exceeded
        {
            var embIhl = (icmp[8] & 0x0F) * 4;
            if (embIhl < 20 || icmp.Length < 8 + embIhl + 8 || icmp[8 + 9] != 1)
                return false;

            var embDst = new IPAddress(icmp.Slice(8 + 16, 4));
            if (!embDst.Equals(expectedTarget))
                return false;

            var embIcmp = icmp.Slice(8 + embIhl, 8);
            if (embIcmp[0] != 8) return false;
            var embId = BinaryPrimitives.ReadUInt16BigEndian(embIcmp.Slice(4, 2));
            var embSeq = BinaryPrimitives.ReadUInt16BigEndian(embIcmp.Slice(6, 2));
            if (embId != requestId || embSeq != requestSeq)
                return false;

            replySource = new IPAddress(rawIpv4Packet.Slice(12, 4));
            replyTtl = rawIpv4Packet[8];
            icmpOffset = ihl;
            icmpLength = icmp.Length;
            return true;
        }

        return false;
    }

    internal static bool TryMatchIcmpV6Reply(
        ReadOnlySpan<byte> rawIcmpV6,
        IPAddress senderAddress,
        IPAddress expectedTarget,
        ushort requestId,
        ushort requestSeq)
    {
        if (rawIcmpV6.Length < 8)
            return false;

        var type = rawIcmpV6[0];
        if (type == 129) // ICMPv6 Echo Reply
        {
            var id = BinaryPrimitives.ReadUInt16BigEndian(rawIcmpV6.Slice(4, 2));
            var seq = BinaryPrimitives.ReadUInt16BigEndian(rawIcmpV6.Slice(6, 2));
            return id == requestId && seq == requestSeq && senderAddress.Equals(expectedTarget);
        }

        if (type is 1 or 3 && rawIcmpV6.Length >= 8 + 40 + 8 && (rawIcmpV6[8] >> 4) == 6 && rawIcmpV6[8 + 6] == 58)
        {
            var embDst = new IPAddress(rawIcmpV6.Slice(8 + 24, 16));
            if (!embDst.Equals(expectedTarget))
                return false;

            var embIcmp = rawIcmpV6.Slice(8 + 40, 8);
            if (embIcmp[0] != 128) return false;
            var embId = BinaryPrimitives.ReadUInt16BigEndian(embIcmp.Slice(4, 2));
            var embSeq = BinaryPrimitives.ReadUInt16BigEndian(embIcmp.Slice(6, 2));
            return embId == requestId && embSeq == requestSeq;
        }

        return false;
    }

    private async Task RunRelayAcceptLoopAsync(CancellationToken ct)
    {
        var channel = Channel.CreateBounded<(Socket Client, bool IsIpv6)>(new BoundedChannelOptions(MaxPendingSockets)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        var workers = Enumerable.Range(0, MaxActiveWorkers)
            .Select(_ => RelayWorkerAsync(channel.Reader, ct))
            .ToArray();

        var acceptTasks = new List<Task>();
        if (listenerV4 is not null) acceptTasks.Add(AcceptSocketLoopAsync(listenerV4, false, channel.Writer, ct));
        if (listenerV6 is not null) acceptTasks.Add(AcceptSocketLoopAsync(listenerV6, true, channel.Writer, ct));

        try
        {
            await Task.WhenAll(acceptTasks);
        }
        finally
        {
            channel.Writer.TryComplete();
            await Task.WhenAll(workers);
        }
    }

    private static async Task AcceptSocketLoopAsync(
        Socket listener,
        bool isIpv6,
        ChannelWriter<(Socket, bool)> writer,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket accepted;
            try { accepted = await listener.AcceptAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }

            accepted.NoDelay = true;
            if (!writer.TryWrite((accepted, isIpv6)))
                accepted.Dispose();
        }
    }

    private async Task RelayWorkerAsync(ChannelReader<(Socket Client, bool IsIpv6)> reader, CancellationToken ct)
    {
        await foreach (var (client, isIpv6) in reader.ReadAllAsync())
        {
            using (client)
            {
                if (ct.IsCancellationRequested) continue;
                try { await HandleAcceptedTcpAsync(client, isIpv6, ct); }
                catch (ProxyConnectException ex) { report?.Invoke(ex.Reason.ToString()); }
                catch (OperationCanceledException) { }
                catch (IOException ex) when (IsBenignRelayDisconnect(ex)) { }
                catch (SocketException ex) when (IsBenignRelayDisconnect(ex)) { }
                catch (IOException) { ReportRateLimitedRelayError(isSocketError: false); }
                catch (SocketException) { ReportRateLimitedRelayError(isSocketError: true); }
            }
        }
    }

    private static bool IsBenignRelayDisconnect(Exception ex)
    {
        var sockEx = ex as SocketException ?? ex.InnerException as SocketException;
        if (sockEx is null) return false;
        return sockEx.SocketErrorCode is
            SocketError.ConnectionReset or
            SocketError.ConnectionAborted or
            SocketError.Shutdown or
            SocketError.OperationAborted or
            SocketError.NetworkUnreachable or
            SocketError.HostUnreachable or
            SocketError.TimedOut;
    }

    private void ReportRateLimitedRelayError(bool isSocketError)
    {
        var now = Environment.TickCount64;
        string? message = null;
        lock (relayErrorLock)
        {
            if (isSocketError)
            {
                suppressedRelaySocketErrors++;
                if (now - lastRelaySocketErrorTick >= RelayErrorReportIntervalMs)
                {
                    message = suppressedRelaySocketErrors == 1
                        ? "WintunRelaySocketError"
                        : $"WintunRelaySocketError count={suppressedRelaySocketErrors}";
                    lastRelaySocketErrorTick = now;
                    suppressedRelaySocketErrors = 0;
                }
            }
            else
            {
                suppressedRelayIoErrors++;
                if (now - lastRelayIoErrorTick >= RelayErrorReportIntervalMs)
                {
                    message = suppressedRelayIoErrors == 1
                        ? "WintunRelayIoError"
                        : $"WintunRelayIoError count={suppressedRelayIoErrors}";
                    lastRelayIoErrorTick = now;
                    suppressedRelayIoErrors = 0;
                }
            }
        }
        if (message is not null)
            report?.Invoke(message);
    }

    private async Task HandleAcceptedTcpAsync(Socket client, bool isIpv6, CancellationToken ct)
    {
        if (client.RemoteEndPoint is not IPEndPoint remoteEp) return;
        var clientPort = (ushort)remoteEp.Port;
        var nat = natEngine;
        if (nat is null || !nat.TryGetTcpFlow(isIpv6, clientPort, out var flow))
            return;

        try
        {
            var state = Volatile.Read(ref runtimeState);
            var decision = flow.Decision;
            ReadOnlyMemory<byte> initialClientBytes = default;
            string? inspectedDomain = null;

            // If this process has domain-conditioned rules, inspect initial TLS SNI / HTTP Host on the live stream.
            if (flow.ProcessId is not (0 or 4))
            {
                var proc = processResolver.Resolve(flow.ProcessId);
                if (proc is not null && state.Policy.HasDomainRulesForProcess(proc.Identity, proc.VerifiedAncestors))
                {
                    var peekBuf = new byte[4096];
                    using var peekCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    peekCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
                    try
                    {
                        var read = await client.ReceiveAsync(peekBuf, SocketFlags.None, peekCts.Token);
                        if (read > 0)
                        {
                            initialClientBytes = peekBuf.AsMemory(0, read);
                            TlsSniInspector.TryExtractDomain(initialClientBytes.Span, out inspectedDomain);
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

                    decision = state.Policy.Evaluate(new ConnectionRequest(
                        proc.Identity,
                        proc.VerifiedAncestors,
                        flow.OriginalDestination,
                        flow.OriginalDestinationPort,
                        TransportProtocol.Tcp,
                        inspectedDomain));
                    if (state.FailClosed && decision.Action == RouteAction.Proxy)
                        return;
                }
            }

            if (decision.Action == RouteAction.Block)
                return;

            if (decision.Action == RouteAction.Proxy)
            {
                if (state.FailClosed || decision.RuleId is null || decision.ProxyId is null)
                {
                    report?.Invoke("StaleOrUnknownPolicy");
                    return;
                }

                var chain = state.Policy.GetProxyChain(decision);
                if (chain.Count == 0 || !state.Policy.ContainsProxyRule(decision.RuleId.Value, chain[0].Id))
                {
                    report?.Invoke("StaleOrUnknownPolicy");
                    return;
                }

                // Prefer credible domain (if extracted) or original literal IP for SOCKS5/HTTP CONNECT destination.
                var destHost = !string.IsNullOrWhiteSpace(inspectedDomain)
                    ? inspectedDomain
                    : flow.OriginalDestination.ToString();
                var destination = new DestinationEndpoint(destHost, flow.OriginalDestinationPort);

                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                await using var connected = await proxyConnector.ConnectChainAsync(
                    chain,
                    state.Credentials,
                    destination,
                    beforeConnect: (sock, chosenProxy) => BindUpstreamSocketForProxy(sock, chosenProxy),
                    connCts.Token) is var (upstreamSession, selectedProxy)
                    ? upstreamSession
                    : throw new InvalidOperationException();

                var (procName, exePath) = ResolveProcessNameAndPath(flow.ProcessId);
                var appBucket = GetOrAddAppBucket(procName, exePath);
                var routeBucket = proxyRouteTraffic.GetOrAdd(selectedProxy.Id, static _ => new RouteTrafficBucket());

                var entry = new ManagedConnectionEntry(
                    flow.FlowId,
                    flow.ProcessId,
                    procName,
                    decision.RuleId.Value,
                    selectedProxy.Id,
                    $"{destination.Host}:{destination.Port}",
                    state.Generation,
                    DateTimeOffset.UtcNow,
                    connCts);

                managedConnections[flow.FlowId] = entry;
                Interlocked.Increment(ref routeBucket.TotalConnections);
                Interlocked.Increment(ref routeBucket.ActiveFlows);
                if (appBucket is not null) Interlocked.Increment(ref appBucket.ActiveFlows);
                try
                {
                    await RelayPump.RunAsync(
                        client,
                        connected,
                        connCts.Token,
                        sent =>
                        {
                            Interlocked.Add(ref entry.BytesSent, sent);
                            RecordProxyBytes(selectedProxy.Id, appBucket, sent, 0);
                        },
                        received =>
                        {
                            Interlocked.Add(ref entry.BytesReceived, received);
                            RecordProxyBytes(selectedProxy.Id, appBucket, 0, received);
                        },
                        initialClientBytes);
                }
                finally
                {
                    Interlocked.Decrement(ref routeBucket.ActiveFlows);
                    if (appBucket is not null) Interlocked.Decrement(ref appBucket.ActiveFlows);
                    if (managedConnections.TryRemove(flow.FlowId, out var finished))
                        RecordRecentConnection(finished.ToDto("Closed", DateTimeOffset.UtcNow));
                }
                return;
            }

            // RouteAction.SystemDefault or RouteAction.Direct -> direct TCP bound to physical egress NIC.
            var (directProcName, directExePath) = ResolveProcessNameAndPath(flow.ProcessId);
            var directAppBucket = GetOrAddAppBucket(directProcName, directExePath);
            var targetIp = flow.OriginalDestination;
            var directSock = flow.TakePreconnectedSocket();
            var preconnected = directSock is not null;
            directSock ??= new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                if (!preconnected)
                {
                    BindUpstreamSocket(directSock, targetIp);
                    using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectTimeout.CancelAfter(DirectConnectTimeout);
                    await directSock.ConnectAsync(new IPEndPoint(targetIp, flow.OriginalDestinationPort), connectTimeout.Token);
                }

                Interlocked.Increment(ref directRouteTraffic.TotalConnections);
                Interlocked.Increment(ref directRouteTraffic.ActiveFlows);
                if (directAppBucket is not null) Interlocked.Increment(ref directAppBucket.ActiveFlows);
                try
                {
                    await using var directSession = new ProxySession(directSock, new NetworkStream(directSock, ownsSocket: false));
                    await RelayPump.RunAsync(
                        client,
                        directSession,
                        ct,
                        sent => RecordDirectBytes(directAppBucket, sent, 0),
                        received => RecordDirectBytes(directAppBucket, 0, received),
                        initialClientBytes: initialClientBytes);
                }
                finally
                {
                    Interlocked.Decrement(ref directRouteTraffic.ActiveFlows);
                    if (directAppBucket is not null) Interlocked.Decrement(ref directAppBucket.ActiveFlows);
                }
            }
            catch
            {
                directSock.Dispose();
                throw;
            }
        }
        finally
        {
            // A pre-connected socket left unused (block, proxy or domain-inspection outcome) must not linger.
            flow.TakePreconnectedSocket()?.Dispose();
            nat.MarkFlowClosed(isIpv6, clientPort);
        }
    }

    private async Task RunCleanupLoopAsync(CancellationToken ct)
    {
        var udpIdleTicks = TimeSpan.FromSeconds(60).Ticks;
        var lastUtc = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }

            var nowUtc = DateTime.UtcNow;
            if ((nowUtc - lastUtc) > TimeSpan.FromSeconds(20))
                OnPowerResumeDetected();
            lastUtc = nowUtc;

            natEngine?.CleanupExpiredFlows(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(15));

            var now = DateTime.UtcNow.Ticks;
            PruneUdpOwnerCache(now);
            foreach (var kv in directUdpSessions)
            {
                if ((now - Volatile.Read(ref kv.Value.LastActivityTicks)) >= udpIdleTicks &&
                    directUdpSessions.TryRemove(kv.Key, out var stale))
                {
                    try { stale.Dispose(); } catch { }
                }
            }
            foreach (var kv in proxyUdpSessions)
            {
                if ((!kv.Value.SocksSession.IsAlive || (now - Volatile.Read(ref kv.Value.LastActivityTicks)) >= udpIdleTicks) &&
                    proxyUdpSessions.TryRemove(kv.Key, out var stale))
                {
                    RecordRecentConnection(stale.ToDto("Closed", DateTimeOffset.UtcNow));
                    try { await stale.DisposeAsync(); } catch { }
                }
            }
        }
    }

    private static Socket CreateBoundListener(IPAddress address)
    {
        var sock = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            sock.DualMode = false;
        try
        {
            sock.Bind(new IPEndPoint(address, 0));
            sock.Listen(MaxPendingSockets);
            return sock;
        }
        catch
        {
            sock.Dispose();
            throw;
        }
    }

    private void EnsureInboundFirewallRule()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return;

        TryRemoveInboundFirewallRule();
        var args = $"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow protocol=TCP " +
                   $"localip={TunnelIpv4},{TunnelIpv6} remoteip={PeerIpv4},{PeerIpv6} program=\"{exe}\" enable=yes profile=any";
        if (RunNetsh(args) == 0)
            firewallRuleAdded = true;
    }

    public static void TryRemoveInboundFirewallRule()
    {
        _ = RunNetsh($"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");
    }

    private static int RunNetsh(string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (p is null) return -1;
            p.WaitForExit(5000);
            return p.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
}
