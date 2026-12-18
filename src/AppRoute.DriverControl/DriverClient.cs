using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AppRoute.DriverControl;

public enum DriverRouteMode : ushort
{
    Block = 1,
    Proxy = 2
}

public sealed record DriverConfiguration(
    ulong Generation,
    Guid RuleId,
    Guid ProxyId,
    uint TargetPid,
    uint RelayPid,
    long TargetCreationTime,
    long RelayCreationTime,
    ushort RelayPort,
    DriverRouteMode Mode,
    bool IncludeChildren = false);

public sealed record DriverKernelRule(
    Guid RuleId,
    Guid ProxyId,
    uint Priority,
    uint RelayPid,
    long RelayCreationTime,
    ushort RelayPort,
    DriverRouteMode Mode,
    string NtPath,
    bool IncludeChildren = false);

public sealed record DriverStatus(
    ulong Generation,
    uint LiveRoutes,
    uint Rules,
    ulong TrackedFlows,
    ulong AbortedFlows,
    ulong UntrackedFlows,
    ulong KernelMatches,
    ulong WatchdogTimeouts,
    ulong RelayRevocations,
    bool RelayHealthy);

public static class NtPathResolver
{
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint VolumeNameNt = 0x2;

    public static string ToNtDevicePath(string win32Path)
    {
        if (string.IsNullOrWhiteSpace(win32Path) || win32Path.Contains('\0'))
            throw new ArgumentException("Executable path cannot be empty or contain NUL.", nameof(win32Path));

        if (win32Path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            return win32Path;

        var fullPath = Path.GetFullPath(win32Path);
        if (OperatingSystem.IsWindows())
        {
            using var handle = CreateFileW(
                fullPath,
                0,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);
            if (!handle.IsInvalid)
            {
                var buffer = new char[1024];
                var len = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, VolumeNameNt);
                if (len > buffer.Length)
                {
                    buffer = new char[len];
                    len = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, VolumeNameNt);
                }
                if (len > 0 && len < buffer.Length)
                {
                    var ntPath = new string(buffer, 0, (int)len);
                    if (ntPath.StartsWith('\\'))
                        return ntPath;
                }
            }

            if (fullPath.Length >= 3 && char.IsAsciiLetter(fullPath[0]) && fullPath[1] == ':' && fullPath[2] == '\\')
            {
                var drive = fullPath[..2];
                var target = new char[1024];
                var copied = QueryDosDeviceW(drive, target, (uint)target.Length);
                if (copied == 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot resolve NT device path for drive '{drive}'.");
                var nul = Array.IndexOf(target, '\0');
                var devicePrefix = nul > 0 ? new string(target, 0, nul) : new string(target, 0, (int)copied);
                if (!devicePrefix.StartsWith('\\'))
                    throw new InvalidDataException($"Unexpected NT device prefix '{devicePrefix}'.");
                return devicePrefix + fullPath[2..];
            }
        }

        throw new ArgumentException($"Cannot resolve '{win32Path}' to an NT device path.", nameof(win32Path));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file,
        [Out] char[] filePath,
        uint filePathLength,
        uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(
        string? deviceName,
        [Out] char[] targetPath,
        uint max);
}

public static class DriverConfigCodec
{
    public const uint Magic = 0x54525041;
    public const ushort Version = 1;
    public const int RequestSize = 80;
    public const int VersionSize = 8;

    public static byte[] Encode(DriverConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.Generation == 0 || config.RuleId == Guid.Empty || config.TargetPid == 0 ||
            config.TargetCreationTime <= 0 || config.Mode is not (DriverRouteMode.Block or DriverRouteMode.Proxy))
            throw new ArgumentException("Invalid driver configuration.", nameof(config));
        if (config.Mode == DriverRouteMode.Proxy &&
            (config.ProxyId == Guid.Empty || config.RelayPid == 0 ||
             config.RelayCreationTime <= 0 || config.RelayPort == 0))
            throw new ArgumentException("Proxy mode requires a relay process, port, and proxy ID.", nameof(config));
        if (config.Mode == DriverRouteMode.Block &&
            (config.ProxyId != Guid.Empty || config.RelayPid != 0 ||
             config.RelayCreationTime != 0 || config.RelayPort != 0))
            throw new ArgumentException("Block mode must not contain relay fields.", nameof(config));

        var data = new byte[RequestSize];
        BinaryPrimitives.WriteUInt32LittleEndian(data, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), RequestSize);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8), config.Generation);
        config.RuleId.TryWriteBytes(data.AsSpan(16, 16));
        config.ProxyId.TryWriteBytes(data.AsSpan(32, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(48), config.TargetPid);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(52), config.RelayPid);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(56), config.TargetCreationTime);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(64), config.RelayCreationTime);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(72), config.RelayPort);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(74), (ushort)config.Mode);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(76), config.IncludeChildren ? 1u : 0u);
        return data;
    }

    public static bool IsSupportedVersion(ReadOnlySpan<byte> data) =>
        data.Length == VersionSize &&
        BinaryPrimitives.ReadUInt32LittleEndian(data) == Magic &&
        BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) == Version &&
        BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) == VersionSize;
}

public static class DriverSnapshotCodec
{
    public const ushort Version = 2;
    public const int HeaderSize = 24;
    public const int EntrySize = 64;
    public const int MaxRoutes = 4096;

    public static byte[] Encode(IReadOnlyList<DriverConfiguration> configurations)
    {
        ArgumentNullException.ThrowIfNull(configurations);
        if (configurations.Count is < 1 or > MaxRoutes)
            throw new ArgumentException($"Snapshot must contain 1 to {MaxRoutes} routes.", nameof(configurations));
        var generation = configurations[0].Generation;
        var targetPids = new HashSet<uint>();
        var data = new byte[HeaderSize + configurations.Count * EntrySize];
        BinaryPrimitives.WriteUInt32LittleEndian(data, DriverConfigCodec.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), HeaderSize);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8), generation);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(16), checked((ushort)configurations.Count));
        for (var i = 0; i < configurations.Count; i++)
        {
            var config = configurations[i];
            if (config.Generation != generation || !targetPids.Add(config.TargetPid))
                throw new ArgumentException("Routes need one generation and distinct target PIDs.", nameof(configurations));
            var legacy = DriverConfigCodec.Encode(config);
            legacy.AsSpan(16, EntrySize).CopyTo(data.AsSpan(HeaderSize + i * EntrySize, EntrySize));
        }
        foreach (var config in configurations)
        {
            if (targetPids.Contains(config.RelayPid))
                throw new ArgumentException("A relay process cannot also be a target.", nameof(configurations));
        }
        return data;
    }
}

public static class DriverRulesCodec
{
    public const ushort Version = 3;
    public const int HeaderSize = 24;
    public const int EntrySize = 64;
    public const int MaxRules = 4096;
    public const int MaxPathChars = 1024;

    public static byte[] Encode(ulong generation, IReadOnlyList<DriverKernelRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (generation == 0)
            throw new ArgumentException("Generation must be greater than zero.", nameof(generation));
        if (rules.Count > MaxRules)
            throw new ArgumentException($"Ruleset cannot exceed {MaxRules} rules.", nameof(rules));

        var totalBytes = HeaderSize;
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            ArgumentNullException.ThrowIfNull(rule);
            if (rule.RuleId == Guid.Empty || rule.Mode is not (DriverRouteMode.Block or DriverRouteMode.Proxy))
                throw new ArgumentException("Invalid kernel rule.", nameof(rules));
            if (i > 0 && rule.Priority <= rules[i - 1].Priority)
                throw new ArgumentException("Rule priorities must be strictly ascending.", nameof(rules));
            if (rule.Mode == DriverRouteMode.Proxy &&
                (rule.ProxyId == Guid.Empty || rule.RelayPid == 0 ||
                 rule.RelayCreationTime <= 0 || rule.RelayPort == 0))
                throw new ArgumentException("Proxy rule requires a relay process, port, and proxy ID.", nameof(rules));
            if (rule.Mode == DriverRouteMode.Block &&
                (rule.ProxyId != Guid.Empty || rule.RelayPid != 0 ||
                 rule.RelayCreationTime != 0 || rule.RelayPort != 0))
                throw new ArgumentException("Block rule must not contain relay fields.", nameof(rules));
            if (string.IsNullOrEmpty(rule.NtPath) || rule.NtPath.Length > MaxPathChars ||
                !rule.NtPath.StartsWith('\\') || rule.NtPath.Contains('\0'))
                throw new ArgumentException("Invalid NT device path in rule.", nameof(rules));

            totalBytes += EntrySize + rule.NtPath.Length * sizeof(char);
        }

        var data = new byte[totalBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(data, DriverConfigCodec.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), HeaderSize);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8), generation);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(16), checked((ushort)rules.Count));

        var offset = HeaderSize;
        foreach (var rule in rules)
        {
            var span = data.AsSpan(offset);
            rule.RuleId.TryWriteBytes(span[..16]);
            rule.ProxyId.TryWriteBytes(span.Slice(16, 16));
            BinaryPrimitives.WriteUInt32LittleEndian(span[32..], rule.Priority);
            BinaryPrimitives.WriteUInt32LittleEndian(span[36..], rule.RelayPid);
            BinaryPrimitives.WriteInt64LittleEndian(span[40..], rule.RelayCreationTime);
            BinaryPrimitives.WriteUInt16LittleEndian(span[48..], rule.RelayPort);
            BinaryPrimitives.WriteUInt16LittleEndian(span[50..], (ushort)rule.Mode);
            BinaryPrimitives.WriteUInt32LittleEndian(span[52..], rule.IncludeChildren ? 1u : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(span[56..], checked((uint)rule.NtPath.Length));
            var pathByteCount = Encoding.Unicode.GetBytes(rule.NtPath, span[EntrySize..]);
            offset += EntrySize + pathByteCount;
        }

        return data;
    }
}

public static class DriverRelayCodec
{
    public const ushort Version = 1;
    public const int RegisterSize = 40;
    public const int HeartbeatSize = 24;
    public const uint MinWatchdogMs = 1000;
    public const uint MaxWatchdogMs = 60000;

    public static byte[] EncodeRegister(
        uint relayPid,
        long relayCreationTime,
        ushort relayPort,
        uint timeoutMs,
        ulong generation)
    {
        if (relayPid == 0 || relayPort == 0 || relayCreationTime <= 0 || generation == 0)
            throw new ArgumentException("Relay registration requires valid PID, creation time, port, and generation.");
        if (timeoutMs is < MinWatchdogMs or > MaxWatchdogMs)
            throw new ArgumentOutOfRangeException(nameof(timeoutMs),
                $"Watchdog timeout must be between {MinWatchdogMs} and {MaxWatchdogMs} ms.");

        var data = new byte[RegisterSize];
        BinaryPrimitives.WriteUInt32LittleEndian(data, DriverConfigCodec.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), RegisterSize);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), relayPid);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), relayPort);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(16), relayCreationTime);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24), timeoutMs);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(32), generation);
        return data;
    }

    public static byte[] EncodeHeartbeat(uint relayPid, long relayCreationTime)
    {
        if (relayPid == 0 || relayCreationTime <= 0)
            throw new ArgumentException("Heartbeat requires valid relay PID and creation time.");

        var data = new byte[HeartbeatSize];
        BinaryPrimitives.WriteUInt32LittleEndian(data, DriverConfigCodec.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), HeartbeatSize);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), relayPid);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(16), relayCreationTime);
        return data;
    }
}

public static class DriverStatusCodec
{
    public const ushort Version = 2;
    public const int ReplySize = 80;

    public static DriverStatus Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length != ReplySize ||
            BinaryPrimitives.ReadUInt32LittleEndian(data) != DriverConfigCodec.Magic ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) != Version ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) != ReplySize)
            throw new InvalidDataException("Invalid AppRoute driver status reply.");

        return new DriverStatus(
            Generation: BinaryPrimitives.ReadUInt64LittleEndian(data[8..]),
            LiveRoutes: BinaryPrimitives.ReadUInt32LittleEndian(data[16..]),
            Rules: BinaryPrimitives.ReadUInt32LittleEndian(data[20..]),
            TrackedFlows: BinaryPrimitives.ReadUInt64LittleEndian(data[24..]),
            AbortedFlows: BinaryPrimitives.ReadUInt64LittleEndian(data[32..]),
            UntrackedFlows: BinaryPrimitives.ReadUInt64LittleEndian(data[40..]),
            KernelMatches: BinaryPrimitives.ReadUInt64LittleEndian(data[48..]),
            WatchdogTimeouts: BinaryPrimitives.ReadUInt64LittleEndian(data[56..]),
            RelayRevocations: BinaryPrimitives.ReadUInt64LittleEndian(data[64..]),
            RelayHealthy: BinaryPrimitives.ReadUInt32LittleEndian(data[72..]) != 0);
    }
}

public sealed class DriverClient : IDisposable
{
    // CTL_CODE(FILE_DEVICE_NETWORK, 0x800..0x807, METHOD_BUFFERED, FILE_READ/WRITE_ACCESS).
    private const uint VersionIoctl = 0x00126000;
    private const uint ConfigIoctl = 0x0012A004;
    private const uint SnapshotIoctl = 0x0012A008;
    private const uint SetRulesIoctl = 0x0012A00C;
    private const uint ClearIoctl = 0x0012A010;
    private const uint StatusIoctl = 0x00126014;
    private const uint RegisterRelayIoctl = 0x0012A018;
    private const uint HeartbeatIoctl = 0x0012A01C;
    private readonly SafeFileHandle handle;

    public DriverClient()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        handle = File.OpenHandle(@"\\.\AppRoute", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
    }

    public void VerifyVersion()
    {
        var reply = new byte[DriverConfigCodec.VersionSize];
        if (!DeviceIoControl(handle, VersionIoctl, null, 0, reply, reply.Length, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot query AppRoute driver version.");
        if (returned != reply.Length || !DriverConfigCodec.IsSupportedVersion(reply))
            throw new InvalidDataException("AppRoute driver ABI version is incompatible.");
    }

    public void Apply(DriverConfiguration configuration)
    {
        VerifyVersion();
        var request = DriverConfigCodec.Encode(configuration);
        if (!DeviceIoControl(handle, ConfigIoctl, request, request.Length, null, 0, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot apply AppRoute driver configuration.");
        if (returned != 0) throw new InvalidDataException("Driver returned unexpected configuration data.");
    }

    public void ApplySnapshot(IReadOnlyList<DriverConfiguration> configurations)
    {
        VerifyVersion();
        var request = DriverSnapshotCodec.Encode(configurations);
        if (!DeviceIoControl(handle, SnapshotIoctl, request, request.Length, null, 0, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot apply AppRoute driver snapshot.");
        if (returned != 0) throw new InvalidDataException("Driver returned unexpected snapshot data.");
    }

    public void ApplyRules(ulong generation, IReadOnlyList<DriverKernelRule> rules)
    {
        VerifyVersion();
        var request = DriverRulesCodec.Encode(generation, rules);
        if (!DeviceIoControl(handle, SetRulesIoctl, request, request.Length, null, 0, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot apply AppRoute kernel rules.");
        if (returned != 0) throw new InvalidDataException("Driver returned unexpected rules reply data.");
    }

    public void Clear()
    {
        VerifyVersion();
        if (!DeviceIoControl(handle, ClearIoctl, null, 0, null, 0, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot clear AppRoute driver state.");
        if (returned != 0) throw new InvalidDataException("Driver returned unexpected clear reply data.");
    }

    public void RegisterRelay(uint relayPid, long relayCreationTime, ushort relayPort, uint timeoutMs, ulong generation)
    {
        VerifyVersion();
        var request = DriverRelayCodec.EncodeRegister(relayPid, relayCreationTime, relayPort, timeoutMs, generation);
        if (!DeviceIoControl(handle, RegisterRelayIoctl, request, request.Length, null, 0, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot register AppRoute relay session.");
        if (returned != 0) throw new InvalidDataException("Driver returned unexpected relay registration data.");
    }

    public void SendHeartbeat(uint relayPid, long relayCreationTime)
    {
        var request = DriverRelayCodec.EncodeHeartbeat(relayPid, relayCreationTime);
        if (!DeviceIoControl(handle, HeartbeatIoctl, request, request.Length, null, 0, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot deliver AppRoute relay heartbeat.");
        if (returned != 0) throw new InvalidDataException("Driver returned unexpected heartbeat reply data.");
    }

    public DriverStatus QueryStatus()
    {
        VerifyVersion();
        var reply = new byte[DriverStatusCodec.ReplySize];
        if (!DeviceIoControl(handle, StatusIoctl, null, 0, reply, reply.Length, out var returned, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot query AppRoute driver status.");
        if (returned != reply.Length)
            throw new InvalidDataException("Driver returned unexpected status length.");
        return DriverStatusCodec.Decode(reply);
    }

    public void Dispose() => handle.Dispose();

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode,
        byte[]? input, int inputLength, byte[]? output, int outputLength,
        out int bytesReturned, IntPtr overlapped);
}
