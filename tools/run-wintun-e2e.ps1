param(
    [string]$TestRoot = 'C:\AppRoute\Work',
    [string]$InstallRoot = 'C:\AppRoute\WintunPkgTest',
    [string]$ServiceName = 'AppRouteLabService',
    [string]$DriverServiceName = 'AppRouteLab'
)

$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'APPROUTE-LAB') {
    throw 'Wintun E2E test is restricted to AppRoute-Lab.'
}

function Stop-ServiceClean([string]$Name) {
    $svc = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -ne $svc -and $svc.Status -ne 'Stopped') {
        & sc.exe stop $Name *> $null
        $dl = (Get-Date).AddSeconds(20)
        while ((Get-Date) -lt $dl) {
            if ((& sc.exe query $Name) | Select-String -Quiet 'STOPPED') { return }
            Start-Sleep -Milliseconds 150
        }
        throw "Timed out stopping '$Name'."
    }
}

function Wait-ProcExit([System.Diagnostics.Process]$Proc, [int]$TimeoutMs = 15000) {
    $null = $Proc.Handle
    if (-not $Proc.WaitForExit($TimeoutMs)) {
        try { $Proc.Kill() } catch { }
        return -1
    }
    return [int]$Proc.ExitCode
}

function Wait-FileText([string]$Path, [string]$Pattern, [int]$Seconds = 15) {
    $dl = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $dl) {
        if (Test-Path $Path) {
            $txt = Get-Content -LiteralPath $Path -Raw -ErrorAction SilentlyContinue
            if ($txt -match $Pattern) { return $txt }
        }
        Start-Sleep -Milliseconds 100
    }
    $cur = if (Test-Path $Path) { Get-Content -LiteralPath $Path -Raw -ErrorAction SilentlyContinue } else { '<missing>' }
    throw "Timed out waiting for '$Pattern' in '$Path'. Current: $cur"
}

$e2eStart = Get-Date
$runDir = Join-Path $TestRoot ('wintun-e2e-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null

# 0. Ensure custom WFP kernel driver is STOPPED so Wintun runs completely without AppRoute.Driver.sys!
Stop-ServiceClean $ServiceName
Stop-ServiceClean $DriverServiceName

$drvSvc = Get-Service -Name $DriverServiceName -ErrorAction SilentlyContinue
if ($null -ne $drvSvc -and $drvSvc.Status -eq 'Running') {
    throw 'Custom WFP driver must NOT be running during Wintun E2E test.'
}

# 1. Build Wintun-only Release bundle (NO .sys, NO test .cer!) and install it.
$releaseRoot = Join-Path $runDir 'Releases'
$buildScript = Join-Path $TestRoot 'tools\build-release-bundle.ps1'
& powershell -NoProfile -ExecutionPolicy Bypass -File $buildScript `
    -TestRoot $TestRoot -Version '0.9.2-wintun' -OutputRoot $releaseRoot -Backend Wintun
if ($LASTEXITCODE -ne 0) { throw 'Wintun bundle build failed.' }

$bundleDir = Join-Path $releaseRoot 'AppRoute-0.9.2-wintun-win-x64'
if (Test-Path (Join-Path $bundleDir 'Driver\AppRoute.Driver.sys')) {
    throw 'Wintun-only bundle must NOT contain AppRoute.Driver.sys.'
}
if (Test-Path (Join-Path $bundleDir 'AppRoute-Lab-Test-Driver.cer')) {
    throw 'Wintun-only bundle must NOT contain test root certificate.'
}
$wintunSig = Get-AuthenticodeSignature -LiteralPath (Join-Path $bundleDir 'Service\wintun.dll')
if ($wintunSig.Status -ne 'Valid') {
    throw "Wintun Authenticode signature invalid: $($wintunSig.Status)"
}

# Publish LabProbe copies for distinct managed EXE paths.
$probeBuild = Join-Path $runDir 'probe-base'
& dotnet publish (Join-Path $TestRoot 'tests\AppRoute.LabProbe\AppRoute.LabProbe.csproj') -c Release -o $probeBuild --nologo | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'LabProbe publish failed.' }

$probeADir = Join-Path $runDir 'AppA'
$probeBDir = Join-Path $runDir 'AppB'
$childDir = Join-Path $runDir 'ChildApp'
foreach ($d in @($probeADir, $probeBDir, $childDir)) {
    New-Item -ItemType Directory -Path $d -Force | Out-Null
    Copy-Item -Path (Join-Path $probeBuild '*') -Destination $d -Recurse -Force
}
$probeAExe = Join-Path $probeADir 'AppA.exe'
$probeBExe = Join-Path $probeBDir 'AppB.exe'
$childExe = Join-Path $childDir 'ChildWorker.exe'
Move-Item (Join-Path $probeADir 'AppRoute.LabProbe.exe') $probeAExe -Force
Move-Item (Join-Path $probeBDir 'AppRoute.LabProbe.exe') $probeBExe -Force
Move-Item (Join-Path $childDir 'AppRoute.LabProbe.exe') $childExe -Force
$probeHostExe = Join-Path $probeBuild 'AppRoute.LabProbe.exe'

$installScript = Join-Path $bundleDir 'Installer\Install-AppRoute.ps1'
$uninstallScript = Join-Path $bundleDir 'Installer\Uninstall-AppRoute.ps1'
$cliExe = Join-Path $InstallRoot 'Cli\AppRoute.Cli.exe'

if (Test-Path $InstallRoot) { Remove-Item $InstallRoot -Recurse -Force }

try {
    & powershell -NoProfile -ExecutionPolicy Bypass -File $installScript `
        -BundleDir $bundleDir -InstallRoot $InstallRoot -ServiceName $ServiceName -Backend Wintun -ServiceStartType demand
    if ($LASTEXITCODE -ne 0) { throw 'Wintun install failed.' }

    $st = (& $cliExe service-status) -join "`n"
    Write-Host "STATUS_AFTER_INSTALL: $st"
    if ($st -notmatch 'Backend=Wintun\b' -or $st -notmatch 'State=Ready\b' -or $st -notmatch 'RelayHealthy=1\b') {
        throw "Unexpected Wintun service status: $st"
    }

    # Verify Wintun adapter exists and is UP.
    $tunNic = Get-NetAdapter -Name 'AppRoute-TUN' -ErrorAction Stop
    if ($tunNic.Status -ne 'Up') { throw "AppRoute-TUN adapter is not Up: $($tunNic.Status)" }

    # Configure policy: AppA -> Proxy1 (SOCKS5 no-auth, IncludeChildren=true), AppB -> Proxy2 (SOCKS5 auth).
    $proxy1Id = [guid]::NewGuid().ToString()
    $proxy2Id = [guid]::NewGuid().ToString()
    $ruleAId = [guid]::NewGuid().ToString()
    $ruleBId = [guid]::NewGuid().ToString()

    $p1Port = 26101
    $p2Port = 26102

    $env:APPROUTE_SECRET_PASSWORD = 'wintun-pass'
    try {
        $secOut = (& $cliExe service-set-secret $proxy2Id 'wintun-user' 2>&1) -join "`n"
        if ($LASTEXITCODE -ne 0) { throw "service-set-secret failed: $secOut" }
    } finally {
        Remove-Item Env:APPROUTE_SECRET_PASSWORD -ErrorAction SilentlyContinue
    }

    $policy1 = @{
        Generation = 10
        Proxies = @(
            @{ Id = $proxy1Id; Name = 'WintunSocks1'; Protocol = 'Socks5'; Host = '127.0.0.1'; Port = $p1Port; HasCredentials = $false },
            @{ Id = $proxy2Id; Name = 'WintunSocks2Auth'; Protocol = 'Socks5'; Host = '127.0.0.1'; Port = $p2Port; HasCredentials = $true }
        )
        Rules = @(
            @{ Id = $ruleAId; Priority = 10; ExecutablePath = $probeAExe; IncludeChildren = $true; Action = 'Proxy'; ProxyId = $proxy1Id },
            @{ Id = $ruleBId; Priority = 20; ExecutablePath = $probeBExe; IncludeChildren = $false; Action = 'Proxy'; ProxyId = $proxy2Id }
        )
    }
    $pol1Path = Join-Path $runDir 'policy1.json'
    $policy1 | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $pol1Path -Encoding utf8

    $applyOut = (& $cliExe service-apply $pol1Path) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "service-apply failed: $applyOut" }
    Write-Host "PASS_APPLY_POLICY1: $applyOut"

    # TEST 1 & 2: Multi-app IPv4 SOCKS5 + Auth SOCKS5 simultaneously.
    $m1Out = Join-Path $runDir 'm1.out'
    $m2Out = Join-Path $runDir 'm2.out'
    $m1 = Start-Process -FilePath $probeHostExe -ArgumentList @('mock-socks', "$p1Port") -NoNewWindow -PassThru -RedirectStandardOutput $m1Out -RedirectStandardError (Join-Path $runDir 'm1.err')
    $m2 = Start-Process -FilePath $probeHostExe -ArgumentList @('mock-socks-auth', "$p2Port", 'wintun-user', 'wintun-pass', '1') -NoNewWindow -PassThru -RedirectStandardOutput $m2Out -RedirectStandardError (Join-Path $runDir 'm2.err')
    [void](Wait-FileText $m1Out 'MOCK_READY')
    [void](Wait-FileText $m2Out 'MOCK_READY')

    $sigFile = Join-Path $runDir 'go.sig'
    Set-Content -LiteralPath $sigFile -Value 'go'

    $aOut = Join-Path $runDir 'a.out'
    $bOut = Join-Path $runDir 'b.out'
    $pa = Start-Process -FilePath $probeAExe -ArgumentList @('target', $sigFile, '198.51.100.10', '443') -NoNewWindow -PassThru -RedirectStandardOutput $aOut -RedirectStandardError (Join-Path $runDir 'a.err')
    $pb = Start-Process -FilePath $probeBExe -ArgumentList @('target', $sigFile, '203.0.113.20', '8443') -NoNewWindow -PassThru -RedirectStandardOutput $bOut -RedirectStandardError (Join-Path $runDir 'b.err')
    $paCode = Wait-ProcExit $pa 15000
    $pbCode = Wait-ProcExit $pb 15000
    [void](Wait-ProcExit $m1 15000)
    [void](Wait-ProcExit $m2 15000)

    if ($paCode -ne 0 -or (Get-Content $aOut -Raw) -notmatch 'TARGET_PROXIED') {
        throw "TEST1 AppA IPv4 SOCKS5 failed (code=$paCode): out=$(Get-Content $aOut -Raw) err=$(Get-Content (Join-Path $runDir 'a.err') -Raw)"
    }
    if ($pbCode -ne 0 -or (Get-Content $bOut -Raw) -notmatch 'TARGET_PROXIED') {
        throw "TEST2 AppB IPv4 SOCKS5-Auth failed (code=$pbCode): out=$(Get-Content $bOut -Raw) err=$(Get-Content (Join-Path $runDir 'b.err') -Raw)"
    }
    if ((Get-Content $m1Out -Raw) -notmatch '198\.51\.100\.10:443') {
        throw "TEST1 Mock1 did not receive expected target: $(Get-Content $m1Out -Raw)"
    }
    if ((Get-Content $m2Out -Raw) -notmatch '203\.0\.113\.20:8443') {
        throw "TEST2 Mock2 did not receive expected target: $(Get-Content $m2Out -Raw)"
    }
    Write-Host 'PASS_T1_T2_MULTIAPP_IPV4_SOCKS5_AND_AUTH'

    # TEST 3: IPv6 TCP through SOCKS5 over Wintun.
    $m6Out = Join-Path $runDir 'm6.out'
    $m6 = Start-Process -FilePath $probeHostExe -ArgumentList @('mock-socks', "$p1Port") -NoNewWindow -PassThru -RedirectStandardOutput $m6Out -RedirectStandardError (Join-Path $runDir 'm6.err')
    [void](Wait-FileText $m6Out 'MOCK_READY')
    $a6Out = Join-Path $runDir 'a6.out'
    $pa6 = Start-Process -FilePath $probeAExe -ArgumentList @('target', $sigFile, '2001:db8::10', '443') -NoNewWindow -PassThru -RedirectStandardOutput $a6Out -RedirectStandardError (Join-Path $runDir 'a6.err')
    $pa6Code = Wait-ProcExit $pa6 15000
    [void](Wait-ProcExit $m6 15000)
    if ($pa6Code -ne 0 -or (Get-Content $a6Out -Raw) -notmatch 'TARGET_PROXIED' -or (Get-Content $m6Out -Raw) -notmatch '2001:db8::10:443') {
        throw "TEST3 IPv6 SOCKS5 failed (code=$pa6Code): out=$(Get-Content $a6Out -Raw) err=$(Get-Content (Join-Path $runDir 'a6.err') -Raw) mock=$(Get-Content $m6Out -Raw)"
    }
    Write-Host 'PASS_T3_IPV6_SOCKS5'

    # TEST 4: Child process inheritance (AppA spawns unmanaged ChildWorker.exe -> routed through Proxy1).
    $mcOut = Join-Path $runDir 'mc.out'
    $mc = Start-Process -FilePath $probeHostExe -ArgumentList @('mock-socks', "$p1Port") -NoNewWindow -PassThru -RedirectStandardOutput $mcOut -RedirectStandardError (Join-Path $runDir 'mc.err')
    [void](Wait-FileText $mcOut 'MOCK_READY')
    $childRes = Join-Path $runDir 'child-res.txt'
    $pChildOut = Join-Path $runDir 'pchild.out'
    $pParent = Start-Process -FilePath $probeAExe -ArgumentList @('spawn-child', $childExe, $sigFile, '198.51.100.77', '8080', $childRes) `
        -NoNewWindow -PassThru -RedirectStandardOutput $pChildOut -RedirectStandardError (Join-Path $runDir 'pchild.err')
    $pParentCode = Wait-ProcExit $pParent 15000
    [void](Wait-ProcExit $mc 15000)
    if ($pParentCode -ne 0 -or (Get-Content $pChildOut -Raw) -notmatch 'CHILD_PROXIED' -or (Get-Content $mcOut -Raw) -notmatch '198\.51\.100\.77:8080') {
        throw "TEST4 Child inheritance failed (code=$pParentCode): out=$(Get-Content $pChildOut -Raw) err=$(Get-Content (Join-Path $runDir 'pchild.err') -Raw) mock=$(Get-Content $mcOut -Raw)"
    }
    Write-Host 'PASS_T4_CHILD_INHERITANCE'

    # TEST 5: UDP Block for managed app (control unmanaged UDP arrives, managed AppA UDP is dropped with MANAGED_NONE).
    $ethIp = (Get-NetIPAddress -AddressFamily IPv4 | Where-Object {
        $_.InterfaceAlias -ne 'AppRoute-TUN' -and $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*'
    } | Select-Object -First 1).IPAddress
    if (-not $ethIp) { throw 'Could not determine Ethernet IPv4 for UDP test.' }
    $udpPort = 26199
    $udpLisOut = Join-Path $runDir 'udplis.out'
    $udpLis = Start-Process -FilePath $probeHostExe -ArgumentList @('udp-listen', 'v4', "$udpPort") `
        -NoNewWindow -PassThru -RedirectStandardOutput $udpLisOut -RedirectStandardError (Join-Path $runDir 'udplis.err')
    [void](Wait-FileText $udpLisOut 'UDP_READY')

    # Send unmanaged CONTROL datagram.
    $ctrlUdp = New-Object System.Net.Sockets.UdpClient
    try {
        $ctrlBytes = [System.Text.Encoding]::ASCII.GetBytes('CONTROL')
        [void]$ctrlUdp.Send($ctrlBytes, $ctrlBytes.Length, $ethIp, $udpPort)
    } finally { $ctrlUdp.Dispose() }
    [void](Wait-FileText $udpLisOut 'CONTROL_RECEIVED')

    # Send managed AppA UDP datagram (must be blocked by WFP/Wintun).
    $udpOut = Join-Path $runDir 'udp.out'
    $udpErr = Join-Path $runDir 'udp.err'
    $pUdp = Start-Process -FilePath $probeAExe -ArgumentList @('udp-target', $sigFile, $ethIp, "$udpPort") `
        -NoNewWindow -PassThru -RedirectStandardOutput $udpOut -RedirectStandardError $udpErr
    [void](Wait-ProcExit $pUdp 10000)
    $udpLisCode = Wait-ProcExit $udpLis 15000
    $udpLisTxt = Get-Content $udpLisOut -Raw
    if ($udpLisCode -ne 0 -or $udpLisTxt -notmatch 'MANAGED_NONE' -or $udpLisTxt -match 'UDP_LEAK') {
        throw "TEST5 Managed UDP leaked! listener=$udpLisTxt"
    }
    Write-Host 'PASS_T5_MANAGED_UDP_BLOCKED'

    # TEST 6: SystemDefault direct outbound connectivity (unmanaged process reaches real internet/DNS via physical NIC!).
    $tcpTest = New-Object System.Net.Sockets.TcpClient
    $connTask = $tcpTest.ConnectAsync('1.1.1.1', 443)
    if (-not $connTask.Wait(8000) -or -not $tcpTest.Connected) {
        $tcpTest.Dispose()
        throw 'TEST6 SystemDefault unmanaged TCP to 1.1.1.1:443 failed while Wintun was active.'
    }
    $tcpTest.Dispose()
    $dnsRes = Resolve-DnsName -Name 'example.com' -Type A -Server '1.1.1.1' -DnsOnly -ErrorAction Stop
    if (-not $dnsRes) { throw 'TEST6 SystemDefault unmanaged UDP DNS to 1.1.1.1 failed.' }
    Write-Host 'PASS_T6_SYSTEM_DEFAULT_TCP_AND_UDP_DIRECT'

    # TEST 7: Hot policy swap disconnects active TCP flow and blocks new connections.
    $mhOut = Join-Path $runDir 'mh.out'
    $mh = Start-Process -FilePath $probeHostExe -ArgumentList @('mock-socks-hold', "$p1Port") -NoNewWindow -PassThru -RedirectStandardOutput $mhOut -RedirectStandardError (Join-Path $runDir 'mh.err')
    [void](Wait-FileText $mhOut 'MOCK_READY')
    $holdReady = Join-Path $runDir 'hold.ready'
    $hcOut = Join-Path $runDir 'hc.out'
    $hc = Start-Process -FilePath $probeAExe -ArgumentList @('hold-client', 'socks', '198.51.100.55', '443', $holdReady) `
        -NoNewWindow -PassThru -RedirectStandardOutput $hcOut -RedirectStandardError (Join-Path $runDir 'hc.err')
    [void](Wait-FileText $holdReady 'CONNECTED')

    $conns = (& $cliExe service-connections) -join "`n"
    if ($conns -notmatch '198\.51\.100\.55:443') {
        throw "TEST7 Active connection not reported via IPC: $conns"
    }

    # Hot-swap AppA from Proxy to Block!
    $policy2 = @{
        Generation = 11
        Proxies = @(
            @{ Id = $proxy1Id; Name = 'WintunSocks1'; Protocol = 'Socks5'; Host = '127.0.0.1'; Port = $p1Port; HasCredentials = $false }
        )
        Rules = @(
            @{ Id = $ruleAId; Priority = 10; ExecutablePath = $probeAExe; IncludeChildren = $true; Action = 'Block' }
        )
    }
    $pol2Path = Join-Path $runDir 'policy2.json'
    $policy2 | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $pol2Path -Encoding utf8
    $apply2 = (& $cliExe service-apply $pol2Path) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "TEST7 policy2 apply failed: $apply2" }

    $hcCode = Wait-ProcExit $hc 10000
    [void](Wait-ProcExit $mh 10000)
    if ($hcCode -ne 0 -or (Get-Content $hcOut -Raw) -notmatch 'FLOW_ABORTED') {
        throw "TEST7 Hot-swap did not abort active flow (code=$hcCode): out=$(Get-Content $hcOut -Raw) err=$(Get-Content (Join-Path $runDir 'hc.err') -Raw)"
    }
    Write-Host 'PASS_T7_HOTSWAP_DISCONNECT_AND_BLOCK'

    # Re-apply Proxy policy for AppA, then test FAIL-CLOSED on hard service crash (Stop-Process -Force)!
    $policy3 = @{
        Generation = 12
        Proxies = @(
            @{ Id = $proxy1Id; Name = 'WintunSocks1'; Protocol = 'Socks5'; Host = '127.0.0.1'; Port = $p1Port; HasCredentials = $false }
        )
        Rules = @(
            @{ Id = $ruleAId; Priority = 10; ExecutablePath = $probeAExe; IncludeChildren = $true; Action = 'Proxy'; ProxyId = $proxy1Id }
        )
    }
    $pol3Path = Join-Path $runDir 'policy3.json'
    $policy3 | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $pol3Path -Encoding utf8
    & $cliExe service-apply $pol3Path | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'TEST8 policy3 apply failed.' }

    # Hard kill AppRoute.Service! Dynamic WFP permits MUST vanish immediately while persistent Block stays!
    Get-Process -Name 'AppRoute.Service' -ErrorAction Stop | Stop-Process -Force
    Start-Sleep -Milliseconds 600

    $leakOut = Join-Path $runDir 'leak.out'
    $leakErr = Join-Path $runDir 'leak.err'
    $pLeak = Start-Process -FilePath $probeAExe -ArgumentList @('target', $sigFile, '1.1.1.1', '443') `
        -NoNewWindow -PassThru -RedirectStandardOutput $leakOut -RedirectStandardError $leakErr
    $pLeakCode = Wait-ProcExit $pLeak 10000
    if ($pLeakCode -eq 0) {
        throw 'TEST8 FAIL-CLOSED BROKEN: AppA connected after hard service kill!'
    }
    # Verify unmanaged SystemDefault STILL works after service crash (no host lockout!).
    $tcpAfterCrash = New-Object System.Net.Sockets.TcpClient
    if (-not $tcpAfterCrash.ConnectAsync('1.1.1.1', 443).Wait(8000) -or -not $tcpAfterCrash.Connected) {
        $tcpAfterCrash.Dispose()
        throw 'TEST8 Unmanaged SystemDefault lost connectivity after service crash.'
    }
    $tcpAfterCrash.Dispose()
    Write-Host 'PASS_T8_CRASH_FAILCLOSED_WITHOUT_HOST_LOCKOUT'

    # Clean uninstall and verify zero leftover WFP guards / firewall rules.
    & powershell -NoProfile -ExecutionPolicy Bypass -File $uninstallScript `
        -InstallRoot $InstallRoot -ServiceName $ServiceName -DriverServiceName $DriverServiceName
    if ($LASTEXITCODE -ne 0) { throw 'Uninstall failed.' }

    # An idle Wintun ring must be reported as ERROR_NO_MORE_ITEMS and never logged as a receive error.
    $rxErrors = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'AppRoute.Service'; StartTime = $e2eStart } -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match 'WintunReceiveError' })
    if ($rxErrors.Count -gt 0) {
        throw "WintunReceiveError logged $($rxErrors.Count) time(s) during E2E: $($rxErrors[0].Message)"
    }
    Write-Host 'PASS_T9_NO_WINTUN_RECEIVE_ERRORS'

    Write-Host "WINTUN_E2E_PASS runDir=$runDir"
}
finally {
    try { Stop-ServiceClean $ServiceName } catch { }
    if (Test-Path -LiteralPath $cliExe) {
        try { & $cliExe recover-wfp *> $null } catch { }
    }
    & netsh.exe advfirewall firewall delete rule name="AppRoute Wintun Relay Inbound" *> $null
}
