param([string]$TestRoot = 'C:\AppRoute\TestRun9')

$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'APPROUTE-LAB') {
    throw 'This script is restricted to the AppRoute-Lab guest.'
}
$driverStatus = & sc.exe query AppRouteLab
if ($LASTEXITCODE -ne 0 -or -not ($driverStatus | Select-String -Quiet 'RUNNING')) {
    throw 'AppRoute laboratory driver is not running.'
}
$cli = Join-Path $TestRoot 'src\AppRoute.Cli\bin\Debug\net10.0-windows\AppRoute.Cli.exe'
$probe = Join-Path $TestRoot 'tests\AppRoute.LabProbe\bin\Debug\net10.0-windows\AppRoute.LabProbe.exe'
$runDir = Join-Path $TestRoot ('wfp-failclosed-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
$signal = Join-Path $runDir 'go.signal'
$configFile = Join-Path $runDir 'driver-config.json'
$guestAddress = Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.InterfaceAlias -eq 'Ethernet' -and $_.IPAddress -ne '127.0.0.1' } |
    Select-Object -First 1 -ExpandProperty IPAddress
if (-not $guestAddress) { throw 'Guest Ethernet IPv4 address is missing.' }
$relay = $null
$target = $null
$direct = $null
try {
    $direct = Start-Process -FilePath $probe -ArgumentList @('mock-direct', '21081') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'direct.out') `
        -RedirectStandardError (Join-Path $runDir 'direct.err')
    $relay = Start-Process -FilePath 'powershell.exe' `
        -ArgumentList '-NoProfile -Command Start-Sleep -Seconds 30' -PassThru -WindowStyle Hidden
    $target = Start-Process -FilePath $probe -ArgumentList @('target', $signal, $guestAddress, '21081') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'target.out') `
        -RedirectStandardError (Join-Path $runDir 'target.err')
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path (Join-Path $runDir 'target.out')) -and
            (Test-Path (Join-Path $runDir 'direct.out'))) {
            $targetReady = Select-String -Path (Join-Path $runDir 'target.out') -Pattern 'TARGET_READY' -Quiet
            $directReady = Select-String -Path (Join-Path $runDir 'direct.out') -Pattern 'DIRECT_READY' -Quiet
            if ($targetReady -and $directReady) { break }
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not ($targetReady -and $directReady)) {
        throw 'Target or direct listener did not become ready.'
    }
    $generation = [DateTime]::UtcNow.Ticks
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $TestRoot 'create-lab-driver-config.ps1') `
        -TargetPid $target.Id -RelayPid $relay.Id -RelayPort 25080 -RuleId ([guid]::NewGuid()) `
        -ProxyId ([guid]::NewGuid()) -Generation $generation -Mode Proxy -OutputPath $configFile
    if ($LASTEXITCODE -ne 0) { throw 'Driver configuration generator failed.' }
    & $cli driver-config $configFile
    if ($LASTEXITCODE -ne 0) { throw 'Driver configuration failed.' }
    Stop-Process -Id $relay.Id -Force
    if (-not $relay.WaitForExit(5000)) { throw 'Relay did not exit.' }
    Start-Sleep -Milliseconds 500
    $started = Get-Date
    New-Item -ItemType File -Path $signal | Out-Null
    if (-not $direct.WaitForExit(12000)) { throw 'Direct listener timed out.' }
    if (-not $target.WaitForExit(20000)) { throw 'Target process timed out.' }
    $elapsed = ((Get-Date) - $started).TotalSeconds
    $targetOutput = Get-Content (Join-Path $runDir 'target.out') -Raw
    $targetError = Get-Content (Join-Path $runDir 'target.err') -Raw
    $directOutput = Get-Content (Join-Path $runDir 'direct.out') -Raw
    $directError = Get-Content (Join-Path $runDir 'direct.err') -Raw
    if ($targetOutput.Contains('TARGET_PROXIED') -or
        -not $targetError.Contains('PROBE_FAILED') -or
        -not $directOutput.Contains('DIRECT_NONE') -or
        $directOutput.Contains('DIRECT_ACCEPT') -or $directError) {
        throw "Fail-closed proof missing. Elapsed: $elapsed seconds. Probe: $targetError Direct: $directOutput"
    }
    Write-Host "WFP_FAILCLOSED_PASS elapsed=$elapsed logs=$runDir"
}
finally {
    foreach ($process in @($target, $relay, $direct)) {
        if ($null -ne $process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
}
