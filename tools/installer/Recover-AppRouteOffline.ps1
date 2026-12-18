param(
    [Parameter(Mandatory = $true)][string]$CliPath,
    [string]$DriverServiceName = 'AppRouteLab',
    [string]$ServiceName = 'AppRouteLabService',
    [switch]$ResetAdapterDnsToDhcp
)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Recover-AppRouteOffline.ps1 requires Administrator privileges.'
}
if (-not (Test-Path -LiteralPath $CliPath)) {
    throw "AppRoute.Cli.exe not found at '$CliPath'."
}

foreach ($name in @($ServiceName, $DriverServiceName)) {
    $s = Get-Service -Name $name -ErrorAction SilentlyContinue
    if ($null -ne $s -and $s.Status -ne 'Stopped') {
        & sc.exe stop $name *> $null
        $dl = (Get-Date).AddSeconds(15)
        while ((Get-Date) -lt $dl) {
            if ((& sc.exe query $name) | Select-String -Quiet 'STOPPED') { break }
            Start-Sleep -Milliseconds 150
        }
    }
}

$prev = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
$wfpOut = (& $CliPath recover-wfp) -join "`n"
$statusOut = (& $CliPath guard-status) -join "`n"
$ErrorActionPreference = $prev
& netsh.exe advfirewall firewall delete rule name="AppRoute Wintun Relay Inbound" *> $null

if ($ResetAdapterDnsToDhcp) {
    Get-NetAdapter | Where-Object { $_.Status -eq 'Up' -and $_.InterfaceDescription -notmatch 'Loopback' } | ForEach-Object {
        & netsh.exe interface ipv4 set dnsservers name="$($_.Name)" source=dhcp *> $null
        & netsh.exe interface ipv6 set dnsservers name="$($_.Name)" source=dhcp *> $null
    }
}

Write-Host "OFFLINE_RECOVERY_PASS $wfpOut $statusOut dnsReset=$ResetAdapterDnsToDhcp"
