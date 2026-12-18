using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

internal static class ProtectedLauncher
{
    private const uint CreateSuspended = 0x00000004;
    private const uint WaitObject0 = 0;
    private const uint WaitInfinite = 0xFFFFFFFF;
    private static string ResolveLabStatePath()
    {
        var env = Environment.GetEnvironmentVariable("APPROUTE_LAB_STATE_PATH");
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());
        var sibling = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Service", "lab-state.json"));
        return File.Exists(sibling) ? sibling : @"C:\AppRoute\Service\lab-state.json";
    }

    public static async Task<int> RunAsync(string executable, IReadOnlyList<string> arguments)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!Path.IsPathFullyQualified(executable))
            throw new ArgumentException("An absolute EXE path is required.", nameof(executable));
        var fullPath = Path.GetFullPath(executable);
        if (!fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
            throw new FileNotFoundException("Executable is missing or is not an EXE.", fullPath);
        var commandLine = new StringBuilder(Quote(fullPath));
        foreach (var argument in arguments) commandLine.Append(' ').Append(Quote(argument));
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcess(fullPath, commandLine, IntPtr.Zero, IntPtr.Zero, false,
            CreateSuspended, IntPtr.Zero, Path.GetDirectoryName(fullPath), ref startup, out var process))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot start suspended process.");
        var resumed = false;
        try
        {
            if (!GetProcessTimes(process.Process, out var creation, out _, out _, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read process creation time.");
            var creationTime = unchecked((long)(((ulong)creation.High << 32) | creation.Low));
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (IsRegistered(process.ProcessId, creationTime)) break;
                if (WaitForSingleObject(process.Process, 0) == WaitObject0)
                    throw new InvalidDataException("Suspended process exited before registration.");
                await Task.Delay(100);
            }
            if (!IsRegistered(process.ProcessId, creationTime))
                throw new InvalidDataException("Service did not register the process within 15 seconds.");
            if (ResumeThread(process.Thread) == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot resume protected process.");
            resumed = true;
            Console.WriteLine($"RUN_LAB_REGISTERED pid={process.ProcessId}");
            if (WaitForSingleObject(process.Process, WaitInfinite) != WaitObject0 ||
                !GetExitCodeProcess(process.Process, out var exitCode))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot read child exit code.");
            return unchecked((int)exitCode);
        }
        finally
        {
            if (!resumed)
            {
                TerminateProcess(process.Process, 1);
                WaitForSingleObject(process.Process, 5000);
            }
            CloseHandle(process.Thread);
            CloseHandle(process.Process);
        }
    }

    private static bool IsRegistered(uint pid, long creationTime)
    {
        try
        {
            using var state = JsonDocument.Parse(File.ReadAllText(ResolveLabStatePath()));
            var root = state.RootElement;
            if (root.GetProperty("Generation").GetUInt64() == 0) return false;
            foreach (var route in root.GetProperty("Routes").EnumerateArray())
            {
                if (route.GetProperty("TargetPid").GetUInt32() == pid &&
                    route.GetProperty("TargetCreationTime").GetInt64() == creationTime &&
                    route.GetProperty("Mode").GetInt32() is 1 or 2)
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException) { }
        return false;
    }

    private static string Quote(string value)
    {
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { slashes++; continue; }
            if (character == '"')
            {
                result.Append('\\', slashes * 2 + 1).Append('"');
                slashes = 0;
                continue;
            }
            result.Append('\\', slashes).Append(character);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Count;
        public IntPtr Reserved2;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string applicationName, StringBuilder commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags, IntPtr environment, string? currentDirectory,
        ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out FileTime creation,
        out FileTime exit, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
