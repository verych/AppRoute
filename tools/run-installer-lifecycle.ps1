param([string]$TestRoot = 'C:\AppRoute\Work')

$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'APPROUTE-LAB') {
    throw 'This script is restricted to the AppRoute-Lab guest.'
}

$cliLab = Join-Path $TestRoot 'src\AppRoute.Cli\bin\Debug\net10.0-windows\AppRoute.Cli.exe'
$probe = Join-Path $TestRoot 'tests\AppRoute.LabProbe\bin\Debug\net10.0-windows\AppRoute.LabProbe.exe'
$pkgRoot = 'C:\AppRoute\PkgTest'
$releaseOut = Join-Path $TestRoot ('releases-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$runDir = Join-Path $TestRoot ('lifecycle-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $runDir -Force | Out-Null

function Stop-ServiceClean([string]$Name) {
    $s = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -ne $s -and $s.Status -ne 'Stopped') {
        & sc.exe stop $Name *> $null
        $dl = (Get-Date).AddSeconds(15)
        while ((Get-Date) -lt $dl) {
            if ((& sc.exe query $Name) | Select-String -Quiet 'STOPPED') { break }
            Start-Sleep -Milliseconds 150
        }
    }
}

$mockDoh = $null
$mockSocks = $null
$cert = $null

try {
    Stop-ServiceClean 'AppRouteLabService'
    Stop-ServiceClean 'AppRouteLab'

    # 1. Build 0.9.0 and 0.9.1 bundles in AppRoute-Lab.
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $TestRoot 'tools\build-release-bundle.ps1') `
        -TestRoot $TestRoot -Version '0.9.0' -OutputRoot $releaseOut
    if ($LASTEXITCODE -ne 0) { throw '0.9.0 bundle build failed.' }
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $TestRoot 'tools\build-release-bundle.ps1') `
        -TestRoot $TestRoot -Version '0.9.1' -OutputRoot $releaseOut
    if ($LASTEXITCODE -ne 0) { throw '0.9.1 bundle build failed.' }

    $zip090 = Join-Path $releaseOut 'AppRoute-0.9.0-win-x64.zip'
    $zip091 = Join-Path $releaseOut 'AppRoute-0.9.1-win-x64.zip'
    $ext090 = Join-Path $runDir 'pkg-090'
    $ext091 = Join-Path $runDir 'pkg-091'
    $extBad = Join-Path $runDir 'pkg-bad'
    Expand-Archive -Path $zip090 -DestinationPath $ext090 -Force
    Expand-Archive -Path $zip091 -DestinationPath $ext091 -Force
    Expand-Archive -Path $zip091 -DestinationPath $extBad -Force

    if (Test-Path $pkgRoot) { Remove-Item $pkgRoot -Recurse -Force }

    # 2. Clean install 0.9.0.
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $ext090 'Installer\Install-AppRoute.ps1') `
        -BundleDir $ext090 -InstallRoot $pkgRoot -DriverServiceName 'AppRouteLab' -ServiceName 'AppRouteLabService'
    if ($LASTEXITCODE -ne 0) { throw 'Clean install 0.9.0 failed.' }

    $instCli = Join-Path $pkgRoot 'Cli\AppRoute.Cli.exe'
    $instUi = Join-Path $pkgRoot 'UI\AppRoute.UI.exe'
    $v090 = Get-Content (Join-Path $pkgRoot 'version.json') -Raw | ConvertFrom-Json
    if ($v090.Version -ne '0.9.0') { throw "Expected installed version 0.9.0, got $($v090.Version)" }

    # Apply a policy in 0.9.0 to verify SQLite persistence across N -> N+1 upgrade.
    $polGen = [DateTime]::UtcNow.Ticks
    $proxyId = [guid]::NewGuid()
    $polFile = Join-Path $runDir 'policy.json'
    ([ordered]@{
        Generation = $polGen
        Rules = @(@{ Id = [guid]::NewGuid(); Priority = 1; ExecutablePath = $probe; IncludeChildren = $false; Action = 'Proxy'; ProxyId = $proxyId })
        Proxies = @(@{ Id = $proxyId; Name = 'Pkg Lifecycle Proxy'; Protocol = 'Socks5'; Host = '127.0.0.1'; Port = 21610; HasCredentials = $false })
    } | ConvertTo-Json -Depth 5) | Set-Content $polFile -Encoding utf8
    $null = & $instCli service-apply $polFile
    if ($LASTEXITCODE -ne 0) { throw 'service-apply failed on installed 0.9.0.' }

    # 3. Corrupted package rejection test (tamper 1 file in extBad without updating manifest.sha256.json).
    Add-Content -Path (Join-Path $extBad 'version.json') -Value ' '
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $badOut = (& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $extBad 'Installer\Install-AppRoute.ps1') `
        -BundleDir $extBad -InstallRoot $pkgRoot -DriverServiceName 'AppRouteLab' -ServiceName 'AppRouteLabService' 2>&1) -join "`n"
    $badExit = $LASTEXITCODE
    $ErrorActionPreference = $prev
    if ($badExit -eq 0 -or $badOut -notmatch 'SHA-256 mismatch|integrity failure') {
        throw "Corrupted package was not rejected cleanly: $badOut"
    }
    $still090 = (& $instCli service-status) -join "`n"
    if ($still090 -notmatch "PolicyGeneration=$polGen\b") {
        throw "Failed corrupted upgrade altered running 0.9.0 state: $still090"
    }

    # 4. Upgrade 0.9.0 -> 0.9.1 preserving SQLite policy generation.
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $ext091 'Installer\Install-AppRoute.ps1') `
        -BundleDir $ext091 -InstallRoot $pkgRoot -DriverServiceName 'AppRouteLab' -ServiceName 'AppRouteLabService'
    if ($LASTEXITCODE -ne 0) { throw 'Upgrade 0.9.0 -> 0.9.1 failed.' }
    $v091 = Get-Content (Join-Path $pkgRoot 'version.json') -Raw | ConvertFrom-Json
    if ($v091.Version -ne '0.9.1') { throw "Expected version 0.9.1 after upgrade, got $($v091.Version)" }
    $afterUpg = (& $instCli service-status) -join "`n"
    if ($afterUpg -notmatch "PolicyGeneration=$polGen\b" -or $afterUpg -notmatch 'State=Ready\b') {
        throw "Upgrade did not preserve policy generation $polGen : $afterUpg"
    }

    # Verify packaged UI launches against upgraded service.
    $uiSnap = Join-Path $runDir 'ui-pkg.json'
    $uiP = Start-Process -FilePath $instUi -ArgumentList @('--smoke-test', $uiSnap) -PassThru
    if (-not $uiP.WaitForExit(20000) -or $uiP.ExitCode -ne 0) { throw 'Packaged UI smoke test failed after upgrade.' }

    # 5. Repair test.
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $pkgRoot 'Installer\Repair-AppRoute.ps1') `
        -BundleDir $ext091 -InstallRoot $pkgRoot -DriverServiceName 'AppRouteLab' -ServiceName 'AppRouteLabService'
    if ($LASTEXITCODE -ne 0) { throw 'Repair failed.' }

    # 6. Enable GlobalSecureDns + simulate admin override (9.9.9.9), then Uninstall preserving 9.9.9.9.
    $cerTmp = Join-Path $runDir 'doh.cer'
    $cert = New-SelfSignedCertificate -DnsName 'doh.approute.lab' -CertStoreLocation 'Cert:\LocalMachine\My' `
        -KeyExportPolicy Exportable -HashAlgorithm SHA256 -NotAfter (Get-Date).AddDays(2)
    Export-Certificate -Cert $cert -FilePath $cerTmp -Force | Out-Null
    & certutil.exe -addstore -f Root $cerTmp | Out-Null
    $mockSocks = Start-Process -FilePath $probe -ArgumentList @('mock-socks-forward', '21610') -PassThru -WindowStyle Hidden
    $mockDoh = Start-Process -FilePath $probe -ArgumentList @('mock-doh', '21643', $cert.Thumbprint) -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 500
    $dnsCfg = Join-Path $runDir 'dns.json'
    ([ordered]@{
        Mode = 'GlobalSecureDns'; ProxyId = $proxyId
        DohEndpoint = @{ Host = 'doh.approute.lab'; Port = 21643; Path = '/dns-query'; BootstrapIp = '127.0.0.1' }
        SplitDnsRules = @(); ListenPort = 53; ApplyHostAdapterDns = $true; EnforceWfpPortGuard = $true
    } | ConvertTo-Json -Depth 5) | Set-Content $dnsCfg -Encoding utf8
    $null = & $instCli service-dns-set $dnsCfg
    & netsh.exe interface ipv4 set dnsservers name="Ethernet" source=static address=9.9.9.9 validate=no | Out-Null

    $unOut = (& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $pkgRoot 'Installer\Uninstall-AppRoute.ps1') `
        -InstallRoot $pkgRoot -DriverServiceName 'AppRouteLab' -ServiceName 'AppRouteLabService') -join "`n"
    if ($LASTEXITCODE -ne 0 -or $unOut -notmatch 'UNINSTALL_PASS' -or
        $unOut -notmatch 'conflicts=1' -or $unOut -notmatch 'PersistentGuardFilters=0\s+BootGuardFilters=0') {
        throw "Uninstall did not verify clean removal or DNS conflict preservation: $unOut"
    }
    $ethAfter = (& netsh.exe interface ipv4 show dnsservers name="Ethernet") -join "`n"
    if ($ethAfter -notmatch '9\.9\.9\.9') { throw "Uninstall overwrote admin DNS override 9.9.9.9: $ethAfter" }

    Write-Host "INSTALLER_LIFECYCLE_PASS version=0.9.0->0.9.1 root=$pkgRoot"
}
finally {
    $ErrorActionPreference = 'Continue'
    foreach ($p in @($mockDoh, $mockSocks)) {
        if ($null -ne $p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
    if ($null -ne $cert) {
        Get-ChildItem Cert:\LocalMachine\Root | Where-Object { $_.Thumbprint -eq $cert.Thumbprint } | Remove-Item -Force -ErrorAction SilentlyContinue
        Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Thumbprint -eq $cert.Thumbprint } | Remove-Item -Force -ErrorAction SilentlyContinue
    }
    & netsh.exe interface ipv4 set dnsservers name="Ethernet" source=dhcp *> $null
    & netsh.exe interface ipv6 set dnsservers name="Ethernet" source=dhcp *> $null

    # Restore standard laboratory services cleanly so AppRoute-Lab remains ready for regression runs.
    Stop-ServiceClean 'AppRouteLabService'
    Stop-ServiceClean 'AppRouteLab'
    if (Test-Path $cliLab) { & $cliLab recover-wfp *> $null }
    $labDriverBin = 'C:\AppRoute\Driver\AppRoute.Driver.sys'
    $labServiceExe = 'C:\AppRoute\Service\AppRoute.Service.exe'
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $TestRoot 'tools\install-test-driver.ps1') `
        -DriverPath (Join-Path $TestRoot 'src\AppRoute.Driver\x64\Debug\AppRoute.Driver.sys') *> $null
    & sc.exe query AppRouteLabService *> $null
    if ($LASTEXITCODE -ne 0) {
        & sc.exe create AppRouteLabService binPath= "`"$labServiceExe`"" start= demand depend= BFE obj= LocalSystem *> $null
    }
    else {
        & sc.exe config AppRouteLabService binPath= "`"$labServiceExe`"" start= demand depend= BFE obj= LocalSystem *> $null
    }
    if (Test-Path 'C:\AppRoute\Service\data') { Remove-Item 'C:\AppRoute\Service\data' -Recurse -Force -ErrorAction SilentlyContinue }
    if (Test-Path 'C:\AppRoute\Service\policy.json') { Remove-Item 'C:\AppRoute\Service\policy.json' -Force -ErrorAction SilentlyContinue }
}
