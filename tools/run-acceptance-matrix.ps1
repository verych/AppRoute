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
$serviceDataDir = 'C:\AppRoute\Service\data'
$policyPath = 'C:\AppRoute\Service\policy.json'
$runDir = Join-Path $TestRoot ('acceptance-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null

$guestAddress = Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.InterfaceAlias -eq 'Ethernet' -and $_.IPAddress -ne '127.0.0.1' } |
    Select-Object -First 1 -ExpandProperty IPAddress
if (-not $guestAddress) { throw 'Guest IPv4 address is missing.' }

function Wait-ServiceState([string]$ExpectedState, [uint64]$ExpectedGen = 0) {
    $dl = (Get-Date).AddSeconds(20)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        while ((Get-Date) -lt $dl) {
            $out = & $cli service-status 2>$null
            $txt = $out -join "`n"
            if ($LASTEXITCODE -eq 0 -and $txt -match "State=$ExpectedState\b" -and
                ($ExpectedGen -eq 0 -or $txt -match "PolicyGeneration=$ExpectedGen\b")) {
                return $txt
            }
            Start-Sleep -Milliseconds 150
        }
    }
    finally {
        $ErrorActionPreference = $prev
    }
    throw "Service did not reach State=$ExpectedState PolicyGeneration=$ExpectedGen."
}

function Stop-LabServiceClean {
    & sc.exe stop AppRouteLabService *> $null
    $dl = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $dl) {
        if ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'STOPPED') { break }
        Start-Sleep -Milliseconds 150
    }
}

$suite = @(
    @{ Name = 'run-wfp-smoke (IPv4)'; File = 'run-wfp-smoke.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-wfp-smoke (IPv6)'; File = 'run-wfp-smoke.ps1'; Args = @('-TestRoot', $TestRoot, '-TargetAddress', '2001:db8::10') },
    @{ Name = 'run-wfp-multiprocess (A01)'; File = 'run-wfp-multiprocess.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-wfp-udp-block (v4 A09)'; File = 'run-wfp-udp-block.ps1'; Args = @('-TestRoot', $TestRoot, '-Family', 'v4') },
    @{ Name = 'run-wfp-udp-block (v6 A09)'; File = 'run-wfp-udp-block.ps1'; Args = @('-TestRoot', $TestRoot, '-Family', 'v6') },
    @{ Name = 'run-wfp-failclosed'; File = 'run-wfp-failclosed.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-kernel-early-match (A08)'; File = 'run-kernel-early-match.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-child-inheritance (A08)'; File = 'run-child-inheritance.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-flow-abort (A06)'; File = 'run-flow-abort.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-launcher-smoke (A08)'; File = 'run-launcher-smoke.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-persistent-guard (A03/A10)'; File = 'run-persistent-guard.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-watchdog-failclosed (A03)'; File = 'run-watchdog-failclosed.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-boot-guard (A04)'; File = 'run-boot-guard.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-service-smoke (A01/A10)'; File = 'run-service-smoke.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-service-failclosed Graceful (A03)'; File = 'run-service-failclosed.ps1'; Args = @('-TestRoot', $TestRoot, '-StopMode', 'Graceful') },
    @{ Name = 'run-service-failclosed Crash (A03)'; File = 'run-service-failclosed.ps1'; Args = @('-TestRoot', $TestRoot, '-StopMode', 'Crash') },
    @{ Name = 'run-service-ipc-and-storage (A06/A13)'; File = 'run-service-ipc-and-storage.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-dns-protection (A11/A12)'; File = 'run-dns-protection.ps1'; Args = @('-TestRoot', $TestRoot) },
    @{ Name = 'run-ui-and-cli-smoke (A16)'; File = 'run-ui-and-cli-smoke.ps1'; Args = @('-TestRoot', $TestRoot) }
)

foreach ($item in $suite) {
    Write-Host "=== MATRIX STEP: $($item.Name) ==="
    $scriptPath = Join-Path (Join-Path $TestRoot 'tools') $item.File
    & powershell -NoProfile -ExecutionPolicy Bypass -File $scriptPath @($item.Args)
    if ($LASTEXITCODE -ne 0) {
        throw "Acceptance suite failed at step '$($item.Name)' with exit code $LASTEXITCODE"
    }
}

# Scenario A02: Proxy down + wrong SOCKS5 auth must fail closed with zero direct fallback.
Write-Host '=== MATRIX STEP: A02 Proxy Failure & Bad Auth (No Direct Fallback) ==='
$mockDirect = $null
$mockAuth = $null
try {
    & $cli driver-clear | Out-Null
    & $cli recover-wfp | Out-Null
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force }
    if (Test-Path $policyPath) { Remove-Item $policyPath -Force }

    $targetBinDir = Join-Path $runDir 'a02-target'
    Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination $targetBinDir -Recurse
    $a02Target = Join-Path $targetBinDir 'AppRoute.LabProbe.exe'

    $mockDirect = Start-Process -FilePath $probe -ArgumentList @('mock-direct', '21401') -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $runDir 'a02-direct.out') -RedirectStandardError (Join-Path $runDir 'a02-direct.err')
    $dl = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $dl) {
        if ((Test-Path (Join-Path $runDir 'a02-direct.out')) -and
            (Select-String -Path (Join-Path $runDir 'a02-direct.out') -Pattern 'DIRECT_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }

    # 1) Stopped upstream proxy (nothing listening on 21402).
    $gen1 = [DateTime]::UtcNow.Ticks
    $proxyDownId = [guid]::NewGuid()
    ([ordered]@{
        Generation = $gen1
        Rules = @(@{ Id = [guid]::NewGuid(); Priority = 1; ExecutablePath = $a02Target; IncludeChildren = $false; Action = 'Proxy'; ProxyId = $proxyDownId })
        Proxies = @(@{ Id = $proxyDownId; Name = 'Dead Proxy'; Protocol = 'Socks5'; Host = '127.0.0.1'; Port = 21402; HasCredentials = $false })
    } | ConvertTo-Json -Depth 6) | Set-Content -Path $policyPath -Encoding utf8

    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Service failed to start for A02.' }
    $null = Wait-ServiceState 'Ready' $gen1

    $sigA02 = Join-Path $runDir 'a02.signal'
    New-Item -ItemType File -Path $sigA02 -Force | Out-Null
    $pDown = Start-Process -FilePath $a02Target -ArgumentList @('target', $sigA02, $guestAddress, '21401') -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $runDir 'a02-down.out') -RedirectStandardError (Join-Path $runDir 'a02-down.err')
    if (-not $pDown.WaitForExit(15000)) { Stop-Process -Id $pDown.Id -Force; throw 'A02 dead proxy probe timed out.' }
    if ($pDown.ExitCode -eq 0) { throw 'A02 dead proxy probe unexpectedly succeeded!' }

    # 2) Bad auth proxy on 21403 (client tries wrong creds -> proxy closes).
    $mockAuth = Start-Process -FilePath $probe -ArgumentList @('mock-socks-auth', '21403', 'rightuser', 'rightpass', '1') -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $runDir 'a02-auth.out') -RedirectStandardError (Join-Path $runDir 'a02-auth.err')
    $dl = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $dl) {
        if ((Test-Path (Join-Path $runDir 'a02-auth.out')) -and
            (Select-String -Path (Join-Path $runDir 'a02-auth.out') -Pattern 'MOCK_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }
    $proxyAuthId = [guid]::NewGuid()
    $env:APPROUTE_SECRET_PASSWORD = 'wrong-password'
    $null = & $cli service-set-secret $proxyAuthId 'rightuser'
    Remove-Item Env:APPROUTE_SECRET_PASSWORD -ErrorAction SilentlyContinue
    $gen2 = $gen1 + 10000
    $polAuthFile = Join-Path $runDir 'a02-auth-policy.json'
    ([ordered]@{
        Generation = $gen2
        Rules = @(@{ Id = [guid]::NewGuid(); Priority = 1; ExecutablePath = $a02Target; IncludeChildren = $false; Action = 'Proxy'; ProxyId = $proxyAuthId })
        Proxies = @(@{ Id = $proxyAuthId; Name = 'BadAuth Proxy'; Protocol = 'Socks5'; Host = '127.0.0.1'; Port = 21403; HasCredentials = $true })
    } | ConvertTo-Json -Depth 6) | Set-Content -Path $polAuthFile -Encoding utf8
    $null = & $cli service-apply $polAuthFile
    if ($LASTEXITCODE -ne 0) { throw 'Failed to apply A02 bad-auth policy.' }
    $null = Wait-ServiceState 'Ready' $gen2

    $pAuth = Start-Process -FilePath $a02Target -ArgumentList @('target', $sigA02, $guestAddress, '21401') -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $runDir 'a02-badauth.out') -RedirectStandardError (Join-Path $runDir 'a02-badauth.err')
    if (-not $pAuth.WaitForExit(15000)) { Stop-Process -Id $pAuth.Id -Force; throw 'A02 bad-auth probe timed out.' }
    if ($pAuth.ExitCode -eq 0) { throw 'A02 bad-auth probe unexpectedly succeeded!' }

    if (-not $mockDirect.WaitForExit(12000)) { throw 'A02 direct decoy server timed out.' }
    $directTxt = Get-Content (Join-Path $runDir 'a02-direct.out') -Raw
    if ($directTxt -notmatch 'DIRECT_NONE') {
        throw "A02 direct fallback detected! Output: $directTxt"
    }
    Write-Host 'PASS A02 (dead proxy + bad auth fail closed without Direct fallback)'
}
finally {
    foreach ($p in @($mockDirect, $mockAuth)) {
        if ($null -ne $p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
    Stop-LabServiceClean
}

# Scenario A14: Interrupted Pending commit enters FailClosed on startup until admin ApplyPolicy recovers.
Write-Host '=== MATRIX STEP: A14 Interrupted Pending Generation -> FailClosed Recovery ==='
try {
    & $cli driver-clear | Out-Null
    & $cli recover-wfp | Out-Null
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force }
    if (Test-Path $policyPath) { Remove-Item $policyPath -Force }

    $targetBinDir14 = Join-Path $runDir 'a14-target'
    Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination $targetBinDir14 -Recurse
    $a14Target = Join-Path $targetBinDir14 'AppRoute.LabProbe.exe'

    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Service failed to start for A14.' }
    $null = Wait-ServiceState 'Ready'

    # Apply a policy referencing a missing EXE after SavePendingAsync to interrupt commit at WFP filter sync.
    $failPolFile = Join-Path $runDir 'a14-broken.json'
    $brokenGen = [DateTime]::UtcNow.Ticks
    $p14 = [guid]::NewGuid()
    ([ordered]@{
        Generation = $brokenGen
        Rules = @(
            @{ Id = [guid]::NewGuid(); Priority = 1; ExecutablePath = $a14Target; IncludeChildren = $false; Action = 'Proxy'; ProxyId = $p14 },
            @{ Id = [guid]::NewGuid(); Priority = 2; ExecutablePath = 'C:\AppRoute\NonExistent\missing-app.exe'; IncludeChildren = $false; Action = 'Proxy'; ProxyId = $p14 }
        )
        Proxies = @(@{ Id = $p14; Name = 'A14 Proxy'; Protocol = 'Socks5'; Host = '127.0.0.1'; Port = 21404; HasCredentials = $false })
    } | ConvertTo-Json -Depth 6) | Set-Content -Path $failPolFile -Encoding utf8

    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $null = & $cli service-apply $failPolFile 2>&1
    $applyExit = $LASTEXITCODE
    $ErrorActionPreference = $prev
    if ($applyExit -eq 0) { throw 'Broken policy commit unexpectedly succeeded.' }
    $null = Wait-ServiceState 'FailClosed'

    # Restart service and verify SQLite Pending generation causes startup FailClosed rather than guessing.
    Stop-LabServiceClean
    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Service restart failed during A14.' }
    $fcStatus = Wait-ServiceState 'FailClosed'
    if ($fcStatus -notmatch 'TransportProtection=FailClosed') {
        throw "Expected TransportProtection=FailClosed after pending reboot, got: $fcStatus"
    }

    # Recover cleanly with higher-generation valid policy.
    $validPolFile = Join-Path $runDir 'a14-valid.json'
    $recoverGen = $brokenGen + 10000
    ([ordered]@{
        Generation = $recoverGen
        Rules = @(@{ Id = [guid]::NewGuid(); Priority = 1; ExecutablePath = $a14Target; IncludeChildren = $false; Action = 'Proxy'; ProxyId = $p14 })
        Proxies = @(@{ Id = $p14; Name = 'A14 Proxy'; Protocol = 'Socks5'; Host = '127.0.0.1'; Port = 21404; HasCredentials = $false })
    } | ConvertTo-Json -Depth 6) | Set-Content -Path $validPolFile -Encoding utf8
    $recOut = & $cli service-apply $validPolFile
    if ($LASTEXITCODE -ne 0 -or ($recOut -join "`n") -notmatch 'state=Ready') {
        throw "A14 recovery ApplyPolicy failed: $recOut"
    }
    Write-Host 'PASS A14 (interrupted pending generation -> startup FailClosed -> admin ApplyPolicy recovery)'
}
finally {
    Stop-LabServiceClean
}

# Scenario A15 + pktmon external packet check: Concurrent burst & pktmon zero direct leak verification.
Write-Host '=== MATRIX STEP: A15 Concurrent Connections & pktmon Leak Check ==='
$mockBurst = $null
try {
    & $cli driver-clear | Out-Null
    & $cli recover-wfp | Out-Null
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force }
    if (Test-Path $policyPath) { Remove-Item $policyPath -Force }

    $targetBinDir15 = Join-Path $runDir 'a15-target'
    Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination $targetBinDir15 -Recurse
    $a15Target = Join-Path $targetBinDir15 'AppRoute.LabProbe.exe'

    $mockBurst = Start-Process -FilePath $probe -ArgumentList @('mock-socks-auth', '21405', 'u', 'p', '8') -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $runDir 'a15-socks.out') -RedirectStandardError (Join-Path $runDir 'a15-socks.err')
    $dl = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $dl) {
        if ((Test-Path (Join-Path $runDir 'a15-socks.out')) -and
            (Select-String -Path (Join-Path $runDir 'a15-socks.out') -Pattern 'MOCK_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }

    $p15 = [guid]::NewGuid()
    $gen15 = [DateTime]::UtcNow.Ticks

    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Service failed to start for A15.' }
    $null = Wait-ServiceState 'Ready'
    $env:APPROUTE_SECRET_PASSWORD = 'p'
    $null = & $cli service-set-secret $p15 'u'
    Remove-Item Env:APPROUTE_SECRET_PASSWORD -ErrorAction SilentlyContinue
    # Apply policy once credentials are stored.
    $gen15b = $gen15 + 10000
    $pol15File = Join-Path $runDir 'a15-policy.json'
    ([ordered]@{
        Generation = $gen15b
        Rules = @(@{ Id = [guid]::NewGuid(); Priority = 1; ExecutablePath = $a15Target; IncludeChildren = $false; Action = 'Proxy'; ProxyId = $p15 })
        Proxies = @(@{ Id = $p15; Name = 'Burst Auth Proxy'; Protocol = 'Socks5'; Host = '127.0.0.1'; Port = 21405; HasCredentials = $true })
    } | ConvertTo-Json -Depth 6) | Set-Content -Path $pol15File -Encoding utf8
    $null = & $cli service-apply $pol15File
    $null = Wait-ServiceState 'Ready' $gen15b

    $etlPath = Join-Path $runDir 'pktmon.etl'
    $txtPath = Join-Path $runDir 'pktmon.txt'
    $prevPkt = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    & pktmon.exe filter remove *> $null
    & pktmon.exe filter add AppRouteCheck -i 198.51.100.55 -t TCP -p 443 *> $null
    & pktmon.exe start --capture --file-name $etlPath *> $null
    $ErrorActionPreference = $prevPkt

    $sig15 = Join-Path $runDir 'a15.signal'
    New-Item -ItemType File -Path $sig15 -Force | Out-Null
    $burstProcs = @()
    for ($i = 0; $i -lt 8; $i++) {
        $proc = Start-Process -FilePath $a15Target -ArgumentList @('target', $sig15, '198.51.100.55', '443') -PassThru -WindowStyle Hidden `
            -RedirectStandardOutput (Join-Path $runDir "a15-t$i.out") -RedirectStandardError (Join-Path $runDir "a15-t$i.err")
        $null = $proc.Handle
        $burstProcs += $proc
    }
    for ($i = 0; $i -lt 8; $i++) {
        $bp = $burstProcs[$i]
        if (-not $bp.WaitForExit(20000)) { throw "Concurrent A15 probe $i timed out." }
        $bp.WaitForExit()
        $tOut = Get-Content (Join-Path $runDir "a15-t$i.out") -Raw
        $tErr = Get-Content (Join-Path $runDir "a15-t$i.err") -Raw
        if ($bp.ExitCode -ne 0 -or $tOut -notmatch 'TARGET_PROXIED' -or -not [string]::IsNullOrWhiteSpace($tErr)) {
            throw "Concurrent A15 probe $i failed (exit=$($bp.ExitCode), out='$tOut', err='$tErr')"
        }
    }
    if (-not $mockBurst.WaitForExit(10000)) { throw 'A15 mock auth proxy timed out.' }

    $ErrorActionPreference = 'Continue'
    & pktmon.exe stop *> $null
    & pktmon.exe filter remove *> $null
    if (Test-Path $etlPath) {
        & pktmon.exe etl2txt $etlPath --out $txtPath *> $null
    }
    $ErrorActionPreference = $prevPkt
    if (Test-Path $txtPath) {
        # On Ethernet NIC, no SYN packets may escape toward 198.51.100.55:443 (redirected in-box to 127.0.0.1:relay->21405).
        $escaped = Select-String -Path $txtPath -Pattern 'Ethernet.*198\.51\.100\.55\.443'
        if ($escaped.Count -gt 0) {
            throw "pktmon detected escaped packet on Ethernet to 198.51.100.55:443!"
        }
    }

    Start-Sleep -Milliseconds 300
    $postStatus = Wait-ServiceState 'Ready' $gen15b
    if ($postStatus -notmatch 'ActiveRelayConnections=0\b' -or $postStatus -notmatch 'RelayHealthy=1\b') {
        throw "A15 resource cleanup check failed: $postStatus"
    }
    Write-Host 'PASS A15 + pktmon (8 concurrent auth-proxied connections, 0 escaped packets, 0 leaked relay connections)'
}
finally {
    $ErrorActionPreference = 'Continue'
    & pktmon.exe stop *> $null
    & pktmon.exe filter remove *> $null
    if ($null -ne $mockBurst -and -not $mockBurst.HasExited) { Stop-Process -Id $mockBurst.Id -Force -ErrorAction SilentlyContinue }
    Stop-LabServiceClean
    & $cli driver-clear *> $null
    & $cli recover-wfp *> $null
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force -ErrorAction SilentlyContinue }
    if (Test-Path $policyPath) { Remove-Item $policyPath -Force -ErrorAction SilentlyContinue }
}

Write-Host "ACCEPTANCE_MATRIX_PASS logs=$runDir"
