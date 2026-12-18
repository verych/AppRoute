using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Proxy;

public enum ProxyDiscoverySource
{
    Localhost = 1,
    Lan = 2
}

public sealed record DiscoveredProxy(
    string Host,
    ushort Port,
    ProxyProtocol Protocol,
    ProxyDiscoverySource Source,
    long LatencyMs,
    string? OwnerInfo,
    DateTimeOffset DiscoveredUtc);

public sealed record DiscoveryProgress(int Completed, int Total, int FoundCount, string Stage);

public static class ProxyDiscovery
{
    public static readonly ushort[] DefaultLanPorts =
    [
        1080, 1081, 2080, 3128, 7890, 7891, 8080, 8118, 8888, 9050, 10808, 10809
    ];

    private static readonly HashSet<ushort> SkippedLocalhostPorts =
    [
        53, 135, 139, 445, 5040
    ];

    public static async Task<(ProxyProtocol Protocol, long LatencyMs)?> ProbeNoAuthProxyAsync(
        string host,
        ushort port,
        int connectTimeoutMs = 450,
        int handshakeTimeoutMs = 1200,
        string httpProbeTarget = "1.1.1.1:443",
        CancellationToken ct = default)
    {
        if (!IPAddress.TryParse(host, out var ip))
            return null;

        // 1. Probe SOCKS5 no-auth (RFC 1928: 0x05 0x01 0x00 -> 0x05 0x00).
        var socks = await ProbeSocks5NoAuthAsync(ip, port, connectTimeoutMs, handshakeTimeoutMs, ct);
        if (socks.Outcome == SocksProbeOutcome.NoAuthOk)
            return (ProxyProtocol.Socks5, socks.LatencyMs);
        if (socks.Outcome == SocksProbeOutcome.AuthRequired || socks.Outcome == SocksProbeOutcome.ConnectFailed)
            return null;

        // 2. Probe HTTP CONNECT no-auth (HTTP/1.x 200 -> open; 407 -> auth required).
        var http = await ProbeHttpConnectNoAuthAsync(ip, port, connectTimeoutMs, handshakeTimeoutMs, httpProbeTarget, ct);
        if (http.HasValue)
            return (ProxyProtocol.HttpConnect, http.Value);

        return null;
    }

    public static async Task<IReadOnlyList<DiscoveredProxy>> DiscoverLocalhostAsync(
        Action<DiscoveredProxy>? onFound = null,
        Action<DiscoveryProgress>? onProgress = null,
        int connectTimeoutMs = 350,
        int handshakeTimeoutMs = 1000,
        CancellationToken ct = default)
    {
        var listeners = GetLocalhostListeners();
        var results = new ConcurrentBag<DiscoveredProxy>();
        var total = listeners.Count;
        var completed = 0;
        var foundCount = 0;

        onProgress?.Invoke(new DiscoveryProgress(0, total, 0, "Localhost"));
        if (total == 0)
            return [];

        using var sem = new SemaphoreSlim(16);
        var tasks = listeners.Select(async item =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var probe = await ProbeNoAuthProxyAsync(
                    item.Host,
                    item.Port,
                    connectTimeoutMs,
                    handshakeTimeoutMs,
                    ct: ct);
                if (probe.HasValue)
                {
                    var found = new DiscoveredProxy(
                        item.Host,
                        item.Port,
                        probe.Value.Protocol,
                        ProxyDiscoverySource.Localhost,
                        probe.Value.LatencyMs,
                        item.OwnerInfo,
                        DateTimeOffset.UtcNow);
                    results.Add(found);
                    Interlocked.Increment(ref foundCount);
                    onFound?.Invoke(found);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Ignore individual port probe errors.
            }
            finally
            {
                var done = Interlocked.Increment(ref completed);
                onProgress?.Invoke(new DiscoveryProgress(done, total, Volatile.Read(ref foundCount), "Localhost"));
                sem.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks);
        return results
            .OrderBy(static p => p.Port)
            .ThenBy(static p => p.Host, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static async Task<IReadOnlyList<DiscoveredProxy>> DiscoverLanAsync(
        IReadOnlyList<ushort>? ports = null,
        Action<DiscoveredProxy>? onFound = null,
        Action<DiscoveryProgress>? onProgress = null,
        int connectTimeoutMs = 350,
        int handshakeTimeoutMs = 1000,
        int maxConcurrency = 48,
        CancellationToken ct = default)
    {
        var targetPorts = (ports is { Count: > 0 } ? ports : DefaultLanPorts)
            .Where(static p => p > 0)
            .Distinct()
            .ToArray();

        var hosts = GetCandidateLanHosts();
        var targets = new List<(string Host, ushort Port)>(hosts.Count * targetPorts.Length);
        foreach (var host in hosts)
        {
            foreach (var port in targetPorts)
                targets.Add((host, port));
        }

        var total = targets.Count;
        var completed = 0;
        var foundCount = 0;
        var results = new ConcurrentBag<DiscoveredProxy>();

        onProgress?.Invoke(new DiscoveryProgress(0, total, 0, "LAN"));
        if (total == 0)
            return [];

        using var sem = new SemaphoreSlim(Math.Clamp(maxConcurrency, 4, 128));
        var tasks = targets.Select(async target =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var probe = await ProbeNoAuthProxyAsync(
                    target.Host,
                    target.Port,
                    connectTimeoutMs,
                    handshakeTimeoutMs,
                    ct: ct);
                if (probe.HasValue)
                {
                    var hostName = await TryResolveHostNameAsync(target.Host, ct);
                    var found = new DiscoveredProxy(
                        target.Host,
                        target.Port,
                        probe.Value.Protocol,
                        ProxyDiscoverySource.Lan,
                        probe.Value.LatencyMs,
                        hostName ?? "LAN device",
                        DateTimeOffset.UtcNow);
                    results.Add(found);
                    Interlocked.Increment(ref foundCount);
                    onFound?.Invoke(found);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Ignore unreachable hosts/ports.
            }
            finally
            {
                var done = Interlocked.Increment(ref completed);
                if (done == total || done % 16 == 0)
                    onProgress?.Invoke(new DiscoveryProgress(done, total, Volatile.Read(ref foundCount), "LAN"));
                sem.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks);
        return results
            .OrderBy(static p => p.Host, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static p => p.Port)
            .ToArray();
    }

    public static ushort[] ParsePortList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [.. DefaultLanPorts];

        var parsed = text
            .Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static s => ushort.TryParse(s, out var p) && p > 0 ? (ushort?)p : null)
            .Where(static p => p.HasValue)
            .Select(static p => p!.Value)
            .Distinct()
            .ToArray();
        return parsed.Length > 0 ? parsed : [.. DefaultLanPorts];
    }

    public static IReadOnlyList<DiscoveredProxy> LoadCache(string path)
    {
        try
        {
            if (!File.Exists(path)) return [];
            var json = File.ReadAllText(path);
            var list = JsonSerializer.Deserialize<List<DiscoveredProxy>>(json);
            return list ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static readonly object CacheSaveGate = new();

    public static void SaveCache(string path, IEnumerable<DiscoveredProxy> items)
    {
        try
        {
            lock (CacheSaveGate)
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var json = JsonSerializer.Serialize(items.ToArray(), new JsonSerializerOptions { WriteIndented = true });
                var tmpPath = path + ".tmp";
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, path, overwrite: true);
            }
        }
        catch
        {
            // Cache persistence is best-effort.
        }
    }

    private enum SocksProbeOutcome
    {
        ConnectFailed,
        NotSocks5,
        AuthRequired,
        NoAuthOk
    }

    private static async Task<(SocksProbeOutcome Outcome, long LatencyMs)> ProbeSocks5NoAuthAsync(
        IPAddress ip,
        ushort port,
        int connectTimeoutMs,
        int handshakeTimeoutMs,
        CancellationToken ct)
    {
        using var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        var sw = Stopwatch.StartNew();
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(connectTimeoutMs);
            await socket.ConnectAsync(new IPEndPoint(ip, port), connectCts.Token);
        }
        catch
        {
            return (SocksProbeOutcome.ConnectFailed, 0);
        }

        try
        {
            using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hsCts.CancelAfter(handshakeTimeoutMs);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, hsCts.Token);
            var reply = new byte[2];
            var read = 0;
            while (read < 2)
            {
                var n = await stream.ReadAsync(reply.AsMemory(read, 2 - read), hsCts.Token);
                if (n == 0)
                    return (SocksProbeOutcome.NotSocks5, 0);
                read += n;
            }
            sw.Stop();
            if (reply[0] != 0x05)
                return (SocksProbeOutcome.NotSocks5, 0);
            return reply[1] == 0x00
                ? (SocksProbeOutcome.NoAuthOk, Math.Max(1, sw.ElapsedMilliseconds))
                : (SocksProbeOutcome.AuthRequired, 0);
        }
        catch
        {
            return (SocksProbeOutcome.NotSocks5, 0);
        }
    }

    private static async Task<long?> ProbeHttpConnectNoAuthAsync(
        IPAddress ip,
        ushort port,
        int connectTimeoutMs,
        int handshakeTimeoutMs,
        string httpProbeTarget,
        CancellationToken ct)
    {
        using var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        var sw = Stopwatch.StartNew();
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(connectTimeoutMs);
            await socket.ConnectAsync(new IPEndPoint(ip, port), connectCts.Token);
        }
        catch
        {
            return null;
        }

        try
        {
            using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hsCts.CancelAfter(handshakeTimeoutMs);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            var reqBytes = Encoding.ASCII.GetBytes(
                $"CONNECT {httpProbeTarget} HTTP/1.1\r\nHost: {httpProbeTarget}\r\nProxy-Connection: keep-alive\r\n\r\n");
            await stream.WriteAsync(reqBytes, hsCts.Token);

            var buf = new byte[512];
            var total = 0;
            while (total < buf.Length)
            {
                var n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), hsCts.Token);
                if (n == 0) break;
                total += n;
                var span = buf.AsSpan(0, total);
                var lineEnd = span.IndexOf("\r\n"u8);
                if (lineEnd >= 0)
                {
                    var statusLine = Encoding.ASCII.GetString(buf, 0, lineEnd);
                    sw.Stop();
                    if (statusLine.StartsWith("HTTP/1.", StringComparison.OrdinalIgnoreCase))
                    {
                        var parts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && parts[1] == "200")
                            return Math.Max(1, sw.ElapsedMilliseconds);
                    }
                    return null;
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> TryResolveHostNameAsync(string ipText, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(350);
            var task = Dns.GetHostEntryAsync(ipText);
            var completed = await Task.WhenAny(task, Task.Delay(Timeout.Infinite, cts.Token));
            if (completed == task && task.IsCompletedSuccessfully &&
                !string.IsNullOrWhiteSpace(task.Result.HostName) &&
                !string.Equals(task.Result.HostName, ipText, StringComparison.OrdinalIgnoreCase))
            {
                return task.Result.HostName;
            }
        }
        catch
        {
            // Reverse DNS is best-effort.
        }
        return null;
    }

    private sealed record LocalListenerCandidate(string Host, ushort Port, string? OwnerInfo);

    private static List<LocalListenerCandidate> GetLocalhostListeners()
    {
        var selfPid = Environment.ProcessId;
        var byPort = new Dictionary<ushort, (string Host, int Pid)>();

        foreach (var entry in EnumerateIpv4TcpListenersWithPid())
        {
            if (entry.Pid == selfPid) continue;
            if (SkippedLocalhostPorts.Contains(entry.Port)) continue;
            var isLoopbackOrAny = IPAddress.IsLoopback(entry.Address) || entry.Address.Equals(IPAddress.Any);
            if (!isLoopbackOrAny) continue;

            if (!byPort.ContainsKey(entry.Port) || IPAddress.IsLoopback(entry.Address))
                byPort[entry.Port] = ("127.0.0.1", entry.Pid);
        }

        // Fallback if P/Invoke table returned nothing.
        if (byPort.Count == 0)
        {
            try
            {
                foreach (var ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                {
                    if (ep.Port <= 0 || ep.Port > 65535) continue;
                    var port = (ushort)ep.Port;
                    if (SkippedLocalhostPorts.Contains(port)) continue;
                    if (ep.AddressFamily == AddressFamily.InterNetwork &&
                        (IPAddress.IsLoopback(ep.Address) || ep.Address.Equals(IPAddress.Any)))
                    {
                        byPort.TryAdd(port, ("127.0.0.1", 0));
                    }
                }
            }
            catch { }
        }

        var pidNameCache = new Dictionary<int, string?>();
        var list = new List<LocalListenerCandidate>(byPort.Count);
        foreach (var (port, info) in byPort.OrderBy(static kv => kv.Key))
        {
            string? owner = null;
            if (info.Pid > 0)
            {
                if (!pidNameCache.TryGetValue(info.Pid, out owner))
                {
                    try
                    {
                        using var proc = Process.GetProcessById(info.Pid);
                        owner = proc.ProcessName;
                    }
                    catch
                    {
                        owner = $"PID {info.Pid}";
                    }
                    pidNameCache[info.Pid] = owner;
                }
            }

            if (string.Equals(owner, "AppRoute.Service", StringComparison.OrdinalIgnoreCase))
                continue;

            list.Add(new LocalListenerCandidate(info.Host, port, owner));
        }

        return list;
    }

    private static List<string> GetCandidateLanHosts()
    {
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var localIps = new HashSet<uint>();
        var subnetBases = new List<uint>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var desc = $"{nic.Name} {nic.Description}";
                if (IsLikelyVpnOrVirtualAdapter(desc)) continue;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var bytes = ua.Address.GetAddressBytes();
                    if (bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254)) continue;

                    var ipVal = BinaryPrimitives.ReadUInt32BigEndian(bytes);
                    localIps.Add(ipVal);
                    var net24 = ipVal & 0xFFFFFF00u;
                    if (!subnetBases.Contains(net24))
                        subnetBases.Add(net24);
                }
            }
        }
        catch
        {
            return ordered;
        }

        if (subnetBases.Count == 0)
            return ordered;

        // 1. Prioritize live ARP neighbors first so real devices show up almost immediately.
        foreach (var arpIp in EnumerateArpIpv4Neighbors())
        {
            if (localIps.Contains(arpIp)) continue;
            var net24 = arpIp & 0xFFFFFF00u;
            if (!subnetBases.Contains(net24)) continue;
            var hostPart = arpIp & 0xFFu;
            if (hostPart is 0 or 255) continue;

            var text = UintToIpv4String(arpIp);
            if (seen.Add(text))
                ordered.Add(text);
        }

        // 2. Remaining /24 subnet addresses.
        foreach (var net24 in subnetBases)
        {
            for (uint host = 1; host <= 254; host++)
            {
                var candidate = net24 | host;
                if (localIps.Contains(candidate)) continue;
                var text = UintToIpv4String(candidate);
                if (seen.Add(text))
                    ordered.Add(text);
            }
        }

        return ordered;
    }

    private static bool IsLikelyVpnOrVirtualAdapter(string desc) =>
        desc.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
        desc.Contains("sing-tun", StringComparison.OrdinalIgnoreCase) ||
        desc.Contains("neko-tun", StringComparison.OrdinalIgnoreCase) ||
        desc.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
        desc.Contains("AppRoute", StringComparison.OrdinalIgnoreCase) ||
        desc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
        desc.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) ||
        desc.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase);

    private static string UintToIpv4String(uint ipBigEndian)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, ipBigEndian);
        return new IPAddress(b).ToString();
    }

    private static List<(IPAddress Address, ushort Port, int Pid)> EnumerateIpv4TcpListenersWithPid()
    {
        var result = new List<(IPAddress, ushort, int)>();
        if (!OperatingSystem.IsWindows())
            return result;

        try
        {
            var size = 0;
            _ = GetExtendedTcpTable(IntPtr.Zero, ref size, true, 2, 3, 0); // AF_INET=2, TCP_TABLE_OWNER_PID_LISTENER=3
            if (size <= 0) return result;

            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buffer, ref size, true, 2, 3, 0) != 0)
                    return result;

                var count = Marshal.ReadInt32(buffer);
                var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
                var rowPtr = IntPtr.Add(buffer, 4);
                for (var i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(IntPtr.Add(rowPtr, i * rowSize));
                    var port = (ushort)(((row.LocalPort & 0xFF) << 8) | ((row.LocalPort >> 8) & 0xFF));
                    if (port > 0)
                        result.Add((new IPAddress(row.LocalAddr), port, unchecked((int)row.OwningPid)));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            // Fallback handled by caller.
        }
        return result;
    }

    private static List<uint> EnumerateArpIpv4Neighbors()
    {
        var result = new List<uint>();
        if (!OperatingSystem.IsWindows())
            return result;

        try
        {
            var size = 0;
            _ = GetIpNetTable(IntPtr.Zero, ref size, false);
            if (size <= 0) return result;

            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetIpNetTable(buffer, ref size, false) != 0)
                    return result;

                var count = Marshal.ReadInt32(buffer);
                var rowSize = Marshal.SizeOf<MibIpNetRow>();
                var rowPtr = IntPtr.Add(buffer, 4);
                for (var i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<MibIpNetRow>(IntPtr.Add(rowPtr, i * rowSize));
                    // Type 3 = dynamic, 4 = static
                    if (row.Type is 3 or 4)
                    {
                        var bytes = BitConverter.GetBytes(row.Addr);
                        result.Add(BinaryPrimitives.ReadUInt32BigEndian(bytes));
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            // Best-effort.
        }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibIpNetRow
    {
        public uint Index;
        public uint PhysAddrLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public byte[] PhysAddr;
        public uint Addr;
        public uint Type;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetIpNetTable(
        IntPtr pIpNetTable,
        ref int pdwSize,
        bool bOrder);
}
