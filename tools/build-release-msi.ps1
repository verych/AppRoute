param(
    [string]$TestRoot = 'C:\AppRoute\Work',
    [string]$Version = '1.0.0',
    [string]$BundleDir = '',
    [string]$OutputRoot = 'C:\AppRoute\Releases'
)

$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'APPROUTE-LAB') {
    throw 'MSI build is restricted to AppRoute-Lab.'
}

if ([string]::IsNullOrWhiteSpace($BundleDir)) {
    $BundleDir = Join-Path $OutputRoot ("AppRoute-$Version-win-x64")
}
if (-not (Test-Path -LiteralPath $BundleDir)) {
    throw "Release bundle directory not found: '$BundleDir'. Run tools/build-release-bundle.ps1 first."
}

# Stage bundle copy so we can add Service\backend.txt without mutating original zip-verified bundle folder
$stageDir = Join-Path $TestRoot ("msi-stage-$Version")
if (Test-Path -LiteralPath $stageDir) {
    Remove-Item -LiteralPath $stageDir -Recurse -Force
}
Copy-Item -LiteralPath $BundleDir -Destination $stageDir -Recurse -Force
Set-Content -LiteralPath (Join-Path $stageDir 'Service\backend.txt') -Value 'wintun' -Encoding ascii

# Verify wintun.dll Authenticode signature before packaging
$wintunPath = Join-Path $stageDir 'Service\wintun.dll'
if (-not (Test-Path -LiteralPath $wintunPath)) {
    throw "WHQL-signed wintun.dll missing from staged bundle '$wintunPath'."
}
$sig = Get-AuthenticodeSignature -LiteralPath $wintunPath
if ($sig.Status -ne 'Valid') {
    throw "Wintun Authenticode verification failed: $($sig.Status) ($($sig.StatusMessage))"
}

# Generate branding assets if missing
$assetsDir = Join-Path $TestRoot 'src\AppRoute.Installer\Assets'
$genScript = Join-Path $TestRoot 'tools\generate-msi-assets.ps1'
if (-not (Test-Path -LiteralPath (Join-Path $assetsDir 'AppRoute.ico'))) {
    & powershell -NoProfile -ExecutionPolicy Bypass -File $genScript -OutputDir $assetsDir -Version $Version
    if ($LASTEXITCODE -ne 0) { throw "Asset generation failed with exit code $LASTEXITCODE" }
}

$wixProj = Join-Path $TestRoot 'src\AppRoute.Installer\AppRoute.Installer.wixproj'
& dotnet build $wixProj -c Release -p:AppVersion=$Version -p:BundleDir=$stageDir --nologo
if ($LASTEXITCODE -ne 0) {
    throw "WiX MSI build failed with exit code $LASTEXITCODE"
}

$builtMsi = Join-Path $TestRoot ("src\AppRoute.Installer\bin\x64\Release\AppRoute-$Version-win-x64.msi")
if (-not (Test-Path -LiteralPath $builtMsi)) {
    $builtMsi = Get-ChildItem -Path (Join-Path $TestRoot 'src\AppRoute.Installer\bin') -Filter "AppRoute-$Version-win-x64.msi" -Recurse | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $builtMsi -or -not (Test-Path -LiteralPath $builtMsi)) {
    throw "Built MSI not found under src\AppRoute.Installer\bin."
}

New-Item -ItemType Directory -Path $OutputRoot -Force | Out-Null
$outMsi = Join-Path $OutputRoot ("AppRoute-$Version-win-x64.msi")
Copy-Item -LiteralPath $builtMsi -Destination $outMsi -Force
$hash = (Get-FileHash -LiteralPath $outMsi -Algorithm SHA256).Hash
$size = (Get-Item -LiteralPath $outMsi).Length
Write-Host "MSI_READY version=$Version path=$outMsi size=$size sha256=$hash"
