namespace AppRoute.Contracts;

public enum DnsMode : byte
{
    SystemDns = 0,
    GlobalSecureDns = 1
}

public sealed record DohEndpointDefinition(
    string Host,
    ushort Port,
    string Path,
    string? BootstrapIp = null);

public sealed record SplitDnsRule(
    string Suffix,
    string ResolverIp,
    ushort ResolverPort = 53);

public sealed record PerAppDnsRule(
    string ExecutablePath,
    Guid ProxyId,
    DohEndpointDefinition DohEndpoint,
    bool IncludeChildren = false);

public sealed record DnsConfiguration(
    DnsMode Mode,
    Guid? ProxyId = null,
    DohEndpointDefinition? DohEndpoint = null,
    IReadOnlyList<SplitDnsRule>? SplitDnsRules = null,
    ushort ListenPort = 53,
    bool ApplyHostAdapterDns = true,
    bool EnforceWfpPortGuard = true,
    IReadOnlyList<PerAppDnsRule>? PerAppDnsRules = null);

public sealed record AdapterDnsSnapshot(
    string InterfaceGuid,
    string InterfaceName,
    bool Ipv4WasDhcp,
    IReadOnlyList<string> Ipv4OriginalServers,
    IReadOnlyList<string> Ipv4AppliedServers,
    bool Ipv6WasDhcp,
    IReadOnlyList<string> Ipv6OriginalServers,
    IReadOnlyList<string> Ipv6AppliedServers);

public sealed record DnsRestoreConflict(
    string InterfaceGuid,
    string InterfaceName,
    string Family,
    IReadOnlyList<string> ExpectedByAppRoute,
    IReadOnlyList<string> ActualCurrent,
    IReadOnlyList<string> OriginalSaved);

public sealed record DnsRestoreReport(
    int RestoredAdapters,
    IReadOnlyList<DnsRestoreConflict> Conflicts);

public sealed record DnsStatsDto(
    DnsMode Mode,
    bool ResolverRunning,
    ushort ListenPort,
    int WfpDnsGuardFilters,
    long TotalQueries,
    long CacheHits,
    long DohQueries,
    long SplitDnsQueries,
    long TruncatedUdpReplies,
    long TcpQueries,
    long FailedQueries,
    int SnapshotCount,
    long PerAppDnsQueries = 0);
