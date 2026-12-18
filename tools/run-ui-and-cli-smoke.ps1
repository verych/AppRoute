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
$uiExe = 'C:\AppRoute\UI\AppRoute.UI.exe'
if (-not (Test-Path $cli) -or -not (Test-Path $probe) -or -not (Test-Path $uiExe)) {
    throw 'CLI, LabProbe, or published UI binary is missing.'
}

$runDir = Join-Path $TestRoot ('ui-cli-smoke-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null

$serviceDataDir = 'C:\AppRoute\Service\data'
$policyPath = 'C:\AppRoute\Service\policy.json'
$mockSocks = $null
$serviceStarted = $false

function Wait-ServiceReady([uint64]$ExpectedGen) {
    $dl = (Get-Date).AddSeconds(20)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        while ((Get-Date) -lt $dl) {
            $out = & $cli service-status 2>$null
            if ($LASTEXITCODE -eq 0 -and ($out -join "`n") -match 'State=Ready\b' -and ($out -join "`n") -match "PolicyGeneration=$ExpectedGen\b") {
                return ($out -join "`n")
            }
            Start-Sleep -Milliseconds 150
        }
    }
    finally {
        $ErrorActionPreference = $prev
    }
    throw "Service did not reach Ready at PolicyGeneration=$ExpectedGen."
}

try {
    & $cli driver-clear | Out-Null
    & $cli recover-wfp | Out-Null
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force }
    if (Test-Path $policyPath) { Remove-Item $policyPath -Force }

    # 1. Start mock SOCKS5 and service with active policy.
    $mockSocks = Start-Process -FilePath $probe -ArgumentList @('mock-socks', '21310') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'socks.out') `
        -RedirectStandardError (Join-Path $runDir 'socks.err')
    $dl = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $dl) {
        if ((Test-Path (Join-Path $runDir 'socks.out')) -and (Select-String -Path (Join-Path $runDir 'socks.out') -Pattern 'MOCK_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }

    $gen = [DateTime]::UtcNow.Ticks
    $proxyId = [guid]::NewGuid()
    $policy = [ordered]@{
        Generation = $gen
        Rules = @([ordered]@{
            Id = [guid]::NewGuid(); Priority = 1; ExecutablePath = $probe; IncludeChildren = $true;
            Action = 'Proxy'; ProxyId = $proxyId
        })
        Proxies = @([ordered]@{
            Id = $proxyId; Name = 'UI Smoke Proxy'; Protocol = 'Socks5';
            Host = '127.0.0.1'; Port = 21310; HasCredentials = $false
        })
    }
    $policy | ConvertTo-Json -Depth 6 | Set-Content -Path $policyPath -Encoding utf8

    # 2. Test CLI validate on valid and invalid policies.
    $valOk = (& $cli validate $policyPath $probe '198.51.100.10' '443') -join "`n"
    if ($LASTEXITCODE -ne 0 -or $valOk -notmatch 'VALID policy' -or $valOk -notmatch 'Proxy via') {
        throw "CLI validate failed: $valOk"
    }

    $badPolicyFile = Join-Path $runDir 'bad-policy.json'
    ([ordered]@{
        Generation = $gen
        Rules = @(
            @{ Id = [guid]::NewGuid(); Priority = 10; ExecutablePath = $probe; IncludeChildren = $false; Action = 'Block' },
            @{ Id = [guid]::NewGuid(); Priority = 10; ExecutablePath = $cli; IncludeChildren = $false; Action = 'Block' }
        )
        Proxies = @()
    } | ConvertTo-Json -Depth 5) | Set-Content $badPolicyFile -Encoding utf8
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $valBad = (& $cli validate $badPolicyFile 2>&1) -join "`n"
    $badExit = $LASTEXITCODE
    $ErrorActionPreference = $prev
    if ($badExit -eq 0 -or $valBad -notmatch 'PolicyValidationException') {
        throw "CLI validate accepted duplicate priority: $valBad"
    }

    # 3. Start service, test CLI status and redacted diagnostics.
    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'AppRouteLabService failed to start.' }
    $serviceStarted = $true
    $null = Wait-ServiceReady $gen

    $statusOut = (& $cli status) -join "`n"
    if ($LASTEXITCODE -ne 0 -or $statusOut -notmatch 'Transport Protected \(System DNS\)' -or $statusOut -notmatch 'ServiceState=Ready') {
        throw "Unexpected CLI status output: $statusOut"
    }

    $diagZip = Join-Path $runDir 'diag.zip'
    $diagOut = (& $cli diagnostics $diagZip) -join "`n"
    if ($LASTEXITCODE -ne 0 -or $diagOut -notmatch 'DIAGNOSTICS_WRITTEN' -or -not (Test-Path $diagZip)) {
        throw "CLI diagnostics failed: $diagOut"
    }

    # 4. Run AppRoute.UI.exe --smoke-test (real WPF + MVVM + IPC) and verify service remains running after UI exit.
    $smokeJson = Join-Path $runDir 'ui-smoke.json'
    $uiProc = Start-Process -FilePath $uiExe -ArgumentList @('--smoke-test', $smokeJson) -PassThru
    if (-not $uiProc.WaitForExit(20000) -or $uiProc.ExitCode -ne 0 -or -not (Test-Path $smokeJson)) {
        throw "AppRoute.UI.exe smoke test failed (exited=$($uiProc.HasExited), code=$($uiProc.ExitCode))."
    }
    $snap = Get-Content $smokeJson -Raw | ConvertFrom-Json
    if (-not $snap.connected -or $snap.serviceState -ne 'Ready' -or $snap.transportProtection -ne 'Active' -or
        $snap.ruleCount -ne 1 -or $snap.proxyCount -ne 1 -or $snap.badgeKind -ne 'ProtectedWithDnsNotice') {
        throw "Unexpected UI smoke snapshot: $(Get-Content $smokeJson -Raw)"
    }

    # 5. Restart service and verify UI reconnects on a fresh launch, then test `cli run --profile ... -- ...`.
    & sc.exe stop AppRouteLabService *> $null
    $dl = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $dl) {
        if ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'STOPPED') { break }
        Start-Sleep -Milliseconds 150
    }
    & sc.exe start AppRouteLabService *> $null
    $null = Wait-ServiceReady $gen
    $smokeJson2 = Join-Path $runDir 'ui-smoke-reconnect.json'
    $uiProc2 = Start-Process -FilePath $uiExe -ArgumentList @('--smoke-test', $smokeJson2) -PassThru
    if (-not $uiProc2.WaitForExit(20000) -or $uiProc2.ExitCode -ne 0 -or -not (Test-Path $smokeJson2)) {
        throw 'AppRoute.UI.exe reconnect smoke test failed.'
    }

    $signal = Join-Path $runDir 'go.signal'
    New-Item -ItemType File -Path $signal -Force | Out-Null
    $runOut = & $cli run --profile $policyPath -- $probe target $signal 198.51.100.10 443
    if ($LASTEXITCODE -ne 0 -or ($runOut -join "`n") -notmatch 'RUN_LAB_REGISTERED' -or ($runOut -join "`n") -notmatch 'TARGET_PROXIED') {
        throw "CLI run --profile failed: $($runOut -join "`n")"
    }
    if (-not $mockSocks.WaitForExit(10000)) { throw 'Mock SOCKS timed out.' }

    Write-Host "UI_AND_CLI_SMOKE_PASS logs=$runDir"
}
finally {
    $ErrorActionPreference = 'Continue'
    if ($null -ne $mockSocks -and -not $mockSocks.HasExited) { Stop-Process -Id $mockSocks.Id -Force -ErrorAction SilentlyContinue }
    if ($serviceStarted) {
        & sc.exe stop AppRouteLabService *> $null
        $dl = (Get-Date).AddSeconds(15)
        while ((Get-Date) -lt $dl) {
            if ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'STOPPED') { break }
            Start-Sleep -Milliseconds 100
        }
    }
    & $cli driver-clear *> $null
    & $cli recover-wfp *> $null
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force -ErrorAction SilentlyContinue }
}
