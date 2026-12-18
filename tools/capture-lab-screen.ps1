param(
    [string]$VmName = 'AppRoute-Lab',
    [string]$OutputPath = (Join-Path $env:TEMP 'approute-lab-screen.png')
)

$ErrorActionPreference = 'Stop'
$width = 640
$height = 480
$namespace = 'root\virtualization\v2'
$vm = Get-WmiObject -Namespace $namespace -Class Msvm_ComputerSystem -Filter "ElementName='$VmName'"
if (-not $vm) { throw "VM not found: $VmName" }
$settings = $vm.GetRelated('Msvm_VirtualSystemSettingData') |
    Where-Object VirtualSystemType -eq 'Microsoft:Hyper-V:System:Realized' |
    Select-Object -First 1
$service = Get-WmiObject -Namespace $namespace -Class Msvm_VirtualSystemManagementService |
    Select-Object -First 1
$parameters = $service.GetMethodParameters('GetVirtualSystemThumbnailImage')
$parameters['TargetSystem'] = $settings.Path.Path
$parameters['WidthPixels'] = [uint16]$width
$parameters['HeightPixels'] = [uint16]$height
$result = $service.InvokeMethod('GetVirtualSystemThumbnailImage', $parameters, $null)
if ($result.ReturnValue -ne 0) { throw "Thumbnail failed: $($result.ReturnValue)" }

Add-Type -AssemblyName System.Drawing
$bitmap = New-Object System.Drawing.Bitmap($width, $height)
try {
    $bytes = $result.ImageData
    $offset = $bytes.Length - ($width * $height * 2)
    if ($offset -lt 0 -or $offset -gt 4) { throw "Unexpected thumbnail size: $($bytes.Length)" }
    for ($y = 0; $y -lt $height; $y++) {
        for ($x = 0; $x -lt $width; $x++) {
            $index = $offset + 2 * ($y * $width + $x)
            $pixel = [int]$bytes[$index] -bor ([int]$bytes[$index + 1] -shl 8)
            $red = [int]((($pixel -shr 11) -band 31) * 255 / 31)
            $green = [int]((($pixel -shr 5) -band 63) * 255 / 63)
            $blue = [int](($pixel -band 31) * 255 / 31)
            $bitmap.SetPixel($x, $y, [Drawing.Color]::FromArgb($red, $green, $blue))
        }
    }
    $bitmap.Save($OutputPath, [Drawing.Imaging.ImageFormat]::Png)
} finally {
    $bitmap.Dispose()
}
Write-Output $OutputPath
