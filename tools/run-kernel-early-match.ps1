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

$runDir = Join-Path $TestRoot ('kernel-early-match-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'target') -Recurse
$targetPath = Join-Path $runDir 'target\AppRoute.LabProbe.exe'
$signal = Join-Path $runDir 'go.signal'
New-Item -ItemType File -Path $signal | Out-Null

$policyFile = Join-Path $runDir 'policy.json'
$rulesFile = Join-Path $runDir 'driver-rules.json'
$ruleId = [guid]::NewGuid()
$proxyId = [guid]::NewGuid()
$generation = [DateTime]::UtcNow.Ticks

$policy = [ordered]@{
    Generation = $generation
    Rules = @([ordered]@{
        Id = $ruleId
        Priority = 1
        ExecutablePath = $targetPath
        IncludeChildren = $false
        Action = 'Proxy'
        ProxyId = $proxyId
    })
    Proxies = @([ordered]@{
        Id = $proxyId
        Name = 'Lab kernel early SOCKS5'
        Protocol = 'Socks5'
        Host = '127.0.0.1'
        Port = 21090
        HasCredentials = $false
    })
}
$policy | ConvertTo-Json -Depth 6 | Set-Content -Path $policyFile -Encoding utf8

$mock = $null
$relay = $null
$target = $null
try {
    & $cli driver-clear | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Cannot clear driver state before test.' }
    $beforeStatus = & $cli driver-status
    if ($LASTEXITCODE -ne 0) { throw 'Cannot query initial driver status.' }
    if ($beforeStatus -notmatch 'KernelMatches=(\d+)') { throw "Unexpected status output: $beforeStatus" }
    $beforeMatches = [uint64]$Matches[1]

    $mock = Start-Process -FilePath $probe -ArgumentList @('mock-socks', '21090') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'mock.out') `
        -RedirectStandardError (Join-Path $runDir 'mock.err')
    $relay = Start-Process -FilePath $cli -ArgumentList @('relay', $policyFile) -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'relay.out') `
        -RedirectStandardError (Join-Path $runDir 'relay.err')

    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $deadline) {
        $mockReady = (Test-Path (Join-Path $runDir 'mock.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'mock.out') -Pattern 'MOCK_READY' -Quiet)
        $relayReady = (Test-Path (Join-Path $runDir 'relay.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'relay.out') -Pattern 'Lab relay listening' -Quiet)
        if ($mockReady -and $relayReady) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not ($mockReady -and $relayReady)) { throw 'Mock proxy or relay did not start.' }

    $relayProcess = Get-Process -Id $relay.Id -ErrorAction Stop
    $rulesPayload = [ordered]@{
        Generation = $generation
        Rules = @([ordered]@{
            RuleId = $ruleId
            ProxyId = $proxyId
            Priority = 1
            RelayPid = $relay.Id
            RelayCreationTime = $relayProcess.StartTime.ToFileTimeUtc()
            RelayPort = 25080
            Mode = 'Proxy'
            ExecutablePath = $targetPath
            IncludeChildren = $false
        })
    }
    $rulesPayload | ConvertTo-Json -Depth 6 | Set-Content -Path $rulesFile -Encoding utf8
    & $cli driver-rules $rulesFile
    if ($LASTEXITCODE -ne 0) { throw 'Applying kernel rules failed.' }

    # Launch target directly (no service, no suspended launcher) with signal already present.
    $target = Start-Process -FilePath $targetPath -ArgumentList @('target', $signal, '198.51.100.10', '443') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'target.out') `
        -RedirectStandardError (Join-Path $runDir 'target.err')

    if (-not $target.WaitForExit(30000)) { throw 'Target process timed out.' }
    if (-not $mock.WaitForExit(5000)) { throw 'Mock SOCKS5 proxy timed out.' }

    $afterStatus = & $cli driver-status
    if ($LASTEXITCODE -ne 0) { throw 'Cannot query final driver status.' }
    if ($afterStatus -notmatch 'KernelMatches=(\d+)') { throw "Unexpected final status output: $afterStatus" }
    $afterMatches = [uint64]$Matches[1]

    $targetOutput = Get-Content (Join-Path $runDir 'target.out') -Raw
    $mockOutput = Get-Content (Join-Path $runDir 'mock.out') -Raw
    $targetError = Get-Content (Join-Path $runDir 'target.err') -Raw
    $mockError = Get-Content (Join-Path $runDir 'mock.err') -Raw
    if ($targetError -or $mockError) {
        throw "Target or mock error: target='$targetError' mock='$mockError'"
    }
    if (-not $targetOutput.Contains('TARGET_PROXIED') -or
        -not $mockOutput.Contains('MOCK_CONNECT destination=198.51.100.10:443') -or
        $afterMatches -le $beforeMatches) {
        throw "Kernel early match proof missing. Target: $targetOutput Mock: $mockOutput Status: $afterStatus"
    }
    Write-Host "KERNEL_EARLY_MATCH_PASS matches=$($afterMatches - $beforeMatches) logs=$runDir"
}
finally {
    foreach ($process in @($target, $relay, $mock)) {
        if ($null -ne $process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
    & $cli driver-clear *> $null
}
