using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AppRoute.Contracts;
using AppRoute.Core;
using AppRoute.Dns;
using AppRoute.DriverControl;
using AppRoute.Proxy;
using AppRoute.Service;
using AppRoute.Storage;
using AppRoute.Wintun;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

if (!OperatingSystem.IsWindows()) return 2;

var defaultPolicyPath = Path.Combine(AppContext.BaseDirectory, "policy.json");
string policyPath = defaultPolicyPath;
string? requestedBackend = null;

for (var i = 0; i < args.Length; i++)
{
    if (string.Equals(args[i], "--backend", StringComparison.OrdinalIgnoreCase))
    {
        if (i + 1 >= args.Length)
        {
            Console.Error.WriteLine("Usage: AppRoute.Service [--backend wintun|wfp|auto] [optional-bootstrap-policy.json]");
            return 2;
        }
        requestedBackend = args[++i];
    }
    else if (args[i].StartsWith("--", StringComparison.Ordinal))
    {
        Console.Error.WriteLine("Usage: AppRoute.Service [--backend wintun|wfp|auto] [optional-bootstrap-policy.json]");
        return 2;
    }
    else
    {
        policyPath = Path.GetFullPath(args[i]);
    }
}

using var host = Host.CreateDefaultBuilder(Array.Empty<string>())
    .UseWindowsService(options => options.ServiceName = "AppRouteLabService")
    .ConfigureServices(services =>
    {
        services.AddSingleton(new ServiceSettings(policyPath, requestedBackend));
        services.AddHostedService<RoutingWorker>();
    })
    .Build();
await host.RunAsync();
return 0;

internal sealed record ServiceSettings(string PolicyPath, string? RequestedBackend);

internal sealed class RoutingWorker(ServiceSettings settings, ILogger<RoutingWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim policyGate = new(1, 1);
    private readonly SemaphoreSlim dnsGate = new(1, 1);
    private readonly AdapterDnsManager adapterDns = new(new WindowsAdapterDnsBackend());
    private long activeGeneration;
    private PolicyDefinition? currentPolicy;
    private ServiceProtectionState protectionState = ServiceProtectionState.Starting;
    private ProtectionLevel transportLevel = ProtectionLevel.Inactive;
    private LocalDnsServer? activeDnsServer;
    private DnsConfiguration currentDnsConfig = new(DnsMode.SystemDns);
    private string? lastError;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var dataDir = ResolveDataDirectory(logger);
        PolicyStore.EnsureRestrictedDirectory(dataDir);
        var store = new PolicyStore(Path.Combine(dataDir, "approute.db"));
        await store.InitializeAsync(stoppingToken);

        await using var backend = CreateBackend(settings.RequestedBackend, logger);
        backend.Start(
            stoppingToken,
            NextGeneration,
            () => unchecked((ulong)Interlocked.Read(ref activeGeneration)),
            gen => Interlocked.Exchange(ref activeGeneration, unchecked((long)gen)));

        var ipcServer = new IpcServer(
            (request, caller, ct) => HandleIpcAsync(request, caller, store, backend, ct),
            logger);
        var ipcTask = ipcServer.RunAsync(stoppingToken);

        try
        {
            await InitializeStartupPolicyAsync(store, backend, stoppingToken);
            var savedDns = await store.LoadDnsConfigAsync(stoppingToken);
            if (savedDns is { Mode: DnsMode.GlobalSecureDns })
            {
                try
                {
                    await ApplyDnsConfigInternalAsync(savedDns, store, backend, stoppingToken);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to restore Global Secure DNS on startup");
                    lastError = ex.Message;
                }
            }
            var savedBoot = await store.GetSettingAsync("global_boot_guard", stoppingToken);
            if (string.Equals(savedBoot, "true", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    WfpGuardManager.SyncBootGuard(true);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to restore GlobalBootGuard on startup");
                    lastError = ex.Message;
                }
            }

            var savedTraffic = await store.GetSettingAsync("traffic_totals_v1", stoppingToken);
            if (!string.IsNullOrWhiteSpace(savedTraffic))
                backend.LoadTrafficState(savedTraffic);

            var lastTrafficSaveTick = Environment.TickCount64;
            while (!stoppingToken.IsCancellationRequested)
            {
                if (backend.BackgroundTask.IsCompleted) await backend.BackgroundTask;
                if (ipcTask.IsCompleted) await ipcTask;

                var nowTick = Environment.TickCount64;
                if (nowTick - lastTrafficSaveTick >= 30_000)
                {
                    lastTrafficSaveTick = nowTick;
                    try
                    {
                        var trafficJson = backend.ExportTrafficStateJson();
                        if (!string.IsNullOrWhiteSpace(trafficJson))
                            await store.SetSettingAsync("traffic_totals_v1", trafficJson, stoppingToken);
                    }
                    catch { }
                }

                if (backend.RequiresProcessPolling)
                {
                    await policyGate.WaitAsync(stoppingToken);
                    try
                    {
                        var activePolicy = currentPolicy;
                        if (activePolicy is not null && protectionState == ServiceProtectionState.Ready)
                        {
                            backend.PollLiveProcesses(
                                activePolicy,
                                NextGeneration,
                                gen => Interlocked.Exchange(ref activeGeneration, unchecked((long)gen)));
                        }
                    }
                    finally
                    {
                        policyGate.Release();
                    }
                    await Task.Delay(250, stoppingToken);
                }
                else
                {
                    await Task.Delay(1000, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            try
            {
                var trafficJson = backend.ExportTrafficStateJson();
                if (!string.IsNullOrWhiteSpace(trafficJson))
                    await store.SetSettingAsync("traffic_totals_v1", trafficJson, CancellationToken.None);
            }
            catch { }

            if (activeDnsServer is not null)
            {
                try { await activeDnsServer.DisposeAsync(); } catch { }
                activeDnsServer = null;
            }
            try
            {
                backend.ApplyStopGuards(
                    currentPolicy,
                    NextGeneration,
                    gen => Interlocked.Exchange(ref activeGeneration, unchecked((long)gen)));
            }
            catch (Exception ex) { logger.LogError(ex, "Could not apply stop guard"); }

            try { await ipcTask; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        }
    }

    private static string ResolveDataDirectory(ILogger logger)
    {
        var envOverride = Environment.GetEnvironmentVariable("APPROUTE_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride))
            return Path.GetFullPath(envOverride.Trim());

        var localDataDir = Path.Combine(AppContext.BaseDirectory, "data");

        // Keep laboratory test runs isolated inside C:\AppRoute\... so existing lab scripts remain unchanged.
        var fullBase = Path.GetFullPath(AppContext.BaseDirectory);
        if (fullBase.StartsWith(@"C:\AppRoute\", StringComparison.OrdinalIgnoreCase))
            return localDataDir;

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(programData))
            return localDataDir;

        var persistentDir = Path.Combine(programData, "AppRoute", "data");
        PolicyStore.EnsureRestrictedDirectory(persistentDir);

        var targetDb = Path.Combine(persistentDir, "approute.db");
        if (!File.Exists(targetDb))
            TryMigrateLegacyDatabase(localDataDir, persistentDir, logger);

        return persistentDir;
    }

    private static void TryMigrateLegacyDatabase(string localDataDir, string persistentDir, ILogger logger)
    {
        try
        {
            var candidates = new List<string> { Path.Combine(localDataDir, "approute.db") };

            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"Software\AppRoute");
                if (key?.GetValue("InstallFolder") is string prevInstall && !string.IsNullOrWhiteSpace(prevInstall))
                    candidates.Add(Path.Combine(prevInstall.Trim(), "Service", "data", "approute.db"));
            }
            catch { }

            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                        candidates.Add(Path.Combine(drive.RootDirectory.FullName, "Program Files", "AppRoute", "Service", "data", "approute.db"));
                }
            }
            catch { }

            var bestSource = candidates
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(File.Exists)
                .Select(static path => new FileInfo(path))
                .Where(static fi => fi.Length > 0)
                .OrderByDescending(static fi => fi.LastWriteTimeUtc)
                .FirstOrDefault();

            if (bestSource is null)
                return;

            var srcDir = bestSource.DirectoryName!;
            foreach (var name in new[] { "approute.db", "approute.db-wal", "approute.db-shm" })
            {
                var src = Path.Combine(srcDir, name);
                var dst = Path.Combine(persistentDir, name);
                if (File.Exists(src) && !File.Exists(dst))
                    File.Copy(src, dst, overwrite: false);
            }

            logger.LogInformation("Migrated existing AppRoute database from {Source} to {Destination}", bestSource.FullName, Path.Combine(persistentDir, "approute.db"));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not migrate legacy AppRoute database into {Destination}", persistentDir);
        }
    }

    private static IRoutingBackend CreateBackend(string? cliOverride, ILogger logger)
    {
        var mode = cliOverride;
        if (string.IsNullOrWhiteSpace(mode))
            mode = Environment.GetEnvironmentVariable("APPROUTE_BACKEND");
        if (string.IsNullOrWhiteSpace(mode))
        {
            var cfgFile = Path.Combine(AppContext.BaseDirectory, "backend.txt");
            if (File.Exists(cfgFile))
                mode = File.ReadAllText(cfgFile).Trim();
        }

        mode = string.IsNullOrWhiteSpace(mode) ? "auto" : mode.Trim().ToLowerInvariant();
        if (mode is "wintun" or "tun")
            return new WintunRoutingBackend(logger);
        if (mode is "wfp" or "wfpdriver" or "driver")
            return new WfpDriverRoutingBackend(logger);
        if (mode != "auto")
            throw new ArgumentException($"Unsupported intercept backend '{mode}'. Expected 'wintun', 'wfp', or 'auto'.");

        if (WfpDriverRoutingBackend.IsDriverDeviceAvailable())
        {
            logger.LogInformation("Auto-selected WfpDriver backend (AppRoute kernel device is running)");
            return new WfpDriverRoutingBackend(logger);
        }

        var wintunPath = WintunLibrary.ResolveDllPath();
        if (File.Exists(wintunPath))
        {
            logger.LogInformation("Auto-selected Wintun backend (WHQL-signed wintun.dll found at {Path})", wintunPath);
            return new WintunRoutingBackend(logger);
        }

        throw new InvalidOperationException(
            $"Neither AppRoute kernel driver (\\\\.\\AppRoute) nor WHQL-signed wintun.dll ('{wintunPath}') is available.");
    }

    private async Task InitializeStartupPolicyAsync(
        PolicyStore store,
        IRoutingBackend backend,
        CancellationToken ct)
    {
        PolicyDefinition? bootstrap = null;
        if (File.Exists(settings.PolicyPath))
            bootstrap = await LoadPolicyAsync(settings.PolicyPath, ct);

        var pending = await store.LoadPendingAsync(ct);
        var applied = await store.LoadAppliedAsync(ct);
        var maxDbGen = await store.GetMaxGenerationAsync(ct);

        if (bootstrap is not null && bootstrap.Generation > maxDbGen)
        {
            if (pending is not null)
            {
                logger.LogWarning("Aborting stale pending generation {Generation} before bootstrap policy {BootstrapGeneration}",
                    pending.Generation, bootstrap.Generation);
                await store.AbortPendingAsync(pending.Generation, ct);
            }
            await ApplyPolicyInternalAsync(bootstrap, store, backend, ct);
            return;
        }

        if (pending is not null)
        {
            logger.LogError("Pending generation {Generation} was interrupted prior to commit; entering FailClosed.", pending.Generation);
            protectionState = ServiceProtectionState.FailClosed;
            transportLevel = ProtectionLevel.FailClosed;
            lastError = $"Interrupted pending policy generation {pending.Generation} requires admin ApplyPolicy.";
            var guardSource = applied ?? pending;
            currentPolicy = guardSource;
            ApplyFailClosedGuards(guardSource, backend);
            return;
        }

        if (applied is not null)
        {
            await RestoreAppliedPolicyAsync(applied, store, backend, ct);
            return;
        }

        protectionState = ServiceProtectionState.Ready;
        transportLevel = ProtectionLevel.Inactive;
        logger.LogInformation("Service ready ({Backend}) without active policy; waiting for IPC configuration.", backend.Name);
    }

    private async Task RestoreAppliedPolicyAsync(
        PolicyDefinition applied,
        PolicyStore store,
        IRoutingBackend backend,
        CancellationToken ct)
    {
        var compiled = PolicyCompiler.Compile(applied);
        backend.ValidatePolicy(applied);
        var creds = await store.LoadCredentialsMapAsync(applied.Proxies.Select(p => p.Id), ct);
        foreach (var proxy in applied.Proxies.Where(p => p.HasCredentials))
        {
            if (!creds.ContainsKey(proxy.Id))
                throw new InvalidDataException($"Missing DPAPI credentials for proxy {proxy.Id} ({proxy.Name}).");
        }

        var guardPaths = applied.Rules
            .Where(static r => r.Action is RouteAction.Proxy or RouteAction.Block)
            .Select(static r => Path.GetFullPath(r.ExecutablePath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        WfpGuardManager.SyncPersistentGuards(guardPaths);

        backend.ApplyPolicy(
            applied,
            compiled,
            creds,
            NextGeneration,
            gen => Interlocked.Exchange(ref activeGeneration, unchecked((long)gen)));

        currentPolicy = applied;
        protectionState = ServiceProtectionState.Ready;
        transportLevel = ProtectionLevel.Active;
        lastError = null;
        logger.LogInformation("Restored applied policy generation {Generation} from SQLite ({Backend})",
            applied.Generation, backend.Name);
    }

    private async Task ApplyPolicyInternalAsync(
        PolicyDefinition candidate,
        PolicyStore store,
        IRoutingBackend backend,
        CancellationToken ct)
    {
        await policyGate.WaitAsync(ct);
        var pendingSaved = false;
        try
        {
            var compiled = PolicyCompiler.Compile(candidate);
            backend.ValidatePolicy(candidate);
            if (candidate.Generation > long.MaxValue)
                throw new PolicyValidationException("InvalidGeneration", "Policy generation exceeds signed 64-bit limit.");

            var creds = await store.LoadCredentialsMapAsync(candidate.Proxies.Select(p => p.Id), ct);
            foreach (var proxy in candidate.Proxies.Where(p => p.HasCredentials))
            {
                if (!creds.ContainsKey(proxy.Id))
                    throw new PolicyValidationException("MissingCredentials",
                        $"DPAPI credentials for proxy {proxy.Id} ({proxy.Name}) are not configured.");
            }

            var maxDbGen = await store.GetMaxGenerationAsync(ct);
            if (candidate.Generation <= maxDbGen)
                throw new PolicyValidationException("StaleGeneration",
                    $"Policy generation {candidate.Generation} must be greater than stored generation {maxDbGen}.");

            var existingPending = await store.LoadPendingAsync(ct);
            if (existingPending is not null)
                await store.AbortPendingAsync(existingPending.Generation, ct);

            protectionState = ServiceProtectionState.Applying;
            await store.SavePendingAsync(candidate, ct);
            pendingSaved = true;

            var guardPaths = candidate.Rules
                .Where(static r => r.Action is RouteAction.Proxy or RouteAction.Block)
                .Select(static r => Path.GetFullPath(r.ExecutablePath))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            WfpGuardManager.SyncPersistentGuards(guardPaths);

            backend.ApplyPolicy(
                candidate,
                compiled,
                creds,
                NextGeneration,
                gen => Interlocked.Exchange(ref activeGeneration, unchecked((long)gen)));

            await store.MarkAppliedAsync(candidate.Generation, ct);
            currentPolicy = candidate;
            protectionState = ServiceProtectionState.Ready;
            transportLevel = ProtectionLevel.Active;
            lastError = null;
            logger.LogInformation("Committed policy generation {Generation} ({Rules} rules, {Proxies} proxies, {Backend})",
                candidate.Generation, candidate.Rules.Count, candidate.Proxies.Count, backend.Name);
        }
        catch (Exception ex) when (pendingSaved)
        {
            protectionState = ServiceProtectionState.FailClosed;
            transportLevel = ProtectionLevel.FailClosed;
            lastError = ex.Message;
            logger.LogError(ex, "Policy commit failed after SavePendingAsync; switching to FailClosed");
            ApplyFailClosedGuards(candidate, backend);
            throw;
        }
        finally
        {
            policyGate.Release();
        }
    }

    private async Task<(DnsStatsDto Stats, DnsRestoreReport? Restore)> ApplyDnsConfigInternalAsync(
        DnsConfiguration desired,
        PolicyStore store,
        IRoutingBackend backend,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(desired);
        await dnsGate.WaitAsync(ct);
        try
        {
            if (desired.Mode == DnsMode.SystemDns)
            {
                if (activeDnsServer is not null)
                {
                    await activeDnsServer.DisposeAsync();
                    activeDnsServer = null;
                }
                WfpGuardManager.SyncDnsLeakGuards(false, null);
                var snapshots = await store.LoadDnsSnapshotsAsync(ct);
                var restore = adapterDns.CompareAndRestore(snapshots);
                await store.ClearDnsSnapshotsAsync(ct);
                var clean = new DnsConfiguration(DnsMode.SystemDns);
                await store.SaveDnsConfigAsync(clean, ct);
                currentDnsConfig = clean;
                logger.LogInformation("Switched to SystemDns (restored={Restored}, conflicts={Conflicts})",
                    restore.RestoredAdapters, restore.Conflicts.Count);
                return (BuildDnsStats(0), restore);
            }

            if (desired.ProxyId is null || desired.ProxyId == Guid.Empty)
                throw new PolicyValidationException("MissingProxy", "Global Secure DNS requires a ProxyId from the active policy.");
            if (desired.DohEndpoint is null)
                throw new PolicyValidationException("InvalidDnsConfig", "Global Secure DNS requires a DohEndpoint.");
            DohClient.ValidateEndpoint(desired.DohEndpoint);
            if (string.IsNullOrWhiteSpace(desired.DohEndpoint.BootstrapIp) &&
                !IPAddress.TryParse(desired.DohEndpoint.Host.Trim('[', ']'), out _))
                throw new PolicyValidationException("MissingBootstrapAddress",
                    "DoH endpoint hostname requires an explicit BootstrapIp to avoid implicit system DNS.");

            var policy = currentPolicy ?? throw new InvalidOperationException("No active policy is loaded.");
            var proxy = policy.Proxies.FirstOrDefault(p => p.Id == desired.ProxyId.Value)
                ?? throw new PolicyValidationException("UnknownProxy", "Configured DNS proxy was not found in the active policy.");

            ProxyCredentials? secret = null;
            if (proxy.HasCredentials)
            {
                secret = await store.LoadCredentialsAsync(proxy.Id, ct)
                    ?? throw new PolicyValidationException("MissingCredentials",
                        $"DPAPI credentials for DNS proxy {proxy.Id} ({proxy.Name}) are missing.");
            }

            if (activeDnsServer is not null)
            {
                await activeDnsServer.DisposeAsync();
                activeDnsServer = null;
            }

            var perAppEntries = new List<(string ExePath, bool IncludeChildren, ProxyDefinition Proxy, ProxyCredentials? Creds, DohEndpointDefinition Endpoint)>();
            if (desired.PerAppDnsRules is { Count: > 0 })
            {
                foreach (var pa in desired.PerAppDnsRules)
                {
                    if (string.IsNullOrWhiteSpace(pa.ExecutablePath))
                        throw new PolicyValidationException("InvalidDnsConfig", "Per-app DNS rule requires ExecutablePath.");
                    DohClient.ValidateEndpoint(pa.DohEndpoint);
                    var paProxy = policy.Proxies.FirstOrDefault(p => p.Id == pa.ProxyId)
                        ?? throw new PolicyValidationException("UnknownProxy", $"Per-app DNS proxy {pa.ProxyId} not found in active policy.");
                    ProxyCredentials? paSecret = null;
                    if (paProxy.HasCredentials)
                    {
                        paSecret = await store.LoadCredentialsAsync(paProxy.Id, ct)
                            ?? throw new PolicyValidationException("MissingCredentials",
                                $"DPAPI credentials for per-app DNS proxy {paProxy.Id} ({paProxy.Name}) are missing.");
                    }
                    perAppEntries.Add((Path.GetFullPath(pa.ExecutablePath), pa.IncludeChildren, paProxy, paSecret, pa.DohEndpoint));
                }
            }

            Func<IPEndPoint, bool, ResolvedPerAppDnsTarget?>? perAppResolver = perAppEntries.Count == 0
                ? null
                : (clientEp, isTcp) =>
                {
                    var isV6 = clientEp.AddressFamily == AddressFamily.InterNetworkV6;
                    var proc = backend.ResolveLocalClientProcess(isV6, isTcp, clientEp.Address, (ushort)clientEp.Port);
                    if (proc is null) return null;
                    var exeFull = Path.GetFullPath(proc.Identity.ExecutablePath);
                    foreach (var entry in perAppEntries)
                    {
                        var directMatch = string.Equals(exeFull, entry.ExePath, StringComparison.OrdinalIgnoreCase);
                        var childMatch = entry.IncludeChildren && proc.VerifiedAncestors.Any(a =>
                            string.Equals(Path.GetFullPath(a.ExecutablePath), entry.ExePath, StringComparison.OrdinalIgnoreCase));
                        if (directMatch || childMatch)
                            return new ResolvedPerAppDnsTarget($"app:{entry.ExePath.ToLowerInvariant()}", entry.Proxy, entry.Creds, entry.Endpoint);
                    }
                    return null;
                };

            var newServer = new LocalDnsServer(
                desired,
                proxy,
                secret,
                report: code => logger.LogWarning("DNS event {Code}", code),
                beforeUpstreamConnect: backend.BeforeUpstreamConnect,
                perAppResolver: perAppResolver);
            newServer.Start();
            try
            {
                if (desired.EnforceWfpPortGuard)
                {
                    var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "AppRoute.Service.exe");
                    WfpGuardManager.SyncDnsLeakGuards(true, exePath);
                }
                else
                {
                    WfpGuardManager.SyncDnsLeakGuards(false, null);
                }

                var existingSnapshots = await store.LoadDnsSnapshotsAsync(ct);
                if (desired.ApplyHostAdapterDns && existingSnapshots.Length == 0)
                {
                    var snapshots = adapterDns.ApplyLoopbackDns();
                    await store.SaveDnsSnapshotsAsync(snapshots, ct);
                    existingSnapshots = snapshots;
                }

                await store.SaveDnsConfigAsync(desired, ct);
                activeDnsServer = newServer;
                currentDnsConfig = desired;
                logger.LogInformation("Enabled GlobalSecureDns on port {Port} via DoH {Host}:{DohPort} (guards={Guards}, adapters={Adapters})",
                    newServer.ListenPort, desired.DohEndpoint.Host, desired.DohEndpoint.Port,
                    WfpGuardManager.CountDnsLeakGuards(), existingSnapshots.Length);
                return (newServer.GetStats(WfpGuardManager.CountDnsLeakGuards(), existingSnapshots.Length), null);
            }
            catch
            {
                await newServer.DisposeAsync();
                throw;
            }
        }
        finally
        {
            dnsGate.Release();
        }
    }

    private DnsStatsDto BuildDnsStats(int snapshotCount)
    {
        var guards = WfpGuardManager.CountDnsLeakGuards();
        if (activeDnsServer is not null)
            return activeDnsServer.GetStats(guards, snapshotCount);
        return new DnsStatsDto(
            currentDnsConfig.Mode,
            false,
            currentDnsConfig.ListenPort,
            guards,
            0, 0, 0, 0, 0, 0, 0,
            snapshotCount);
    }

    private void ApplyFailClosedGuards(PolicyDefinition policy, IRoutingBackend backend)
    {
        try
        {
            var guardPaths = policy.Rules
                .Where(static r => r.Action is RouteAction.Proxy or RouteAction.Block)
                .Select(static r => Path.GetFullPath(r.ExecutablePath))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            WfpGuardManager.SyncPersistentGuards(guardPaths);
            backend.EnterFailClosed(
                policy,
                NextGeneration,
                gen => Interlocked.Exchange(ref activeGeneration, unchecked((long)gen)));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to apply fail-closed guards");
        }
    }

    private async Task<IpcResponse> HandleIpcAsync(
        IpcRequest request,
        IpcCallerContext caller,
        PolicyStore store,
        IRoutingBackend backend,
        CancellationToken ct)
    {
        try
        {
            switch (request.Command)
            {
                case "GetStatus":
                    return new IpcResponse(IpcTransport.ProtocolVersion, true,
                        Status: BuildStatusDto(backend, caller),
                        Traffic: backend.GetTrafficSnapshot());

                case "ResetTrafficStats":
                    backend.ResetTrafficStats();
                    try
                    {
                        var resetJson = backend.ExportTrafficStateJson();
                        if (!string.IsNullOrWhiteSpace(resetJson))
                            await store.SetSettingAsync("traffic_totals_v1", resetJson, ct);
                    }
                    catch { }
                    return new IpcResponse(IpcTransport.ProtocolVersion, true,
                        Status: BuildStatusDto(backend, caller),
                        Traffic: backend.GetTrafficSnapshot());

                case "GetPolicy":
                    return new IpcResponse(IpcTransport.ProtocolVersion, true, Policy: currentPolicy);

                case "ApplyPolicy":
                {
                    if (request.Policy is null)
                        return new IpcResponse(IpcTransport.ProtocolVersion, false, "MissingPolicy", "Policy payload is required.");
                    await ApplyPolicyInternalAsync(request.Policy, store, backend, ct);
                    return new IpcResponse(IpcTransport.ProtocolVersion, true,
                        Status: BuildStatusDto(backend, caller));
                }
                case "GetDnsStatus":
                {
                    var snapshots = await store.LoadDnsSnapshotsAsync(ct);
                    return new IpcResponse(IpcTransport.ProtocolVersion, true,
                        DnsStats: BuildDnsStats(snapshots.Length),
                        DnsConfig: currentDnsConfig);
                }
                case "SetDnsConfig":
                {
                    if (request.DnsConfig is null)
                        return new IpcResponse(IpcTransport.ProtocolVersion, false, "MissingDnsConfig", "DnsConfig payload is required.");
                    var (stats, restore) = await ApplyDnsConfigInternalAsync(request.DnsConfig, store, backend, ct);
                    return new IpcResponse(IpcTransport.ProtocolVersion, true,
                        Status: BuildStatusDto(backend, caller),
                        DnsStats: stats,
                        DnsRestore: restore);
                }
                case "RestoreDns":
                {
                    var (stats, restore) = await ApplyDnsConfigInternalAsync(new DnsConfiguration(DnsMode.SystemDns), store, backend, ct);
                    return new IpcResponse(IpcTransport.ProtocolVersion, true,
                        Status: BuildStatusDto(backend, caller),
                        DnsStats: stats,
                        DnsRestore: restore);
                }
                case "SetBootGuard":
                {
                    if (request.GlobalBootGuard is null)
                        return new IpcResponse(IpcTransport.ProtocolVersion, false, "InvalidRequest", "GlobalBootGuard boolean is required.");
                    var enabled = request.GlobalBootGuard.Value;
                    var count = WfpGuardManager.SyncBootGuard(enabled);
                    await store.SetSettingAsync("global_boot_guard", enabled ? "true" : "false", ct);
                    logger.LogInformation("Set GlobalBootGuard={Enabled} (filters={Count})", enabled, count);
                    return new IpcResponse(IpcTransport.ProtocolVersion, true,
                        Status: BuildStatusDto(backend, caller));
                }
                case "SetProxySecret":
                {
                    if (request.ProxyId is null || request.ProxyId == Guid.Empty ||
                        string.IsNullOrEmpty(request.UserName) || string.IsNullOrEmpty(request.Password))
                    {
                        return new IpcResponse(IpcTransport.ProtocolVersion, false, "InvalidSecret",
                            "ProxyId, UserName, and Password are required.");
                    }
                    await store.SaveCredentialsAsync(
                        request.ProxyId.Value,
                        new ProxyCredentials(request.UserName, request.Password),
                        ct);
                    return new IpcResponse(IpcTransport.ProtocolVersion, true);
                }
                case "DeleteProxySecret":
                {
                    if (request.ProxyId is null || request.ProxyId == Guid.Empty)
                        return new IpcResponse(IpcTransport.ProtocolVersion, false, "InvalidProxyId", "ProxyId is required.");
                    var deleted = await store.DeleteCredentialsAsync(request.ProxyId.Value, ct);
                    return deleted
                        ? new IpcResponse(IpcTransport.ProtocolVersion, true)
                        : new IpcResponse(IpcTransport.ProtocolVersion, false, "NotFound", "No credentials stored for that proxy.");
                }
                case "TestProxy":
                {
                    if (string.IsNullOrWhiteSpace(request.TestTargetHost) ||
                        request.TestTargetPort is null or 0)
                    {
                        return new IpcResponse(IpcTransport.ProtocolVersion, false, "InvalidRequest",
                            "TestTargetHost and TestTargetPort are required.");
                    }

                    ProxyDefinition? proxy = request.TestProxyDraft;
                    if (proxy is null)
                    {
                        if (request.ProxyId is null || request.ProxyId == Guid.Empty)
                        {
                            return new IpcResponse(IpcTransport.ProtocolVersion, false, "InvalidRequest",
                                "TestProxyDraft or ProxyId is required.");
                        }
                        proxy = currentPolicy?.Proxies.FirstOrDefault(p => p.Id == request.ProxyId.Value);
                        if (proxy is null)
                        {
                            return new IpcResponse(IpcTransport.ProtocolVersion, false, "UnknownProxy",
                                "Proxy ID is not present in the currently applied policy.");
                        }
                    }

                    // Support 'localhost' conveniently without requiring manual Bootstrap IP.
                    var normalizedHost = proxy.Host.Trim();
                    var normalizedConnect = string.IsNullOrWhiteSpace(proxy.ConnectAddress) ? null : proxy.ConnectAddress.Trim();
                    if (normalizedConnect is null && string.Equals(normalizedHost, "localhost", StringComparison.OrdinalIgnoreCase))
                    {
                        normalizedConnect = "127.0.0.1";
                    }
                    proxy = proxy with
                    {
                        Host = normalizedHost,
                        ConnectAddress = normalizedConnect
                    };

                    ProxyCredentials? secret = null;
                    if (!string.IsNullOrEmpty(request.UserName) || !string.IsNullOrEmpty(request.Password))
                    {
                        secret = new ProxyCredentials(request.UserName ?? "", request.Password ?? "");
                        proxy = proxy with { HasCredentials = true };
                    }
                    else if (proxy.HasCredentials && proxy.Id != Guid.Empty)
                    {
                        secret = await store.LoadCredentialsAsync(proxy.Id, ct);
                        if (secret is null)
                        {
                            return new IpcResponse(IpcTransport.ProtocolVersion, true,
                                ProxyTest: new ProxyTestResultDto(false, "MissingCredentials", "DPAPI credentials missing.", 0));
                        }
                    }

                    var sw = Stopwatch.StartNew();
                    try
                    {
                        var beforeConnect = backend.BeforeProxyConnect is null
                            ? (Action<Socket>?)null
                            : sock => backend.BeforeProxyConnect(sock, proxy);
                        var targetHost = request.TestTargetHost.Trim();
                        var targetPort = request.TestTargetPort.Value;
                        await using var session = await new ProxyConnector().ConnectAsync(
                            proxy,
                            secret,
                            new DestinationEndpoint(targetHost, targetPort),
                            beforeConnect: beforeConnect,
                            ct);
                        var connectMs = sw.ElapsedMilliseconds;
                        var (detail, externalIp) = await TryInspectTunnelEgressAsync(session, targetHost, targetPort, ct);
                        sw.Stop();
                        return new IpcResponse(IpcTransport.ProtocolVersion, true,
                            ProxyTest: new ProxyTestResultDto(
                                true,
                                null,
                                detail ?? "Connected",
                                connectMs > 0 ? connectMs : sw.ElapsedMilliseconds,
                                externalIp));
                    }
                    catch (ProxyConnectException ex)
                    {
                        sw.Stop();
                        return new IpcResponse(IpcTransport.ProtocolVersion, true,
                            ProxyTest: new ProxyTestResultDto(false, ex.Reason.ToString(), ex.Message, sw.ElapsedMilliseconds));
                    }
                    catch (Exception ex) when (ex is FormatException or ArgumentException)
                    {
                        sw.Stop();
                        return new IpcResponse(IpcTransport.ProtocolVersion, true,
                            ProxyTest: new ProxyTestResultDto(false, "InvalidConfiguration", ex.Message, sw.ElapsedMilliseconds));
                    }
                }
                case "GetAdapters":
                    return new IpcResponse(IpcTransport.ProtocolVersion, true, Adapters: IpHelperNative.EnumerateAdapters());

                case "GetConnections":
                    return new IpcResponse(IpcTransport.ProtocolVersion, true, Connections: backend.GetActiveConnections());

                case "DisconnectConnection":
                {
                    if (request.ConnectionId is null or 0)
                        return new IpcResponse(IpcTransport.ProtocolVersion, false, "InvalidConnectionId", "ConnectionId is required.");
                    var disconnected = backend.TryDisconnect(request.ConnectionId.Value);
                    return disconnected
                        ? new IpcResponse(IpcTransport.ProtocolVersion, true)
                        : new IpcResponse(IpcTransport.ProtocolVersion, false, "NotFound", "Connection is no longer active.");
                }
                default:
                    return new IpcResponse(IpcTransport.ProtocolVersion, false, "UnknownCommand", $"Unknown command '{request.Command}'.");
            }
        }
        catch (PolicyValidationException ex)
        {
            return new IpcResponse(IpcTransport.ProtocolVersion, false, ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or Win32Exception or InvalidOperationException or SocketException)
        {
            return new IpcResponse(IpcTransport.ProtocolVersion, false, ex.GetType().Name, ex.Message);
        }
    }

    private ServiceStatusDto BuildStatusDto(IRoutingBackend backend, IpcCallerContext caller)
    {
        var drv = backend.QueryStatus();
        var guards = WfpGuardManager.CountPersistentGuards();
        var dnsRunning = activeDnsServer?.IsRunning == true && currentDnsConfig.Mode == DnsMode.GlobalSecureDns;
        var dnsLevel = dnsRunning
            ? ProtectionLevel.Active
            : currentDnsConfig.Mode == DnsMode.GlobalSecureDns
                ? ProtectionLevel.FailClosed
                : ProtectionLevel.Inactive;
        var bootActive = WfpGuardManager.CountBootGuards() > 0;
        var (vpnConflict, vpnDetail) = backend.GetVpnConflictStatus();
        return new ServiceStatusDto(
            protectionState,
            transportLevel,
            dnsLevel,
            bootActive ? ProtectionLevel.Active : ProtectionLevel.Inactive,
            dnsRunning ? "GlobalSecureDns" : "SystemDns",
            currentPolicy?.Generation ?? 0,
            drv.Generation,
            drv.LiveRoutes,
            drv.Rules,
            guards,
            drv.TrackedFlows,
            drv.AbortedFlows,
            drv.KernelMatches,
            drv.WatchdogTimeouts,
            drv.RelayRevocations,
            drv.RelayHealthy,
            backend.ActiveConnectionCount,
            caller.Sid,
            caller.IsAdmin,
            lastError,
            backend.Name,
            vpnConflict,
            vpnDetail);
    }

    private ulong NextGeneration(ulong floor = 0)
    {
        var current = unchecked((ulong)Interlocked.Read(ref activeGeneration));
        return Math.Max(Math.Max(current + 1, floor), checked((ulong)DateTime.UtcNow.Ticks));
    }

    private static async Task<(string? Detail, string? ExternalIp)> TryInspectTunnelEgressAsync(
        ProxySession session,
        string targetHost,
        ushort targetPort,
        CancellationToken ct)
    {
        if (targetPort != 443)
            return (null, null);

        string? requestPath;
        if (string.Equals(targetHost, "1.1.1.1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(targetHost, "1.0.0.1", StringComparison.OrdinalIgnoreCase))
        {
            requestPath = "/cdn-cgi/trace";
        }
        else if (string.Equals(targetHost, "api.ipify.org", StringComparison.OrdinalIgnoreCase))
        {
            requestPath = "/";
        }
        else
        {
            return (null, null);
        }

        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(4));
            await using var ssl = new System.Net.Security.SslStream(session.Stream, leaveInnerStreamOpen: true);
            await ssl.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions { TargetHost = targetHost }, probeCts.Token);
            var req = Encoding.ASCII.GetBytes(
                $"GET {requestPath} HTTP/1.1\r\nHost: {targetHost}\r\nUser-Agent: AppRoute/1.0.0\r\nConnection: close\r\n\r\n");
            await ssl.WriteAsync(req, probeCts.Token);
            await ssl.FlushAsync(probeCts.Token);

            var buf = new byte[4096];
            var total = 0;
            while (total < buf.Length)
            {
                var n = await ssl.ReadAsync(buf.AsMemory(total, buf.Length - total), probeCts.Token);
                if (n == 0) break;
                total += n;
            }
            var text = Encoding.UTF8.GetString(buf, 0, total);
            var bodyIdx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (bodyIdx < 0) return (null, null);
            var body = text[(bodyIdx + 4)..].Trim();

            if (requestPath == "/cdn-cgi/trace")
            {
                string? ip = null;
                string? loc = null;
                foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (line.StartsWith("ip=", StringComparison.OrdinalIgnoreCase)) ip = line[3..].Trim();
                    else if (line.StartsWith("loc=", StringComparison.OrdinalIgnoreCase)) loc = line[4..].Trim();
                }
                if (!string.IsNullOrWhiteSpace(ip))
                {
                    var locPart = string.IsNullOrWhiteSpace(loc) ? "" : $" ({loc})";
                    return ($"Connected | IP: {ip}{locPart}", ip);
                }
            }
            else if (IPAddress.TryParse(body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim(), out var parsedIp))
            {
                var ipText = parsedIp.ToString();
                return ($"Connected | IP: {ipText}", ipText);
            }
        }
        catch
        {
            // Tunnel connect itself already succeeded; egress IP lookup is best-effort.
        }
        return (null, null);
    }

    private static async Task<PolicyDefinition> LoadPolicyAsync(string path, CancellationToken ct)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is <= 0 or > 1024 * 1024)
            throw new InvalidDataException("Policy file is missing, empty, or larger than 1 MiB.");
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return JsonSerializer.Deserialize<PolicyDefinition>(await File.ReadAllTextAsync(path, ct), options)
            ?? throw new InvalidDataException("Policy document is empty.");
    }
}
