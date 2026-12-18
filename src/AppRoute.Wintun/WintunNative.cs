using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AppRoute.Wintun;

public sealed unsafe class WintunLibrary : IDisposable
{
    public const uint DefaultRingCapacity = 0x400000; // 4 MiB
    public const uint MaxIpPacketSize = 0xFFFF;

    private readonly IntPtr moduleHandle;
    private readonly delegate* unmanaged[Stdcall]<char*, char*, Guid*, IntPtr> createAdapter;
    private readonly delegate* unmanaged[Stdcall]<char*, IntPtr> openAdapter;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, void> closeAdapter;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, ulong*, void> getAdapterLuid;
    private readonly delegate* unmanaged[Stdcall]<uint> getRunningDriverVersion;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr> startSession;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, void> endSession;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, IntPtr> getReadWaitEvent;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, uint*, byte*> receivePacket;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, byte*, void> releaseReceivePacket;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, uint, byte*> allocateSendPacket;
    private readonly delegate* unmanaged[Stdcall]<IntPtr, byte*, void> sendPacket;
    private bool disposed;

    public string DllPath { get; }

    public WintunLibrary(string? dllPath = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Wintun is supported only on Windows.");

        DllPath = ResolveDllPath(dllPath);
        if (!File.Exists(DllPath))
            throw new FileNotFoundException($"Wintun binary not found at '{DllPath}'.", DllPath);

        moduleHandle = NativeLibrary.Load(DllPath);
        try
        {
            createAdapter = (delegate* unmanaged[Stdcall]<char*, char*, Guid*, IntPtr>)GetExport("WintunCreateAdapter");
            openAdapter = (delegate* unmanaged[Stdcall]<char*, IntPtr>)GetExport("WintunOpenAdapter");
            closeAdapter = (delegate* unmanaged[Stdcall]<IntPtr, void>)GetExport("WintunCloseAdapter");
            getAdapterLuid = (delegate* unmanaged[Stdcall]<IntPtr, ulong*, void>)GetExport("WintunGetAdapterLUID");
            getRunningDriverVersion = (delegate* unmanaged[Stdcall]<uint>)GetExport("WintunGetRunningDriverVersion");
            startSession = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr>)GetExport("WintunStartSession");
            endSession = (delegate* unmanaged[Stdcall]<IntPtr, void>)GetExport("WintunEndSession");
            getReadWaitEvent = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)GetExport("WintunGetReadWaitEvent");
            receivePacket = (delegate* unmanaged[Stdcall]<IntPtr, uint*, byte*>)GetExport("WintunReceivePacket");
            releaseReceivePacket = (delegate* unmanaged[Stdcall]<IntPtr, byte*, void>)GetExport("WintunReleaseReceivePacket");
            allocateSendPacket = (delegate* unmanaged[Stdcall]<IntPtr, uint, byte*>)GetExport("WintunAllocateSendPacket");
            sendPacket = (delegate* unmanaged[Stdcall]<IntPtr, byte*, void>)GetExport("WintunSendPacket");
        }
        catch
        {
            NativeLibrary.Free(moduleHandle);
            throw;
        }
    }

    public static string ResolveDllPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        var envPath = Environment.GetEnvironmentVariable("APPROUTE_WINTUN_DLL");
        if (!string.IsNullOrWhiteSpace(envPath))
            return Path.GetFullPath(envPath);

        return Path.Combine(AppContext.BaseDirectory, "wintun.dll");
    }

    public uint GetRunningDriverVersion()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return getRunningDriverVersion();
    }

    public WintunAdapter CreateOrOpenAdapter(string name, string tunnelType, Guid requestedGuid)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        fixed (char* pName = name)
        fixed (char* pType = tunnelType)
        {
            var existing = openAdapter(pName);
            if (existing != IntPtr.Zero)
                closeAdapter(existing);

            var guid = requestedGuid;
            Marshal.SetLastSystemError(0);
            var handle = createAdapter(pName, pType, &guid);
            if (handle == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastSystemError(), $"WintunCreateAdapter('{name}') failed.");

            ulong luid = 0;
            getAdapterLuid(handle, &luid);
            return new WintunAdapter(this, handle, luid, name);
        }
    }

    internal void CloseAdapter(IntPtr handle)
    {
        if (!disposed && handle != IntPtr.Zero)
            closeAdapter(handle);
    }

    internal IntPtr StartSessionRaw(IntPtr adapterHandle, uint capacity)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Marshal.SetLastSystemError(0);
        var session = startSession(adapterHandle, capacity);
        if (session == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastSystemError(), "WintunStartSession failed.");
        return session;
    }

    internal void EndSessionRaw(IntPtr sessionHandle)
    {
        if (!disposed && sessionHandle != IntPtr.Zero)
            endSession(sessionHandle);
    }

    internal IntPtr GetReadWaitEventRaw(IntPtr sessionHandle) => getReadWaitEvent(sessionHandle);

    internal byte* ReceivePacketRaw(IntPtr sessionHandle, out uint packetSize, out int win32Error)
    {
        uint size = 0;
        // Calls through unmanaged function pointers do not save the last error for
        // Marshal.GetLastWin32Error(), so the OS value is read right after the call.
        Marshal.SetLastSystemError(0);
        var ptr = receivePacket(sessionHandle, &size);
        win32Error = ptr is null ? Marshal.GetLastSystemError() : 0;
        packetSize = size;
        return ptr;
    }

    internal void ReleaseReceivePacketRaw(IntPtr sessionHandle, byte* packet) =>
        releaseReceivePacket(sessionHandle, packet);

    internal byte* AllocateSendPacketRaw(IntPtr sessionHandle, uint packetSize) =>
        allocateSendPacket(sessionHandle, packetSize);

    internal void SendPacketRaw(IntPtr sessionHandle, byte* packet) =>
        sendPacket(sessionHandle, packet);

    private IntPtr GetExport(string name) => NativeLibrary.GetExport(moduleHandle, name);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        NativeLibrary.Free(moduleHandle);
    }
}

public sealed unsafe class WintunAdapter : IDisposable
{
    private readonly WintunLibrary library;
    private IntPtr handle;

    internal WintunAdapter(WintunLibrary library, IntPtr handle, ulong luid, string name)
    {
        this.library = library;
        this.handle = handle;
        Luid = luid;
        Name = name;
    }

    public ulong Luid { get; }
    public string Name { get; }

    public WintunSession StartSession(uint ringCapacity = WintunLibrary.DefaultRingCapacity)
    {
        if (handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(WintunAdapter));
        var sessionHandle = library.StartSessionRaw(handle, ringCapacity);
        return new WintunSession(library, sessionHandle);
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref handle, IntPtr.Zero);
        if (h != IntPtr.Zero)
            library.CloseAdapter(h);
    }
}

public sealed unsafe class WintunSession : IDisposable
{
    private readonly WintunLibrary library;
    private readonly object sendLock = new();
    private IntPtr handle;

    internal WintunSession(WintunLibrary library, IntPtr handle)
    {
        this.library = library;
        this.handle = handle;
        ReadWaitEvent = library.GetReadWaitEventRaw(handle);
    }

    public IntPtr ReadWaitEvent { get; }

    public bool TryReceivePacket(out byte* packet, out uint packetSize, out int win32Error)
    {
        var h = Volatile.Read(ref handle);
        if (h == IntPtr.Zero)
        {
            packet = null;
            packetSize = 0;
            win32Error = 6; // ERROR_INVALID_HANDLE
            return false;
        }
        packet = library.ReceivePacketRaw(h, out packetSize, out win32Error);
        return packet is not null;
    }

    public void ReleaseReceivePacket(byte* packet)
    {
        var h = Volatile.Read(ref handle);
        if (h != IntPtr.Zero && packet is not null)
            library.ReleaseReceivePacketRaw(h, packet);
    }

    public bool TrySendPacket(ReadOnlySpan<byte> packetData)
    {
        if (packetData.IsEmpty || packetData.Length > WintunLibrary.MaxIpPacketSize)
            return false;

        lock (sendLock)
        {
            var h = Volatile.Read(ref handle);
            if (h == IntPtr.Zero) return false;
            var buffer = library.AllocateSendPacketRaw(h, (uint)packetData.Length);
            if (buffer is null) return false;
            packetData.CopyTo(new Span<byte>(buffer, packetData.Length));
            library.SendPacketRaw(h, buffer);
            return true;
        }
    }

    public void Dispose()
    {
        lock (sendLock)
        {
            var h = Interlocked.Exchange(ref handle, IntPtr.Zero);
            if (h != IntPtr.Zero)
                library.EndSessionRaw(h);
        }
    }
}
