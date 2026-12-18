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

$runDir = Join-Path $TestRoot ('dns-protection-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null

$serviceDataDir = 'C:\AppRoute\Service\data'
$policyPath = 'C:\AppRoute\Service\policy.json'
$cert = $null
$cerFile = Join-Path $runDir 'doh-test.cer'
$mockSocks = $null
$mockDoh = $null
$mockSplit = $null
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

    # 1. Create and trust temporary DoH TLS certificate.
    $cert = New-SelfSignedCertificate -DnsName 'doh.approute.lab' -CertStoreLocation 'Cert:\LocalMachine\My' `
        -KeyExportPolicy Exportable -HashAlgorithm SHA256 -NotAfter (Get-Date).AddDays(2)
    Export-Certificate -Cert $cert -FilePath $cerFile -Force | Out-Null
    & certutil.exe -addstore -f Root $cerFile | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not trust temporary DoH certificate.' }

    # 2. Start mock SOCKS5 forwarder, mock DoH server, and mock split DNS server.
    $mockSocks = Start-Process -FilePath $probe -ArgumentList @('mock-socks-forward', '21110') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'socks.out') `
        -RedirectStandardError (Join-Path $runDir 'socks.err')
    $mockDoh = Start-Process -FilePath $probe -ArgumentList @('mock-doh', '21443', $cert.Thumbprint) -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'doh.out') `
        -RedirectStandardError (Join-Path $runDir 'doh.err')
    $mockSplit = Start-Process -FilePath $probe -ArgumentList @('mock-split-dns', '21053') -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runDir 'split.out') `
        -RedirectStandardError (Join-Path $runDir 'split.err')

    $dl = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $dl) {
        $r1 = (Test-Path (Join-Path $runDir 'socks.out')) -and [bool](Select-String -Path (Join-Path $runDir 'socks.out') -Pattern 'MOCK_READY' -Quiet)
        $r2 = (Test-Path (Join-Path $runDir 'doh.out')) -and [bool](Select-String -Path (Join-Path $runDir 'doh.out') -Pattern 'MOCK_DOH_READY' -Quiet)
        $r3 = (Test-Path (Join-Path $runDir 'split.out')) -and [bool](Select-String -Path (Join-Path $runDir 'split.out') -Pattern 'MOCK_SPLIT_READY' -Quiet)
        if ($r1 -and $r2 -and $r3) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not ($r1 -and $r2 -and $r3)) { throw 'One or more mock DNS/SOCKS servers did not start.' }

    # 3. Start AppRouteLabService with proxy policy, then enable GlobalSecureDns.
    $gen = [DateTime]::UtcNow.Ticks
    $proxyId = [guid]::NewGuid()
    $policy = [ordered]@{
        Generation = $gen
        Rules = @([ordered]@{
            Id = [guid]::NewGuid(); Priority = 1; ExecutablePath = (Join-Path $env:SystemRoot 'System32\notepad.exe'); IncludeChildren = $false;
            Action = 'Proxy'; ProxyId = $proxyId
        })
        Proxies = @([ordered]@{
            Id = $proxyId; Name = 'Lab DoH SOCKS5'; Protocol = 'Socks5';
            Host = '127.0.0.1'; Port = 21110; HasCredentials = $false
        })
    }
    $policy | ConvertTo-Json -Depth 6 | Set-Content -Path $policyPath -Encoding utf8

    & sc.exe start AppRouteLabService | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'AppRouteLabService failed to start.' }
    $serviceStarted = $true
    $null = Wait-ServiceReady $gen

    $dnsConfigFile = Join-Path $runDir 'dns-global.json'
    $dnsConfig = [ordered]@{
        Mode = 'GlobalSecureDns'
        ProxyId = $proxyId
        DohEndpoint = [ordered]@{
            Host = 'doh.approute.lab'
            Port = 21443
            Path = '/dns-query'
            BootstrapIp = '127.0.0.1'
        }
        SplitDnsRules = @([ordered]@{
            Suffix = 'corp.local'
            ResolverIp = '127.0.0.1'
            ResolverPort = 21053
        })
        ListenPort = 53
        ApplyHostAdapterDns = $true
        EnforceWfpPortGuard = $true
    }
    $dnsConfig | ConvertTo-Json -Depth 6 | Set-Content -Path $dnsConfigFile -Encoding utf8
    $setOut = & $cli service-dns-set $dnsConfigFile
    if ($LASTEXITCODE -ne 0 -or ($setOut -join "`n") -notmatch 'mode=GlobalSecureDns\s+running=True\s+guards=8') {
        throw "Enabling GlobalSecureDns failed: $setOut"
    }

    $svcSt = & $cli service-status
    if ($svcSt -notmatch 'DnsMode=GlobalSecureDns\b') {
        throw "Service status did not report GlobalSecureDns: $svcSt"
    }

    # 4. External DNS ports 53/853 must be blocked (AccessDenied), while loopback works.
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $leakUdp = & $cli dns-query '8.8.8.8' '53' 'leak.example' 'A' 'udp' 2>&1
    $leakUdpExit = $LASTEXITCODE
    $leakTcp = & $cli dns-query '8.8.8.8' '53' 'leak.example' 'A' 'tcp' 2>&1
    $leakTcpExit = $LASTEXITCODE
    $ErrorActionPreference = $prev
    $udpOut = $leakUdp -join "`n"
    $tcpOut = $leakTcp -join "`n"
    if ($leakUdpExit -eq 0 -or $leakTcpExit -eq 0 -or
        ($udpOut -match 'DNS_REPLY') -or
        ($udpOut -notmatch 'OperationCanceledException|forbidden by its access permissions|AccessDenied') -or
        ($tcpOut -notmatch 'forbidden by its access permissions|AccessDenied')) {
        throw "External port 53 was not blocked by WFP DNS guard. UDP='$udpOut' TCP='$tcpOut'"
    }

    try {
        $dotClient = New-Object System.Net.Sockets.TcpClient
        $dotClient.Connect('8.8.8.8', 853)
        $dotClient.Close()
        throw 'External port 853 was not blocked by WFP DNS guard!'
    }
    catch [System.Net.Sockets.SocketException] {
        if ($_.Exception.SocketErrorCode -ne [System.Net.Sockets.SocketError]::AccessDenied) {
            throw "Unexpected socket error on 853: $($_.Exception.SocketErrorCode)"
        }
    }

    # 5. DoH query over SOCKS5 + cache hit.
    $q1 = & $cli dns-query '127.0.0.1' '53' 'public.example' 'A' 'udp'
    if ($LASTEXITCODE -ne 0 -or $q1 -ne 'DNS_REPLY rcode=0 truncated=0 answers=203.0.113.42') {
        throw "DoH query 1 failed: $q1"
    }
    $q2 = & $cli dns-query '127.0.0.1' '53' 'public.example' 'A' 'udp'
    if ($LASTEXITCODE -ne 0 -or $q2 -ne 'DNS_REPLY rcode=0 truncated=0 answers=203.0.113.42') {
        throw "DoH cached query failed: $q2"
    }

    # 6. UDP truncation (TC=1) and TCP fallback for large TXT.
    $qLargeUdp = & $cli dns-query '127.0.0.1' '53' 'large.example' 'TXT' 'udp'
    if ($LASTEXITCODE -ne 0 -or $qLargeUdp -notmatch 'rcode=0 truncated=1') {
        throw "Large UDP query was not truncated: $qLargeUdp"
    }
    $qLargeTcp = & $cli dns-query '127.0.0.1' '53' 'large.example' 'TXT' 'tcp'
    if ($LASTEXITCODE -ne 0 -or $qLargeTcp -notmatch 'rcode=0 truncated=0 answers=A{650}') {
        throw "Large TCP query failed: $qLargeTcp"
    }

    # 7. Split DNS resolves corp.local directly and NEVER falls back to DoH on failure.
    $qSplit = & $cli dns-query '127.0.0.1' '53' 'app.corp.local' 'A' 'udp'
    if ($LASTEXITCODE -ne 0 -or $qSplit -ne 'DNS_REPLY rcode=0 truncated=0 answers=10.99.0.5') {
        throw "Split DNS query failed: $qSplit"
    }
    Stop-Process -Id $mockSplit.Id -Force
    $mockSplit.WaitForExit()
    $qSplitFail = & $cli dns-query '127.0.0.1' '53' 'fail.corp.local' 'A' 'udp'
    if ($LASTEXITCODE -ne 0 -or $qSplitFail -notmatch 'DNS_REPLY rcode=2') {
        throw "Failed split DNS did not return SERVFAIL: $qSplitFail"
    }

    $dnsStats = & $cli service-dns-status
    $statsText = $dnsStats -join "`n"
    $getMetric = {
        param([string]$name)
        if ($statsText -match "(?<!\w)$name=(\d+)") { return [int]$Matches[1] }
        throw "Missing metric $name in DNS stats: $statsText"
    }
    if ((& $getMetric 'CacheHits') -lt 2 -or
        (& $getMetric 'DohQueries') -lt 2 -or
        (& $getMetric 'SplitDnsQueries') -lt 2 -or
        (& $getMetric 'TruncatedUdpReplies') -lt 1 -or
        (& $getMetric 'TcpQueries') -lt 1) {
        throw "Unexpected DNS stats: $statsText"
    }

    # 8. Scenario A12: Ethernet DNS is 127.0.0.1; simulate admin changing IPv4 DNS to 9.9.9.9, then disable.
    $ethBefore = (& netsh.exe interface ipv4 show dnsservers name="Ethernet") -join "`n"
    if ($ethBefore -notmatch '127\.0\.0\.1') {
        throw "Expected 127.0.0.1 on Ethernet while GlobalSecureDns is active: $ethBefore"
    }
    & netsh.exe interface ipv4 set dnsservers name="Ethernet" source=static address=9.9.9.9 validate=no | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Failed to simulate admin DNS override on Ethernet.' }

    $dnsSystemFile = Join-Path $runDir 'dns-system.json'
    ([ordered]@{ Mode = 'SystemDns' }) | ConvertTo-Json | Set-Content -Path $dnsSystemFile -Encoding utf8
    $restoreOut = (& $cli service-dns-set $dnsSystemFile) -join "`n"
    if ($LASTEXITCODE -ne 0 -or $restoreOut -notmatch 'mode=SystemDns\s+running=False\s+guards=0' -or
        $restoreOut -notmatch 'conflicts=1' -or $restoreOut -notmatch 'actual=9\.9\.9\.9') {
        throw "Compare-and-restore did not report conflict properly: $restoreOut"
    }

    $ethAfter = (& netsh.exe interface ipv4 show dnsservers name="Ethernet") -join "`n"
    if ($ethAfter -notmatch '9\.9\.9\.9') {
        throw "Admin DNS override 9.9.9.9 was overwritten on restore: $ethAfter"
    }

    $dohLog = Get-Content (Join-Path $runDir 'doh.out') -Raw
    if ($dohLog.Contains('fail.corp.local')) {
        throw 'Split DNS failure leaked to DoH server!'
    }

    Write-Host "DNS_PROTECTION_PASS stats='$dnsStats' logs=$runDir"
}
finally {
    $ErrorActionPreference = 'Continue'
    foreach ($p in @($mockSocks, $mockDoh, $mockSplit)) {
        if ($null -ne $p -and -not $p.HasExited) {
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        }
    }
    if ($serviceStarted) {
        & sc.exe stop AppRouteLabService *> $null
        $dl = (Get-Date).AddSeconds(15)
        while ((Get-Date) -lt $dl) {
            if ((& sc.exe query AppRouteLabService) | Select-String -Quiet 'STOPPED') { break }
            Start-Sleep -Milliseconds 100
        }
    }
    & netsh.exe interface ipv4 set dnsservers name="Ethernet" source=dhcp *> $null
    & netsh.exe interface ipv6 set dnsservers name="Ethernet" source=dhcp *> $null
    if ($null -ne $cert) {
        Get-ChildItem Cert:\LocalMachine\Root | Where-Object { $_.Thumbprint -eq $cert.Thumbprint } | Remove-Item -Force -ErrorAction SilentlyContinue
        Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Thumbprint -eq $cert.Thumbprint } | Remove-Item -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path $serviceDataDir) { Remove-Item $serviceDataDir -Recurse -Force -ErrorAction SilentlyContinue }
    & $cli driver-clear *> $null
    & $cli recover-wfp *> $null
}
