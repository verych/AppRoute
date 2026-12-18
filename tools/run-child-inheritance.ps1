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
$runDir = Join-Path $TestRoot ('child-inheritance-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'parent') -Recurse
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'child') -Recurse
$parentPath = Join-Path $runDir 'parent\AppRoute.LabProbe.exe'
$childPath = Join-Path $runDir 'child\AppRoute.LabProbe.exe'
$signal = Join-Path $runDir 'go.signal'
$holdSignal = Join-Path $runDir 'hold.signal'
$result = Join-Path $runDir 'child-result.txt'
$ruleId = [guid]::NewGuid()
$proxyId = [guid]::NewGuid()
$policy = [ordered]@{
    Generation = [DateTime]::UtcNow.Ticks
    Rules = @([ordered]@{
        Id=$ruleId; Priority=1; ExecutablePath=$parentPath; IncludeChildren=$true;
        Action='Proxy'; ProxyId=$proxyId
    })
    Proxies = @([ordered]@{
        Id=$proxyId; Name='Lab child SOCKS5'; Protocol='Socks5';
        Host='127.0.0.1'; Port=21080; HasCredentials=$false
    })
}
$policy | ConvertTo-Json -Depth 6 | Set-Content -Path 'C:\AppRoute\Service\policy.json' -Encoding utf8
$mock = $null
$launcher = $null
$secondLauncher = $null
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
        -ArgumentList @('run-lab', $parentPath, 'spawn-child', $childPath, $signal,
            '198.51.100.10', '443', $result) -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $runDir 'launcher.out') `
        -RedirectStandardError (Join-Path $runDir 'launcher.err')
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path (Join-Path $runDir 'launcher.out')) -and
            (Select-String -Path (Join-Path $runDir 'launcher.out') -Pattern 'CHILD_STARTED' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not (Select-String -Path (Join-Path $runDir 'launcher.out') -Pattern 'CHILD_STARTED' -Quiet)) {
        throw 'The first child was not created.'
    }
    $previousGeneration = (Get-Content 'C:\AppRoute\Service\lab-state.json' -Raw | ConvertFrom-Json).Generation
    $secondLauncher = Start-Process -FilePath $cli `
        -ArgumentList @('run-lab', $parentPath, 'target', $holdSignal,
            '198.51.100.11', '443') -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $runDir 'second-launcher.out') `
        -RedirectStandardError (Join-Path $runDir 'second-launcher.err')
    $deadline = (Get-Date).AddSeconds(15)
    $snapshotUpdated = $false
    while ((Get-Date) -lt $deadline) {
        $state = Get-Content 'C:\AppRoute\Service\lab-state.json' -Raw | ConvertFrom-Json
        if ($state.Generation -gt $previousGeneration -and $state.Routes.Count -eq 2) {
            $snapshotUpdated = $true
            break
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not $snapshotUpdated) { throw 'Service did not publish the second snapshot.' }
    New-Item -ItemType File -Path $signal | Out-Null
    if (-not $launcher.WaitForExit(30000)) { throw 'Launcher timed out.' }
    if (-not $mock.WaitForExit(5000)) { throw 'Mock proxy timed out.' }
    $launcherOutput = Get-Content (Join-Path $runDir 'launcher.out') -Raw
    $launcherError = Get-Content (Join-Path $runDir 'launcher.err') -Raw
    $mockOutput = Get-Content (Join-Path $runDir 'mock.out') -Raw
    $mockError = Get-Content (Join-Path $runDir 'mock.err') -Raw
    $childResult = if (Test-Path $result) { Get-Content $result -Raw } else { '' }
    if (-not $launcherOutput.Contains('RUN_LAB_REGISTERED') -or
        -not $childResult.Contains('TARGET_PROXIED') -or
        -not $mockOutput.Contains('MOCK_CONNECT destination=198.51.100.10:443') -or
        $launcherError -or $mockError) {
        throw "Child inheritance proof missing. Launcher: $launcherOutput Child: $childResult Mock: $mockOutput Error: $launcherError"
    }
    Write-Host "CHILD_INHERITANCE_PASS logs=$runDir"
}
finally {
    if (Test-Path (Join-Path $runDir 'second-launcher.out')) {
        $secondOutput = Get-Content (Join-Path $runDir 'second-launcher.out') -Raw
        if ($secondOutput -match 'RUN_LAB_REGISTERED pid=(\d+)') {
            Stop-Process -Id ([int]$Matches[1]) -Force -ErrorAction SilentlyContinue
        }
    }
    foreach ($process in @($launcher, $secondLauncher, $mock)) {
        if ($null -ne $process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
    if ($serviceStarted) { & sc.exe stop AppRouteLabService | Out-Null }
}
