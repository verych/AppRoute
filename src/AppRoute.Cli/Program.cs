using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using AppRoute.Contracts;
using AppRoute.Core;
using AppRoute.Dns;
using AppRoute.DriverControl;
using AppRoute.Proxy;
using AppRoute.Wintun;

if (args.Length >= 1 && args[0] == "status")
{
    try { return await RunUnifiedStatusAsync(); }
    catch (Exception ex) when (ex is IOException or TimeoutException or Win32Exception or InvalidDataException)
    {
        Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

if (args.Length == 1 && args[0] == "adapters")
{
    foreach (var nic in IpHelperNative.EnumerateAdapters())
    {
        var ips = nic.IpAddresses.Count > 0 ? string.Join(",", nic.IpAddresses) : "-";
        Console.WriteLine($"Guid={nic.InterfaceGuid} Name=\"{nic.Name}\" IfIndex={nic.InterfaceIndex} Up={nic.IsUp} Tunnel={nic.IsTunnelOrVpn} IPs={ips} Desc=\"{nic.Description}\"");
    }
    return 0;
}

if (args.Length is >= 1 and <= 3 && args[0] == "presets")
{
    var proxyGuid = args.Length >= 3 ? Guid.Parse(args[2]) : Guid.NewGuid();
    var all = PresetProfiles.BuildAll(proxyGuid);
    if (args.Length == 1)
    {
        foreach (var p in all)
            Console.WriteLine($"{p.Key}: {p.DisplayName} ({p.Rules.Count} rules) - {p.ScopeNote}");
        return 0;
    }
    var match = all.FirstOrDefault(p => string.Equals(p.Key, args[1], StringComparison.OrdinalIgnoreCase));
    if (match is null)
    {
        Console.Error.WriteLine($"Unknown preset '{args[1]}'. Available: {string.Join(", ", all.Select(p => p.Key))}");
        return 2;
    }
    var json = JsonSerializer.Serialize(match, new JsonSerializerOptions(IpcTransport.JsonOptions) { WriteIndented = true });
    Console.WriteLine(json);
    return 0;
}

if (args.Length >= 2 && args[0] == "validate")
{
    try { return await RunValidateCommandAsync(args); }
    catch (Exception ex) when (ex is IOException or JsonException or PolicyValidationException or ArgumentException or InvalidDataException)
    {
        Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

if (args.Length == 2 && args[0] == "diagnostics")
{
    try { return await RunDiagnosticsCommandAsync(args[1]); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or ArgumentException or InvalidDataException)
    {
        Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

if (args.Length >= 1 && args[0] == "run")
{
    try { return await RunProfileCommandAsync(args); }
    catch (Exception ex) when (ex is IOException or JsonException or PolicyValidationException or ArgumentException or Win32Exception or InvalidDataException or FileNotFoundException)
    {
        Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

if (args.Length >= 2 && args[0] == "run-lab")
{
    try { return await ProtectedLauncher.RunAsync(args[1], args.Skip(2).ToArray()); }
    catch (Exception ex) when (ex is IOException or ArgumentException or Win32Exception or InvalidDataException)
    {
        Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

if (args.Length == 4 && args[0] == "relay-supervised")
{
    try { return await RunSupervisedRelayAsync(args[1], uint.Parse(args[2]), args[3]); }
    catch (Exception ex) when (ex is IOException or JsonException or PolicyValidationException or ArgumentException or Win32Exception or InvalidDataException or FormatException)
    {
        Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

if (args.Length >= 1 && args[0].StartsWith("service-", StringComparison.Ordinal))
{
    try { return await RunServiceIpcCommandAsync(args); }
    catch (Exception ex) when (ex is IOException or JsonException or PolicyValidationException or ArgumentException or Win32Exception or InvalidDataException or FormatException or TimeoutException)
    {
        Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

if (args.Length is 5 or 6 && args[0] == "dns-query")
{
    try { return await RunDnsQueryAsync(args); }
    catch (Exception ex) when (ex is IOException or SocketException or ArgumentException or FormatException or InvalidDataException or OperationCanceledException)
    {
        Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

if ((args.Length == 1 && args[0] is not ("driver-version" or "driver-clear" or "driver-status" or "guard-status" or "recover-wfp")) ||
    (args.Length == 2 && args[0] is not ("validate-policy" or "relay" or "driver-config" or "driver-snapshot" or "driver-rules" or "guard-sync" or "boot-guard-set")) ||
    args.Length is < 1 or > 2)
{
    Console.Error.WriteLine("Usage: approute status | validate <policy.json> [exe] [ip] [port] | diagnostics <output.zip> | run --profile <policy.json> -- <exe> [args...] | validate-policy <file.json> | relay <file.json> | relay-supervised <file.json> <watchdog-ms> <close-signal> | driver-version | driver-status | driver-clear | driver-config <file.json> | driver-snapshot <file.json> | driver-rules <file.json> | guard-sync <policy.json> | guard-status | boot-guard-set <on|off> | recover-wfp | service-status | service-apply <policy.json> | service-set-secret <proxy-guid> <user> | service-delete-secret <proxy-guid> | service-test-proxy <proxy-guid> <host> <port> | service-connections | service-disconnect <connection-id> | service-dns-set <dns.json> | service-dns-status | service-dns-restore | service-boot-guard <on|off> | dns-query <server> <port> <name> <A|AAAA|TXT> [udp|tcp] | run-lab <exe> [args...]");
    return 2;
}

try
{
    if (args[0] == "driver-version")
    {
        using var driver = new DriverClient();
        driver.VerifyVersion();
        Console.WriteLine($"AppRoute driver ABI {DriverConfigCodec.Version} is available.");
        return 0;
    }
    if (args[0] == "driver-clear")
    {
        using var driver = new DriverClient();
        driver.Clear();
        Console.WriteLine("AppRoute driver rules and routes cleared.");
        return 0;
    }
    if (args[0] == "driver-status")
    {
        using var driver = new DriverClient();
        var status = driver.QueryStatus();
        Console.WriteLine($"Generation={status.Generation} LiveRoutes={status.LiveRoutes} Rules={status.Rules} TrackedFlows={status.TrackedFlows} AbortedFlows={status.AbortedFlows} UntrackedFlows={status.UntrackedFlows} KernelMatches={status.KernelMatches} WatchdogTimeouts={status.WatchdogTimeouts} RelayRevocations={status.RelayRevocations} RelayHealthy={(status.RelayHealthy ? 1 : 0)}");
        return 0;
    }
    if (args[0] == "guard-status")
    {
        var count = WfpGuardManager.CountPersistentGuards();
        var bootCount = WfpGuardManager.CountBootGuards();
        Console.WriteLine($"PersistentGuardFilters={count} BootGuardFilters={bootCount}");
        return 0;
    }
    if (args[0] == "boot-guard-set")
    {
        var enabled = ParseOnOff(args[1]);
        var count = WfpGuardManager.SyncBootGuard(enabled);
        Console.WriteLine($"BootGuardEnabled={enabled} BootGuardFilters={count}");
        return 0;
    }
    if (args[0] == "recover-wfp")
    {
        var removed = WfpGuardManager.RemoveAllPersistentGuards(removeProviderAndSublayer: true);
        Console.WriteLine($"RemovedPersistentGuardFilters={removed}");
        return 0;
    }

    var file = new FileInfo(args[1]);
    if (!file.Exists || file.Length is <= 0 or > 1024 * 1024)
        throw new InvalidDataException("Policy file is missing, empty, or larger than 1 MiB.");
    var options = CreateJsonOptions();
    if (args[0] == "driver-config")
    {
        var config = JsonSerializer.Deserialize<DriverConfiguration>(await File.ReadAllTextAsync(file.FullName), options)
            ?? throw new InvalidDataException("Driver configuration is empty.");
        using var driver = new DriverClient();
        driver.Apply(config);
        Console.WriteLine($"Laboratory driver configuration generation {config.Generation} applied.");
        return 0;
    }
    if (args[0] == "driver-snapshot")
    {
        var routes = JsonSerializer.Deserialize<DriverConfiguration[]>(await File.ReadAllTextAsync(file.FullName), options)
            ?? throw new InvalidDataException("Driver snapshot is empty.");
        using var driver = new DriverClient();
        driver.ApplySnapshot(routes);
        Console.WriteLine($"Laboratory driver snapshot generation {routes[0].Generation} with {routes.Length} routes applied.");
        return 0;
    }
    if (args[0] == "driver-rules")
    {
        var payload = JsonSerializer.Deserialize<DriverRulesInput>(await File.ReadAllTextAsync(file.FullName), options)
            ?? throw new InvalidDataException("Driver ruleset is empty.");
        var kernelRules = payload.Rules.Select(rule =>
        {
            var ntPath = !string.IsNullOrWhiteSpace(rule.NtPath)
                ? rule.NtPath
                : !string.IsNullOrWhiteSpace(rule.ExecutablePath)
                    ? NtPathResolver.ToNtDevicePath(rule.ExecutablePath)
                    : throw new InvalidDataException("Each rule requires NtPath or ExecutablePath.");
            return new DriverKernelRule(
                rule.RuleId,
                rule.ProxyId,
                rule.Priority,
                rule.RelayPid,
                rule.RelayCreationTime,
                rule.RelayPort,
                rule.Mode,
                ntPath,
                rule.IncludeChildren);
        }).ToArray();
        using var driver = new DriverClient();
        driver.ApplyRules(payload.Generation, kernelRules);
        Console.WriteLine($"Laboratory driver ruleset generation {payload.Generation} with {kernelRules.Length} rules applied.");
        return 0;
    }
    var definition = JsonSerializer.Deserialize<PolicyDefinition>(await File.ReadAllTextAsync(file.FullName), options)
        ?? throw new InvalidDataException("Policy document is empty.");
    var policy = PolicyCompiler.Compile(definition);
    if (args[0] == "guard-sync")
    {
        var paths = definition.Rules.Select(r => Path.GetFullPath(r.ExecutablePath)).ToArray();
        var installed = WfpGuardManager.SyncPersistentGuards(paths);
        Console.WriteLine($"Synchronized {installed} persistent guard filters.");
        return 0;
    }
    if (args[0] == "validate-policy")
    {
        Console.WriteLine($"Valid policy generation {policy.Generation}, {definition.Rules.Count} rules, {policy.Proxies.Count} proxies.");
        return 0;
    }

    if (policy.Proxies.Values.Any(p => p.HasCredentials))
        throw new InvalidDataException("Lab relay cannot load credentials from policy JSON.");
    var relay = new WfpRelayServer(policy, new Dictionary<Guid, ProxyCredentials>(),
        report: code => Console.Error.WriteLine($"Relay event: {code}"));
    using var shutdown = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
    Console.WriteLine($"Lab relay listening on 127.0.0.1 and [::1], port {relay.Port}, PID {relay.ProcessId}.");
    Console.WriteLine("Traffic is not protected until the WFP driver and filters are installed in the VM.");
    await relay.RunAsync(shutdown.Token);
    return 0;
}
catch (Exception ex) when (ex is IOException or JsonException or PolicyValidationException or ArgumentException or Win32Exception or InvalidDataException)
{
    Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
    return 1;
}

static JsonSerializerOptions CreateJsonOptions()
{
    var options = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    options.Converters.Add(new JsonStringEnumConverter());
    return options;
}

static async Task<int> RunServiceIpcCommandAsync(string[] args)
{
    switch (args[0])
    {
        case "service-status" when args.Length == 1:
        {
            var resp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetStatus"));
            if (!resp.Ok || resp.Status is null) return PrintIpcError(resp);
            var s = resp.Status;
            Console.WriteLine($"State={s.State} Backend={s.InterceptBackend} TransportProtection={s.TransportProtection} DnsMode={s.DnsMode} PolicyGeneration={s.PolicyGeneration} DriverGeneration={s.DriverGeneration} LiveRoutes={s.LiveRoutes} KernelRules={s.KernelRules} PersistentGuards={s.PersistentGuards} ActiveRelayConnections={s.ActiveRelayConnections} RelayHealthy={(s.RelayHealthy ? 1 : 0)} CallerSid={s.CallerSid} CallerIsAdmin={s.CallerIsAdmin} BootProtection={s.BootProtection} VpnConflict={s.VpnConflictDetected}");
            return 0;
        }
        case "service-apply" when args.Length == 2:
        {
            var file = new FileInfo(args[1]);
            if (!file.Exists || file.Length is <= 0 or > 1024 * 1024)
                throw new InvalidDataException("Policy file is missing, empty, or larger than 1 MiB.");
            var policy = JsonSerializer.Deserialize<PolicyDefinition>(
                await File.ReadAllTextAsync(file.FullName), CreateJsonOptions())
                ?? throw new InvalidDataException("Policy document is empty.");
            var resp = await IpcClient.SendAsync(
                new IpcRequest(IpcTransport.ProtocolVersion, "ApplyPolicy", Policy: policy),
                TimeSpan.FromSeconds(15));
            if (!resp.Ok || resp.Status is null) return PrintIpcError(resp);
            Console.WriteLine($"APPLIED generation={resp.Status.PolicyGeneration} state={resp.Status.State}");
            return 0;
        }
        case "service-set-secret" when args.Length is 3 or 4:
        {
            var proxyId = Guid.Parse(args[1]);
            var user = args[2];
            var password = args.Length == 4 && args[3] != "--stdin"
                ? args[3]
                : Environment.GetEnvironmentVariable("APPROUTE_SECRET_PASSWORD")
                    ?? (args.Length == 4 && args[3] == "--stdin"
                        ? (await Console.In.ReadToEndAsync()).TrimEnd('\r', '\n')
                        : throw new InvalidDataException("Provide password via APPROUTE_SECRET_PASSWORD or --stdin."));
            var resp = await IpcClient.SendAsync(new IpcRequest(
                IpcTransport.ProtocolVersion,
                "SetProxySecret",
                ProxyId: proxyId,
                UserName: user,
                Password: password));
            if (!resp.Ok) return PrintIpcError(resp);
            Console.WriteLine($"SECRET_SAVED proxy={proxyId:D}");
            return 0;
        }
        case "service-delete-secret" when args.Length == 2:
        {
            var proxyId = Guid.Parse(args[1]);
            var resp = await IpcClient.SendAsync(new IpcRequest(
                IpcTransport.ProtocolVersion,
                "DeleteProxySecret",
                ProxyId: proxyId));
            if (!resp.Ok) return PrintIpcError(resp);
            Console.WriteLine($"SECRET_DELETED proxy={proxyId:D}");
            return 0;
        }
        case "service-test-proxy" when args.Length == 4:
        {
            var proxyId = Guid.Parse(args[1]);
            var host = args[2];
            var port = ushort.Parse(args[3]);
            var resp = await IpcClient.SendAsync(
                new IpcRequest(
                    IpcTransport.ProtocolVersion,
                    "TestProxy",
                    ProxyId: proxyId,
                    TestTargetHost: host,
                    TestTargetPort: port),
                TimeSpan.FromSeconds(20));
            if (!resp.Ok || resp.ProxyTest is null) return PrintIpcError(resp);
            if (!resp.ProxyTest.Succeeded)
            {
                Console.Error.WriteLine($"PROXY_TEST_FAILED {resp.ProxyTest.ErrorCode}: {resp.ProxyTest.Detail}");
                return 1;
            }
            Console.WriteLine($"PROXY_TEST_OK elapsed_ms={resp.ProxyTest.ElapsedMs}");
            return 0;
        }
        case "service-connections" when args.Length == 1:
        {
            var resp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetConnections"));
            if (!resp.Ok || resp.Connections is null) return PrintIpcError(resp);
            if (resp.Connections.Count == 0)
            {
                Console.WriteLine("NO_ACTIVE_CONNECTIONS");
                return 0;
            }
            foreach (var c in resp.Connections)
                Console.WriteLine($"CONN id={c.ConnectionId} pid={c.ProcessId} dest={c.Destination} sent={c.BytesSent} recv={c.BytesReceived}");
            return 0;
        }
        case "service-disconnect" when args.Length == 2:
        {
            var id = ulong.Parse(args[1]);
            var resp = await IpcClient.SendAsync(new IpcRequest(
                IpcTransport.ProtocolVersion,
                "DisconnectConnection",
                ConnectionId: id));
            if (!resp.Ok) return PrintIpcError(resp);
            Console.WriteLine($"DISCONNECTED id={id}");
            return 0;
        }
        case "service-dns-set" when args.Length == 2:
        {
            var file = new FileInfo(args[1]);
            if (!file.Exists || file.Length is <= 0 or > 1024 * 1024)
                throw new InvalidDataException("DNS configuration file is missing, empty, or larger than 1 MiB.");
            var dns = JsonSerializer.Deserialize<DnsConfiguration>(
                await File.ReadAllTextAsync(file.FullName), CreateJsonOptions())
                ?? throw new InvalidDataException("DNS configuration is empty.");
            var resp = await IpcClient.SendAsync(
                new IpcRequest(IpcTransport.ProtocolVersion, "SetDnsConfig", DnsConfig: dns),
                TimeSpan.FromSeconds(25));
            if (!resp.Ok || resp.DnsStats is null) return PrintIpcError(resp);
            var restored = resp.DnsRestore?.RestoredAdapters ?? 0;
            var conflicts = resp.DnsRestore?.Conflicts.Count ?? 0;
            Console.WriteLine($"DNS_SET mode={resp.DnsStats.Mode} running={resp.DnsStats.ResolverRunning} guards={resp.DnsStats.WfpDnsGuardFilters} restored={restored} conflicts={conflicts}");
            if (resp.DnsRestore is not null)
            {
                foreach (var c in resp.DnsRestore.Conflicts)
                    Console.WriteLine($"DNS_CONFLICT iface={c.InterfaceName} family={c.Family} actual={string.Join(",", c.ActualCurrent)}");
            }
            return 0;
        }
        case "service-dns-status" when args.Length == 1:
        {
            var resp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetDnsStatus"));
            if (!resp.Ok || resp.DnsStats is null) return PrintIpcError(resp);
            var d = resp.DnsStats;
            Console.WriteLine($"Mode={d.Mode} ResolverRunning={d.ResolverRunning} ListenPort={d.ListenPort} WfpDnsGuardFilters={d.WfpDnsGuardFilters} TotalQueries={d.TotalQueries} CacheHits={d.CacheHits} DohQueries={d.DohQueries} SplitDnsQueries={d.SplitDnsQueries} TruncatedUdpReplies={d.TruncatedUdpReplies} TcpQueries={d.TcpQueries} FailedQueries={d.FailedQueries} SnapshotCount={d.SnapshotCount}");
            return 0;
        }
        case "service-dns-restore" when args.Length == 1:
        {
            var resp = await IpcClient.SendAsync(
                new IpcRequest(IpcTransport.ProtocolVersion, "RestoreDns"),
                TimeSpan.FromSeconds(25));
            if (!resp.Ok) return PrintIpcError(resp);
            var restored = resp.DnsRestore?.RestoredAdapters ?? 0;
            var conflicts = resp.DnsRestore?.Conflicts.Count ?? 0;
            Console.WriteLine($"DNS_RESTORED restored={restored} conflicts={conflicts}");
            return 0;
        }
        case "service-boot-guard" when args.Length == 2:
        {
            var enabled = ParseOnOff(args[1]);
            var resp = await IpcClient.SendAsync(
                new IpcRequest(IpcTransport.ProtocolVersion, "SetBootGuard", GlobalBootGuard: enabled));
            if (!resp.Ok || resp.Status is null) return PrintIpcError(resp);
            Console.WriteLine($"BOOT_GUARD enabled={enabled} BootProtection={resp.Status.BootProtection}");
            return 0;
        }
        default:
            Console.Error.WriteLine("Invalid service IPC command arguments.");
            return 2;
    }
}

static async Task<int> RunDnsQueryAsync(string[] args)
{
    var serverIp = IPAddress.Parse(args[1]);
    var port = ushort.Parse(args[2]);
    var qname = args[3];
    var qtype = args[4].ToUpperInvariant() switch
    {
        "A" => DnsMessageCodec.TypeA,
        "AAAA" => DnsMessageCodec.TypeAaaa,
        "TXT" => DnsMessageCodec.TypeTxt,
        _ => throw new ArgumentException("Supported DNS record types: A, AAAA, TXT.")
    };
    var proto = args.Length == 6 ? args[5].ToLowerInvariant() : "udp";
    var query = DnsMessageCodec.BuildQuery(0x1234, qname, qtype);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));

    byte[] reply;
    if (proto == "tcp")
    {
        using var tcp = new TcpClient(serverIp.AddressFamily);
        await tcp.ConnectAsync(serverIp, port, timeout.Token);
        await using var stream = tcp.GetStream();
        var lenBuf = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(lenBuf, checked((ushort)query.Length));
        await stream.WriteAsync(lenBuf, timeout.Token);
        await stream.WriteAsync(query, timeout.Token);
        await stream.FlushAsync(timeout.Token);
        await stream.ReadExactlyAsync(lenBuf, timeout.Token);
        var respLen = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
        reply = new byte[respLen];
        await stream.ReadExactlyAsync(reply, timeout.Token);
    }
    else if (proto == "udp")
    {
        using var udp = new UdpClient(serverIp.AddressFamily);
        udp.Connect(serverIp, port);
        await udp.SendAsync(query, timeout.Token);
        reply = (await udp.ReceiveAsync(timeout.Token)).Buffer;
    }
    else
    {
        throw new ArgumentException("Protocol must be udp or tcp.");
    }

    if (!DnsMessageCodec.TryFormatAnswerSummary(reply, out var rcode, out var truncated, out var summary))
        throw new InvalidDataException("Malformed DNS response.");
    Console.WriteLine($"DNS_REPLY rcode={rcode} truncated={(truncated ? 1 : 0)} answers={summary}");
    return 0;
}

static bool ParseOnOff(string value) => value.ToLowerInvariant() switch
{
    "on" or "true" or "1" => true,
    "off" or "false" or "0" => false,
    _ => throw new ArgumentException("Expected 'on' or 'off'.")
};

static async Task<int> RunUnifiedStatusAsync()
{
    ServiceStatusDto? status = null;
    DnsStatsDto? dns = null;
    var connected = false;
    string? ipcError = null;
    try
    {
        var resp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetStatus"), TimeSpan.FromSeconds(5));
        if (resp.Ok && resp.Status is not null)
        {
            status = resp.Status;
            connected = true;
            var dnsResp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetDnsStatus"), TimeSpan.FromSeconds(5));
            if (dnsResp.Ok) dns = dnsResp.DnsStats;
        }
        else
        {
            ipcError = $"{resp.ErrorCode}: {resp.ErrorMessage}";
        }
    }
    catch (Exception ex) when (ex is IOException or TimeoutException)
    {
        ipcError = ex.Message;
    }

    var badge = ProtectionBadgeHelper.Evaluate(status, connected);
    Console.WriteLine($"Badge: {badge.Title} ({badge.Kind})");
    Console.WriteLine($"Detail: {badge.Detail}");
    if (status is not null)
    {
        Console.WriteLine($"ServiceState={status.State} TransportProtection={status.TransportProtection} DnsMode={status.DnsMode} DnsProtection={status.DnsProtection} BootProtection={status.BootProtection}");
        Console.WriteLine($"Backend={status.InterceptBackend} PolicyGeneration={status.PolicyGeneration} DriverGeneration={status.DriverGeneration} LiveRoutes={status.LiveRoutes} KernelRules={status.KernelRules} PersistentGuards={status.PersistentGuards} ActiveConnections={status.ActiveRelayConnections} CallerIsAdmin={status.CallerIsAdmin} VpnConflict={status.VpnConflictDetected}");
        if (status.VpnConflictDetected && !string.IsNullOrWhiteSpace(status.VpnConflictDetail))
            Console.WriteLine($"VpnConflictDetail: {status.VpnConflictDetail}");
        if (dns is not null)
            Console.WriteLine($"DnsStats: ResolverRunning={dns.ResolverRunning} ListenPort={dns.ListenPort} WfpDnsGuardFilters={dns.WfpDnsGuardFilters} TotalQueries={dns.TotalQueries}");
    }
    else
    {
        Console.WriteLine($"ServiceStatus: Unavailable ({ipcError ?? "not running"})");
    }

    try
    {
        using var drv = new DriverClient();
        var drvStatus = drv.QueryStatus();
        Console.WriteLine($"Driver: Generation={drvStatus.Generation} LiveRoutes={drvStatus.LiveRoutes} Rules={drvStatus.Rules} RelayHealthy={(drvStatus.RelayHealthy ? 1 : 0)}");
    }
    catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException)
    {
        Console.WriteLine($"Driver: Direct handle unavailable ({ex.Message})");
    }
    return connected ? 0 : 1;
}

static async Task<int> RunValidateCommandAsync(string[] args)
{
    var file = new FileInfo(args[1]);
    if (!file.Exists || file.Length is <= 0 or > 1024 * 1024)
        throw new InvalidDataException("Policy file is missing, empty, or larger than 1 MiB.");
    var definition = JsonSerializer.Deserialize<PolicyDefinition>(
        await File.ReadAllTextAsync(file.FullName), CreateJsonOptions())
        ?? throw new InvalidDataException("Policy document is empty.");
    var compiled = PolicyCompiler.Compile(definition);
    Console.WriteLine($"VALID policy generation={compiled.Generation} rules={definition.Rules.Count} proxies={compiled.Proxies.Count}");
    foreach (var r in definition.Rules.OrderBy(r => r.Priority))
        Console.WriteLine($"  Rule priority={r.Priority} action={r.Action} children={r.IncludeChildren} exe={r.ExecutablePath}");
    if (args.Length >= 3)
    {
        var ip = args.Length >= 4 ? args[3] : null;
        var port = args.Length >= 5 ? args[4] : null;
        var preview = RulePreviewHelper.Explain(definition, args[2], ip, port);
        Console.WriteLine(preview.Summary);
        if (!preview.IsValid) return 1;
    }
    return 0;
}

static async Task<int> RunDiagnosticsCommandAsync(string outputZipPath)
{
    var fullZip = Path.GetFullPath(outputZipPath);
    ServiceStatusDto? status = null;
    DnsStatsDto? dns = null;
    PolicyDefinition? policy = null;
    IReadOnlyList<ActiveConnectionDto>? conns = null;
    var summary = new System.Text.StringBuilder();

    try
    {
        var stResp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetStatus"), TimeSpan.FromSeconds(5));
        if (stResp.Ok) status = stResp.Status;
        var dnsResp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetDnsStatus"), TimeSpan.FromSeconds(5));
        if (dnsResp.Ok) dns = dnsResp.DnsStats;
        var polResp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetPolicy"), TimeSpan.FromSeconds(5));
        if (polResp.Ok) policy = polResp.Policy;
        var connResp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetConnections"), TimeSpan.FromSeconds(5));
        if (connResp.Ok) conns = connResp.Connections;
    }
    catch (Exception ex) when (ex is IOException or TimeoutException)
    {
        summary.AppendLine($"Service IPC unavailable: {ex.Message}");
    }

    try
    {
        var pg = WfpGuardManager.CountPersistentGuards();
        var dg = WfpGuardManager.CountDnsLeakGuards();
        var bg = WfpGuardManager.CountBootGuards();
        summary.AppendLine($"WFP Filters: Persistent={pg}, Dns={dg}, Boot={bg}");
    }
    catch (Exception ex)
    {
        summary.AppendLine($"WFP guard enumeration unavailable: {ex.Message}");
    }

    var events = new List<string>();
    try
    {
        if (OperatingSystem.IsWindows())
        {
            using var proc = Process.Start(new ProcessStartInfo("wevtutil.exe",
                "qe Application /q:\"*[System[Provider[@Name='AppRouteLabService']]]\" /f:text /rd:true /c:30")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc is not null)
            {
                var stdout = await proc.StandardOutput.ReadToEndAsync();
                await proc.WaitForExitAsync();
                if (!string.IsNullOrWhiteSpace(stdout))
                    events.Add(stdout);
            }
        }
    }
    catch
    {
        events.Add("Application event log unavailable.");
    }

    await DiagnosticsPackager.CreateArchiveAsync(
        fullZip,
        status,
        dns,
        policy,
        conns,
        summary.ToString(),
        events);
    Console.WriteLine($"DIAGNOSTICS_WRITTEN path={fullZip}");
    return 0;
}

static async Task<int> RunProfileCommandAsync(string[] args)
{
    string? profilePath = null;
    var sepIndex = -1;
    for (var i = 1; i < args.Length; i++)
    {
        if (args[i] == "--")
        {
            sepIndex = i;
            break;
        }
        if (args[i] == "--profile" && i + 1 < args.Length)
        {
            profilePath = args[++i];
        }
    }
    if (string.IsNullOrWhiteSpace(profilePath) || sepIndex < 0 || sepIndex + 1 >= args.Length)
    {
        Console.Error.WriteLine("Usage: approute run --profile <policy.json> -- <exe> [args...]");
        return 2;
    }

    var file = new FileInfo(profilePath);
    if (!file.Exists || file.Length is <= 0 or > 1024 * 1024)
        throw new InvalidDataException("Profile policy file is missing, empty, or larger than 1 MiB.");
    var definition = JsonSerializer.Deserialize<PolicyDefinition>(
        await File.ReadAllTextAsync(file.FullName), CreateJsonOptions())
        ?? throw new InvalidDataException("Profile policy document is empty.");
    _ = PolicyCompiler.Compile(definition);

    var exe = Path.GetFullPath(args[sepIndex + 1]);
    var explain = RulePreviewHelper.Explain(definition, exe, "93.184.216.34", "443");
    if (!explain.IsValid || explain.MatchedRule is null)
        throw new InvalidDataException($"Executable '{exe}' does not match any rule in profile '{profilePath}'.");

    var childArgs = args.Skip(sepIndex + 2).ToArray();
    return await ProtectedLauncher.RunAsync(exe, childArgs);
}

static int PrintIpcError(IpcResponse resp)
{
    Console.Error.WriteLine($"{resp.ErrorCode ?? "IpcError"}: {resp.ErrorMessage ?? "Request failed."}");
    return 1;
}

static async Task<int> RunSupervisedRelayAsync(string policyPath, uint watchdogMs, string closeSignalFile)
{
    var file = new FileInfo(policyPath);
    if (!file.Exists || file.Length is <= 0 or > 1024 * 1024)
        throw new InvalidDataException("Policy file is missing, empty, or larger than 1 MiB.");
    var definition = JsonSerializer.Deserialize<PolicyDefinition>(
        await File.ReadAllTextAsync(file.FullName), CreateJsonOptions())
        ?? throw new InvalidDataException("Policy document is empty.");
    var policy = PolicyCompiler.Compile(definition);
    if (policy.Proxies.Values.Any(p => p.HasCredentials))
        throw new InvalidDataException("Lab relay cannot load credentials from policy JSON.");

    using var current = Process.GetCurrentProcess();
    var relayPid = checked((uint)current.Id);
    var relayCreation = current.StartTime.ToFileTimeUtc();

    var relay = new WfpRelayServer(policy, new Dictionary<Guid, ProxyCredentials>(),
        report: code => Console.Error.WriteLine($"Relay event: {code}"));
    using var shutdown = new CancellationTokenSource();
    var relayTask = relay.RunAsync(shutdown.Token);

    var driver = new DriverClient();
    using var heartbeatCts = new CancellationTokenSource();
    Task heartbeatTask;
    try
    {
        driver.RegisterRelay(relayPid, relayCreation, relay.Port, watchdogMs, definition.Generation);
        var kernelRules = definition.Rules.OrderBy(r => r.Priority).Select(r =>
        {
            var mode = r.Action == RouteAction.Proxy ? DriverRouteMode.Proxy : DriverRouteMode.Block;
            return new DriverKernelRule(
                r.Id,
                mode == DriverRouteMode.Proxy ? r.ProxyId ?? Guid.Empty : Guid.Empty,
                checked((uint)r.Priority),
                mode == DriverRouteMode.Proxy ? relayPid : 0u,
                mode == DriverRouteMode.Proxy ? relayCreation : 0L,
                mode == DriverRouteMode.Proxy ? relay.Port : (ushort)0,
                mode,
                NtPathResolver.ToNtDevicePath(Path.GetFullPath(r.ExecutablePath)),
                r.IncludeChildren);
        }).ToArray();
        driver.ApplyRules(definition.Generation, kernelRules);

        var intervalMs = Math.Max(250, (int)(watchdogMs / 3));
        heartbeatTask = Task.Run(async () =>
        {
            while (!heartbeatCts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(intervalMs, heartbeatCts.Token);
                    driver.SendHeartbeat(relayPid, relayCreation);
                }
                catch (OperationCanceledException) when (heartbeatCts.Token.IsCancellationRequested) { break; }
            }
        });

        Console.WriteLine($"SUPERVISED_RELAY_READY pid={relayPid} port={relay.Port}");
        Console.Out.Flush();

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(closeSignalFile) && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        heartbeatCts.Cancel();
        try { await heartbeatTask; } catch { }
        driver.Dispose();
        Console.WriteLine("SUPERVISED_RELAY_HANDLE_CLOSED");
        Console.Out.Flush();

        await Task.Delay(10000);
        return 0;
    }
    finally
    {
        heartbeatCts.Cancel();
        driver.Dispose();
        shutdown.Cancel();
        try { await relayTask; } catch (OperationCanceledException) { }
    }
}

internal sealed record DriverRuleInput(
    Guid RuleId,
    Guid ProxyId,
    uint Priority,
    uint RelayPid,
    long RelayCreationTime,
    ushort RelayPort,
    DriverRouteMode Mode,
    string? NtPath = null,
    string? ExecutablePath = null,
    bool IncludeChildren = false);

internal sealed record DriverRulesInput(
    ulong Generation,
    DriverRuleInput[] Rules);
