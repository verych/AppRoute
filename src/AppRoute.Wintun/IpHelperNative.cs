using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using AppRoute.Contracts;
using AppRoute.Proxy;

namespace AppRoute.Wintun;

public static unsafe class IpHelperNative
{
    public const ushort AfInet = 2;
    public const ushort AfInet6 = 23;
    private const uint ErrorInsufficientBuffer = 122;
    private const uint ErrorObjectAlreadyExists = 5010;
    private const uint ErrorNotFound = 1168;
    private const int TcpTableOwnerPidAll = 5;
    private const int UdpTableOwnerPid = 1;
    private const SocketOptionName IpUnicastIf = (SocketOptionName)31;
    private const SocketOptionName Ipv6UnicastIf = (SocketOptionName)31;

    public static uint LuidToIndex(ulong luid)
    {
        var err = ConvertInterfaceLuidToIndex(ref luid, out var index);
        if (err != 0)
            throw new Win32Exception(unchecked((int)err), $"ConvertInterfaceLuidToIndex failed ({err}).");
        return index;
    }

    public static void ConfigureInterface(ulong luid, ushort addressFamily, uint mtu, uint metric)
    {
        var row = new MibIpInterfaceRow();
        InitializeIpInterfaceEntry(ref row);
        row.Family = addressFamily;
        row.InterfaceLuid = luid;

        var getErr = GetIpInterfaceEntry(ref row);
        if (getErr != 0)
            throw new Win32Exception(unchecked((int)getErr), $"GetIpInterfaceEntry(AF={addressFamily}) failed ({getErr}).");

        row.SitePrefixLength = 0; // Required by SetIpInterfaceEntry for IPv4; safe to reset for IPv6.
        row.UseAutomaticMetric = 0;
        row.Metric = metric;
        row.NlMtu = mtu;
        row.DadTransmits = 0;
        if (addressFamily == AfInet6)
            row.RouterDiscoveryBehavior = 0; // RouterDiscoveryDisabled

        var setErr = SetIpInterfaceEntry(ref row);
        if (setErr != 0)
            throw new Win32Exception(unchecked((int)setErr), $"SetIpInterfaceEntry(AF={addressFamily}) failed ({setErr}).");
    }

    public static void AddUnicastAddress(ulong luid, IPAddress address, byte prefixLength)
    {
        var row = new MibUnicastIpAddressRow();
        InitializeUnicastIpAddressEntry(ref row);
        row.InterfaceLuid = luid;
        row.Address = SockAddrInet.FromIpAddress(address);
        row.OnLinkPrefixLength = prefixLength;
        row.DadState = 4; // IpDadStatePreferred

        var err = CreateUnicastIpAddressEntry(ref row);
        if (err is not (0 or ErrorObjectAlreadyExists))
            throw new Win32Exception(unchecked((int)err), $"CreateUnicastIpAddressEntry({address}/{prefixLength}) failed ({err}).");
    }

    public static void AddRoute(ulong luid, IPAddress destinationPrefix, byte prefixLength, IPAddress nextHop, uint metric)
    {
        var row = new MibIpForwardRow2();
        InitializeIpForwardEntry(ref row);
        row.InterfaceLuid = luid;
        row.DestinationPrefix = new IpAddressPrefix
        {
            Prefix = SockAddrInet.FromIpAddress(destinationPrefix),
            PrefixLength = prefixLength
        };
        row.NextHop = SockAddrInet.FromIpAddress(nextHop);
        row.Metric = metric;

        var err = CreateIpForwardEntry2(ref row);
        if (err is not (0 or ErrorObjectAlreadyExists))
            throw new Win32Exception(unchecked((int)err), $"CreateIpForwardEntry2({destinationPrefix}/{prefixLength}) failed ({err}).");
    }

    public static void DeleteRouteIgnoreMissing(ulong luid, IPAddress destinationPrefix, byte prefixLength, IPAddress nextHop)
    {
        var row = new MibIpForwardRow2();
        InitializeIpForwardEntry(ref row);
        row.InterfaceLuid = luid;
        row.DestinationPrefix = new IpAddressPrefix
        {
            Prefix = SockAddrInet.FromIpAddress(destinationPrefix),
            PrefixLength = prefixLength
        };
        row.NextHop = SockAddrInet.FromIpAddress(nextHop);
        var err = DeleteIpForwardEntry2(ref row);
        if (err is not (0 or ErrorNotFound))
        {
            // Ignore benign cleanup races when adapter is already tearing down.
        }
    }

    internal readonly struct RouteEntry(ulong interfaceLuid, uint interfaceIndex, byte prefixLength, uint metric, byte[] prefixBytes)
    {
        public ulong InterfaceLuid { get; } = interfaceLuid;
        public uint InterfaceIndex { get; } = interfaceIndex;
        public byte PrefixLength { get; } = prefixLength;
        public uint Metric { get; } = metric;
        public byte[] PrefixBytes { get; } = prefixBytes;
    }

    private sealed class RouteTableSnapshot
    {
        public readonly object Gate = new();
        public RouteEntry[]? Entries;
        public long Ticks;
    }

    private static readonly RouteTableSnapshot RouteV4Snapshot = new();
    private static readonly RouteTableSnapshot RouteV6Snapshot = new();
    private static readonly long RouteTableCacheTtlTicks = TimeSpan.FromSeconds(2).Ticks;

    public static void InvalidateRouteCache()
    {
        lock (RouteV4Snapshot.Gate) { RouteV4Snapshot.Entries = null; RouteV4Snapshot.Ticks = 0; }
        lock (RouteV6Snapshot.Gate) { RouteV6Snapshot.Entries = null; RouteV6Snapshot.Ticks = 0; }
    }

    // Dumping the whole route table per socket/datagram is too slow for the packet path, so the parsed
    // route table (~20-60 rows) is cached briefly and scanned in-memory with zero per-lookup allocations.
    public static uint? FindPhysicalInterfaceIndex(IPAddress destination, ulong excludeLuid)
    {
        if (destination.IsIPv4MappedToIPv6)
            destination = destination.MapToIPv4();

        var isIpv4 = destination.AddressFamily == AddressFamily.InterNetwork;
        var entries = GetCachedRouteTable(isIpv4 ? RouteV4Snapshot : RouteV6Snapshot, isIpv4 ? AfInet : AfInet6);
        if (entries is null || entries.Length == 0)
            return null;

        Span<byte> destBytes = stackalloc byte[16];
        if (!destination.TryWriteBytes(destBytes, out var written))
            return null;

        return MatchRouteTable(entries, destBytes.Slice(0, written), excludeLuid);
    }

    internal static uint? MatchRouteTable(ReadOnlySpan<RouteEntry> entries, ReadOnlySpan<byte> destBytes, ulong excludeLuid)
    {
        var bestPrefixLen = -1;
        var bestMetric = ulong.MaxValue;
        uint? bestIfIndex = null;

        for (var i = 0; i < entries.Length; i++)
        {
            ref readonly var row = ref entries[i];
            if (row.InterfaceLuid == excludeLuid || row.InterfaceIndex == 0)
                continue;
            if (!PrefixBytesMatch(destBytes, row.PrefixBytes, row.PrefixLength))
                continue;

            if (row.PrefixLength > bestPrefixLen || (row.PrefixLength == bestPrefixLen && row.Metric < bestMetric))
            {
                bestPrefixLen = row.PrefixLength;
                bestMetric = row.Metric;
                bestIfIndex = row.InterfaceIndex;
            }
        }

        return bestIfIndex;
    }

    private static RouteEntry[]? GetCachedRouteTable(RouteTableSnapshot snapshot, ushort family)
    {
        var now = DateTime.UtcNow.Ticks;
        lock (snapshot.Gate)
        {
            if (snapshot.Entries is not null && now - snapshot.Ticks < RouteTableCacheTtlTicks)
                return snapshot.Entries;
        }

        var loaded = LoadRouteTable(family);
        lock (snapshot.Gate)
        {
            snapshot.Entries = loaded;
            snapshot.Ticks = DateTime.UtcNow.Ticks;
            return loaded;
        }
    }

    private static RouteEntry[]? LoadRouteTable(ushort family)
    {
        var err = GetIpForwardTable2(family, out var tablePtr);
        if (err != 0 || tablePtr == IntPtr.Zero)
            return null;

        try
        {
            var numEntries = *(uint*)tablePtr;
            var rowSize = Marshal.SizeOf<MibIpForwardRow2>();
            // MIB_IPFORWARD_TABLE2 has 4-byte NumEntries + 4-byte padding before 8-byte aligned Table[0].
            var basePtr = IntPtr.Add(tablePtr, 8);
            var addrLen = family == AfInet ? 4 : 16;
            var maxBits = addrLen * 8;
            var list = new List<RouteEntry>((int)Math.Min(numEntries, 256));

            for (var i = 0; i < numEntries; i++)
            {
                var row = Marshal.PtrToStructure<MibIpForwardRow2>(IntPtr.Add(basePtr, i * rowSize));
                if (row.Loopback != 0 || row.InterfaceIndex == 0)
                    continue;
                if (row.DestinationPrefix.Prefix.Family != family || row.DestinationPrefix.PrefixLength > maxBits)
                    continue;

                var prefixBytes = new byte[addrLen];
                row.DestinationPrefix.Prefix.CopyAddressBytesTo(prefixBytes);
                list.Add(new RouteEntry(row.InterfaceLuid, row.InterfaceIndex, row.DestinationPrefix.PrefixLength, row.Metric, prefixBytes));
            }

            return list.ToArray();
        }
        finally
        {
            FreeMibTable(tablePtr);
        }
    }

    public static bool TryBindSocketToPhysicalInterface(Socket socket, IPAddress destination, ulong tunnelLuid)
    {
        uint unused = 0;
        return TryBindSocketToPhysicalInterface(socket, destination, tunnelLuid, ref unused);
    }

    public static bool TryBindSocketToPhysicalInterface(Socket socket, IPAddress destination, ulong tunnelLuid, ref uint lastBoundIfIndex)
    {
        if (destination.IsIPv4MappedToIPv6)
            destination = destination.MapToIPv4();
        if (IPAddress.IsLoopback(destination))
            return true;

        var ifIndex = FindPhysicalInterfaceIndex(destination, tunnelLuid);
        if (ifIndex is null or 0)
            return false;

        if (lastBoundIfIndex != ifIndex.Value)
        {
            ApplyUnicastInterfaceOption(socket, destination.AddressFamily, ifIndex.Value);
            lastBoundIfIndex = ifIndex.Value;
        }
        return true;
    }

    public static void BindSocketToPhysicalInterface(Socket socket, IPAddress destination, ulong tunnelLuid)
    {
        if (!TryBindSocketToPhysicalInterface(socket, destination, tunnelLuid))
            throw new SocketException((int)SocketError.NetworkUnreachable);
    }

    public static void BindSocketForProxy(Socket socket, IPAddress destination, ProxyDefinition proxy, ulong tunnelLuid)
    {
        if (destination.IsIPv4MappedToIPv6)
            destination = destination.MapToIPv4();
        if (IPAddress.IsLoopback(destination))
            return;

        if (!string.IsNullOrWhiteSpace(proxy.OutboundInterfaceId))
        {
            var resolved = ResolveAdapterIndexByIdOrName(proxy.OutboundInterfaceId, destination.AddressFamily);
            if (resolved is not null and > 0)
            {
                ApplyUnicastInterfaceOption(socket, destination.AddressFamily, resolved.Value);
                return;
            }
            if (proxy.StrictInterfaceBinding)
            {
                throw new ProxyConnectException(
                    ProxyError.InterfaceUnavailable,
                    $"Bound outbound interface '{proxy.OutboundInterfaceId}' is unavailable or down; direct fallback is blocked.");
            }
        }

        BindSocketToPhysicalInterface(socket, destination, tunnelLuid);
    }

    public static NetworkAdapterDto[] EnumerateAdapters()
    {
        var result = new List<NetworkAdapterDto>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            var props = nic.GetIPProperties();
            uint ifIndex = 0;
            try
            {
                if (nic.Supports(NetworkInterfaceComponent.IPv4))
                    ifIndex = checked((uint)props.GetIPv4Properties().Index);
                else if (nic.Supports(NetworkInterfaceComponent.IPv6))
                    ifIndex = checked((uint)props.GetIPv6Properties().Index);
            }
            catch { }

            var ips = props.UnicastAddresses
                .Select(static a => a.Address.ToString())
                .ToArray();

            result.Add(new NetworkAdapterDto(
                nic.Id,
                nic.Name,
                nic.Description,
                ifIndex,
                nic.OperationalStatus == OperationalStatus.Up,
                IsTunnelAdapter(nic),
                ips));
        }
        return result.OrderByDescending(static a => a.IsUp).ThenBy(static a => a.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static (bool Conflict, string? Detail) DetectForeignVpnConflict(ulong appRouteTunnelLuid)
    {
        try
        {
            var foreignTunnels = new Dictionary<uint, string>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    string.Equals(nic.Name, WintunTunnelEngine.DefaultAdapterName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!IsTunnelAdapter(nic)) continue;

                var props = nic.GetIPProperties();
                if (nic.Supports(NetworkInterfaceComponent.IPv4))
                {
                    try { foreignTunnels[checked((uint)props.GetIPv4Properties().Index)] = $"{nic.Name} ({nic.Description})"; }
                    catch { }
                }
                if (nic.Supports(NetworkInterfaceComponent.IPv6))
                {
                    try { foreignTunnels[checked((uint)props.GetIPv6Properties().Index)] = $"{nic.Name} ({nic.Description})"; }
                    catch { }
                }
            }

            if (foreignTunnels.Count == 0)
                return (false, null);

            foreach (var family in new[] { AfInet, AfInet6 })
            {
                if (GetIpForwardTable2(family, out var tablePtr) != 0 || tablePtr == IntPtr.Zero)
                    continue;
                try
                {
                    var count = *(uint*)tablePtr;
                    var rowSize = Marshal.SizeOf<MibIpForwardRow2>();
                    var basePtr = IntPtr.Add(tablePtr, 8);
                    for (var i = 0; i < count; i++)
                    {
                        var row = Marshal.PtrToStructure<MibIpForwardRow2>(IntPtr.Add(basePtr, i * rowSize));
                        if (row.InterfaceLuid == appRouteTunnelLuid || row.Loopback != 0)
                            continue;
                        if (row.DestinationPrefix.PrefixLength <= 1 &&
                            foreignTunnels.TryGetValue(row.InterfaceIndex, out var vpnName))
                        {
                            return (true, $"Competing default/split route (/{row.DestinationPrefix.PrefixLength}) detected on third-party tunnel '{vpnName}'. Configure Proxy OutboundInterfaceId + StrictInterfaceBinding to bypass it.");
                        }
                    }
                }
                finally
                {
                    FreeMibTable(tablePtr);
                }
            }
            return (false, null);
        }
        catch
        {
            return (false, null);
        }
    }

    private static uint? ResolveAdapterIndexByIdOrName(string idOrName, AddressFamily family)
    {
        var target = idOrName.Trim();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (!string.Equals(nic.Id, target, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(nic.Name, target, StringComparison.OrdinalIgnoreCase))
                continue;

            var props = nic.GetIPProperties();
            try
            {
                if (family == AddressFamily.InterNetwork && nic.Supports(NetworkInterfaceComponent.IPv4))
                    return checked((uint)props.GetIPv4Properties().Index);
                if (family == AddressFamily.InterNetworkV6 && nic.Supports(NetworkInterfaceComponent.IPv6))
                    return checked((uint)props.GetIPv6Properties().Index);
            }
            catch { }
        }
        return null;
    }

    private static bool IsTunnelAdapter(NetworkInterface nic)
    {
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
            return true;
        var text = $"{nic.Name} {nic.Description}";
        return text.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("OpenVPN", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("sing-tun", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Amnezia", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase);
    }

    private static void ApplyUnicastInterfaceOption(Socket socket, AddressFamily family, uint ifIndex)
    {
        if (family == AddressFamily.InterNetwork)
        {
            // Winsock2 IP_UNICAST_IF requires network byte order!
            var networkOrderIndex = IPAddress.HostToNetworkOrder(unchecked((int)ifIndex));
            socket.SetSocketOption(SocketOptionLevel.IP, IpUnicastIf, networkOrderIndex);
        }
        else if (family == AddressFamily.InterNetworkV6)
        {
            // Winsock2 IPV6_UNICAST_IF requires host byte order!
            socket.SetSocketOption(SocketOptionLevel.IPv6, Ipv6UnicastIf, unchecked((int)ifIndex));
        }
    }

    public static bool TryResolveTcpOwnerPid(
        bool isIpv6,
        ReadOnlySpan<byte> localAddr,
        ushort localPortHostOrder,
        ReadOnlySpan<byte> remoteAddr,
        ushort remotePortHostOrder,
        out uint pid)
    {
        if (!isIpv6)
        {
            if (TryLookupTcpV4(localAddr, localPortHostOrder, remoteAddr, remotePortHostOrder, out pid))
                return true;
            return false;
        }
        return TryLookupTcpV6(localAddr, localPortHostOrder, remoteAddr, remotePortHostOrder, out pid);
    }

    public static bool TryResolveUdpOwnerPid(
        bool isIpv6,
        ReadOnlySpan<byte> localAddr,
        ushort localPortHostOrder,
        out uint pid)
    {
        return isIpv6
            ? TryLookupUdpV6(localAddr, localPortHostOrder, out pid)
            : TryLookupUdpV4(localAddr, localPortHostOrder, out pid);
    }

    public static HashSet<uint> ResolveListeningTcpPids(IReadOnlyCollection<ushort> localPorts)
    {
        var pids = new HashSet<uint>();
        if (localPorts.Count == 0) return pids;

        var wantedMibPorts = new HashSet<uint>();
        foreach (var port in localPorts)
            wantedMibPorts.Add(PortHostToMib(port));

        lock (Tcp4Snapshot.Gate)
        {
            var buf = GetCachedSnapshotLocked(Tcp4Snapshot) ??
                      RefreshSnapshotLocked(Tcp4Snapshot, TcpV4RowSize,
                          (b, ref size) => GetExtendedTcpTable(b, ref size, false, AfInet, TcpTableOwnerPidAll, 0));
            if (buf is not null)
                CollectListeningPidsV4(buf, Tcp4Snapshot.ValidBytes, wantedMibPorts, pids);
        }

        lock (Tcp6Snapshot.Gate)
        {
            var buf = GetCachedSnapshotLocked(Tcp6Snapshot) ??
                      RefreshSnapshotLocked(Tcp6Snapshot, TcpV6RowSize,
                          (b, ref size) => GetExtendedTcpTable(b, ref size, false, AfInet6, TcpTableOwnerPidAll, 0));
            if (buf is not null)
                CollectListeningPidsV6(buf, Tcp6Snapshot.ValidBytes, wantedMibPorts, pids);
        }

        return pids;
    }

    private static void CollectListeningPidsV4(byte[] buffer, int validLength, HashSet<uint> wantedMibPorts, HashSet<uint> pids)
    {
        var limit = Math.Min(buffer.Length, validLength);
        if (limit < 4) return;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        for (var i = 0; i < count; i++)
        {
            var off = 4 + i * TcpV4RowSize;
            if (off + TcpV4RowSize > limit) break;
            var rowState = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off, 4));
            if (rowState != 2) continue; // MIB_TCP_STATE_LISTEN
            var rowLocalPort = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 8, 4)) & 0xFFFF;
            if (!wantedMibPorts.Contains(rowLocalPort)) continue;
            var rowPid = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 20, 4));
            if (rowPid is not (0 or 4)) pids.Add(rowPid);
        }
    }

    private static void CollectListeningPidsV6(byte[] buffer, int validLength, HashSet<uint> wantedMibPorts, HashSet<uint> pids)
    {
        var limit = Math.Min(buffer.Length, validLength);
        if (limit < 4) return;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        for (var i = 0; i < count; i++)
        {
            var off = 4 + i * TcpV6RowSize;
            if (off + TcpV6RowSize > limit) break;
            var rowState = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 48, 4));
            if (rowState != 2) continue; // MIB_TCP_STATE_LISTEN
            var rowLocalPort = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 20, 4)) & 0xFFFF;
            if (!wantedMibPorts.Contains(rowLocalPort)) continue;
            var rowPid = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 52, 4));
            if (rowPid is not (0 or 4)) pids.Add(rowPid);
        }
    }

    private const int TcpV4RowSize = 24;
    private const int TcpV6RowSize = 56;
    private const int UdpV4RowSize = 12;
    private const int UdpV6RowSize = 28;

    private static bool TryLookupTcpV4(
        ReadOnlySpan<byte> localAddr,
        ushort localPortHostOrder,
        ReadOnlySpan<byte> remoteAddr,
        ushort remotePortHostOrder,
        out uint pid)
    {
        lock (Tcp4Snapshot.Gate)
        {
            var cached = GetCachedSnapshotLocked(Tcp4Snapshot);
            if (cached is not null && MatchTcpV4(cached, Tcp4Snapshot.ValidBytes, localAddr, localPortHostOrder, remoteAddr, remotePortHostOrder, exactOnly: true, out pid))
                return true;
            var fresh = RefreshSnapshotLocked(Tcp4Snapshot, TcpV4RowSize,
                (buf, ref size) => GetExtendedTcpTable(buf, ref size, false, AfInet, TcpTableOwnerPidAll, 0));
            pid = 0;
            return fresh is not null && MatchTcpV4(fresh, Tcp4Snapshot.ValidBytes, localAddr, localPortHostOrder, remoteAddr, remotePortHostOrder, exactOnly: false, out pid);
        }
    }

    private static bool MatchTcpV4(
        byte[] buffer,
        int validLength,
        ReadOnlySpan<byte> localAddr,
        ushort localPortHostOrder,
        ReadOnlySpan<byte> remoteAddr,
        ushort remotePortHostOrder,
        bool exactOnly,
        out uint pid)
    {
        pid = 0;
        var limit = Math.Min(buffer.Length, validLength);
        if (limit < 4) return false;

        var count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        var wantLocalPort = PortHostToMib(localPortHostOrder);
        var wantRemotePort = PortHostToMib(remotePortHostOrder);
        var wantLocalAddr = BinaryPrimitives.ReadUInt32LittleEndian(localAddr);
        var wantRemoteAddr = BinaryPrimitives.ReadUInt32LittleEndian(remoteAddr);

        uint? portFallbackPid = null;
        for (var i = 0; i < count; i++)
        {
            var off = 4 + i * TcpV4RowSize;
            if (off + TcpV4RowSize > limit) break;

            var rowLocalPort = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 8, 4)) & 0xFFFF;
            if (rowLocalPort != wantLocalPort) continue;

            var rowState = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off, 4));
            var rowLocalAddr = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 4, 4));
            var rowRemoteAddr = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 12, 4));
            var rowRemotePort = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 16, 4)) & 0xFFFF;
            var rowPid = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 20, 4));

            if (rowRemoteAddr == wantRemoteAddr && rowRemotePort == wantRemotePort &&
                (rowLocalAddr == wantLocalAddr || rowLocalAddr == 0))
            {
                pid = rowPid;
                return true;
            }
            if (rowState is 3 or 5 && portFallbackPid is null) // SYN_SENT or ESTAB
                portFallbackPid = rowPid;
        }

        if (!exactOnly && portFallbackPid is not null)
        {
            pid = portFallbackPid.Value;
            return true;
        }
        return false;
    }

    private static bool TryLookupTcpV6(
        ReadOnlySpan<byte> localAddr,
        ushort localPortHostOrder,
        ReadOnlySpan<byte> remoteAddr,
        ushort remotePortHostOrder,
        out uint pid)
    {
        lock (Tcp6Snapshot.Gate)
        {
            var cached = GetCachedSnapshotLocked(Tcp6Snapshot);
            if (cached is not null && MatchTcpV6(cached, Tcp6Snapshot.ValidBytes, localAddr, localPortHostOrder, remoteAddr, remotePortHostOrder, exactOnly: true, out pid))
                return true;
            var fresh = RefreshSnapshotLocked(Tcp6Snapshot, TcpV6RowSize,
                (buf, ref size) => GetExtendedTcpTable(buf, ref size, false, AfInet6, TcpTableOwnerPidAll, 0));
            pid = 0;
            return fresh is not null && MatchTcpV6(fresh, Tcp6Snapshot.ValidBytes, localAddr, localPortHostOrder, remoteAddr, remotePortHostOrder, exactOnly: false, out pid);
        }
    }

    private static bool MatchTcpV6(
        byte[] buffer,
        int validLength,
        ReadOnlySpan<byte> localAddr,
        ushort localPortHostOrder,
        ReadOnlySpan<byte> remoteAddr,
        ushort remotePortHostOrder,
        bool exactOnly,
        out uint pid)
    {
        pid = 0;
        var limit = Math.Min(buffer.Length, validLength);
        if (limit < 4) return false;

        var count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        var wantLocalPort = PortHostToMib(localPortHostOrder);
        var wantRemotePort = PortHostToMib(remotePortHostOrder);

        uint? portFallbackPid = null;
        for (var i = 0; i < count; i++)
        {
            var off = 4 + i * TcpV6RowSize;
            if (off + TcpV6RowSize > limit) break;

            var rowLocalPort = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 20, 4)) & 0xFFFF;
            if (rowLocalPort != wantLocalPort) continue;

            var rowLocalAddr = buffer.AsSpan(off, 16);
            var rowRemoteAddr = buffer.AsSpan(off + 24, 16);
            var rowRemotePort = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 44, 4)) & 0xFFFF;
            var rowState = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 48, 4));
            var rowPid = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 52, 4));

            if (rowRemotePort == wantRemotePort && rowRemoteAddr.SequenceEqual(remoteAddr) &&
                (rowLocalAddr.SequenceEqual(localAddr) || IsAllZero(rowLocalAddr)))
            {
                pid = rowPid;
                return true;
            }
            if (rowState is 3 or 5 && portFallbackPid is null)
                portFallbackPid = rowPid;
        }

        if (!exactOnly && portFallbackPid is not null)
        {
            pid = portFallbackPid.Value;
            return true;
        }
        return false;
    }

    private static bool TryLookupUdpV4(ReadOnlySpan<byte> localAddr, ushort localPortHostOrder, out uint pid)
    {
        lock (Udp4Snapshot.Gate)
        {
            var cached = GetCachedSnapshotLocked(Udp4Snapshot);
            if (cached is not null && MatchUdpV4(cached, Udp4Snapshot.ValidBytes, localAddr, localPortHostOrder, out pid))
                return true;
            var fresh = RefreshSnapshotLocked(Udp4Snapshot, UdpV4RowSize,
                (buf, ref size) => GetExtendedUdpTable(buf, ref size, false, AfInet, UdpTableOwnerPid, 0));
            pid = 0;
            return fresh is not null && MatchUdpV4(fresh, Udp4Snapshot.ValidBytes, localAddr, localPortHostOrder, out pid);
        }
    }

    private static bool MatchUdpV4(byte[] buffer, int validLength, ReadOnlySpan<byte> localAddr, ushort localPortHostOrder, out uint pid)
    {
        pid = 0;
        var limit = Math.Min(buffer.Length, validLength);
        if (limit < 4) return false;

        var count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        var wantLocalPort = PortHostToMib(localPortHostOrder);
        var wantLocalAddr = BinaryPrimitives.ReadUInt32LittleEndian(localAddr);

        uint? wildcardPid = null;
        for (var i = 0; i < count; i++)
        {
            var off = 4 + i * UdpV4RowSize;
            if (off + UdpV4RowSize > limit) break;

            var rowLocalPort = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 4, 4)) & 0xFFFF;
            if (rowLocalPort != wantLocalPort) continue;

            var rowLocalAddr = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off, 4));
            var rowPid = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 8, 4));
            if (rowLocalAddr == wantLocalAddr)
            {
                pid = rowPid;
                return true;
            }
            if (rowLocalAddr == 0 && wildcardPid is null)
                wildcardPid = rowPid;
        }

        if (wildcardPid is not null)
        {
            pid = wildcardPid.Value;
            return true;
        }
        return false;
    }

    private static bool TryLookupUdpV6(ReadOnlySpan<byte> localAddr, ushort localPortHostOrder, out uint pid)
    {
        lock (Udp6Snapshot.Gate)
        {
            var cached = GetCachedSnapshotLocked(Udp6Snapshot);
            if (cached is not null && MatchUdpV6(cached, Udp6Snapshot.ValidBytes, localAddr, localPortHostOrder, out pid))
                return true;
            var fresh = RefreshSnapshotLocked(Udp6Snapshot, UdpV6RowSize,
                (buf, ref size) => GetExtendedUdpTable(buf, ref size, false, AfInet6, UdpTableOwnerPid, 0));
            pid = 0;
            return fresh is not null && MatchUdpV6(fresh, Udp6Snapshot.ValidBytes, localAddr, localPortHostOrder, out pid);
        }
    }

    private static bool MatchUdpV6(byte[] buffer, int validLength, ReadOnlySpan<byte> localAddr, ushort localPortHostOrder, out uint pid)
    {
        pid = 0;
        var limit = Math.Min(buffer.Length, validLength);
        if (limit < 4) return false;

        var count = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        var wantLocalPort = PortHostToMib(localPortHostOrder);

        uint? wildcardPid = null;
        for (var i = 0; i < count; i++)
        {
            var off = 4 + i * UdpV6RowSize;
            if (off + UdpV6RowSize > limit) break;

            var rowLocalPort = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 20, 4)) & 0xFFFF;
            if (rowLocalPort != wantLocalPort) continue;

            var rowLocalAddr = buffer.AsSpan(off, 16);
            var rowPid = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(off + 24, 4));
            if (rowLocalAddr.SequenceEqual(localAddr))
            {
                pid = rowPid;
                return true;
            }
            if (IsAllZero(rowLocalAddr) && wildcardPid is null)
                wildcardPid = rowPid;
        }

        if (wildcardPid is not null)
        {
            pid = wildcardPid.Value;
            return true;
        }
        return false;
    }

    private delegate uint TableQueryFunc(byte[]? buffer, ref uint size);

    // Owner tables are dumped by one syscall that walks every socket in the system. A recent snapshot is
    // tried first (TCP only for an exact 4-tuple match) and the table is dumped again only on a miss, reusing
    // a single pre-allocated buffer under the snapshot lock so refreshes never churn the LOH or grow unboundedly.
    private sealed class TableSnapshot
    {
        public readonly object Gate = new();
        public byte[]? Buffer;
        public int ValidBytes;
        public long Ticks;
    }

    private static readonly TableSnapshot Tcp4Snapshot = new();
    private static readonly TableSnapshot Tcp6Snapshot = new();
    private static readonly TableSnapshot Udp4Snapshot = new();
    private static readonly TableSnapshot Udp6Snapshot = new();
    private static readonly long TableSnapshotMaxAgeTicks = TimeSpan.FromSeconds(1).Ticks;
    private const int MinTableBufferBytes = 16 * 1024;
    private const int TableBufferSlackBytes = 4096;
    private const int ShrinkThresholdBytes = 64 * 1024;
    private const int MaxTableBufferBytes = 64 * 1024 * 1024;
    private static long tableRefreshCount;

    internal static long TableRefreshCount => Interlocked.Read(ref tableRefreshCount);

    internal static int ComputeNextBufferSize(int currentCapacity, uint requiredBytes, int actualUsedBytes, bool insufficientBuffer)
    {
        if (insufficientBuffer || currentCapacity <= 0)
        {
            var desired = Math.Max((long)requiredBytes + TableBufferSlackBytes, MinTableBufferBytes);
            return (int)Math.Min(desired, MaxTableBufferBytes);
        }

        if (currentCapacity > ShrinkThresholdBytes && actualUsedBytes > 0 && actualUsedBytes * 4 < currentCapacity)
        {
            var shrunk = Math.Max((long)actualUsedBytes + TableBufferSlackBytes, MinTableBufferBytes);
            return (int)Math.Min(shrunk, MaxTableBufferBytes);
        }

        return currentCapacity;
    }

    private static byte[]? GetCachedSnapshotLocked(TableSnapshot snapshot) =>
        snapshot.Buffer is not null && snapshot.ValidBytes >= 4 && DateTime.UtcNow.Ticks - snapshot.Ticks < TableSnapshotMaxAgeTicks
            ? snapshot.Buffer
            : null;

    private static byte[]? RefreshSnapshotLocked(TableSnapshot snapshot, int rowSize, TableQueryFunc query)
    {
        var buffer = snapshot.Buffer;
        uint needed = 0;

        if (buffer is null)
        {
            var probeErr = query(null, ref needed);
            if (probeErr != ErrorInsufficientBuffer && probeErr != 0)
                return null;
            if (needed == 0)
                return null;
            buffer = new byte[ComputeNextBufferSize(0, needed, 0, insufficientBuffer: true)];
            snapshot.Buffer = buffer;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var capacity = (uint)buffer.Length;
            var err = query(buffer, ref capacity);
            if (err == 0)
            {
                Interlocked.Increment(ref tableRefreshCount);
                var count = buffer.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(buffer) : 0u;
                var usedLong = 4L + (long)count * rowSize;
                var actualUsed = (int)Math.Min(usedLong, buffer.Length);

                var nextSize = ComputeNextBufferSize(buffer.Length, 0, actualUsed, insufficientBuffer: false);
                if (nextSize < buffer.Length)
                {
                    var shrunk = new byte[nextSize];
                    Buffer.BlockCopy(buffer, 0, shrunk, 0, actualUsed);
                    buffer = shrunk;
                    snapshot.Buffer = buffer;
                }

                snapshot.ValidBytes = actualUsed;
                snapshot.Ticks = DateTime.UtcNow.Ticks;
                return buffer;
            }
            if (err != ErrorInsufficientBuffer)
            {
                snapshot.ValidBytes = 0;
                return null;
            }

            var grownSize = ComputeNextBufferSize(buffer.Length, Math.Max(capacity, (uint)buffer.Length), 0, insufficientBuffer: true);
            if (grownSize <= buffer.Length)
            {
                snapshot.ValidBytes = 0;
                return null;
            }
            buffer = new byte[grownSize];
            snapshot.Buffer = buffer;
        }

        snapshot.ValidBytes = 0;
        return null;
    }

    private static uint PortHostToMib(ushort portHostOrder) =>
        (uint)(((portHostOrder & 0xFF) << 8) | (portHostOrder >> 8));

    private static bool IsAllZero(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
            if (b != 0) return false;
        return true;
    }

    private static bool PrefixBytesMatch(ReadOnlySpan<byte> dest, ReadOnlySpan<byte> prefixBytes, byte prefixLen)
    {
        if (dest.Length != prefixBytes.Length) return false;
        if (prefixLen == 0) return true;
        if (prefixLen > dest.Length * 8) return false;

        var fullBytes = prefixLen / 8;
        for (var i = 0; i < fullBytes; i++)
            if (dest[i] != prefixBytes[i]) return false;

        var remBits = prefixLen % 8;
        if (remBits > 0)
        {
            var mask = (byte)(0xFF << (8 - remBits));
            if ((dest[fullBytes] & mask) != (prefixBytes[fullBytes] & mask))
                return false;
        }
        return true;
    }

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    public struct SockAddrInet
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(2)] public ushort Port;
        [FieldOffset(4)] public uint Ipv4Address;
        [FieldOffset(4)] public uint Ipv6FlowInfo;
        [FieldOffset(8)] public fixed byte Ipv6Address[16];
        [FieldOffset(24)] public uint Ipv6ScopeId;

        public static SockAddrInet FromIpAddress(IPAddress ip)
        {
            var s = new SockAddrInet();
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                s.Family = AfInet;
                var bytes = ip.GetAddressBytes();
                s.Ipv4Address = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            }
            else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                s.Family = AfInet6;
                var bytes = ip.GetAddressBytes();
                bytes.CopyTo(new Span<byte>(s.Ipv6Address, 16));
            }
            else
            {
                throw new ArgumentException($"Unsupported address family {ip.AddressFamily}.", nameof(ip));
            }
            return s;
        }

        public readonly void CopyAddressBytesTo(Span<byte> destination)
        {
            if (Family == AfInet)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(destination, Ipv4Address);
            }
            else
            {
                fixed (byte* src = Ipv6Address)
                {
                    new ReadOnlySpan<byte>(src, 16).CopyTo(destination);
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IpAddressPrefix
    {
        public SockAddrInet Prefix;
        public byte PrefixLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MibUnicastIpAddressRow
    {
        public SockAddrInet Address;
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public int PrefixOrigin;
        public int SuffixOrigin;
        public uint ValidLifetime;
        public uint PreferredLifetime;
        public byte OnLinkPrefixLength;
        public byte SkipAsSource;
        public int DadState;
        public uint ScopeId;
        public long CreationTimeStamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MibIpForwardRow2
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public IpAddressPrefix DestinationPrefix;
        public SockAddrInet NextHop;
        public byte SitePrefixLength;
        public uint ValidLifetime;
        public uint PreferredLifetime;
        public uint Metric;
        public int Protocol;
        public byte Loopback;
        public byte AutoconfigureAddress;
        public byte Publish;
        public byte Immortal;
        public uint Age;
        public int Origin;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MibIpInterfaceRow
    {
        public ushort Family;
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public uint MaxReassemblySize;
        public ulong InterfaceIdentifier;
        public uint MinRouterAdvertisementInterval;
        public uint MaxRouterAdvertisementInterval;
        public byte AdvertisingEnabled;
        public byte ForwardingEnabled;
        public byte WeakHostSend;
        public byte WeakHostReceive;
        public byte UseAutomaticMetric;
        public byte UseNeighborUnreachabilityDetection;
        public byte ManagedAddressConfigurationSupported;
        public byte OtherStatefulConfigurationSupported;
        public byte AdvertiseDefaultRoute;
        public int RouterDiscoveryBehavior;
        public uint DadTransmits;
        public uint BaseReachableTime;
        public uint RetransmitTime;
        public uint PathMtuDiscoveryTimeout;
        public int LinkLocalAddressBehavior;
        public uint LinkLocalAddressTimeout;
        public fixed uint ZoneIndices[16];
        public uint SitePrefixLength;
        public uint Metric;
        public uint NlMtu;
        public byte Connected;
        public byte SupportsWakeUpPatterns;
        public byte SupportsNeighborDiscovery;
        public byte SupportsRouterDiscovery;
        public uint ReachableTime;
        public uint TransmitOffload;
        public uint ReceiveOffload;
        public byte DisableDefaultRoutes;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint ConvertInterfaceLuidToIndex(ref ulong interfaceLuid, out uint interfaceIndex);

    [DllImport("iphlpapi.dll")]
    private static extern void InitializeIpInterfaceEntry(ref MibIpInterfaceRow row);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpInterfaceEntry(ref MibIpInterfaceRow row);

    [DllImport("iphlpapi.dll")]
    private static extern uint SetIpInterfaceEntry(ref MibIpInterfaceRow row);

    [DllImport("iphlpapi.dll")]
    private static extern void InitializeUnicastIpAddressEntry(ref MibUnicastIpAddressRow row);

    [DllImport("iphlpapi.dll")]
    private static extern uint CreateUnicastIpAddressEntry(ref MibUnicastIpAddressRow row);

    [DllImport("iphlpapi.dll")]
    private static extern void InitializeIpForwardEntry(ref MibIpForwardRow2 row);

    [DllImport("iphlpapi.dll")]
    private static extern uint CreateIpForwardEntry2(ref MibIpForwardRow2 row);

    [DllImport("iphlpapi.dll")]
    private static extern uint DeleteIpForwardEntry2(ref MibIpForwardRow2 row);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpForwardTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(IntPtr memory);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(
        [Out] byte[]? tcpTable,
        ref uint size,
        [MarshalAs(UnmanagedType.Bool)] bool sort,
        ushort ipVersion,
        int tableClass,
        uint reserved);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedUdpTable(
        [Out] byte[]? udpTable,
        ref uint size,
        [MarshalAs(UnmanagedType.Bool)] bool sort,
        ushort ipVersion,
        int tableClass,
        uint reserved);
}
