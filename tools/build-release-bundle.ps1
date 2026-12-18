param(
    [string]$TestRoot = 'C:\AppRoute\Work',
    [string]$Version = '1.0.0',
    [string]$OutputRoot = 'C:\AppRoute\Releases',
    [ValidateSet('Wintun', 'Dual', 'WfpDriver')][string]$Backend = 'Wintun'
)

$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'APPROUTE-LAB') {
    throw 'Bundle build is restricted to AppRoute-Lab.'
}

$bundleDir = Join-Path $OutputRoot ("AppRoute-$Version-win-x64")
$zipPath = "$bundleDir.zip"
if (Test-Path $bundleDir) { Remove-Item $bundleDir -Recurse -Force }
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
foreach ($sub in @('Service', 'UI', 'Cli', 'TestBench', 'Installer')) {
    New-Item -ItemType Directory -Path (Join-Path $bundleDir $sub) -Force | Out-Null
}

$includeWfp = $Backend -in @('Dual', 'WfpDriver')
$includeWintun = $Backend -in @('Wintun', 'Dual')

# 1. Optional custom WFP kernel driver (only for Dual / WfpDriver laboratory bundles).
if ($includeWfp) {
    New-Item -ItemType Directory -Path (Join-Path $bundleDir 'Driver') -Force | Out-Null
    $msbuild = 'C:\AppRoute\Toolchain\VS2022\MSBuild\Current\Bin\MSBuild.exe'
    $signTool = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\signtool.exe'
    $cerFile = 'C:\AppRoute\Toolchain\AppRoute-Lab-Test-Driver.cer'
    if (-not (Test-Path $msbuild) -or -not (Test-Path $signTool)) {
        throw 'VS2022 MSBuild or Windows SDK SignTool missing.'
    }

    $drvProj = Join-Path $TestRoot 'src\AppRoute.Driver\AppRoute.Driver.vcxproj'
    & $msbuild $drvProj /p:Configuration=Release /p:Platform=x64 /t:Build /nologo /v:m
    if ($LASTEXITCODE -ne 0) { throw "Release driver build failed with $LASTEXITCODE" }
    $drvSrc = Join-Path $TestRoot 'src\AppRoute.Driver\x64\Release\AppRoute.Driver.sys'
    $drvDst = Join-Path $bundleDir 'Driver\AppRoute.Driver.sys'
    Copy-Item -LiteralPath $drvSrc -Destination $drvDst -Force

    $cert = Get-ChildItem Cert:\LocalMachine\My |
        Where-Object { $_.Subject -eq 'CN=AppRoute Lab Test Driver' -and $_.NotAfter -gt (Get-Date).AddDays(7) } |
        Select-Object -First 1
    if ($null -eq $cert) {
        $cert = New-SelfSignedCertificate -Type CodeSigningCert `
            -Subject 'CN=AppRoute Lab Test Driver' -CertStoreLocation Cert:\LocalMachine\My `
            -KeyUsage DigitalSignature -KeyExportPolicy NonExportable -KeyLength 2048 `
            -HashAlgorithm SHA256 -NotAfter (Get-Date).AddYears(1)
    }
    Export-Certificate -Cert $cert -FilePath $cerFile -Force | Out-Null
    & $signTool sign /fd SHA256 /sha1 $cert.Thumbprint /sm /s My $drvDst | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Release driver test-signing failed.' }
    Copy-Item -LiteralPath $cerFile -Destination (Join-Path $bundleDir 'AppRoute-Lab-Test-Driver.cer') -Force
}

# 2. Publish Release managed components (strictly win-x64 framework-dependent).
# Keep FileVersion strictly > 1.0.0.0 (legacy 0.9.0-0.9.6 builds used default 1.0.0.0) so Windows Installer never treats an upgrade as older.
$verParts = $Version.Split('.')
$vMaj = if ($verParts.Length -ge 1) { [int]$verParts[0] } else { 0 }
$vMin = if ($verParts.Length -ge 2) { [int]$verParts[1] } else { 0 }
$vPat = if ($verParts.Length -ge 3) { [int]$verParts[2] } else { 0 }
$monoBuild = ($vMaj * 1000) + ($vMin * 10) + $vPat
$nowUtc = (Get-Date).ToUniversalTime()
$buildRev = [int]((($nowUtc.DayOfYear * 1440) + ($nowUtc.Hour * 60) + $nowUtc.Minute) % 65534) + 1
$fileVer = "1.0.$monoBuild.$buildRev"
$pubArgs = @(
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained', 'false',
    "-p:Version=$Version",
    "-p:AssemblyVersion=1.0.$monoBuild.0",
    "-p:FileVersion=$fileVer",
    '-p:DebugType=None',
    '-p:DebugSymbols=false',
    '--nologo'
)

& dotnet publish (Join-Path $TestRoot 'src\AppRoute.Service\AppRoute.Service.csproj') @pubArgs -o (Join-Path $bundleDir 'Service') | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Service Release publish failed.' }
& dotnet publish (Join-Path $TestRoot 'src\AppRoute.UI\AppRoute.UI.csproj') @pubArgs -o (Join-Path $bundleDir 'UI') | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'UI Release publish failed.' }
& dotnet publish (Join-Path $TestRoot 'src\AppRoute.Cli\AppRoute.Cli.csproj') @pubArgs -o (Join-Path $bundleDir 'Cli') | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'CLI Release publish failed.' }
& dotnet publish (Join-Path $TestRoot 'test application\AppRouteTestApp.csproj') @pubArgs -o (Join-Path $bundleDir 'TestBench') | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'TestBench Release publish failed.' }

$wintunDst = Join-Path $bundleDir 'Service\wintun.dll'
if ($includeWintun) {
    if (-not (Test-Path -LiteralPath $wintunDst)) {
        $wintunSrc = Join-Path $TestRoot 'third_party\wintun\amd64\wintun.dll'
        if (-not (Test-Path -LiteralPath $wintunSrc)) {
            throw "WHQL-signed wintun.dll not found at '$wintunSrc'."
        }
        Copy-Item -LiteralPath $wintunSrc -Destination $wintunDst -Force
    }
    $sig = Get-AuthenticodeSignature -LiteralPath $wintunDst
    if ($sig.Status -ne 'Valid') {
        throw "Wintun Authenticode verification failed: $($sig.Status) ($($sig.StatusMessage))"
    }
}
elseif (Test-Path -LiteralPath $wintunDst) {
    Remove-Item -LiteralPath $wintunDst -Force
}

# 3. Include installer/recovery scripts and generate metadata + SHA-256 manifest.
Copy-Item -Path (Join-Path $TestRoot 'tools\installer\*.ps1') -Destination (Join-Path $bundleDir 'Installer') -Force

$defaultBackend = if ($Backend -eq 'WfpDriver') { 'WfpDriver' } else { 'Wintun' }
$signingKind = switch ($Backend) {
    'Wintun' { 'MicrosoftWhqlWintun' }
    'Dual' { 'MicrosoftWhqlWintun+LabTestWfp' }
    default { 'LabTestSigned' }
}

$versionInfo = [ordered]@{
    Version = $Version
    AbiVersion = 1
    DbSchemaVersion = 3
    Runtime = 'net10.0-windows'
    Platform = 'win-x64'
    BuiltUtc = (Get-Date).ToUniversalTime().ToString('o')
    DefaultBackend = $defaultBackend
    SupportedBackends = @($(if ($includeWintun) { 'Wintun' }), $(if ($includeWfp) { 'WfpDriver' })) | Where-Object { $_ }
    Signing = $signingKind
}
$versionInfo | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $bundleDir 'version.json') -Encoding utf8

$files = Get-ChildItem -LiteralPath $bundleDir -Recurse -File |
    Where-Object { $_.Name -ne 'manifest.sha256.json' } |
    Sort-Object FullName |
    ForEach-Object {
        $rel = $_.FullName.Substring($bundleDir.Length + 1)
        [ordered]@{
            RelativePath = $rel
            Length = $_.Length
            Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        }
    }

[ordered]@{
    Version = $Version
    Files = $files
} | ConvertTo-Json -Depth 5 | Set-Content -Path (Join-Path $bundleDir 'manifest.sha256.json') -Encoding utf8

Compress-Archive -Path (Join-Path $bundleDir '*') -DestinationPath $zipPath -Force
Write-Host "BUNDLE_READY version=$Version backend=$Backend dir=$bundleDir zip=$zipPath files=$($files.Count)"
