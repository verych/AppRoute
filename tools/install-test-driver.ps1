param([Parameter(Mandatory = $true)][string]$DriverPath)

$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'APPROUTE-LAB') {
    throw 'This script is restricted to the AppRoute-Lab guest.'
}
if (-not (Test-Path -LiteralPath $DriverPath)) { throw 'Driver binary is missing.' }
if (Confirm-SecureBootUEFI) { throw 'Secure Boot must be disabled in this test VM.' }
$boot = & bcdedit.exe /enum '{current}'
if ($LASTEXITCODE -ne 0 -or -not ($boot | Select-String -Quiet 'testsigning\s+Yes')) {
    throw 'Test signing is not enabled in the guest.'
}

$signTool = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\signtool.exe'
if (-not (Test-Path -LiteralPath $signTool)) { throw 'SignTool from Windows SDK 26100 is missing.' }
$certificate = Get-ChildItem Cert:\LocalMachine\My |
    Where-Object { $_.Subject -eq 'CN=AppRoute Lab Test Driver' -and $_.NotAfter -gt (Get-Date).AddDays(30) } |
    Select-Object -First 1
if ($null -eq $certificate) {
    $certificate = New-SelfSignedCertificate -Type CodeSigningCert `
        -Subject 'CN=AppRoute Lab Test Driver' -CertStoreLocation Cert:\LocalMachine\My `
        -KeyUsage DigitalSignature -KeyExportPolicy NonExportable -KeyLength 2048 `
        -HashAlgorithm SHA256 -NotAfter (Get-Date).AddYears(1)
}
$certificateFile = 'C:\AppRoute\Toolchain\AppRoute-Lab-Test-Driver.cer'
Export-Certificate -Cert $certificate -FilePath $certificateFile -Force | Out-Null
& certutil.exe -addstore -f Root $certificateFile | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Cannot trust the laboratory root certificate.' }
& certutil.exe -addstore -f TrustedPublisher $certificateFile | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Cannot trust the laboratory publisher certificate.' }

$installDir = 'C:\AppRoute\Driver'
New-Item -ItemType Directory -Path $installDir -Force | Out-Null
$target = Join-Path $installDir 'AppRoute.Driver.sys'
Copy-Item -LiteralPath $DriverPath -Destination $target -Force
& $signTool sign /v /fd SHA256 /sha1 $certificate.Thumbprint /sm /s My $target
if ($LASTEXITCODE -ne 0) { throw 'Driver signing failed.' }
& $signTool verify /v /pa $target
if ($LASTEXITCODE -ne 0) { throw 'Laboratory Authenticode signature verification failed.' }

& sc.exe query AppRouteLab *> $null
if ($LASTEXITCODE -ne 0) {
    & sc.exe create AppRouteLab type= kernel start= demand binPath= $target
    if ($LASTEXITCODE -ne 0) { throw 'Cannot create the laboratory driver service.' }
}
& sc.exe start AppRouteLab
if ($LASTEXITCODE -ne 0) { throw 'Cannot start the laboratory driver.' }
& sc.exe query AppRouteLab
