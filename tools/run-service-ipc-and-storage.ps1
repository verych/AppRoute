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

$cli = Join-Path $TestRoot 'src\AppRoute.Cli\bin\Debug\net10.0-windows\AppRoute.Cli.exe'
$probe = Join-Path $TestRoot 'tests\AppRoute.LabProbe\bin\Debug\net10.0-windows\AppRoute.LabProbe.exe'
if (-not (Test-Path $cli) -or -not (Test-Path $probe)) { throw 'Guest test binaries are missing.' }

$runDir = Join-Path $TestRoot ('service-ipc-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'target') -Recurse
$targetPath = Join-Path $runDir 'target\AppRoute.LabProbe.exe'

$serviceDataDir = 'C:\AppRoute\Service\data'
$policyPath = 'C:\AppRoute\Service\policy.json'
$stdUserName = 'approutestd'

$mockA = $null
$mockB = $null
$mockC = $null
$targetProc = $null
$holdClient = $null
$serviceStarted = $false

function Wait-ServiceStopped {
    $dl = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $dl) {
        if ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'STOPPED') { return }
        Start-Sleep -Milliseconds 100
    }
    throw 'AppRouteLabService did not stop in time.'
}

function Wait-ServiceReady([uint64]$ExpectedGen) {
    $dl = (Get-Date).AddSeconds(20)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        while ((Get-Date) -lt $dl) {
            $out = & $cli service-status 2>$null
            if ($LASTEXITCODE -eq 0 -and ($out -join "`n") -match 'State=Ready\b' -and ($out -join "`n") -match "PolicyGeneration=$ExpectedGen\b") {
                return ($out -join "`n")
            }
            Start-Sleep -Milliseconds 150
        }
    }
    finally {
        $ErrorActionPreference = $prev
    }
    throw "Service did not reach Ready at PolicyGeneration=$ExpectedGen."
}

try {
    & $cli driver-clear | Out-Null
    & $cli recover-wfp | Out-Null
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force }

    # 1. Start with Policy A (no-auth SOCKS5).
    $gen1 = [DateTime]::UtcNow.Ticks
    $ruleA = [guid]::NewGuid()
    $proxyA = [guid]::NewGuid()
    $policyA = [ordered]@{
        Generation = $gen1
        Rules = @([ordered]@{
            Id = $ruleA; Priority = 1; ExecutablePath = $targetPath; IncludeChildren = $false;
            Action = 'Proxy'; ProxyId = $proxyA
        })
        Proxies = @([ordered]@{
            Id = $proxyA; Name = 'Lab IPC SOCKS5 A'; Protocol = 'Socks5';
            Host = '127.0.0.1'; Port = 21100; HasCredentials = $false
        })
    }
    $policyA | ConvertTo-Json -Depth 6 | Set-Content -Path $policyPath -Encoding utf8

    $mockA = Start-Process -FilePath $probe -ArgumentList @('mock-socks', '21100') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'mockA.out') `
        -RedirectStandardError (Join-Path $runDir 'mockA.err')
    $dl = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $dl) {
        if ((Test-Path (Join-Path $runDir 'mockA.out')) -and
            (Select-String -Path (Join-Path $runDir 'mockA.out') -Pattern 'MOCK_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }

    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Service did not start.' }
    $serviceStarted = $true

    $st1 = Wait-ServiceReady $gen1
    if ($st1 -notmatch 'CallerIsAdmin=True') { throw "Expected admin caller in status: $st1" }

    $sigA = Join-Path $runDir 'goA.signal'
    New-Item -ItemType File -Path $sigA | Out-Null
    $targetProc = Start-Process -FilePath $targetPath -ArgumentList @('target', $sigA, '198.51.100.10', '443') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'targetA.out') `
        -RedirectStandardError (Join-Path $runDir 'targetA.err')
    if (-not $targetProc.WaitForExit(20000)) { throw 'Target A timed out.' }
    $targetProc.WaitForExit()
    if (-not $mockA.WaitForExit(5000)) { throw 'Mock A timed out.' }
    $mockA.WaitForExit()
    if (-not (Get-Content (Join-Path $runDir 'targetA.out') -Raw).Contains('TARGET_PROXIED')) {
        throw 'Target A did not succeed via Policy A.'
    }

    # 2. Save DPAPI secret & hot-swap to Policy B (authenticated SOCKS5) via IPC without restart.
    $mockB = Start-Process -FilePath $probe -ArgumentList @('mock-socks-auth', '21101', 'testuser', 'testpass!9', '3') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'mockB.out') `
        -RedirectStandardError (Join-Path $runDir 'mockB.err')
    $dl = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $dl) {
        if ((Test-Path (Join-Path $runDir 'mockB.out')) -and
            (Select-String -Path (Join-Path $runDir 'mockB.out') -Pattern 'MOCK_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }

    $proxyB = [guid]::NewGuid()
    $ruleB = [guid]::NewGuid()
    $gen2 = $gen1 + 10000
    $policyBFile = Join-Path $runDir 'policyB.json'
    $policyB = [ordered]@{
        Generation = $gen2
        Rules = @([ordered]@{
            Id = $ruleB; Priority = 1; ExecutablePath = $targetPath; IncludeChildren = $false;
            Action = 'Proxy'; ProxyId = $proxyB
        })
        Proxies = @([ordered]@{
            Id = $proxyB; Name = 'Lab Auth SOCKS5 B'; Protocol = 'Socks5';
            Host = '127.0.0.1'; Port = 21101; HasCredentials = $true
        })
    }
    $policyB | ConvertTo-Json -Depth 6 | Set-Content -Path $policyBFile -Encoding utf8

    $env:APPROUTE_SECRET_PASSWORD = 'testpass!9'
    try {
        $secOut = & $cli service-set-secret $proxyB 'testuser'
        if ($LASTEXITCODE -ne 0 -or $secOut -notmatch 'SECRET_SAVED') { throw "service-set-secret failed: $secOut" }
    }
    finally {
        Remove-Item Env:APPROUTE_SECRET_PASSWORD -ErrorAction SilentlyContinue
    }

    $applyBOut = & $cli service-apply $policyBFile
    if ($LASTEXITCODE -ne 0 -or $applyBOut -notmatch "APPLIED generation=$gen2 state=Ready") {
        throw "service-apply Policy B failed: $applyBOut"
    }

    $testOut = & $cli service-test-proxy $proxyB '198.51.100.10' '443'
    if ($LASTEXITCODE -ne 0 -or $testOut -notmatch 'PROXY_TEST_OK') {
        throw "service-test-proxy failed: $testOut"
    }

    $sigB = Join-Path $runDir 'goB.signal'
    New-Item -ItemType File -Path $sigB | Out-Null
    $targetProc = Start-Process -FilePath $targetPath -ArgumentList @('target', $sigB, '198.51.100.11', '443') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'targetB.out') `
        -RedirectStandardError (Join-Path $runDir 'targetB.err')
    if (-not $targetProc.WaitForExit(20000)) { throw 'Target B timed out.' }
    $targetProc.WaitForExit()
    if (-not (Get-Content (Join-Path $runDir 'targetB.out') -Raw).Contains('TARGET_PROXIED')) {
        throw 'Target B did not succeed via authenticated Policy B.'
    }

    # 3. Stop service, DELETE policy.json, restart, and prove SQLite + DPAPI restoration works.
    & sc.exe stop AppRouteLabService | Out-Null
    Wait-ServiceStopped
    $serviceStarted = $false
    Remove-Item $policyPath -Force -ErrorAction SilentlyContinue

    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Service restart without policy.json failed.' }
    $serviceStarted = $true
    $null = Wait-ServiceReady $gen2

    $sigB2 = Join-Path $runDir 'goB2.signal'
    New-Item -ItemType File -Path $sigB2 | Out-Null
    $targetProc = Start-Process -FilePath $targetPath -ArgumentList @('target', $sigB2, '198.51.100.12', '443') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'targetB2.out') `
        -RedirectStandardError (Join-Path $runDir 'targetB2.err')
    if (-not $targetProc.WaitForExit(20000)) { throw 'Target B2 timed out.' }
    $targetProc.WaitForExit()
    if (-not $mockB.WaitForExit(10000)) { throw 'Mock B timed out.' }
    $mockB.WaitForExit()
    if (-not (Get-Content (Join-Path $runDir 'targetB2.out') -Raw).Contains('TARGET_PROXIED')) {
        throw 'Post-restart target did not restore DPAPI auth proxy from SQLite.'
    }

    # 4. Active connection listing + DisconnectConnection via IPC.
    $mockC = Start-Process -FilePath $probe -ArgumentList @('mock-socks-hold', '21102') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'mockC.out') `
        -RedirectStandardError (Join-Path $runDir 'mockC.err')
    $dl = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $dl) {
        if ((Test-Path (Join-Path $runDir 'mockC.out')) -and
            (Select-String -Path (Join-Path $runDir 'mockC.out') -Pattern 'MOCK_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }
    $proxyC = [guid]::NewGuid()
    $ruleC = [guid]::NewGuid()
    $gen3 = $gen2 + 10000
    $policyCFile = Join-Path $runDir 'policyC.json'
    $policyC = [ordered]@{
        Generation = $gen3
        Rules = @([ordered]@{
            Id = $ruleC; Priority = 1; ExecutablePath = $targetPath; IncludeChildren = $false;
            Action = 'Proxy'; ProxyId = $proxyC
        })
        Proxies = @([ordered]@{
            Id = $proxyC; Name = 'Lab Hold SOCKS5 C'; Protocol = 'Socks5';
            Host = '127.0.0.1'; Port = 21102; HasCredentials = $false
        })
    }
    $policyC | ConvertTo-Json -Depth 6 | Set-Content -Path $policyCFile -Encoding utf8
    $applyCOut = & $cli service-apply $policyCFile
    if ($LASTEXITCODE -ne 0 -or $applyCOut -notmatch "APPLIED generation=$gen3") {
        throw "service-apply Policy C failed: $applyCOut"
    }

    $readyC = Join-Path $runDir 'readyC.txt'
    $holdClient = Start-Process -FilePath $targetPath `
        -ArgumentList @('hold-client', 'socks', '198.51.100.10', '443', $readyC) -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'holdC.out') `
        -RedirectStandardError (Join-Path $runDir 'holdC.err')
    $dl = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $dl) {
        if ((Test-Path $readyC) -and ((Get-Content $readyC -Raw -ErrorAction SilentlyContinue) -match 'CONNECTED')) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not (Test-Path $readyC) -or ((Get-Content $readyC -Raw) -notmatch 'CONNECTED')) {
        throw 'Hold client C did not connect.'
    }

    $connsOut = (& $cli service-connections) -join "`n"
    if ($connsOut -notmatch 'CONN id=(\d+)') {
        throw "Expected active connection in service-connections, got: $connsOut"
    }
    $connId = $Matches[1]
    $discOut = & $cli service-disconnect $connId
    if ($LASTEXITCODE -ne 0 -or $discOut -notmatch "DISCONNECTED id=$connId") {
        throw "service-disconnect failed: $discOut"
    }
    if (-not $holdClient.WaitForExit(10000)) { throw 'Hold client C did not exit after disconnect.' }
    $holdClient.WaitForExit()
    if (-not (Get-Content (Join-Path $runDir 'holdC.out') -Raw).Contains('FLOW_ABORTED')) {
        throw 'Hold client C did not report FLOW_ABORTED.'
    }

    # 5. Non-admin RBAC and SQLite directory ACL check.
    $stdSecure = ConvertTo-SecureString 'AppRouteStd!2026' -AsPlainText -Force
    if (Get-LocalUser -Name $stdUserName -ErrorAction SilentlyContinue) {
        Remove-LocalUser -Name $stdUserName
    }
    $null = New-LocalUser -Name $stdUserName -Password $stdSecure -AccountNeverExpires
    Add-LocalGroupMember -Group 'Users' -Member $stdUserName

    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

public static class StdUserProbe
{
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUserW(string user, string domain, string password,
        int logonType, int logonProvider, out IntPtr token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public static string CallPipe(string user, string password, string requestJson)
    {
        IntPtr token;
        if (!LogonUserW(user, ".", password, 2 /* LOGON32_LOGON_INTERACTIVE */, 0, out token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            using (var id = new WindowsIdentity(token))
            using (id.Impersonate())
            using (var pipe = new NamedPipeClientStream(".", "AppRouteControl", PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification))
            {
                pipe.Connect(3000);
                var payload = Encoding.UTF8.GetBytes(requestJson);
                var lenBuf = BitConverter.GetBytes(payload.Length);
                pipe.Write(lenBuf, 0, 4);
                pipe.Write(payload, 0, payload.Length);
                pipe.Flush();

                var respLenBuf = new byte[4];
                int n = pipe.Read(respLenBuf, 0, 4);
                if (n < 4) throw new EndOfStreamException("Truncated IPC response.");
                int respLen = BitConverter.ToInt32(respLenBuf, 0);
                var respBuf = new byte[respLen];
                int off = 0;
                while (off < respLen)
                {
                    int r = pipe.Read(respBuf, off, respLen - off);
                    if (r <= 0) break;
                    off += r;
                }
                return Encoding.UTF8.GetString(respBuf, 0, off);
            }
        }
        finally { CloseHandle(token); }
    }

    public static bool CanReadFile(string user, string password, string path)
    {
        IntPtr token;
        if (!LogonUserW(user, ".", password, 2, 0, out token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            using (var id = new WindowsIdentity(token))
            using (id.Impersonate())
            {
                try
                {
                    using (File.OpenRead(path)) { return true; }
                }
                catch (UnauthorizedAccessException)
                {
                    return false;
                }
            }
        }
        finally { CloseHandle(token); }
    }
}
'@

    $stdStatusJson = [StdUserProbe]::CallPipe($stdUserName, 'AppRouteStd!2026', '{"ProtocolVersion":1,"Command":"GetStatus"}')
    if (-not $stdStatusJson.Contains('"callerIsAdmin":false') -and -not $stdStatusJson.Contains('"CallerIsAdmin":false')) {
        throw "Standard user status failed or had wrong role: $stdStatusJson"
    }

    $policyCJson = Get-Content $policyCFile -Raw
    $stdApplyJson = [StdUserProbe]::CallPipe($stdUserName, 'AppRouteStd!2026', "{`"ProtocolVersion`":1,`"Command`":`"ApplyPolicy`",`"Policy`":$policyCJson}")
    if (-not $stdApplyJson.Contains('AccessDenied')) {
        throw "Standard user ApplyPolicy was not denied: $stdApplyJson"
    }

    $stdSecretJson = [StdUserProbe]::CallPipe($stdUserName, 'AppRouteStd!2026', "{`"ProtocolVersion`":1,`"Command`":`"SetProxySecret`",`"ProxyId`":`"$proxyB`",`"UserName`":`"x`",`"Password`":`"y`"}")
    if (-not $stdSecretJson.Contains('AccessDenied')) {
        throw "Standard user SetProxySecret was not denied: $stdSecretJson"
    }

    if ([StdUserProbe]::CanReadFile($stdUserName, 'AppRouteStd!2026', "$serviceDataDir\approute.db")) {
        throw 'Standard user could read protected SQLite DB!'
    }

    # 6. Malformed IPC frame resilience.
    Add-Type -TypeDefinition @'
using System;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

public static class BadPipeProbe
{
    public static string SendRaw(byte[] frame)
    {
        using (var pipe = new NamedPipeClientStream(".", "AppRouteControl", PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification))
        {
            pipe.Connect(3000);
            pipe.Write(frame, 0, frame.Length);
            pipe.Flush();
            var lenBuf = new byte[4];
            int n = pipe.Read(lenBuf, 0, 4);
            if (n < 4) return "EOF";
            int len = BitConverter.ToInt32(lenBuf, 0);
            var payload = new byte[len];
            int off = 0;
            while (off < len)
            {
                int r = pipe.Read(payload, off, len - off);
                if (r <= 0) break;
                off += r;
            }
            return Encoding.UTF8.GetString(payload, 0, off);
        }
    }
}
'@
    $oversized = [BitConverter]::GetBytes([int]16777216)
    $badResp1 = [BadPipeProbe]::SendRaw($oversized)
    if (-not $badResp1.Contains('InvalidRequest')) {
        throw "Unexpected response to oversized IPC frame: $badResp1"
    }

    $garbageJson = [System.Text.Encoding]::UTF8.GetBytes('{not-json')
    $garbageFrame = New-Object byte[] (4 + $garbageJson.Length)
    [Array]::Copy([BitConverter]::GetBytes([int]$garbageJson.Length), 0, $garbageFrame, 0, 4)
    [Array]::Copy($garbageJson, 0, $garbageFrame, 4, $garbageJson.Length)
    $badResp2 = [BadPipeProbe]::SendRaw($garbageFrame)
    if (-not $badResp2.Contains('InvalidRequest')) {
        throw "Unexpected response to malformed JSON IPC frame: $badResp2"
    }

    $finalStatus = Wait-ServiceReady $gen3
    Write-Host "SERVICE_IPC_STORAGE_PASS status='$finalStatus' logs=$runDir"
}
finally {
    $ErrorActionPreference = 'Continue'
    foreach ($p in @($targetProc, $holdClient, $mockA, $mockB, $mockC)) {
        if ($null -ne $p -and -not $p.HasExited) {
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        }
    }
    if ($serviceStarted) {
        & sc.exe stop AppRouteLabService *> $null
        $dl = (Get-Date).AddSeconds(15)
        while ((Get-Date) -lt $dl) {
            if ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'STOPPED') { break }
            Start-Sleep -Milliseconds 100
        }
    }
    if (Get-LocalUser -Name $stdUserName -ErrorAction SilentlyContinue) {
        Remove-LocalUser -Name $stdUserName -ErrorAction SilentlyContinue
    }
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force -ErrorAction SilentlyContinue }
    & $cli driver-clear *> $null
    & $cli recover-wfp *> $null
}
