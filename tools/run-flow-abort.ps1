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
$guestAddress = Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.InterfaceAlias -eq 'Ethernet' -and $_.IPAddress -ne '127.0.0.1' } |
    Select-Object -First 1 -ExpandProperty IPAddress
if (-not $guestAddress) { throw 'Guest IPv4 address is missing.' }

$cli = Join-Path $TestRoot 'src\AppRoute.Cli\bin\Debug\net10.0-windows\AppRoute.Cli.exe'
$probe = Join-Path $TestRoot 'tests\AppRoute.LabProbe\bin\Debug\net10.0-windows\AppRoute.LabProbe.exe'
if (-not (Test-Path $cli) -or -not (Test-Path $probe)) { throw 'Guest test binaries are missing.' }

$runDir = Join-Path $TestRoot ('flow-abort-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null
Copy-Item -LiteralPath (Split-Path -Parent $probe) -Destination (Join-Path $runDir 'client') -Recurse
$clientPath = Join-Path $runDir 'client\AppRoute.LabProbe.exe'

$holdServer = $null
$directClient = $null
$mockHold = $null
$relay = $null
$proxyClient = $null
try {
    & $cli driver-clear | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Cannot clear driver state before test.' }
    $status0 = & $cli driver-status
    if ($LASTEXITCODE -ne 0) { throw 'Cannot query initial driver status.' }
    if ($status0 -notmatch 'AbortedFlows=(\d+)') { throw "Unexpected status output: $status0" }
    $aborted0 = [uint64]$Matches[1]

    # Subtest 1: Direct -> Block aborts active outbound TCP flow.
    $ready1 = Join-Path $runDir 'ready1.txt'
    $holdServer = Start-Process -FilePath $probe -ArgumentList @('hold-server', '21091') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'server1.out') `
        -RedirectStandardError (Join-Path $runDir 'server1.err')
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        if ((Test-Path (Join-Path $runDir 'server1.out')) -and
            (Select-String -Path (Join-Path $runDir 'server1.out') -Pattern 'HOLD_SERVER_READY' -Quiet)) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not (Select-String -Path (Join-Path $runDir 'server1.out') -Pattern 'HOLD_SERVER_READY' -Quiet)) {
        throw 'Hold server did not start.'
    }

    $directClient = Start-Process -FilePath $clientPath `
        -ArgumentList @('hold-client', 'direct', $guestAddress, '21091', $ready1) -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'client1.out') `
        -RedirectStandardError (Join-Path $runDir 'client1.err')
    $deadline = (Get-Date).AddSeconds(15)
    $readyText1 = ''
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $ready1) {
            $readyText1 = (Get-Content $ready1 -Raw -ErrorAction SilentlyContinue)
            if ($readyText1 -match 'CONNECTED pid=(\d+) creation=(\d+)') { break }
        }
        Start-Sleep -Milliseconds 100
    }
    if ($readyText1 -notmatch 'CONNECTED pid=(\d+) creation=(\d+)') {
        throw 'Direct hold client did not connect.'
    }
    $pid1 = [uint32]$Matches[1]
    $creation1 = [int64]$Matches[2]

    $gen1 = [DateTime]::UtcNow.Ticks
    $blockConfig1 = [ordered]@{
        Generation = $gen1
        RuleId = [guid]::NewGuid()
        ProxyId = [guid]::Empty
        TargetPid = $pid1
        RelayPid = 0
        TargetCreationTime = $creation1
        RelayCreationTime = 0
        RelayPort = 0
        Mode = 'Block'
        IncludeChildren = $false
    }
    $blockFile1 = Join-Path $runDir 'block1.json'
    $blockConfig1 | ConvertTo-Json -Depth 3 | Set-Content -Path $blockFile1 -Encoding utf8
    & $cli driver-config $blockFile1
    if ($LASTEXITCODE -ne 0) { throw 'Applying Block config for direct flow failed.' }

    if (-not $directClient.WaitForExit(15000)) { throw 'Direct hold client timed out waiting for abort.' }
    $directClient.WaitForExit()
    $client1Out = Get-Content (Join-Path $runDir 'client1.out') -Raw
    $client1Err = Get-Content (Join-Path $runDir 'client1.err') -Raw
    if (-not $client1Out.Contains('FLOW_ABORTED') -or $client1Err) {
        throw "Direct flow abort failed. Out=$client1Out Err=$client1Err"
    }

    $status1 = & $cli driver-status
    if ($LASTEXITCODE -ne 0) { throw 'Cannot query driver status after subtest 1.' }
    if ($status1 -notmatch 'AbortedFlows=(\d+)') { throw "Unexpected status output: $status1" }
    $aborted1 = [uint64]$Matches[1]
    if ($aborted1 -le $aborted0) {
        throw "AbortedFlows did not increment in subtest 1. Before=$aborted0 After=$aborted1"
    }

    # Subtest 2: Proxy -> Block aborts active proxied TCP flow.
    & $cli driver-clear | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Cannot clear driver state before subtest 2.' }

    $gen2 = $gen1 + 1000
    $ruleId2 = [guid]::NewGuid()
    $proxyId2 = [guid]::NewGuid()
    $policyFile2 = Join-Path $runDir 'policy2.json'
    $rulesFile2 = Join-Path $runDir 'rules2.json'
    $ready2 = Join-Path $runDir 'ready2.txt'

    $policy2 = [ordered]@{
        Generation = $gen2
        Rules = @([ordered]@{
            Id = $ruleId2
            Priority = 1
            ExecutablePath = $clientPath
            IncludeChildren = $false
            Action = 'Proxy'
            ProxyId = $proxyId2
        })
        Proxies = @([ordered]@{
            Id = $proxyId2
            Name = 'Lab hold SOCKS5'
            Protocol = 'Socks5'
            Host = '127.0.0.1'
            Port = 21092
            HasCredentials = $false
        })
    }
    $policy2 | ConvertTo-Json -Depth 6 | Set-Content -Path $policyFile2 -Encoding utf8

    $mockHold = Start-Process -FilePath $probe -ArgumentList @('mock-socks-hold', '21092') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'mock2.out') `
        -RedirectStandardError (Join-Path $runDir 'mock2.err')
    $relay = Start-Process -FilePath $cli -ArgumentList @('relay', $policyFile2) -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'relay2.out') `
        -RedirectStandardError (Join-Path $runDir 'relay2.err')

    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $deadline) {
        $mockReady = (Test-Path (Join-Path $runDir 'mock2.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'mock2.out') -Pattern 'MOCK_READY' -Quiet)
        $relayReady = (Test-Path (Join-Path $runDir 'relay2.out')) -and
            [bool](Select-String -Path (Join-Path $runDir 'relay2.out') -Pattern 'Lab relay listening' -Quiet)
        if ($mockReady -and $relayReady) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not ($mockReady -and $relayReady)) { throw 'Mock socks hold or relay did not start.' }

    $relayProcess = Get-Process -Id $relay.Id -ErrorAction Stop
    $rules2 = [ordered]@{
        Generation = $gen2
        Rules = @([ordered]@{
            RuleId = $ruleId2
            ProxyId = $proxyId2
            Priority = 1
            RelayPid = $relay.Id
            RelayCreationTime = $relayProcess.StartTime.ToFileTimeUtc()
            RelayPort = 25080
            Mode = 'Proxy'
            ExecutablePath = $clientPath
            IncludeChildren = $false
        })
    }
    $rules2 | ConvertTo-Json -Depth 6 | Set-Content -Path $rulesFile2 -Encoding utf8
    & $cli driver-rules $rulesFile2
    if ($LASTEXITCODE -ne 0) { throw 'Applying kernel rules for subtest 2 failed.' }

    $proxyClient = Start-Process -FilePath $clientPath `
        -ArgumentList @('hold-client', 'socks', '198.51.100.10', '443', $ready2) -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'client2.out') `
        -RedirectStandardError (Join-Path $runDir 'client2.err')
    $deadline = (Get-Date).AddSeconds(15)
    $readyText2 = ''
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $ready2) {
            $readyText2 = (Get-Content $ready2 -Raw -ErrorAction SilentlyContinue)
            if ($readyText2 -match 'CONNECTED pid=(\d+) creation=(\d+)') { break }
        }
        Start-Sleep -Milliseconds 100
    }
    if ($readyText2 -notmatch 'CONNECTED pid=(\d+) creation=(\d+)') {
        throw 'Proxied hold client did not connect.'
    }
    $pid2 = [uint32]$Matches[1]
    $creation2 = [int64]$Matches[2]

    $gen3 = $gen2 + 1
    $blockConfig2 = [ordered]@{
        Generation = $gen3
        RuleId = $ruleId2
        ProxyId = [guid]::Empty
        TargetPid = $pid2
        RelayPid = 0
        TargetCreationTime = $creation2
        RelayCreationTime = 0
        RelayPort = 0
        Mode = 'Block'
        IncludeChildren = $false
    }
    $blockFile2 = Join-Path $runDir 'block2.json'
    $blockConfig2 | ConvertTo-Json -Depth 3 | Set-Content -Path $blockFile2 -Encoding utf8
    & $cli driver-config $blockFile2
    if ($LASTEXITCODE -ne 0) { throw 'Applying Block config for proxied flow failed.' }

    if (-not $proxyClient.WaitForExit(15000)) { throw 'Proxied hold client timed out waiting for abort.' }
    $proxyClient.WaitForExit()
    $client2Out = Get-Content (Join-Path $runDir 'client2.out') -Raw
    $client2Err = Get-Content (Join-Path $runDir 'client2.err') -Raw
    if (-not $client2Out.Contains('FLOW_ABORTED') -or $client2Err) {
        throw "Proxied flow abort failed. Out=$client2Out Err=$client2Err"
    }

    $status2 = & $cli driver-status
    if ($LASTEXITCODE -ne 0) { throw 'Cannot query driver status after subtest 2.' }
    if ($status2 -notmatch 'AbortedFlows=(\d+)') { throw "Unexpected status output: $status2" }
    $aborted2 = [uint64]$Matches[1]
    if ($aborted2 -le $aborted1) {
        throw "AbortedFlows did not increment in subtest 2. After1=$aborted1 After2=$aborted2"
    }

    Write-Host "FLOW_ABORT_PASS aborted_total=$($aborted2 - $aborted0) logs=$runDir"
}
finally {
    foreach ($process in @($directClient, $holdServer, $proxyClient, $relay, $mockHold)) {
        if ($null -ne $process -and -not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        }
    }
    & $cli driver-clear *> $null
}
