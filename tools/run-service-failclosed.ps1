param(
    [string]$TestRoot = 'C:\AppRoute\TestRun9',
    [ValidateSet('Graceful', 'Crash')][string]$StopMode = 'Graceful'
)

$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'APPROUTE-LAB') {
    throw 'This script is restricted to the AppRoute-Lab guest.'
}
$driverStatus = & sc.exe query AppRouteLab
$serviceStatus = & sc.exe query AppRouteLabService
if (-not ($driverStatus | Select-String -Quiet 'RUNNING') -or
    ($serviceStatus | Select-String -Quiet 'RUNNING')) {
    throw 'Driver must be running and laboratory service must be stopped.'
}
$guestAddress = Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.InterfaceAlias -eq 'Ethernet' -and $_.IPAddress -ne '127.0.0.1' } |
    Select-Object -First 1 -ExpandProperty IPAddress
if (-not $guestAddress) { throw 'Guest IPv4 address is missing.' }
$probe = Join-Path $TestRoot 'tests\AppRoute.LabProbe\bin\Debug\net10.0-windows\AppRoute.LabProbe.exe'
$runDir = Join-Path $TestRoot ('service-failclosed-' + $StopMode.ToLowerInvariant() + '-' +
    (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'target') -Recurse
$targetPath = Join-Path $runDir 'target\AppRoute.LabProbe.exe'
$signal = Join-Path $runDir 'go.signal'
$ruleId = [guid]::NewGuid()
$proxyId = [guid]::NewGuid()
$policy = [ordered]@{
    Generation = [DateTime]::UtcNow.Ticks
    Rules = @([ordered]@{ Id=$ruleId; Priority=1; ExecutablePath=$targetPath; IncludeChildren=$false; Action='Proxy'; ProxyId=$proxyId })
    Proxies = @([ordered]@{ Id=$proxyId; Name='Lab unused proxy'; Protocol='Socks5'; Host='127.0.0.1'; Port=21080; HasCredentials=$false })
}
$policy | ConvertTo-Json -Depth 6 | Set-Content -Path 'C:\AppRoute\Service\policy.json' -Encoding utf8
$target = $null
$direct = $null
$serviceStarted = $false
try {
    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Service did not start.' }
    $serviceStarted = $true
    $target = Start-Process -FilePath $targetPath -ArgumentList @('target', $signal, $guestAddress, '21081') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'target.out') `
        -RedirectStandardError (Join-Path $runDir 'target.err')
    $statePath = 'C:\AppRoute\Service\lab-state.json'
    $deadline = (Get-Date).AddSeconds(20)
    $registered = $false
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $statePath) {
            try {
                $state = Get-Content $statePath -Raw | ConvertFrom-Json
                if (@($state.Routes | ForEach-Object { $_.TargetPid }).Contains($target.Id)) {
                    $registered = $true
                    break
                }
            }
            catch { }
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not $registered) { throw 'Service did not register the target process.' }
    $direct = Start-Process -FilePath $probe -ArgumentList @('mock-direct', '21081') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'direct.out') `
        -RedirectStandardError (Join-Path $runDir 'direct.err')
    $deadline = (Get-Date).AddSeconds(5)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path (Join-Path $runDir 'direct.out')) -and
            (Select-String -Path (Join-Path $runDir 'direct.out') -Pattern 'DIRECT_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not (Select-String -Path (Join-Path $runDir 'direct.out') -Pattern 'DIRECT_READY' -Quiet)) {
        throw 'Direct listener did not start.'
    }
    if ($StopMode -eq 'Crash') {
        $servicePid = (Get-CimInstance Win32_Service -Filter "Name='AppRouteLabService'").ProcessId
        if ($servicePid -le 0) { throw 'Service PID is missing.' }
        Stop-Process -Id $servicePid -Force
    }
    else {
        & sc.exe stop AppRouteLabService | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Service did not accept stop.' }
    }
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        if ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'STOPPED') { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'STOPPED')) {
        throw 'Service did not stop.'
    }
    $serviceStarted = $false
    New-Item -ItemType File -Path $signal | Out-Null
    if (-not $target.WaitForExit(20000)) { throw 'Target process timed out.' }
    if (-not $direct.WaitForExit(12000)) { throw 'Direct listener timed out.' }
    $targetError = Get-Content (Join-Path $runDir 'target.err') -Raw
    $directOutput = Get-Content (Join-Path $runDir 'direct.out') -Raw
    if (-not $targetError.Contains('socket_error=AccessDenied') -or
        -not $directOutput.Contains('DIRECT_NONE') -or
        $directOutput.Contains('DIRECT_ACCEPT')) {
        throw "Service stop guard failed. Target: $targetError Direct: $directOutput"
    }
    Write-Host "SERVICE_FAILCLOSED_PASS mode=$StopMode logs=$runDir"
}
finally {
    foreach ($process in @($target, $direct)) {
        if ($null -ne $process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
    if ($serviceStarted) { & sc.exe stop AppRouteLabService | Out-Null }
}
