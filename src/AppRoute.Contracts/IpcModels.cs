namespace AppRoute.Contracts;

public enum ServiceProtectionState
{
    Starting = 0,
    Applying = 1,
    Ready = 2,
    Degraded = 3,
    FailClosed = 4,
    RestartRequired = 5,
    Disabled = 6
}

public enum ProtectionLevel
{
    Inactive = 0,
    Active = 1,
    FailClosed = 2,
    Degraded = 3
}

public sealed record ServiceStatusDto(
    ServiceProtectionState State,
    ProtectionLevel TransportProtection,
    ProtectionLevel DnsProtection,
    ProtectionLevel BootProtection,
    string DnsMode,
    ulong PolicyGeneration,
    ulong DriverGeneration,
    uint LiveRoutes,
    uint KernelRules,
    int PersistentGuards,
    ulong TrackedFlows,
    ulong AbortedFlows,
    ulong KernelMatches,
    ulong WatchdogTimeouts,
    ulong RelayRevocations,
    bool RelayHealthy,
    int ActiveRelayConnections,
    string? CallerSid,
    bool CallerIsAdmin,
    string? LastError,
    string InterceptBackend = "WfpDriver",
    bool VpnConflictDetected = false,
    string? VpnConflictDetail = null);

public sealed record NetworkAdapterDto(
    string InterfaceGuid,
    string Name,
    string Description,
    uint InterfaceIndex,
    bool IsUp,
    bool IsTunnelOrVpn,
    IReadOnlyList<string> IpAddresses);

public sealed record ActiveConnectionDto(
    ulong ConnectionId,
    uint ProcessId,
    Guid RuleId,
    Guid ProxyId,
    string Destination,
    ulong Generation,
    DateTimeOffset StartedUtc,
    long BytesSent,
    long BytesReceived,
    string Protocol = "TCP",
    string Status = "Active",
    string? ProcessName = null,
    DateTimeOffset? EndedUtc = null);

public sealed record ProxyTestResultDto(
    bool Succeeded,
    string? ErrorCode,
    string? Detail,
    long ElapsedMs,
    string? ExternalIp = null);

public sealed record IpcRequest(
    int ProtocolVersion,
    string Command,
    PolicyDefinition? Policy = null,
    Guid? ProxyId = null,
    string? UserName = null,
    string? Password = null,
    string? TestTargetHost = null,
    ushort? TestTargetPort = null,
    ulong? ConnectionId = null,
    DnsConfiguration? DnsConfig = null,
    bool? GlobalBootGuard = null,
    ProxyDefinition? TestProxyDraft = null);

public sealed record RouteTrafficDto(
    string RouteKey,
    string RouteName,
    bool IsDirect,
    long BytesSent,
    long BytesReceived,
    int ActiveFlows,
    long TotalConnections,
    long AllTimeBytesSent = 0,
    long AllTimeBytesReceived = 0);

public sealed record AppTrafficDto(
    string ProcessName,
    string? ExecutablePath,
    long BytesSent,
    long BytesReceived,
    long ProxiedBytes,
    long DirectBytes,
    int ActiveFlows,
    long AllTimeBytesSent = 0,
    long AllTimeBytesReceived = 0,
    long AllTimeProxiedBytes = 0,
    long AllTimeDirectBytes = 0,
    string? LastRouteName = null);

public sealed record TrafficSnapshotDto(
    DateTimeOffset CapturedUtc,
    long TotalBytesSent,
    long TotalBytesReceived,
    long ProxiedBytesSent,
    long ProxiedBytesReceived,
    long DirectBytesSent,
    long DirectBytesReceived,
    int ActiveDirectFlows,
    int ActiveProxiedFlows,
    IReadOnlyList<RouteTrafficDto> Routes,
    IReadOnlyList<AppTrafficDto> TopApps,
    long AllTimeTotalSent = 0,
    long AllTimeTotalReceived = 0,
    long AllTimeProxiedBytes = 0,
    long AllTimeDirectBytes = 0);

public sealed record IpcResponse(
    int ProtocolVersion,
    bool Ok,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    ServiceStatusDto? Status = null,
    PolicyDefinition? Policy = null,
    IReadOnlyList<ActiveConnectionDto>? Connections = null,
    ProxyTestResultDto? ProxyTest = null,
    DnsStatsDto? DnsStats = null,
    DnsRestoreReport? DnsRestore = null,
    IReadOnlyList<NetworkAdapterDto>? Adapters = null,
    DnsConfiguration? DnsConfig = null,
    TrafficSnapshotDto? Traffic = null);
