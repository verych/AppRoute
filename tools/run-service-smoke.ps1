param([string]$TestRoot = 'C:\AppRoute\TestRun9')

$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'APPROUTE-LAB') {
    throw 'This script is restricted to the AppRoute-Lab guest.'
}
$driverStatus = & sc.exe query AppRouteLab
if ($LASTEXITCODE -ne 0 -or -not ($driverStatus | Select-String -Quiet 'RUNNING')) {
    throw 'AppRoute laboratory driver is not running.'
}
$serviceStatus = & sc.exe query AppRouteLabService
if ($LASTEXITCODE -ne 0 -or ($serviceStatus | Select-String -Quiet 'RUNNING')) {
    throw 'AppRoute laboratory service must exist and be stopped before this test.'
}
$probe = Join-Path $TestRoot 'tests\AppRoute.LabProbe\bin\Debug\net10.0-windows\AppRoute.LabProbe.exe'
$runDir = Join-Path $TestRoot ('service-smoke-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'target-a') -Recurse
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'target-b') -Recurse
$targetAPath = Join-Path $runDir 'target-a\AppRoute.LabProbe.exe'
$targetBPath = Join-Path $runDir 'target-b\AppRoute.LabProbe.exe'
$ruleA = [guid]::NewGuid()
$ruleB = [guid]::NewGuid()
$proxyA = [guid]::NewGuid()
$proxyB = [guid]::NewGuid()
$policy = [ordered]@{
    Generation = [DateTime]::UtcNow.Ticks
    Rules = @(
        [ordered]@{ Id=$ruleA; Priority=1; ExecutablePath=$targetAPath; IncludeChildren=$false; Action='Proxy'; ProxyId=$proxyA },
        [ordered]@{ Id=$ruleB; Priority=2; ExecutablePath=$targetBPath; IncludeChildren=$false; Action='Proxy'; ProxyId=$proxyB }
    )
    Proxies = @(
        [ordered]@{ Id=$proxyA; Name='Lab SOCKS5 A'; Protocol='Socks5'; Host='127.0.0.1'; Port=21080; HasCredentials=$false },
        [ordered]@{ Id=$proxyB; Name='Lab SOCKS5 B'; Protocol='Socks5'; Host='127.0.0.1'; Port=21081; HasCredentials=$false }
    )
}
$policy | ConvertTo-Json -Depth 6 | Set-Content -Path 'C:\AppRoute\Service\policy.json' -Encoding utf8
$mockA = $null
$mockB = $null
$targetA = $null
$targetB = $null
$serviceStarted = $false
try {
    $mockA = Start-Process -FilePath $probe -ArgumentList @('mock-socks', '21080') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'mock-a.out') `
        -RedirectStandardError (Join-Path $runDir 'mock-a.err')
    $mockB = Start-Process -FilePath $probe -ArgumentList @('mock-socks', '21081') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'mock-b.out') `
        -RedirectStandardError (Join-Path $runDir 'mock-b.err')
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        $readyA = (Test-Path (Join-Path $runDir 'mock-a.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'mock-a.out') -Pattern 'MOCK_READY' -Quiet)
        $readyB = (Test-Path (Join-Path $runDir 'mock-b.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'mock-b.out') -Pattern 'MOCK_READY' -Quiet)
        if ($readyA -and $readyB) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not ($readyA -and $readyB)) { throw 'Mock proxies did not start.' }
    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'AppRoute laboratory service did not start.' }
    $serviceStarted = $true
    $signalA = Join-Path $runDir 'a.signal'
    $signalB = Join-Path $runDir 'b.signal'
    $targetA = Start-Process -FilePath $targetAPath -ArgumentList @('target', $signalA, '198.51.100.10', '443') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'target-a.out') `
        -RedirectStandardError (Join-Path $runDir 'target-a.err')
    $targetB = Start-Process -FilePath $targetBPath -ArgumentList @('target', $signalB, '2001:db8::10', '443') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'target-b.out') `
        -RedirectStandardError (Join-Path $runDir 'target-b.err')
    $statePath = 'C:\AppRoute\Service\lab-state.json'
    $deadline = (Get-Date).AddSeconds(20)
    $registered = $false
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $statePath) {
            try {
                $state = Get-Content $statePath -Raw | ConvertFrom-Json
                $pids = @($state.Routes | ForEach-Object { $_.TargetPid })
                if ($pids.Contains($targetA.Id) -and $pids.Contains($targetB.Id)) {
                    $registered = $true
                    break
                }
            }
            catch { }
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not $registered) { throw 'Service did not register both target processes.' }
    New-Item -ItemType File -Path $signalA | Out-Null
    New-Item -ItemType File -Path $signalB | Out-Null
    foreach ($process in @($targetA, $targetB)) {
        if (-not $process.WaitForExit(30000)) { throw 'Target process timed out.' }
    }
    foreach ($process in @($mockA, $mockB)) {
        if (-not $process.WaitForExit(5000)) { throw 'Mock SOCKS5 proxy timed out.' }
    }
    $targetAOutput = Get-Content (Join-Path $runDir 'target-a.out') -Raw
    $targetBOutput = Get-Content (Join-Path $runDir 'target-b.out') -Raw
    $mockAOutput = Get-Content (Join-Path $runDir 'mock-a.out') -Raw
    $mockBOutput = Get-Content (Join-Path $runDir 'mock-b.out') -Raw
    if (-not $targetAOutput.Contains('TARGET_PROXIED') -or
        -not $targetBOutput.Contains('TARGET_PROXIED') -or
        -not $mockAOutput.Contains('MOCK_CONNECT destination=198.51.100.10:443') -or
        -not $mockBOutput.Contains('MOCK_CONNECT destination=2001:db8::10:443')) {
        throw 'Service two-process routing proof is missing.'
    }
    foreach ($name in 'target-a.err','target-b.err','mock-a.err','mock-b.err') {
        if (Get-Content (Join-Path $runDir $name) -Raw) { throw "$name contains errors." }
    }
    Write-Host "SERVICE_SMOKE_PASS logs=$runDir"
}
finally {
    foreach ($process in @($targetA, $targetB, $mockA, $mockB)) {
        if ($null -ne $process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
    if ($serviceStarted) { & sc.exe stop AppRouteLabService | Out-Null }
}
