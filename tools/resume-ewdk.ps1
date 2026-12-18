param([string]$Destination = 'C:\Hyper-V\AppRoute-Lab\Toolchain\EWDK-26100.6584.iso')

$ErrorActionPreference = 'Stop'
$url = 'https://software-static.download.prss.microsoft.com/dbazure/888969d5-f34g-4e03-ac9d-1f9786c66749/EWDK_ge_release_svc_prod1_26100_250904-1728.iso'
$expectedSize = [long]20002537472

for ($attempt = 1; $attempt -le 200; $attempt++) {
    $currentSize = if (Test-Path -LiteralPath $Destination) { (Get-Item -LiteralPath $Destination).Length } else { 0 }
    if ($currentSize -eq $expectedSize) { break }
    if ($currentSize -gt $expectedSize) { throw 'EWDK image is larger than expected.' }
    Write-Host "EWDK attempt $attempt, $currentSize of $expectedSize bytes."
    & curl.exe --fail --location --silent --show-error --connect-timeout 30 --speed-time 60 --speed-limit 1024 `
        --continue-at - --output $Destination $url
    if ($LASTEXITCODE -ne 0) { Start-Sleep -Seconds 5 }
}

if ((Get-Item -LiteralPath $Destination).Length -ne $expectedSize) {
    throw 'EWDK download did not reach the expected size.'
}
Get-FileHash -LiteralPath $Destination -Algorithm SHA256 | Format-List Path,Hash
