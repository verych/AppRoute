param([string]$TestRoot = 'C:\AppRoute\Work')

$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'APPROUTE-LAB') {
    throw 'This script is restricted to the AppRoute-Lab guest.'
}
$driverStatus = & sc.exe query AppRouteLab
$serviceStatus = & sc.exe query AppRouteLabService
if ($LASTEXITCODE -ne 0 -or -not ($driverStatus | Select-String -Quiet 'RUNNING') -or
    ($serviceStatus | Select-String -Quiet 'RUNNING')) {
    throw 'Driver must be running and laboratory service must be stopped.'
}
$guestAddress = Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.InterfaceAlias -eq 'Ethernet' -and $_.IPAddress -ne '127.0.0.1' } |
    Select-Object -First 1 -ExpandProperty IPAddress
if (-not $guestAddress) { throw 'Guest IPv4 address is missing.' }

Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class ProcessControl
{
    private const uint ProcessSuspendResume = 0x0800;
    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges { public uint PrivilegeCount; public Luid Luid; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string lpSystemName, string lpName, out Luid lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAll,
        ref TokenPrivileges newState, uint bufferLength, IntPtr prevState, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr processHandle);

    private static void EnableDebugPrivilege()
    {
        IntPtr token;
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            Luid luid;
            if (!LookupPrivilegeValue(null, "SeDebugPrivilege", out luid))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var tp = new TokenPrivileges { PrivilegeCount = 1, Luid = luid, Attributes = SePrivilegeEnabled };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { CloseHandle(token); }
    }

    public static void Suspend(uint pid)
    {
        EnableDebugPrivilege();
        var handle = OpenProcess(ProcessSuspendResume, false, pid);
        if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            int nt = NtSuspendProcess(handle);
            if (nt != 0) throw new InvalidOperationException("NtSuspendProcess failed: 0x" + nt.ToString("X8"));
        }
        finally { CloseHandle(handle); }
    }

    public static void Resume(uint pid)
    {
        EnableDebugPrivilege();
        var handle = OpenProcess(ProcessSuspendResume, false, pid);
        if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            int nt = NtResumeProcess(handle);
            if (nt != 0) throw new InvalidOperationException("NtResumeProcess failed: 0x" + nt.ToString("X8"));
        }
        finally { CloseHandle(handle); }
    }
}
'@

$cli = Join-Path $TestRoot 'src\AppRoute.Cli\bin\Debug\net10.0-windows\AppRoute.Cli.exe'
$probe = Join-Path $TestRoot 'tests\AppRoute.LabProbe\bin\Debug\net10.0-windows\AppRoute.LabProbe.exe'
if (-not (Test-Path $cli) -or -not (Test-Path $probe)) { throw 'Guest test binaries are missing.' }

$runDir = Join-Path $TestRoot ('watchdog-failclosed-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'client1') -Recurse
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'client2') -Recurse
$client1Path = Join-Path $runDir 'client1\AppRoute.LabProbe.exe'
$client2Path = Join-Path $runDir 'client2\AppRoute.LabProbe.exe'

$mock1 = $null
$client1 = $null
$mockDirect = $null
$blockedTarget = $null
$mock2 = $null
$supervisedRelay = $null
$client2 = $null
$serviceStarted = $false
$suspendedServicePid = 0

try {
    & $cli driver-clear | Out-Null
    & $cli recover-wfp | Out-Null
    $status0 = & $cli driver-status
    if ($status0 -notmatch 'WatchdogTimeouts=(\d+)\s+RelayRevocations=(\d+)') {
        throw "Unexpected initial status: $status0"
    }
    $timeouts0 = [uint64]$Matches[1]
    $revocations0 = [uint64]$Matches[2]

    # Subtest 1: Service hang (suspended) triggers kernel watchdog timeout.
    $policy1 = [ordered]@{
        Generation = [DateTime]::UtcNow.Ticks
        Rules = @([ordered]@{
            Id = [guid]::NewGuid()
            Priority = 1
            ExecutablePath = $client1Path
            IncludeChildren = $false
            Action = 'Proxy'
            ProxyId = ($proxy1Id = [guid]::NewGuid())
        })
        Proxies = @([ordered]@{
            Id = $proxy1Id
            Name = 'Lab watchdog SOCKS5'
            Protocol = 'Socks5'
            Host = '127.0.0.1'
            Port = 21095
            HasCredentials = $false
        })
    }
    $policy1 | ConvertTo-Json -Depth 6 | Set-Content -Path 'C:\AppRoute\Service\policy.json' -Encoding utf8

    $mock1 = Start-Process -FilePath $probe -ArgumentList @('mock-socks-hold', '21095') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'mock1.out') `
        -RedirectStandardError (Join-Path $runDir 'mock1.err')
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path (Join-Path $runDir 'mock1.out')) -and
            (Select-String -Path (Join-Path $runDir 'mock1.out') -Pattern 'MOCK_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not (Select-String -Path (Join-Path $runDir 'mock1.out') -Pattern 'MOCK_READY' -Quiet)) {
        throw 'Mock SOCKS hold 1 did not start.'
    }

    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'AppRouteLabService failed to start.' }
    $serviceStarted = $true

    $deadline = (Get-Date).AddSeconds(15)
    $relayReady = $false
    while ((Get-Date) -lt $deadline) {
        $st = & $cli driver-status
        if ($st -match 'Rules=1\b' -and $st -match 'RelayHealthy=1\b') {
            $relayReady = $true
            break
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not $relayReady) { throw 'Service did not register healthy relay and kernel rules.' }

    $ready1 = Join-Path $runDir 'ready1.txt'
    $client1 = Start-Process -FilePath $client1Path `
        -ArgumentList @('hold-client', 'socks', '198.51.100.10', '443', $ready1) -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'client1.out') `
        -RedirectStandardError (Join-Path $runDir 'client1.err')
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path $ready1) -and ((Get-Content $ready1 -Raw -ErrorAction SilentlyContinue) -match 'CONNECTED')) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not (Test-Path $ready1) -or ((Get-Content $ready1 -Raw) -notmatch 'CONNECTED')) {
        throw 'Client 1 did not connect through supervised service.'
    }

    $mockDirect = Start-Process -FilePath $probe -ArgumentList @('mock-direct', '21096') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'direct1.out') `
        -RedirectStandardError (Join-Path $runDir 'direct1.err')
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path (Join-Path $runDir 'direct1.out')) -and
            (Select-String -Path (Join-Path $runDir 'direct1.out') -Pattern 'DIRECT_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not (Select-String -Path (Join-Path $runDir 'direct1.out') -Pattern 'DIRECT_READY' -Quiet)) {
        throw 'Direct listener did not start.'
    }

    $servicePid = [uint32]((Get-CimInstance Win32_Service -Filter "Name='AppRouteLabService'").ProcessId)
    if ($servicePid -eq 0) { throw 'Service PID not found.' }
    [ProcessControl]::Suspend($servicePid)
    $suspendedServicePid = $servicePid

    if (-not $client1.WaitForExit(12000)) { throw 'Client 1 did not abort after service hang.' }
    $client1.WaitForExit()
    $client1Out = Get-Content (Join-Path $runDir 'client1.out') -Raw
    $client1Err = Get-Content (Join-Path $runDir 'client1.err') -Raw
    if (-not $client1Out.Contains('FLOW_ABORTED') -or $client1Err) {
        throw "Watchdog flow abort failed. Out=$client1Out Err=$client1Err"
    }

    $go1 = Join-Path $runDir 'go1.signal'
    New-Item -ItemType File -Path $go1 | Out-Null
    $blockedTarget = Start-Process -FilePath $client1Path `
        -ArgumentList @('target', $go1, $guestAddress, '21096') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'blocked.out') `
        -RedirectStandardError (Join-Path $runDir 'blocked.err')
    if (-not $blockedTarget.WaitForExit(15000)) { throw 'Blocked target timed out.' }
    $blockedTarget.WaitForExit()
    if (-not $mockDirect.WaitForExit(12000)) { throw 'Direct listener timed out.' }
    $mockDirect.WaitForExit()

    $blockedErr = Get-Content (Join-Path $runDir 'blocked.err') -Raw
    $directOut = Get-Content (Join-Path $runDir 'direct1.out') -Raw
    if (-not $blockedErr.Contains('socket_error=AccessDenied') -or
        -not $directOut.Contains('DIRECT_NONE') -or
        $directOut.Contains('DIRECT_ACCEPT')) {
        throw "Post-watchdog new connection was not blocked. Err=$blockedErr Direct=$directOut"
    }

    $status1 = & $cli driver-status
    if ($status1 -notmatch 'WatchdogTimeouts=(\d+)\s+RelayRevocations=(\d+)\s+RelayHealthy=(\d+)') {
        throw "Unexpected status after watchdog: $status1"
    }
    $timeouts1 = [uint64]$Matches[1]
    $revocations1 = [uint64]$Matches[2]
    $healthy1 = [int]$Matches[3]
    if ($timeouts1 -le $timeouts0 -or $healthy1 -ne 0) {
        throw "Watchdog counters invalid. Before=$timeouts0 After=$timeouts1 Healthy=$healthy1"
    }

    [ProcessControl]::Resume($suspendedServicePid)
    $suspendedServicePid = 0
    & sc.exe stop AppRouteLabService | Out-Null
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        if ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'STOPPED') { break }
        Start-Sleep -Milliseconds 100
    }
    $serviceStarted = $false

    # Subtest 2: Handle close (IRP_MJ_CLEANUP) revokes relay while relay PID remains alive.
    & $cli driver-clear | Out-Null
    $closeSignal = Join-Path $runDir 'close-handle.signal'
    $policyFile2 = Join-Path $runDir 'policy2.json'
    $policy2 = [ordered]@{
        Generation = [DateTime]::UtcNow.Ticks
        Rules = @([ordered]@{
            Id = [guid]::NewGuid()
            Priority = 1
            ExecutablePath = $client2Path
            IncludeChildren = $false
            Action = 'Proxy'
            ProxyId = ($proxy2Id = [guid]::NewGuid())
        })
        Proxies = @([ordered]@{
            Id = $proxy2Id
            Name = 'Lab cleanup SOCKS5'
            Protocol = 'Socks5'
            Host = '127.0.0.1'
            Port = 21097
            HasCredentials = $false
        })
    }
    $policy2 | ConvertTo-Json -Depth 6 | Set-Content -Path $policyFile2 -Encoding utf8

    $mock2 = Start-Process -FilePath $probe -ArgumentList @('mock-socks-hold', '21097') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'mock2.out') `
        -RedirectStandardError (Join-Path $runDir 'mock2.err')
    $supervisedRelay = Start-Process -FilePath $cli `
        -ArgumentList @('relay-supervised', $policyFile2, '10000', $closeSignal) -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'relay2.out') `
        -RedirectStandardError (Join-Path $runDir 'relay2.err')
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        $m2 = (Test-Path (Join-Path $runDir 'mock2.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'mock2.out') -Pattern 'MOCK_READY' -Quiet)
        $r2 = (Test-Path (Join-Path $runDir 'relay2.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'relay2.out') -Pattern 'SUPERVISED_RELAY_READY' -Quiet)
        if ($m2 -and $r2) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not ($m2 -and $r2)) { throw 'Supervised relay or mock 2 did not start.' }

    $ready2 = Join-Path $runDir 'ready2.txt'
    $client2 = Start-Process -FilePath $client2Path `
        -ArgumentList @('hold-client', 'socks', '198.51.100.10', '443', $ready2) -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'client2.out') `
        -RedirectStandardError (Join-Path $runDir 'client2.err')
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path $ready2) -and ((Get-Content $ready2 -Raw -ErrorAction SilentlyContinue) -match 'CONNECTED')) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not (Test-Path $ready2) -or ((Get-Content $ready2 -Raw) -notmatch 'CONNECTED')) {
        throw 'Client 2 did not connect through supervised relay.'
    }

    New-Item -ItemType File -Path $closeSignal | Out-Null
    $deadline = (Get-Date).AddSeconds(5)
    while ((Get-Date) -lt $deadline) {
        if (Select-String -Path (Join-Path $runDir 'relay2.out') -Pattern 'SUPERVISED_RELAY_HANDLE_CLOSED' -Quiet) { break }
        Start-Sleep -Milliseconds 50
    }
    if (-not (Select-String -Path (Join-Path $runDir 'relay2.out') -Pattern 'SUPERVISED_RELAY_HANDLE_CLOSED' -Quiet)) {
        throw 'Supervised relay did not report handle closure.'
    }
    if ($supervisedRelay.HasExited) {
        throw 'Supervised relay exited prematurely before flow abort check.'
    }

    if (-not $client2.WaitForExit(10000)) { throw 'Client 2 did not abort after handle close.' }
    $client2.WaitForExit()
    $client2Out = Get-Content (Join-Path $runDir 'client2.out') -Raw
    $client2Err = Get-Content (Join-Path $runDir 'client2.err') -Raw
    if (-not $client2Out.Contains('FLOW_ABORTED') -or $client2Err) {
        throw "Handle-close flow abort failed. Out=$client2Out Err=$client2Err"
    }

    $status2 = & $cli driver-status
    if ($status2 -notmatch 'WatchdogTimeouts=(\d+)\s+RelayRevocations=(\d+)\s+RelayHealthy=(\d+)') {
        throw "Unexpected status after handle close: $status2"
    }
    $revocations2 = [uint64]$Matches[2]
    $healthy2 = [int]$Matches[3]
    if ($revocations2 -le $revocations1 -or $healthy2 -ne 0) {
        throw "Revocation counters invalid. Before=$revocations1 After=$revocations2 Healthy=$healthy2"
    }

    Write-Host "WATCHDOG_FAILCLOSED_PASS timeouts=$($timeouts1 - $timeouts0) revocations=$($revocations2 - $revocations1) logs=$runDir"
}
finally {
    if ($suspendedServicePid -ne 0) {
        try { [ProcessControl]::Resume($suspendedServicePid) } catch { }
    }
    foreach ($p in @($client1, $blockedTarget, $mockDirect, $mock1, $client2, $supervisedRelay, $mock2)) {
        if ($null -ne $p -and -not $p.HasExited) {
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        }
    }
    if ($serviceStarted) { & sc.exe stop AppRouteLabService *> $null }
    & $cli driver-clear *> $null
    & $cli recover-wfp *> $null
}
