using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using AppRoute.Contracts;
using Microsoft.Win32;

namespace AppRoute.Dns;

public sealed record AdapterDnsState(
    string InterfaceGuid,
    string InterfaceName,
    int InterfaceIndex,
    bool SupportsIpv4,
    bool Ipv4IsDhcp,
    IReadOnlyList<string> Ipv4Servers,
    bool SupportsIpv6,
    bool Ipv6IsDhcp,
    IReadOnlyList<string> Ipv6Servers);

public interface IAdapterDnsBackend
{
    IReadOnlyList<AdapterDnsState> GetActiveAdapters();
    AdapterDnsState? GetAdapterState(string interfaceGuid);
    void ApplyLoopbackDns(AdapterDnsState adapter, bool setIpv4, bool setIpv6);
    void RestoreDns(AdapterDnsSnapshot snapshot, bool restoreIpv4, bool restoreIpv6);
    void FlushOsDnsCache();
}

public sealed class AdapterDnsManager(IAdapterDnsBackend backend)
{
    private readonly IAdapterDnsBackend backend = backend ?? throw new ArgumentNullException(nameof(backend));

    public AdapterDnsSnapshot[] ApplyLoopbackDns()
    {
        var adapters = backend.GetActiveAdapters();
        var snapshots = new List<AdapterDnsSnapshot>(adapters.Count);
        foreach (var adapter in adapters)
        {
            var setV4 = adapter.SupportsIpv4;
            var setV6 = adapter.SupportsIpv6;
            if (!setV4 && !setV6) continue;

            backend.ApplyLoopbackDns(adapter, setV4, setV6);
            snapshots.Add(new AdapterDnsSnapshot(
                adapter.InterfaceGuid,
                adapter.InterfaceName,
                adapter.Ipv4IsDhcp,
                adapter.Ipv4Servers,
                setV4 ? ["127.0.0.1"] : [],
                adapter.Ipv6IsDhcp,
                adapter.Ipv6Servers,
                setV6 ? ["::1"] : []));
        }
        backend.FlushOsDnsCache();
        return snapshots.ToArray();
    }

    public DnsRestoreReport CompareAndRestore(IReadOnlyList<AdapterDnsSnapshot> snapshots)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        var conflicts = new List<DnsRestoreConflict>();
        var restored = 0;

        foreach (var snapshot in snapshots)
        {
            var current = backend.GetAdapterState(snapshot.InterfaceGuid);
            if (current is null)
            {
                conflicts.Add(new DnsRestoreConflict(
                    snapshot.InterfaceGuid,
                    snapshot.InterfaceName,
                    "AdapterMissing",
                    snapshot.Ipv4AppliedServers,
                    [],
                    snapshot.Ipv4OriginalServers));
                continue;
            }

            var restoreV4 = false;
            if (snapshot.Ipv4AppliedServers.Count > 0)
            {
                if (!current.Ipv4IsDhcp && SameServers(snapshot.Ipv4AppliedServers, current.Ipv4Servers))
                {
                    restoreV4 = true;
                }
                else
                {
                    conflicts.Add(new DnsRestoreConflict(
                        snapshot.InterfaceGuid,
                        snapshot.InterfaceName,
                        "IPv4",
                        snapshot.Ipv4AppliedServers,
                        current.Ipv4IsDhcp ? ["DHCP"] : current.Ipv4Servers,
                        snapshot.Ipv4WasDhcp ? ["DHCP"] : snapshot.Ipv4OriginalServers));
                }
            }

            var restoreV6 = false;
            if (snapshot.Ipv6AppliedServers.Count > 0)
            {
                if (!current.Ipv6IsDhcp && SameServers(snapshot.Ipv6AppliedServers, current.Ipv6Servers))
                {
                    restoreV6 = true;
                }
                else
                {
                    conflicts.Add(new DnsRestoreConflict(
                        snapshot.InterfaceGuid,
                        snapshot.InterfaceName,
                        "IPv6",
                        snapshot.Ipv6AppliedServers,
                        current.Ipv6IsDhcp ? ["DHCP"] : current.Ipv6Servers,
                        snapshot.Ipv6WasDhcp ? ["DHCP"] : snapshot.Ipv6OriginalServers));
                }
            }

            if (restoreV4 || restoreV6)
            {
                backend.RestoreDns(snapshot, restoreV4, restoreV6);
                restored++;
            }
        }

        if (restored > 0)
            backend.FlushOsDnsCache();

        return new DnsRestoreReport(restored, conflicts);
    }

    private static bool SameServers(IReadOnlyList<string> expected, IReadOnlyList<string> actual) =>
        expected.Count == actual.Count &&
        expected.Zip(actual).All(static pair =>
            string.Equals(pair.First, pair.Second, StringComparison.OrdinalIgnoreCase));
}

[SupportedOSPlatform("windows")]
public sealed class WindowsAdapterDnsBackend : IAdapterDnsBackend
{
    public IReadOnlyList<AdapterDnsState> GetActiveAdapters()
    {
        var list = new List<AdapterDnsState>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                string.Equals(nic.Name, "AppRoute-TUN", StringComparison.OrdinalIgnoreCase))
                continue;
            var state = BuildState(nic);
            if (state is not null) list.Add(state);
        }
        return list;
    }

    public AdapterDnsState? GetAdapterState(string interfaceGuid)
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (string.Equals(nic.Id, interfaceGuid, StringComparison.OrdinalIgnoreCase))
                return BuildState(nic);
        }
        return null;
    }

    public void ApplyLoopbackDns(AdapterDnsState adapter, bool setIpv4, bool setIpv6)
    {
        var idx = adapter.InterfaceIndex.ToString(CultureInfo.InvariantCulture);
        if (setIpv4)
            RunNetsh(["interface", "ipv4", "set", "dnsservers", $"name={idx}", "source=static", "address=127.0.0.1", "validate=no"]);
        if (setIpv6)
            RunNetsh(["interface", "ipv6", "set", "dnsservers", $"name={idx}", "source=static", "address=::1", "validate=no"]);
    }

    public void RestoreDns(AdapterDnsSnapshot snapshot, bool restoreIpv4, bool restoreIpv6)
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(n => string.Equals(n.Id, snapshot.InterfaceGuid, StringComparison.OrdinalIgnoreCase));
        if (nic is null) return;

        var idx = GetIndex(nic).ToString(CultureInfo.InvariantCulture);
        if (restoreIpv4)
            RestoreFamily("ipv4", idx, snapshot.Ipv4WasDhcp, snapshot.Ipv4OriginalServers);
        if (restoreIpv6)
            RestoreFamily("ipv6", idx, snapshot.Ipv6WasDhcp, snapshot.Ipv6OriginalServers);
    }

    public void FlushOsDnsCache()
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("ipconfig.exe", "/flushdns")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            proc?.WaitForExit(5000);
        }
        catch (Win32Exception) { }
    }

    private static AdapterDnsState? BuildState(NetworkInterface nic)
    {
        var props = nic.GetIPProperties();
        var supportsV4 = nic.Supports(NetworkInterfaceComponent.IPv4);
        var supportsV6 = nic.Supports(NetworkInterfaceComponent.IPv6);
        if (!supportsV4 && !supportsV6) return null;

        var index = GetIndex(nic);
        if (index <= 0) return null;

        var (v4Dhcp, v4Servers) = supportsV4
            ? ReadRegistryDns($@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{nic.Id}")
            : (true, Array.Empty<string>());
        var (v6Dhcp, v6Servers) = supportsV6
            ? ReadRegistryDns($@"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\{nic.Id}")
            : (true, Array.Empty<string>());

        return new AdapterDnsState(
            nic.Id,
            nic.Name,
            index,
            supportsV4,
            v4Dhcp,
            v4Servers,
            supportsV6,
            v6Dhcp,
            v6Servers);
    }

    private static int GetIndex(NetworkInterface nic)
    {
        var props = nic.GetIPProperties();
        if (nic.Supports(NetworkInterfaceComponent.IPv4))
            return props.GetIPv4Properties().Index;
        if (nic.Supports(NetworkInterfaceComponent.IPv6))
            return props.GetIPv6Properties().Index;
        return 0;
    }

    private static (bool IsDhcp, string[] Servers) ReadRegistryDns(string subKeyPath)
    {
        using var key = Registry.LocalMachine.OpenSubKey(subKeyPath, writable: false);
        if (key is null) return (true, []);
        var raw = key.GetValue("NameServer") as string;
        if (string.IsNullOrWhiteSpace(raw))
            return (true, []);
        var servers = raw.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return servers.Length == 0 ? (true, []) : (false, servers);
    }

    private static void RestoreFamily(string family, string ifIndex, bool wasDhcp, IReadOnlyList<string> servers)
    {
        if (wasDhcp || servers.Count == 0)
        {
            RunNetsh(["interface", family, "set", "dnsservers", $"name={ifIndex}", "source=dhcp"]);
            return;
        }
        RunNetsh(["interface", family, "set", "dnsservers", $"name={ifIndex}", "source=static", $"address={servers[0]}", "validate=no"]);
        for (var i = 1; i < servers.Count; i++)
            RunNetsh(["interface", family, "add", "dnsservers", $"name={ifIndex}", $"address={servers[i]}", "validate=no"]);
    }

    private static void RunNetsh(string[] arguments)
    {
        var start = new ProcessStartInfo("netsh.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var proc = Process.Start(start) ?? throw new InvalidOperationException("Could not start netsh.exe.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        if (!proc.WaitForExit(10000))
        {
            try { proc.Kill(); } catch { }
            throw new TimeoutException("netsh.exe timed out.");
        }
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"netsh.exe failed ({proc.ExitCode}): {stdout} {stderr}".Trim());
    }
}
