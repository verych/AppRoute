param(
    [string]$TestRoot = 'C:\AppRoute\TestRun9',
    [ValidateSet('v4', 'v6')][string]$Family = 'v4'
)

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
$runDir = Join-Path $TestRoot ('wfp-udp-block-' + $Family + '-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
$signal = Join-Path $runDir 'go.signal'
$configFile = Join-Path $runDir 'driver-config.json'
$destination = if ($Family -eq 'v6') { '::1' } else {
    Get-NetIPAddress -AddressFamily IPv4 |
        Where-Object { $_.InterfaceAlias -eq 'Ethernet' -and $_.IPAddress -ne '127.0.0.1' } |
        Select-Object -First 1 -ExpandProperty IPAddress
}
if (-not $destination) { throw 'Test destination is unavailable.' }
$listener = $null
$target = $null
try {
    $listener = Start-Process -FilePath $probe -ArgumentList @('udp-listen', $Family, '21082') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'listener.out') `
        -RedirectStandardError (Join-Path $runDir 'listener.err')
    $target = Start-Process -FilePath $probe -ArgumentList @('udp-target', $signal, $destination, '21082') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'target.out') `
        -RedirectStandardError (Join-Path $runDir 'target.err')
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path (Join-Path $runDir 'listener.out')) -and
            (Test-Path (Join-Path $runDir 'target.out'))) {
            $listenerReady = Select-String -Path (Join-Path $runDir 'listener.out') -Pattern 'UDP_READY' -Quiet
            $targetReady = Select-String -Path (Join-Path $runDir 'target.out') -Pattern 'UDP_TARGET_READY' -Quiet
            if ($listenerReady -and $targetReady) { break }
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not ($listenerReady -and $targetReady)) { throw 'UDP listener or target did not become ready.' }

    $address = [System.Net.IPAddress]::Parse($destination)
    $sender = [System.Net.Sockets.UdpClient]::new($address.AddressFamily)
    try {
        $control = [System.Text.Encoding]::ASCII.GetBytes('CONTROL')
        $endpoint = [System.Net.IPEndPoint]::new($address, 21082)
        $null = $sender.Send($control, $control.Length, $endpoint)
    }
    finally { $sender.Dispose() }
    $deadline = (Get-Date).AddSeconds(5)
    while ((Get-Date) -lt $deadline) {
        if (Select-String -Path (Join-Path $runDir 'listener.out') -Pattern 'CONTROL_RECEIVED' -Quiet) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not (Select-String -Path (Join-Path $runDir 'listener.out') -Pattern 'CONTROL_RECEIVED' -Quiet)) {
        throw 'UDP control datagram did not arrive.'
    }

    $generation = [DateTime]::UtcNow.Ticks
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $TestRoot 'create-lab-driver-config.ps1') `
        -TargetPid $target.Id -RuleId ([guid]::NewGuid()) -Generation $generation -Mode Block -OutputPath $configFile
    if ($LASTEXITCODE -ne 0) { throw 'Driver configuration generator failed.' }
    & $cli driver-config $configFile
    if ($LASTEXITCODE -ne 0) { throw 'Driver configuration failed.' }
    New-Item -ItemType File -Path $signal | Out-Null
    if (-not $target.WaitForExit(10000)) { throw 'UDP target timed out.' }
    if (-not $listener.WaitForExit(10000)) { throw 'UDP listener timed out.' }
    $listenerOutput = Get-Content (Join-Path $runDir 'listener.out') -Raw
    $listenerError = Get-Content (Join-Path $runDir 'listener.err') -Raw
    $targetOutput = Get-Content (Join-Path $runDir 'target.out') -Raw
    $targetError = Get-Content (Join-Path $runDir 'target.err') -Raw
    if (-not $listenerOutput.Contains('CONTROL_RECEIVED') -or
        -not $listenerOutput.Contains('MANAGED_NONE') -or
        $listenerOutput.Contains('UDP_LEAK') -or $listenerError -or
        -not ($targetOutput.Contains('UDP_SENT') -or $targetError.Contains('PROBE_FAILED SocketException'))) {
        throw "UDP block proof missing. Listener: $listenerOutput Target: $targetOutput Error: $targetError"
    }
    Write-Host "WFP_UDP_BLOCK_PASS family=$Family logs=$runDir"
}
finally {
    foreach ($process in @($target, $listener)) {
        if ($null -ne $process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
}
