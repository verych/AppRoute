param([string]$TestRoot = 'C:\AppRoute\TestRun9')

$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'APPROUTE-LAB') {
    throw 'This script is restricted to the AppRoute-Lab guest.'
}
if (-not ((& sc.exe query AppRouteLab) | Select-String -Quiet 'RUNNING') -or
    ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'RUNNING')) {
    throw 'Driver must be running and laboratory service must be stopped.'
}
$probe = Join-Path $TestRoot 'tests\AppRoute.LabProbe\bin\Debug\net10.0-windows\AppRoute.LabProbe.exe'
$cli = Join-Path $TestRoot 'src\AppRoute.Cli\bin\Debug\net10.0-windows\AppRoute.Cli.exe'
$runDir = Join-Path $TestRoot ('launcher-smoke-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'target') -Recurse
$targetPath = Join-Path $runDir 'target\AppRoute.LabProbe.exe'
$signal = Join-Path $runDir 'go.signal'
New-Item -ItemType File -Path $signal | Out-Null
$ruleId = [guid]::NewGuid()
$proxyId = [guid]::NewGuid()
$policy = [ordered]@{
    Generation = [DateTime]::UtcNow.Ticks
    Rules = @([ordered]@{ Id=$ruleId; Priority=1; ExecutablePath=$targetPath; IncludeChildren=$false; Action='Proxy'; ProxyId=$proxyId })
    Proxies = @([ordered]@{ Id=$proxyId; Name='Lab SOCKS5'; Protocol='Socks5'; Host='127.0.0.1'; Port=21080; HasCredentials=$false })
}
$policy | ConvertTo-Json -Depth 6 | Set-Content -Path 'C:\AppRoute\Service\policy.json' -Encoding utf8
$mock = $null
$launcher = $null
$serviceStarted = $false
try {
    $mock = Start-Process -FilePath $probe -ArgumentList @('mock-socks', '21080') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'mock.out') `
        -RedirectStandardError (Join-Path $runDir 'mock.err')
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path (Join-Path $runDir 'mock.out')) -and
            (Select-String -Path (Join-Path $runDir 'mock.out') -Pattern 'MOCK_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not (Select-String -Path (Join-Path $runDir 'mock.out') -Pattern 'MOCK_READY' -Quiet)) {
        throw 'Mock proxy did not start.'
    }
    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Service did not start.' }
    $serviceStarted = $true
    $launcher = Start-Process -FilePath $cli `
        -ArgumentList @('run-lab', $targetPath, 'target', $signal, '198.51.100.10', '443') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'launcher.out') `
        -RedirectStandardError (Join-Path $runDir 'launcher.err')
    if (-not $launcher.WaitForExit(30000)) { throw 'Launcher timed out.' }
    if (-not $mock.WaitForExit(5000)) { throw 'Mock proxy timed out.' }
    $launcherOutput = Get-Content (Join-Path $runDir 'launcher.out') -Raw
    $launcherError = Get-Content (Join-Path $runDir 'launcher.err') -Raw
    $mockOutput = Get-Content (Join-Path $runDir 'mock.out') -Raw
    $mockError = Get-Content (Join-Path $runDir 'mock.err') -Raw
    if (-not $launcherOutput.Contains('RUN_LAB_REGISTERED') -or $launcherError -or $mockError -or
        -not $mockOutput.Contains('MOCK_CONNECT destination=198.51.100.10:443')) {
        throw "Suspended launcher proof missing. Launcher: $launcherOutput Error: $launcherError Mock: $mockOutput"
    }
    Write-Host "LAUNCHER_SMOKE_PASS logs=$runDir"
}
finally {
    foreach ($process in @($launcher, $mock)) {
        if ($null -ne $process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
    if ($serviceStarted) { & sc.exe stop AppRouteLabService | Out-Null }
}
