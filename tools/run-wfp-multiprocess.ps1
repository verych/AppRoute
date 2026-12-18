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
$runDir = Join-Path $TestRoot ('wfp-multiprocess-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'target-a') -Recurse
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'target-b') -Recurse
$targetAPath = Join-Path $runDir 'target-a\AppRoute.LabProbe.exe'
$targetBPath = Join-Path $runDir 'target-b\AppRoute.LabProbe.exe'
if (-not (Test-Path $targetAPath) -or -not (Test-Path $targetBPath)) {
    throw 'Distinct probe executables were not copied.'
}
$generation = [DateTime]::UtcNow.Ticks
$ruleA = [guid]::NewGuid()
$ruleB = [guid]::NewGuid()
$proxyA = [guid]::NewGuid()
$proxyB = [guid]::NewGuid()
$policyFile = Join-Path $runDir 'policy.json'
$snapshotFile = Join-Path $runDir 'snapshot.json'
$signalA = Join-Path $runDir 'a.signal'
$signalB = Join-Path $runDir 'b.signal'
$policy = [ordered]@{
    Generation = $generation
    Rules = @(
        [ordered]@{ Id=$ruleA; Priority=1; ExecutablePath=$targetAPath; IncludeChildren=$false; Action='Proxy'; ProxyId=$proxyA },
        [ordered]@{ Id=$ruleB; Priority=2; ExecutablePath=$targetBPath; IncludeChildren=$false; Action='Proxy'; ProxyId=$proxyB }
    )
    Proxies = @(
        [ordered]@{ Id=$proxyA; Name='Lab SOCKS5 A'; Protocol='Socks5'; Host='127.0.0.1'; Port=21080; HasCredentials=$false },
        [ordered]@{ Id=$proxyB; Name='Lab SOCKS5 B'; Protocol='Socks5'; Host='127.0.0.1'; Port=21081; HasCredentials=$false }
    )
}
$policy | ConvertTo-Json -Depth 6 | Set-Content -Path $policyFile -Encoding utf8
$mockA = $null
$mockB = $null
$relay = $null
$targetA = $null
$targetB = $null
try {
    $mockA = Start-Process -FilePath $probe -ArgumentList @('mock-socks', '21080') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'mock-a.out') `
        -RedirectStandardError (Join-Path $runDir 'mock-a.err')
    $mockB = Start-Process -FilePath $probe -ArgumentList @('mock-socks', '21081') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'mock-b.out') `
        -RedirectStandardError (Join-Path $runDir 'mock-b.err')
    $relay = Start-Process -FilePath $cli -ArgumentList @('relay', $policyFile) -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'relay.out') `
        -RedirectStandardError (Join-Path $runDir 'relay.err')
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $deadline) {
        $readyA = (Test-Path (Join-Path $runDir 'mock-a.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'mock-a.out') -Pattern 'MOCK_READY' -Quiet)
        $readyB = (Test-Path (Join-Path $runDir 'mock-b.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'mock-b.out') -Pattern 'MOCK_READY' -Quiet)
        $readyRelay = (Test-Path (Join-Path $runDir 'relay.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'relay.out') -Pattern 'Lab relay listening' -Quiet)
        if ($readyA -and $readyB -and $readyRelay) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not ($readyA -and $readyB -and $readyRelay)) { throw 'Mock proxy or relay did not start.' }

    $targetA = Start-Process -FilePath $targetAPath -ArgumentList @('target', $signalA, '198.51.100.10', '443') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'target-a.out') `
        -RedirectStandardError (Join-Path $runDir 'target-a.err')
    $targetB = Start-Process -FilePath $targetBPath -ArgumentList @('target', $signalB, '2001:db8::10', '443') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'target-b.out') `
        -RedirectStandardError (Join-Path $runDir 'target-b.err')
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        $readyA = (Test-Path (Join-Path $runDir 'target-a.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'target-a.out') -Pattern 'TARGET_READY' -Quiet)
        $readyB = (Test-Path (Join-Path $runDir 'target-b.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'target-b.out') -Pattern 'TARGET_READY' -Quiet)
        if ($readyA -and $readyB) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not ($readyA -and $readyB)) { throw 'Target processes did not become ready.' }

    $configAFile = Join-Path $runDir 'config-a.json'
    $configBFile = Join-Path $runDir 'config-b.json'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $TestRoot 'create-lab-driver-config.ps1') `
        -TargetPid $targetA.Id -RelayPid $relay.Id -RelayPort 25080 -RuleId $ruleA `
        -ProxyId $proxyA -Generation $generation -Mode Proxy -OutputPath $configAFile
    if ($LASTEXITCODE -ne 0) { throw 'Configuration A generation failed.' }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $TestRoot 'create-lab-driver-config.ps1') `
        -TargetPid $targetB.Id -RelayPid $relay.Id -RelayPort 25080 -RuleId $ruleB `
        -ProxyId $proxyB -Generation $generation -Mode Proxy -OutputPath $configBFile
    if ($LASTEXITCODE -ne 0) { throw 'Configuration B generation failed.' }
    $configs = @(
        (Get-Content $configAFile -Raw | ConvertFrom-Json),
        (Get-Content $configBFile -Raw | ConvertFrom-Json)
    )
    ConvertTo-Json -InputObject $configs -Depth 4 | Set-Content -Path $snapshotFile -Encoding utf8
    & $cli driver-snapshot $snapshotFile
    if ($LASTEXITCODE -ne 0) { throw 'Driver snapshot failed.' }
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
        throw 'Two-process WFP routing proof is missing.'
    }
    foreach ($name in 'target-a.err','target-b.err','mock-a.err','mock-b.err','relay.err') {
        if (Get-Content (Join-Path $runDir $name) -Raw) { throw "$name contains errors." }
    }
    Write-Host "WFP_MULTIPROCESS_PASS logs=$runDir"
}
finally {
    foreach ($process in @($targetA, $targetB, $relay, $mockA, $mockB)) {
        if ($null -ne $process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
}
