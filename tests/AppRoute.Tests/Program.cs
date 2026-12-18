using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Dns;
using AppRoute.DriverControl;
using AppRoute.Core;
using AppRoute.Proxy;
using AppRoute.Storage;
using AppRoute.Wintun;

var tests = new (string Name, Func<Task> Run)[]
{
    ("policy precedence, inheritance and UDP block", PolicyAsync),
    ("policy validation rejects duplicate priority", InvalidPolicyAsync),
    ("SQLite policy generations and DPAPI secrets survive reopen", StorageAsync),
    ("proxy hostname requires explicit bootstrap IP", BootstrapAddressAsync),
    ("redirect context ABI rejects corrupt fields", RedirectContextAsync),
    ("driver configuration ABI has exact field layout", DriverConfigAsync),
    ("driver snapshot ABI carries two routes atomically", DriverSnapshotAsync),
    ("driver rules ABI encodes NT paths and rejects invalid rules", DriverRulesAsync),
    ("driver status ABI decodes counters and validates header", DriverStatusAsync),
    ("driver relay ABI encodes register and heartbeat requests", DriverRelayAsync),
    ("WFP P/Invoke struct layouts match Windows x64 ABI", WfpStructLayoutAsync),
    ("NT path resolver handles device prefix and rejects empty input", NtPathResolverAsync),
    ("IPC framing round-trips and rejects invalid frames", IpcFramingAsync),
    ("SQLite PolicyStore aborts pending generation and deletes credentials", PolicyStoreAbortAndDeleteAsync),
    ("relay supports hot policy swap and connection tracking", RelayHotSwapAndDisconnectAsync),
    ("DNS codec parses queries, TTL, truncation, and rejects pointer loops", DnsCodecAsync),
    ("DoH client resolves over SOCKS5 proxy and validates TLS certificate", DohOverProxyAsync),
    ("local DNS server handles DoH cache, TCP fallback, and split DNS no-fallback", LocalDnsServerAsync),
    ("adapter DNS compare-and-restore detects admin changes without overwriting", AdapterDnsCompareAndRestoreAsync),
    ("SQLite PolicyStore migrates to v2 and stores DNS config and snapshots", PolicyStoreV2DnsAsync),
    ("SQLite PolicyStore migrates to v3 and persists app settings", PolicyStoreV3SettingsAsync),
    ("UI badge helper never shows Protected for Applying or FailClosed", ProtectionBadgeStatesAsync),
    ("rule preview explains priority match and diagnostics archive redacts secrets", RulePreviewAndDiagnosticsRedactionAsync),
    ("relay rejects ordinary local socket without WFP metadata", OrdinarySocketAsync),
    ("relay listener closes direct local connections", ListenerRejectsDirectAsync),
    ("SOCKS5 handles fragmented response", Socks5Async),
    ("SOCKS5 sends UTF-8 credentials and domain target", Socks5AuthAsync),
    ("SOCKS5 rejects authentication downgrade", Socks5DowngradeAsync),
    ("HTTP CONNECT handles IPv6 and Basic", HttpAsync),
    ("HTTP CONNECT rejects 407", Http407Async),
    ("HTTP CONNECT bounds response headers", HttpHeaderLimitAsync),
    ("HTTPS CONNECT rejects untrusted proxy certificate", HttpsTrustAsync),
    ("Wintun NAT rewrites IPv4 TCP SYN and return packets with valid checksums", WintunNatIpv4TcpAsync),
    ("Wintun NAT rewrites IPv6 TCP SYN and return packets with valid checksums", WintunNatIpv6TcpAsync),
    ("Wintun NAT synthesizes TCP RST for blocked flows and invalidated sessions", WintunNatBlockRstAsync),
    ("Wintun NAT blocks UDP for Proxy rules and builds valid UDP replies for SystemDefault", WintunNatUdpAsync),
    ("P11 TLS SNI and HTTP Host inspector extracts credible domains", TlsSniAndHttpHostAsync),
    ("P11 policy supports failover chain, domain patterns, UDP allow, and presets", P11PolicyAndPresetsAsync),
    ("P11 SOCKS5 UDP ASSOCIATE framing encodes and decodes IPv4/IPv6 datagrams", Socks5UdpFramingAsync),
    ("proxy discovery detects no-auth SOCKS5/HTTP, rejects auth/non-proxy, persists cache", ProxyDiscoveryProbeAndCacheAsync),
    ("IPC carries TestProxyDraft and ProxyTestResultDto ExternalIp", DraftProxyTestIpcRoundTripAsync),
    ("StrangeVPN companion registry reconciles online, offline, reactivation, and route swaps", CompanionRegistryReconcileLifecycleAsync),
    ("Wintun table buffer sizing prevents LOH growth and route matching excludes tunnel LUID", WintunTableBufferSizingAndRouteMatchAsync),
    ("Wintun self-process loop guard blocks looped SYN with RST without tracking flow", WintunSelfProcessLoopGuardAsync),
    ("CompiledPolicy O(1) process fast path preserves inheritance and path normalization", CompiledPolicyFastPathAndNormalizationAsync),
    ("Domain preset catalog loads bundled presets, toggles cleanly, and compiles all domains in one rule", DomainPresetCatalogBundledAndToggleAsync),
    ("Domain preset updater fetches with URL fallback, caches atomically, and recovers from corrupt cache", DomainPresetRemoteUpdateAndCacheAsync),
    ("Global All Applications route (Proxy/Block/Direct) with per-app overrides, SQLite persistence, and listener PID bypass", GlobalDefaultRoutePrecedenceAndPersistenceAsync),
    ("Wintun NAT forwards ICMPv4/ICMPv6 Echo Requests, drops multicast, builds valid replies, and correlates tracert errors", WintunNatIcmpForwardAndReplyAsync),
    ("DomainFilterMode supports IncludeOnly (whitelist) and Exclude (all except listed) with SQLite persistence", DomainFilterModeIncludeAndExcludeAsync),
    ("Traffic telemetry persists Today and All-Time totals, rolls over at midnight, and resets cleanly", TrafficTelemetryPersistenceAndRolloverAsync)
};
var failures = 0;
foreach (var test in tests)
{
    try { await test.Run(); Console.WriteLine($"PASS {test.Name}"); }
    catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL {test.Name}: {ex}"); }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} passed");
return failures == 0 ? 0 : 1;

static Task PolicyAsync()
{
    var proxyId = Guid.NewGuid();
    var parent = new ProcessIdentity(10, 123, @"C:\Tools\parent.exe", "S-1-5-21-1-2-3-1001");
    var child = new ProcessIdentity(11, 124, @"C:\Tools\child.exe", parent.UserSid);
    var policy = PolicyCompiler.Compile(new PolicyDefinition(1,
    [
        new RuleDefinition(Guid.NewGuid(), 50, child.ExecutablePath, false, RouteAction.Direct,
            DestinationCidrs: ["10.0.0.0/8"], DestinationPorts: [new PortRange(443, 443)]),
        new RuleDefinition(Guid.NewGuid(), 100, parent.ExecutablePath, true, RouteAction.Proxy, proxyId,
            DestinationCidrs: ["0.0.0.0/0", "::/0"])
    ],
    [new ProxyDefinition(proxyId, "local", ProxyProtocol.Socks5, "127.0.0.1", 1080, false)]));
    var direct = policy.Evaluate(new ConnectionRequest(child, [parent], IPAddress.Parse("10.1.2.3"), 443, TransportProtocol.Tcp));
    Check(direct.Action == RouteAction.Direct && direct.Reason == "ExplicitRule", "Explicit rule lost.");
    var inherited = policy.Evaluate(new ConnectionRequest(child, [parent], IPAddress.Parse("93.184.216.34"), 443, TransportProtocol.Tcp));
    Check(inherited.Action == RouteAction.Proxy && inherited.ProxyId == proxyId, "Proxy inheritance failed.");
    var mapped = policy.Evaluate(new ConnectionRequest(child, [parent], IPAddress.Parse("::ffff:93.184.216.34"), 443, TransportProtocol.Tcp));
    Check(mapped.Action == RouteAction.Proxy, "IPv4-mapped address failed.");
    var udp = policy.Evaluate(new ConnectionRequest(child, [parent], IPAddress.Parse("93.184.216.34"), 443, TransportProtocol.Udp));
    Check(udp.Action == RouteAction.Block && udp.Reason == "UnsupportedTransport", "Proxy rule leaked UDP.");
    var unmanaged = policy.Evaluate(new ConnectionRequest(new ProcessIdentity(12, 125, @"C:\Other\app.exe", null), [],
        IPAddress.Loopback, 80, TransportProtocol.Tcp));
    Check(unmanaged.Action == RouteAction.SystemDefault, "Unmanaged process changed route.");
    return Task.CompletedTask;
}

static Task InvalidPolicyAsync()
{
    var rule = new RuleDefinition(Guid.NewGuid(), 1, @"C:\Tools\app.exe", false, RouteAction.Block);
    try
    {
        PolicyCompiler.Compile(new PolicyDefinition(1, [rule, rule with { Id = Guid.NewGuid() }], []));
        throw new Exception("Duplicate priority was accepted.");
    }
    catch (PolicyValidationException ex) when (ex.Code == "DuplicatePriority") { }
    return Task.CompletedTask;
}

static Task DriverConfigAsync()
{
    var ruleId = Guid.NewGuid();
    var proxyId = Guid.NewGuid();
    var config = new DriverConfiguration(7, ruleId, proxyId, 1234, 5678,
        133000000000000000, 133000000000000001, 2088, DriverRouteMode.Proxy);
    var bytes = DriverConfigCodec.Encode(config);
    Check(bytes.Length == 80, "Incorrect driver request size.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(bytes) == DriverConfigCodec.Magic, "Incorrect magic.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6)) == 80, "Incorrect size field.");
    Check(BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8)) == 7, "Incorrect generation offset.");
    Check(new Guid(bytes.AsSpan(16, 16)) == ruleId && new Guid(bytes.AsSpan(32, 16)) == proxyId,
        "Incorrect GUID offsets.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(48)) == 1234, "Incorrect target PID offset.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(52)) == 5678, "Incorrect relay PID offset.");
    Check(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(56)) == config.TargetCreationTime,
        "Incorrect target creation time offset.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(72)) == 2088, "Incorrect relay port offset.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(74)) == 2, "Incorrect route mode offset.");
    Check(bytes.AsSpan(76, 4).SequenceEqual(new byte[4]), "Reserved bytes are not zero.");
    Check(DriverConfigCodec.IsSupportedVersion([0x41, 0x50, 0x52, 0x54, 1, 0, 8, 0]),
        "Valid driver version was rejected.");
    Check(!DriverConfigCodec.IsSupportedVersion([0x41, 0x50, 0x52, 0x54, 2, 0, 8, 0]),
        "Incompatible driver version was accepted.");
    return Task.CompletedTask;
}

static Task DriverSnapshotAsync()
{
    var first = new DriverConfiguration(9, Guid.NewGuid(), Guid.NewGuid(), 1234, 5678,
        133000000000000000, 133000000000000001, 2088, DriverRouteMode.Proxy);
    var second = new DriverConfiguration(9, Guid.NewGuid(), Guid.NewGuid(), 4321, 5678,
        133000000000000002, 133000000000000001, 2088, DriverRouteMode.Proxy);
    var bytes = DriverSnapshotCodec.Encode([first, second]);
    Check(bytes.Length == 152, "Incorrect snapshot size.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4)) == 2, "Incorrect snapshot version.");
    Check(BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8)) == 9, "Incorrect snapshot generation.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(16)) == 2, "Incorrect route count.");
    Check(new Guid(bytes.AsSpan(24, 16)) == first.RuleId &&
        new Guid(bytes.AsSpan(88, 16)) == second.RuleId, "Incorrect route GUID offsets.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(56)) == 1234 &&
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(120)) == 4321, "Incorrect target PID offsets.");
    var childSnapshot = DriverSnapshotCodec.Encode([first with { IncludeChildren = true }]);
    Check(BinaryPrimitives.ReadUInt32LittleEndian(childSnapshot.AsSpan(84)) == 1,
        "Child inheritance flag was not encoded.");
    try
    {
        DriverSnapshotCodec.Encode([first, second with { TargetPid = first.TargetPid }]);
        throw new Exception("Duplicate target PID was accepted.");
    }
    catch (ArgumentException) { }
    var large = Enumerable.Range(1, 200)
        .Select(i => first with { TargetPid = (uint)(1000 + i), TargetCreationTime = 133000000000000000 + i })
        .ToArray();
    var largeBytes = DriverSnapshotCodec.Encode(large);
    Check(largeBytes.Length == DriverSnapshotCodec.HeaderSize + 200 * DriverSnapshotCodec.EntrySize,
        "Large snapshot size mismatch.");
    try
    {
        var tooMany = Enumerable.Range(1, DriverSnapshotCodec.MaxRoutes + 1)
            .Select(i => first with { TargetPid = (uint)(1000 + i), TargetCreationTime = 133000000000000000 + i })
            .ToArray();
        DriverSnapshotCodec.Encode(tooMany);
        throw new Exception("Oversized snapshot was accepted.");
    }
    catch (ArgumentException) { }
    return Task.CompletedTask;
}

static Task DriverRulesAsync()
{
    var rule1 = new DriverKernelRule(Guid.NewGuid(), Guid.NewGuid(), 10, 5000,
        133000000000000000, 25080, DriverRouteMode.Proxy, @"\Device\HarddiskVolume3\Apps\one.exe", true);
    var rule2 = new DriverKernelRule(Guid.NewGuid(), Guid.Empty, 20, 0,
        0, 0, DriverRouteMode.Block, @"\Device\HarddiskVolume3\Apps\two.exe", false);
    var bytes = DriverRulesCodec.Encode(42, [rule1, rule2]);
    var expectedLen = DriverRulesCodec.HeaderSize +
        2 * DriverRulesCodec.EntrySize +
        (rule1.NtPath.Length + rule2.NtPath.Length) * 2;
    Check(bytes.Length == expectedLen, "Incorrect rules buffer size.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(bytes) == DriverConfigCodec.Magic, "Incorrect rules magic.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4)) == DriverRulesCodec.Version, "Incorrect rules version.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6)) == DriverRulesCodec.HeaderSize, "Incorrect rules header size.");
    Check(BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8)) == 42, "Incorrect rules generation.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(16)) == 2, "Incorrect rules count.");

    var entry1Offset = DriverRulesCodec.HeaderSize;
    Check(new Guid(bytes.AsSpan(entry1Offset, 16)) == rule1.RuleId, "Incorrect rule 1 ID.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(entry1Offset + 32)) == 10, "Incorrect rule 1 priority.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(entry1Offset + 36)) == 5000, "Incorrect rule 1 relay PID.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(entry1Offset + 48)) == 25080, "Incorrect rule 1 relay port.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(entry1Offset + 50)) == (ushort)DriverRouteMode.Proxy, "Incorrect rule 1 mode.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(entry1Offset + 52)) == 1, "Incorrect rule 1 flags.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(entry1Offset + 56)) == (uint)rule1.NtPath.Length, "Incorrect rule 1 path length.");
    var decodedPath1 = Encoding.Unicode.GetString(bytes, entry1Offset + DriverRulesCodec.EntrySize, rule1.NtPath.Length * 2);
    Check(decodedPath1 == rule1.NtPath, "Incorrect rule 1 UTF-16 path.");

    var emptyBytes = DriverRulesCodec.Encode(43, []);
    Check(emptyBytes.Length == DriverRulesCodec.HeaderSize &&
        BinaryPrimitives.ReadUInt16LittleEndian(emptyBytes.AsSpan(16)) == 0, "Empty ruleset should encode header only.");

    foreach (var bad in new Func<byte[]>[]
    {
        () => DriverRulesCodec.Encode(0, [rule1]),
        () => DriverRulesCodec.Encode(44, [rule1, rule2 with { Priority = 10 }]),
        () => DriverRulesCodec.Encode(44, [rule1, rule2 with { Priority = 5 }]),
        () => DriverRulesCodec.Encode(44, [rule1 with { NtPath = @"C:\Apps\one.exe" }]),
        () => DriverRulesCodec.Encode(44, [rule1 with { NtPath = "\\Device\\a\0b.exe" }]),
        () => DriverRulesCodec.Encode(44, [rule1 with { NtPath = @"\Device\" + new string('a', DriverRulesCodec.MaxPathChars) }]),
        () => DriverRulesCodec.Encode(44, [rule2 with { RelayPort = 1234 }])
    })
    {
        try { bad(); throw new Exception("Invalid ruleset was accepted."); }
        catch (ArgumentException) { }
    }
    return Task.CompletedTask;
}

static Task DriverStatusAsync()
{
    var raw = new byte[DriverStatusCodec.ReplySize];
    BinaryPrimitives.WriteUInt32LittleEndian(raw, DriverConfigCodec.Magic);
    BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(4), DriverStatusCodec.Version);
    BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(6), DriverStatusCodec.ReplySize);
    BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(8), 99);
    BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(16), 3);
    BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(20), 4);
    BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(24), 11);
    BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(32), 5);
    BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(40), 1);
    BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(48), 7);
    BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(56), 2);
    BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(64), 3);
    BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(72), 1);

    var decoded = DriverStatusCodec.Decode(raw);
    Check(decoded.Generation == 99 && decoded.LiveRoutes == 3 && decoded.Rules == 4 &&
        decoded.TrackedFlows == 11 && decoded.AbortedFlows == 5 &&
        decoded.UntrackedFlows == 1 && decoded.KernelMatches == 7 &&
        decoded.WatchdogTimeouts == 2 && decoded.RelayRevocations == 3 && decoded.RelayHealthy,
        "Decoded driver status fields did not match.");

    var bad = raw.ToArray();
    BinaryPrimitives.WriteUInt16LittleEndian(bad.AsSpan(4), 99);
    try { DriverStatusCodec.Decode(bad); throw new Exception("Invalid status version was accepted."); }
    catch (InvalidDataException) { }
    return Task.CompletedTask;
}

static Task DriverRelayAsync()
{
    var reg = DriverRelayCodec.EncodeRegister(4242, 133000000000000000, 25080, 3000, 77);
    Check(reg.Length == DriverRelayCodec.RegisterSize, "Incorrect relay register size.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(reg) == DriverConfigCodec.Magic, "Incorrect register magic.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(reg.AsSpan(4)) == DriverRelayCodec.Version, "Incorrect register version.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(reg.AsSpan(6)) == DriverRelayCodec.RegisterSize, "Incorrect register header size.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(reg.AsSpan(8)) == 4242, "Incorrect relay PID.");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(reg.AsSpan(12)) == 25080, "Incorrect relay port.");
    Check(BinaryPrimitives.ReadInt64LittleEndian(reg.AsSpan(16)) == 133000000000000000, "Incorrect relay creation time.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(reg.AsSpan(24)) == 3000, "Incorrect watchdog timeout.");
    Check(BinaryPrimitives.ReadUInt64LittleEndian(reg.AsSpan(32)) == 77, "Incorrect register generation.");

    var hb = DriverRelayCodec.EncodeHeartbeat(4242, 133000000000000000);
    Check(hb.Length == DriverRelayCodec.HeartbeatSize, "Incorrect heartbeat size.");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(hb.AsSpan(8)) == 4242, "Incorrect heartbeat PID.");
    Check(BinaryPrimitives.ReadInt64LittleEndian(hb.AsSpan(16)) == 133000000000000000, "Incorrect heartbeat creation time.");

    try { DriverRelayCodec.EncodeRegister(4242, 133000000000000000, 25080, 500, 77); throw new Exception("Too small watchdog was accepted."); }
    catch (ArgumentOutOfRangeException) { }
    try { DriverRelayCodec.EncodeHeartbeat(0, 133000000000000000); throw new Exception("Zero PID heartbeat was accepted."); }
    catch (ArgumentException) { }
    return Task.CompletedTask;
}

static Task WfpStructLayoutAsync()
{
    if (IntPtr.Size == 8)
    {
        Check(Marshal.SizeOf<WfpGuardManager.FwpmProvider0>() == 64, "FwpmProvider0 size mismatch.");
        Check(Marshal.SizeOf<WfpGuardManager.FwpmSublayer0>() == 72, "FwpmSublayer0 size mismatch.");
        Check(Marshal.SizeOf<WfpGuardManager.FwpmFilterCondition0>() == 40, "FwpmFilterCondition0 size mismatch.");
        Check(Marshal.SizeOf<WfpGuardManager.FwpmFilter0>() == 200, "FwpmFilter0 size mismatch.");
        Check(Marshal.OffsetOf<WfpGuardManager.FwpmFilter0>("context").ToInt32() == 152, "FwpmFilter0 context offset mismatch.");
        Check(Marshal.OffsetOf<WfpGuardManager.FwpmFilter0>("filterId").ToInt32() == 176, "FwpmFilter0 filterId offset mismatch.");
        Check(Marshal.SizeOf<WfpGuardManager.FwpmFilterEnumTemplate0>() == 72, "FwpmFilterEnumTemplate0 size mismatch.");
    }
    return Task.CompletedTask;
}

static Task NtPathResolverAsync()
{
    const string nt = @"\Device\HarddiskVolume3\Windows\System32\cmd.exe";
    Check(NtPathResolver.ToNtDevicePath(nt) == nt, "NT device path passthrough failed.");
    try { NtPathResolver.ToNtDevicePath(" "); throw new Exception("Blank path was accepted."); }
    catch (ArgumentException) { }
    return Task.CompletedTask;
}

static async Task IpcFramingAsync()
{
    await using var ms = new MemoryStream();
    var req = new IpcRequest(IpcTransport.ProtocolVersion, "TestProxy",
        ProxyId: Guid.NewGuid(), TestTargetHost: "198.51.100.10", TestTargetPort: 443);
    await IpcTransport.WriteFrameAsync(ms, req);
    ms.Position = 0;
    var decoded = await IpcTransport.ReadFrameAsync<IpcRequest>(ms);
    Check(decoded is not null && decoded.Command == "TestProxy" &&
        decoded.TestTargetHost == "198.51.100.10" && decoded.TestTargetPort == 443,
        "IPC frame round-trip failed.");

    await using var badLen = new MemoryStream(BitConverter.GetBytes(IpcTransport.MaxFrameBytes + 1));
    try { await IpcTransport.ReadFrameAsync<IpcRequest>(badLen); throw new Exception("Oversized IPC frame was accepted."); }
    catch (InvalidDataException) { }

    await using var truncated = new MemoryStream([1, 2]);
    try { await IpcTransport.ReadFrameAsync<IpcRequest>(truncated); throw new Exception("Truncated IPC frame was accepted."); }
    catch (EndOfStreamException) { }
}

static async Task PolicyStoreAbortAndDeleteAsync()
{
    var dir = Path.Combine(Path.GetTempPath(), "AppRouteTests_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var store = new PolicyStore(Path.Combine(dir, "approute.db"));
        await store.InitializeAsync();
        var proxyId = Guid.NewGuid();
        var ruleId = Guid.NewGuid();
        var proxy = new ProxyDefinition(proxyId, "local", ProxyProtocol.Socks5, "127.0.0.1", 1080, true);
        var p1 = new PolicyDefinition(10,
            [new RuleDefinition(ruleId, 1, @"C:\Tools\app.exe", false, RouteAction.Proxy, proxyId)],
            [proxy]);
        await store.SavePendingAsync(p1);
        await store.AbortPendingAsync(10);
        Check(await store.LoadPendingAsync() is null, "Aborted pending generation remained pending.");
        Check(await store.GetMaxGenerationAsync() == 10, "Max generation mismatch.");

        var p2 = p1 with { Generation = 11 };
        await store.SavePendingAsync(p2);
        await store.MarkAppliedAsync(11);
        var applied = await store.LoadAppliedAsync();
        Check(applied?.Generation == 11, "Applied generation mismatch.");

        await store.SaveCredentialsAsync(proxyId, new ProxyCredentials("u", "p"));
        Check(await store.DeleteCredentialsAsync(proxyId), "DeleteCredentialsAsync returned false.");
        Check(await store.LoadCredentialsAsync(proxyId) is null, "Deleted credentials still existed.");
    }
    finally
    {
        Directory.Delete(dir, true);
    }
}

static Task RelayHotSwapAndDisconnectAsync()
{
    var empty = PolicyCompiler.Compile(new PolicyDefinition(1, [], []));
    var relay = new WfpRelayServer(empty, new Dictionary<Guid, ProxyCredentials>(), port: 25089);
    var proxyId = Guid.NewGuid();
    var next = PolicyCompiler.Compile(new PolicyDefinition(2,
        [new RuleDefinition(Guid.NewGuid(), 1, @"C:\Tools\app.exe", false, RouteAction.Proxy, proxyId)],
        [new ProxyDefinition(proxyId, "p", ProxyProtocol.Socks5, "127.0.0.1", 1080, false)]));
    relay.UpdatePolicy(next, new Dictionary<Guid, ProxyCredentials>(), 99);
    Check(relay.GetActiveConnections().Length == 0, "Expected zero active connections.");
    Check(!relay.TryDisconnect(12345), "Unknown connection disconnect should return false.");
    return Task.CompletedTask;
}

static Task DnsCodecAsync()
{
    var query = DnsMessageCodec.BuildQuery(0x4242, "Api.Example.COM", DnsMessageCodec.TypeA, 1232);
    Check(DnsMessageCodec.TryParseQuery(query, out var info), "Failed to parse valid DNS query.");
    Check(info.TransactionId == 0x4242 && info.QName == "api.example.com" &&
        info.QType == DnsMessageCodec.TypeA && info.ClientUdpPayloadSize == 1232,
        "Parsed DNS query fields mismatch.");

    var resp = DnsMessageCodec.BuildSimpleResponse(query, DnsMessageCodec.TypeA, [203, 0, 113, 5], 120);
    Check(DnsMessageCodec.ExtractMinTtlSeconds(resp) == 120, "TTL extraction mismatch.");
    var rewritten = DnsMessageCodec.RewriteTransactionId(resp, 0x9999);
    Check(BinaryPrimitives.ReadUInt16BigEndian(rewritten) == 0x9999, "TXID rewrite failed.");

    var trunc = DnsMessageCodec.BuildTruncatedResponse(query, resp);
    Check(DnsMessageCodec.TryFormatAnswerSummary(trunc, out var rcode, out var tc, out _) &&
        rcode == 0 && tc, "Truncated response did not set TC=1.");

    // Compression pointer loop at offset 12 -> 0xC00C.
    var loopQuery = new byte[16];
    BinaryPrimitives.WriteUInt16BigEndian(loopQuery.AsSpan(4), 1);
    loopQuery[12] = 0xC0;
    loopQuery[13] = 0x0C;
    Check(!DnsMessageCodec.TryParseQuery(loopQuery, out _), "Pointer loop query was accepted.");
    return Task.CompletedTask;
}

static async Task DohOverProxyAsync()
{
    using var rsa = RSA.Create(2048);
    var certReq = new CertificateRequest("CN=doh.test.local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var san = new SubjectAlternativeNameBuilder();
    san.AddDnsName("doh.test.local");
    certReq.CertificateExtensions.Add(san.Build());
    using var ephemeral = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
    var pfxPass = Guid.NewGuid().ToString("N");
    using var cert = X509CertificateLoader.LoadPkcs12(
        ephemeral.Export(X509ContentType.Pfx, pfxPass), pfxPass,
        X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);

    await WithProxyAsync(async (stream, ct) =>
    {
        var greeting = new byte[3];
        await stream.ReadExactlyAsync(greeting, ct);
        await stream.WriteAsync(new byte[] { 5, 0 }, ct);
        var req = new byte[10];
        await stream.ReadExactlyAsync(req, ct);
        Check(req[3] == 1 && new IPAddress(req.AsSpan(4, 4)).ToString() == "127.0.0.1", "Expected literal bootstrap IP over SOCKS5.");
        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, ct);

        using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
        try { await tls.AuthenticateAsServerAsync(cert, false, SslProtocols.None, false); }
        catch (Exception ex) when (ex is AuthenticationException or IOException) { }
    }, async (port, ct) =>
    {
        var proxy = new ProxyDefinition(Guid.NewGuid(), "socks", ProxyProtocol.Socks5, "127.0.0.1", port, false);
        var endpoint = new DohEndpointDefinition("doh.test.local", 443, "/dns-query", "127.0.0.1");
        var query = DnsMessageCodec.BuildQuery(0x1111, "host.example", DnsMessageCodec.TypeA);

        var rejected = false;
        try { await new DohClient().QueryAsync(proxy, null, endpoint, query, ct); }
        catch (AuthenticationException) { rejected = true; }
        Check(rejected, "Untrusted DoH certificate was not rejected.");
    });

    await WithProxyAsync(async (stream, ct) =>
    {
        var greeting = new byte[3];
        await stream.ReadExactlyAsync(greeting, ct);
        await stream.WriteAsync(new byte[] { 5, 0 }, ct);
        var req = new byte[10];
        await stream.ReadExactlyAsync(req, ct);
        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, ct);

        using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
        await tls.AuthenticateAsServerAsync(cert, false, SslProtocols.None, false);
        var hdr = await ReadHeaderAsync(tls, ct);
        Check(hdr.StartsWith("POST /dns-query HTTP/1.1\r\n", StringComparison.Ordinal), "Missing DoH POST header.");
        var lenLine = hdr.Split("\r\n").First(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        var q = new byte[int.Parse(lenLine.Split(':', 2)[1].Trim())];
        await tls.ReadExactlyAsync(q, ct);
        var ans = DnsMessageCodec.BuildSimpleResponse(q, DnsMessageCodec.TypeA, [203, 0, 113, 9], 60);
        var httpResp = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/dns-message\r\nContent-Length: {ans.Length}\r\nConnection: close\r\n\r\n");
        await tls.WriteAsync(httpResp, ct);
        await tls.WriteAsync(ans, ct);
        await tls.FlushAsync(ct);
    }, async (port, ct) =>
    {
        var proxy = new ProxyDefinition(Guid.NewGuid(), "socks", ProxyProtocol.Socks5, "127.0.0.1", port, false);
        var endpoint = new DohEndpointDefinition("doh.test.local", 443, "/dns-query", "127.0.0.1");
        var query = DnsMessageCodec.BuildQuery(0x1111, "host.example", DnsMessageCodec.TypeA);
        var client = new DohClient(certificateValidationCallback: (_, c, _, _) =>
            c is X509Certificate2 c2 && c2.Thumbprint == cert.Thumbprint);
        var resp = await client.QueryAsync(proxy, null, endpoint, query, ct);
        Check(DnsMessageCodec.TryFormatAnswerSummary(resp, out var rcode, out _, out var summary) &&
            rcode == 0 && summary == "203.0.113.9", "DoH over SOCKS5 answer mismatch.");
    });
}

static async Task LocalDnsServerAsync()
{
    using var rsa = RSA.Create(2048);
    var certReq = new CertificateRequest("CN=doh.local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var ephemeral = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
    var pfxPass = Guid.NewGuid().ToString("N");
    using var cert = X509CertificateLoader.LoadPkcs12(
        ephemeral.Export(X509ContentType.Pfx, pfxPass), pfxPass,
        X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);

    // Split DNS UDP listener.
    using var splitUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var splitPort = (ushort)((IPEndPoint)splitUdp.Client.LocalEndPoint!).Port;
    var splitTask = Task.Run(async () =>
    {
        var req = await splitUdp.ReceiveAsync();
        if (DnsMessageCodec.TryParseQuery(req.Buffer, out var q) && q.QName == "db.corp.local")
        {
            var r = DnsMessageCodec.BuildSimpleResponse(req.Buffer, DnsMessageCodec.TypeA, [10, 88, 0, 4], 60);
            await splitUdp.SendAsync(r, req.RemoteEndPoint);
        }
    });

    // Mock SOCKS5 forwarding straight to DoH TLS server inside the same listener.
    var socksListener = new TcpListener(IPAddress.Loopback, 0);
    socksListener.Start();
    var socksPort = (ushort)((IPEndPoint)socksListener.LocalEndpoint).Port;
    var dohCalls = 0;
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var socksTask = Task.Run(async () =>
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await socksListener.AcceptTcpClientAsync(cts.Token); }
            catch (OperationCanceledException) { break; }
            using (c)
            await using (var s = c.GetStream())
            {
                var g = new byte[3];
                await s.ReadExactlyAsync(g, cts.Token);
                await s.WriteAsync(new byte[] { 5, 0 }, cts.Token);
                var req = new byte[10];
                await s.ReadExactlyAsync(req, cts.Token);
                await s.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, cts.Token);
                using var tls = new SslStream(s, leaveInnerStreamOpen: true);
                await tls.AuthenticateAsServerAsync(cert, false, SslProtocols.None, false);
                var hdr = await ReadHeaderAsync(tls, cts.Token);
                var lenLine = hdr.Split("\r\n").First(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                var qLen = int.Parse(lenLine.Split(':', 2)[1].Trim());
                var q = new byte[qLen];
                await tls.ReadExactlyAsync(q, cts.Token);
                Interlocked.Increment(ref dohCalls);
                _ = DnsMessageCodec.TryParseQuery(q, out var info);
                var ans = info.QName == "large.example"
                    ? DnsMessageCodec.BuildSimpleResponse(q, DnsMessageCodec.TypeTxt, DnsMessageCodec.BuildTxtRdata(new string('Z', 650)), 60)
                    : DnsMessageCodec.BuildSimpleResponse(q, DnsMessageCodec.TypeA, [198, 51, 100, 77], 60);
                var httpResp = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/dns-message\r\nContent-Length: {ans.Length}\r\nConnection: close\r\n\r\n");
                await tls.WriteAsync(httpResp, cts.Token);
                await tls.WriteAsync(ans, cts.Token);
                await tls.FlushAsync(cts.Token);
            }
        }
    });

    var proxyId = Guid.NewGuid();
    var proxy = new ProxyDefinition(proxyId, "socks", ProxyProtocol.Socks5, "127.0.0.1", socksPort, false);
    var dnsConfig = new DnsConfiguration(
        DnsMode.GlobalSecureDns,
        proxyId,
        new DohEndpointDefinition("doh.local", 443, "/dns-query", "127.0.0.1"),
        [new SplitDnsRule("corp.local", "127.0.0.1", splitPort)],
        ListenPort: 0);
    var dohClient = new DohClient(certificateValidationCallback: (_, c, _, _) =>
        c is X509Certificate2 c2 && c2.Thumbprint == cert.Thumbprint);

    await using var server = new LocalDnsServer(dnsConfig, proxy, null, dohClient);
    server.Start();
    try
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        var serverEp = new IPEndPoint(IPAddress.Loopback, server.ListenPort);

        // 1. DoH query + cache hit.
        var q1 = DnsMessageCodec.BuildQuery(1, "web.example", DnsMessageCodec.TypeA);
        await udp.SendAsync(q1, serverEp, cts.Token);
        var r1 = (await udp.ReceiveAsync(cts.Token)).Buffer;
        Check(DnsMessageCodec.TryFormatAnswerSummary(r1, out var rc1, out _, out var sum1) &&
            rc1 == 0 && sum1 == "198.51.100.77", "DoH query 1 failed.");
        var q1b = DnsMessageCodec.BuildQuery(2, "web.example", DnsMessageCodec.TypeA);
        await udp.SendAsync(q1b, serverEp, cts.Token);
        var r1b = (await udp.ReceiveAsync(cts.Token)).Buffer;
        Check(BinaryPrimitives.ReadUInt16BigEndian(r1b) == 2 && dohCalls == 1, "Cache hit did not prevent second DoH call.");

        // 2. Large TXT triggers TC=1 on UDP, full answer over TCP.
        var qLarge = DnsMessageCodec.BuildQuery(3, "large.example", DnsMessageCodec.TypeTxt);
        await udp.SendAsync(qLarge, serverEp, cts.Token);
        var rLargeUdp = (await udp.ReceiveAsync(cts.Token)).Buffer;
        Check(DnsMessageCodec.TryFormatAnswerSummary(rLargeUdp, out _, out var tcLarge, out _) && tcLarge,
            "Oversized UDP DNS reply was not truncated.");
        using var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(IPAddress.Loopback, server.ListenPort, cts.Token);
        await using var tcpStream = tcp.GetStream();
        var lenBuf = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(lenBuf, checked((ushort)qLarge.Length));
        await tcpStream.WriteAsync(lenBuf, cts.Token);
        await tcpStream.WriteAsync(qLarge, cts.Token);
        await tcpStream.ReadExactlyAsync(lenBuf, cts.Token);
        var fullBuf = new byte[BinaryPrimitives.ReadUInt16BigEndian(lenBuf)];
        await tcpStream.ReadExactlyAsync(fullBuf, cts.Token);
        Check(DnsMessageCodec.TryFormatAnswerSummary(fullBuf, out _, out var tcTcp, out var txt) &&
            !tcTcp && txt.Length == 650, "TCP fallback DNS reply mismatch.");

        // 3. Split DNS resolves corp.local directly and does not fall back to DoH on failure.
        var qSplit = DnsMessageCodec.BuildQuery(4, "db.corp.local", DnsMessageCodec.TypeA);
        await udp.SendAsync(qSplit, serverEp, cts.Token);
        var rSplit = (await udp.ReceiveAsync(cts.Token)).Buffer;
        await splitTask;
        Check(DnsMessageCodec.TryFormatAnswerSummary(rSplit, out var rcS, out _, out var sumS) &&
            rcS == 0 && sumS == "10.88.0.4", "Split DNS answer mismatch.");
        splitUdp.Dispose(); // Shut down split resolver.

        var dohBeforeFail = dohCalls;
        var qSplitFail = DnsMessageCodec.BuildQuery(5, "other.corp.local", DnsMessageCodec.TypeA);
        await udp.SendAsync(qSplitFail, serverEp, cts.Token);
        var rSplitFail = (await udp.ReceiveAsync(cts.Token)).Buffer;
        Check(DnsMessageCodec.TryFormatAnswerSummary(rSplitFail, out var rcFail, out _, out _) &&
            rcFail == DnsMessageCodec.RcodeServFail && dohCalls == dohBeforeFail,
            "Failed split DNS fell back to DoH or did not return SERVFAIL.");
    }
    finally
    {
        cts.Cancel();
        socksListener.Stop();
        try { await socksTask; } catch { }
    }
}

static Task AdapterDnsCompareAndRestoreAsync()
{
    var fake = new FakeAdapterDnsBackend(
        new AdapterDnsState("{AAA}", "Ethernet", 10, true, true, [], true, true, []),
        new AdapterDnsState("{BBB}", "CorpVPN", 11, true, false, ["10.0.0.2"], false, true, []));
    var manager = new AdapterDnsManager(fake);
    var snapshots = manager.ApplyLoopbackDns();
    Check(snapshots.Length == 2, "Expected snapshots for both adapters.");
    Check(fake.GetAdapterState("{AAA}")!.Ipv4Servers.SequenceEqual(["127.0.0.1"]), "Loopback IPv4 DNS not applied.");

    // Simulate admin changing Ethernet IPv4 DNS to 9.9.9.9 after AppRoute (Scenario A12).
    fake.SetCustom("{AAA}", false, ["9.9.9.9"], false, ["::1"]);
    var report = manager.CompareAndRestore(snapshots);
    Check(report.Conflicts.Count == 1 && report.Conflicts[0].InterfaceName == "Ethernet" &&
        report.Conflicts[0].Family == "IPv4", "Expected IPv4 conflict report for Ethernet.");
    Check(fake.GetAdapterState("{AAA}")!.Ipv4Servers.SequenceEqual(["9.9.9.9"]),
        "Admin DNS change on Ethernet was clobbered!");
    Check(fake.GetAdapterState("{AAA}")!.Ipv6IsDhcp, "Unmodified IPv6 family was not restored.");
    Check(fake.GetAdapterState("{BBB}")!.Ipv4Servers.SequenceEqual(["10.0.0.2"]), "Static CorpVPN DNS was not restored.");
    return Task.CompletedTask;
}

static async Task PolicyStoreV2DnsAsync()
{
    var dir = Path.Combine(Path.GetTempPath(), "AppRouteDnsDb_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var store = new PolicyStore(Path.Combine(dir, "approute.db"));
        await store.InitializeAsync();
        var cfg = new DnsConfiguration(
            DnsMode.GlobalSecureDns,
            Guid.NewGuid(),
            new DohEndpointDefinition("dns.example", 443, "/dns-query", "127.0.0.1"),
            [new SplitDnsRule("corp.local", "10.0.0.53", 53)]);
        await store.SaveDnsConfigAsync(cfg);
        var loaded = await store.LoadDnsConfigAsync();
        Check(loaded is not null && loaded.Mode == DnsMode.GlobalSecureDns &&
            loaded.DohEndpoint?.Host == "dns.example" && loaded.SplitDnsRules?.Count == 1,
            "DNS config persistence failed.");

        var snap = new AdapterDnsSnapshot("{ID1}", "Ethernet", true, [], ["127.0.0.1"], false, ["2001:4860:4860::8888"], ["::1"]);
        await store.SaveDnsSnapshotsAsync([snap]);
        var loadedSnaps = await store.LoadDnsSnapshotsAsync();
        Check(loadedSnaps.Length == 1 && loadedSnaps[0].InterfaceGuid == "{ID1}", "DNS snapshot persistence failed.");
        await store.ClearDnsSnapshotsAsync();
        Check((await store.LoadDnsSnapshotsAsync()).Length == 0, "DNS snapshot clear failed.");
    }
    finally
    {
        Directory.Delete(dir, true);
    }
}

static async Task PolicyStoreV3SettingsAsync()
{
    var dir = Path.Combine(Path.GetTempPath(), "AppRouteTests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var dbPath = Path.Combine(dir, "approute.db");
        var store = new PolicyStore(dbPath);
        await store.InitializeAsync();
        await store.SetSettingAsync("global_boot_guard", "true");
        Check(await store.GetSettingAsync("global_boot_guard") == "true", "Setting was not persisted.");
        await store.SetSettingAsync("global_boot_guard", "false");
        var reopened = new PolicyStore(dbPath);
        await reopened.InitializeAsync();
        Check(await reopened.GetSettingAsync("global_boot_guard") == "false", "Updated setting did not survive reopen.");
        Check(await reopened.GetSettingAsync("missing_key") is null, "Missing setting returned non-null.");
    }
    finally
    {
        Directory.Delete(dir, true);
    }
}

static Task ProtectionBadgeStatesAsync()
{
    var applying = ProtectionBadgeHelper.Evaluate(
        new ServiceStatusDto(ServiceProtectionState.Applying, AppRoute.Contracts.ProtectionLevel.Inactive, AppRoute.Contracts.ProtectionLevel.Inactive, AppRoute.Contracts.ProtectionLevel.Inactive,
            "SystemDns", 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, false, 0, "S-1", false, null),
        true);
    Check(applying.Kind == ProtectionBadgeKind.Applying && !applying.Title.Contains("Protected", StringComparison.OrdinalIgnoreCase),
        "Applying state must not look like Protected.");

    var failClosed = ProtectionBadgeHelper.Evaluate(
        new ServiceStatusDto(ServiceProtectionState.FailClosed, AppRoute.Contracts.ProtectionLevel.FailClosed, AppRoute.Contracts.ProtectionLevel.Inactive, AppRoute.Contracts.ProtectionLevel.Inactive,
            "SystemDns", 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, false, 0, "S-1", false, "broken"),
        true);
    Check(failClosed.Kind == ProtectionBadgeKind.FailClosed && !failClosed.Title.Contains("Protected", StringComparison.OrdinalIgnoreCase),
        "FailClosed must not look like Protected.");

    var sysDns = ProtectionBadgeHelper.Evaluate(
        new ServiceStatusDto(ServiceProtectionState.Ready, AppRoute.Contracts.ProtectionLevel.Active, AppRoute.Contracts.ProtectionLevel.Inactive, AppRoute.Contracts.ProtectionLevel.Inactive,
            "SystemDns", 2, 2, 1, 1, 2, 0, 0, 0, 0, 0, true, 0, "S-1", false, null),
        true);
    Check(sysDns.Kind == ProtectionBadgeKind.ProtectedWithDnsNotice &&
          sysDns.Detail.Contains("System DNS", StringComparison.OrdinalIgnoreCase),
        "SystemDns must explicitly distinguish transport from global DNS protection.");
    return Task.CompletedTask;
}

static async Task RulePreviewAndDiagnosticsRedactionAsync()
{
    var proxyId = Guid.NewGuid();
    var policy = new PolicyDefinition(10,
        [
            new RuleDefinition(Guid.NewGuid(), 10, @"C:\Tools\app.exe", false, RouteAction.Block),
            new RuleDefinition(Guid.NewGuid(), 20, @"C:\Tools\app.exe", true, RouteAction.Proxy, proxyId)
        ],
        [new ProxyDefinition(proxyId, "LabSocks", ProxyProtocol.Socks5, "127.0.0.1", 1080, true)]);
    var match = RulePreviewHelper.Explain(policy, @"C:\Tools\app.exe", "93.184.216.34", "443");
    Check(match.IsValid && match.MatchedRule?.Action == RouteAction.Block && match.MatchedRule.Priority == 10,
        "Rule preview picked wrong priority.");

    var dir = Path.Combine(Path.GetTempPath(), "AppRouteTests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var zipPath = Path.Combine(dir, "diag.zip");
        await DiagnosticsPackager.CreateArchiveAsync(
            zipPath,
            null,
            null,
            policy,
            [],
            "password=top-secret-pw",
            ["{\"password\":\"top-secret-pw\"}"]);
        using var archive = System.IO.Compression.ZipFile.OpenRead(zipPath);
        Check(archive.Entries.Count >= 5, "Diagnostics archive missing entries.");
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var content = await reader.ReadToEndAsync();
            Check(!content.Contains("top-secret-pw", StringComparison.Ordinal),
                $"Secret leaked in diagnostics entry {entry.Name}.");
        }
    }
    finally
    {
        Directory.Delete(dir, true);
    }
}

static async Task StorageAsync()
{
    var root = Path.Combine(Path.GetTempPath(), "AppRouteTests", Guid.NewGuid().ToString("N"));
    var path = Path.Combine(root, "policy.db");
    var store = new PolicyStore(path);
    await store.InitializeAsync();
    await store.SavePendingAsync(new PolicyDefinition(1, [], []));
    Check((await store.LoadPendingAsync())?.Generation == 1, "Pending policy was not stored.");
    try
    {
        await store.SavePendingAsync(new PolicyDefinition(2, [], []));
        throw new Exception("A second pending generation was accepted.");
    }
    catch (PolicyValidationException ex) when (ex.Code == "PendingGenerationExists") { }
    await store.MarkAppliedAsync(1);
    await store.SavePendingAsync(new PolicyDefinition(2, [], []));
    var proxyId = Guid.NewGuid();
    await store.SaveCredentialsAsync(proxyId, new ProxyCredentials("operator", "super-secret"));

    var reopened = new PolicyStore(path);
    await reopened.InitializeAsync();
    Check((await reopened.LoadAppliedAsync())?.Generation == 1 &&
          (await reopened.LoadPendingAsync())?.Generation == 2, "Policy states did not survive reopen.");
    var credential = await reopened.LoadCredentialsAsync(proxyId);
    Check(credential?.UserName == "operator" && credential.Password == "super-secret",
        "DPAPI credential did not survive reopen.");
    Check(credential!.ToString() == "ProxyCredentials([redacted])", "Credential logging is not redacted.");
    Check(!JsonSerializer.Serialize(credential).Contains("super-secret", StringComparison.Ordinal),
        "Credential JSON exposed the password.");
    foreach (var file in Directory.GetFiles(root))
        Check(!Encoding.ASCII.GetString(await File.ReadAllBytesAsync(file)).Contains("super-secret", StringComparison.Ordinal),
            "Plaintext credential reached SQLite storage.");
    await reopened.MarkAppliedAsync(2);
    Check((await reopened.LoadAppliedAsync())?.Generation == 2 && await reopened.LoadPendingAsync() is null,
        "Applied policy transition failed.");
    try
    {
        await reopened.SavePendingAsync(new PolicyDefinition(2, [], []));
        throw new Exception("Stale generation was accepted.");
    }
    catch (PolicyValidationException ex) when (ex.Code == "StaleGeneration") { }
}

static async Task BootstrapAddressAsync()
{
    var proxy = new ProxyDefinition(Guid.NewGuid(), "remote", ProxyProtocol.Socks5, "proxy.example", 1080, false);
    try
    {
        PolicyCompiler.Compile(new PolicyDefinition(1, [], [proxy]));
        throw new Exception("Proxy hostname without bootstrap address was accepted.");
    }
    catch (PolicyValidationException ex) when (ex.Code == "MissingBootstrapAddress") { }
    await ExpectErrorAsync(ProxyError.InvalidConfiguration, () => new ProxyConnector().ConnectAsync(
        proxy, null, new DestinationEndpoint("example.com", 443), null, CancellationToken.None));
}

static Task RedirectContextAsync()
{
    var bytes = new byte[RedirectContextCodec.Size];
    BinaryPrimitives.WriteUInt32LittleEndian(bytes, RedirectContextCodec.Magic);
    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), RedirectContextCodec.Version);
    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6), RedirectContextCodec.Size);
    BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), 42);
    BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16), 100);
    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), 1234);
    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28), 2);
    BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(30), 443);
    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(32), 123456789);
    var ruleId = Guid.NewGuid();
    var proxyId = Guid.NewGuid();
    ruleId.TryWriteBytes(bytes.AsSpan(40, 16));
    proxyId.TryWriteBytes(bytes.AsSpan(56, 16));
    IPAddress.Parse("93.184.216.34").GetAddressBytes().CopyTo(bytes, 72);
    Check(RedirectContextCodec.TryRead(bytes, out var context, out _) && context is not null &&
          context.OriginalPort == 443 && context.ProxyId == proxyId && context.Generation == 42,
        "Valid redirect context was not decoded.");
    bytes[92] = 1;
    Check(!RedirectContextCodec.TryRead(bytes, out _, out var error) && error == "InvalidField",
        "Nonzero reserved field was accepted.");
    bytes[92] = 0;
    bytes[76] = 1;
    Check(!RedirectContextCodec.TryRead(bytes, out _, out error) && error == "InvalidAddress",
        "IPv4 address with nonzero tail was accepted.");
    return Task.CompletedTask;
}

static async Task OrdinarySocketAsync()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    try
    {
        using var peer = new TcpClient();
        var connect = peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var accepted = await listener.AcceptSocketAsync();
        await connect;
        try
        {
            _ = WfpRedirectReader.Read(accepted);
            throw new Exception("Ordinary socket was accepted as redirected traffic.");
        }
        catch (RedirectReadException) { }
    }
    finally { listener.Stop(); }
}

static async Task ListenerRejectsDirectAsync()
{
    var policy = PolicyCompiler.Compile(new PolicyDefinition(1, [], []));
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var relay = new WfpRelayServer(policy, new Dictionary<Guid, ProxyCredentials>(), 25080);
    var running = relay.RunAsync(timeout.Token);
    try
    {
        await Task.Delay(100, timeout.Token);
        using var direct = new TcpClient();
        await direct.ConnectAsync(IPAddress.Loopback, 25080, timeout.Token);
        var buffer = new byte[1];
        var count = await direct.GetStream().ReadAsync(buffer, timeout.Token);
        Check(count == 0, "Direct client remained connected to the relay.");
    }
    finally
    {
        timeout.Cancel();
        await running;
    }
}

static async Task Socks5Async()
{
    await WithProxyAsync(async (stream, ct) =>
    {
        var greeting = new byte[3];
        await stream.ReadExactlyAsync(greeting, ct);
        Check(greeting.SequenceEqual(new byte[] { 5, 1, 0 }), "Wrong SOCKS5 method offer.");
        await stream.WriteAsync(new byte[] { 5 }, ct);
        await stream.WriteAsync(new byte[] { 0 }, ct);
        var request = new byte[10];
        await stream.ReadExactlyAsync(request, ct);
        Check(request[0] == 5 && request[1] == 1 && request[3] == 1, "Wrong SOCKS5 CONNECT request.");
        Check(request.AsSpan(4, 4).SequenceEqual(IPAddress.Parse("93.184.216.34").GetAddressBytes()), "Wrong target IP.");
        Check(request[8] == 1 && request[9] == 187, "Wrong target port.");
        foreach (var b in new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 80 })
            await stream.WriteAsync(new byte[] { b }, ct);
        await stream.WriteAsync("ok"u8.ToArray(), ct);
    }, async (port, ct) =>
    {
        var proxy = new ProxyDefinition(Guid.NewGuid(), "test", ProxyProtocol.Socks5, "127.0.0.1", port, false);
        await using var session = await new ProxyConnector().ConnectAsync(proxy, null,
            new DestinationEndpoint("93.184.216.34", 443), null, ct);
        var payload = new byte[2];
        await session.Stream.ReadExactlyAsync(payload, ct);
        Check(payload.SequenceEqual("ok"u8.ToArray()), "Payload was consumed by handshake.");
    });
}

static async Task Socks5AuthAsync()
{
    await WithProxyAsync(async (stream, ct) =>
    {
        var greeting = new byte[3];
        await stream.ReadExactlyAsync(greeting, ct);
        Check(greeting.SequenceEqual(new byte[] { 5, 1, 2 }), "Wrong authentication method offer.");
        await stream.WriteAsync(new byte[] { 5, 2 }, ct);
        var authHeader = new byte[2];
        await stream.ReadExactlyAsync(authHeader, ct);
        Check(authHeader[0] == 1 && authHeader[1] == 2, "UTF-8 username byte length is wrong.");
        var user = new byte[authHeader[1]];
        await stream.ReadExactlyAsync(user, ct);
        Check(Encoding.UTF8.GetString(user) == "ü", "Wrong SOCKS5 username.");
        var passwordLength = new byte[1];
        await stream.ReadExactlyAsync(passwordLength, ct);
        var password = new byte[passwordLength[0]];
        await stream.ReadExactlyAsync(password, ct);
        Check(Encoding.UTF8.GetString(password) == "secret", "Wrong SOCKS5 password.");
        await stream.WriteAsync(new byte[] { 1, 0 }, ct);
        var connectHeader = new byte[5];
        await stream.ReadExactlyAsync(connectHeader, ct);
        Check(connectHeader[0] == 5 && connectHeader[1] == 1 && connectHeader[3] == 3 &&
              connectHeader[4] == 11, "Wrong SOCKS5 domain request.");
        var target = new byte[13];
        await stream.ReadExactlyAsync(target, ct);
        Check(Encoding.ASCII.GetString(target, 0, 11) == "example.com" &&
              target[11] == 1 && target[12] == 187, "Wrong SOCKS5 target.");
        await stream.WriteAsync(new byte[] { 5, 0, 0, 3, 1, (byte)'x', 0, 80 }, ct);
        await stream.WriteAsync("ok"u8.ToArray(), ct);
    }, async (port, ct) =>
    {
        var proxy = new ProxyDefinition(Guid.NewGuid(), "test", ProxyProtocol.Socks5, "127.0.0.1", port, true);
        await using var session = await new ProxyConnector().ConnectAsync(proxy, new ProxyCredentials("ü", "secret"),
            new DestinationEndpoint("example.com", 443), null, ct);
        var payload = new byte[2];
        await session.Stream.ReadExactlyAsync(payload, ct);
        Check(payload.SequenceEqual("ok"u8.ToArray()), "SOCKS5 auth payload was consumed.");
    });
}

static async Task Socks5DowngradeAsync()
{
    await WithProxyAsync(async (stream, ct) =>
    {
        var greeting = new byte[3];
        await stream.ReadExactlyAsync(greeting, ct);
        Check(greeting.SequenceEqual(new byte[] { 5, 1, 2 }), "Password method was not required.");
        await stream.WriteAsync(new byte[] { 5, 0 }, ct);
    }, async (port, ct) =>
    {
        var proxy = new ProxyDefinition(Guid.NewGuid(), "test", ProxyProtocol.Socks5, "127.0.0.1", port, true);
        await ExpectErrorAsync(ProxyError.AuthenticationFailed, () => new ProxyConnector().ConnectAsync(
            proxy, new ProxyCredentials("user", "secret"), new DestinationEndpoint("example.com", 443), null, ct));
    });
}

static async Task HttpAsync()
{
    await WithProxyAsync(async (stream, ct) =>
    {
        var request = await ReadHeaderAsync(stream, ct);
        Check(request.StartsWith("CONNECT [2001:db8::1]:443 HTTP/1.1\r\n", StringComparison.Ordinal), "Wrong IPv6 authority.");
        Check(request.Contains("Proxy-Authorization: Basic dXNlcjpzZWNyZXQ=\r\n", StringComparison.Ordinal), "Missing Basic authorization.");
        await stream.WriteAsync("HTTP/1.1 200 Connection established\r\nX-Test: yes\r\n\r\nok"u8.ToArray(), ct);
    }, async (port, ct) =>
    {
        var proxy = new ProxyDefinition(Guid.NewGuid(), "test", ProxyProtocol.HttpConnect, "127.0.0.1", port, true);
        await using var session = await new ProxyConnector().ConnectAsync(proxy, new ProxyCredentials("user", "secret"),
            new DestinationEndpoint("2001:db8::1", 443), null, ct);
        var payload = new byte[2];
        await session.Stream.ReadExactlyAsync(payload, ct);
        Check(payload.SequenceEqual("ok"u8.ToArray()), "HTTP payload was consumed by handshake.");
    });
}

static async Task Http407Async()
{
    await WithProxyAsync(async (stream, ct) =>
    {
        _ = await ReadHeaderAsync(stream, ct);
        await stream.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\n\r\n"u8.ToArray(), ct);
    }, async (port, ct) =>
    {
        var proxy = new ProxyDefinition(Guid.NewGuid(), "test", ProxyProtocol.HttpConnect, "127.0.0.1", port, false);
        await ExpectErrorAsync(ProxyError.AuthenticationFailed, () => new ProxyConnector().ConnectAsync(
            proxy, null, new DestinationEndpoint("example.com", 443), null, ct));
    });
}

static async Task HttpHeaderLimitAsync()
{
    await WithProxyAsync(async (stream, ct) =>
    {
        _ = await ReadHeaderAsync(stream, ct);
        var oversized = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nX-Test: " +
            new string('a', ProxyConnector.MaxHttpResponseHeaderBytes));
        try { await stream.WriteAsync(oversized, ct); }
        catch (IOException) { }
    }, async (port, ct) =>
    {
        var proxy = new ProxyDefinition(Guid.NewGuid(), "test", ProxyProtocol.HttpConnect, "127.0.0.1", port, false);
        await ExpectErrorAsync(ProxyError.ProtocolError, () => new ProxyConnector().ConnectAsync(
            proxy, null, new DestinationEndpoint("example.com", 443), null, ct));
    });
}

static async Task HttpsTrustAsync()
{
    using var rsa = RSA.Create(2048);
    var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256,
        RSASignaturePadding.Pkcs1);
    var names = new SubjectAlternativeNameBuilder();
    names.AddDnsName("localhost");
    request.CertificateExtensions.Add(names.Build());
    using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),
        DateTimeOffset.UtcNow.AddDays(1));
    var pfxPassword = Guid.NewGuid().ToString("N");
    using var certificate = X509CertificateLoader.LoadPkcs12(
        ephemeral.Export(X509ContentType.Pfx, pfxPassword), pfxPassword,
        X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
    await WithProxyAsync(async (stream, _) =>
    {
        using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
        try { await tls.AuthenticateAsServerAsync(certificate, false, System.Security.Authentication.SslProtocols.None, false); }
        catch (AuthenticationException ex) { Console.Error.WriteLine($"TLS test server: {ex.Message}"); }
        catch (IOException ex) { Console.Error.WriteLine($"TLS test server: {ex.Message}"); }
    }, async (port, ct) =>
    {
        var proxy = new ProxyDefinition(Guid.NewGuid(), "untrusted", ProxyProtocol.HttpsConnect,
            "localhost", port, false, "127.0.0.1");
        await ExpectErrorAsync(ProxyError.TlsFailed, () => new ProxyConnector().ConnectAsync(
            proxy, null, new DestinationEndpoint("example.com", 443), null, ct));
    });
}

static async Task WithProxyAsync(Func<NetworkStream, CancellationToken, Task> server,
    Func<ushort, CancellationToken, Task> client)
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
    var serverTask = Task.Run(async () =>
    {
        using var accepted = await listener.AcceptTcpClientAsync(timeout.Token);
        await server(accepted.GetStream(), timeout.Token);
    }, timeout.Token);
    try { await client(port, timeout.Token); await serverTask; }
    finally { listener.Stop(); }
}

static async Task<string> ReadHeaderAsync(Stream stream, CancellationToken ct)
{
    var bytes = new List<byte>();
    var one = new byte[1];
    while (bytes.Count < 4096)
    {
        await stream.ReadExactlyAsync(one, ct);
        bytes.Add(one[0]);
        if (bytes.Count >= 4 && bytes[^4] == 13 && bytes[^3] == 10 && bytes[^2] == 13 && bytes[^1] == 10)
            return Encoding.ASCII.GetString(bytes.ToArray());
    }
    throw new Exception("Request header exceeded test limit.");
}

static async Task ExpectErrorAsync(ProxyError reason, Func<Task<ProxySession>> action)
{
    try { await using var session = await action(); throw new Exception("Proxy handshake unexpectedly succeeded."); }
    catch (ProxyConnectException ex) when (ex.Reason == reason) { }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static Task WintunNatIpv4TcpAsync()
{
    var tunV4 = IPAddress.Parse("172.19.0.1");
    var peerV4 = IPAddress.Parse("172.19.0.2");
    var tunV6 = IPAddress.Parse("fdfe:dcba:9876::1");
    var peerV6 = IPAddress.Parse("fdfe:dcba:9876::2");
    var nat = new PacketNatEngine(tunV4, peerV4, tunV6, peerV6, 40001, 40002);

    var ruleId = Guid.NewGuid();
    var proxyId = Guid.NewGuid();
    var extIp = IPAddress.Parse("93.184.216.34");
    var pkt = BuildIpv4TcpPacket(tunV4, 54321, extIp, 443, seq: 1000, ack: 0, flags: 0x02);
    var rst = new byte[64];

    var action = nat.ProcessPacket(pkt, (v6, lAddr, lPort, rAddr, rPort, proto) =>
    {
        Check(!v6 && lPort == 54321 && rPort == 443 && proto == TransportProtocol.Tcp, "Unexpected IPv4 SYN metadata.");
        return (4242u, 99999L, new PolicyDecision(RouteAction.Proxy, ruleId, proxyId, 7, "ExplicitRule"));
    }, rst, out _, out _);

    Check(action == PacketAction.InjectRewritten, "SYN should be rewritten.");
    Check(new IPAddress(pkt.AsSpan(12, 4)).Equals(peerV4), "Rewritten src must be peer IP.");
    Check(new IPAddress(pkt.AsSpan(16, 4)).Equals(tunV4), "Rewritten dst must be tunnel IP.");
    Check(BinaryPrimitives.ReadUInt16BigEndian(pkt.AsSpan(20, 2)) == 54321, "Client port must be preserved.");
    Check(BinaryPrimitives.ReadUInt16BigEndian(pkt.AsSpan(22, 2)) == 40001, "Dst port must be relay port.");
    Check(PacketNatEngine.ComputeChecksum(pkt.AsSpan(0, 20)) == 0, "Rewritten IPv4 header checksum invalid.");
    Check(PacketNatEngine.ComputeIpv4L4Checksum(pkt.AsSpan(12, 4), pkt.AsSpan(16, 4), 6, pkt.AsSpan(20, 20)) == 0,
        "Rewritten IPv4 TCP checksum invalid.");
    Check(nat.TryGetTcpFlow(false, 54321, out var flow) && flow.OriginalDestination.Equals(extIp) && flow.OriginalDestinationPort == 443,
        "NAT flow was not stored.");

    // Simulate SYN-ACK coming back from local relay (172.19.0.1:40001 -> 172.19.0.2:54321).
    var reply = BuildIpv4TcpPacket(tunV4, 40001, peerV4, 54321, seq: 5000, ack: 1001, flags: 0x12);
    var replyAction = nat.ProcessPacket(reply, (_, _, _, _, _, _) => throw new Exception("Should not re-evaluate return packet."),
        rst, out _, out _);
    Check(replyAction == PacketAction.InjectRewritten, "SYN-ACK reply should be rewritten.");
    Check(new IPAddress(reply.AsSpan(12, 4)).Equals(extIp), "Reply src must be original destination IP.");
    Check(new IPAddress(reply.AsSpan(16, 4)).Equals(tunV4), "Reply dst must be tunnel IP.");
    Check(BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(20, 2)) == 443, "Reply src port must be original dst port.");
    Check(BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(22, 2)) == 54321, "Reply dst port must be client port.");
    Check(PacketNatEngine.ComputeChecksum(reply.AsSpan(0, 20)) == 0, "Reply IPv4 checksum invalid.");
    Check(PacketNatEngine.ComputeIpv4L4Checksum(reply.AsSpan(12, 4), reply.AsSpan(16, 4), 6, reply.AsSpan(20, 20)) == 0,
        "Reply TCP checksum invalid.");
    return Task.CompletedTask;
}

static Task WintunNatIpv6TcpAsync()
{
    var tunV4 = IPAddress.Parse("172.19.0.1");
    var peerV4 = IPAddress.Parse("172.19.0.2");
    var tunV6 = IPAddress.Parse("fdfe:dcba:9876::1");
    var peerV6 = IPAddress.Parse("fdfe:dcba:9876::2");
    var nat = new PacketNatEngine(tunV4, peerV4, tunV6, peerV6, 40001, 40002);

    var extIp = IPAddress.Parse("2001:db8::443");
    var pkt = BuildIpv6TcpPacket(tunV6, 51111, extIp, 8443, seq: 77, ack: 0, flags: 0x02);
    var rst = new byte[64];

    var action = nat.ProcessPacket(pkt, (v6, _, lPort, _, rPort, proto) =>
    {
        Check(v6 && lPort == 51111 && rPort == 8443 && proto == TransportProtocol.Tcp, "Unexpected IPv6 SYN metadata.");
        return (1234u, 11111L, new PolicyDecision(RouteAction.SystemDefault, null, null, 1, "NoMatchingRule"));
    }, rst, out _, out _);

    Check(action == PacketAction.HoldSyn, "Direct/SystemDefault IPv6 SYN should be held for preconnect after rewriting.");
    Check(new IPAddress(pkt.AsSpan(8, 16)).Equals(peerV6), "IPv6 rewritten src must be peer IPv6.");
    Check(new IPAddress(pkt.AsSpan(24, 16)).Equals(tunV6), "IPv6 rewritten dst must be tun IPv6.");
    Check(BinaryPrimitives.ReadUInt16BigEndian(pkt.AsSpan(42, 2)) == 40002, "IPv6 dst port must be relayV6 port.");
    Check(PacketNatEngine.ComputeIpv6L4Checksum(pkt.AsSpan(8, 16), pkt.AsSpan(24, 16), 6, pkt.AsSpan(40, 20)) == 0,
        "Rewritten IPv6 TCP checksum invalid.");

    var reply = BuildIpv6TcpPacket(tunV6, 40002, peerV6, 51111, seq: 900, ack: 78, flags: 0x12);
    var replyAction = nat.ProcessPacket(reply, (_, _, _, _, _, _) => throw new Exception("Should not re-evaluate IPv6 return."),
        rst, out _, out _);
    Check(replyAction == PacketAction.InjectRewritten, "IPv6 SYN-ACK should be rewritten.");
    Check(new IPAddress(reply.AsSpan(8, 16)).Equals(extIp), "IPv6 reply src must be original destination.");
    Check(BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(40, 2)) == 8443, "IPv6 reply src port must be original dst port.");
    Check(PacketNatEngine.ComputeIpv6L4Checksum(reply.AsSpan(8, 16), reply.AsSpan(24, 16), 6, reply.AsSpan(40, 20)) == 0,
        "Reply IPv6 TCP checksum invalid.");
    return Task.CompletedTask;
}

static Task WintunNatBlockRstAsync()
{
    var tunV4 = IPAddress.Parse("172.19.0.1");
    var peerV4 = IPAddress.Parse("172.19.0.2");
    var tunV6 = IPAddress.Parse("fdfe:dcba:9876::1");
    var peerV6 = IPAddress.Parse("fdfe:dcba:9876::2");
    var nat = new PacketNatEngine(tunV4, peerV4, tunV6, peerV6, 40001, 40002);

    var extIp = IPAddress.Parse("198.51.100.10");
    var pkt = BuildIpv4TcpPacket(tunV4, 52000, extIp, 80, seq: 12345, ack: 0, flags: 0x02);
    var rst = new byte[64];

    var action = nat.ProcessPacket(pkt, (_, _, _, _, _, _) =>
        (555u, 100L, new PolicyDecision(RouteAction.Block, Guid.NewGuid(), null, 3, "ExplicitRule")),
        rst, out var rstLen, out _);

    Check(action == PacketAction.InjectRst && rstLen == 40, "Blocked SYN must synthesize 40-byte TCP RST.");
    Check(new IPAddress(rst.AsSpan(12, 4)).Equals(extIp) && new IPAddress(rst.AsSpan(16, 4)).Equals(tunV4),
        "RST addresses must be swapped.");
    Check((rst[33] & 0x14) == 0x14, "RST to SYN must set RST|ACK.");
    Check(BinaryPrimitives.ReadUInt32BigEndian(rst.AsSpan(28, 4)) == 12346, "RST ACK number must be SYN seq + 1.");
    Check(PacketNatEngine.ComputeChecksum(rst.AsSpan(0, 20)) == 0, "RST IPv4 checksum invalid.");
    Check(PacketNatEngine.ComputeIpv4L4Checksum(rst.AsSpan(12, 4), rst.AsSpan(16, 4), 6, rst.AsSpan(20, 20)) == 0,
        "RST TCP checksum invalid.");
    Check(nat.AbortedFlows == 1, "AbortedFlows should increment.");
    return Task.CompletedTask;
}

static Task WintunNatUdpAsync()
{
    var tunV4 = IPAddress.Parse("172.19.0.1");
    var peerV4 = IPAddress.Parse("172.19.0.2");
    var tunV6 = IPAddress.Parse("fdfe:dcba:9876::1");
    var peerV6 = IPAddress.Parse("fdfe:dcba:9876::2");
    var nat = new PacketNatEngine(tunV4, peerV4, tunV6, peerV6, 40001, 40002);

    var dnsIp = IPAddress.Parse("8.8.8.8");
    var payload = "hello-udp"u8.ToArray();
    var udpPkt = BuildIpv4UdpPacket(tunV4, 53000, dnsIp, 53, payload);
    var rst = new byte[64];

    // Proxy rule blocks UDP (PolicyCompiler returns Block/UnsupportedTransport).
    var blocked = nat.ProcessPacket(udpPkt, (_, _, _, _, _, proto) =>
    {
        Check(proto == TransportProtocol.Udp, "Expected UDP protocol.");
        return (100u, 100L, new PolicyDecision(RouteAction.Block, Guid.NewGuid(), null, 2, "UnsupportedTransport"));
    }, rst, out _, out _);
    Check(blocked == PacketAction.Drop, "Blocked UDP must be dropped.");

    // SystemDefault forwards UDP.
    var fwdAction = nat.ProcessPacket(udpPkt, (_, _, _, _, _, _) =>
        (200u, 200L, new PolicyDecision(RouteAction.SystemDefault, null, null, 2, "NoMatchingRule")),
        rst, out _, out var udpFwd);
    Check(fwdAction == PacketAction.ForwardUdp && udpFwd.SourcePort == 53000 && udpFwd.DestinationPort == 53 &&
          udpFwd.PayloadLength == payload.Length, "SystemDefault UDP must forward.");

    // Build UDP reply packet and verify checksums.
    var replyBuf = new byte[128];
    var replyLen = nat.BuildUdpReplyPacket(false, dnsIp, 53, 53000, "pong"u8, replyBuf);
    Check(replyLen == 20 + 8 + 4, "Unexpected UDP reply packet length.");
    Check(PacketNatEngine.ComputeChecksum(replyBuf.AsSpan(0, 20)) == 0, "UDP reply IPv4 checksum invalid.");
    Check(PacketNatEngine.ComputeIpv4L4Checksum(replyBuf.AsSpan(12, 4), replyBuf.AsSpan(16, 4), 17,
        replyBuf.AsSpan(20, 12)) == 0, "UDP reply UDP checksum invalid.");
    return Task.CompletedTask;
}

static byte[] BuildIpv4TcpPacket(IPAddress src, ushort srcPort, IPAddress dst, ushort dstPort, uint seq, uint ack, byte flags)
{
    var pkt = new byte[40];
    pkt[0] = 0x45;
    BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(2, 2), 40);
    pkt[8] = 64;
    pkt[9] = 6;
    src.GetAddressBytes().CopyTo(pkt, 12);
    dst.GetAddressBytes().CopyTo(pkt, 16);
    BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(20, 2), srcPort);
    BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(22, 2), dstPort);
    BinaryPrimitives.WriteUInt32BigEndian(pkt.AsSpan(24, 4), seq);
    BinaryPrimitives.WriteUInt32BigEndian(pkt.AsSpan(28, 4), ack);
    pkt[32] = 0x50;
    pkt[33] = flags;
    PacketNatEngine.RecalculateIpv4AndTcpChecksums(pkt, 20);
    return pkt;
}

static byte[] BuildIpv6TcpPacket(IPAddress src, ushort srcPort, IPAddress dst, ushort dstPort, uint seq, uint ack, byte flags)
{
    var pkt = new byte[60];
    pkt[0] = 0x60;
    BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(4, 2), 20);
    pkt[6] = 6;
    pkt[7] = 64;
    src.GetAddressBytes().CopyTo(pkt, 8);
    dst.GetAddressBytes().CopyTo(pkt, 24);
    BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(40, 2), srcPort);
    BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(42, 2), dstPort);
    BinaryPrimitives.WriteUInt32BigEndian(pkt.AsSpan(44, 4), seq);
    BinaryPrimitives.WriteUInt32BigEndian(pkt.AsSpan(48, 4), ack);
    pkt[52] = 0x50;
    pkt[53] = flags;
    PacketNatEngine.RecalculateIpv6L4Checksum(pkt, 6);
    return pkt;
}

static byte[] BuildIpv4UdpPacket(IPAddress src, ushort srcPort, IPAddress dst, ushort dstPort, ReadOnlySpan<byte> payload)
{
    var totalLen = 20 + 8 + payload.Length;
    var pkt = new byte[totalLen];
    pkt[0] = 0x45;
    BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(2, 2), (ushort)totalLen);
    pkt[8] = 64;
    pkt[9] = 17;
    src.GetAddressBytes().CopyTo(pkt, 12);
    dst.GetAddressBytes().CopyTo(pkt, 16);
    BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(20, 2), srcPort);
    BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(22, 2), dstPort);
    BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(24, 2), (ushort)(8 + payload.Length));
    payload.CopyTo(pkt.AsSpan(28));
    BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(10, 2), PacketNatEngine.ComputeChecksum(pkt.AsSpan(0, 20)));
    var csum = PacketNatEngine.ComputeIpv4L4Checksum(pkt.AsSpan(12, 4), pkt.AsSpan(16, 4), 17, pkt.AsSpan(20));
    BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(26, 2), csum == 0 ? (ushort)0xFFFF : csum);
    return pkt;
}

static Task TlsSniAndHttpHostAsync()
{
    // Minimal synthetic TLS 1.2 ClientHello containing SNI "api.anthropic.com".
    var hostBytes = Encoding.ASCII.GetBytes("api.anthropic.com");
    var sniEntryLen = 1 + 2 + hostBytes.Length;
    var sniListLen = sniEntryLen;
    var extPayloadLen = 2 + sniListLen;
    var extTotalLen = 4 + extPayloadLen;
    var bodyLen = 2 + 32 + 1 + 2 + 2 + 1 + 1 + 2 + extTotalLen;
    var hsLen = 4 + bodyLen;
    var buf = new byte[5 + hsLen];
    buf[0] = 0x16; buf[1] = 0x03; buf[2] = 0x01;
    BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(3, 2), (ushort)hsLen);
    buf[5] = 0x01; // ClientHello
    buf[7] = (byte)(bodyLen >> 8); buf[8] = (byte)bodyLen;
    var pos = 9;
    buf[pos++] = 0x03; buf[pos++] = 0x03; // TLS 1.2
    pos += 32; // Random
    buf[pos++] = 0; // SessionId len
    BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), 2); pos += 2;
    buf[pos++] = 0x13; buf[pos++] = 0x01; // CipherSuite
    buf[pos++] = 1; buf[pos++] = 0; // Compression
    BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), (ushort)extTotalLen); pos += 2;
    BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), 0x0000); pos += 2; // SNI ext
    BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), (ushort)extPayloadLen); pos += 2;
    BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), (ushort)sniListLen); pos += 2;
    buf[pos++] = 0x00; // host_name
    BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(pos, 2), (ushort)hostBytes.Length); pos += 2;
    hostBytes.CopyTo(buf, pos);

    Check(TlsSniInspector.TryExtractDomain(buf, out var sni) && sni == "api.anthropic.com",
        $"Failed to extract TLS SNI: {sni}");

    var httpReq = Encoding.ASCII.GetBytes("GET /v1/models HTTP/1.1\r\nHost: api.openai.com:443\r\n\r\n");
    Check(TlsSniInspector.TryExtractDomain(httpReq, out var httpHost) && httpHost == "api.openai.com",
        $"Failed to extract HTTP Host: {httpHost}");
    return Task.CompletedTask;
}

static Task P11PolicyAndPresetsAsync()
{
    var p1 = new ProxyDefinition(Guid.NewGuid(), "Primary", ProxyProtocol.Socks5, "127.0.0.1", 1080, false,
        OutboundInterfaceId: "{11111111-1111-1111-1111-111111111111}", StrictInterfaceBinding: true, EnableUdpAssociate: true);
    var p2 = new ProxyDefinition(Guid.NewGuid(), "Backup", ProxyProtocol.Socks5, "127.0.0.1", 1081, false,
        EnableUdpAssociate: false);
    var exe = @"C:\Apps\client.exe";
    var proc = new ProcessIdentity(100, 500, exe, null);

    var policy = PolicyCompiler.Compile(new PolicyDefinition(1,
    [
        new RuleDefinition(Guid.NewGuid(), 10, exe, true, RouteAction.Proxy, p1.Id,
            FallbackProxyIds: [p2.Id], DestinationDomains: ["*.anthropic.com"], AllowUdp: true),
        new RuleDefinition(Guid.NewGuid(), 20, exe, true, RouteAction.Block)
    ], [p1, p2]));

    var domainHit = policy.Evaluate(new ConnectionRequest(proc, [], IPAddress.Parse("1.2.3.4"), 443,
        TransportProtocol.Tcp, "api.anthropic.com"));
    Check(domainHit.Action == RouteAction.Proxy && domainHit.ProxyId == p1.Id &&
          policy.GetProxyChain(domainHit).Count == 2, "Domain rule + failover chain failed.");

    var domainMiss = policy.Evaluate(new ConnectionRequest(proc, [], IPAddress.Parse("1.2.3.4"), 443,
        TransportProtocol.Tcp, "other.example"));
    Check(domainMiss.Action == RouteAction.Block, "Unmatched domain should fall through to lower-priority rule.");

    var udpHit = policy.Evaluate(new ConnectionRequest(proc, [], IPAddress.Parse("1.2.3.4"), 443,
        TransportProtocol.Udp, "api.anthropic.com"));
    Check(udpHit.Action == RouteAction.Proxy && udpHit.ProxyId == p1.Id && (udpHit.FallbackProxyIds?.Count ?? 0) == 0,
        "UDP allow should select only UDP-capable SOCKS5 proxies.");

    var presets = PresetProfiles.BuildAll(p1.Id);
    Check(presets.Any(p => p.Key == "docker-desktop") && presets.Any(p => p.Key == "wsl2"),
        "Docker Desktop and WSL2 presets missing.");
    return Task.CompletedTask;
}

static Task Socks5UdpFramingAsync()
{
    var dstV4 = IPAddress.Parse("198.51.100.10");
    var payload = "quic-hello"u8.ToArray();
    var frameV4 = Socks5UdpAssociateSession.EncodeUdpDatagram(dstV4, 443, payload);
    Check(Socks5UdpAssociateSession.TryDecodeUdpDatagram(frameV4, out var outAddr, out var outPort, out var outPayload) &&
          outAddr.Equals(dstV4) && outPort == 443 && outPayload.SequenceEqual(payload),
        "IPv4 SOCKS5 UDP framing round-trip failed.");

    var dstV6 = IPAddress.Parse("2001:db8::99");
    var frameV6 = Socks5UdpAssociateSession.EncodeUdpDatagram(dstV6, 5353, payload);
    Check(Socks5UdpAssociateSession.TryDecodeUdpDatagram(frameV6, out var outAddr6, out var outPort6, out var outPayload6) &&
          outAddr6.Equals(dstV6) && outPort6 == 5353 && outPayload6.SequenceEqual(payload),
        "IPv6 SOCKS5 UDP framing round-trip failed.");

    // Non-zero FRAG must be rejected.
    frameV4[2] = 1;
    Check(!Socks5UdpAssociateSession.TryDecodeUdpDatagram(frameV4, out _, out _, out _),
        "Fragmented SOCKS5 UDP datagram was not rejected.");
    return Task.CompletedTask;
}

static async Task ProxyDiscoveryProbeAndCacheAsync()
{
    static async Task<(TcpListener Listener, ushort Port, Task Loop)> StartStubAsync(Func<NetworkStream, Task> handler)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        var loop = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var s = client.GetStream())
                    {
                        try { await handler(s); }
                        catch { }
                    }
                });
            }
        });
        await Task.Yield();
        return (listener, port, loop);
    }

    // 1. SOCKS5 no-auth stub -> detected as Socks5
    var socksOk = await StartStubAsync(async s =>
    {
        var buf = new byte[3];
        if (await s.ReadAsync(buf) >= 2 && buf[0] == 0x05)
            await s.WriteAsync(new byte[] { 0x05, 0x00 });
    });
    // 2. SOCKS5 auth-required stub -> rejected
    var socksAuth = await StartStubAsync(async s =>
    {
        var buf = new byte[3];
        if (await s.ReadAsync(buf) >= 2 && buf[0] == 0x05)
            await s.WriteAsync(new byte[] { 0x05, 0x02 });
    });
    // 3. HTTP CONNECT no-auth stub -> detected as HttpConnect
    var httpOk = await StartStubAsync(async s =>
    {
        var buf = new byte[256];
        var n = await s.ReadAsync(buf);
        if (n > 0 && Encoding.ASCII.GetString(buf, 0, n).StartsWith("CONNECT ", StringComparison.Ordinal))
            await s.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray());
    });
    // 4. HTTP CONNECT 407 stub -> rejected
    var httpAuth = await StartStubAsync(async s =>
    {
        var buf = new byte[256];
        var n = await s.ReadAsync(buf);
        if (n > 0 && Encoding.ASCII.GetString(buf, 0, n).StartsWith("CONNECT ", StringComparison.Ordinal))
            await s.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\n\r\n"u8.ToArray());
    });
    // 5. Non-proxy SSH banner stub -> rejected
    var sshStub = await StartStubAsync(async s =>
    {
        await s.WriteAsync("SSH-2.0-OpenSSH_9.0\r\n"u8.ToArray());
    });

    try
    {
        var r1 = await ProxyDiscovery.ProbeNoAuthProxyAsync("127.0.0.1", socksOk.Port, 500, 800);
        Check(r1.HasValue && r1.Value.Protocol == ProxyProtocol.Socks5, "SOCKS5 no-auth was not detected.");

        var r2 = await ProxyDiscovery.ProbeNoAuthProxyAsync("127.0.0.1", socksAuth.Port, 500, 800);
        Check(!r2.HasValue, "SOCKS5 requiring auth should be rejected.");

        var r3 = await ProxyDiscovery.ProbeNoAuthProxyAsync("127.0.0.1", httpOk.Port, 500, 800);
        Check(r3.HasValue && r3.Value.Protocol == ProxyProtocol.HttpConnect, "HTTP CONNECT no-auth was not detected.");

        var r4 = await ProxyDiscovery.ProbeNoAuthProxyAsync("127.0.0.1", httpAuth.Port, 500, 800);
        Check(!r4.HasValue, "HTTP CONNECT 407 should be rejected.");

        var r5 = await ProxyDiscovery.ProbeNoAuthProxyAsync("127.0.0.1", sshStub.Port, 500, 800);
        Check(!r5.HasValue, "Non-proxy SSH listener should be rejected.");

        var parsedPorts = ProxyDiscovery.ParsePortList("1080, 2080; 7890 invalid 0 7890");
        Check(parsedPorts.SequenceEqual(new ushort[] { 1080, 2080, 7890 }), "Port list parser failed.");

        var tmpCache = Path.Combine(Path.GetTempPath(), $"approute-disc-{Guid.NewGuid():N}.json");
        try
        {
            var sample = new DiscoveredProxy("192.168.1.50", 2080, ProxyProtocol.Socks5, ProxyDiscoverySource.Lan, 12, "router.local", DateTimeOffset.UtcNow);
            ProxyDiscovery.SaveCache(tmpCache, [sample]);
            var loaded = ProxyDiscovery.LoadCache(tmpCache);
            Check(loaded.Count == 1 && loaded[0].Host == "192.168.1.50" && loaded[0].Port == 2080 && loaded[0].Protocol == ProxyProtocol.Socks5,
                "Discovery cache round-trip failed.");
        }
        finally
        {
            if (File.Exists(tmpCache)) File.Delete(tmpCache);
        }
    }
    finally
    {
        socksOk.Listener.Stop();
        socksAuth.Listener.Stop();
        httpOk.Listener.Stop();
        httpAuth.Listener.Stop();
        sshStub.Listener.Stop();
    }
}

static Task DraftProxyTestIpcRoundTripAsync()
{
    var draft = new ProxyDefinition(Guid.NewGuid(), "Draft Local", ProxyProtocol.Socks5, "127.0.0.1", 2080, false);
    var req = new IpcRequest(
        IpcTransport.ProtocolVersion,
        "TestProxy",
        TestTargetHost: "1.1.1.1",
        TestTargetPort: 443,
        TestProxyDraft: draft);
    var reqJson = JsonSerializer.Serialize(req, IpcTransport.JsonOptions);
    var reqOut = JsonSerializer.Deserialize<IpcRequest>(reqJson, IpcTransport.JsonOptions);
    Check(reqOut?.TestProxyDraft is not null && reqOut.TestProxyDraft.Host == "127.0.0.1" && reqOut.TestProxyDraft.Port == 2080,
        "IpcRequest.TestProxyDraft round-trip failed.");

    var resp = new IpcResponse(
        IpcTransport.ProtocolVersion,
        true,
        ProxyTest: new ProxyTestResultDto(true, null, "Connected | IP: 203.0.113.10 (DE)", 35, "203.0.113.10"));
    var respJson = JsonSerializer.Serialize(resp, IpcTransport.JsonOptions);
    var respOut = JsonSerializer.Deserialize<IpcResponse>(respJson, IpcTransport.JsonOptions);
    Check(respOut?.ProxyTest?.ExternalIp == "203.0.113.10" && respOut.ProxyTest.Succeeded,
        "ProxyTestResultDto.ExternalIp round-trip failed.");
    return Task.CompletedTask;
}

static Task CompanionRegistryReconcileLifecycleAsync()
{
    var tmpFile = Path.Combine(Path.GetTempPath(), $"svpn-companion-{Guid.NewGuid():N}.json");
    try
    {
        var manualId = Guid.NewGuid();
        var manualProxy = new ProxyDefinition(manualId, "My LAN Proxy", ProxyProtocol.HttpConnect, "192.168.1.50", 3128, false);
        var appRuleId = Guid.NewGuid();

        // 1. Companion comes online with two routes: PG-FR1 (primary) and INDIA-RN2
        File.WriteAllText(tmpFile, """
        {
          "schemaVersion": 1,
          "companion": "StrangeVPN",
          "appVersion": "0.2.6",
          "uiPid": 4242,
          "enginePid": 4243,
          "connected": true,
          "mode": "SocksProxy",
          "proxies": [
            { "routeKey": "svpn:route:FR1-RU1", "name": "PG-FR1", "displayName": "Germany FR1 · pg", "gatewayId": "FR1-RU1", "alias": "pg", "host": "127.0.0.1", "port": 7001, "protocol": "Socks5", "udpAssociate": true, "isPrimary": true },
            { "routeKey": "svpn:route:RN2-IN1", "name": "INDIA-RN2", "displayName": "USA RN2 · india", "gatewayId": "RN2-IN1", "alias": "india", "host": "127.0.0.1", "port": 7002, "protocol": "Socks5", "udpAssociate": true, "isPrimary": false }
          ]
        }
        """);

        var snap1 = CompanionRegistry.ReadStrangeVpn(tmpFile, pid => pid is 4242 or 4243);
        Check(snap1.IsOnline && snap1.Proxies.Count == 2, "Expected online companion with 2 proxies.");

        var r1 = CompanionRegistry.Reconcile([manualProxy], [], snap1);
        Check(r1.PolicyChanged && r1.AddedCount == 2 && r1.Proxies.Count == 3, "Expected 2 companion proxies auto-added alongside manual proxy.");
        var fr1 = r1.Proxies.Single(p => p.Name == "PG-FR1");
        var in2 = r1.Proxies.Single(p => p.Name == "INDIA-RN2");
        Check(fr1.ManagedBy == "StrangeVPN" && fr1.EnableUdpAssociate && r1.OnlineProxyIds.Contains(fr1.Id), "PG-FR1 metadata incorrect.");
        Check(r1.Proxies.Any(p => p.Id == manualId && p.ManagedBy is null), "Manual proxy must remain untouched.");

        // Bind a rule to INDIA-RN2
        var rules = new List<RuleDefinition>
        {
            new(appRuleId, 10, @"C:\Tools\app.exe", true, RouteAction.Proxy, in2.Id, AllowUdp: true)
        };

        // 2. Companion goes offline (dead PID) -> managed proxies stay in list, marked offline (empty OnlineProxyIds)
        var snapOffline = CompanionRegistry.ReadStrangeVpn(tmpFile, _ => false);
        Check(!snapOffline.IsOnline, "Dead PID should mark companion offline.");
        var r2 = CompanionRegistry.Reconcile(r1.Proxies, rules, snapOffline);
        Check(!r2.PolicyChanged && r2.Proxies.Count == 3 && r2.OnlineProxyIds.Count == 0,
            "Offline companion must keep proxies intact (dimmed in UI) with zero deletions.");

        // 3. Companion reconnects with same PG-FR1 on a new port (7777) and replaces INDIA-RN2 with PG-RN1
        File.WriteAllText(tmpFile, """
        {
          "schemaVersion": 1,
          "companion": "StrangeVPN",
          "appVersion": "0.2.6",
          "uiPid": 5555,
          "enginePid": 5556,
          "connected": true,
          "mode": "SocksProxy",
          "proxies": [
            { "routeKey": "svpn:route:FR1-RU1", "name": "PG-FR1", "displayName": "Germany FR1 · pg", "gatewayId": "FR1-RU1", "alias": "pg", "host": "127.0.0.1", "port": 7777, "protocol": "Socks5", "udpAssociate": true, "isPrimary": true },
            { "routeKey": "svpn:route:RN1-RU1", "name": "PG-RN1", "displayName": "USA RN1 · pg", "gatewayId": "RN1-RU1", "alias": "pg", "host": "127.0.0.1", "port": 7003, "protocol": "Socks5", "udpAssociate": true, "isPrimary": false }
          ]
        }
        """);
        var snap3 = CompanionRegistry.ReadStrangeVpn(tmpFile, pid => pid == 5556);
        var r3 = CompanionRegistry.Reconcile(r2.Proxies, r2.Rules, snap3);
        Check(r3.PolicyChanged && r3.UpdatedCount == 1 && r3.AddedCount == 1 && r3.RemovedCount == 1,
            "Expected PG-FR1 updated in place, PG-RN1 added, INDIA-RN2 replaced.");
        var fr1After = r3.Proxies.Single(p => p.Name == "PG-FR1");
        Check(fr1After.Id == fr1.Id && fr1After.Port == 7777 && r3.OnlineProxyIds.Contains(fr1After.Id),
            "Re-activated PG-FR1 must preserve its ProxyId and update port.");
        Check(r3.Rules.Single().ProxyId == fr1After.Id,
            "Rule pointing to replaced SVPN proxy should automatically rebind to new primary SVPN proxy.");
        Check(r3.Proxies.Any(p => p.Id == manualId), "Manual proxy must still be preserved.");
    }
    finally
    {
        if (File.Exists(tmpFile)) File.Delete(tmpFile);
    }
    return Task.CompletedTask;
}

static Task WintunTableBufferSizingAndRouteMatchAsync()
{
    // 1. Steady-state successful refreshes must NEVER grow the buffer monotonically.
    var cap = IpHelperNative.ComputeNextBufferSize(0, 24_000, 0, insufficientBuffer: true);
    Check(cap == 28_096, $"Expected initial buffer 28096, got {cap}.");
    for (var i = 0; i < 10_000; i++)
    {
        var next = IpHelperNative.ComputeNextBufferSize(cap, 0, 24_000, insufficientBuffer: false);
        Check(next == cap, $"Buffer size drifted on steady refresh #{i}: {cap} -> {next}.");
    }

    // 2. Insufficient buffer grows to required + slack; large over-allocation shrinks once usage drops.
    var grown = IpHelperNative.ComputeNextBufferSize(cap, 200_000, 0, insufficientBuffer: true);
    Check(grown == 204_096, $"Expected grown buffer 204096, got {grown}.");
    var shrunk = IpHelperNative.ComputeNextBufferSize(grown, 0, 20_000, insufficientBuffer: false);
    Check(shrunk == 24_096, $"Expected shrunk buffer 24096, got {shrunk}.");

    // 3. Route matching must exclude tunnel LUID and return null when no physical route exists (IPv6 on IPv4-only host).
    const ulong tunLuid = 0x1111_2222UL;
    const ulong wifiLuid = 0x3333_4444UL;
    var v6OnlyTun = new[]
    {
        new IpHelperNative.RouteEntry(tunLuid, 18, 1, 1, IPAddress.Parse("::").GetAddressBytes()),
        new IpHelperNative.RouteEntry(tunLuid, 18, 1, 1, IPAddress.Parse("8000::").GetAddressBytes())
    };
    var targetV6 = IPAddress.Parse("2606:4700:4700::1111").GetAddressBytes();
    Check(IpHelperNative.MatchRouteTable(v6OnlyTun, targetV6, tunLuid) is null,
        "Expected null when only the excluded tunnel interface has IPv6 routes.");

    var v4Mixed = new[]
    {
        new IpHelperNative.RouteEntry(tunLuid, 18, 1, 1, IPAddress.Parse("0.0.0.0").GetAddressBytes()),
        new IpHelperNative.RouteEntry(tunLuid, 18, 1, 1, IPAddress.Parse("128.0.0.0").GetAddressBytes()),
        new IpHelperNative.RouteEntry(wifiLuid, 12, 0, 25, IPAddress.Parse("0.0.0.0").GetAddressBytes())
    };
    var targetV4 = IPAddress.Parse("1.1.1.1").GetAddressBytes();
    Check(IpHelperNative.MatchRouteTable(v4Mixed, targetV4, tunLuid) == 12u,
        "Expected physical Wi-Fi interface 12 for IPv4 destination.");
    return Task.CompletedTask;
}

static Task WintunSelfProcessLoopGuardAsync()
{
    var decision = WintunTunnelEngine.EvaluateSelfProcessDecision(42);
    Check(decision.Action == RouteAction.Block && decision.RuleId is null && decision.Reason == "SelfProcessLoopGuard",
        $"Self-process packets must be blocked to prevent loops, got {decision}.");

    var tunV4 = IPAddress.Parse("172.19.0.1");
    var peerV4 = IPAddress.Parse("172.19.0.2");
    var tunV6 = IPAddress.Parse("fdfe:dcba:9876::1");
    var peerV6 = IPAddress.Parse("fdfe:dcba:9876::2");
    var nat = new PacketNatEngine(tunV4, peerV4, tunV6, peerV6, 40001, 40002);

    var syn = BuildIpv4TcpPacket(tunV4, 54321, IPAddress.Parse("1.1.1.1"), 443, 1000, 0, 0x02);
    var rstBuf = new byte[64];
    var action = nat.ProcessPacket(
        syn,
        (_, _, _, _, _, _) => ((uint)Environment.ProcessId, 0L, decision),
        rstBuf,
        out var rstLen,
        out _);

    Check(action == PacketAction.InjectRst && rstLen == 40, $"Expected TCP RST for self-process loop, got {action} len={rstLen}.");
    Check(nat.TrackedFlows == 0 && nat.ActiveFlowCount == 0, "Blocked self-process SYN must not create a NAT flow.");
    Check(nat.MatchedRuleFlows == 0 && nat.AbortedFlows == 1, "Self-process guard should count AbortedFlows without inflating MatchedRuleFlows.");
    return Task.CompletedTask;
}

static Task CompiledPolicyFastPathAndNormalizationAsync()
{
    var proxyId = Guid.NewGuid();
    var parent = new ProcessIdentity(100, 1000, @"C:\Tools\parent.exe", null);
    var child = new ProcessIdentity(101, 1001, @"C:\Tools\child.exe", null);
    var unrelated = new ProcessIdentity(102, 1002, @"C:\Windows\System32\svchost.exe", null);
    var nonCanonical = new ProcessIdentity(103, 1003, @"C:\Tools\Sub\..\parent.exe", null);
    var forwardSlashes = new ProcessIdentity(104, 1004, @"C:/Tools/parent.exe", null);
    var invalidExt = new ProcessIdentity(105, 1005, @"C:\Tools\script.bat", null);

    var policy = PolicyCompiler.Compile(new PolicyDefinition(7,
    [
        new RuleDefinition(Guid.NewGuid(), 10, @"C:\Tools\parent.exe", IncludeChildren: true, RouteAction.Proxy, proxyId)
    ],
    [new ProxyDefinition(proxyId, "local", ProxyProtocol.Socks5, "127.0.0.1", 1080, false)]));

    Check(policy.HasAnyRuleForProcess(parent, []), "Expected direct match.");
    Check(policy.HasAnyRuleForProcess(child, [parent]), "Expected inherited child match.");
    Check(!policy.HasAnyRuleForProcess(unrelated, []), "Unrelated process must fast-reject.");
    Check(policy.HasAnyRuleForProcess(nonCanonical, []), "Non-canonical .. path must still normalize and match.");
    Check(policy.HasAnyRuleForProcess(forwardSlashes, []), "Forward-slash path must still normalize and match.");

    var d1 = policy.Evaluate(new ConnectionRequest(unrelated, [], IPAddress.Parse("1.1.1.1"), 443, TransportProtocol.Tcp));
    Check(d1.Action == RouteAction.SystemDefault && d1.Reason == "NoMatchingRule", "Unrelated process should return SystemDefault.");
    var d2 = policy.Evaluate(new ConnectionRequest(nonCanonical, [], IPAddress.Parse("1.1.1.1"), 443, TransportProtocol.Tcp));
    Check(d2.Action == RouteAction.Proxy && d2.ProxyId == proxyId, "Non-canonical path must still evaluate to Proxy.");
    var d3 = policy.Evaluate(new ConnectionRequest(invalidExt, [], IPAddress.Parse("1.1.1.1"), 443, TransportProtocol.Tcp));
    Check(d3.Action == RouteAction.Block && d3.Reason == "InvalidProcessPath", "Non-exe path must still be rejected.");
    return Task.CompletedTask;
}

static Task DomainPresetCatalogBundledAndToggleAsync()
{
    var catalog = DomainPresetStore.LoadBundled();
    Check(catalog.SchemaVersion == 1 && catalog.Categories.Count >= 4, "Expected at least 4 preset categories.");
    var all = catalog.AllServices;
    Check(all.Count >= 40, $"Expected curated catalog of >=40 services, got {all.Count}.");

    // Verify key requested services exist and bilingual search works.
    var callsCat = catalog.Categories.Single(c => c.Id == "calls-messengers");
    var aiCat = catalog.Categories.Single(c => c.Id == "ai-neural");
    var mediaCat = catalog.Categories.Single(c => c.Id == "media-entertainment");
    var newsCat = catalog.Categories.Single(c => c.Id == "blocked-news");

    var tg = callsCat.Services.Single(s => s.Id == "telegram");
    var meet = callsCat.Services.Single(s => s.Id == "google-meet");
    var claude = aiCat.Services.Single(s => s.Id == "anthropic-claude");
    var yt = mediaCat.Services.Single(s => s.Id == "youtube");
    var meduza = newsCat.Services.Single(s => s.Id == "meduza");

    Check(DomainPresetStore.MatchesQuery(callsCat, tg, "телега"), "RU tag search for Telegram failed.");
    Check(DomainPresetStore.MatchesQuery(callsCat, meet, "meet"), "Search for Google Meet failed.");
    Check(DomainPresetStore.MatchesQuery(aiCat, claude, "клод"), "RU tag search for Claude failed.");
    Check(DomainPresetStore.MatchesQuery(mediaCat, yt, "ютуб"), "RU tag search for YouTube failed.");
    Check(DomainPresetStore.MatchesQuery(newsCat, meduza, "медуза"), "RU tag search for Meduza failed.");

    // Toggle on -> Full, remove 1 domain -> Partial, toggle off -> removes preset domains while keeping custom domains.
    IReadOnlyList<string> cur = ["custom.example.org"];
    cur = DomainPresetStore.ApplyPresetToggle(cur, yt, isChecked: true, all);
    Check(DomainPresetStore.GetSelectionState(cur, yt) == PresetSelectionState.Full, "YouTube should be Full.");
    Check(cur.Contains("custom.example.org"), "Custom domain must be preserved.");

    var partialList = cur.Where(d => d != "youtu.be").ToList();
    Check(DomainPresetStore.GetSelectionState(partialList, yt) == PresetSelectionState.Partial, "Removing one domain should yield Partial.");

    cur = DomainPresetStore.ApplyPresetToggle(cur, yt, isChecked: false, all);
    Check(DomainPresetStore.GetSelectionState(cur, yt) == PresetSelectionState.None, "Unchecking YouTube should remove its domains.");
    Check(cur.SequenceEqual(["custom.example.org"]), "Only custom domain should remain after unchecking YouTube.");

    // Shared domain protection across two presets.
    var svcA = new DomainPresetService("a", "A", null, [], ["shared.example.com", "only-a.example.com"]);
    var svcB = new DomainPresetService("b", "B", null, [], ["shared.example.com", "only-b.example.com"]);
    IReadOnlyList<string> sharedCur = [];
    sharedCur = DomainPresetStore.ApplyPresetToggle(sharedCur, svcA, true, [svcA, svcB]);
    sharedCur = DomainPresetStore.ApplyPresetToggle(sharedCur, svcB, true, [svcA, svcB]);
    sharedCur = DomainPresetStore.ApplyPresetToggle(sharedCur, svcA, false, [svcA, svcB]);
    Check(sharedCur.Contains("shared.example.com") && sharedCur.Contains("only-b.example.com") && !sharedCur.Contains("only-a.example.com"),
        "Unchecking preset A must preserve shared domain still required by checked preset B.");

    // Compiling ALL bundled preset domains into a single Chrome rule must succeed (tests MaxDomainsPerRule).
    var allDomains = all.SelectMany(s => s.Domains).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    var proxyId = Guid.NewGuid();
    var compiled = PolicyCompiler.Compile(new PolicyDefinition(
        1,
        [new RuleDefinition(Guid.NewGuid(), 10, @"C:\Program Files\Google\Chrome\Application\chrome.exe", true, RouteAction.Proxy, proxyId, DestinationDomains: allDomains)],
        [new ProxyDefinition(proxyId, "local", ProxyProtocol.Socks5, "127.0.0.1", 1080, false)]));
    var ytMatch = compiled.Evaluate(new ConnectionRequest(
        new ProcessIdentity(50, 100, @"C:\Program Files\Google\Chrome\Application\chrome.exe", null),
        [],
        IPAddress.Parse("142.250.74.206"),
        443,
        TransportProtocol.Tcp,
        "www.youtube.com"));
    Check(ytMatch.Action == RouteAction.Proxy && ytMatch.ProxyId == proxyId, "Compiled rule with all preset domains must match www.youtube.com.");
    return Task.CompletedTask;
}

static async Task DomainPresetRemoteUpdateAndCacheAsync()
{
    var tmpCache = Path.Combine(Path.GetTempPath(), $"approute-presets-{Guid.NewGuid():N}.json");
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;

    const string remoteJson = """
    {
      "schemaVersion": 1,
      "version": "2099.01.01",
      "updatedUtc": "2099-01-01T00:00:00Z",
      "categories": [
        {
          "id": "test-cat",
          "name": "Test Category",
          "services": [
            {
              "id": "test-svc",
              "name": "Test Service",
              "tags": ["test"],
              "domains": ["example.com", "*.example.com"]
            }
          ]
        }
      ]
    }
    """;

    var serverTask = Task.Run(async () =>
    {
        for (var reqIndex = 0; reqIndex < 2; reqIndex++)
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var reqBuf = new byte[2048];
            var n = await stream.ReadAsync(reqBuf);
            var reqText = Encoding.ASCII.GetString(reqBuf, 0, n);
            if (reqText.Contains("/missing.json", StringComparison.Ordinal))
            {
                await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
            }
            else
            {
                var body = Encoding.UTF8.GetBytes(remoteJson);
                var header = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header);
                await stream.WriteAsync(body);
            }
        }
    });

    try
    {
        var urls = new[]
        {
            $"http://127.0.0.1:{port}/missing.json",
            $"http://127.0.0.1:{port}/domain-presets.json"
        };
        var update = await DomainPresetStore.UpdateFromRemoteAsync(urls: urls, cachePath: tmpCache);
        Check(update.Changed && update.Catalog.Version == "2099.01.01", "Remote preset update failed.");
        Check(File.Exists(tmpCache), "Updated preset cache file was not saved.");

        var loaded = DomainPresetStore.LoadEffective(tmpCache);
        Check(loaded.Catalog.Version == "2099.01.01" && loaded.Source == "GitHub cache",
            $"Expected cached catalog v2099.01.01, got {loaded.Catalog.Version} ({loaded.Source}).");

        // Corrupt cache file must fall back cleanly to bundled catalog.
        File.WriteAllText(tmpCache, "{ corrupt json");
        var fallback = DomainPresetStore.LoadEffective(tmpCache);
        Check(fallback.Source == "Bundled" && fallback.Catalog.Categories.Count >= 4,
            "Corrupt local cache must fall back to bundled preset catalog.");
    }
    finally
    {
        listener.Stop();
        try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        if (File.Exists(tmpCache)) File.Delete(tmpCache);
    }
}

static async Task GlobalDefaultRoutePrecedenceAndPersistenceAsync()
{
    var proxyA = Guid.NewGuid();
    var proxyB = Guid.NewGuid();
    var proxies = new[]
    {
        new ProxyDefinition(proxyA, "FR1", ProxyProtocol.Socks5, "127.0.0.1", 7001, false, EnableUdpAssociate: true),
        new ProxyDefinition(proxyB, "PL1", ProxyProtocol.Socks5, "127.0.0.1", 7002, false, EnableUdpAssociate: true)
    };
    var chrome = new ProcessIdentity(100, 1000, @"C:\Program Files\Google\Chrome\Application\chrome.exe", null);
    var telegram = new ProcessIdentity(101, 1001, @"C:\Users\Test\AppData\Roaming\Telegram Desktop\Telegram.exe", null);
    var otherApp = new ProcessIdentity(102, 1002, @"C:\Windows\System32\curl.exe", null);

    // 1. Global TUN (All = Proxy FR1 with fallback PL1, AllowUdp = true) + Chrome = Direct override
    var globalProxyPolicyDef = new PolicyDefinition(
        1,
        [new RuleDefinition(Guid.NewGuid(), 10, chrome.ExecutablePath, true, RouteAction.Direct)],
        proxies,
        new GlobalRouteDefinition(RouteAction.Proxy, proxyA, [proxyB], AllowUdp: true));
    var globalProxyPolicy = PolicyCompiler.Compile(globalProxyPolicyDef);

    Check(globalProxyPolicy.HasNonDirectDefaultRoute && globalProxyPolicy.DefaultRouteAction == RouteAction.Proxy, "Expected global Proxy mode.");
    Check(globalProxyPolicy.ContainsProxyRule(CompiledPolicy.GlobalDefaultRuleId, proxyA), "Global rule must recognize primary proxy.");
    Check(globalProxyPolicy.ContainsProxyRule(CompiledPolicy.GlobalDefaultRuleId, proxyB), "Global rule must recognize fallback proxy.");

    var dOtherTcp = globalProxyPolicy.Evaluate(new ConnectionRequest(otherApp, [], IPAddress.Parse("1.1.1.1"), 443, TransportProtocol.Tcp));
    Check(dOtherTcp.Action == RouteAction.Proxy && dOtherTcp.ProxyId == proxyA && dOtherTcp.RuleId == CompiledPolicy.GlobalDefaultRuleId &&
          dOtherTcp.FallbackProxyIds is { Count: 1 } && dOtherTcp.FallbackProxyIds[0] == proxyB,
        $"Unmatched app TCP should use global proxy + fallback, got {dOtherTcp}.");

    var dOtherUdp = globalProxyPolicy.Evaluate(new ConnectionRequest(otherApp, [], IPAddress.Parse("1.1.1.1"), 443, TransportProtocol.Udp));
    Check(dOtherUdp.Action == RouteAction.Proxy && dOtherUdp.ProxyId == proxyA && dOtherUdp.Reason == "GlobalDefaultUdpProxy",
        $"Unmatched app UDP should use global SOCKS5 UDP, got {dOtherUdp}.");

    var dChrome = globalProxyPolicy.Evaluate(new ConnectionRequest(chrome, [], IPAddress.Parse("1.1.1.1"), 443, TransportProtocol.Tcp));
    Check(dChrome.Action == RouteAction.Direct && dChrome.Reason == "ExplicitRule",
        $"Chrome Direct rule must override global Proxy, got {dChrome}.");

    var preview = RulePreviewHelper.Explain(globalProxyPolicyDef, otherApp.ExecutablePath, "1.1.1.1", "443");
    Check(preview.IsValid && preview.Summary.Contains("All Applications (Global Default)", StringComparison.Ordinal),
        $"Route preview should mention global default rule, got: {preview.Summary}");

    // 2. Global Kill Switch (All = Block) + Telegram = Proxy override
    var globalBlockPolicy = PolicyCompiler.Compile(new PolicyDefinition(
        2,
        [new RuleDefinition(Guid.NewGuid(), 10, telegram.ExecutablePath, true, RouteAction.Proxy, proxyA, AllowUdp: true)],
        proxies,
        new GlobalRouteDefinition(RouteAction.Block)));

    var dBlocked = globalBlockPolicy.Evaluate(new ConnectionRequest(chrome, [], IPAddress.Parse("1.1.1.1"), 443, TransportProtocol.Tcp));
    Check(dBlocked.Action == RouteAction.Block && dBlocked.RuleId == CompiledPolicy.GlobalDefaultRuleId && dBlocked.Reason == "GlobalDefaultBlock",
        $"Unmatched app must be blocked under global Block, got {dBlocked}.");

    var dTg = globalBlockPolicy.Evaluate(new ConnectionRequest(telegram, [], IPAddress.Parse("149.154.167.50"), 443, TransportProtocol.Tcp));
    Check(dTg.Action == RouteAction.Proxy && dTg.ProxyId == proxyA,
        $"Telegram Proxy rule must override global Block, got {dTg}.");

    // 3. Global Proxy + Chrome Direct ONLY for *.ru (SNI override)
    var sniOverridePolicy = PolicyCompiler.Compile(new PolicyDefinition(
        3,
        [new RuleDefinition(Guid.NewGuid(), 10, chrome.ExecutablePath, true, RouteAction.Direct, DestinationDomains: ["*.ru", "gosuslugi.ru"])],
        proxies,
        new GlobalRouteDefinition(RouteAction.Proxy, proxyA, AllowUdp: false)));

    var dRu = sniOverridePolicy.Evaluate(new ConnectionRequest(chrome, [], IPAddress.Parse("1.1.1.1"), 443, TransportProtocol.Tcp, "gosuslugi.ru"));
    Check(dRu.Action == RouteAction.Direct, $"Chrome *.ru domain should go Direct, got {dRu}.");
    var dYt = sniOverridePolicy.Evaluate(new ConnectionRequest(chrome, [], IPAddress.Parse("1.1.1.1"), 443, TransportProtocol.Tcp, "youtube.com"));
    Check(dYt.Action == RouteAction.Proxy && dYt.ProxyId == proxyA, $"Chrome non-matching domain should fall back to global Proxy, got {dYt}.");
    var dUdpOff = sniOverridePolicy.Evaluate(new ConnectionRequest(otherApp, [], IPAddress.Parse("1.1.1.1"), 443, TransportProtocol.Udp));
    Check(dUdpOff.Action == RouteAction.Block && dUdpOff.Reason == "GlobalDefaultUnsupportedTransport",
        $"Global Proxy with AllowUdp=false must fail-closed on UDP, got {dUdpOff}.");

    // 4. SQLite PolicyStore persists and restores DefaultRoute cleanly
    var tmpDb = Path.Combine(Path.GetTempPath(), $"approute-global-{Guid.NewGuid():N}.db");
    try
    {
        var store = new PolicyStore(tmpDb);
        await store.InitializeAsync();
        await store.SavePendingAsync(globalProxyPolicyDef);
        await store.MarkAppliedAsync(globalProxyPolicyDef.Generation);

        var reopened = new PolicyStore(tmpDb);
        await reopened.InitializeAsync();
        var restored = await reopened.LoadAppliedAsync();
        Check(restored?.DefaultRoute is { Action: RouteAction.Proxy } def &&
              def.ProxyId == proxyA &&
              def.AllowUdp &&
              def.FallbackProxyIds is { Count: 1 } &&
              def.FallbackProxyIds[0] == proxyB,
            "PolicyStore failed to round-trip DefaultRoute.");
    }
    finally
    {
        if (File.Exists(tmpDb)) File.Delete(tmpDb);
    }

    // 5. IpHelperNative.ResolveListeningTcpPids discovers our own local loopback listener PID for auto-bypass
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    try
    {
        var listenPort = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        var pids = IpHelperNative.ResolveListeningTcpPids([listenPort]);
        Check(pids.Contains((uint)Environment.ProcessId),
            $"ResolveListeningTcpPids failed to detect local listener PID {Environment.ProcessId} on port {listenPort}.");
    }
    finally
    {
        listener.Stop();
    }
}

static Task WintunNatIcmpForwardAndReplyAsync()
{
    var tunV4 = IPAddress.Parse("172.19.0.1");
    var peerV4 = IPAddress.Parse("172.19.0.2");
    var tunV6 = IPAddress.Parse("fdfe:dcba:9876::1");
    var peerV6 = IPAddress.Parse("fdfe:dcba:9876::2");
    var nat = new PacketNatEngine(tunV4, peerV4, tunV6, peerV6, 40001, 40002);
    var rstBuf = new byte[64];
    PacketPolicyEvaluator unusedEval = (_, _, _, _, _, _) =>
        throw new InvalidOperationException("ICMP should not invoke TCP/UDP policy evaluator.");

    // 1. IPv4 ICMP Echo Request -> PacketAction.ForwardIcmp with TTL & DF preserved
    var targetV4 = IPAddress.Parse("1.1.1.1");
    var v4EchoReq = new byte[20 + 8 + 8];
    v4EchoReq[0] = 0x45;
    BinaryPrimitives.WriteUInt16BigEndian(v4EchoReq.AsSpan(2, 2), (ushort)v4EchoReq.Length);
    v4EchoReq[6] = 0x40; // DF
    v4EchoReq[8] = 15;   // TTL (e.g. tracert hop)
    v4EchoReq[9] = 1;    // ICMP
    tunV4.GetAddressBytes().CopyTo(v4EchoReq, 12);
    targetV4.GetAddressBytes().CopyTo(v4EchoReq, 16);
    v4EchoReq[20] = 8;   // Echo Request
    v4EchoReq[21] = 0;
    BinaryPrimitives.WriteUInt16BigEndian(v4EchoReq.AsSpan(24, 2), 0x1234);
    BinaryPrimitives.WriteUInt16BigEndian(v4EchoReq.AsSpan(26, 2), 0x0007);
    "ABCDEFGH"u8.CopyTo(v4EchoReq.AsSpan(28, 8));
    BinaryPrimitives.WriteUInt16BigEndian(v4EchoReq.AsSpan(22, 2), PacketNatEngine.ComputeChecksum(v4EchoReq.AsSpan(20)));
    BinaryPrimitives.WriteUInt16BigEndian(v4EchoReq.AsSpan(10, 2), PacketNatEngine.ComputeChecksum(v4EchoReq.AsSpan(0, 20)));

    var actV4 = nat.ProcessPacket(v4EchoReq, unusedEval, rstBuf, out _, out _, out var icmpV4);
    Check(actV4 == PacketAction.ForwardIcmp && !icmpV4.IsIpv6 && icmpV4.DestinationAddress.Equals(targetV4) &&
          icmpV4.Ttl == 15 && icmpV4.DontFragment && icmpV4.IcmpOffset == 20 && icmpV4.IcmpLength == 16,
        $"Unexpected IPv4 ICMP forward result: {actV4}, dst={icmpV4.DestinationAddress}, ttl={icmpV4.Ttl}.");

    // 2. IPv4 multicast & non-Echo ICMP must be dropped
    var v4Multicast = (byte[])v4EchoReq.Clone();
    IPAddress.Parse("224.0.0.1").GetAddressBytes().CopyTo(v4Multicast, 16);
    Check(nat.ProcessPacket(v4Multicast, unusedEval, rstBuf, out _, out _, out _) == PacketAction.Drop,
        "IPv4 multicast ICMP must be dropped.");
    var v4NonEcho = (byte[])v4EchoReq.Clone();
    v4NonEcho[20] = 13; // Timestamp request
    Check(nat.ProcessPacket(v4NonEcho, unusedEval, rstBuf, out _, out _, out _) == PacketAction.Drop,
        "Non-Echo ICMPv4 must be dropped.");

    // 3. IPv4 Echo Reply matching & BuildIcmpReplyPacket checksum verification
    var rawReplyV4 = new byte[20 + 16];
    rawReplyV4[0] = 0x45;
    BinaryPrimitives.WriteUInt16BigEndian(rawReplyV4.AsSpan(2, 2), (ushort)rawReplyV4.Length);
    rawReplyV4[8] = 57;
    rawReplyV4[9] = 1;
    targetV4.GetAddressBytes().CopyTo(rawReplyV4, 12);
    IPAddress.Parse("192.168.1.50").GetAddressBytes().CopyTo(rawReplyV4, 16);
    rawReplyV4[20] = 0; // Echo Reply
    BinaryPrimitives.WriteUInt16BigEndian(rawReplyV4.AsSpan(24, 2), 0x1234);
    BinaryPrimitives.WriteUInt16BigEndian(rawReplyV4.AsSpan(26, 2), 0x0007);
    "ABCDEFGH"u8.CopyTo(rawReplyV4.AsSpan(28, 8));

    Check(WintunTunnelEngine.TryMatchIcmpV4Reply(rawReplyV4, targetV4, 0x1234, 0x0007, out var rSrc, out var rTtl, out var rOff, out var rLen) &&
          rSrc.Equals(targetV4) && rTtl == 57 && rOff == 20 && rLen == 16,
        "TryMatchIcmpV4Reply failed to match valid Echo Reply.");
    Check(!WintunTunnelEngine.TryMatchIcmpV4Reply(rawReplyV4, targetV4, 0x1234, 0x0008, out _, out _, out _, out _),
        "TryMatchIcmpV4Reply must reject mismatched sequence.");

    var outBuf = new byte[256];
    var builtLen = nat.BuildIcmpReplyPacket(false, rSrc, rTtl, rawReplyV4.AsSpan(rOff, rLen), outBuf);
    Check(builtLen == 36, $"Expected 36-byte IPv4 ICMP reply, got {builtLen}.");
    Check(PacketNatEngine.ComputeChecksum(outBuf.AsSpan(0, 20)) == 0, "IPv4 reply header checksum invalid.");
    Check(PacketNatEngine.ComputeChecksum(outBuf.AsSpan(20, 16)) == 0, "ICMPv4 reply checksum invalid.");
    Check(new IPAddress(outBuf.AsSpan(12, 4)).Equals(targetV4) && new IPAddress(outBuf.AsSpan(16, 4)).Equals(tunV4),
        "IPv4 ICMP reply addressing mismatch.");

    // 4. IPv4 Time Exceeded (tracert hop) matching + embedded original source IP rewrite to TunnelIpv4
    var hopIp = IPAddress.Parse("10.0.0.1");
    var rawTimeEx = new byte[20 + 8 + 20 + 8];
    rawTimeEx[0] = 0x45;
    BinaryPrimitives.WriteUInt16BigEndian(rawTimeEx.AsSpan(2, 2), (ushort)rawTimeEx.Length);
    rawTimeEx[8] = 64;
    rawTimeEx[9] = 1;
    hopIp.GetAddressBytes().CopyTo(rawTimeEx, 12);
    IPAddress.Parse("192.168.1.50").GetAddressBytes().CopyTo(rawTimeEx, 16);
    rawTimeEx[20] = 11; // Time Exceeded
    rawTimeEx[21] = 0;
    // Embedded original IPv4 header + 8 bytes ICMP Echo Request
    rawTimeEx[28] = 0x45;
    BinaryPrimitives.WriteUInt16BigEndian(rawTimeEx.AsSpan(30, 2), 36);
    rawTimeEx[37] = 1;
    IPAddress.Parse("192.168.1.50").GetAddressBytes().CopyTo(rawTimeEx, 40); // physical NIC src
    targetV4.GetAddressBytes().CopyTo(rawTimeEx, 44);
    rawTimeEx[48] = 8; // original Echo Request
    BinaryPrimitives.WriteUInt16BigEndian(rawTimeEx.AsSpan(52, 2), 0x1234);
    BinaryPrimitives.WriteUInt16BigEndian(rawTimeEx.AsSpan(54, 2), 0x0007);

    Check(WintunTunnelEngine.TryMatchIcmpV4Reply(rawTimeEx, targetV4, 0x1234, 0x0007, out var hopSrc, out _, out var tOff, out var tLen) &&
          hopSrc.Equals(hopIp),
        "TryMatchIcmpV4Reply failed to match Time Exceeded.");
    var builtTeLen = nat.BuildIcmpReplyPacket(false, hopSrc, 64, rawTimeEx.AsSpan(tOff, tLen), outBuf);
    Check(builtTeLen == 56, $"Expected 56-byte Time Exceeded packet, got {builtTeLen}.");
    Check(new IPAddress(outBuf.AsSpan(20 + 8 + 12, 4)).Equals(tunV4),
        "Quoted IPv4 source inside Time Exceeded must be rewritten to TunnelIpv4.");
    Check(PacketNatEngine.ComputeChecksum(outBuf.AsSpan(28, 20)) == 0, "Quoted IPv4 header checksum invalid.");
    Check(PacketNatEngine.ComputeChecksum(outBuf.AsSpan(20, 36)) == 0, "Outer ICMPv4 Time Exceeded checksum invalid.");

    // 5. IPv6 ICMPv6 Echo Request -> PacketAction.ForwardIcmp, link-local dropped, Echo Reply built with valid checksum
    var targetV6 = IPAddress.Parse("2606:4700:4700::1111");
    var v6EchoReq = new byte[40 + 12];
    v6EchoReq[0] = 0x60;
    BinaryPrimitives.WriteUInt16BigEndian(v6EchoReq.AsSpan(4, 2), 12);
    v6EchoReq[6] = 58; // ICMPv6
    v6EchoReq[7] = 32;
    tunV6.GetAddressBytes().CopyTo(v6EchoReq, 8);
    targetV6.GetAddressBytes().CopyTo(v6EchoReq, 24);
    v6EchoReq[40] = 128; // Echo Request
    BinaryPrimitives.WriteUInt16BigEndian(v6EchoReq.AsSpan(44, 2), 0x5678);
    BinaryPrimitives.WriteUInt16BigEndian(v6EchoReq.AsSpan(46, 2), 0x0002);

    var actV6 = nat.ProcessPacket(v6EchoReq, unusedEval, rstBuf, out _, out _, out var icmpV6);
    Check(actV6 == PacketAction.ForwardIcmp && icmpV6.IsIpv6 && icmpV6.DestinationAddress.Equals(targetV6) &&
          icmpV6.Ttl == 32 && icmpV6.IcmpOffset == 40 && icmpV6.IcmpLength == 12,
        $"Unexpected IPv6 ICMP forward result: {actV6}.");

    var v6LinkLocal = (byte[])v6EchoReq.Clone();
    IPAddress.Parse("fe80::1").GetAddressBytes().CopyTo(v6LinkLocal, 24);
    Check(nat.ProcessPacket(v6LinkLocal, unusedEval, rstBuf, out _, out _, out _) == PacketAction.Drop,
        "IPv6 link-local ICMPv6 must be dropped.");

    var rawReplyV6 = new byte[12];
    rawReplyV6[0] = 129; // Echo Reply
    BinaryPrimitives.WriteUInt16BigEndian(rawReplyV6.AsSpan(4, 2), 0x5678);
    BinaryPrimitives.WriteUInt16BigEndian(rawReplyV6.AsSpan(6, 2), 0x0002);
    Check(WintunTunnelEngine.TryMatchIcmpV6Reply(rawReplyV6, targetV6, targetV6, 0x5678, 0x0002),
        "TryMatchIcmpV6Reply failed to match valid IPv6 Echo Reply.");
    var builtV6Len = nat.BuildIcmpReplyPacket(true, targetV6, 64, rawReplyV6, outBuf);
    Check(builtV6Len == 52, $"Expected 52-byte IPv6 ICMP reply, got {builtV6Len}.");
    Check(PacketNatEngine.ComputeIpv6L4Checksum(outBuf.AsSpan(8, 16), outBuf.AsSpan(24, 16), 58, outBuf.AsSpan(40, 12)) == 0,
        "ICMPv6 reply checksum invalid.");

    return Task.CompletedTask;
}

static async Task DomainFilterModeIncludeAndExcludeAsync()
{
    var proxyId = Guid.NewGuid();
    var proxy = new ProxyDefinition(proxyId, "FR1", ProxyProtocol.Socks5, "127.0.0.1", 7001, false);
    var chrome = new ProcessIdentity(200, 2000, @"C:\Program Files\Google\Chrome\Application\chrome.exe", null);

    // 1. IncludeOnly (whitelist): ONLY youtube.com goes Proxy; ya.ru and raw IP (null domain) go SystemDefault.
    var includePolicy = PolicyCompiler.Compile(new PolicyDefinition(
        1,
        [new RuleDefinition(Guid.NewGuid(), 10, chrome.ExecutablePath, true, RouteAction.Proxy, proxyId,
            DestinationDomains: ["youtube.com", "*.youtube.com"], DomainFilterMode: DomainFilterMode.IncludeOnly)],
        [proxy]));

    var incYt = includePolicy.Evaluate(new ConnectionRequest(chrome, [], IPAddress.Parse("142.250.74.206"), 443, TransportProtocol.Tcp, "www.youtube.com"));
    Check(incYt.Action == RouteAction.Proxy && incYt.ProxyId == proxyId, $"IncludeOnly should proxy www.youtube.com, got {incYt}.");
    var incYa = includePolicy.Evaluate(new ConnectionRequest(chrome, [], IPAddress.Parse("77.88.55.242"), 443, TransportProtocol.Tcp, "ya.ru"));
    Check(incYa.Action == RouteAction.SystemDefault, $"IncludeOnly should skip ya.ru, got {incYa}.");
    var incNull = includePolicy.Evaluate(new ConnectionRequest(chrome, [], IPAddress.Parse("1.1.1.1"), 443, TransportProtocol.Tcp, null));
    Check(incNull.Action == RouteAction.SystemDefault, $"IncludeOnly should skip unknown/null domain, got {incNull}.");

    // 2. Exclude (all except listed): *.ru & gosuslugi.ru skip rule (Direct/SystemDefault); youtube.com and raw IP go Proxy!
    var excludePolicyDef = new PolicyDefinition(
        2,
        [new RuleDefinition(Guid.NewGuid(), 10, chrome.ExecutablePath, true, RouteAction.Proxy, proxyId,
            DestinationDomains: ["*.ru", "gosuslugi.ru"], DomainFilterMode: DomainFilterMode.Exclude)],
        [proxy]);
    var excludePolicy = PolicyCompiler.Compile(excludePolicyDef);

    var excGosu = excludePolicy.Evaluate(new ConnectionRequest(chrome, [], IPAddress.Parse("109.207.1.1"), 443, TransportProtocol.Tcp, "gosuslugi.ru"));
    Check(excGosu.Action == RouteAction.SystemDefault, $"Exclude should skip gosuslugi.ru, got {excGosu}.");
    var excSub = excludePolicy.Evaluate(new ConnectionRequest(chrome, [], IPAddress.Parse("77.88.55.242"), 443, TransportProtocol.Tcp, "mail.ya.ru"));
    Check(excSub.Action == RouteAction.SystemDefault, $"Exclude should skip *.ru subdomain mail.ya.ru, got {excSub}.");
    var excYt = excludePolicy.Evaluate(new ConnectionRequest(chrome, [], IPAddress.Parse("142.250.74.206"), 443, TransportProtocol.Tcp, "www.youtube.com"));
    Check(excYt.Action == RouteAction.Proxy && excYt.ProxyId == proxyId, $"Exclude should proxy non-excluded www.youtube.com, got {excYt}.");
    var excNull = excludePolicy.Evaluate(new ConnectionRequest(chrome, [], IPAddress.Parse("1.1.1.1"), 443, TransportProtocol.Tcp, null));
    Check(excNull.Action == RouteAction.Proxy && excNull.ProxyId == proxyId, $"Exclude should proxy raw-IP/non-TLS traffic, got {excNull}.");

    // 3. SQLite PolicyStore persists DomainFilterMode.Exclude cleanly
    var tmpDb = Path.Combine(Path.GetTempPath(), $"approute-dommode-{Guid.NewGuid():N}.db");
    try
    {
        var store = new PolicyStore(tmpDb);
        await store.InitializeAsync();
        await store.SavePendingAsync(excludePolicyDef);
        await store.MarkAppliedAsync(excludePolicyDef.Generation);

        var reopened = new PolicyStore(tmpDb);
        await reopened.InitializeAsync();
        var restored = await reopened.LoadAppliedAsync();
        Check(restored is not null && restored.Rules.Count == 1 && restored.Rules[0].DomainFilterMode == DomainFilterMode.Exclude,
            "PolicyStore failed to round-trip DomainFilterMode.Exclude.");
    }
    finally
    {
        if (File.Exists(tmpDb)) File.Delete(tmpDb);
    }
}

static Task TrafficTelemetryPersistenceAndRolloverAsync()
{
    var proxyId = Guid.NewGuid();
    var todayStr = DateTime.Now.ToString("yyyy-MM-dd");
    var yesterdayStr = DateTime.Now.AddDays(-1).ToString("yyyy-MM-dd");

    var sameDayJson = JsonSerializer.Serialize(new
    {
        DateKey = todayStr,
        Routes = new object[]
        {
            new { RouteKey = "DIRECT", TodaySent = 1000L, TodayReceived = 4000L, AllTimeSent = 5000L, AllTimeReceived = 20000L },
            new { RouteKey = proxyId.ToString("D"), TodaySent = 2000L, TodayReceived = 8000L, AllTimeSent = 12000L, AllTimeReceived = 48000L }
        },
        Apps = new object[]
        {
            new
            {
                ProcessName = "chrome.exe",
                ExecutablePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                LastRouteName = "RU1-FR1",
                TodaySent = 2000L,
                TodayReceived = 8000L,
                TodayProxied = 10000L,
                TodayDirect = 0L,
                AllTimeSent = 12000L,
                AllTimeReceived = 48000L,
                AllTimeProxied = 55000L,
                AllTimeDirect = 5000L
            }
        }
    });

    var engine = new WintunTunnelEngine();
    engine.LoadTrafficState(sameDayJson);
    var snap = engine.GetTrafficSnapshot();

    Check(snap.TotalBytesSent == 3000 && snap.TotalBytesReceived == 12000, $"Same-day totals mismatch: sent={snap.TotalBytesSent}, recv={snap.TotalBytesReceived}");
    Check(snap.AllTimeTotalSent == 17000 && snap.AllTimeTotalReceived == 68000, $"All-time totals mismatch: sent={snap.AllTimeTotalSent}, recv={snap.AllTimeTotalReceived}");
    Check(snap.TopApps.Count == 1 && snap.TopApps[0].ProcessName == "chrome.exe" && snap.TopApps[0].LastRouteName == "RU1-FR1", "App bucket not restored.");
    Check(snap.TopApps[0].AllTimeProxiedBytes == 55000 && snap.TopApps[0].AllTimeDirectBytes == 5000, "App all-time split mismatch.");

    // Export and reload into fresh engine
    var exported = engine.ExportTrafficStateJson();
    Check(!string.IsNullOrWhiteSpace(exported), "ExportTrafficStateJson returned empty.");
    var engine2 = new WintunTunnelEngine();
    engine2.LoadTrafficState(exported);
    var snap2 = engine2.GetTrafficSnapshot();
    Check(snap2.TotalBytesReceived == 12000 && snap2.AllTimeTotalReceived == 68000, "Export -> Load round-trip mismatch.");

    // Yesterday's snapshot must zero Today while preserving All-Time!
    var rolloverJson = sameDayJson.Replace(todayStr, yesterdayStr, StringComparison.Ordinal);
    var engine3 = new WintunTunnelEngine();
    engine3.LoadTrafficState(rolloverJson);
    var snap3 = engine3.GetTrafficSnapshot();
    Check(snap3.TotalBytesSent == 0 && snap3.TotalBytesReceived == 0, $"Expected zero Today totals after day rollover, got {snap3.TotalBytesSent}/{snap3.TotalBytesReceived}.");
    Check(snap3.AllTimeTotalSent == 17000 && snap3.AllTimeTotalReceived == 68000, "Day rollover must preserve All-Time totals.");
    Check(snap3.TopApps.Count == 1 && snap3.TopApps[0].BytesReceived == 0 && snap3.TopApps[0].AllTimeBytesReceived == 48000, "App day rollover mismatch.");

    // ResetTrafficStats must clear both Today and All-Time
    engine2.ResetTrafficStats();
    var snapReset = engine2.GetTrafficSnapshot();
    Check(snapReset.TotalBytesReceived == 0 && snapReset.AllTimeTotalReceived == 0 && snapReset.TopApps.Count == 0, "ResetTrafficStats did not clear all counters.");

    return Task.CompletedTask;
}

sealed class FakeAdapterDnsBackend(params AdapterDnsState[] initial) : IAdapterDnsBackend
{
    private readonly Dictionary<string, AdapterDnsState> adapters = initial.ToDictionary(a => a.InterfaceGuid, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<AdapterDnsState> GetActiveAdapters() => adapters.Values.ToArray();
    public AdapterDnsState? GetAdapterState(string interfaceGuid) => adapters.GetValueOrDefault(interfaceGuid);

    public void ApplyLoopbackDns(AdapterDnsState adapter, bool setIpv4, bool setIpv6)
    {
        adapters[adapter.InterfaceGuid] = adapter with
        {
            Ipv4IsDhcp = setIpv4 ? false : adapter.Ipv4IsDhcp,
            Ipv4Servers = setIpv4 ? ["127.0.0.1"] : adapter.Ipv4Servers,
            Ipv6IsDhcp = setIpv6 ? false : adapter.Ipv6IsDhcp,
            Ipv6Servers = setIpv6 ? ["::1"] : adapter.Ipv6Servers
        };
    }

    public void RestoreDns(AdapterDnsSnapshot snapshot, bool restoreIpv4, bool restoreIpv6)
    {
        var cur = adapters[snapshot.InterfaceGuid];
        adapters[snapshot.InterfaceGuid] = cur with
        {
            Ipv4IsDhcp = restoreIpv4 ? snapshot.Ipv4WasDhcp : cur.Ipv4IsDhcp,
            Ipv4Servers = restoreIpv4 ? snapshot.Ipv4OriginalServers : cur.Ipv4Servers,
            Ipv6IsDhcp = restoreIpv6 ? snapshot.Ipv6WasDhcp : cur.Ipv6IsDhcp,
            Ipv6Servers = restoreIpv6 ? snapshot.Ipv6OriginalServers : cur.Ipv6Servers
        };
    }

    public void SetCustom(string guid, bool v4Dhcp, string[] v4, bool v6Dhcp, string[] v6)
    {
        var cur = adapters[guid];
        adapters[guid] = cur with { Ipv4IsDhcp = v4Dhcp, Ipv4Servers = v4, Ipv6IsDhcp = v6Dhcp, Ipv6Servers = v6 };
    }

    public void FlushOsDnsCache() { }
}
