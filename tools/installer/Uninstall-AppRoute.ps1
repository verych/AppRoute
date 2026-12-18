param(
    [string]$InstallRoot = 'C:\Program Files\AppRoute',
    [string]$DriverServiceName = 'AppRouteLab',
    [string]$ServiceName = 'AppRouteLabService',
    [switch]$KeepData
)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Uninstall-AppRoute.ps1 requires Administrator privileges.'
}

$InstallRoot = [System.IO.Path]::GetFullPath($InstallRoot)
$cliExe = Join-Path $InstallRoot 'Cli\AppRoute.Cli.exe'
$dnsRestoreReport = 'Service not running or CLI missing; DNS restore skipped.'

Get-Process -Name 'AppRoute.UI' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -ne $svc -and $svc.Status -eq 'Running' -and (Test-Path -LiteralPath $cliExe)) {
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $restoreOut = (& $cliExe service-dns-restore 2>&1) -join "`n"
    $ErrorActionPreference = $prev
    $dnsRestoreReport = $restoreOut
}

foreach ($name in @($ServiceName, $DriverServiceName)) {
    $s = Get-Service -Name $name -ErrorAction SilentlyContinue
    if ($null -ne $s) {
        if ($s.Status -ne 'Stopped') {
            & sc.exe stop $name *> $null
            $dl = (Get-Date).AddSeconds(20)
            while ((Get-Date) -lt $dl) {
                if ((& sc.exe query $name) | Select-String -Quiet 'STOPPED') { break }
                Start-Sleep -Milliseconds 150
            }
        }
        & sc.exe delete $name | Out-Null
    }
}

$wfpReport = 'CLI missing; recover-wfp not run.'
if (Test-Path -LiteralPath $cliExe) {
    $removed = (& $cliExe recover-wfp) -join "`n"
    $remaining = (& $cliExe guard-status) -join "`n"
    $wfpReport = "$removed; $remaining"
}

& netsh.exe advfirewall firewall delete rule name="AppRoute Wintun Relay Inbound" *> $null

$shortcutPath = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'AppRoute.lnk'
if (Test-Path -LiteralPath $shortcutPath) {
    Remove-Item -LiteralPath $shortcutPath -Force -ErrorAction SilentlyContinue
}
Remove-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'AppRouteUI' -ErrorAction SilentlyContinue
& schtasks.exe /Delete /F /TN 'AppRouteUI' *> $null

if (Test-Path -LiteralPath $InstallRoot) {
    if ($KeepData) {
        Get-ChildItem -LiteralPath $InstallRoot -Force | Where-Object { $_.Name -ne 'Service' } | Remove-Item -Recurse -Force
        $svcDir = Join-Path $InstallRoot 'Service'
        if (Test-Path -LiteralPath $svcDir) {
            Get-ChildItem -LiteralPath $svcDir -Force | Where-Object { $_.Name -ne 'data' } | Remove-Item -Recurse -Force
        }
    }
    else {
        Remove-Item -LiteralPath $InstallRoot -Recurse -Force
    }
}

Write-Host "UNINSTALL_PASS dns='$dnsRestoreReport' wfp='$wfpReport' keepData=$KeepData"
