param(
    [string]$Root = 'C:\Hyper-V\AppRoute-Lab'
)

$ErrorActionPreference = 'Stop'
$url = 'https://software-static.download.prss.microsoft.com/dbazure/888969d5-f34g-4e03-ac9d-1f9786c66749/26100.1742.240906-0331.ge_release_svc_refresh_CLIENT_LTSC_EVAL_x64FRE_en-us.iso'
$expectedBytes = 5112850432L
$expectedSha256 = '67CEC5865EAA037A72DDC633A717A10A2BED50778862267223DDB9C60EF5DA68'
$count = 128
$span = [long][Math]::Ceiling($expectedBytes / $count)
$rootPath = (Resolve-Path -LiteralPath $Root).Path
$isoPath = Join-Path $rootPath 'Windows11-Enterprise-LTSC-2024-Eval-x64-en-us.iso'

for ($pass = 1; $pass -le 16; $pass++) {
    $requests = New-Object 'System.Collections.Generic.List[object]'
    $config = New-Object 'System.Collections.Generic.List[string]'
    for ($i = 0; $i -lt $count; $i++) {
        $start = [long]$i * $span
        $end = [long][Math]::Min($expectedBytes - 1, $start + $span - 1)
        $expectedPart = $end - $start + 1
        $partPath = Join-Path $rootPath ('chunk-{0:D3}.part' -f $i)
        $current = if (Test-Path -LiteralPath $partPath) { (Get-Item -LiteralPath $partPath).Length } else { 0L }
        if ($current -gt $expectedPart) { throw "Oversized part: $partPath" }
        if ($current -eq $expectedPart) { continue }
        $tailPath = Join-Path $rootPath ('chunk-{0:D3}.tail' -f $i)
        if (Test-Path -LiteralPath $tailPath) { Remove-Item -LiteralPath $tailPath }
        $requests.Add([pscustomobject]@{
            PartPath = $partPath
            TailPath = $tailPath
            Missing = $expectedPart - $current
        })
        if ($config.Count -gt 0) { $config.Add('--next') }
        $config.Add('url = "' + $url + '"')
        $config.Add('range = "' + ($start + $current) + '-' + $end + '"')
        $config.Add('output = "' + ($tailPath -replace '\\', '/') + '"')
    }

    if ($requests.Count -eq 0) { break }
    $before = [long]($requests | Measure-Object Missing -Sum).Sum
    Write-Output "Pass $pass, incomplete chunks: $($requests.Count), missing bytes: $before"
    $configPath = Join-Path $rootPath 'iso-repair.cfg'
    [IO.File]::WriteAllLines($configPath, $config, [Text.Encoding]::ASCII)
    & curl.exe -sS -L --fail --retry 5 --retry-delay 2 --retry-all-errors --parallel --parallel-immediate --parallel-max 8 --config $configPath

    $appended = 0L
    foreach ($request in $requests) {
        if (-not (Test-Path -LiteralPath $request.TailPath)) { continue }
        $tailLength = (Get-Item -LiteralPath $request.TailPath).Length
        if ($tailLength -gt $request.Missing) { throw "Oversized tail: $($request.TailPath)" }
        if ($tailLength -gt 0) {
            $inputStream = [IO.File]::OpenRead($request.TailPath)
            try {
                $outputStream = [IO.File]::Open($request.PartPath, [IO.FileMode]::Append, [IO.FileAccess]::Write)
                try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
            } finally { $inputStream.Dispose() }
            $appended += $tailLength
        }
        Remove-Item -LiteralPath $request.TailPath
    }
    Write-Output "Pass $pass, appended bytes: $appended"
    if ($appended -eq 0) { throw 'Download made no progress' }
}

for ($i = 0; $i -lt $count; $i++) {
    $start = [long]$i * $span
    $end = [long][Math]::Min($expectedBytes - 1, $start + $span - 1)
    $partPath = Join-Path $rootPath ('chunk-{0:D3}.part' -f $i)
    if (-not (Test-Path -LiteralPath $partPath)) { throw "Missing part: $partPath" }
    if ((Get-Item -LiteralPath $partPath).Length -ne ($end - $start + 1)) { throw "Incomplete part: $partPath" }
}

if (Test-Path -LiteralPath $isoPath) { throw "Output already exists: $isoPath" }
$output = [IO.File]::Open($isoPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
try {
    for ($i = 0; $i -lt $count; $i++) {
        $partPath = Join-Path $rootPath ('chunk-{0:D3}.part' -f $i)
        $input = [IO.File]::OpenRead($partPath)
        try { $input.CopyTo($output) } finally { $input.Dispose() }
    }
} finally { $output.Dispose() }

if ((Get-Item -LiteralPath $isoPath).Length -ne $expectedBytes) { throw 'ISO size mismatch' }
$actualSha256 = (Get-FileHash -LiteralPath $isoPath -Algorithm SHA256).Hash
if ($actualSha256 -ne $expectedSha256) { throw "ISO hash mismatch: $actualSha256" }
Write-Output "Verified ISO: $isoPath"
Write-Output "SHA-256: $actualSha256"
