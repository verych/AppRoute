using System.Net;
using System.Text.Json.Serialization;

namespace AppRoute.Contracts;

public enum RouteAction : byte
{
    SystemDefault = 0,
    Direct = 1,
    Proxy = 2,
    Block = 3
}

public enum TransportProtocol : byte
{
    Tcp = 6,
    Udp = 17
}

public enum ProxyProtocol : byte
{
    Socks5 = 1,
    HttpConnect = 2,
    HttpsConnect = 3
}

public enum DomainFilterMode : byte
{
    IncludeOnly = 0,
    Exclude = 1
}

public sealed record ProxyDefinition(
    Guid Id,
    string Name,
    ProxyProtocol Protocol,
    string Host,
    ushort Port,
    bool HasCredentials,
    string? ConnectAddress = null,
    string? OutboundInterfaceId = null,
    bool StrictInterfaceBinding = false,
    bool EnableUdpAssociate = false,
    string? ManagedBy = null,
    string? ManagedKey = null);

// Credentials are intentionally kept outside PolicyDefinition and its serialization.
public sealed class ProxyCredentials(string userName, string password)
{
    public string UserName { get; } = userName;
    [JsonIgnore]
    public string Password { get; } = password;

    public override string ToString() => "ProxyCredentials([redacted])";
}

public sealed record PortRange(ushort Start, ushort End);

public sealed record RuleDefinition(
    Guid Id,
    int Priority,
    string ExecutablePath,
    bool IncludeChildren,
    RouteAction Action,
    Guid? ProxyId = null,
    string? UserSid = null,
    IReadOnlyList<string>? DestinationCidrs = null,
    IReadOnlyList<PortRange>? DestinationPorts = null,
    IReadOnlyList<Guid>? FallbackProxyIds = null,
    IReadOnlyList<string>? DestinationDomains = null,
    bool AllowUdp = false,
    DomainFilterMode DomainFilterMode = DomainFilterMode.IncludeOnly);

public sealed record GlobalRouteDefinition(
    RouteAction Action = RouteAction.Direct,
    Guid? ProxyId = null,
    IReadOnlyList<Guid>? FallbackProxyIds = null,
    bool AllowUdp = true);

public sealed record PolicyDefinition(
    ulong Generation,
    IReadOnlyList<RuleDefinition> Rules,
    IReadOnlyList<ProxyDefinition> Proxies,
    GlobalRouteDefinition? DefaultRoute = null);

public sealed record ProcessIdentity(uint ProcessId, long CreationTimeTicks, string ExecutablePath, string? UserSid);

public sealed record ConnectionRequest(
    ProcessIdentity Process,
    IReadOnlyList<ProcessIdentity> VerifiedAncestors,
    IPAddress DestinationAddress,
    ushort DestinationPort,
    TransportProtocol Protocol,
    string? DestinationDomain = null);

public sealed record PolicyDecision(
    RouteAction Action,
    Guid? RuleId,
    Guid? ProxyId,
    ulong Generation,
    string Reason,
    IReadOnlyList<Guid>? FallbackProxyIds = null);

public sealed record DestinationEndpoint(string Host, ushort Port)
{
    public bool IsIpAddress => IPAddress.TryParse(Host, out _);
}
