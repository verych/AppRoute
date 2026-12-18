param(
    [string]$TestRoot = 'C:\AppRoute\TestRun9',
    [string]$TargetAddress = '198.51.100.10'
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
if (-not (Test-Path $cli) -or -not (Test-Path $probe)) { throw 'Guest test binaries are missing.' }
$null = [System.Net.IPAddress]::Parse($TargetAddress)
$runDir = Join-Path $TestRoot ('wfp-smoke-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
$signal = Join-Path $runDir 'go.signal'
$policyFile = Join-Path $runDir 'policy.json'
$configFile = Join-Path $runDir 'driver-config.json'
$ruleId = [guid]::NewGuid()
$proxyId = [guid]::NewGuid()
$generation = [DateTime]::UtcNow.Ticks
$policy = [ordered]@{
    Generation = $generation
    Rules = @([ordered]@{
        Id = $ruleId
        Priority = 1
        ExecutablePath = $probe
        IncludeChildren = $false
        Action = 'Proxy'
        ProxyId = $proxyId
    })
    Proxies = @([ordered]@{
        Id = $proxyId
        Name = 'Lab mock SOCKS5'
        Protocol = 'Socks5'
        Host = '127.0.0.1'
        Port = 21080
        HasCredentials = $false
    })
}
$policy | ConvertTo-Json -Depth 6 | Set-Content -Path $policyFile -Encoding utf8
$mock = $null
$relay = $null
$target = $null
try {
    $mock = Start-Process -FilePath $probe -ArgumentList @('mock-socks', '21080') -PassThru `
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

    $target = Start-Process -FilePath $probe -ArgumentList @('target', $signal, $TargetAddress, '443') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'target.out') `
        -RedirectStandardError (Join-Path $runDir 'target.err')
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $TestRoot 'create-lab-driver-config.ps1') `
        -TargetPid $target.Id -RelayPid $relay.Id -RelayPort 25080 -RuleId $ruleId `
        -ProxyId $proxyId -Generation $generation -Mode Proxy -OutputPath $configFile
    if ($LASTEXITCODE -ne 0) { throw 'Driver configuration generator failed.' }
    & $cli driver-config $configFile
    if ($LASTEXITCODE -ne 0) { throw 'Driver configuration failed.' }
    New-Item -ItemType File -Path $signal | Out-Null

    if (-not $target.WaitForExit(30000)) { throw 'Target process timed out.' }
    if (-not $mock.WaitForExit(5000)) { throw 'Mock SOCKS5 proxy timed out.' }
    $targetOutput = Get-Content (Join-Path $runDir 'target.out') -Raw
    $mockOutput = Get-Content (Join-Path $runDir 'mock.out') -Raw
    $targetError = Get-Content (Join-Path $runDir 'target.err') -Raw
    $mockError = Get-Content (Join-Path $runDir 'mock.err') -Raw
    if ($targetError -or $mockError) { throw 'Target or mock SOCKS5 proxy reported an error.' }
    if (-not $targetOutput.Contains('TARGET_PROXIED') -or
        -not $mockOutput.Contains("MOCK_CONNECT destination=${TargetAddress}:443")) {
        throw 'WFP redirection proof is missing from the process logs.'
    }
    Write-Host "WFP_SMOKE_PASS logs=$runDir"
}
finally {
    foreach ($process in @($target, $relay, $mock)) {
        if ($null -ne $process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
}
