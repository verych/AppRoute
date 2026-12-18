using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AppRoute.Contracts;

namespace AppRoute.Proxy;

public sealed record CompanionProxyDescriptor(
    string RouteKey,
    string Name,
    string DisplayName,
    string GatewayId,
    string Alias,
    string Host,
    ushort Port,
    ProxyProtocol Protocol,
    bool UdpAssociate,
    bool IsPrimary);

public sealed record CompanionSnapshot(
    string CompanionName,
    bool FileExists,
    bool IsOnline,
    string? AppVersion,
    string? Mode,
    DateTimeOffset? UpdatedUtc,
    IReadOnlyList<CompanionProxyDescriptor> Proxies);

public sealed record CompanionReconcileResult(
    bool PolicyChanged,
    IReadOnlyList<ProxyDefinition> Proxies,
    IReadOnlyList<RuleDefinition> Rules,
    IReadOnlySet<Guid> OnlineProxyIds,
    int AddedCount,
    int UpdatedCount,
    int RemovedCount);

/// <summary>
/// Reads live companion state published by StrangeVPN (%LOCALAPPDATA%\StrangeVPN\companion.json)
/// and reconciles managed proxies cleanly into AppRoute's policy without port scanning.
/// </summary>
public static class CompanionRegistry
{
    public const string StrangeVpnName = "StrangeVPN";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static string DefaultStrangeVpnCompanionPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StrangeVPN",
        "companion.json");

    public static Guid CreateStableCompanionProxyId(string companionName, string routeKey)
    {
        var input = $"AppRoute.Companion.v1:{companionName.Trim().ToUpperInvariant()}:{routeKey.Trim().ToUpperInvariant()}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        // Set RFC 4122 version 5 & variant bits for a clean deterministic UUID.
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    public static CompanionSnapshot ReadStrangeVpn(
        string? companionFilePath = null,
        Func<int, bool>? isProcessAlive = null)
    {
        var path = string.IsNullOrWhiteSpace(companionFilePath)
            ? DefaultStrangeVpnCompanionPath
            : companionFilePath;
        isProcessAlive ??= IsWindowsProcessAlive;

        if (!File.Exists(path))
        {
            return new CompanionSnapshot(StrangeVpnName, false, false, null, null, null, []);
        }

        try
        {
            var json = File.ReadAllText(path);
            var raw = JsonSerializer.Deserialize<RawCompanionDocument>(json, JsonOptions);
            if (raw is null || !string.Equals(raw.Companion, StrangeVpnName, StringComparison.OrdinalIgnoreCase))
            {
                return new CompanionSnapshot(StrangeVpnName, true, false, null, null, null, []);
            }

            var alive = (raw.EnginePid.HasValue && raw.EnginePid.Value > 0 && isProcessAlive(raw.EnginePid.Value))
                || (raw.UiPid > 0 && isProcessAlive(raw.UiPid));

            var isOnline = raw.Connected && alive;
            if (!isOnline || raw.Proxies is null || raw.Proxies.Count == 0)
            {
                return new CompanionSnapshot(
                    StrangeVpnName,
                    FileExists: true,
                    IsOnline: false,
                    AppVersion: raw.AppVersion,
                    Mode: raw.Mode,
                    UpdatedUtc: raw.UpdatedUtc,
                    Proxies: []);
            }

            var list = new List<CompanionProxyDescriptor>(raw.Proxies.Count);
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in raw.Proxies)
            {
                if (string.IsNullOrWhiteSpace(p.Host) || p.Port is < 1 or > 65535)
                    continue;
                var routeKey = string.IsNullOrWhiteSpace(p.RouteKey)
                    ? $"svpn:port:{p.Port}"
                    : p.RouteKey.Trim();
                if (!seenKeys.Add(routeKey))
                    continue;

                var proto = string.Equals(p.Protocol, "HttpConnect", StringComparison.OrdinalIgnoreCase)
                    ? ProxyProtocol.HttpConnect
                    : string.Equals(p.Protocol, "HttpsConnect", StringComparison.OrdinalIgnoreCase)
                        ? ProxyProtocol.HttpsConnect
                        : ProxyProtocol.Socks5;
                var name = string.IsNullOrWhiteSpace(p.Name)
                    ? $"SVPN-{p.Port}"
                    : p.Name.Trim();

                list.Add(new CompanionProxyDescriptor(
                    RouteKey: routeKey,
                    Name: name,
                    DisplayName: string.IsNullOrWhiteSpace(p.DisplayName) ? name : p.DisplayName.Trim(),
                    GatewayId: p.GatewayId ?? "",
                    Alias: p.Alias ?? "",
                    Host: p.Host.Trim(),
                    Port: (ushort)p.Port,
                    Protocol: proto,
                    UdpAssociate: proto == ProxyProtocol.Socks5 && p.UdpAssociate,
                    IsPrimary: p.IsPrimary));
            }

            return new CompanionSnapshot(
                StrangeVpnName,
                FileExists: true,
                IsOnline: list.Count > 0,
                AppVersion: raw.AppVersion,
                Mode: raw.Mode,
                UpdatedUtc: raw.UpdatedUtc,
                Proxies: list);
        }
        catch
        {
            return new CompanionSnapshot(StrangeVpnName, true, false, null, null, null, []);
        }
    }

    /// <summary>
    /// Reconciles companion proxies into the current policy:
    /// - Offline companion: keeps all previously added managed proxies intact (UI dims them as offline).
    /// - Online companion: activates/updates matching managed proxies in-place (preserving their ProxyId for rules),
    ///   auto-adds newly published routes, removes stale managed routes, and rebinds any orphaned rule to the primary route.
    /// - Manual (non-managed) user proxies are never removed or modified.
    /// </summary>
    public static CompanionReconcileResult Reconcile(
        IReadOnlyList<ProxyDefinition> currentProxies,
        IReadOnlyList<RuleDefinition> currentRules,
        CompanionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(currentProxies);
        ArgumentNullException.ThrowIfNull(currentRules);
        ArgumentNullException.ThrowIfNull(snapshot);

        var companion = snapshot.CompanionName;
        if (!snapshot.IsOnline || snapshot.Proxies.Count == 0)
        {
            return new CompanionReconcileResult(
                PolicyChanged: false,
                Proxies: currentProxies.ToArray(),
                Rules: currentRules.ToArray(),
                OnlineProxyIds: new HashSet<Guid>(),
                AddedCount: 0,
                UpdatedCount: 0,
                RemovedCount: 0);
        }

        var existingManaged = currentProxies
            .Where(p => string.Equals(p.ManagedBy, companion, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var manualProxies = currentProxies
            .Where(p => !string.Equals(p.ManagedBy, companion, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var remainingExisting = new List<ProxyDefinition>(existingManaged);
        var reconciledManaged = new List<ProxyDefinition>(snapshot.Proxies.Count);
        var onlineIds = new HashSet<Guid>();
        var addedCount = 0;
        var updatedCount = 0;
        var changed = false;
        Guid? primaryProxyId = null;

        foreach (var live in snapshot.Proxies)
        {
            var match = remainingExisting.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.ManagedKey) &&
                string.Equals(p.ManagedKey, live.RouteKey, StringComparison.OrdinalIgnoreCase));

            match ??= remainingExisting.FirstOrDefault(p =>
                string.Equals(p.Name, live.Name, StringComparison.OrdinalIgnoreCase));

            if (match is not null)
            {
                remainingExisting.Remove(match);
                var updated = match with
                {
                    Name = live.Name,
                    Protocol = live.Protocol,
                    Host = live.Host,
                    Port = live.Port,
                    HasCredentials = false,
                    ConnectAddress = null,
                    EnableUdpAssociate = live.UdpAssociate,
                    ManagedBy = companion,
                    ManagedKey = live.RouteKey
                };
                if (updated != match)
                {
                    updatedCount++;
                    changed = true;
                }
                reconciledManaged.Add(updated);
                onlineIds.Add(updated.Id);
                if (live.IsPrimary || !primaryProxyId.HasValue)
                    primaryProxyId = updated.Id;
            }
            else
            {
                var stableId = CreateStableCompanionProxyId(companion, live.RouteKey);
                if (manualProxies.Any(p => p.Id == stableId) || reconciledManaged.Any(p => p.Id == stableId))
                    stableId = Guid.NewGuid();

                var added = new ProxyDefinition(
                    Id: stableId,
                    Name: live.Name,
                    Protocol: live.Protocol,
                    Host: live.Host,
                    Port: live.Port,
                    HasCredentials: false,
                    ConnectAddress: null,
                    OutboundInterfaceId: null,
                    StrictInterfaceBinding: false,
                    EnableUdpAssociate: live.UdpAssociate,
                    ManagedBy: companion,
                    ManagedKey: live.RouteKey);
                reconciledManaged.Add(added);
                onlineIds.Add(added.Id);
                addedCount++;
                changed = true;
                if (live.IsPrimary || !primaryProxyId.HasValue)
                    primaryProxyId = added.Id;
            }
        }

        var removedIds = remainingExisting.Select(static p => p.Id).ToHashSet();
        var removedCount = removedIds.Count;
        if (removedCount > 0)
            changed = true;

        // Place live companion proxies first so they are front and center, followed by manual proxies.
        var finalProxies = new List<ProxyDefinition>(reconciledManaged.Count + manualProxies.Count);
        finalProxies.AddRange(reconciledManaged);
        finalProxies.AddRange(manualProxies);

        // Rebind any rule pointing to a replaced/removed companion proxy to the new primary companion proxy.
        var finalRules = new List<RuleDefinition>(currentRules.Count);
        foreach (var rule in currentRules)
        {
            var updatedRule = rule;
            if (rule.ProxyId.HasValue && removedIds.Contains(rule.ProxyId.Value) && primaryProxyId.HasValue)
            {
                updatedRule = updatedRule with { ProxyId = primaryProxyId.Value };
                changed = true;
            }
            if (updatedRule.FallbackProxyIds is { Count: > 0 } fallbacks && fallbacks.Any(removedIds.Contains))
            {
                var cleaned = fallbacks.Where(id => !removedIds.Contains(id)).ToArray();
                updatedRule = updatedRule with { FallbackProxyIds = cleaned.Length > 0 ? cleaned : null };
                changed = true;
            }
            finalRules.Add(updatedRule);
        }

        return new CompanionReconcileResult(
            PolicyChanged: changed,
            Proxies: finalProxies,
            Rules: finalRules,
            OnlineProxyIds: onlineIds,
            AddedCount: addedCount,
            UpdatedCount: updatedCount,
            RemovedCount: removedCount);
    }

    private static bool IsWindowsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private sealed class RawCompanionDocument
    {
        public int SchemaVersion { get; set; }
        public string? Companion { get; set; }
        public string? AppVersion { get; set; }
        public int UiPid { get; set; }
        public int? EnginePid { get; set; }
        public bool Connected { get; set; }
        public string? Mode { get; set; }
        public DateTimeOffset? UpdatedUtc { get; set; }
        public List<RawCompanionProxy>? Proxies { get; set; }
    }

    private sealed class RawCompanionProxy
    {
        public string? RouteKey { get; set; }
        public string? Name { get; set; }
        public string? DisplayName { get; set; }
        public string? GatewayId { get; set; }
        public string? Alias { get; set; }
        public string? Host { get; set; }
        public int Port { get; set; }
        public string? Protocol { get; set; }
        public bool UdpAssociate { get; set; } = true;
        public bool IsPrimary { get; set; }
    }
}
