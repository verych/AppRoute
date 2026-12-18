using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using AppRoute.Contracts;
using AppRoute.Core;
using AppRoute.Proxy;

namespace AppRoute.UI.ViewModels;

public sealed class TestBenchProbeItem : ObservableObject
{
    private string state = "Idle"; // Idle, Running, Ok, Fail
    private string value = "Not run";
    private string meta = "Click Test to run diagnostics";

    public TestBenchProbeItem(string id, string shortLabel, string fullName)
    {
        Id = id;
        ShortLabel = shortLabel;
        FullName = fullName;
    }

    public string Id { get; }
    public string ShortLabel { get; }
    public string FullName { get; }

    public string State
    {
        get => state;
        set
        {
            if (SetProperty(ref state, value))
                OnPropertyChanged(nameof(DetailTooltip));
        }
    }

    public string Value
    {
        get => value;
        set
        {
            if (SetProperty(ref this.value, value))
                OnPropertyChanged(nameof(DetailTooltip));
        }
    }

    public string Meta
    {
        get => meta;
        set
        {
            if (SetProperty(ref meta, value))
                OnPropertyChanged(nameof(DetailTooltip));
        }
    }

    public string DetailTooltip => $"{FullName}\nResult: {Value}\n{Meta}";

    public void Reset()
    {
        State = "Idle";
        Value = "Not run";
        Meta = "Waiting for test";
    }
}

public sealed class EditableRuleItem : ObservableObject
{
    private int priority;
    private string executablePath = "";
    private bool includeChildren = true;
    private RouteAction action = RouteAction.Proxy;
    private Guid? proxyId;
    private Guid? preferredProxyId;
    private bool allowUdp = true;
    private string destinationDomainsText = "";
    private DomainFilterMode domainFilterMode = DomainFilterMode.IncludeOnly;
    private string domainsTargetSublabel = "";
    private bool isDomainsNoOpWarning;
    private string fallbackProxyIdsText = "";
    private string fallbackTooltip = "No backup proxies configured. Click edit to select failover proxies.";
    private ImageSource? icon;
    private bool isBuiltInTestBench;
    private bool isGlobalDefault;

    public Guid Id { get; init; } = Guid.NewGuid();
    public string? UserSid { get; set; }
    public IReadOnlyList<string>? DestinationCidrs { get; set; }
    public IReadOnlyList<PortRange>? DestinationPorts { get; set; }

    public bool IsBuiltInTestBench
    {
        get => isBuiltInTestBench;
        init
        {
            isBuiltInTestBench = value;
        }
    }

    public bool IsGlobalDefault
    {
        get => isGlobalDefault;
        init
        {
            isGlobalDefault = value;
        }
    }

    public bool IsUserRule => !IsBuiltInTestBench && !IsGlobalDefault;

    public int Priority
    {
        get => priority;
        set
        {
            if (SetProperty(ref priority, value))
                OnPropertyChanged(nameof(PriorityLabel));
        }
    }

    public string PriorityLabel => IsBuiltInTestBench ? "0" : Priority.ToString();

    public string ExecutablePath
    {
        get => executablePath;
        set
        {
            if (SetProperty(ref executablePath, value))
            {
                OnPropertyChanged(nameof(FileName));
                OnPropertyChanged(nameof(DisplayTitle));
                Icon = AppIconCache.GetIcon(value);
            }
        }
    }

    public string FileName =>
        string.IsNullOrWhiteSpace(executablePath) ? "" : Path.GetFileName(executablePath.Trim());

    public string DisplayTitle => IsGlobalDefault
        ? (LocalizationManager.IsRussian ? "Все приложения (система)" : "All Applications (System-Wide)")
        : IsBuiltInTestBench
            ? "AppRoute Test Bench"
            : FileName;

    public string GlobalModeBadgeText => Action switch
    {
        RouteAction.Proxy => LocalizationManager.Get("LocGlobalBadgeProxy"),
        RouteAction.Block => LocalizationManager.Get("LocGlobalBadgeBlock"),
        _ => LocalizationManager.Get("LocGlobalBadgeDirect")
    };

    public string GlobalModeSubtitle => Action switch
    {
        RouteAction.Proxy => LocalizationManager.Get("LocGlobalSubProxy"),
        RouteAction.Block => LocalizationManager.Get("LocGlobalSubBlock"),
        _ => LocalizationManager.Get("LocGlobalSubDirect")
    };

    public void NotifyLocalizedChanged()
    {
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(GlobalModeBadgeText));
        OnPropertyChanged(nameof(GlobalModeSubtitle));
        OnPropertyChanged(nameof(ProxyModeButtonLabel));
        OnPropertyChanged(nameof(DirectModeButtonLabel));
        OnPropertyChanged(nameof(BlockModeButtonLabel));
        OnPropertyChanged(nameof(DomainsSummary));
        OnPropertyChanged(nameof(DomainsTooltip));
        OnPropertyChanged(nameof(FallbackSummary));
    }

    public ImageSource? Icon
    {
        get => icon;
        private set => SetProperty(ref icon, value);
    }

    public bool IncludeChildren
    {
        get => includeChildren;
        set => SetProperty(ref includeChildren, value);
    }

    public RouteAction Action
    {
        get => action;
        set
        {
            if (SetProperty(ref action, value))
            {
                OnPropertyChanged(nameof(IsProxyMode));
                OnPropertyChanged(nameof(IsDirectMode));
                OnPropertyChanged(nameof(IsBlockMode));
                OnPropertyChanged(nameof(GlobalModeBadgeText));
                OnPropertyChanged(nameof(GlobalModeSubtitle));
                OnPropertyChanged(nameof(FallbackSummary));
                OnPropertyChanged(nameof(HasFallbacks));
            }
        }
    }

    public bool IsProxyMode => Action == RouteAction.Proxy;
    public bool IsDirectMode => Action == RouteAction.Direct;
    public bool IsBlockMode => Action == RouteAction.Block;

    public Guid? ProxyId
    {
        get => proxyId;
        set
        {
            if (SetProperty(ref proxyId, value))
            {
                if (value.HasValue)
                {
                    preferredProxyId = value;
                    // Never allow the primary proxy to remain inside its own fallback list.
                    var currentFallbacks = GetFallbackProxyIds();
                    if (currentFallbacks.Contains(value.Value))
                        SetFallbackProxyIds(currentFallbacks.Where(id => id != value.Value));
                }
            }
        }
    }

    public Guid? PreferredProxyId
    {
        get => preferredProxyId ?? proxyId;
        set => SetProperty(ref preferredProxyId, value);
    }

    public bool AllowUdp
    {
        get => allowUdp;
        set => SetProperty(ref allowUdp, value);
    }

    public string DestinationDomainsText
    {
        get => destinationDomainsText;
        set
        {
            if (SetProperty(ref destinationDomainsText, value))
            {
                OnPropertyChanged(nameof(DomainCount));
                OnPropertyChanged(nameof(HasDomainFilter));
                OnPropertyChanged(nameof(IsIncludeOnlyDomainMode));
                OnPropertyChanged(nameof(IsExcludeDomainMode));
                OnPropertyChanged(nameof(ProxyModeButtonLabel));
                OnPropertyChanged(nameof(DirectModeButtonLabel));
                OnPropertyChanged(nameof(BlockModeButtonLabel));
                OnPropertyChanged(nameof(DomainsSummary));
                OnPropertyChanged(nameof(DomainsTooltip));
            }
        }
    }

    public DomainFilterMode DomainFilterMode
    {
        get => domainFilterMode;
        set
        {
            if (SetProperty(ref domainFilterMode, value))
            {
                OnPropertyChanged(nameof(IsIncludeOnlyDomainMode));
                OnPropertyChanged(nameof(IsExcludeDomainMode));
                OnPropertyChanged(nameof(ProxyModeButtonLabel));
                OnPropertyChanged(nameof(DirectModeButtonLabel));
                OnPropertyChanged(nameof(BlockModeButtonLabel));
                OnPropertyChanged(nameof(DomainsSummary));
                OnPropertyChanged(nameof(DomainsTooltip));
            }
        }
    }

    public IReadOnlyList<string> GetDomainList() =>
        string.IsNullOrWhiteSpace(destinationDomainsText)
            ? []
            : destinationDomainsText.Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public void SetDomainList(IEnumerable<string> domains)
    {
        var list = domains
            .Select(static d => d.Trim())
            .Where(static d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        DestinationDomainsText = list.Length == 0 ? "" : string.Join(", ", list);
    }

    public int DomainCount => GetDomainList().Count;
    public bool HasDomainFilter => DomainCount > 0;
    public bool IsIncludeOnlyDomainMode => HasDomainFilter && DomainFilterMode == DomainFilterMode.IncludeOnly;
    public bool IsExcludeDomainMode => HasDomainFilter && DomainFilterMode == DomainFilterMode.Exclude;

    private string ScopeSuffix => DomainCount == 0
        ? ""
        : DomainFilterMode == DomainFilterMode.Exclude
            ? $" (-{DomainCount})"
            : $" ({DomainCount})";

    public string ProxyModeButtonLabel => LocalizationManager.Get("LocModeProxy") + ScopeSuffix;
    public string DirectModeButtonLabel => (HasDomainFilter && LocalizationManager.IsRussian ? "Прямо" : LocalizationManager.Get("LocModeDirect")) + ScopeSuffix;
    public string BlockModeButtonLabel => LocalizationManager.Get("LocModeBlock") + ScopeSuffix;

    public string DomainsTargetSublabel
    {
        get => domainsTargetSublabel;
        private set
        {
            if (SetProperty(ref domainsTargetSublabel, value))
                OnPropertyChanged(nameof(HasDomainsTargetSublabel));
        }
    }

    public bool HasDomainsTargetSublabel => HasDomainFilter && !string.IsNullOrWhiteSpace(domainsTargetSublabel);

    public bool IsDomainsNoOpWarning
    {
        get => isDomainsNoOpWarning;
        private set => SetProperty(ref isDomainsNoOpWarning, value);
    }

    public void RefreshDomainTargetSummary(
        IReadOnlyDictionary<Guid, string> proxyNames,
        RouteAction fallbackAction,
        Guid? fallbackProxyId,
        bool hasLowerRuleForSameApp)
    {
        if (!HasDomainFilter)
        {
            DomainsTargetSublabel = "";
            IsDomainsNoOpWarning = false;
            return;
        }

        var ru = LocalizationManager.IsRussian;
        string ProxyName(Guid? pid) => pid.HasValue && proxyNames.TryGetValue(pid.Value, out var n) ? n : (ru ? "прокси" : "proxy");

        var sameAsFallback = !hasLowerRuleForSameApp &&
            Action == fallbackAction &&
            (Action != RouteAction.Proxy || ProxyId == fallbackProxyId);
        IsDomainsNoOpWarning = sameAsFallback;

        if (sameAsFallback)
        {
            DomainsTargetSublabel = Action switch
            {
                RouteAction.Proxy => ru ? $"⚠ всё в {ProxyName(ProxyId)}" : $"⚠ all -> {ProxyName(ProxyId)}",
                RouteAction.Block => ru ? "⚠ всё блок" : "⚠ all blocked",
                _ => ru ? "⚠ всё напрямую" : "⚠ all direct"
            };
        }
        else if (DomainFilterMode == DomainFilterMode.IncludeOnly)
        {
            DomainsTargetSublabel = Action switch
            {
                RouteAction.Proxy => ru ? $"в {ProxyName(ProxyId)}" : $"-> {ProxyName(ProxyId)}",
                RouteAction.Block => ru ? "блок" : "-> block",
                _ => ru ? "напрямую" : "-> direct"
            };
        }
        else
        {
            var rest = hasLowerRuleForSameApp
                ? (ru ? "след. правило" : "next rule")
                : fallbackAction switch
                {
                    RouteAction.Proxy => ProxyName(fallbackProxyId),
                    RouteAction.Block => ru ? "блок" : "block",
                    _ => ru ? "напрямую" : "direct"
                };
            DomainsTargetSublabel = $"{DomainCount} -> {rest}";
        }
        OnPropertyChanged(nameof(HasDomainsTargetSublabel));
    }

    public string DomainsSummary => DomainCount == 0
        ? LocalizationManager.Get("LocDomainsAll")
        : DomainFilterMode == DomainFilterMode.Exclude
            ? (LocalizationManager.IsRussian ? $"Кроме {DomainCount}" : $"Except {DomainCount}")
            : (LocalizationManager.IsRussian ? $"Только {DomainCount}" : $"Only {DomainCount}");

    public string DomainsTooltip
    {
        get
        {
            var list = GetDomainList();
            if (list.Count == 0)
            {
                return LocalizationManager.IsRussian
                    ? "Весь трафик приложения (без SNI-фильтра). Нажмите карандаш, чтобы ограничить или исключить домены."
                    : "All traffic of this app (no SNI filter). Click edit to target or exclude specific domains.";
            }
            var header = DomainFilterMode == DomainFilterMode.Exclude
                ? (LocalizationManager.IsRussian
                    ? $"Весь трафик, КРОМЕ {list.Count} дом.:"
                    : $"ALL traffic EXCEPT {list.Count} domain(s):")
                : (LocalizationManager.IsRussian
                    ? $"ТОЛЬКО эти {list.Count} дом. (остальной трафик идёт мимо правила):"
                    : $"ONLY these {list.Count} domain(s) (other traffic skips this rule):");
            return header + "\n" + string.Join("\n", list.Take(12)) + (list.Count > 12 ? $"\n... (+{list.Count - 12})" : "");
        }
    }

    public string FallbackProxyIdsText
    {
        get => fallbackProxyIdsText;
        set
        {
            if (SetProperty(ref fallbackProxyIdsText, value))
            {
                OnPropertyChanged(nameof(FallbackCount));
                OnPropertyChanged(nameof(HasFallbacks));
                OnPropertyChanged(nameof(FallbackSummary));
            }
        }
    }

    public IReadOnlyList<Guid> GetFallbackProxyIds()
    {
        if (string.IsNullOrWhiteSpace(fallbackProxyIdsText)) return [];
        return fallbackProxyIdsText
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static token => Guid.TryParse(token, out var g) ? (Guid?)g : null)
            .Where(static g => g.HasValue && g.Value != Guid.Empty)
            .Select(static g => g!.Value)
            .Distinct()
            .ToArray();
    }

    public void SetFallbackProxyIds(IEnumerable<Guid> ids)
    {
        var list = ids
            .Where(id => id != Guid.Empty && id != ProxyId)
            .Distinct()
            .ToArray();
        FallbackProxyIdsText = list.Length == 0 ? "" : string.Join(", ", list);
    }

    public int FallbackCount => GetFallbackProxyIds().Count;
    public bool HasFallbacks => IsProxyMode && FallbackCount > 0;

    public string FallbackSummary => !IsProxyMode
        ? "-"
        : FallbackCount switch
        {
            0 => LocalizationManager.Get("LocFallbackNone"),
            1 => LocalizationManager.IsRussian ? "1 резерв" : "1 backup",
            _ => LocalizationManager.IsRussian ? $"{FallbackCount} рез." : $"{FallbackCount} backups"
        };

    public string FallbackTooltip
    {
        get => fallbackTooltip;
        private set => SetProperty(ref fallbackTooltip, value);
    }

    public void RefreshFallbackTooltip(IReadOnlyDictionary<Guid, string> proxyNames)
    {
        if (!IsProxyMode)
        {
            FallbackTooltip = "Fallback proxies are only active when Mode is set to Proxy.";
            return;
        }
        var ids = GetFallbackProxyIds();
        if (ids.Count == 0)
        {
            FallbackTooltip = "No backup proxies selected. Click edit to configure automatic failover.";
            return;
        }
        var lines = ids.Select((id, i) =>
            $"#{i + 1} {(proxyNames.TryGetValue(id, out var name) ? name : id.ToString()[..8])}");
        FallbackTooltip = "Automatic failover order:\n" + string.Join("\n", lines);
    }
}

public sealed class EditableProxyItem : ObservableObject
{
    private string name = "Proxy";
    private ProxyProtocol protocol = ProxyProtocol.Socks5;
    private string host = "127.0.0.1";
    private ushort port = 1080;
    private string portText = "1080";
    private string? connectAddress;
    private bool hasCredentials;
    private string? outboundInterfaceId;
    private bool strictInterfaceBinding;
    private bool enableUdpAssociate = true;
    private string? managedBy;
    private string? managedKey;
    private bool isCompanionOnline;

    public Guid Id { get; init; } = Guid.NewGuid();

    public string Name
    {
        get => name;
        set
        {
            if (SetProperty(ref name, value))
                OnPropertyChanged(nameof(DisplayLabel));
        }
    }

    public ProxyProtocol Protocol
    {
        get => protocol;
        set
        {
            if (SetProperty(ref protocol, value))
                OnPropertyChanged(nameof(UdpBadge));
        }
    }

    public string Host
    {
        get => host;
        set
        {
            if (SetProperty(ref host, value))
                OnPropertyChanged(nameof(DisplayLabel));
        }
    }

    public ushort Port
    {
        get => port;
        set
        {
            if (SetProperty(ref port, value))
            {
                var asText = value.ToString();
                if (!string.Equals(portText, asText, StringComparison.Ordinal))
                {
                    portText = asText;
                    OnPropertyChanged(nameof(PortText));
                }
                OnPropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    public string PortText
    {
        get => portText;
        set
        {
            if (SetProperty(ref portText, value))
            {
                if (ushort.TryParse(value?.Trim(), out var parsed) && parsed > 0)
                {
                    if (port != parsed)
                    {
                        port = parsed;
                        OnPropertyChanged(nameof(Port));
                        OnPropertyChanged(nameof(DisplayLabel));
                    }
                }
            }
        }
    }

    public bool IsPortTextValid => ushort.TryParse(portText?.Trim(), out var parsed) && parsed > 0;

    public string? ConnectAddress
    {
        get => connectAddress;
        set => SetProperty(ref connectAddress, value);
    }

    public bool HasCredentials
    {
        get => hasCredentials;
        set
        {
            if (SetProperty(ref hasCredentials, value))
                OnPropertyChanged(nameof(AuthBadge));
        }
    }

    public string? OutboundInterfaceId
    {
        get => outboundInterfaceId;
        set => SetProperty(ref outboundInterfaceId, value);
    }

    public bool StrictInterfaceBinding
    {
        get => strictInterfaceBinding;
        set => SetProperty(ref strictInterfaceBinding, value);
    }

    public bool EnableUdpAssociate
    {
        get => enableUdpAssociate;
        set
        {
            if (SetProperty(ref enableUdpAssociate, value))
                OnPropertyChanged(nameof(UdpBadge));
        }
    }

    public string? ManagedBy
    {
        get => managedBy;
        set
        {
            if (SetProperty(ref managedBy, value))
            {
                OnPropertyChanged(nameof(IsManaged));
                OnPropertyChanged(nameof(IsEditable));
                OnPropertyChanged(nameof(IsCompanionOffline));
                OnPropertyChanged(nameof(StatusBadge));
                OnPropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    public string? ManagedKey
    {
        get => managedKey;
        set => SetProperty(ref managedKey, value);
    }

    public bool IsCompanionOnline
    {
        get => isCompanionOnline;
        set
        {
            if (SetProperty(ref isCompanionOnline, value))
            {
                OnPropertyChanged(nameof(IsCompanionOffline));
                OnPropertyChanged(nameof(StatusBadge));
                OnPropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    public bool IsManaged => !string.IsNullOrWhiteSpace(ManagedBy);
    public bool IsEditable => !IsManaged;
    public bool IsCompanionOffline => IsManaged && !IsCompanionOnline;
    public string StatusBadge => IsManaged
        ? (IsCompanionOnline ? "SVPN · ON" : "SVPN · OFF")
        : "MANUAL";
    public string DisplayLabel => IsCompanionOffline
        ? $"{Name} [Offline] ({Host}:{Port})"
        : $"{Name} ({Host}:{Port})";
    public string AuthBadge => HasCredentials ? "Auth" : "No Auth";
    public string UdpBadge => Protocol == ProxyProtocol.Socks5 && EnableUdpAssociate ? "UDP" : "TCP";
}

public sealed class ActivityConnectionRow : ObservableObject
{
    private ActiveConnectionDto dto;
    private string proxyName;

    public ActivityConnectionRow(ActiveConnectionDto dto, string proxyName)
    {
        this.dto = dto;
        this.proxyName = proxyName;
    }

    public ActiveConnectionDto Dto => dto;
    public ulong ConnectionId => dto.ConnectionId;
    public uint ProcessId => dto.ProcessId;
    public string ProcessName => string.IsNullOrWhiteSpace(dto.ProcessName) ? $"PID {dto.ProcessId}" : dto.ProcessName;
    public string Protocol => string.IsNullOrWhiteSpace(dto.Protocol) ? "TCP" : dto.Protocol;
    public string Status => string.IsNullOrWhiteSpace(dto.Status) ? "Active" : dto.Status;
    public bool IsActive => string.Equals(Status, "Active", StringComparison.OrdinalIgnoreCase);
    public string Destination => dto.Destination;
    public string ProxyName => proxyName;
    public long BytesSent => dto.BytesSent;
    public long BytesReceived => dto.BytesReceived;
    public string SentFormatted => FormatBytes(dto.BytesSent);
    public string RecvFormatted => FormatBytes(dto.BytesReceived);
    public string StartedLocal => dto.StartedUtc.ToLocalTime().ToString("HH:mm:ss");

    public void UpdateFrom(ActiveConnectionDto next, string nextProxyName)
    {
        var prev = dto;
        var prevProxy = proxyName;
        dto = next;
        proxyName = nextProxyName;

        if (!string.Equals(prev.Status, next.Status, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(IsActive));
        }
        if (prev.BytesSent != next.BytesSent)
        {
            OnPropertyChanged(nameof(BytesSent));
            OnPropertyChanged(nameof(SentFormatted));
        }
        if (prev.BytesReceived != next.BytesReceived)
        {
            OnPropertyChanged(nameof(BytesReceived));
            OnPropertyChanged(nameof(RecvFormatted));
        }
        if (!string.Equals(prev.Destination, next.Destination, StringComparison.Ordinal))
            OnPropertyChanged(nameof(Destination));
        if (!string.Equals(prev.ProcessName, next.ProcessName, StringComparison.Ordinal))
            OnPropertyChanged(nameof(ProcessName));
        if (!string.Equals(prevProxy, nextProxyName, StringComparison.Ordinal))
            OnPropertyChanged(nameof(ProxyName));
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):F2} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB"
    };
}

public sealed class DiscoveredProxyItem : ObservableObject
{
    private long latencyMs;
    private string? ownerInfo;
    private DateTimeOffset discoveredUtc;
    private bool isAlreadyAdded;

    public DiscoveredProxyItem(DiscoveredProxy source)
    {
        Host = source.Host;
        Port = source.Port;
        Protocol = source.Protocol;
        Source = source.Source;
        latencyMs = source.LatencyMs;
        ownerInfo = source.OwnerInfo;
        discoveredUtc = source.DiscoveredUtc;
    }

    public string Host { get; }
    public ushort Port { get; }
    public ProxyProtocol Protocol { get; }
    public ProxyDiscoverySource Source { get; }

    public long LatencyMs
    {
        get => latencyMs;
        set
        {
            if (SetProperty(ref latencyMs, value))
                OnPropertyChanged(nameof(LatencyLabel));
        }
    }

    public string? OwnerInfo
    {
        get => ownerInfo;
        set
        {
            if (SetProperty(ref ownerInfo, value))
                OnPropertyChanged(nameof(OwnerLabel));
        }
    }

    public DateTimeOffset DiscoveredUtc
    {
        get => discoveredUtc;
        set
        {
            if (SetProperty(ref discoveredUtc, value))
                OnPropertyChanged(nameof(LastSeenLabel));
        }
    }

    public bool IsAlreadyAdded
    {
        get => isAlreadyAdded;
        set
        {
            if (SetProperty(ref isAlreadyAdded, value))
                OnPropertyChanged(nameof(AddButtonText));
        }
    }

    public string EndpointText => $"{Host}:{Port}";
    public string ProtocolLabel => Protocol == ProxyProtocol.Socks5 ? "SOCKS5" : "HTTP";
    public string SourceLabel => Source == ProxyDiscoverySource.Localhost ? "Localhost" : "LAN";
    public string LatencyLabel => $"{LatencyMs} ms";
    public string OwnerLabel => string.IsNullOrWhiteSpace(OwnerInfo)
        ? (Source == ProxyDiscoverySource.Localhost ? "Local process" : "LAN device")
        : OwnerInfo;
    public string LastSeenLabel => DiscoveredUtc.ToLocalTime().ToString("dd.MM HH:mm");
    public string AddButtonText => IsAlreadyAdded
        ? LocalizationManager.Get("LocAddedBadge")
        : LocalizationManager.Get("LocAddOneClick");

    public void NotifyLocalizedChanged() => OnPropertyChanged(nameof(AddButtonText));

    public DiscoveredProxy ToRecord() =>
        new(Host, Port, Protocol, Source, LatencyMs, OwnerInfo, DiscoveredUtc);
}

public sealed class EditableSplitDnsItem : ObservableObject
{
    private string suffix = "corp.local";
    private string resolverIp = "10.0.0.53";
    private ushort resolverPort = 53;

    public string Suffix
    {
        get => suffix;
        set => SetProperty(ref suffix, value);
    }

    public string ResolverIp
    {
        get => resolverIp;
        set => SetProperty(ref resolverIp, value);
    }

    public ushort ResolverPort
    {
        get => resolverPort;
        set => SetProperty(ref resolverPort, value);
    }
}

public sealed record RunningProcessChoice(
    int Pid,
    string Name,
    string ExecutablePath,
    string WindowTitle,
    int InstanceCount,
    ImageSource? Icon)
{
    public string DisplayName => InstanceCount > 1 ? $"{Name} ({InstanceCount})" : Name;
}

public sealed record UiSmokeSnapshot(
    bool Connected,
    string ServiceState,
    string TransportProtection,
    string DnsMode,
    string DnsProtection,
    string BootProtection,
    ulong PolicyGeneration,
    ulong DriverGeneration,
    int RuleCount,
    int ProxyCount,
    string BadgeTitle,
    string BadgeKind,
    bool CallerIsAdmin,
    string? LastError);

public sealed partial class MainViewModel : ObservableObject
{
    public const int MaxActivityRows = 1500;
    private static readonly Guid DefaultTestBenchRuleId = Guid.Parse("A1000000-0000-4000-8000-000000000001");

    private readonly Dictionary<Guid, Guid> rulePreferredProxies = new();
    private ServiceStatusDto? currentStatus;
    private DnsStatsDto? currentDnsStats;
    private PolicyDefinition? loadedPolicy;
    private bool isConnected;
    private string badgeTitle = "Disconnected";
    private string badgeDetail = "Connecting to AppRoute service...";
    private ProtectionBadgeKind badgeKind = ProtectionBadgeKind.Inactive;
    private string activityNotice = "Ready.";
    private EditableRuleItem? selectedRule;
    private EditableProxyItem? selectedProxy;
    private EditableProxyItem editingProxy;
    private bool isNewProxyDraft = true;
    private bool hasUnsavedProxyChanges;
    private bool hasUnsavedPolicyChanges;
    private ActivityConnectionRow? selectedConnection;
    private DateTimeOffset? activityClearedAfterUtc;
    private string activityCountSummary = "0 ACTIVE · 0 RECENT";
    private bool isActivityTabActive;
    private bool isCompanionOnline;
    private string companionStatusBadge = "SVPN: OFFLINE";
    private string companionDetailText = "StrangeVPN companion not active. Start and connect StrangeVPN to auto-sync routes.";
    private bool? lastCompanionOnlineState;
    private HashSet<Guid> lastOnlineCompanionProxyIds = [];
    private bool companionSyncInProgress;
    private bool refreshInProgress;
    private readonly SemaphoreSlim policyApplyGate = new(1, 1);
    private readonly SemaphoreSlim dnsApplyGate = new(1, 1);
    private ulong lastSentPolicyGeneration;
    private bool dnsConfigHydrated;
    private EditableSplitDnsItem? selectedSplitDnsRule;
    private RunningProcessChoice? selectedRunningProcess;
    private string newRuleExePath = "";
    private string previewDestIp = "1.1.1.1";
    private string previewDestPort = "443";
    private string previewSummary = "Enter an executable path to preview route resolution.";
    private string secretUserName = "";
    private string secretPassword = "";
    private string testTargetHost = "1.1.1.1";
    private string testTargetPortText = "443";
    private string proxyTestSummary = "Not tested yet. You can verify any proxy before adding it.";
    private string proxyTestState = "Idle"; // Idle, Testing, Ok, Fail
    private bool isDiscovering;
    private double discoveryProgressPercent;
    private string discoveryStatusText = "Ready to scan localhost and LAN for open passwordless proxies.";
    private string lanScanPortsText = string.Join(", ", ProxyDiscovery.DefaultLanPorts);
    private CancellationTokenSource? discoveryCts;

    // DNS settings + dirty guards (prevents 2s refresh from reverting user edits!)
    private bool useGlobalSecureDns;
    private bool? lastServerUseGlobalSecureDns;
    private bool dnsSettingsDirty;
    private Guid? selectedDnsProxyId;
    private string dohHost = "dns.quad9.net";
    private string dohPortText = "443";
    private string dohPath = "/dns-query";
    private string dohBootstrapIp = "9.9.9.9";
    private bool applyHostAdapterDns = true;
    private bool enforceWfpPortGuard = true;
    private string newSplitSuffix = "";
    private string newSplitResolverIp = "10.0.0.53";
    private string newSplitResolverPortText = "53";
    private string dnsRestoreSummary = "No DNS restore executed in this session.";

    // Boot guard + dirty guard
    private bool globalBootGuard;
    private bool? lastServerBootGuard;
    private bool bootGuardDirty;

    // Built-in Test Bench state
    private string? testBenchExePath;
    private ImageSource? testBenchIcon;
    private bool isTestBenchRunning;
    private string testBenchEgressIp = "--";
    private string testBenchEgressState = "Idle"; // Idle, Running, Ok, Fail
    private string testBenchStatusTooltip = "Run all 6 probes using AppRouteTestApp.exe through this rule's active route.";
    private CancellationTokenSource? testBenchCts;
    private Process? activeTestBenchProcess;
    private bool suppressDirtyTracking;
    private bool testBenchRuleEdited;
    private bool isServiceTransitioning;
    private string serviceTransitionText = "";
    private const string WindowsServiceName = "AppRouteLabService";
    private AppThemePreference themePreference = AppThemePreference.Auto;
    private AppLanguage languagePreference = AppLanguage.En;

    public EditableRuleItem GlobalRoute { get; }

    public MainViewModel()
    {
        GlobalRoute = new EditableRuleItem
        {
            Id = CompiledPolicy.GlobalDefaultRuleId,
            IsGlobalDefault = true,
            Priority = -1,
            Action = RouteAction.Direct,
            AllowUdp = true,
            IncludeChildren = true
        };
        HookRule(GlobalRoute);

        editingProxy = CreateBlankProxyDraft();
        HookEditingProxy(editingProxy);

        TestBenchProbes =
        [
            new TestBenchProbeItem("http", "HTTP", "HTTP / External IP"),
            new TestBenchProbeItem("sysdns", "DNS", "DNS (System OS)"),
            new TestBenchProbeItem("udpdns", "UDP53", "DNS (Raw UDP:53)"),
            new TestBenchProbeItem("quic", "QUIC", "QUIC / HTTP3 (UDP:443)"),
            new TestBenchProbeItem("tcp", "TCP", "TCP + TLS"),
            new TestBenchProbeItem("child", "CHILD", "Child Process Inheritance")
        ];

        testBenchExePath = TestBenchLocator.FindExecutablePath();
        if (!string.IsNullOrWhiteSpace(testBenchExePath))
            testBenchIcon = AppIconCache.GetIcon(testBenchExePath);

        RefreshCommand = new AsyncRelayCommand(_ => RefreshAsync(includePolicySync: true, forceActivityRefresh: true));
        ToggleServiceCommand = new AsyncRelayCommand(_ => ToggleServiceAsync(), _ => !IsServiceTransitioning);
        SetThemeAutoCommand = new RelayCommand(_ => SetThemePreference(AppThemePreference.Auto));
        SetThemeDarkCommand = new RelayCommand(_ => SetThemePreference(AppThemePreference.Dark));
        SetThemeLightCommand = new RelayCommand(_ => SetThemePreference(AppThemePreference.Light));
        SetLangEnCommand = new RelayCommand(_ => SetLanguage(AppLanguage.En));
        SetLangRuCommand = new RelayCommand(_ => SetLanguage(AppLanguage.Ru));
        ThemeManager.ThemeChanged += _ => Dispatch(() =>
        {
            OnPropertyChanged(nameof(ThemeStatusSummary));
            NotifyTelemetryThemeOrLanguageChanged();
        });
        LocalizationManager.LanguageChanged += _ => Dispatch(RefreshLocalizedProperties);
        AddRuleCommand = new RelayCommand(_ => AddRule());
        AddSelectedProcessCommand = new RelayCommand(_ => AddSelectedProcess(), _ => SelectedRunningProcess is not null);
        MoveRuleUpCommand = new RelayCommand(_ => MoveRule(-1), _ => CanMoveSelectedRule(-1));
        MoveRuleDownCommand = new RelayCommand(_ => MoveRule(1), _ => CanMoveSelectedRule(1));
        RemoveRuleCommand = new RelayCommand(_ => RemoveRule(), _ => SelectedRule is { IsBuiltInTestBench: false });
        ApplyPolicyCommand = new AsyncRelayCommand(_ => ApplyPolicyAsync(), _ => HasUnsavedPolicyChanges);
        PreviewRuleCommand = new RelayCommand(_ => UpdatePreview());
        AddProxyCommand = new RelayCommand(_ => BeginNewProxyDraft());
        CommitDraftProxyCommand = new AsyncRelayCommand(_ => CommitDraftProxyAsync(), _ => IsNewProxyDraft);
        CancelNewProxyDraftCommand = new RelayCommand(_ => CancelNewProxyDraft(), _ => IsNewProxyDraft && Proxies.Count > 0);
        SaveSelectedProxyCommand = new AsyncRelayCommand(_ => SaveSelectedProxyAsync(), _ => !IsNewProxyDraft && SelectedProxy is { IsEditable: true } && HasUnsavedProxyChanges);
        RevertSelectedProxyCommand = new RelayCommand(_ => RevertSelectedProxy(), _ => !IsNewProxyDraft && SelectedProxy is { IsEditable: true } && HasUnsavedProxyChanges);
        RemoveProxyCommand = new AsyncRelayCommand(_ => RemoveProxyAsync(), _ => SelectedProxy is not null && !SelectedProxy.IsManaged);
        SaveSecretCommand = new AsyncRelayCommand(_ => SaveProxySecretAsync(), _ => SelectedProxy is not null && !IsNewProxyDraft && !SelectedProxy.IsManaged);
        DeleteSecretCommand = new AsyncRelayCommand(_ => DeleteProxySecretAsync(), _ => SelectedProxy is not null && !IsNewProxyDraft && !SelectedProxy.IsManaged);
        TestProxyCommand = new AsyncRelayCommand(_ => TestEditingProxyAsync());
        DiscoverLocalhostCommand = new AsyncRelayCommand(_ => DiscoverLocalhostAsync(), _ => !IsDiscovering);
        DiscoverLanCommand = new AsyncRelayCommand(_ => DiscoverLanAsync(), _ => !IsDiscovering);
        CancelDiscoveryCommand = new RelayCommand(_ => CancelDiscovery(), _ => IsDiscovering);
        ClearDiscoveredCommand = new RelayCommand(_ => ClearDiscoveredProxies(), _ => !IsDiscovering && DiscoveredProxies.Count > 0);
        AddSplitDnsCommand = new RelayCommand(_ => AddSplitDnsRule());
        RemoveSplitDnsCommand = new RelayCommand(_ => RemoveSplitDnsRule(), _ => SelectedSplitDnsRule is not null);
        ApplyDnsCommand = new AsyncRelayCommand(_ => ApplyDnsAsync());
        RestoreDnsCommand = new AsyncRelayCommand(_ => RestoreDnsAsync());
        DisconnectConnectionCommand = new AsyncRelayCommand(_ => DisconnectSelectedAsync(), _ => SelectedConnection is { IsActive: true });
        ClearActivityCommand = new RelayCommand(_ => ClearActivityHistory());
        ApplyBootGuardCommand = new AsyncRelayCommand(_ => ApplyBootGuardAsync());
        RefreshProcessesCommand = new RelayCommand(_ => RefreshRunningProcesses());
        RunTestBenchCommand = new AsyncRelayCommand(_ => RunOrCancelTestBenchAsync(), _ => TestBenchAvailable);
        OpenTestBenchCommand = new RelayCommand(_ => OpenTestBenchWindow(), _ => TestBenchAvailable);
        InitializeTelemetry();

        LoadPersistedUiState();
        EnsureBuiltInTestBenchRule();
    }

    /// <summary>
    /// Optional UI hook invoked before saving/applying so MainWindow can commit any focused TextBox or DataGrid cell.
    /// </summary>
    public Action? CommitPendingUiEdits { get; set; }

    public ObservableCollection<EditableRuleItem> Rules { get; } = [];
    public ObservableCollection<EditableProxyItem> Proxies { get; } = [];
    public ObservableCollection<DiscoveredProxyItem> DiscoveredProxies { get; } = [];
    public ObservableCollection<EditableSplitDnsItem> SplitDnsRules { get; } = [];
    public ObservableCollection<ActivityConnectionRow> ActiveConnections { get; } = [];
    public ObservableCollection<RunningProcessChoice> RunningProcesses { get; } = [];
    public ObservableCollection<TestBenchProbeItem> TestBenchProbes { get; }

    public RouteAction[] AvailableRuleActions { get; } = [RouteAction.Proxy, RouteAction.Direct, RouteAction.Block];
    public ProxyProtocol[] AvailableProtocols { get; } = [ProxyProtocol.Socks5, ProxyProtocol.HttpConnect, ProxyProtocol.HttpsConnect];

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand ToggleServiceCommand { get; }
    public RelayCommand SetThemeAutoCommand { get; }
    public RelayCommand SetThemeDarkCommand { get; }
    public RelayCommand SetThemeLightCommand { get; }
    public RelayCommand SetLangEnCommand { get; }
    public RelayCommand SetLangRuCommand { get; }

    public AppThemePreference ThemePreference => themePreference;
    public bool IsThemeAuto => themePreference == AppThemePreference.Auto;
    public bool IsThemeDark => themePreference == AppThemePreference.Dark;
    public bool IsThemeLight => themePreference == AppThemePreference.Light;

    public AppLanguage LanguagePreference => languagePreference;
    public bool IsLangEn => languagePreference == AppLanguage.En;
    public bool IsLangRu => languagePreference == AppLanguage.Ru;

    public string ThemeStatusSummary => LocalizationManager.IsRussian
        ? themePreference switch
        {
            AppThemePreference.Dark => "Активна тёмная тема (Obsidian).",
            AppThemePreference.Light => "Активна светлая тема (Crystal).",
            _ => $"Тема следует за Windows (сейчас {(ThemeManager.IsDarkEffective ? "Тёмная" : "Светлая")})."
        }
        : themePreference switch
        {
            AppThemePreference.Dark => "Dark (Obsidian) theme active.",
            AppThemePreference.Light => "Light (Crystal) theme active.",
            _ => $"Following Windows system theme (currently {(ThemeManager.IsDarkEffective ? "Dark" : "Light")})."
        };

    public void SetLanguage(AppLanguage language)
    {
        languagePreference = language;
        LocalizationManager.ApplyLanguage(language);
        OnPropertyChanged(nameof(LanguagePreference));
        OnPropertyChanged(nameof(IsLangEn));
        OnPropertyChanged(nameof(IsLangRu));
        SaveUiPreferences();
        ActivityNotice = language == AppLanguage.Ru
            ? "Язык интерфейса переключён на Русский."
            : "Interface language switched to English.";
    }

    private void RefreshLocalizedProperties()
    {
        OnPropertyChanged(nameof(ThemeStatusSummary));
        OnPropertyChanged(nameof(ToggleServiceButtonText));
        OnPropertyChanged(nameof(TestBenchRunButtonText));
        OnPropertyChanged(nameof(ProxySaveStateLabel));
        OnPropertyChanged(nameof(PolicySaveStateLabel));
        OnPropertyChanged(nameof(ProxyEditorHeader));
        OnPropertyChanged(nameof(CallerRoleText));
        ApplyBadge(CurrentStatus, IsConnected);
        GlobalRoute.NotifyLocalizedChanged();
        foreach (var r in Rules)
            r.NotifyLocalizedChanged();
        foreach (var d in DiscoveredProxies)
            d.NotifyLocalizedChanged();
        RefreshAllRuleTooltips();
        NotifyTelemetryThemeOrLanguageChanged();
    }

    public void SetThemePreference(AppThemePreference preference)
    {
        themePreference = preference;
        ThemeManager.ApplyTheme(preference);
        OnPropertyChanged(nameof(ThemePreference));
        OnPropertyChanged(nameof(IsThemeAuto));
        OnPropertyChanged(nameof(IsThemeDark));
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(ThemeStatusSummary));
        SaveUiPreferences();
        ActivityNotice = LocalizationManager.IsRussian
            ? preference switch
            {
                AppThemePreference.Light => "Тема переключена на Светлую (Crystal).",
                AppThemePreference.Dark => "Тема переключена на Тёмную (Obsidian).",
                _ => $"Тема: Авто (как в Windows: {(ThemeManager.IsDarkEffective ? "Тёмная" : "Светлая")})."
            }
            : preference switch
            {
                AppThemePreference.Light => "Theme switched to Light (Crystal).",
                AppThemePreference.Dark => "Theme switched to Dark (Obsidian).",
                _ => $"Theme set to Auto (Windows system: {(ThemeManager.IsDarkEffective ? "Dark" : "Light")})."
            };
    }
    public RelayCommand AddRuleCommand { get; }
    public RelayCommand AddSelectedProcessCommand { get; }
    public RelayCommand MoveRuleUpCommand { get; }
    public RelayCommand MoveRuleDownCommand { get; }
    public RelayCommand RemoveRuleCommand { get; }
    public AsyncRelayCommand ApplyPolicyCommand { get; }
    public RelayCommand PreviewRuleCommand { get; }
    public RelayCommand AddProxyCommand { get; }
    public AsyncRelayCommand CommitDraftProxyCommand { get; }
    public RelayCommand CancelNewProxyDraftCommand { get; }
    public AsyncRelayCommand SaveSelectedProxyCommand { get; }
    public RelayCommand RevertSelectedProxyCommand { get; }
    public AsyncRelayCommand RemoveProxyCommand { get; }
    public AsyncRelayCommand SaveSecretCommand { get; }
    public AsyncRelayCommand DeleteSecretCommand { get; }
    public AsyncRelayCommand TestProxyCommand { get; }
    public AsyncRelayCommand DiscoverLocalhostCommand { get; }
    public AsyncRelayCommand DiscoverLanCommand { get; }
    public RelayCommand CancelDiscoveryCommand { get; }
    public RelayCommand ClearDiscoveredCommand { get; }
    public RelayCommand AddSplitDnsCommand { get; }
    public RelayCommand RemoveSplitDnsCommand { get; }
    public AsyncRelayCommand ApplyDnsCommand { get; }
    public AsyncRelayCommand RestoreDnsCommand { get; }
    public AsyncRelayCommand DisconnectConnectionCommand { get; }
    public RelayCommand ClearActivityCommand { get; }
    public AsyncRelayCommand ApplyBootGuardCommand { get; }
    public RelayCommand RefreshProcessesCommand { get; }
    public AsyncRelayCommand RunTestBenchCommand { get; }
    public RelayCommand OpenTestBenchCommand { get; }

    public bool TestBenchAvailable => !string.IsNullOrWhiteSpace(testBenchExePath) && File.Exists(testBenchExePath);
    public string? TestBenchExePath => testBenchExePath;
    public ImageSource? TestBenchIcon => testBenchIcon;

    public bool IsTestBenchRunning
    {
        get => isTestBenchRunning;
        private set
        {
            if (SetProperty(ref isTestBenchRunning, value))
                OnPropertyChanged(nameof(TestBenchRunButtonText));
        }
    }

    public string TestBenchRunButtonText => IsTestBenchRunning
        ? LocalizationManager.Get("LocStopBtn")
        : LocalizationManager.Get("LocTestBtn");

    public string TestBenchEgressIp
    {
        get => testBenchEgressIp;
        private set => SetProperty(ref testBenchEgressIp, value);
    }

    public string TestBenchEgressState
    {
        get => testBenchEgressState;
        private set => SetProperty(ref testBenchEgressState, value);
    }

    public string TestBenchStatusTooltip
    {
        get => testBenchStatusTooltip;
        private set => SetProperty(ref testBenchStatusTooltip, value);
    }

    public bool IsActivityTabActive
    {
        get => isActivityTabActive;
        set
        {
            if (SetProperty(ref isActivityTabActive, value) && value)
                _ = RefreshConnectionsOnlyAsync();
        }
    }

    public bool IsConnected
    {
        get => isConnected;
        private set
        {
            if (SetProperty(ref isConnected, value))
            {
                OnPropertyChanged(nameof(IsServiceRunning));
                OnPropertyChanged(nameof(ToggleServiceButtonText));
            }
        }
    }

    public bool IsServiceRunning => IsConnected;

    public bool IsServiceTransitioning
    {
        get => isServiceTransitioning;
        private set
        {
            if (SetProperty(ref isServiceTransitioning, value))
            {
                OnPropertyChanged(nameof(ToggleServiceButtonText));
                ToggleServiceCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ToggleServiceButtonText => IsServiceTransitioning
        ? serviceTransitionText
        : (IsServiceRunning ? LocalizationManager.Get("LocStopService") : LocalizationManager.Get("LocStartService"));

    public ProtectionBadgeKind BadgeKind
    {
        get => badgeKind;
        private set => SetProperty(ref badgeKind, value);
    }

    public string BadgeTitle
    {
        get => badgeTitle;
        private set => SetProperty(ref badgeTitle, value);
    }

    public string BadgeDetail
    {
        get => badgeDetail;
        private set => SetProperty(ref badgeDetail, value);
    }

    public string ActivityNotice
    {
        get => activityNotice;
        private set => SetProperty(ref activityNotice, value);
    }

    public ServiceStatusDto? CurrentStatus
    {
        get => currentStatus;
        private set
        {
            if (SetProperty(ref currentStatus, value))
            {
                OnPropertyChanged(nameof(ServiceStateText));
                OnPropertyChanged(nameof(DriverSummaryText));
                OnPropertyChanged(nameof(TransportText));
                OnPropertyChanged(nameof(DnsSummaryText));
                OnPropertyChanged(nameof(BootSummaryText));
                OnPropertyChanged(nameof(CallerRoleText));
            }
        }
    }

    public DnsStatsDto? CurrentDnsStats
    {
        get => currentDnsStats;
        private set
        {
            if (SetProperty(ref currentDnsStats, value))
                OnPropertyChanged(nameof(DnsStatsDetailText));
        }
    }

    public string ServiceStateText => CurrentStatus is null
        ? "Disconnected"
        : $"{CurrentStatus.State} (PolicyGen={CurrentStatus.PolicyGeneration})";

    public string DriverSummaryText => CurrentStatus is null
        ? "Unavailable"
        : $"Backend={CurrentStatus.InterceptBackend}, Gen={CurrentStatus.DriverGeneration}, Rules={CurrentStatus.KernelRules}, LiveRoutes={CurrentStatus.LiveRoutes}, RelayHealthy={(CurrentStatus.RelayHealthy ? "Yes" : "No")}" +
          (CurrentStatus.VpnConflictDetected ? $" | VPN CONFLICT: {CurrentStatus.VpnConflictDetail}" : "");

    public string TransportText => CurrentStatus is null
        ? "Inactive"
        : $"{CurrentStatus.TransportProtection} (Guards={CurrentStatus.PersistentGuards}, ActiveFlows={CurrentStatus.ActiveRelayConnections})";

    public string DnsSummaryText => CurrentStatus is null
        ? "Unknown"
        : $"{CurrentStatus.DnsMode} ({CurrentStatus.DnsProtection})";

    public string BootSummaryText => CurrentStatus is null
        ? "Unknown"
        : CurrentStatus.BootProtection.ToString();

    public string CallerRoleText => CurrentStatus is null || CurrentStatus.CallerIsAdmin
        ? ""
        : (LocalizationManager.IsRussian
            ? "Режим только чтения (запустите от имени администратора для изменений)"
            : "Read-Only mode (launch as Administrator to edit rules)");

    public string DnsStatsDetailText => CurrentDnsStats is null
        ? "No DNS telemetry."
        : $"Mode={CurrentDnsStats.Mode}, Listening={CurrentDnsStats.ResolverRunning} (port {CurrentDnsStats.ListenPort}), WFP Guards={CurrentDnsStats.WfpDnsGuardFilters}, Total={CurrentDnsStats.TotalQueries}, CacheHits={CurrentDnsStats.CacheHits}, DoH={CurrentDnsStats.DohQueries}, PerApp={CurrentDnsStats.PerAppDnsQueries}, Split={CurrentDnsStats.SplitDnsQueries}, TruncatedUDP={CurrentDnsStats.TruncatedUdpReplies}, TCP={CurrentDnsStats.TcpQueries}, Failed={CurrentDnsStats.FailedQueries}";

    public EditableRuleItem? SelectedRule
    {
        get => selectedRule;
        set
        {
            if (SetProperty(ref selectedRule, value))
            {
                MoveRuleUpCommand.RaiseCanExecuteChanged();
                MoveRuleDownCommand.RaiseCanExecuteChanged();
                RemoveRuleCommand.RaiseCanExecuteChanged();
                if (value is not null && !string.IsNullOrWhiteSpace(value.ExecutablePath))
                {
                    NewRuleExePath = value.ExecutablePath;
                    UpdatePreview();
                }
            }
        }
    }

    public EditableProxyItem? SelectedProxy
    {
        get => selectedProxy;
        set
        {
            if (SetProperty(ref selectedProxy, value))
            {
                if (value is not null)
                {
                    IsNewProxyDraft = false;
                    EditingProxy = value;
                    SecretUserName = "";
                    SecretPassword = "";
                    ProxyTestState = "Idle";
                    ProxyTestSummary = "Click 'Test Proxy' to verify connectivity and egress IP.";
                }
                RemoveProxyCommand.RaiseCanExecuteChanged();
                SaveSecretCommand.RaiseCanExecuteChanged();
                DeleteSecretCommand.RaiseCanExecuteChanged();
                SaveSelectedProxyCommand.RaiseCanExecuteChanged();
                RevertSelectedProxyCommand.RaiseCanExecuteChanged();
                CancelNewProxyDraftCommand.RaiseCanExecuteChanged();
                RecomputeUnsavedStates();
            }
        }
    }

    public EditableProxyItem EditingProxy
    {
        get => editingProxy;
        private set
        {
            if (ReferenceEquals(editingProxy, value)) return;
            UnhookEditingProxy(editingProxy);
            SetProperty(ref editingProxy, value);
            HookEditingProxy(editingProxy);
            OnPropertyChanged(nameof(ProxyEditorHeader));
            OnPropertyChanged(nameof(ShowExistingProxySaveBar));
            RecomputeUnsavedStates();
        }
    }

    public bool IsNewProxyDraft
    {
        get => isNewProxyDraft;
        private set
        {
            if (SetProperty(ref isNewProxyDraft, value))
            {
                OnPropertyChanged(nameof(ProxyEditorHeader));
                OnPropertyChanged(nameof(ShowExistingProxySaveBar));
                CommitDraftProxyCommand.RaiseCanExecuteChanged();
                CancelNewProxyDraftCommand.RaiseCanExecuteChanged();
                SaveSelectedProxyCommand.RaiseCanExecuteChanged();
                RevertSelectedProxyCommand.RaiseCanExecuteChanged();
                SaveSecretCommand.RaiseCanExecuteChanged();
                DeleteSecretCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool ShowExistingProxySaveBar => !IsNewProxyDraft && EditingProxy.IsEditable;

    public bool HasUnsavedProxyChanges
    {
        get => hasUnsavedProxyChanges;
        private set
        {
            if (SetProperty(ref hasUnsavedProxyChanges, value))
            {
                OnPropertyChanged(nameof(ProxySaveStateLabel));
                SaveSelectedProxyCommand.RaiseCanExecuteChanged();
                RevertSelectedProxyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ProxySaveStateLabel => HasUnsavedProxyChanges
        ? LocalizationManager.Get("LocProxyUnsaved")
        : LocalizationManager.Get("LocProxySavedActive");

    public bool HasUnsavedPolicyChanges
    {
        get => hasUnsavedPolicyChanges;
        private set
        {
            if (SetProperty(ref hasUnsavedPolicyChanges, value))
            {
                OnPropertyChanged(nameof(PolicySaveStateLabel));
                ApplyPolicyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string PolicySaveStateLabel => HasUnsavedPolicyChanges
        ? "Unsaved rule changes (click Apply Policy)"
        : "Policy applied";

    public string ProxyEditorHeader => IsNewProxyDraft
        ? LocalizationManager.Get("LocProxyEditorNew")
        : LocalizationManager.Format("LocProxyEditorEdit", EditingProxy.Name.ToUpperInvariant());

    public ActivityConnectionRow? SelectedConnection
    {
        get => selectedConnection;
        set
        {
            if (SetProperty(ref selectedConnection, value))
                DisconnectConnectionCommand.RaiseCanExecuteChanged();
        }
    }

    public string ActivityCountSummary
    {
        get => activityCountSummary;
        private set => SetProperty(ref activityCountSummary, value);
    }

    public bool IsCompanionOnline
    {
        get => isCompanionOnline;
        private set => SetProperty(ref isCompanionOnline, value);
    }

    public string CompanionStatusBadge
    {
        get => companionStatusBadge;
        private set => SetProperty(ref companionStatusBadge, value);
    }

    public string CompanionDetailText
    {
        get => companionDetailText;
        private set => SetProperty(ref companionDetailText, value);
    }

    public EditableSplitDnsItem? SelectedSplitDnsRule
    {
        get => selectedSplitDnsRule;
        set
        {
            if (SetProperty(ref selectedSplitDnsRule, value))
                RemoveSplitDnsCommand.RaiseCanExecuteChanged();
        }
    }

    public RunningProcessChoice? SelectedRunningProcess
    {
        get => selectedRunningProcess;
        set
        {
            if (SetProperty(ref selectedRunningProcess, value))
                AddSelectedProcessCommand.RaiseCanExecuteChanged();
        }
    }

    public string NewRuleExePath
    {
        get => newRuleExePath;
        set
        {
            if (SetProperty(ref newRuleExePath, value))
                UpdatePreview();
        }
    }

    public string PreviewDestIp
    {
        get => previewDestIp;
        set
        {
            if (SetProperty(ref previewDestIp, value))
                UpdatePreview();
        }
    }

    public string PreviewDestPort
    {
        get => previewDestPort;
        set
        {
            if (SetProperty(ref previewDestPort, value))
                UpdatePreview();
        }
    }

    public string PreviewSummary
    {
        get => previewSummary;
        private set => SetProperty(ref previewSummary, value);
    }

    public string SecretUserName
    {
        get => secretUserName;
        set => SetProperty(ref secretUserName, value);
    }

    public string SecretPassword
    {
        get => secretPassword;
        set => SetProperty(ref secretPassword, value);
    }

    public string TestTargetHost
    {
        get => testTargetHost;
        set => SetProperty(ref testTargetHost, value);
    }

    public string TestTargetPortText
    {
        get => testTargetPortText;
        set => SetProperty(ref testTargetPortText, value);
    }

    public string ProxyTestSummary
    {
        get => proxyTestSummary;
        private set => SetProperty(ref proxyTestSummary, value);
    }

    public string ProxyTestState
    {
        get => proxyTestState;
        private set => SetProperty(ref proxyTestState, value);
    }

    public bool IsDiscovering
    {
        get => isDiscovering;
        private set
        {
            if (SetProperty(ref isDiscovering, value))
            {
                DiscoverLocalhostCommand.RaiseCanExecuteChanged();
                DiscoverLanCommand.RaiseCanExecuteChanged();
                CancelDiscoveryCommand.RaiseCanExecuteChanged();
                ClearDiscoveredCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public double DiscoveryProgressPercent
    {
        get => discoveryProgressPercent;
        private set => SetProperty(ref discoveryProgressPercent, value);
    }

    public string DiscoveryStatusText
    {
        get => discoveryStatusText;
        private set => SetProperty(ref discoveryStatusText, value);
    }

    public string LanScanPortsText
    {
        get => lanScanPortsText;
        set
        {
            if (SetProperty(ref lanScanPortsText, value))
                SaveUiPreferences();
        }
    }

    public bool UseGlobalSecureDns
    {
        get => useGlobalSecureDns;
        set
        {
            if (SetProperty(ref useGlobalSecureDns, value) && !suppressDirtyTracking)
                dnsSettingsDirty = true;
        }
    }

    public Guid? SelectedDnsProxyId
    {
        get => selectedDnsProxyId;
        set
        {
            if (SetProperty(ref selectedDnsProxyId, value) && !suppressDirtyTracking)
                dnsSettingsDirty = true;
        }
    }

    public string DohHost
    {
        get => dohHost;
        set
        {
            if (SetProperty(ref dohHost, value) && !suppressDirtyTracking)
                dnsSettingsDirty = true;
        }
    }

    public string DohPortText
    {
        get => dohPortText;
        set
        {
            if (SetProperty(ref dohPortText, value) && !suppressDirtyTracking)
                dnsSettingsDirty = true;
        }
    }

    public string DohPath
    {
        get => dohPath;
        set
        {
            if (SetProperty(ref dohPath, value) && !suppressDirtyTracking)
                dnsSettingsDirty = true;
        }
    }

    public string DohBootstrapIp
    {
        get => dohBootstrapIp;
        set
        {
            if (SetProperty(ref dohBootstrapIp, value) && !suppressDirtyTracking)
                dnsSettingsDirty = true;
        }
    }

    public bool ApplyHostAdapterDns
    {
        get => applyHostAdapterDns;
        set
        {
            if (SetProperty(ref applyHostAdapterDns, value) && !suppressDirtyTracking)
                dnsSettingsDirty = true;
        }
    }

    public bool EnforceWfpPortGuard
    {
        get => enforceWfpPortGuard;
        set
        {
            if (SetProperty(ref enforceWfpPortGuard, value) && !suppressDirtyTracking)
                dnsSettingsDirty = true;
        }
    }

    public string NewSplitSuffix
    {
        get => newSplitSuffix;
        set => SetProperty(ref newSplitSuffix, value);
    }

    public string NewSplitResolverIp
    {
        get => newSplitResolverIp;
        set => SetProperty(ref newSplitResolverIp, value);
    }

    public string NewSplitResolverPortText
    {
        get => newSplitResolverPortText;
        set => SetProperty(ref newSplitResolverPortText, value);
    }

    public string DnsRestoreSummary
    {
        get => dnsRestoreSummary;
        private set => SetProperty(ref dnsRestoreSummary, value);
    }

    public bool GlobalBootGuard
    {
        get => globalBootGuard;
        set
        {
            if (SetProperty(ref globalBootGuard, value) && !suppressDirtyTracking)
                bootGuardDirty = true;
        }
    }

    public async Task ToggleServiceAsync()
    {
        if (IsServiceTransitioning) return;

        var stateBefore = await Task.Run(() => QueryWindowsServiceState(WindowsServiceName));
        if (stateBefore == WindowsServiceState.NotInstalled)
        {
            ActivityNotice = $"Windows service '{WindowsServiceName}' is not installed on this PC.";
            return;
        }

        var shouldStop = stateBefore is WindowsServiceState.Running or WindowsServiceState.StartPending or WindowsServiceState.Paused
                         || (stateBefore == WindowsServiceState.Unknown && IsConnected);

        serviceTransitionText = shouldStop
            ? LocalizationManager.Get("LocStopping")
            : LocalizationManager.Get("LocStarting");
        IsServiceTransitioning = true;
        ActivityNotice = shouldStop
            ? "Stopping AppRoute background service..."
            : "Starting AppRoute background service...";

        try
        {
            var verb = shouldStop ? "stop" : "start";
            var controlResult = await Task.Run(() => RunServiceControl(WindowsServiceName, verb));
            if (controlResult.CanceledByUac)
            {
                ActivityNotice = "Service action canceled by UAC prompt.";
                return;
            }
            if (!controlResult.Succeeded)
            {
                ActivityNotice = $"Failed to {verb} service: {controlResult.ErrorMessage}";
                return;
            }

            var targetState = shouldStop ? WindowsServiceState.Stopped : WindowsServiceState.Running;
            var deadline = DateTime.UtcNow.AddSeconds(12);
            var finalState = WindowsServiceState.Unknown;
            while (DateTime.UtcNow < deadline)
            {
                finalState = await Task.Run(() => QueryWindowsServiceState(WindowsServiceName));
                if (finalState == targetState)
                    break;
                await Task.Delay(300);
            }

            if (!shouldStop)
                await Task.Delay(500); // Give IPC named pipe a moment to come online.

            await RefreshAsync(includePolicySync: !shouldStop, forceActivityRefresh: true);

            if (shouldStop)
            {
                ActivityNotice = finalState == WindowsServiceState.Stopped || !IsConnected
                    ? "AppRoute service stopped. Tunnel and routing are now OFF."
                    : "Stop requested; service is still shutting down.";
            }
            else
            {
                ActivityNotice = IsConnected
                    ? "AppRoute service started and reconnected."
                    : finalState == WindowsServiceState.Running
                        ? "Service started; click Refresh if status has not updated yet."
                        : "Start requested; service did not report Running within 12s.";
            }
        }
        catch (Exception ex)
        {
            ActivityNotice = $"Service toggle error: {ex.Message}";
        }
        finally
        {
            IsServiceTransitioning = false;
        }
    }

    private enum WindowsServiceState { Unknown, NotInstalled, Stopped, StartPending, StopPending, Running, Paused }

    private static WindowsServiceState QueryWindowsServiceState(string serviceName)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "sc.exe"),
                Arguments = $"query \"{serviceName}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (p is null) return WindowsServiceState.Unknown;
            var output = p.StandardOutput.ReadToEnd() + "\n" + p.StandardError.ReadToEnd();
            p.WaitForExit(5000);
            if (p.ExitCode == 1060 || output.Contains("1060", StringComparison.Ordinal))
                return WindowsServiceState.NotInstalled;

            if (output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)) return WindowsServiceState.Running;
            if (output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)) return WindowsServiceState.Stopped;
            if (output.Contains("START_PENDING", StringComparison.OrdinalIgnoreCase)) return WindowsServiceState.StartPending;
            if (output.Contains("STOP_PENDING", StringComparison.OrdinalIgnoreCase)) return WindowsServiceState.StopPending;
            if (output.Contains("PAUSED", StringComparison.OrdinalIgnoreCase)) return WindowsServiceState.Paused;
            return WindowsServiceState.Unknown;
        }
        catch
        {
            return WindowsServiceState.Unknown;
        }
    }

    private static (bool Succeeded, bool CanceledByUac, string? ErrorMessage) RunServiceControl(string serviceName, string action)
    {
        var scPath = Path.Combine(Environment.SystemDirectory, "sc.exe");
        var isAdmin = false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            isAdmin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }

        try
        {
            if (isAdmin)
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = scPath,
                    Arguments = $"{action} \"{serviceName}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                });
                if (p is null) return (false, false, "Could not launch sc.exe.");
                var output = (p.StandardOutput.ReadToEnd() + " " + p.StandardError.ReadToEnd()).Trim();
                p.WaitForExit(10_000);
                // Exit code 0 = ok, 1056 = already running, 1062 = already stopped.
                if (p.ExitCode is 0 or 1056 or 1062)
                    return (true, false, null);
                return (false, false, string.IsNullOrWhiteSpace(output) ? $"sc.exe exited with code {p.ExitCode}" : output);
            }

            using var elevated = Process.Start(new ProcessStartInfo
            {
                FileName = scPath,
                Arguments = $"{action} \"{serviceName}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (elevated is null) return (false, false, "Could not launch elevated sc.exe.");
            elevated.WaitForExit(10_000);
            if (elevated.ExitCode is 0 or 1056 or 1062)
                return (true, false, null);
            return (false, false, $"sc.exe exited with code {elevated.ExitCode}");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, true, null);
        }
        catch (Exception ex)
        {
            return (false, false, ex.Message);
        }
    }

    public async Task RefreshAsync(bool includePolicySync = true, bool forceActivityRefresh = false)
    {
        if (refreshInProgress) return;
        refreshInProgress = true;
        try
        {
            var statusResp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetStatus"), TimeSpan.FromSeconds(5));
            if (!statusResp.Ok || statusResp.Status is null)
            {
                MarkDisconnected(statusResp.ErrorMessage ?? "GetStatus failed.");
                await SyncCompanionAsync(autoApply: false);
                return;
            }

            var wasConnected = IsConnected;
            IsConnected = true;
            if (!wasConnected && ActivityNotice.StartsWith(DisconnectedNoticePrefix, StringComparison.Ordinal))
                ActivityNotice = "Service reconnected.";
            CurrentStatus = statusResp.Status;

            // Only sync GlobalBootGuard from server if the user hasn't modified it (or server genuinely changed externally).
            var serverBoot = statusResp.Status.BootProtection == ProtectionLevel.Active;
            if (!bootGuardDirty || (lastServerBootGuard.HasValue && lastServerBootGuard.Value != serverBoot))
            {
                suppressDirtyTracking = true;
                try { GlobalBootGuard = serverBoot; }
                finally { suppressDirtyTracking = false; }
                bootGuardDirty = false;
            }
            lastServerBootGuard = serverBoot;

            ApplyBadge(statusResp.Status, true);
            UpdateTrafficTelemetry(statusResp.Traffic);

            var dnsResp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetDnsStatus"), TimeSpan.FromSeconds(5));
            if (dnsResp.Ok && dnsResp.DnsStats is not null)
            {
                CurrentDnsStats = dnsResp.DnsStats;
                var serverSecureDns = dnsResp.DnsStats.Mode == DnsMode.GlobalSecureDns;
                var modeChangedExternally = lastServerUseGlobalSecureDns.HasValue && lastServerUseGlobalSecureDns.Value != serverSecureDns;
                if ((!dnsSettingsDirty || modeChangedExternally) && dnsApplyGate.CurrentCount > 0)
                {
                    suppressDirtyTracking = true;
                    try
                    {
                        UseGlobalSecureDns = serverSecureDns;
                        if (dnsResp.DnsConfig is { } cfg && (!dnsConfigHydrated || modeChangedExternally))
                        {
                            if (cfg.DohEndpoint is { } doh)
                            {
                                DohHost = doh.Host;
                                DohPortText = doh.Port.ToString();
                                DohPath = doh.Path;
                                DohBootstrapIp = doh.BootstrapIp ?? "";
                            }
                            if (cfg.ProxyId.HasValue && cfg.ProxyId.Value != Guid.Empty)
                                SelectedDnsProxyId = cfg.ProxyId.Value;
                            ApplyHostAdapterDns = cfg.ApplyHostAdapterDns;
                            EnforceWfpPortGuard = cfg.EnforceWfpPortGuard;
                            if (cfg.SplitDnsRules is not null)
                            {
                                SplitDnsRules.Clear();
                                foreach (var rule in cfg.SplitDnsRules)
                                {
                                    SplitDnsRules.Add(new EditableSplitDnsItem
                                    {
                                        Suffix = rule.Suffix,
                                        ResolverIp = rule.ResolverIp,
                                        ResolverPort = rule.ResolverPort
                                    });
                                }
                            }
                            dnsConfigHydrated = true;
                        }
                    }
                    finally { suppressDirtyTracking = false; }
                    dnsSettingsDirty = false;
                }
                lastServerUseGlobalSecureDns = serverSecureDns;
            }

            if (IsActivityTabActive || forceActivityRefresh)
            {
                await RefreshConnectionsCoreAsync();
            }

            var serverGenMismatch = loadedPolicy is not null &&
                statusResp.Status.PolicyGeneration > 0 &&
                statusResp.Status.PolicyGeneration != loadedPolicy.Generation &&
                !HasUnsavedPolicyChanges;

            if ((includePolicySync || loadedPolicy is null || serverGenMismatch) && policyApplyGate.CurrentCount > 0)
            {
                var policyResp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetPolicy"), TimeSpan.FromSeconds(5));
                if (policyResp.Ok && policyResp.Policy is not null &&
                    policyApplyGate.CurrentCount > 0 &&
                    (loadedPolicy is null || loadedPolicy.Generation != policyResp.Policy.Generation))
                {
                    LoadPolicyIntoEditors(policyResp.Policy);
                }
            }

            await SyncCompanionAsync(autoApply: true);
        }
        catch (Exception ex)
        {
            MarkDisconnected(ex.Message);
            await SyncCompanionAsync(autoApply: false);
        }
        finally
        {
            refreshInProgress = false;
        }
    }

    private async Task RefreshConnectionsOnlyAsync()
    {
        if (!IsConnected) return;
        try
        {
            await RefreshConnectionsCoreAsync();
        }
        catch { }
    }

    private async Task RefreshConnectionsCoreAsync()
    {
        var connResp = await IpcClient.SendAsync(new IpcRequest(IpcTransport.ProtocolVersion, "GetConnections"), TimeSpan.FromSeconds(5));
        if (!connResp.Ok || connResp.Connections is null) return;

        var proxyLookup = Proxies.ToDictionary(static p => p.Id, static p => p.Name);
        var filtered = connResp.Connections
            .Where(c => string.Equals(c.Status, "Active", StringComparison.OrdinalIgnoreCase) ||
                        !activityClearedAfterUtc.HasValue ||
                        (c.EndedUtc ?? c.StartedUtc) > activityClearedAfterUtc.Value)
            .Take(MaxActivityRows)
            .ToList();

        // Differential in-place update: avoids Clear()+Add() flicker, keeps scroll position and selection,
        // and enforces hard MaxActivityRows cap so UI memory remains strictly bounded.
        var existingById = new Dictionary<ulong, ActivityConnectionRow>(ActiveConnections.Count);
        foreach (var row in ActiveConnections)
            existingById[row.ConnectionId] = row;

        var desiredIds = new HashSet<ulong>(filtered.Count);
        for (var i = 0; i < filtered.Count; i++)
        {
            var dto = filtered[i];
            desiredIds.Add(dto.ConnectionId);
            var pName = proxyLookup.TryGetValue(dto.ProxyId, out var foundName) ? foundName : dto.ProxyId.ToString()[..8];

            if (existingById.TryGetValue(dto.ConnectionId, out var existing))
            {
                existing.UpdateFrom(dto, pName);
                var currentIdx = ActiveConnections.IndexOf(existing);
                if (currentIdx >= 0 && currentIdx != i && i < ActiveConnections.Count)
                    ActiveConnections.Move(currentIdx, i);
            }
            else
            {
                var row = new ActivityConnectionRow(dto, pName);
                if (i < ActiveConnections.Count)
                    ActiveConnections.Insert(i, row);
                else
                    ActiveConnections.Add(row);
            }
        }

        for (var i = ActiveConnections.Count - 1; i >= 0; i--)
        {
            if (i >= MaxActivityRows || !desiredIds.Contains(ActiveConnections[i].ConnectionId))
            {
                var removed = ActiveConnections[i];
                if (ReferenceEquals(SelectedConnection, removed))
                    SelectedConnection = null;
                ActiveConnections.RemoveAt(i);
            }
        }

        var activeCount = ActiveConnections.Count(static x => x.IsActive);
        var closedCount = ActiveConnections.Count - activeCount;
        ActivityCountSummary = $"{activeCount} ACTIVE · {closedCount} RECENT";
    }

    public async Task SyncCompanionAsync(bool autoApply = true)
    {
        if (companionSyncInProgress) return;
        companionSyncInProgress = true;
        try
        {
            var snapshot = await Task.Run(() => CompanionRegistry.ReadStrangeVpn());
            var currentPolicy = BuildDraftPolicy();
            var result = CompanionRegistry.Reconcile(currentPolicy.Proxies, currentPolicy.Rules, snapshot);

            IsCompanionOnline = snapshot.IsOnline;
            if (snapshot.IsOnline)
            {
                CompanionStatusBadge = $"SVPN: ONLINE ({snapshot.Proxies.Count})";
                var names = string.Join(", ", snapshot.Proxies.Select(static p => $"{p.Name}:{p.Port}"));
                CompanionDetailText = $"StrangeVPN v{snapshot.AppVersion ?? "?"} connected ({snapshot.Mode}) · {names}";
            }
            else if (snapshot.FileExists)
            {
                var savedCount = Proxies.Count(static p => p.IsManaged);
                CompanionStatusBadge = savedCount > 0 ? $"SVPN: OFFLINE ({savedCount})" : "SVPN: OFFLINE";
                CompanionDetailText = savedCount > 0
                    ? $"StrangeVPN is offline. {savedCount} companion proxy(ies) dimmed until reconnected."
                    : "StrangeVPN is installed but disconnected.";
            }
            else
            {
                CompanionStatusBadge = "SVPN: NOT DETECTED";
                CompanionDetailText = "Start and connect StrangeVPN to auto-sync companion routes without port scanning.";
            }

            lastOnlineCompanionProxyIds = [.. result.OnlineProxyIds];

            if (result.PolicyChanged)
            {
                // Never overwrite the editor or race while a user-initiated ApplyPolicy is in flight.
                if (policyApplyGate.CurrentCount == 0)
                    return;

                var preservedDefault = ReconcileGlobalDefaultRoute(currentPolicy.DefaultRoute, result.Proxies, result.OnlineProxyIds);
                var merged = new PolicyDefinition(loadedPolicy?.Generation ?? 1, result.Rules, result.Proxies, preservedDefault);
                LoadPolicyIntoEditors(merged, preserveNewProxyDraft: true);
                ApplyCompanionOnlineFlags(lastOnlineCompanionProxyIds);

                var routeList = string.Join(", ", snapshot.Proxies.Select(static p => p.Name));
                if (autoApply && IsConnected && CurrentStatus?.CallerIsAdmin == true)
                {
                    var applied = await ApplyPolicyAsync(quiet: true);
                    ApplyCompanionOnlineFlags(lastOnlineCompanionProxyIds);
                    if (applied)
                        ActivityNotice = $"StrangeVPN companion synced: {routeList} (+{result.AddedCount} / ~{result.UpdatedCount} / -{result.RemovedCount}).";
                }
                else
                {
                    ActivityNotice = $"StrangeVPN companion synced: {routeList} (+{result.AddedCount} / ~{result.UpdatedCount} / -{result.RemovedCount}).";
                }
            }
            else
            {
                ApplyCompanionOnlineFlags(lastOnlineCompanionProxyIds);
                if (lastCompanionOnlineState.HasValue && lastCompanionOnlineState.Value != snapshot.IsOnline)
                {
                    ActivityNotice = snapshot.IsOnline
                        ? $"StrangeVPN companion online: {string.Join(", ", snapshot.Proxies.Select(static p => p.Name))} activated."
                        : "StrangeVPN companion offline: managed proxies dimmed.";
                }
            }

            lastCompanionOnlineState = snapshot.IsOnline;

            if (snapshot.IsOnline)
            {
                var managedEndpoints = snapshot.Proxies
                    .Select(static p => $"{p.Host}:{p.Port}")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                for (var i = DiscoveredProxies.Count - 1; i >= 0; i--)
                {
                    if (managedEndpoints.Contains(DiscoveredProxies[i].EndpointText))
                        DiscoveredProxies.RemoveAt(i);
                }
            }
        }
        catch
        {
            // Companion sync is best-effort and must never break normal AppRoute operation.
        }
        finally
        {
            companionSyncInProgress = false;
        }
    }

    private void ApplyCompanionOnlineFlags(IReadOnlySet<Guid> onlineIds)
    {
        foreach (var proxy in Proxies)
        {
            if (proxy.IsManaged)
                proxy.IsCompanionOnline = onlineIds.Contains(proxy.Id);
        }
    }

    // -------------------------------------------------------------------------
    // Built-in Test Bench (Row 0) runner & launcher
    // -------------------------------------------------------------------------

    private void EnsureBuiltInTestBenchRule()
    {
        var existingTestBenchRules = Rules
            .Where(r => r.IsBuiltInTestBench || TestBenchLocator.IsTestBenchExecutable(r.ExecutablePath))
            .ToList();

        EditableRuleItem row0;
        if (existingTestBenchRules.Count > 0)
        {
            var first = existingTestBenchRules[0];
            foreach (var extra in existingTestBenchRules.Skip(1))
            {
                UnhookRule(extra);
                Rules.Remove(extra);
            }

            if (!first.IsBuiltInTestBench)
            {
                var idx = Rules.IndexOf(first);
                UnhookRule(first);
                Rules.RemoveAt(idx);
                row0 = new EditableRuleItem
                {
                    Id = first.Id,
                    IsBuiltInTestBench = true,
                    Priority = 0,
                    ExecutablePath = testBenchExePath ?? first.ExecutablePath,
                    IncludeChildren = first.IncludeChildren,
                    Action = first.Action,
                    ProxyId = first.ProxyId,
                    PreferredProxyId = first.PreferredProxyId,
                    AllowUdp = first.AllowUdp,
                    DestinationDomainsText = first.DestinationDomainsText,
                    DomainFilterMode = first.DomainFilterMode,
                    FallbackProxyIdsText = first.FallbackProxyIdsText,
                    UserSid = first.UserSid,
                    DestinationCidrs = first.DestinationCidrs,
                    DestinationPorts = first.DestinationPorts
                };
                HookRule(row0);
                Rules.Insert(0, row0);
            }
            else
            {
                row0 = first;
                if (!string.IsNullOrWhiteSpace(testBenchExePath) &&
                    !string.Equals(row0.ExecutablePath, testBenchExePath, StringComparison.OrdinalIgnoreCase))
                {
                    row0.ExecutablePath = testBenchExePath;
                }
                row0.Priority = 0;
                var currentIndex = Rules.IndexOf(row0);
                if (currentIndex > 0)
                    Rules.Move(currentIndex, 0);
            }
        }
        else
        {
            var defaultProxy = SelectedProxy?.Id ?? Proxies.FirstOrDefault()?.Id;
            row0 = new EditableRuleItem
            {
                Id = DefaultTestBenchRuleId,
                IsBuiltInTestBench = true,
                Priority = 0,
                ExecutablePath = testBenchExePath ?? TestBenchLocator.ExecutableFileName,
                IncludeChildren = true,
                Action = defaultProxy.HasValue ? RouteAction.Proxy : RouteAction.Direct,
                ProxyId = defaultProxy,
                PreferredProxyId = defaultProxy,
                AllowUdp = true
            };
            HookRule(row0);
            Rules.Insert(0, row0);
        }

        if (row0.Action == RouteAction.Proxy && (!row0.ProxyId.HasValue || Proxies.All(p => p.Id != row0.ProxyId.Value)))
        {
            var fallback = Proxies.FirstOrDefault()?.Id;
            if (fallback.HasValue)
                row0.ProxyId = fallback;
            else
                row0.Action = RouteAction.Direct;
        }

        if (testBenchIcon is null && row0.Icon is not null)
            testBenchIcon = row0.Icon;

        RefreshAllRuleTooltips();
        MoveRuleUpCommand.RaiseCanExecuteChanged();
        MoveRuleDownCommand.RaiseCanExecuteChanged();
        RemoveRuleCommand.RaiseCanExecuteChanged();
    }

    public async Task RunOrCancelTestBenchAsync()
    {
        if (IsTestBenchRunning)
        {
            CancelTestBench();
            ActivityNotice = "Test Bench run canceled.";
            return;
        }

        if (!TestBenchAvailable || string.IsNullOrWhiteSpace(testBenchExePath))
        {
            ActivityNotice = "AppRouteTestApp.exe was not found next to AppRoute.";
            return;
        }

        CommitPendingUiEdits?.Invoke();

        // Ensure Row 0 is active on the service before probing so the currently selected proxy/mode is tested live.
        var row0 = Rules.FirstOrDefault(static r => r.IsBuiltInTestBench);
        if (IsConnected && CurrentStatus?.CallerIsAdmin == true && row0 is not null)
        {
            var needsApply = HasUnsavedPolicyChanges ||
                loadedPolicy is null ||
                !loadedPolicy.Rules.Any(r => r.Id == row0.Id);
            if (needsApply)
            {
                var applied = await ApplyPolicyAsync(quiet: true);
                if (!applied) return;
            }
        }

        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        testBenchCts = cts;
        IsTestBenchRunning = true;
        TestBenchEgressState = "Running";
        TestBenchEgressIp = "Testing...";
        foreach (var p in TestBenchProbes)
        {
            p.State = "Running";
            p.Value = "Running...";
            p.Meta = "Executing probe in AppRouteTestApp.exe";
        }

        var routeDesc = row0 is null
            ? "current policy"
            : row0.Action == RouteAction.Proxy
                ? $"Proxy '{Proxies.FirstOrDefault(p => p.Id == row0.ProxyId)?.Name ?? "?"}'"
                : row0.Action.ToString();
        ActivityNotice = $"Running Test Bench probes via {routeDesc}...";

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = testBenchExePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(testBenchExePath) ?? AppContext.BaseDirectory
            };
            psi.ArgumentList.Add("--run-suite-json");

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start AppRouteTestApp.exe.");
            activeTestBenchProcess = proc;

            string? finalIp = null;
            var passed = 0;
            var failed = 0;

            using var reg = cts.Token.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                catch { }
            });

            while (!cts.Token.IsCancellationRequested)
            {
                var line = await proc.StandardOutput.ReadLineAsync(cts.Token);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                    if (string.Equals(type, "probe", StringComparison.OrdinalIgnoreCase))
                    {
                        var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                        var stateRaw = root.TryGetProperty("state", out var stEl) ? stEl.GetString() : "idle";
                        var val = root.TryGetProperty("value", out var vEl) ? vEl.GetString() ?? "" : "";
                        var meta = root.TryGetProperty("meta", out var mEl) ? mEl.GetString() ?? "" : "";
                        var extIp = root.TryGetProperty("externalIp", out var ipEl) ? ipEl.GetString() : null;

                        var normState = stateRaw?.ToLowerInvariant() switch
                        {
                            "running" => "Running",
                            "ok" => "Ok",
                            "fail" => "Fail",
                            _ => "Idle"
                        };

                        var probe = TestBenchProbes.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
                        if (probe is not null)
                        {
                            probe.State = normState;
                            probe.Value = val;
                            probe.Meta = meta;
                        }

                        if (!string.IsNullOrWhiteSpace(extIp))
                        {
                            finalIp = extIp;
                            TestBenchEgressIp = extIp;
                            TestBenchEgressState = "Ok";
                        }
                        else if (string.Equals(id, "http", StringComparison.OrdinalIgnoreCase) && normState == "Fail")
                        {
                            if (string.IsNullOrWhiteSpace(finalIp))
                            {
                                TestBenchEgressIp = "Blocked";
                                TestBenchEgressState = "Fail";
                            }
                        }
                    }
                    else if (string.Equals(type, "complete", StringComparison.OrdinalIgnoreCase))
                    {
                        if (root.TryGetProperty("passed", out var pEl) && pEl.TryGetInt32(out var pNum)) passed = pNum;
                        if (root.TryGetProperty("failed", out var fEl) && fEl.TryGetInt32(out var fNum)) failed = fNum;
                        if (root.TryGetProperty("externalIp", out var ipEl))
                        {
                            var ip = ipEl.GetString();
                            if (!string.IsNullOrWhiteSpace(ip)) finalIp = ip;
                        }
                    }
                }
                catch
                {
                    // Ignore malformed line
                }
            }

            await proc.WaitForExitAsync(cts.Token);

            // Finalize any probes that didn't emit a completion state
            foreach (var p in TestBenchProbes.Where(static x => x.State == "Running"))
            {
                p.State = "Fail";
                p.Value = "No response";
                p.Meta = "Probe did not complete";
            }

            passed = TestBenchProbes.Count(static x => x.State == "Ok");
            failed = TestBenchProbes.Count(static x => x.State == "Fail");

            if (!string.IsNullOrWhiteSpace(finalIp))
            {
                TestBenchEgressIp = finalIp;
                TestBenchEgressState = "Ok";
            }
            else
            {
                TestBenchEgressIp = passed == 0 ? "Blocked" : "No IP";
                TestBenchEgressState = "Fail";
            }

            TestBenchStatusTooltip = $"Last run ({DateTime.Now:HH:mm:ss}): {passed}/6 passed, {failed} failed · Egress IP: {TestBenchEgressIp}";
            ActivityNotice = $"Test Bench finished ({routeDesc}): {passed}/6 passed · IP: {TestBenchEgressIp}";
        }
        catch (OperationCanceledException)
        {
            foreach (var p in TestBenchProbes.Where(static x => x.State == "Running"))
                p.Reset();
            TestBenchEgressIp = "--";
            TestBenchEgressState = "Idle";
        }
        catch (Exception ex)
        {
            foreach (var p in TestBenchProbes.Where(static x => x.State == "Running"))
            {
                p.State = "Fail";
                p.Value = "Error";
                p.Meta = ex.Message;
            }
            TestBenchEgressIp = "Error";
            TestBenchEgressState = "Fail";
            ActivityNotice = $"Test Bench error: {ex.Message}";
        }
        finally
        {
            activeTestBenchProcess = null;
            if (ReferenceEquals(testBenchCts, cts))
                testBenchCts = null;
            cts.Dispose();
            IsTestBenchRunning = false;
        }
    }

    public void CancelTestBench()
    {
        try { testBenchCts?.Cancel(); } catch { }
        try
        {
            var proc = activeTestBenchProcess;
            if (proc is not null && !proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }
    }

    public void OpenTestBenchWindow()
    {
        if (!TestBenchAvailable || string.IsNullOrWhiteSpace(testBenchExePath))
        {
            ActivityNotice = "AppRouteTestApp.exe was not found.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = testBenchExePath,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(testBenchExePath) ?? AppContext.BaseDirectory
            });
            ActivityNotice = "Opened standalone AppRoute Test Bench window.";
        }
        catch (Exception ex)
        {
            ActivityNotice = $"Failed to open Test Bench: {ex.Message}";
        }
    }

    // -------------------------------------------------------------------------
    // Discovery
    // -------------------------------------------------------------------------

    public async Task StartBackgroundDiscoveryAsync()
    {
        if (IsDiscovering) return;
        CancelDiscovery();
        var cts = new CancellationTokenSource();
        discoveryCts = cts;
        IsDiscovering = true;
        DiscoveryProgressPercent = 0;

        try
        {
            DiscoveryStatusText = "Background scan: probing localhost...";
            await ProxyDiscovery.DiscoverLocalhostAsync(
                onFound: item => Dispatch(() => UpsertDiscoveredProxy(item)),
                onProgress: p => Dispatch(() =>
                {
                    DiscoveryProgressPercent = p.Total > 0 ? p.Completed * 100.0 / p.Total : 100;
                    DiscoveryStatusText = $"Localhost: {p.Completed}/{p.Total} probed, {p.FoundCount} found";
                }),
                ct: cts.Token);

            DiscoveryProgressPercent = 0;
            DiscoveryStatusText = "Background scan: probing local network (LAN)...";
            var ports = ProxyDiscovery.ParsePortList(LanScanPortsText);
            await ProxyDiscovery.DiscoverLanAsync(
                ports: ports,
                onFound: item => Dispatch(() => UpsertDiscoveredProxy(item)),
                onProgress: p => Dispatch(() =>
                {
                    DiscoveryProgressPercent = p.Total > 0 ? p.Completed * 100.0 / p.Total : 100;
                    DiscoveryStatusText = $"LAN: {p.Completed}/{p.Total} probed, {p.FoundCount} found";
                }),
                ct: cts.Token);

            DiscoveryProgressPercent = 100;
            DiscoveryStatusText = $"Auto-discovery complete: {DiscoveredProxies.Count} open proxies found ({DateTime.Now:HH:mm}).";
            SaveDiscoveredCache();
        }
        catch (OperationCanceledException)
        {
            DiscoveryStatusText = $"Scan stopped. {DiscoveredProxies.Count} cached proxies.";
        }
        catch (Exception ex)
        {
            DiscoveryStatusText = $"Discovery error: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(discoveryCts, cts))
                discoveryCts = null;
            cts.Dispose();
            IsDiscovering = false;
        }
    }

    public async Task DiscoverLocalhostAsync()
    {
        if (IsDiscovering) return;
        var cts = new CancellationTokenSource();
        discoveryCts = cts;
        IsDiscovering = true;
        DiscoveryProgressPercent = 0;
        DiscoveryStatusText = "Scanning localhost for passwordless proxies...";

        try
        {
            var found = await ProxyDiscovery.DiscoverLocalhostAsync(
                onFound: item => Dispatch(() => UpsertDiscoveredProxy(item)),
                onProgress: p => Dispatch(() =>
                {
                    DiscoveryProgressPercent = p.Total > 0 ? p.Completed * 100.0 / p.Total : 100;
                    DiscoveryStatusText = $"Localhost: {p.Completed}/{p.Total} probed, {p.FoundCount} found";
                }),
                ct: cts.Token);

            DiscoveryProgressPercent = 100;
            DiscoveryStatusText = $"Localhost scan complete ({DateTime.Now:HH:mm}): {found.Count} open proxies found.";
            ActivityNotice = DiscoveryStatusText;
            SaveDiscoveredCache();
        }
        catch (OperationCanceledException)
        {
            DiscoveryStatusText = "Localhost scan canceled.";
        }
        catch (Exception ex)
        {
            DiscoveryStatusText = $"Localhost scan error: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(discoveryCts, cts))
                discoveryCts = null;
            cts.Dispose();
            IsDiscovering = false;
        }
    }

    public async Task DiscoverLanAsync()
    {
        if (IsDiscovering) return;
        CommitPendingUiEdits?.Invoke();
        var cts = new CancellationTokenSource();
        discoveryCts = cts;
        IsDiscovering = true;
        DiscoveryProgressPercent = 0;
        DiscoveryStatusText = "Scanning local network (LAN)...";

        try
        {
            var ports = ProxyDiscovery.ParsePortList(LanScanPortsText);
            var found = await ProxyDiscovery.DiscoverLanAsync(
                ports: ports,
                onFound: item => Dispatch(() => UpsertDiscoveredProxy(item)),
                onProgress: p => Dispatch(() =>
                {
                    DiscoveryProgressPercent = p.Total > 0 ? p.Completed * 100.0 / p.Total : 100;
                    DiscoveryStatusText = $"LAN: {p.Completed}/{p.Total} probed, {p.FoundCount} found";
                }),
                ct: cts.Token);

            DiscoveryProgressPercent = 100;
            DiscoveryStatusText = $"LAN scan complete ({DateTime.Now:HH:mm}): {found.Count} open proxies found.";
            ActivityNotice = DiscoveryStatusText;
            SaveDiscoveredCache();
        }
        catch (OperationCanceledException)
        {
            DiscoveryStatusText = "LAN scan stopped.";
        }
        catch (Exception ex)
        {
            DiscoveryStatusText = $"LAN scan error: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(discoveryCts, cts))
                discoveryCts = null;
            cts.Dispose();
            IsDiscovering = false;
        }
    }

    public void CancelDiscovery()
    {
        try { discoveryCts?.Cancel(); }
        catch { }
    }

    private void ClearDiscoveredProxies()
    {
        DiscoveredProxies.Clear();
        SaveDiscoveredCache();
        DiscoveryStatusText = "Discovered proxy list cleared.";
        ClearDiscoveredCommand.RaiseCanExecuteChanged();
    }

    public async Task AddDiscoveredProxyAsync(DiscoveredProxyItem? item)
    {
        if (item is null) return;

        var existing = Proxies.FirstOrDefault(p =>
            string.Equals(p.Host.Trim(), item.Host, StringComparison.OrdinalIgnoreCase) &&
            p.Port == item.Port);
        if (existing is not null)
        {
            SelectedProxy = existing;
            SyncDiscoveredAddedFlags();
            ActivityNotice = $"Proxy {item.EndpointText} is already configured.";
            return;
        }

        var friendlyOwner = string.IsNullOrWhiteSpace(item.OwnerInfo) ? "" : $" ({item.OwnerInfo})";
        var prefix = item.Source == ProxyDiscoverySource.Localhost ? "Local" : "LAN";
        var added = new EditableProxyItem
        {
            Name = $"{prefix} {item.ProtocolLabel} {item.Port}{friendlyOwner}",
            Protocol = item.Protocol,
            Host = item.Host,
            Port = item.Port,
            HasCredentials = false,
            EnableUdpAssociate = item.Protocol == ProxyProtocol.Socks5
        };
        Proxies.Add(added);
        SelectedProxy = added;
        EnsureDefaultDnsProxySelected();
        SyncDiscoveredAddedFlags();
        RefreshAllRuleTooltips();

        if (IsConnected && CurrentStatus?.CallerIsAdmin == true)
        {
            var ok = await ApplyPolicyAsync(quiet: true);
            if (ok) ActivityNotice = $"Proxy {item.EndpointText} added and saved to service.";
        }
        else
        {
            RecomputeUnsavedStates();
            ActivityNotice = $"Proxy {item.EndpointText} added to draft. Save as Administrator to activate.";
        }
    }

    public async Task TestDiscoveredProxyAsync(DiscoveredProxyItem? item)
    {
        if (item is null) return;
        var draft = new ProxyDefinition(
            Guid.Empty,
            $"{item.SourceLabel} {item.EndpointText}",
            item.Protocol,
            item.Host,
            item.Port,
            false);
        await TestProxyDefinitionAsync(draft, null, null);
    }

    // -------------------------------------------------------------------------
    // Rules & Policy editing
    // -------------------------------------------------------------------------

    public async Task SetRuleActionAsync(EditableRuleItem? rule, RouteAction newAction)
    {
        if (rule is null) return;
        CommitPendingUiEdits?.Invoke();

        if (newAction == RouteAction.Proxy)
        {
            Guid? candidate = rule.ProxyId ?? rule.PreferredProxyId;
            if ((!candidate.HasValue || Proxies.All(p => p.Id != candidate.Value)) &&
                rulePreferredProxies.TryGetValue(rule.Id, out var remembered) &&
                Proxies.Any(p => p.Id == remembered))
            {
                candidate = remembered;
            }
            if (!candidate.HasValue || Proxies.All(p => p.Id != candidate.Value))
            {
                candidate = Proxies.FirstOrDefault()?.Id;
            }
            if (!candidate.HasValue)
            {
                ActivityNotice = "Add at least one proxy on the Proxies tab first.";
                return;
            }
            rule.ProxyId = candidate;
            rule.PreferredProxyId = candidate;
            rulePreferredProxies[rule.Id] = candidate.Value;
            SaveUiPreferences();
        }
        else
        {
            var remember = rule.ProxyId ?? rule.PreferredProxyId;
            if (remember.HasValue)
            {
                rule.PreferredProxyId = remember.Value;
                rulePreferredProxies[rule.Id] = remember.Value;
                SaveUiPreferences();
            }
        }

        rule.Action = newAction;
        RefreshAllRuleTooltips();
        UpdatePreview();

        if (IsConnected && CurrentStatus?.CallerIsAdmin == true)
        {
            var applied = await ApplyPolicyAsync(quiet: true);
            if (applied)
            {
                var modeLabel = newAction switch
                {
                    RouteAction.Proxy => "Proxy",
                    RouteAction.Direct => "Direct",
                    RouteAction.Block => "Block",
                    _ => newAction.ToString()
                };
                ActivityNotice = $"{rule.DisplayTitle}: mode switched to '{modeLabel}' and applied.";
            }
            else
            {
                RecomputeUnsavedStates();
            }
        }
        else
        {
            RecomputeUnsavedStates();
            ActivityNotice = $"{rule.DisplayTitle}: mode changed to {newAction}. Click Apply Policy.";
        }
    }

    public void UpdateRuleDomains(EditableRuleItem rule, IReadOnlyList<string> domains, DomainFilterMode mode = DomainFilterMode.IncludeOnly)
    {
        rule.SetDomainList(domains);
        rule.DomainFilterMode = domains.Count == 0 ? DomainFilterMode.IncludeOnly : mode;
        UpdatePreview();
        RecomputeUnsavedStates();
        if (domains.Count == 0)
        {
            ActivityNotice = LocalizationManager.IsRussian
                ? $"{rule.DisplayTitle}: фильтр доменов очищен (весь трафик). Нажмите Применить."
                : $"{rule.DisplayTitle}: domain filter cleared (all traffic). Click Apply Policy.";
        }
        else if (mode == DomainFilterMode.Exclude)
        {
            ActivityNotice = LocalizationManager.IsRussian
                ? $"{rule.DisplayTitle}: весь трафик, КРОМЕ {domains.Count} дом. Нажмите Применить."
                : $"{rule.DisplayTitle}: all traffic EXCEPT {domains.Count} domain(s). Click Apply Policy.";
        }
        else
        {
            ActivityNotice = LocalizationManager.IsRussian
                ? $"{rule.DisplayTitle}: ТОЛЬКО {domains.Count} дом. Нажмите Применить."
                : $"{rule.DisplayTitle}: ONLY {domains.Count} domain(s). Click Apply Policy.";
        }
    }

    public void UpdateRuleFallbacks(EditableRuleItem rule, IReadOnlyList<Guid> fallbackIds)
    {
        rule.SetFallbackProxyIds(fallbackIds);
        RefreshAllRuleTooltips();
        UpdatePreview();
        RecomputeUnsavedStates();
        ActivityNotice = fallbackIds.Count == 0
            ? $"{rule.DisplayTitle}: fallback proxies cleared. Click Apply Policy."
            : $"{rule.DisplayTitle}: set {fallbackIds.Count} fallback proxy(ies). Click Apply Policy.";
    }

    public void AddRulesFromProcesses(IEnumerable<RunningProcessChoice> choices)
    {
        var addedCount = 0;
        foreach (var choice in choices)
        {
            if (string.IsNullOrWhiteSpace(choice.ExecutablePath)) continue;
            if (TestBenchLocator.IsTestBenchExecutable(choice.ExecutablePath))
            {
                SelectedRule = Rules.FirstOrDefault(static r => r.IsBuiltInTestBench);
                continue;
            }
            var existing = Rules.FirstOrDefault(r =>
                string.Equals(r.ExecutablePath.Trim(), choice.ExecutablePath.Trim(), StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                SelectedRule = existing;
                continue;
            }
            NewRuleExePath = choice.ExecutablePath;
            AddRule();
            addedCount++;
        }

        if (addedCount > 0)
            ActivityNotice = $"Added {addedCount} rule(s). Click 'Apply Policy' or toggle rule mode in the table.";
    }

    public async Task ExportDiagnosticsAsync(string outputZipPath)
    {
        await RefreshAsync(includePolicySync: false, forceActivityRefresh: true);
        var events = new List<string>();
        try
        {
            using var log = new EventLog("Application");
            foreach (EventLogEntry entry in log.Entries)
            {
                if (entry.Source.Contains("AppRoute", StringComparison.OrdinalIgnoreCase) ||
                    entry.Message.Contains("AppRoute", StringComparison.OrdinalIgnoreCase))
                {
                    events.Add($"[{entry.TimeWritten:u}] {entry.EntryType}: {entry.Message}");
                }
            }
            if (events.Count > 100)
                events = events.Skip(events.Count - 100).ToList();
        }
        catch
        {
            events.Add("Application Event Log unavailable without sufficient privileges.");
        }

        var driverSummary = DriverSummaryText + Environment.NewLine + TransportText + Environment.NewLine + DnsSummaryText;
        await DiagnosticsPackager.CreateArchiveAsync(
            outputZipPath,
            CurrentStatus,
            CurrentDnsStats,
            BuildDraftPolicy(),
            ActiveConnections.Select(static x => x.Dto).ToArray(),
            driverSummary,
            events);
        ActivityNotice = $"Redacted diagnostics exported to {outputZipPath}.";
    }

    public UiSmokeSnapshot BuildSmokeSnapshot()
    {
        // Keep smoke snapshot ruleCount consistent with the active service policy (excluding unsaved virtual Row 0).
        var reportedRuleCount = loadedPolicy is not null
            ? loadedPolicy.Rules.Count
            : Rules.Count(static r => !r.IsBuiltInTestBench);

        return new UiSmokeSnapshot(
            IsConnected,
            CurrentStatus?.State.ToString() ?? "Disconnected",
            CurrentStatus?.TransportProtection.ToString() ?? "Inactive",
            CurrentStatus?.DnsMode ?? "SystemDns",
            CurrentStatus?.DnsProtection.ToString() ?? "Inactive",
            CurrentStatus?.BootProtection.ToString() ?? "Inactive",
            CurrentStatus?.PolicyGeneration ?? 0,
            CurrentStatus?.DriverGeneration ?? 0,
            reportedRuleCount,
            Proxies.Count,
            BadgeTitle,
            BadgeKind.ToString(),
            CurrentStatus?.CallerIsAdmin ?? false,
            CurrentStatus?.LastError);
    }

    public PolicyDefinition BuildDraftPolicy()
    {
        var baseGen = Math.Max(Math.Max(loadedPolicy?.Generation ?? 0, CurrentStatus?.PolicyGeneration ?? 0), lastSentPolicyGeneration);
        var nextGen = Math.Max(baseGen + 1, checked((ulong)DateTime.UtcNow.Ticks));

        var proxyIdSet = Proxies.Select(static p => p.Id).ToHashSet();
        var builtRules = new List<RuleDefinition>(Rules.Count);
        var userIdx = 0;

        foreach (var r in Rules)
        {
            if (r.IsBuiltInTestBench && (string.IsNullOrWhiteSpace(r.ExecutablePath) || !Path.IsPathFullyQualified(r.ExecutablePath.Trim())))
                continue;

            var priority = r.IsBuiltInTestBench
                ? 0
                : (r.Priority > 0 ? r.Priority : (++userIdx) * 10);

            var domains = r.GetDomainList();
            Guid[]? fallbacks = null;
            if (r.Action == RouteAction.Proxy)
            {
                var validFallbacks = r.GetFallbackProxyIds()
                    .Where(id => id != r.ProxyId && proxyIdSet.Contains(id))
                    .ToArray();
                if (validFallbacks.Length > 0) fallbacks = validFallbacks;
            }

            builtRules.Add(new RuleDefinition(
                r.Id,
                priority,
                r.ExecutablePath.Trim(),
                r.IncludeChildren,
                r.Action,
                r.Action == RouteAction.Proxy ? r.ProxyId : null,
                r.UserSid,
                r.DestinationCidrs,
                r.DestinationPorts,
                r.Action == RouteAction.Proxy ? fallbacks : null,
                domains.Count > 0 ? domains : null,
                r.AllowUdp,
                domains.Count > 0 ? r.DomainFilterMode : DomainFilterMode.IncludeOnly));
        }

        var proxies = Proxies.Select(ToProxyDefinition).ToArray();

        GlobalRouteDefinition? defaultRoute = null;
        if (GlobalRoute.Action == RouteAction.Proxy && GlobalRoute.ProxyId.HasValue && proxyIdSet.Contains(GlobalRoute.ProxyId.Value))
        {
            var validGlobalFallbacks = GlobalRoute.GetFallbackProxyIds()
                .Where(id => id != GlobalRoute.ProxyId && proxyIdSet.Contains(id))
                .ToArray();
            defaultRoute = new GlobalRouteDefinition(
                RouteAction.Proxy,
                GlobalRoute.ProxyId,
                validGlobalFallbacks.Length > 0 ? validGlobalFallbacks : null,
                GlobalRoute.AllowUdp);
        }
        else if (GlobalRoute.Action == RouteAction.Block)
        {
            defaultRoute = new GlobalRouteDefinition(
                RouteAction.Block,
                null,
                null,
                GlobalRoute.AllowUdp);
        }

        return new PolicyDefinition(nextGen, builtRules, proxies, defaultRoute);
    }

    private static GlobalRouteDefinition? ReconcileGlobalDefaultRoute(
        GlobalRouteDefinition? current,
        IReadOnlyList<ProxyDefinition> updatedProxies,
        IReadOnlyCollection<Guid> onlineIds)
    {
        if (current is null) return null;
        if (current.Action != RouteAction.Proxy) return current;

        var validIds = updatedProxies.Select(static p => p.Id).ToHashSet();
        var primaryId = current.ProxyId;
        if (!primaryId.HasValue || !validIds.Contains(primaryId.Value))
        {
            primaryId = updatedProxies.FirstOrDefault(p => onlineIds.Contains(p.Id))?.Id
                        ?? updatedProxies.FirstOrDefault()?.Id;
        }
        if (!primaryId.HasValue)
            return null;

        var fbs = (current.FallbackProxyIds ?? [])
            .Where(id => id != primaryId.Value && validIds.Contains(id))
            .ToArray();
        return new GlobalRouteDefinition(RouteAction.Proxy, primaryId.Value, fbs.Length > 0 ? fbs : null, current.AllowUdp);
    }

    public static List<RunningProcessChoice> ScanRunningProcesses()
    {
        var byPath = new Dictionary<string, (int Pid, string Name, string Path, string Title, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                var path = proc.MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(path)) continue;

                var title = "";
                try { title = proc.MainWindowTitle?.Trim() ?? ""; }
                catch { }

                if (byPath.TryGetValue(path, out var existing))
                {
                    var chosenTitle = string.IsNullOrEmpty(existing.Title) ? title : existing.Title;
                    var chosenPid = string.IsNullOrEmpty(existing.Title) && !string.IsNullOrEmpty(title) ? proc.Id : existing.Pid;
                    byPath[path] = (chosenPid, existing.Name, existing.Path, chosenTitle, existing.Count + 1);
                }
                else
                {
                    byPath[path] = (proc.Id, proc.ProcessName, path, title, 1);
                }
            }
            catch
            {
                // System / protected processes may deny MainModule access.
            }
            finally
            {
                proc.Dispose();
            }
        }

        return byPath.Values
            .OrderByDescending(static p => !string.IsNullOrEmpty(p.Title))
            .ThenBy(static p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new RunningProcessChoice(
                p.Pid,
                p.Name,
                p.Path,
                p.Title,
                p.Count,
                AppIconCache.GetIcon(p.Path)))
            .ToList();
    }

    public void RefreshRunningProcesses()
    {
        var list = ScanRunningProcesses();
        RunningProcesses.Clear();
        foreach (var item in list)
            RunningProcesses.Add(item);
        ActivityNotice = $"Loaded {RunningProcesses.Count} accessible running processes.";
    }

    private void LoadPolicyIntoEditors(PolicyDefinition policy, bool preserveNewProxyDraft = false)
    {
        var previousSelectedProxyId = IsNewProxyDraft ? (Guid?)null : SelectedProxy?.Id;
        var previousSelectedRuleId = SelectedRule?.Id;
        var keepDraft = preserveNewProxyDraft && IsNewProxyDraft;
        var savedDraft = keepDraft ? EditingProxy : null;

        loadedPolicy = policy;
        testBenchRuleEdited = false;

        // Unhook old rules before clearing.
        foreach (var oldRule in Rules)
            UnhookRule(oldRule);
        Rules.Clear();

        Proxies.Clear();
        foreach (var p in policy.Proxies)
        {
            Proxies.Add(new EditableProxyItem
            {
                Id = p.Id,
                Name = p.Name,
                Protocol = p.Protocol,
                Host = p.Host,
                Port = p.Port,
                ConnectAddress = p.ConnectAddress,
                HasCredentials = p.HasCredentials,
                OutboundInterfaceId = p.OutboundInterfaceId,
                StrictInterfaceBinding = p.StrictInterfaceBinding,
                EnableUdpAssociate = p.EnableUdpAssociate,
                ManagedBy = p.ManagedBy,
                ManagedKey = p.ManagedKey,
                IsCompanionOnline = lastOnlineCompanionProxyIds.Contains(p.Id)
            });
        }

        foreach (var r in policy.Rules.OrderBy(r => r.Priority))
        {
            Guid? rememberedProxy = r.ProxyId;
            if (!rememberedProxy.HasValue && rulePreferredProxies.TryGetValue(r.Id, out var saved))
                rememberedProxy = saved;
            else if (r.ProxyId.HasValue)
                rulePreferredProxies[r.Id] = r.ProxyId.Value;

            var isTestBench = TestBenchLocator.IsTestBenchExecutable(r.ExecutablePath);
            var item = new EditableRuleItem
            {
                Id = r.Id,
                IsBuiltInTestBench = isTestBench,
                Priority = isTestBench ? 0 : (r.Priority > 0 ? r.Priority : 10),
                ExecutablePath = isTestBench && !string.IsNullOrWhiteSpace(testBenchExePath) ? testBenchExePath : r.ExecutablePath,
                IncludeChildren = r.IncludeChildren,
                Action = r.Action,
                ProxyId = r.ProxyId ?? rememberedProxy,
                PreferredProxyId = rememberedProxy,
                UserSid = r.UserSid,
                DestinationCidrs = r.DestinationCidrs,
                DestinationPorts = r.DestinationPorts,
                AllowUdp = r.AllowUdp,
                DestinationDomainsText = r.DestinationDomains is { Count: > 0 } ? string.Join(", ", r.DestinationDomains) : "",
                DomainFilterMode = r.DestinationDomains is { Count: > 0 } ? r.DomainFilterMode : DomainFilterMode.IncludeOnly,
                FallbackProxyIdsText = r.FallbackProxyIds is { Count: > 0 } ? string.Join(", ", r.FallbackProxyIds) : ""
            };
            HookRule(item);
            Rules.Add(item);
        }

        suppressDirtyTracking = true;
        try
        {
            var def = policy.DefaultRoute;
            var defAction = def is { Action: RouteAction.Proxy or RouteAction.Block } ? def.Action : RouteAction.Direct;
            Guid? defProxy = def?.ProxyId;
            if (!defProxy.HasValue && rulePreferredProxies.TryGetValue(GlobalRoute.Id, out var savedGlobalProxy) &&
                Proxies.Any(p => p.Id == savedGlobalProxy))
            {
                defProxy = savedGlobalProxy;
            }
            if (!defProxy.HasValue || Proxies.All(p => p.Id != defProxy.Value))
                defProxy = Proxies.FirstOrDefault()?.Id;
            if (def?.ProxyId.HasValue == true)
                rulePreferredProxies[GlobalRoute.Id] = def.ProxyId.Value;

            GlobalRoute.Action = defAction;
            GlobalRoute.ProxyId = defProxy;
            GlobalRoute.PreferredProxyId = defProxy;
            GlobalRoute.AllowUdp = def?.AllowUdp ?? true;
            GlobalRoute.FallbackProxyIdsText = def?.FallbackProxyIds is { Count: > 0 }
                ? string.Join(", ", def.FallbackProxyIds)
                : "";

            EnsureBuiltInTestBenchRule();
            EnsureDefaultDnsProxySelected();
        }
        finally
        {
            suppressDirtyTracking = false;
        }

        if (keepDraft && savedDraft is not null)
        {
            IsNewProxyDraft = true;
            EditingProxy = savedDraft;
        }
        else if (!IsNewProxyDraft)
        {
            SelectedProxy = previousSelectedProxyId.HasValue
                ? Proxies.FirstOrDefault(p => p.Id == previousSelectedProxyId.Value) ?? Proxies.FirstOrDefault()
                : Proxies.FirstOrDefault();
            if (SelectedProxy is null)
                BeginNewProxyDraft();
        }
        else if (Proxies.Count > 0 && IsPristineProxyDraft(EditingProxy))
        {
            SelectedProxy = Proxies[0];
        }

        SelectedRule = previousSelectedRuleId.HasValue
            ? Rules.FirstOrDefault(r => r.Id == previousSelectedRuleId.Value) ?? Rules.FirstOrDefault()
            : Rules.FirstOrDefault();

        RefreshAllRuleTooltips();
        SyncDiscoveredAddedFlags();
        RecomputeUnsavedStates();
        UpdatePreview();
    }

    private static bool IsPristineProxyDraft(EditableProxyItem draft) =>
        string.Equals(draft.Host, "127.0.0.1", StringComparison.Ordinal) &&
        draft.Port == 1080 &&
        draft.Name.StartsWith("Proxy ", StringComparison.Ordinal) &&
        string.IsNullOrWhiteSpace(draft.ConnectAddress) &&
        string.IsNullOrWhiteSpace(draft.OutboundInterfaceId);

    private void EnsureDefaultDnsProxySelected()
    {
        if (SelectedDnsProxyId.HasValue && Proxies.Any(p => p.Id == SelectedDnsProxyId.Value))
            return;

        suppressDirtyTracking = true;
        try
        {
            SelectedDnsProxyId = Proxies.FirstOrDefault()?.Id;
        }
        finally
        {
            suppressDirtyTracking = false;
        }
    }

    private void AddRule()
    {
        CommitPendingUiEdits?.Invoke();
        if (string.IsNullOrWhiteSpace(NewRuleExePath))
        {
            ActivityNotice = "Provide an absolute EXE path first.";
            return;
        }
        if (TestBenchLocator.IsTestBenchExecutable(NewRuleExePath))
        {
            SelectedRule = Rules.FirstOrDefault(static r => r.IsBuiltInTestBench);
            ActivityNotice = "AppRoute Test Bench is already pinned as rule #0.";
            return;
        }

        var existing = Rules.FirstOrDefault(r =>
            string.Equals(r.ExecutablePath.Trim(), NewRuleExePath.Trim(), StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            SelectedRule = existing;
            ActivityNotice = $"Rule for {existing.FileName} already exists.";
            return;
        }

        var maxPriority = Rules.Where(static r => !r.IsBuiltInTestBench).Select(static r => r.Priority).DefaultIfEmpty(0).Max();
        var nextPriority = maxPriority + 10;
        var defaultProxyId = SelectedProxy?.Id ?? Proxies.FirstOrDefault()?.Id;
        var item = new EditableRuleItem
        {
            Priority = nextPriority,
            ExecutablePath = NewRuleExePath.Trim(),
            Action = defaultProxyId.HasValue ? RouteAction.Proxy : RouteAction.Direct,
            ProxyId = defaultProxyId,
            PreferredProxyId = defaultProxyId
        };
        if (defaultProxyId.HasValue)
        {
            rulePreferredProxies[item.Id] = defaultProxyId.Value;
            SaveUiPreferences();
        }
        HookRule(item);
        Rules.Add(item);
        RefreshAllRuleTooltips();
        SelectedRule = item;
        RecomputeUnsavedStates();
        UpdatePreview();
    }

    private void AddSelectedProcess()
    {
        if (SelectedRunningProcess is null) return;
        NewRuleExePath = SelectedRunningProcess.ExecutablePath;
        AddRule();
    }

    private bool CanMoveSelectedRule(int delta)
    {
        if (SelectedRule is null || SelectedRule.IsBuiltInTestBench) return false;
        var idx = Rules.IndexOf(SelectedRule);
        var next = idx + delta;
        if (idx < 0 || next < 0 || next >= Rules.Count) return false;
        if (Rules[next].IsBuiltInTestBench) return false;
        return true;
    }

    private void MoveRule(int delta)
    {
        if (!CanMoveSelectedRule(delta) || SelectedRule is null) return;
        var idx = Rules.IndexOf(SelectedRule);
        var next = idx + delta;
        Rules.Move(idx, next);
        var prio = 10;
        foreach (var r in Rules)
        {
            if (r.IsBuiltInTestBench)
                r.Priority = 0;
            else
            {
                r.Priority = prio;
                prio += 10;
            }
        }
        MoveRuleUpCommand.RaiseCanExecuteChanged();
        MoveRuleDownCommand.RaiseCanExecuteChanged();
        RecomputeUnsavedStates();
        UpdatePreview();
    }

    private void RemoveRule()
    {
        if (SelectedRule is null || SelectedRule.IsBuiltInTestBench) return;
        var id = SelectedRule.Id;
        UnhookRule(SelectedRule);
        Rules.Remove(SelectedRule);
        if (rulePreferredProxies.Remove(id))
            SaveUiPreferences();
        SelectedRule = Rules.FirstOrDefault();
        RecomputeUnsavedStates();
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        var result = RulePreviewHelper.Explain(BuildDraftPolicy(), NewRuleExePath, PreviewDestIp, PreviewDestPort);
        PreviewSummary = result.Summary;
    }

    private async Task<bool> ApplyPolicyAsync(bool quiet = false)
    {
        CommitPendingUiEdits?.Invoke();
        await policyApplyGate.WaitAsync();
        try
        {
            var invalidProxy = Proxies.FirstOrDefault(static p => !p.IsPortTextValid);
            if (invalidProxy is not null)
            {
                ActivityNotice = $"Proxy '{invalidProxy.Name}' has an invalid port ('{invalidProxy.PortText}'). Enter 1-65535.";
                return false;
            }

            var draft = BuildDraftPolicy();
            _ = PolicyCompiler.Compile(draft);
            lastSentPolicyGeneration = Math.Max(lastSentPolicyGeneration, draft.Generation);

            var resp = await IpcClient.SendAsync(
                new IpcRequest(IpcTransport.ProtocolVersion, "ApplyPolicy", Policy: draft),
                TimeSpan.FromSeconds(15));
            if (!resp.Ok)
            {
                ActivityNotice = $"ApplyPolicy failed ({resp.ErrorCode}): {resp.ErrorMessage}";
                return false;
            }

            var committedGen = resp.Status?.PolicyGeneration ?? draft.Generation;
            lastSentPolicyGeneration = Math.Max(lastSentPolicyGeneration, committedGen);
            loadedPolicy = draft with { Generation = committedGen };
            if (resp.Status is not null)
            {
                CurrentStatus = resp.Status;
                ApplyBadge(resp.Status, true);
            }
            RecomputeUnsavedStates();
            UpdatePreview();

            if (!quiet)
                ActivityNotice = $"Applied policy generation {committedGen}.";
            return true;
        }
        catch (Exception ex)
        {
            ActivityNotice = $"ApplyPolicy error: {ex.Message}";
            return false;
        }
        finally
        {
            policyApplyGate.Release();
        }
    }

    // -------------------------------------------------------------------------
    // Proxy Editor & Save/Revert UX
    // -------------------------------------------------------------------------

    private EditableProxyItem CreateBlankProxyDraft() => new()
    {
        Name = $"Proxy {Proxies.Count + 1}",
        Protocol = ProxyProtocol.Socks5,
        Host = "127.0.0.1",
        Port = 1080,
        EnableUdpAssociate = true
    };

    private void BeginNewProxyDraft()
    {
        SelectedProxy = null;
        EditingProxy = CreateBlankProxyDraft();
        IsNewProxyDraft = true;
        SecretUserName = "";
        SecretPassword = "";
        ProxyTestState = "Idle";
        ProxyTestSummary = "Enter proxy settings and click 'Test Proxy' before adding.";
    }

    private void CancelNewProxyDraft()
    {
        if (!IsNewProxyDraft) return;
        var first = Proxies.FirstOrDefault();
        if (first is not null)
            SelectedProxy = first;
    }

    private async Task CommitDraftProxyAsync()
    {
        CommitPendingUiEdits?.Invoke();
        if (!IsNewProxyDraft) return;
        if (!EditingProxy.IsPortTextValid)
        {
            ProxyTestState = "Fail";
            ProxyTestSummary = $"Invalid port '{EditingProxy.PortText}'. Enter a port between 1 and 65535.";
            ActivityNotice = ProxyTestSummary;
            return;
        }

        var draftDef = ToProxyDefinition(EditingProxy);
        try
        {
            _ = PolicyCompiler.Compile(new PolicyDefinition(1, [], [draftDef]));
        }
        catch (PolicyValidationException ex)
        {
            ProxyTestState = "Fail";
            ProxyTestSummary = $"Invalid settings ({ex.Code}): {ex.Message}";
            ActivityNotice = ProxyTestSummary;
            return;
        }

        var item = EditingProxy;
        if (!string.IsNullOrEmpty(SecretUserName) || !string.IsNullOrEmpty(SecretPassword))
        {
            try
            {
                var secResp = await IpcClient.SendAsync(new IpcRequest(
                    IpcTransport.ProtocolVersion,
                    "SetProxySecret",
                    ProxyId: item.Id,
                    UserName: SecretUserName,
                    Password: SecretPassword));
                if (!secResp.Ok)
                {
                    ActivityNotice = $"Failed to save credentials ({secResp.ErrorCode}): {secResp.ErrorMessage}";
                    return;
                }
                item.HasCredentials = true;
                SecretPassword = "";
            }
            catch (Exception ex)
            {
                ActivityNotice = $"Error saving credentials: {ex.Message}";
                return;
            }
        }

        Proxies.Add(item);
        IsNewProxyDraft = false;
        SelectedProxy = item;
        EnsureDefaultDnsProxySelected();
        SyncDiscoveredAddedFlags();
        RefreshAllRuleTooltips();

        if (IsConnected && CurrentStatus?.CallerIsAdmin == true)
        {
            var ok = await ApplyPolicyAsync(quiet: true);
            if (ok) ActivityNotice = $"Proxy '{item.Name}' added and applied.";
        }
        else
        {
            RecomputeUnsavedStates();
            ActivityNotice = $"Proxy '{item.Name}' added. Save as Administrator to apply.";
        }
    }

    private async Task SaveSelectedProxyAsync()
    {
        CommitPendingUiEdits?.Invoke();
        if (IsNewProxyDraft || SelectedProxy is null || !SelectedProxy.IsEditable) return;

        if (!SelectedProxy.IsPortTextValid)
        {
            ProxyTestState = "Fail";
            ProxyTestSummary = $"Invalid port '{SelectedProxy.PortText}'. Enter a port between 1 and 65535.";
            ActivityNotice = ProxyTestSummary;
            return;
        }

        var def = ToProxyDefinition(SelectedProxy);
        try
        {
            _ = PolicyCompiler.Compile(new PolicyDefinition(1, [], [def]));
        }
        catch (PolicyValidationException ex)
        {
            ProxyTestState = "Fail";
            ProxyTestSummary = $"Invalid settings ({ex.Code}): {ex.Message}";
            ActivityNotice = ProxyTestSummary;
            return;
        }

        var savedName = SelectedProxy.Name;
        var ok = await ApplyPolicyAsync(quiet: true);
        if (ok)
        {
            RefreshAllRuleTooltips();
            ActivityNotice = $"Proxy '{savedName}' saved and applied.";
        }
    }

    private void RevertSelectedProxy()
    {
        if (IsNewProxyDraft || SelectedProxy is null || loadedPolicy is null) return;
        var saved = loadedPolicy.Proxies.FirstOrDefault(p => p.Id == SelectedProxy.Id);
        if (saved is null) return;

        SelectedProxy.Name = saved.Name;
        SelectedProxy.Protocol = saved.Protocol;
        SelectedProxy.Host = saved.Host;
        SelectedProxy.Port = saved.Port;
        SelectedProxy.ConnectAddress = saved.ConnectAddress;
        SelectedProxy.OutboundInterfaceId = saved.OutboundInterfaceId;
        SelectedProxy.StrictInterfaceBinding = saved.StrictInterfaceBinding;
        SelectedProxy.EnableUdpAssociate = saved.EnableUdpAssociate;
        RecomputeUnsavedStates();
        ActivityNotice = $"Reverted unsaved edits for '{saved.Name}'.";
    }

    private async Task RemoveProxyAsync()
    {
        if (SelectedProxy is null || SelectedProxy.IsManaged) return;
        var id = SelectedProxy.Id;
        var removedName = SelectedProxy.Name;
        Proxies.Remove(SelectedProxy);
        SelectedProxy = Proxies.FirstOrDefault();
        if (SelectedProxy is null)
            BeginNewProxyDraft();

        foreach (var r in Rules)
        {
            if (r.ProxyId == id)
            {
                var next = Proxies.FirstOrDefault()?.Id;
                r.ProxyId = next;
                if (!next.HasValue && r.Action == RouteAction.Proxy)
                    r.Action = RouteAction.Direct;
            }
            var fbs = r.GetFallbackProxyIds();
            if (fbs.Contains(id))
                r.SetFallbackProxyIds(fbs.Where(x => x != id));
        }

        if (GlobalRoute.ProxyId == id)
        {
            var next = Proxies.FirstOrDefault()?.Id;
            GlobalRoute.ProxyId = next;
            if (!next.HasValue && GlobalRoute.Action == RouteAction.Proxy)
                GlobalRoute.Action = RouteAction.Direct;
        }
        var globalFbs = GlobalRoute.GetFallbackProxyIds();
        if (globalFbs.Contains(id))
            GlobalRoute.SetFallbackProxyIds(globalFbs.Where(x => x != id));

        if (SelectedDnsProxyId == id)
            EnsureDefaultDnsProxySelected();

        RefreshAllRuleTooltips();
        SyncDiscoveredAddedFlags();

        if (IsConnected && CurrentStatus?.CallerIsAdmin == true)
        {
            var ok = await ApplyPolicyAsync(quiet: true);
            if (ok) ActivityNotice = $"Proxy '{removedName}' removed and policy updated.";
        }
        else
        {
            RecomputeUnsavedStates();
            ActivityNotice = $"Proxy '{removedName}' removed from draft.";
        }
    }

    private async Task SaveProxySecretAsync()
    {
        CommitPendingUiEdits?.Invoke();
        if (SelectedProxy is null || IsNewProxyDraft) return;
        try
        {
            var resp = await IpcClient.SendAsync(new IpcRequest(
                IpcTransport.ProtocolVersion,
                "SetProxySecret",
                ProxyId: SelectedProxy.Id,
                UserName: SecretUserName,
                Password: SecretPassword));
            if (!resp.Ok)
            {
                ActivityNotice = $"Save secret failed ({resp.ErrorCode}): {resp.ErrorMessage}";
                return;
            }
            SelectedProxy.HasCredentials = true;
            SecretPassword = "";
            if (IsConnected && CurrentStatus?.CallerIsAdmin == true)
            {
                var ok = await ApplyPolicyAsync(quiet: true);
                if (ok) ActivityNotice = $"DPAPI secret saved and applied for proxy {SelectedProxy.Name}.";
            }
            else
            {
                RecomputeUnsavedStates();
                ActivityNotice = $"DPAPI secret saved for proxy {SelectedProxy.Name}. Apply policy to activate.";
            }
        }
        catch (Exception ex)
        {
            ActivityNotice = $"Save secret error: {ex.Message}";
        }
    }

    private async Task DeleteProxySecretAsync()
    {
        if (SelectedProxy is null || IsNewProxyDraft) return;
        try
        {
            var resp = await IpcClient.SendAsync(new IpcRequest(
                IpcTransport.ProtocolVersion,
                "DeleteProxySecret",
                ProxyId: SelectedProxy.Id));
            if (!resp.Ok)
            {
                ActivityNotice = $"Delete secret failed ({resp.ErrorCode}): {resp.ErrorMessage}";
                return;
            }
            SelectedProxy.HasCredentials = false;
            if (IsConnected && CurrentStatus?.CallerIsAdmin == true)
            {
                var ok = await ApplyPolicyAsync(quiet: true);
                if (ok) ActivityNotice = $"Secret deleted for {SelectedProxy.Name}.";
            }
            else
            {
                RecomputeUnsavedStates();
                ActivityNotice = $"Secret deleted for {SelectedProxy.Name}. Apply policy to activate.";
            }
        }
        catch (Exception ex)
        {
            ActivityNotice = $"Delete secret error: {ex.Message}";
        }
    }

    private async Task TestEditingProxyAsync()
    {
        CommitPendingUiEdits?.Invoke();
        if (!EditingProxy.IsPortTextValid)
        {
            ProxyTestState = "Fail";
            ProxyTestSummary = $"Invalid proxy port '{EditingProxy.PortText}'.";
            return;
        }
        var draft = ToProxyDefinition(EditingProxy);
        var inlineUser = string.IsNullOrEmpty(SecretUserName) ? null : SecretUserName;
        var inlinePass = string.IsNullOrEmpty(SecretPassword) ? null : SecretPassword;
        await TestProxyDefinitionAsync(draft, inlineUser, inlinePass);
    }

    private async Task TestProxyDefinitionAsync(ProxyDefinition draft, string? inlineUser, string? inlinePass)
    {
        if (string.IsNullOrWhiteSpace(draft.Host) || draft.Port == 0)
        {
            ProxyTestState = "Fail";
            ProxyTestSummary = "Enter proxy Host and Port before testing.";
            return;
        }
        if (string.IsNullOrWhiteSpace(TestTargetHost) ||
            !ushort.TryParse(TestTargetPortText?.Trim(), out var targetPort) || targetPort == 0)
        {
            ProxyTestState = "Fail";
            ProxyTestSummary = "Enter a valid Test Target host and port (for example, 1.1.1.1 and 443).";
            return;
        }

        ProxyTestState = "Testing";
        ProxyTestSummary = $"Testing {draft.Protocol} {draft.Host}:{draft.Port} -> {TestTargetHost}:{targetPort}...";
        try
        {
            var resp = await IpcClient.SendAsync(
                new IpcRequest(
                    IpcTransport.ProtocolVersion,
                    "TestProxy",
                    ProxyId: draft.Id == Guid.Empty ? null : draft.Id,
                    UserName: inlineUser,
                    Password: inlinePass,
                    TestTargetHost: TestTargetHost.Trim(),
                    TestTargetPort: targetPort,
                    TestProxyDraft: draft),
                TimeSpan.FromSeconds(20));

            if (!resp.Ok || resp.ProxyTest is null)
            {
                ProxyTestState = "Fail";
                ProxyTestSummary = $"Error ({resp.ErrorCode}): {resp.ErrorMessage}";
                return;
            }

            if (resp.ProxyTest.Succeeded)
            {
                ProxyTestState = "Ok";
                ProxyTestSummary = $"OK in {resp.ProxyTest.ElapsedMs} ms ({resp.ProxyTest.Detail})";
            }
            else
            {
                ProxyTestState = "Fail";
                ProxyTestSummary = $"Failed ({resp.ProxyTest.ErrorCode}): {resp.ProxyTest.Detail}";
            }
        }
        catch (Exception ex)
        {
            ProxyTestState = "Fail";
            ProxyTestSummary = $"Test error: {ex.Message}";
        }
    }

    private static ProxyDefinition ToProxyDefinition(EditableProxyItem p)
    {
        var host = p.Host.Trim();
        var connectAddr = string.IsNullOrWhiteSpace(p.ConnectAddress) ? null : p.ConnectAddress.Trim();
        if (connectAddr is null && string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            connectAddr = "127.0.0.1";

        return new ProxyDefinition(
            p.Id,
            string.IsNullOrWhiteSpace(p.Name) ? $"{p.Protocol} {host}:{p.Port}" : p.Name.Trim(),
            p.Protocol,
            host,
            p.Port,
            p.HasCredentials,
            connectAddr,
            string.IsNullOrWhiteSpace(p.OutboundInterfaceId) ? null : p.OutboundInterfaceId.Trim(),
            p.StrictInterfaceBinding,
            p.Protocol == ProxyProtocol.Socks5 && p.EnableUdpAssociate,
            p.ManagedBy,
            p.ManagedKey);
    }

    // -------------------------------------------------------------------------
    // Change tracking hooks
    // -------------------------------------------------------------------------

    private void HookEditingProxy(EditableProxyItem item)
    {
        item.PropertyChanged += OnEditingProxyPropertyChanged;
    }

    private void UnhookEditingProxy(EditableProxyItem item)
    {
        item.PropertyChanged -= OnEditingProxyPropertyChanged;
    }

    private void OnEditingProxyPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditableProxyItem.Name))
        {
            OnPropertyChanged(nameof(ProxyEditorHeader));
            RefreshAllRuleTooltips();
        }
        RecomputeUnsavedStates();
    }

    private void HookRule(EditableRuleItem rule)
    {
        rule.PropertyChanged += OnRulePropertyChanged;
    }

    private void UnhookRule(EditableRuleItem rule)
    {
        rule.PropertyChanged -= OnRulePropertyChanged;
    }

    private void OnRulePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!suppressDirtyTracking && sender is EditableRuleItem changedRule)
        {
            if (e.PropertyName == nameof(EditableRuleItem.ProxyId) && changedRule.ProxyId.HasValue)
            {
                changedRule.PreferredProxyId = changedRule.ProxyId.Value;
                rulePreferredProxies[changedRule.Id] = changedRule.ProxyId.Value;
                SaveUiPreferences();
            }

            if (changedRule.IsBuiltInTestBench &&
                e.PropertyName is nameof(EditableRuleItem.ProxyId)
                    or nameof(EditableRuleItem.Action)
                    or nameof(EditableRuleItem.IncludeChildren)
                    or nameof(EditableRuleItem.AllowUdp)
                    or nameof(EditableRuleItem.DestinationDomainsText)
                    or nameof(EditableRuleItem.DomainFilterMode)
                    or nameof(EditableRuleItem.FallbackProxyIdsText))
            {
                testBenchRuleEdited = true;
            }
        }

        if (e.PropertyName is nameof(EditableRuleItem.ProxyId)
            or nameof(EditableRuleItem.Action)
            or nameof(EditableRuleItem.DestinationDomainsText)
            or nameof(EditableRuleItem.DomainFilterMode)
            or nameof(EditableRuleItem.FallbackProxyIdsText))
            RefreshAllRuleTooltips();

        RecomputeUnsavedStates();
        UpdatePreview();
    }

    private void RefreshAllRuleTooltips()
    {
        var lookup = Proxies.ToDictionary(static p => p.Id, static p => p.Name);
        GlobalRoute.RefreshFallbackTooltip(lookup);
        for (var i = 0; i < Rules.Count; i++)
        {
            var rule = Rules[i];
            rule.RefreshFallbackTooltip(lookup);
            var hasLowerSameApp = false;
            if (!string.IsNullOrWhiteSpace(rule.ExecutablePath))
            {
                var path = rule.ExecutablePath.Trim();
                for (var j = i + 1; j < Rules.Count; j++)
                {
                    if (string.Equals(Rules[j].ExecutablePath.Trim(), path, StringComparison.OrdinalIgnoreCase))
                    {
                        hasLowerSameApp = true;
                        break;
                    }
                }
            }
            rule.RefreshDomainTargetSummary(lookup, GlobalRoute.Action, GlobalRoute.ProxyId, hasLowerSameApp);
        }
    }

    public void RecomputeUnsavedStates()
    {
        // 1. EditingProxy unsaved check (only for existing editable proxies)
        if (IsNewProxyDraft || SelectedProxy is null || !SelectedProxy.IsEditable || loadedPolicy is null)
        {
            HasUnsavedProxyChanges = false;
        }
        else
        {
            var saved = loadedPolicy.Proxies.FirstOrDefault(p => p.Id == SelectedProxy.Id);
            HasUnsavedProxyChanges = saved is null || !SelectedProxy.IsPortTextValid || ToProxyDefinition(SelectedProxy) != saved;
        }

        // 2. Overall policy unsaved check
        if (loadedPolicy is null)
        {
            HasUnsavedPolicyChanges = false;
            return;
        }

        var draft = BuildDraftPolicy();
        if (draft.Proxies.Count != loadedPolicy.Proxies.Count)
        {
            HasUnsavedPolicyChanges = true;
            return;
        }
        for (var i = 0; i < draft.Proxies.Count; i++)
        {
            if (draft.Proxies[i] != loadedPolicy.Proxies[i])
            {
                HasUnsavedPolicyChanges = true;
                return;
            }
        }

        if (!DefaultRoutesEqual(draft.DefaultRoute, loadedPolicy.DefaultRoute))
        {
            HasUnsavedPolicyChanges = true;
            return;
        }

        // Compare rules; ignore a newly auto-injected Row 0 only if it wasn't persisted yet AND wasn't edited by the user.
        var savedHasTestBench = loadedPolicy.Rules.Any(r => TestBenchLocator.IsTestBenchExecutable(r.ExecutablePath));
        var draftRulesToCompare = (savedHasTestBench || testBenchRuleEdited)
            ? draft.Rules
            : draft.Rules.Where(r => !TestBenchLocator.IsTestBenchExecutable(r.ExecutablePath)).ToArray();

        if (draftRulesToCompare.Count != loadedPolicy.Rules.Count)
        {
            HasUnsavedPolicyChanges = true;
            return;
        }

        var sortedSaved = loadedPolicy.Rules.OrderBy(r => r.Priority).ToArray();
        var sortedDraft = draftRulesToCompare.OrderBy(r => r.Priority).ToArray();
        for (var i = 0; i < sortedDraft.Length; i++)
        {
            if (!RulesEqual(sortedDraft[i], sortedSaved[i]))
            {
                HasUnsavedPolicyChanges = true;
                return;
            }
        }

        HasUnsavedPolicyChanges = false;
    }

    private static bool RulesEqual(RuleDefinition a, RuleDefinition b)
    {
        if (a.Id != b.Id ||
            a.Priority != b.Priority ||
            !string.Equals(a.ExecutablePath, b.ExecutablePath, StringComparison.OrdinalIgnoreCase) ||
            a.IncludeChildren != b.IncludeChildren ||
            a.Action != b.Action ||
            a.ProxyId != b.ProxyId ||
            a.AllowUdp != b.AllowUdp)
            return false;

        var aDomains = a.DestinationDomains ?? [];
        var bDomains = b.DestinationDomains ?? [];
        if (aDomains.Count != bDomains.Count || !aDomains.SequenceEqual(bDomains, StringComparer.OrdinalIgnoreCase))
            return false;
        if (aDomains.Count > 0 && a.DomainFilterMode != b.DomainFilterMode)
            return false;

        var aFb = a.FallbackProxyIds ?? [];
        var bFb = b.FallbackProxyIds ?? [];
        if (aFb.Count != bFb.Count || !aFb.SequenceEqual(bFb))
            return false;

        return true;
    }

    private static bool DefaultRoutesEqual(GlobalRouteDefinition? a, GlobalRouteDefinition? b)
    {
        var aAction = a is { Action: RouteAction.Proxy or RouteAction.Block } ? a.Action : RouteAction.Direct;
        var bAction = b is { Action: RouteAction.Proxy or RouteAction.Block } ? b.Action : RouteAction.Direct;
        if (aAction != bAction) return false;
        if (aAction == RouteAction.Direct) return true;
        if ((a?.AllowUdp ?? true) != (b?.AllowUdp ?? true)) return false;
        if (aAction == RouteAction.Block) return true;
        if (a?.ProxyId != b?.ProxyId) return false;

        var aFb = a?.FallbackProxyIds ?? [];
        var bFb = b?.FallbackProxyIds ?? [];
        return aFb.Count == bFb.Count && aFb.SequenceEqual(bFb);
    }

    // -------------------------------------------------------------------------
    // Discovery cache & Activity
    // -------------------------------------------------------------------------

    private void UpsertDiscoveredProxy(DiscoveredProxy item)
    {
        if (Proxies.Any(p => p.IsManaged && p.IsCompanionOnline &&
            string.Equals(p.Host.Trim(), item.Host, StringComparison.OrdinalIgnoreCase) &&
            p.Port == item.Port))
        {
            return;
        }
        var existing = DiscoveredProxies.FirstOrDefault(d =>
            string.Equals(d.Host, item.Host, StringComparison.OrdinalIgnoreCase) &&
            d.Port == item.Port);
        if (existing is not null)
        {
            existing.LatencyMs = item.LatencyMs;
            existing.OwnerInfo = item.OwnerInfo;
            existing.DiscoveredUtc = item.DiscoveredUtc;
        }
        else
        {
            var vm = new DiscoveredProxyItem(item);
            var insertIdx = item.Source == ProxyDiscoverySource.Localhost
                ? DiscoveredProxies.TakeWhile(d => d.Source == ProxyDiscoverySource.Localhost).Count()
                : DiscoveredProxies.Count;
            DiscoveredProxies.Insert(insertIdx, vm);
        }
        SyncDiscoveredAddedFlags();
        SaveDiscoveredCache();
        ClearDiscoveredCommand.RaiseCanExecuteChanged();
    }

    private void SyncDiscoveredAddedFlags()
    {
        foreach (var d in DiscoveredProxies)
        {
            d.IsAlreadyAdded = Proxies.Any(p =>
                string.Equals(p.Host.Trim(), d.Host, StringComparison.OrdinalIgnoreCase) &&
                p.Port == d.Port);
        }
    }

    private void LoadPersistedUiState()
    {
        var prefs = UiPreferencesStore.LoadPreferences();
        if (prefs.RulePreferredProxies is not null)
        {
            foreach (var (ruleId, proxyId) in prefs.RulePreferredProxies)
                rulePreferredProxies[ruleId] = proxyId;
        }
        if (!string.IsNullOrWhiteSpace(prefs.LanScanPortsText))
            lanScanPortsText = prefs.LanScanPortsText;
        themePreference = ThemeManager.ParsePreference(prefs.ThemeMode);
        languagePreference = LocalizationManager.ParseLanguage(prefs.Language);
        OnPropertyChanged(nameof(ThemePreference));
        OnPropertyChanged(nameof(IsThemeAuto));
        OnPropertyChanged(nameof(IsThemeDark));
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(LanguagePreference));
        OnPropertyChanged(nameof(IsLangEn));
        OnPropertyChanged(nameof(IsLangRu));
        OnPropertyChanged(nameof(ThemeStatusSummary));
        OnPropertyChanged(nameof(ThemeStatusSummary));

        var cached = UiPreferencesStore.LoadDiscoveredProxies();
        foreach (var item in cached
            .OrderBy(static c => c.Source)
            .ThenBy(static c => c.Host, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static c => c.Port))
        {
            DiscoveredProxies.Add(new DiscoveredProxyItem(item));
        }
        if (DiscoveredProxies.Count > 0)
            DiscoveryStatusText = $"Loaded from cache: {DiscoveredProxies.Count} open passwordless proxies.";
        ClearDiscoveredCommand.RaiseCanExecuteChanged();
    }

    private void ClearActivityHistory()
    {
        activityClearedAfterUtc = DateTimeOffset.UtcNow;
        for (var i = ActiveConnections.Count - 1; i >= 0; i--)
        {
            if (!ActiveConnections[i].IsActive)
                ActiveConnections.RemoveAt(i);
        }
        ActivityCountSummary = $"{ActiveConnections.Count} ACTIVE · 0 RECENT";
        ActivityNotice = "Cleared closed flow history.";
    }

    private void SaveDiscoveredCache() =>
        UiPreferencesStore.SaveDiscoveredProxies(DiscoveredProxies.Select(static d => d.ToRecord()));

    private void SaveUiPreferences() =>
        UiPreferencesStore.SavePreferences(new UiPreferencesState(
            new Dictionary<Guid, Guid>(rulePreferredProxies),
            lanScanPortsText,
            themePreference.ToString(),
            languagePreference.ToString()));

    private static void Dispatch(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher is null || app.Dispatcher.CheckAccess())
            action();
        else
            app.Dispatcher.BeginInvoke(action);
    }

    // -------------------------------------------------------------------------
    // DNS & Boot Guard
    // -------------------------------------------------------------------------

    private void AddSplitDnsRule()
    {
        CommitPendingUiEdits?.Invoke();
        if (string.IsNullOrWhiteSpace(NewSplitSuffix) || string.IsNullOrWhiteSpace(NewSplitResolverIp))
        {
            ActivityNotice = "Split DNS requires suffix and resolver IP.";
            return;
        }
        if (!ushort.TryParse(NewSplitResolverPortText?.Trim(), out var splitPort) || splitPort == 0)
        {
            ActivityNotice = "Split DNS resolver port must be between 1 and 65535.";
            return;
        }
        SplitDnsRules.Add(new EditableSplitDnsItem
        {
            Suffix = NewSplitSuffix.Trim(),
            ResolverIp = NewSplitResolverIp.Trim(),
            ResolverPort = splitPort
        });
        NewSplitSuffix = "";
        dnsSettingsDirty = true;
    }

    private void RemoveSplitDnsRule()
    {
        if (SelectedSplitDnsRule is null) return;
        SplitDnsRules.Remove(SelectedSplitDnsRule);
        SelectedSplitDnsRule = SplitDnsRules.FirstOrDefault();
        dnsSettingsDirty = true;
    }

    private async Task ApplyDnsAsync()
    {
        CommitPendingUiEdits?.Invoke();
        await dnsApplyGate.WaitAsync();
        try
        {
            DnsConfiguration cfg;
            if (!UseGlobalSecureDns)
            {
                cfg = new DnsConfiguration(DnsMode.SystemDns);
            }
            else
            {
                var proxy = (SelectedDnsProxyId.HasValue ? Proxies.FirstOrDefault(p => p.Id == SelectedDnsProxyId.Value) : null)
                    ?? SelectedProxy
                    ?? Proxies.FirstOrDefault();
                if (proxy is null)
                {
                    ActivityNotice = "Global Secure DNS requires at least one configured proxy.";
                    return;
                }
                if (!ushort.TryParse(DohPortText?.Trim(), out var dohPort) || dohPort == 0)
                {
                    ActivityNotice = "DoH port must be between 1 and 65535.";
                    return;
                }
                var splits = SplitDnsRules
                    .Select(s => new SplitDnsRule(s.Suffix.Trim(), s.ResolverIp.Trim(), s.ResolverPort))
                    .ToArray();
                cfg = new DnsConfiguration(
                    DnsMode.GlobalSecureDns,
                    proxy.Id,
                    new DohEndpointDefinition(DohHost.Trim(), dohPort, DohPath.Trim(),
                        string.IsNullOrWhiteSpace(DohBootstrapIp) ? null : DohBootstrapIp.Trim()),
                    splits,
                    53,
                    ApplyHostAdapterDns,
                    EnforceWfpPortGuard);
            }
            var resp = await IpcClient.SendAsync(
                new IpcRequest(IpcTransport.ProtocolVersion, "SetDnsConfig", DnsConfig: cfg),
                TimeSpan.FromSeconds(25));
            if (!resp.Ok)
            {
                ActivityNotice = $"Apply DNS failed ({resp.ErrorCode}): {resp.ErrorMessage}";
                return;
            }
            dnsSettingsDirty = false;
            dnsConfigHydrated = true;
            if (resp.Status is not null)
            {
                CurrentStatus = resp.Status;
                ApplyBadge(resp.Status, true);
            }
            if (resp.DnsStats is not null)
                CurrentDnsStats = resp.DnsStats;
            if (resp.DnsRestore is not null)
                FormatRestoreReport(resp.DnsRestore);
            ActivityNotice = $"DNS mode updated to {resp.DnsStats?.Mode}.";
        }
        catch (Exception ex)
        {
            ActivityNotice = $"Apply DNS error: {ex.Message}";
        }
        finally
        {
            dnsApplyGate.Release();
        }
    }

    private async Task RestoreDnsAsync()
    {
        await dnsApplyGate.WaitAsync();
        try
        {
            var resp = await IpcClient.SendAsync(
                new IpcRequest(IpcTransport.ProtocolVersion, "RestoreDns"),
                TimeSpan.FromSeconds(25));
            if (!resp.Ok)
            {
                ActivityNotice = $"Restore DNS failed ({resp.ErrorCode}): {resp.ErrorMessage}";
                return;
            }
            if (resp.Status is not null)
            {
                CurrentStatus = resp.Status;
                ApplyBadge(resp.Status, true);
            }
            if (resp.DnsStats is not null)
                CurrentDnsStats = resp.DnsStats;
            if (resp.DnsRestore is not null)
                FormatRestoreReport(resp.DnsRestore);
            suppressDirtyTracking = true;
            try { UseGlobalSecureDns = false; }
            finally { suppressDirtyTracking = false; }
            dnsSettingsDirty = false;
            ActivityNotice = "Restored System DNS.";
        }
        catch (Exception ex)
        {
            ActivityNotice = $"Restore DNS error: {ex.Message}";
        }
        finally
        {
            dnsApplyGate.Release();
        }
    }

    private void FormatRestoreReport(DnsRestoreReport report)
    {
        DnsRestoreSummary = report.Conflicts.Count == 0
            ? $"Restored {report.RestoredAdapters} adapter(s) with zero conflicts."
            : $"Restored {report.RestoredAdapters} adapter(s); skipped {report.Conflicts.Count} conflict(s): " +
              string.Join("; ", report.Conflicts.Select(c => $"{c.InterfaceName} ({c.Family}): actual={string.Join(",", c.ActualCurrent)}"));
    }

    private async Task DisconnectSelectedAsync()
    {
        if (SelectedConnection is null) return;
        try
        {
            var resp = await IpcClient.SendAsync(new IpcRequest(
                IpcTransport.ProtocolVersion,
                "DisconnectConnection",
                ConnectionId: SelectedConnection.ConnectionId));
            ActivityNotice = resp.Ok
                ? $"Disconnected connection #{SelectedConnection.ConnectionId}."
                : $"Disconnect failed ({resp.ErrorCode}): {resp.ErrorMessage}";
            await RefreshAsync(includePolicySync: false, forceActivityRefresh: true);
        }
        catch (Exception ex)
        {
            ActivityNotice = $"Disconnect error: {ex.Message}";
        }
    }

    private async Task ApplyBootGuardAsync()
    {
        CommitPendingUiEdits?.Invoke();
        try
        {
            var resp = await IpcClient.SendAsync(new IpcRequest(
                IpcTransport.ProtocolVersion,
                "SetBootGuard",
                GlobalBootGuard: GlobalBootGuard));
            if (!resp.Ok)
            {
                ActivityNotice = $"BootGuard update failed ({resp.ErrorCode}): {resp.ErrorMessage}";
                return;
            }
            bootGuardDirty = false;
            if (resp.Status is not null)
            {
                CurrentStatus = resp.Status;
                ApplyBadge(resp.Status, true);
            }
            ActivityNotice = $"Boot protection set to {resp.Status?.BootProtection}.";
        }
        catch (Exception ex)
        {
            ActivityNotice = $"BootGuard error: {ex.Message}";
        }
    }

    private const string DisconnectedNoticePrefix = "Service disconnected: ";

    private void MarkDisconnected(string message)
    {
        IsConnected = false;
        CurrentStatus = null;
        ApplyBadge(null, false);
        ActivityNotice = DisconnectedNoticePrefix + message;
    }

    private void ApplyBadge(ServiceStatusDto? status, bool connected)
    {
        var evaluated = ProtectionBadgeHelper.Evaluate(status, connected);
        BadgeKind = evaluated.Kind;
        var ru = LocalizationManager.IsRussian;

        if (!connected || status is null)
        {
            BadgeTitle = ru ? "Сервис остановлен" : "Service Stopped";
            BadgeDetail = ru
                ? "Фоновая служба маршрутизации не запущена."
                : "Background routing service is not running.";
            return;
        }

        switch (evaluated.Kind)
        {
            case ProtectionBadgeKind.Protected:
                BadgeTitle = ru ? "Защита активна (Шифрованный DNS)" : "Protected (Encrypted DNS)";
                BadgeDetail = ru
                    ? "Маршрутизация приложений и шифрованный DNS (DoH) активны."
                    : "Per-app routing and encrypted DoH DNS are active.";
                break;
            case ProtectionBadgeKind.ProtectedWithDnsNotice:
                BadgeTitle = ru ? "Защита активна (Системный DNS)" : "Protected (System DNS)";
                BadgeDetail = ru
                    ? "Маршрутизация приложений активна · используется системный DNS Windows."
                    : "Per-app routing is active · using Windows System DNS.";
                break;
            case ProtectionBadgeKind.Applying:
                BadgeTitle = ru ? "Применение политики..." : "Applying Policy...";
                BadgeDetail = ru ? "Обновление правил маршрутизации." : "Updating active routing rules.";
                break;
            case ProtectionBadgeKind.FailClosed:
                BadgeTitle = ru ? "Защитная блокировка (Fail-Closed)" : evaluated.Title;
                BadgeDetail = !string.IsNullOrWhiteSpace(status.LastError)
                    ? status.LastError
                    : evaluated.Detail;
                break;
            case ProtectionBadgeKind.Degraded:
                BadgeTitle = ru ? "Ограниченная защита" : evaluated.Title;
                BadgeDetail = !string.IsNullOrWhiteSpace(status.LastError)
                    ? status.LastError
                    : evaluated.Detail;
                break;
            case ProtectionBadgeKind.RestartRequired:
                BadgeTitle = ru ? "Требуется перезапуск службы" : evaluated.Title;
                BadgeDetail = evaluated.Detail;
                break;
            default:
                BadgeTitle = ru ? "Готов к работе" : "Ready";
                BadgeDetail = ru
                    ? "Сервис запущен · добавьте правило или включите режим Все приложения."
                    : "Service is running · add a rule or enable All Applications mode.";
                break;
        }
    }
}
