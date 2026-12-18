using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using AppRoute.Contracts;

namespace AppRoute.Wintun;

public sealed record ResolvedProcessInfo(
    ProcessIdentity Identity,
    IReadOnlyList<ProcessIdentity> VerifiedAncestors,
    long CachedTicks);

public sealed class ProcessTreeResolver
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenUserClass = 1;
    private const int MaxAncestorDepth = 16;
    private static readonly long CacheTtlTicks = TimeSpan.FromSeconds(3).Ticks;

    private readonly ConcurrentDictionary<uint, ResolvedProcessInfo> cache = new();

    public ResolvedProcessInfo? Resolve(uint pid)
    {
        if (pid is 0 or 4) return null;

        var now = DateTime.UtcNow.Ticks;
        if (cache.TryGetValue(pid, out var cached) && (now - cached.CachedTicks) < CacheTtlTicks)
        {
            // Verify PID has not been reused since caching.
            if (TryGetCreationTime(pid, out var currentCreation) &&
                currentCreation == cached.Identity.CreationTimeTicks)
            {
                return cached;
            }
            cache.TryRemove(pid, out _);
        }

        if (!TryQueryProcessBasic(pid, out var identity, out var parentPid))
            return null;

        var ancestors = new List<ProcessIdentity>();
        var visited = new HashSet<uint> { pid };
        var childCreation = identity.CreationTimeTicks;
        var nextParent = parentPid;

        for (var depth = 0; depth < MaxAncestorDepth && nextParent is not (0 or 4); depth++)
        {
            if (!visited.Add(nextParent)) break;
            if (!TryQueryProcessBasic(nextParent, out var parentIdentity, out var grandParentPid))
                break;
            // Creation-time monotonicity prevents PID reuse spoofing.
            if (parentIdentity.CreationTimeTicks > childCreation)
                break;

            ancestors.Add(parentIdentity);
            childCreation = parentIdentity.CreationTimeTicks;
            nextParent = grandParentPid;
        }

        var resolved = new ResolvedProcessInfo(identity, ancestors, now);
        cache[pid] = resolved;
        if (cache.Count > 2048)
            PruneStale(now);
        return resolved;
    }

    public void ClearCache() => cache.Clear();

    private void PruneStale(long now)
    {
        foreach (var kv in cache)
        {
            if ((now - kv.Value.CachedTicks) >= CacheTtlTicks)
                cache.TryRemove(kv.Key, out _);
        }
    }

    private static bool TryGetCreationTime(uint pid, out long creationTicks)
    {
        creationTicks = 0;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return false;
        try
        {
            return GetProcessTimes(handle, out creationTicks, out _, out _, out _) && creationTicks > 0;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool TryQueryProcessBasic(uint pid, out ProcessIdentity identity, out uint parentPid)
    {
        identity = null!;
        parentPid = 0;

        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return false;
        try
        {
            if (!GetProcessTimes(handle, out var creationTicks, out _, out _, out _) || creationTicks <= 0)
                return false;

            var pathBuf = new StringBuilder(1024);
            var size = pathBuf.Capacity;
            if (!QueryFullProcessImageNameW(handle, 0, pathBuf, ref size) || size <= 0)
                return false;

            if (NtQueryInformationProcess(
                    handle,
                    0, // ProcessBasicInformation
                    out var pbi,
                    Marshal.SizeOf<ProcessBasicInformation>(),
                    out _) == 0)
            {
                parentPid = unchecked((uint)pbi.InheritedFromUniqueProcessId.ToInt64());
            }

            var sid = TryGetUserSid(handle);
            var rawPath = pathBuf.ToString();
            string normalizedPath;
            try { normalizedPath = Path.GetFullPath(rawPath); }
            catch { normalizedPath = rawPath; }
            identity = new ProcessIdentity(pid, creationTicks, normalizedPath, sid);
            return true;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static string? TryGetUserSid(IntPtr processHandle)
    {
        if (!OpenProcessToken(processHandle, TokenQuery, out var tokenHandle))
            return null;
        try
        {
            _ = GetTokenInformation(tokenHandle, TokenUserClass, IntPtr.Zero, 0, out var needed);
            if (needed <= 0) return null;
            var buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (!GetTokenInformation(tokenHandle, TokenUserClass, buffer, needed, out _))
                    return null;
                var sidPtr = Marshal.ReadIntPtr(buffer);
                if (sidPtr == IntPtr.Zero) return null;
                return new SecurityIdentifier(sidPtr).Value;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(tokenHandle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        IntPtr processHandle,
        out long creationTime,
        out long exitTime,
        out long kernelTime,
        out long userTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr process,
        uint flags,
        StringBuilder imageName,
        ref int size);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        out ProcessBasicInformation processInformation,
        int processInformationLength,
        out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        int tokenInformationLength,
        out int returnLength);
}
