param(
    [Parameter(Mandatory = $true)][string]$BundleDir,
    [string]$InstallRoot = 'C:\Program Files\AppRoute',
    [string]$DriverServiceName = 'AppRouteLab',
    [string]$ServiceName = 'AppRouteLabService',
    [ValidateSet('Auto', 'Wintun', 'WfpDriver')][string]$Backend = 'Auto'
)

$ErrorActionPreference = 'Stop'
$installScript = Join-Path $PSScriptRoot 'Install-AppRoute.ps1'
if (-not (Test-Path -LiteralPath $installScript)) {
    throw "Missing Install-AppRoute.ps1 alongside Repair-AppRoute.ps1."
}
& powershell -NoProfile -ExecutionPolicy Bypass -File $installScript `
    -BundleDir $BundleDir -InstallRoot $InstallRoot -DriverServiceName $DriverServiceName -ServiceName $ServiceName -Backend $Backend
if ($LASTEXITCODE -ne 0) {
    throw "Repair-AppRoute failed with exit code $LASTEXITCODE"
}
Write-Host "REPAIR_PASS root=$InstallRoot"
