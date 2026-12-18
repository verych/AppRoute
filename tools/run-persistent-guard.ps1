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

$cli = Join-Path $TestRoot 'src\AppRoute.Cli\bin\Debug\net10.0-windows\AppRoute.Cli.exe'
$probe = Join-Path $TestRoot 'tests\AppRoute.LabProbe\bin\Debug\net10.0-windows\AppRoute.LabProbe.exe'
if (-not (Test-Path $cli) -or -not (Test-Path $probe)) { throw 'Guest test binaries are missing.' }

$runDir = Join-Path $TestRoot ('persistent-guard-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'guarded') -Recurse
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'unmanaged') -Recurse
$guardedPath = Join-Path $runDir 'guarded\AppRoute.LabProbe.exe'
$unmanagedPath = Join-Path $runDir 'unmanaged\AppRoute.LabProbe.exe'
$signal = Join-Path $runDir 'go.signal'
New-Item -ItemType File -Path $signal | Out-Null

$policyFile = Join-Path $runDir 'policy.json'
$policy = [ordered]@{
    Generation = [DateTime]::UtcNow.Ticks
    Rules = @([ordered]@{
        Id = [guid]::NewGuid()
        Priority = 1
        ExecutablePath = $guardedPath
        IncludeChildren = $false
        Action = 'Proxy'
        ProxyId = ($proxyId = [guid]::NewGuid())
    })
    Proxies = @([ordered]@{
        Id = $proxyId
        Name = 'Lab persistent guard proxy'
        Protocol = 'Socks5'
        Host = '127.0.0.1'
        Port = 21098
        HasCredentials = $false
    })
}
$policy | ConvertTo-Json -Depth 6 | Set-Content -Path $policyFile -Encoding utf8

$mock = $null
$proc = $null
try {
    & $cli recover-wfp | Out-Null
    & $cli guard-sync $policyFile
    if ($LASTEXITCODE -ne 0) { throw 'guard-sync failed.' }
    $guardBefore = (& $cli guard-status) -join "`n"
    if ($guardBefore -notmatch 'PersistentGuardFilters=2\b') {
        throw "Expected 2 persistent guard filters, got: $guardBefore"
    }

    # Stop the driver completely and prove persistent guard filters still block the guarded EXE.
    & sc.exe stop AppRouteLab | Out-Null
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        if ((& sc.exe query AppRouteLab) | Select-String -Quiet 'STOPPED') { break }
        Start-Sleep -Milliseconds 200
    }
    if (-not ((& sc.exe query AppRouteLab) | Select-String -Quiet 'STOPPED')) {
        throw 'Driver did not stop cleanly.'
    }

    # 1. Guarded EXE must be blocked while driver & service are stopped.
    $mock = Start-Process -FilePath $probe -ArgumentList @('mock-direct', '21098') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'direct1.out') `
        -RedirectStandardError (Join-Path $runDir 'direct1.err')
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path (Join-Path $runDir 'direct1.out')) -and
            (Select-String -Path (Join-Path $runDir 'direct1.out') -Pattern 'DIRECT_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }
    $proc = Start-Process -FilePath $guardedPath -ArgumentList @('target', $signal, $guestAddress, '21098') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'guarded1.out') `
        -RedirectStandardError (Join-Path $runDir 'guarded1.err')
    if (-not $proc.WaitForExit(15000)) { throw 'Guarded probe timed out.' }
    $proc.WaitForExit()
    if (-not $mock.WaitForExit(12000)) { throw 'Direct listener 1 timed out.' }
    $mock.WaitForExit()
    $guardedErr = Get-Content (Join-Path $runDir 'guarded1.err') -Raw
    $direct1Out = Get-Content (Join-Path $runDir 'direct1.out') -Raw
    if (-not $guardedErr.Contains('socket_error=AccessDenied') -or
        -not $direct1Out.Contains('DIRECT_NONE') -or
        $direct1Out.Contains('DIRECT_ACCEPT')) {
        throw "Persistent guard failed to block guarded EXE while driver stopped. Err=$guardedErr Direct=$direct1Out"
    }

    # 2. Unmanaged EXE must still connect normally.
    $mock = Start-Process -FilePath $probe -ArgumentList @('mock-direct', '21098') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'direct2.out') `
        -RedirectStandardError (Join-Path $runDir 'direct2.err')
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path (Join-Path $runDir 'direct2.out')) -and
            (Select-String -Path (Join-Path $runDir 'direct2.out') -Pattern 'DIRECT_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }
    $proc = Start-Process -FilePath $unmanagedPath -ArgumentList @('target', $signal, $guestAddress, '21098') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'unmanaged.out') `
        -RedirectStandardError (Join-Path $runDir 'unmanaged.err')
    if (-not $proc.WaitForExit(15000)) { throw 'Unmanaged probe timed out.' }
    $proc.WaitForExit()
    if (-not $mock.WaitForExit(10000)) { throw 'Direct listener 2 timed out.' }
    $mock.WaitForExit()
    $direct2Out = Get-Content (Join-Path $runDir 'direct2.out') -Raw
    if (-not $direct2Out.Contains('DIRECT_ACCEPT')) {
        throw "Persistent guard blocked an unmanaged EXE. Direct=$direct2Out"
    }

    # 3. Administrative recovery removes AppRoute persistent guards and restores direct access.
    & $cli recover-wfp
    if ($LASTEXITCODE -ne 0) { throw 'recover-wfp failed.' }
    $guardAfter = (& $cli guard-status) -join "`n"
    if ($guardAfter -notmatch 'PersistentGuardFilters=0\b') {
        throw "Expected 0 persistent guard filters after recover-wfp, got: $guardAfter"
    }

    $mock = Start-Process -FilePath $probe -ArgumentList @('mock-direct', '21098') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'direct3.out') `
        -RedirectStandardError (Join-Path $runDir 'direct3.err')
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path (Join-Path $runDir 'direct3.out')) -and
            (Select-String -Path (Join-Path $runDir 'direct3.out') -Pattern 'DIRECT_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }
    $proc = Start-Process -FilePath $guardedPath -ArgumentList @('target', $signal, $guestAddress, '21098') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'guarded2.out') `
        -RedirectStandardError (Join-Path $runDir 'guarded2.err')
    if (-not $proc.WaitForExit(15000)) { throw 'Post-recovery probe timed out.' }
    $proc.WaitForExit()
    if (-not $mock.WaitForExit(10000)) { throw 'Direct listener 3 timed out.' }
    $mock.WaitForExit()
    $direct3Out = Get-Content (Join-Path $runDir 'direct3.out') -Raw
    if (-not $direct3Out.Contains('DIRECT_ACCEPT')) {
        throw "Post-recovery EXE was still blocked. Direct=$direct3Out"
    }

    Write-Host "PERSISTENT_GUARD_PASS logs=$runDir"
}
finally {
    foreach ($p in @($proc, $mock)) {
        if ($null -ne $p -and -not $p.HasExited) {
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        }
    }
    & $cli recover-wfp *> $null
    if (-not ((& sc.exe query AppRouteLab) | Select-String -Quiet 'RUNNING')) {
        & sc.exe start AppRouteLab | Out-Null
    }
}
