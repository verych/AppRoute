param(
    [Parameter(Mandatory = $true)][string]$BundleDir,
    [string]$InstallRoot = 'C:\Program Files\AppRoute',
    [string]$DriverServiceName = 'AppRouteLab',
    [string]$ServiceName = 'AppRouteLabService',
    [ValidateSet('Auto', 'Wintun', 'WfpDriver')][string]$Backend = 'Auto',
    [ValidateSet('demand', 'system')][string]$DriverStartType = 'demand',
    [ValidateSet('demand', 'auto')][string]$ServiceStartType = 'auto',
    [switch]$RegisterUiAutostart,
    [switch]$SkipCertTrust
)

$ErrorActionPreference = 'Stop'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Install-AppRoute.ps1 requires Administrator privileges.'
}
if (-not [Environment]::Is64BitOperatingSystem) {
    throw 'AppRoute requires Windows 11 x64.'
}
$bfe = Get-Service -Name 'BFE' -ErrorAction SilentlyContinue
if ($null -eq $bfe -or $bfe.Status -ne 'Running') {
    throw 'Base Filtering Engine (BFE) must be running before installing AppRoute.'
}

$BundleDir = [System.IO.Path]::GetFullPath($BundleDir)
$InstallRoot = [System.IO.Path]::GetFullPath($InstallRoot)
$manifestPath = Join-Path $BundleDir 'manifest.sha256.json'
$versionPath = Join-Path $BundleDir 'version.json'
if (-not (Test-Path $manifestPath) -or -not (Test-Path $versionPath)) {
    throw "Package is missing manifest.sha256.json or version.json in '$BundleDir'."
}

$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
$pkgVersion = Get-Content -LiteralPath $versionPath -Raw | ConvertFrom-Json
if ([int]$pkgVersion.AbiVersion -ne 1) {
    throw "Unsupported driver ABI version $($pkgVersion.AbiVersion); expected 1."
}

$resolvedBackend = $Backend
if ($resolvedBackend -eq 'Auto') {
    if ($null -ne $pkgVersion.DefaultBackend -and -not [string]::IsNullOrWhiteSpace($pkgVersion.DefaultBackend)) {
        $resolvedBackend = [string]$pkgVersion.DefaultBackend
    }
    elseif (Test-Path -LiteralPath (Join-Path $BundleDir 'Service\wintun.dll')) {
        $resolvedBackend = 'Wintun'
    }
    else {
        $resolvedBackend = 'WfpDriver'
    }
}

# Preflight integrity check BEFORE mutating any installed files or services.
foreach ($entry in $manifest.Files) {
    $filePath = Join-Path $BundleDir $entry.RelativePath
    if (-not (Test-Path -LiteralPath $filePath)) {
        throw "Package integrity failure: missing '$($entry.RelativePath)'."
    }
    $item = Get-Item -LiteralPath $filePath
    if ($item.Length -ne [long]$entry.Length) {
        throw "Package integrity failure: size mismatch on '$($entry.RelativePath)'."
    }
    $actualHash = (Get-FileHash -LiteralPath $filePath -Algorithm SHA256).Hash
    if ($actualHash -ne $entry.Sha256) {
        throw "Package integrity failure: SHA-256 mismatch on '$($entry.RelativePath)'."
    }
}

function Stop-ServiceAndWait([string]$Name) {
    $svc = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -ne $svc -and $svc.Status -ne 'Stopped') {
        & sc.exe stop $Name | Out-Null
        $dl = (Get-Date).AddSeconds(20)
        while ((Get-Date) -lt $dl) {
            if ((& sc.exe query $Name) | Select-String -Quiet 'STOPPED') { return }
            Start-Sleep -Milliseconds 150
        }
        throw "Timed out stopping service '$Name'."
    }
}

$backupDir = $null
$installedNew = $false

try {
    Get-Process -Name 'AppRoute.UI' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Stop-ServiceAndWait $ServiceName
    if ($resolvedBackend -eq 'WfpDriver') {
        Stop-ServiceAndWait $DriverServiceName
    }

    if (Test-Path -LiteralPath $InstallRoot) {
        $backupDir = Join-Path $env:TEMP ('approute-backup-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
        New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
        Copy-Item -Path (Join-Path $InstallRoot '*') -Destination $backupDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    foreach ($sub in @('Service', 'Service\data', 'UI', 'Cli', 'TestBench', 'Installer')) {
        New-Item -ItemType Directory -Path (Join-Path $InstallRoot $sub) -Force | Out-Null
    }
    if (Test-Path -LiteralPath (Join-Path $BundleDir 'Driver')) {
        New-Item -ItemType Directory -Path (Join-Path $InstallRoot 'Driver') -Force | Out-Null
    }

    # Restrict Service\data ACL to SYSTEM + Administrators.
    $dataDir = Join-Path $InstallRoot 'Service\data'
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $inherit = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
    $prop = [System.Security.AccessControl.PropagationFlags]::None
    $allow = [System.Security.AccessControl.AccessControlType]::Allow
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule((New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')), 'FullControl', $inherit, $prop, $allow)))
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule((New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')), 'FullControl', $inherit, $prop, $allow)))
    Set-Acl -LiteralPath $dataDir -AclObject $acl

    # Deploy binaries while preserving existing Service\data (SQLite DB and DPAPI secrets).
    foreach ($dirName in @('Driver', 'UI', 'Cli', 'TestBench', 'Installer')) {
        $src = Join-Path $BundleDir $dirName
        if (Test-Path $src) {
            Copy-Item -Path (Join-Path $src '*') -Destination (Join-Path $InstallRoot $dirName) -Recurse -Force
        }
    }
    $serviceSrc = Join-Path $BundleDir 'Service'
    Get-ChildItem -LiteralPath $serviceSrc -Force | Where-Object { $_.Name -ne 'data' } | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $InstallRoot 'Service') -Recurse -Force
    }
    Copy-Item -LiteralPath $versionPath -Destination (Join-Path $InstallRoot 'version.json') -Force
    Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $InstallRoot 'manifest.sha256.json') -Force
    $installedNew = $true

    $backendFlag = 'wintun'
    if ($resolvedBackend -eq 'WfpDriver') {
        $backendFlag = 'wfp'
        $cerFile = Join-Path $BundleDir 'AppRoute-Lab-Test-Driver.cer'
        if (-not $SkipCertTrust -and (Test-Path -LiteralPath $cerFile)) {
            & certutil.exe -addstore -f Root $cerFile | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'Failed to trust test root certificate.' }
            & certutil.exe -addstore -f TrustedPublisher $cerFile | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'Failed to trust test publisher certificate.' }
        }

        $driverBin = Join-Path $InstallRoot 'Driver\AppRoute.Driver.sys'
        $sig = Get-AuthenticodeSignature -LiteralPath $driverBin
        if ($sig.Status -ne 'Valid') {
            throw "Driver Authenticode verification failed: $($sig.Status) ($($sig.StatusMessage))"
        }

        & sc.exe query $DriverServiceName *> $null
        if ($LASTEXITCODE -ne 0) {
            & sc.exe create $DriverServiceName type= kernel start= $DriverStartType binPath= $driverBin | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Failed to register driver service '$DriverServiceName'." }
        }
        else {
            & sc.exe config $DriverServiceName binPath= $driverBin start= $DriverStartType | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Failed to update driver service '$DriverServiceName'." }
        }

        & sc.exe start $DriverServiceName | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Failed to start driver service '$DriverServiceName'." }
    }
    else {
        $wintunBin = Join-Path $InstallRoot 'Service\wintun.dll'
        if (-not (Test-Path -LiteralPath $wintunBin)) {
            throw "Wintun backend requires '$wintunBin'."
        }
        $sig = Get-AuthenticodeSignature -LiteralPath $wintunBin
        if ($sig.Status -ne 'Valid') {
            throw "Wintun Authenticode verification failed: $($sig.Status) ($($sig.StatusMessage))"
        }
    }

    Set-Content -LiteralPath (Join-Path $InstallRoot 'Service\backend.txt') -Value $backendFlag -Encoding ascii

    $serviceExe = Join-Path $InstallRoot 'Service\AppRoute.Service.exe'
    $serviceBinPath = "`"$serviceExe`" --backend $backendFlag"
    & sc.exe query $ServiceName *> $null
    if ($LASTEXITCODE -ne 0) {
        & sc.exe create $ServiceName binPath= $serviceBinPath start= $ServiceStartType depend= BFE obj= LocalSystem | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Failed to register Windows Service '$ServiceName'." }
    }
    else {
        & sc.exe config $ServiceName binPath= $serviceBinPath start= $ServiceStartType depend= BFE obj= LocalSystem | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Failed to update Windows Service '$ServiceName'." }
    }

    & sc.exe start $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed to start Windows Service '$ServiceName'." }

    $cliExe = Join-Path $InstallRoot 'Cli\AppRoute.Cli.exe'
    $dl = (Get-Date).AddSeconds(25)
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $ready = $false
    $lastStatus = ''
    while ((Get-Date) -lt $dl) {
        $st = & $cliExe service-status 2>$null
        $lastStatus = ($st -join "`n")
        if ($LASTEXITCODE -eq 0 -and $lastStatus -match 'State=Ready\b|State=FailClosed\b' -and $lastStatus -match "Backend=$resolvedBackend\b") {
            $ready = $true
            break
        }
        Start-Sleep -Milliseconds 150
    }
    $ErrorActionPreference = $prev
    if (-not $ready) {
        throw "AppRoute service did not respond with Backend=$resolvedBackend via IPC after installation. Last status: $lastStatus"
    }

    # Create Start Menu shortcut for AppRoute UI and optional tray autostart.
    $uiExe = Join-Path $InstallRoot 'UI\AppRoute.UI.exe'
    if (Test-Path -LiteralPath $uiExe) {
        try {
            $shortcutPath = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'AppRoute.lnk'
            $wsh = New-Object -ComObject WScript.Shell
            $sc = $wsh.CreateShortcut($shortcutPath)
            $sc.TargetPath = $uiExe
            $sc.WorkingDirectory = (Join-Path $InstallRoot 'UI')
            $sc.Description = 'AppRoute Per-App Proxy Manager'
            $sc.Save()
        }
        catch {
            Write-Warning "Could not create Start Menu shortcut: $($_.Exception.Message)"
        }
        if ($RegisterUiAutostart) {
            # Remove legacy HKLM Run value (Windows skips requireAdministrator binaries in Run under UAC).
            Remove-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'AppRouteUI' -ErrorAction SilentlyContinue
            try {
                & schtasks.exe /Create /F /TN 'AppRouteUI' /SC ONLOGON /RL HIGHEST /TR "`"$uiExe`" --minimized" | Out-Null
            }
            catch {
                Write-Warning "Could not register elevated tray autostart task: $($_.Exception.Message)"
            }
        }
    }

    Write-Host "INSTALL_PASS version=$($pkgVersion.Version) backend=$resolvedBackend root=$InstallRoot"
}
catch {
    $err = $_
    if ($installedNew -and $null -ne $backupDir -and (Test-Path -LiteralPath $backupDir)) {
        Write-Warning "Install failed ($($err.Exception.Message)); rolling back to backup '$backupDir'..."
        try {
            $ErrorActionPreference = 'Continue'
            Stop-ServiceAndWait $ServiceName
            if ($resolvedBackend -eq 'WfpDriver') { Stop-ServiceAndWait $DriverServiceName }
            Copy-Item -Path (Join-Path $backupDir '*') -Destination $InstallRoot -Recurse -Force -ErrorAction SilentlyContinue
            $oldDriver = Join-Path $InstallRoot 'Driver\AppRoute.Driver.sys'
            $oldService = Join-Path $InstallRoot 'Service\AppRoute.Service.exe'
            $oldBackendFile = Join-Path $InstallRoot 'Service\backend.txt'
            $oldFlag = if (Test-Path $oldBackendFile) { (Get-Content -LiteralPath $oldBackendFile -Raw).Trim() } else { 'wfp' }
            if ($oldFlag -eq 'wfp' -and (Test-Path $oldDriver)) {
                & sc.exe config $DriverServiceName binPath= $oldDriver *> $null
                & sc.exe start $DriverServiceName *> $null
            }
            if (Test-Path $oldService) {
                & sc.exe config $ServiceName binPath= "`"$oldService`" --backend $oldFlag" *> $null
                & sc.exe start $ServiceName *> $null
            }
        }
        catch {
            Write-Warning "Rollback encountered an error: $($_.Exception.Message)"
        }
    }
    throw $err
}
finally {
    if ($null -ne $backupDir -and (Test-Path -LiteralPath $backupDir)) {
        Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
