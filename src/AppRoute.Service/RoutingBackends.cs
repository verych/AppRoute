using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Core;
using AppRoute.DriverControl;
using AppRoute.Proxy;
using AppRoute.Wintun;
using Microsoft.Extensions.Logging;

namespace AppRoute.Service;

internal interface IRoutingBackend : IAsyncDisposable
{
    string Name { get; }
    bool RequiresProcessPolling { get; }
    Task BackgroundTask { get; }
    int ActiveConnectionCount { get; }
    Action<Socket, IPAddress>? BeforeUpstreamConnect { get; }
    Action<Socket, ProxyDefinition>? BeforeProxyConnect { get; }
    (bool Conflict, string? Detail) GetVpnConflictStatus();
    ResolvedProcessInfo? ResolveLocalClientProcess(bool isIpv6, bool isTcp, IPAddress localAddress, ushort localPort);

    void Start(CancellationToken stoppingToken, Func<ulong, ulong> nextGeneration, Func<ulong> getActiveGeneration, Action<ulong> setActiveGeneration);
    void ValidatePolicy(PolicyDefinition definition);
    void ApplyPolicy(PolicyDefinition rawPolicy, CompiledPolicy compiled, IReadOnlyDictionary<Guid, ProxyCredentials> creds, Func<ulong, ulong> nextGeneration, Action<ulong> setActiveGeneration);
    void EnterFailClosed(PolicyDefinition policy, Func<ulong, ulong> nextGeneration, Action<ulong> setActiveGeneration);
    void PollLiveProcesses(PolicyDefinition activePolicy, Func<ulong, ulong> nextGeneration, Action<ulong> setActiveGeneration);
    void ApplyStopGuards(PolicyDefinition? activePolicy, Func<ulong, ulong> nextGeneration, Action<ulong> setActiveGeneration);
    DriverStatus QueryStatus();
    ActiveConnectionDto[] GetActiveConnections();
    bool TryDisconnect(ulong connectionId);
    TrafficSnapshotDto? GetTrafficSnapshot();
    void ResetTrafficStats();
    void LoadTrafficState(string? json);
    string? ExportTrafficStateJson();
}

internal sealed class WintunRoutingBackend(ILogger logger) : IRoutingBackend
{
    private readonly WintunTunnelEngine engine = new(code => logger.LogWarning("Wintun event {Code}", code));

    public string Name => "Wintun";
    public bool RequiresProcessPolling => false;
    public Task BackgroundTask => Task.CompletedTask;
    public int ActiveConnectionCount => engine.ActiveManagedConnections;
    public Action<Socket, IPAddress>? BeforeUpstreamConnect => engine.BindUpstreamSocket;
    public Action<Socket, ProxyDefinition>? BeforeProxyConnect => engine.BindUpstreamSocketForProxy;
    public (bool Conflict, string? Detail) GetVpnConflictStatus() => engine.GetVpnConflictStatus();
    public ResolvedProcessInfo? ResolveLocalClientProcess(bool isIpv6, bool isTcp, IPAddress localAddress, ushort localPort) =>
        engine.ResolveLocalClientProcess(isIpv6, isTcp, localAddress, localPort);

    public void Start(
        CancellationToken stoppingToken,
        Func<ulong, ulong> nextGeneration,
        Func<ulong> getActiveGeneration,
        Action<ulong> setActiveGeneration)
    {
        var initialGen = nextGeneration(0);
        setActiveGeneration(initialGen);
        engine.Start();
        logger.LogInformation(
            "Wintun backend started (LUID=0x{Luid:X}, IfIndex={IfIndex}, RelayV4={PortV4}, RelayV6={PortV6})",
            engine.AdapterLuid,
            engine.AdapterIndex,
            engine.RelayPortV4,
            engine.RelayPortV6);
    }

    public void ValidatePolicy(PolicyDefinition definition)
    {
        if (definition.Rules.Count > PolicyCompiler.MaxRules)
            throw new InvalidDataException($"Policy exceeds {PolicyCompiler.MaxRules} rules.");
    }

    public void ApplyPolicy(
        PolicyDefinition rawPolicy,
        CompiledPolicy compiled,
        IReadOnlyDictionary<Guid, ProxyCredentials> creds,
        Func<ulong, ulong> nextGeneration,
        Action<ulong> setActiveGeneration)
    {
        var gen = nextGeneration(rawPolicy.Generation);
        setActiveGeneration(gen);
        engine.UpdatePolicy(compiled, rawPolicy, creds, gen);
    }

    public void EnterFailClosed(
        PolicyDefinition policy,
        Func<ulong, ulong> nextGeneration,
        Action<ulong> setActiveGeneration)
    {
        var gen = nextGeneration(0);
        setActiveGeneration(gen);
        engine.EnterFailClosed(policy, gen);
    }

    public void PollLiveProcesses(
        PolicyDefinition activePolicy,
        Func<ulong, ulong> nextGeneration,
        Action<ulong> setActiveGeneration)
    {
        // Wintun resolves owning PID and ancestor chain synchronously on packet arrival; no polling needed.
    }

    public void ApplyStopGuards(
        PolicyDefinition? activePolicy,
        Func<ulong, ulong> nextGeneration,
        Action<ulong> setActiveGeneration)
    {
        var gen = nextGeneration(0);
        setActiveGeneration(gen);
        engine.EnterFailClosed(activePolicy, gen);
    }

    public DriverStatus QueryStatus() => engine.GetStatusSnapshot();
    public ActiveConnectionDto[] GetActiveConnections() => engine.GetActiveConnections();
    public bool TryDisconnect(ulong connectionId) => engine.TryDisconnect(connectionId);
    public TrafficSnapshotDto? GetTrafficSnapshot() => engine.GetTrafficSnapshot();
    public void ResetTrafficStats() => engine.ResetTrafficStats();
    public void LoadTrafficState(string? json) => engine.LoadTrafficState(json);
    public string? ExportTrafficStateJson() => engine.ExportTrafficStateJson();
    public ValueTask DisposeAsync() => engine.DisposeAsync();
}

internal sealed class WfpDriverRoutingBackend(ILogger logger) : IRoutingBackend
{
    private DriverClient? driver;
    private WfpRelayServer? relay;
    private uint relayPid;
    private long relayCreation;
    private CancellationTokenSource? heartbeatCts;
    private Task? heartbeatTask;
    private Task relayTask = Task.CompletedTask;
    private DriverConfiguration[] lastRoutes = [];

    public string Name => "WfpDriver";
    public bool RequiresProcessPolling => true;
    public Task BackgroundTask => relayTask;
    public int ActiveConnectionCount => relay?.ActiveConnectionCount ?? 0;
    public Action<Socket, IPAddress>? BeforeUpstreamConnect => null;
    public Action<Socket, ProxyDefinition>? BeforeProxyConnect => (sock, proxy) =>
    {
        if (!string.IsNullOrWhiteSpace(proxy.OutboundInterfaceId))
        {
            var dest = IPAddress.Parse(proxy.ConnectAddress ?? proxy.Host.Trim('[', ']'));
            IpHelperNative.BindSocketForProxy(sock, dest, proxy, 0);
        }
    };
    public (bool Conflict, string? Detail) GetVpnConflictStatus() => IpHelperNative.DetectForeignVpnConflict(0);
    public ResolvedProcessInfo? ResolveLocalClientProcess(bool isIpv6, bool isTcp, IPAddress localAddress, ushort localPort) => null;

    public static bool IsDriverDeviceAvailable()
    {
        try
        {
            using var probe = new DriverClient();
            probe.VerifyVersion();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Start(
        CancellationToken stoppingToken,
        Func<ulong, ulong> nextGeneration,
        Func<ulong> getActiveGeneration,
        Action<ulong> setActiveGeneration)
    {
        driver = new DriverClient();
        driver.VerifyVersion();

        var emptyPolicy = PolicyCompiler.Compile(new PolicyDefinition(1, [], []));
        relay = new WfpRelayServer(
            emptyPolicy,
            new Dictionary<Guid, ProxyCredentials>(),
            report: code => logger.LogWarning("Relay event {Code}", code),
            activeGeneration: getActiveGeneration);

        using var current = Process.GetCurrentProcess();
        relayPid = checked((uint)current.Id);
        relayCreation = current.StartTime.ToFileTimeUtc();
        var watchdogMs = ResolveWatchdogMs();

        relayTask = relay.RunAsync(stoppingToken);
        logger.LogInformation("WFP driver relay started on port {Port}", relay.Port);

        var initialGeneration = nextGeneration(0);
        setActiveGeneration(initialGeneration);
        driver.RegisterRelay(relayPid, relayCreation, relay.Port, watchdogMs, initialGeneration);

        heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var heartbeatIntervalMs = Math.Max(250, (int)(watchdogMs / 3));
        var drv = driver;
        var hbToken = heartbeatCts.Token;
        heartbeatTask = Task.Run(async () =>
        {
            while (!hbToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(heartbeatIntervalMs, hbToken);
                    drv.SendHeartbeat(relayPid, relayCreation);
                }
                catch (OperationCanceledException) when (hbToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Relay heartbeat failed");
                    break;
                }
            }
        });
    }

    public void ValidatePolicy(PolicyDefinition definition)
    {
        if (definition.Rules.Count == 0 || definition.Rules.Count > DriverSnapshotCodec.MaxRoutes ||
            definition.Rules.Any(rule => rule.Action is not (RouteAction.Proxy or RouteAction.Block) ||
                rule.UserSid is not null ||
                (rule.DestinationCidrs?.Count ?? 0) > 0 ||
                (rule.DestinationPorts?.Count ?? 0) > 0))
            throw new InvalidDataException($"Service requires 1 to {DriverSnapshotCodec.MaxRoutes} exact-path Proxy or Block rules without destination or SID conditions.");
    }

    public void ApplyPolicy(
        PolicyDefinition rawPolicy,
        CompiledPolicy compiled,
        IReadOnlyDictionary<Guid, ProxyCredentials> creds,
        Func<ulong, ulong> nextGeneration,
        Action<ulong> setActiveGeneration)
    {
        var drv = driver ?? throw new InvalidOperationException("WFP driver is not initialized.");
        var r = relay ?? throw new InvalidOperationException("WFP relay is not initialized.");

        var driverGen = nextGeneration(rawPolicy.Generation);
        var kernelRules = BuildKernelRules(rawPolicy, relayPid, relayCreation, r.Port, DriverRouteMode.Proxy);
        setActiveGeneration(driverGen);
        drv.ApplyRules(driverGen, kernelRules);

        r.UpdatePolicy(compiled, creds, driverGen);
        r.DisconnectStaleConnections(conn => !compiled.ContainsProxyRule(conn.RuleId, conn.ProxyId));

        var routes = DiscoverRoutes(rawPolicy, relayPid, relayCreation, r.Port);
        if (routes.Length > DriverSnapshotCodec.MaxRoutes)
            throw new InvalidOperationException($"More than {DriverSnapshotCodec.MaxRoutes} managed processes are running.");

        if (routes.Length > 0)
        {
            var snapGen = nextGeneration(driverGen);
            var snapshot = routes.Select(rt => rt with { Generation = snapGen }).ToArray();
            setActiveGeneration(snapGen);
            drv.ApplySnapshot(snapshot);
            lastRoutes = snapshot;
            WriteLabState(snapGen, snapshot);
        }
        else
        {
            lastRoutes = [];
            WriteLabState(driverGen, []);
        }
    }

    public void EnterFailClosed(
        PolicyDefinition policy,
        Func<ulong, ulong> nextGeneration,
        Action<ulong> setActiveGeneration)
    {
        if (driver is null) return;
        var blockGen = nextGeneration(0);
        setActiveGeneration(blockGen);
        var blockRules = BuildKernelRules(policy, 0, 0, 0, DriverRouteMode.Block);
        driver.ApplyRules(blockGen, blockRules);
    }

    public void PollLiveProcesses(
        PolicyDefinition activePolicy,
        Func<ulong, ulong> nextGeneration,
        Action<ulong> setActiveGeneration)
    {
        if (driver is null || relay is null) return;
        var routes = DiscoverRoutes(activePolicy, relayPid, relayCreation, relay.Port);
        if (routes.Length > DriverSnapshotCodec.MaxRoutes)
            throw new InvalidOperationException($"More than {DriverSnapshotCodec.MaxRoutes} managed processes are running.");
        if (routes.Length > 0 && !SameRoutes(lastRoutes, routes))
        {
            var generation = nextGeneration(0);
            var snapshot = routes.Select(route => route with { Generation = generation }).ToArray();
            setActiveGeneration(generation);
            driver.ApplySnapshot(snapshot);
            lastRoutes = snapshot;
            WriteLabState(generation, snapshot);
            logger.LogInformation("Applied generation {Generation} for {Count} processes", generation, snapshot.Length);
        }
    }

    public void ApplyStopGuards(
        PolicyDefinition? activePolicy,
        Func<ulong, ulong> nextGeneration,
        Action<ulong> setActiveGeneration)
    {
        if (driver is null) return;
        if (activePolicy is not null)
        {
            var blockRulesGen = nextGeneration(0);
            setActiveGeneration(blockRulesGen);
            var blockRules = BuildKernelRules(activePolicy, 0, 0, 0, DriverRouteMode.Block);
            driver.ApplyRules(blockRulesGen, blockRules);
        }

        var stopGen = nextGeneration(0);
        var liveRoutes = lastRoutes.Where(route => IsStillAlive(route.TargetPid, route.TargetCreationTime))
            .Select(route => route with
            {
                Generation = stopGen,
                Mode = DriverRouteMode.Block,
                ProxyId = Guid.Empty,
                RelayPid = 0,
                RelayCreationTime = 0,
                RelayPort = 0
            }).ToArray();
        if (liveRoutes.Length > 0)
        {
            setActiveGeneration(stopGen);
            driver.ApplySnapshot(liveRoutes);
            WriteLabState(stopGen, liveRoutes);
        }
    }

    public DriverStatus QueryStatus() =>
        driver?.QueryStatus() ?? new DriverStatus(0, 0, 0, 0, 0, 0, 0, 0, 0, false);

    public ActiveConnectionDto[] GetActiveConnections() =>
        relay?.GetActiveConnections() ?? [];

    public bool TryDisconnect(ulong connectionId) =>
        relay?.TryDisconnect(connectionId) ?? false;

    public TrafficSnapshotDto? GetTrafficSnapshot() => null;
    public void ResetTrafficStats() { }
    public void LoadTrafficState(string? json) { }
    public string? ExportTrafficStateJson() => null;

    public async ValueTask DisposeAsync()
    {
        if (heartbeatCts is not null)
        {
            heartbeatCts.Cancel();
            if (heartbeatTask is not null)
            {
                try { await heartbeatTask; } catch { }
            }
            heartbeatCts.Dispose();
            heartbeatCts = null;
        }
        try { await relayTask; } catch { }
        driver?.Dispose();
        driver = null;
    }

    private static uint ResolveWatchdogMs()
    {
        var raw = Environment.GetEnvironmentVariable("APPROUTE_WATCHDOG_MS");
        if (uint.TryParse(raw, out var parsed))
            return Math.Clamp(parsed, DriverRelayCodec.MinWatchdogMs, DriverRelayCodec.MaxWatchdogMs);
        return 3000;
    }

    private static DriverKernelRule[] BuildKernelRules(PolicyDefinition definition,
        uint relayPid, long relayCreation, ushort relayPort, DriverRouteMode forcedMode) =>
        definition.Rules
            .OrderBy(rule => rule.Priority)
            .Select(rule =>
            {
                var mode = forcedMode == DriverRouteMode.Block || rule.Action == RouteAction.Block
                    ? DriverRouteMode.Block
                    : DriverRouteMode.Proxy;
                var ntPath = NtPathResolver.ToNtDevicePath(Path.GetFullPath(rule.ExecutablePath));
                return new DriverKernelRule(
                    rule.Id,
                    mode == DriverRouteMode.Proxy ? rule.ProxyId ?? Guid.Empty : Guid.Empty,
                    checked((uint)rule.Priority),
                    mode == DriverRouteMode.Proxy ? relayPid : 0u,
                    mode == DriverRouteMode.Proxy ? relayCreation : 0L,
                    mode == DriverRouteMode.Proxy ? relayPort : (ushort)0,
                    mode,
                    ntPath,
                    rule.IncludeChildren);
            })
            .ToArray();

    private static DriverConfiguration[] DiscoverRoutes(PolicyDefinition definition,
        uint relayPid, long relayCreation, ushort relayPort)
    {
        var rules = definition.Rules.OrderBy(rule => rule.Priority).ToArray();
        var routes = new List<DriverConfiguration>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    var path = GetImagePath(process.Id);
                    if (path is null) continue;
                    var rule = rules.FirstOrDefault(candidate =>
                        string.Equals(Path.GetFullPath(candidate.ExecutablePath), path,
                            StringComparison.OrdinalIgnoreCase));
                    if (rule is null) continue;
                    routes.Add(new DriverConfiguration(0, rule.Id, rule.ProxyId ?? Guid.Empty,
                        checked((uint)process.Id), rule.Action == RouteAction.Proxy ? relayPid : 0,
                        process.StartTime.ToFileTimeUtc(),
                        rule.Action == RouteAction.Proxy ? relayCreation : 0,
                        rule.Action == RouteAction.Proxy ? relayPort : (ushort)0,
                        rule.Action == RouteAction.Proxy ? DriverRouteMode.Proxy : DriverRouteMode.Block,
                        rule.IncludeChildren));
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException) { }
            }
        }
        return routes.OrderBy(route => route.TargetPid).ToArray();
    }

    private static bool SameRoutes(IReadOnlyList<DriverConfiguration> left, IReadOnlyList<DriverConfiguration> right) =>
        left.Count == right.Count && left.Zip(right).All(pair =>
            pair.First.TargetPid == pair.Second.TargetPid &&
            pair.First.TargetCreationTime == pair.Second.TargetCreationTime &&
            pair.First.RuleId == pair.Second.RuleId && pair.First.Mode == pair.Second.Mode);

    private static string? GetImagePath(int pid)
    {
        const uint processQueryLimitedInformation = 0x1000;
        var handle = OpenProcess(processQueryLimitedInformation, false, checked((uint)pid));
        if (handle == IntPtr.Zero) return null;
        try
        {
            var path = new StringBuilder(32768);
            var size = path.Capacity;
            return QueryFullProcessImageName(handle, 0, path, ref size) ? path.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }

    private static bool IsStillAlive(uint pid, long creationTime)
    {
        try
        {
            using var process = Process.GetProcessById(checked((int)pid));
            return !process.HasExited && process.StartTime.ToFileTimeUtc() == creationTime;
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static void WriteLabState(ulong generation, IReadOnlyList<DriverConfiguration> routes)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "lab-state.json");
        var state = JsonSerializer.Serialize(new
        {
            Generation = generation,
            Routes = routes.Select(route => new
            {
                route.TargetPid,
                route.TargetCreationTime,
                route.RuleId,
                route.Mode
            })
        });
        File.WriteAllText(path, state);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags,
        StringBuilder imageName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
