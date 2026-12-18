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

$runDir = Join-Path $TestRoot ('boot-guard-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null

$serviceDataDir = 'C:\AppRoute\Service\data'
$policyPath = 'C:\AppRoute\Service\policy.json'
$filtersXml = Join-Path $runDir 'wfp-filters.xml'
$mockDirect = $null
$probeProc = $null
$serviceStarted = $false

$guestAddress = Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.InterfaceAlias -eq 'Ethernet' -and $_.IPAddress -ne '127.0.0.1' } |
    Select-Object -First 1 -ExpandProperty IPAddress
if (-not $guestAddress) { throw 'Guest IPv4 address is missing.' }

try {
    & $cli driver-clear | Out-Null
    & $cli recover-wfp | Out-Null
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force }
    if (Test-Path $policyPath) { Remove-Item $policyPath -Force }

    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'AppRouteLabService failed to start.' }
    $serviceStarted = $true

    $dl = (Get-Date).AddSeconds(20)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $ready = $false
    while ((Get-Date) -lt $dl) {
        $st = & $cli service-status 2>$null
        if ($LASTEXITCODE -eq 0 -and ($st -join "`n") -match 'State=Ready\b') { $ready = $true; break }
        Start-Sleep -Milliseconds 150
    }
    $ErrorActionPreference = $prev
    if (-not $ready) { throw 'Service did not reach Ready.' }

    # 1. Enable GlobalBootGuard via IPC.
    $onOut = (& $cli service-boot-guard on) -join "`n"
    if ($LASTEXITCODE -ne 0 -or $onOut -notmatch 'enabled=True\s+BootProtection=Active') {
        throw "Failed to enable GlobalBootGuard: $onOut"
    }

    $guardSt = (& $cli guard-status) -join "`n"
    if ($guardSt -notmatch 'BootGuardFilters=7\b') {
        throw "Expected 7 boot-time filters, got: $guardSt"
    }

    # 2. Confirm FWPM_FILTER_FLAG_BOOTTIME filters appear in netsh wfp show filters.
    & netsh.exe wfp show filters file=$filtersXml | Out-Null
    $bootMatches = Select-String -Path $filtersXml -Pattern 'AppRoute boot guard'
    if ($bootMatches.Count -ne 7) {
        throw "Expected 7 'AppRoute boot guard' filters in WFP XML, got $($bootMatches.Count)"
    }
    $flagMatches = Select-String -Path $filtersXml -Pattern 'FWPM_FILTER_FLAG_BOOTTIME'
    if ($flagMatches.Count -lt 7) {
        throw "Expected at least 7 FWPM_FILTER_FLAG_BOOTTIME flags in WFP XML, got $($flagMatches.Count)"
    }

    # 3. With BFE running at runtime, boot-time filters must NOT block normal non-loopback runtime traffic.
    $mockDirect = Start-Process -FilePath $probe -ArgumentList @('mock-direct', '21299') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'direct.out') `
        -RedirectStandardError (Join-Path $runDir 'direct.err')
    $dl = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $dl) {
        if ((Test-Path (Join-Path $runDir 'direct.out')) -and
            (Select-String -Path (Join-Path $runDir 'direct.out') -Pattern 'DIRECT_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }
    $signal = Join-Path $runDir 'go.signal'
    New-Item -ItemType File -Path $signal -Force | Out-Null
    $probeProc = Start-Process -FilePath $probe -ArgumentList @('target', $signal, $guestAddress, '21299') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'probe.out') `
        -RedirectStandardError (Join-Path $runDir 'probe.err')
    if (-not $probeProc.WaitForExit(15000)) { throw 'Runtime target timed out.' }
    if (-not $mockDirect.WaitForExit(10000)) { throw 'Direct mock server timed out.' }
    $directOut = Get-Content (Join-Path $runDir 'direct.out') -Raw
    if ($directOut -notmatch 'DIRECT_ACCEPT') {
        throw "Boot-time filters unexpectedly blocked runtime traffic while BFE is active: $directOut"
    }

    # 4. Restart service and verify persisted GlobalBootGuard setting stays active.
    & sc.exe stop AppRouteLabService | Out-Null
    $dl = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $dl) {
        if ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'STOPPED') { break }
        Start-Sleep -Milliseconds 150
    }
    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Service restart failed.' }
    $dl = (Get-Date).AddSeconds(20)
    $ErrorActionPreference = 'Continue'
    $ready = $false
    while ((Get-Date) -lt $dl) {
        $st = & $cli service-status 2>$null
        if ($LASTEXITCODE -eq 0 -and ($st -join "`n") -match 'BootProtection=Active\b') { $ready = $true; break }
        Start-Sleep -Milliseconds 150
    }
    $ErrorActionPreference = 'Stop'
    if (-not $ready) { throw 'BootProtection=Active was not restored after service restart.' }

    # 5. Disable GlobalBootGuard and confirm removal.
    $offOut = (& $cli service-boot-guard off) -join "`n"
    if ($LASTEXITCODE -ne 0 -or $offOut -notmatch 'enabled=False\s+BootProtection=Inactive') {
        throw "Failed to disable GlobalBootGuard: $offOut"
    }
    $guardAfter = (& $cli guard-status) -join "`n"
    if ($guardAfter -notmatch 'BootGuardFilters=0\b') {
        throw "Expected BootGuardFilters=0 after disable, got: $guardAfter"
    }

    Write-Host "BOOT_GUARD_PASS logs=$runDir"
}
finally {
    $ErrorActionPreference = 'Continue'
    if ($null -ne $probeProc -and -not $probeProc.HasExited) { Stop-Process -Id $probeProc.Id -Force -ErrorAction SilentlyContinue }
    if ($null -ne $mockDirect -and -not $mockDirect.HasExited) { Stop-Process -Id $mockDirect.Id -Force -ErrorAction SilentlyContinue }
    if ($serviceStarted) {
        & sc.exe stop AppRouteLabService *> $null
        $dl = (Get-Date).AddSeconds(15)
        while ((Get-Date) -lt $dl) {
            if ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'STOPPED') { break }
            Start-Sleep -Milliseconds 100
        }
    }
    & $cli driver-clear *> $null
    & $cli recover-wfp *> $null
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force -ErrorAction SilentlyContinue }
}
