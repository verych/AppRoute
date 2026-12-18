param(
    [string]$OutputDir = (Join-Path $PSScriptRoot '..\src\AppRoute.Installer\Assets'),
    [string]$Version = '0.9.3'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$OutputDir = [System.IO.Path]::GetFullPath($OutputDir)
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

function Draw-AppRouteShield {
    param(
        [System.Drawing.Graphics]$g,
        [float]$x,
        [float]$y,
        [float]$size
    )

    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

    $pad = $size * 0.06
    $w = $size - 2 * $pad
    $h = $size - 2 * $pad
    $cx = $x + $size * 0.5
    $top = $y + $pad
    $bottom = $y + $size - $pad

    $shield = New-Object System.Drawing.Drawing2D.GraphicsPath
    $shield.AddBezier(
        $cx, $top,
        $cx + $w * 0.24, $top + $h * 0.04,
        $x + $pad + $w * 0.88, $top + $h * 0.10,
        $x + $pad + $w * 0.94, $top + $h * 0.16
    )
    $shield.AddBezier(
        $x + $pad + $w * 0.94, $top + $h * 0.16,
        $x + $pad + $w * 0.94, $top + $h * 0.56,
        $cx + $w * 0.34, $top + $h * 0.82,
        $cx, $bottom
    )
    $shield.AddBezier(
        $cx, $bottom,
        $cx - $w * 0.34, $top + $h * 0.82,
        $x + $pad + $w * 0.06, $top + $h * 0.56,
        $x + $pad + $w * 0.06, $top + $h * 0.16
    )
    $shield.AddBezier(
        $x + $pad + $w * 0.06, $top + $h * 0.16,
        $x + $pad + $w * 0.12, $top + $h * 0.10,
        $cx - $w * 0.24, $top + $h * 0.04,
        $cx, $top
    )
    $shield.CloseFigure()

    $rect = New-Object System.Drawing.RectangleF($x, $y, $size, $size)
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $rect,
        [System.Drawing.Color]::FromArgb(255, 15, 23, 42),
        [System.Drawing.Color]::FromArgb(255, 14, 58, 92),
        [System.Drawing.Drawing2D.LinearGradientMode]::ForwardDiagonal
    )
    $g.FillPath($bgBrush, $shield)

    $borderBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $rect,
        [System.Drawing.Color]::FromArgb(255, 34, 211, 238),
        [System.Drawing.Color]::FromArgb(255, 16, 185, 129),
        [System.Drawing.Drawing2D.LinearGradientMode]::ForwardDiagonal
    )
    $borderWidth = [Math]::Max(1.5, $size * 0.055)
    $borderPen = New-Object System.Drawing.Pen($borderBrush, $borderWidth)
    $borderPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $g.DrawPath($borderPen, $shield)

    # Routing fork lines inside shield
    $stroke = [Math]::Max(1.4, $size * 0.068)
    $whitePen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, $stroke)
    $whitePen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $whitePen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $whitePen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    $cyanPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 34, 211, 238), $stroke)
    $cyanPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $cyanPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $cyanPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    $stemBotY = $y + $size * 0.72
    $forkY = $y + $size * 0.52
    $leftX = $x + $size * 0.34
    $rightX = $x + $size * 0.66
    $tipY = $y + $size * 0.31

    # Left route branch (white)
    $leftPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $leftPath.AddLine($cx, $stemBotY, $cx, $forkY)
    $leftPath.AddLine($cx, $forkY, $leftX, $tipY)
    $g.DrawPath($whitePen, $leftPath)

    # Right route branch (cyan)
    $g.DrawLine($cyanPen, $cx, $forkY, $rightX, $tipY)

    # Arrowheads
    $ah = $size * 0.095
    $g.DrawLine($whitePen, $leftX, $tipY, $leftX + $ah, $tipY + $ah * 0.12)
    $g.DrawLine($whitePen, $leftX, $tipY, $leftX - $ah * 0.05, $tipY + $ah * 1.05)

    $g.DrawLine($cyanPen, $rightX, $tipY, $rightX - $ah, $tipY + $ah * 0.12)
    $g.DrawLine($cyanPen, $rightX, $tipY, $rightX + $ah * 0.05, $tipY + $ah * 1.05)

    # Origin node dot
    $dotR = [Math]::Max(1.6, $size * 0.055)
    $dotBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 16, 185, 129))
    $g.FillEllipse($dotBrush, $cx - $dotR, $stemBotY - $dotR, $dotR * 2, $dotR * 2)

    $dotBrush.Dispose()
    $leftPath.Dispose()
    $cyanPen.Dispose()
    $whitePen.Dispose()
    $borderPen.Dispose()
    $borderBrush.Dispose()
    $bgBrush.Dispose()
    $shield.Dispose()
}

# 1. Generate multi-size PNG-in-ICO AppRoute.ico
$sizes = @(16, 32, 48, 256)
$pngFrames = New-Object System.Collections.Generic.List[byte[]]
foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap($s, $s, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.Clear([System.Drawing.Color]::Transparent)
    Draw-AppRouteShield -g $g -x 0 -y 0 -size $s
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngFrames.Add($ms.ToArray())
    $ms.Dispose()
    $bmp.Dispose()
}

$icoPath = Join-Path $OutputDir 'AppRoute.ico'
$fs = [System.IO.File]::Open($icoPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write)
$bw = New-Object System.IO.BinaryWriter($fs)
# ICONDIR header
$bw.Write([UInt16]0)
$bw.Write([UInt16]1)
$bw.Write([UInt16]$sizes.Count)

$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { [byte]0 } else { [byte]$sizes[$i] }
    $data = $pngFrames[$i]
    $bw.Write($dim)
    $bw.Write($dim)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]32)
    $bw.Write([UInt32]$data.Length)
    $bw.Write([UInt32]$offset)
    $offset += $data.Length
}
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $bw.Write($pngFrames[$i])
}
$bw.Flush()
$bw.Dispose()
$fs.Dispose()

# 2. Generate dialog.bmp (493x312, 24bpp RGB)
$dlg = New-Object System.Drawing.Bitmap(493, 312, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
$g = [System.Drawing.Graphics]::FromImage($dlg)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::ClearTypeGridFit
$g.Clear([System.Drawing.Color]::White)

$sidebarRect = New-Object System.Drawing.Rectangle(0, 0, 164, 312)
$sidebarBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    $sidebarRect,
    [System.Drawing.Color]::FromArgb(255, 11, 18, 32),
    [System.Drawing.Color]::FromArgb(255, 15, 42, 68),
    [System.Drawing.Drawing2D.LinearGradientMode]::Vertical
)
$g.FillRectangle($sidebarBrush, $sidebarRect)

# Subtle geometric network lines in sidebar
$gridPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(28, 56, 189, 248), 1)
for ($gy = 24; $gy -lt 312; $gy += 36) {
    $g.DrawLine($gridPen, 0, $gy, 163, $gy - 22)
}
$gridPen.Dispose()

# Accent bar on right edge of sidebar
$accentBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.Rectangle(161, 0, 3, 312)),
    [System.Drawing.Color]::FromArgb(255, 34, 211, 238),
    [System.Drawing.Color]::FromArgb(255, 16, 185, 129),
    [System.Drawing.Drawing2D.LinearGradientMode]::Vertical
)
$g.FillRectangle($accentBrush, 161, 0, 3, 312)
$accentBrush.Dispose()

# Shield logo centered in sidebar
Draw-AppRouteShield -g $g -x 37 -y 52 -size 90

# Clean typography
$titleFont = New-Object System.Drawing.Font('Segoe UI Semibold', 16, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Point)
$subFont = New-Object System.Drawing.Font('Segoe UI', 9, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Point)
$verFont = New-Object System.Drawing.Font('Segoe UI Semibold', 8.5, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Point)
$sf = New-Object System.Drawing.StringFormat
$sf.Alignment = [System.Drawing.StringAlignment]::Center

$whiteBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
$mutedBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 148, 163, 184))
$cyanBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 34, 211, 238))

$g.DrawString('AppRoute', $titleFont, $whiteBrush, (New-Object System.Drawing.RectangleF(8, 156, 148, 32)), $sf)
$g.DrawString('Per-App Proxy Manager', $subFont, $mutedBrush, (New-Object System.Drawing.RectangleF(8, 188, 148, 22)), $sf)
$g.DrawString("v$Version  |  Wintun x64", $verFont, $cyanBrush, (New-Object System.Drawing.RectangleF(8, 266, 148, 22)), $sf)

$whiteBrush.Dispose()
$mutedBrush.Dispose()
$cyanBrush.Dispose()
$sf.Dispose()
$titleFont.Dispose()
$subFont.Dispose()
$verFont.Dispose()
$sidebarBrush.Dispose()
$g.Dispose()
$dlg.Save((Join-Path $OutputDir 'dialog.bmp'), [System.Drawing.Imaging.ImageFormat]::Bmp)
$dlg.Dispose()

# 3. Generate banner.bmp (493x58, 24bpp RGB)
$ban = New-Object System.Drawing.Bitmap(493, 58, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
$g = [System.Drawing.Graphics]::FromImage($ban)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.Clear([System.Drawing.Color]::White)

# Subtle bottom divider line
$divPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 226, 232, 240), 1)
$g.DrawLine($divPen, 0, 57, 493, 57)
$divPen.Dispose()

# Small cyan accent strip under right icon
$stripBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.Rectangle(420, 55, 73, 3)),
    [System.Drawing.Color]::FromArgb(255, 34, 211, 238),
    [System.Drawing.Color]::FromArgb(255, 16, 185, 129),
    [System.Drawing.Drawing2D.LinearGradientMode]::Horizontal
)
$g.FillRectangle($stripBrush, 420, 55, 73, 3)
$stripBrush.Dispose()

# Shield badge on the right side
Draw-AppRouteShield -g $g -x 437 -y 7 -size 42
$g.Dispose()
$ban.Save((Join-Path $OutputDir 'banner.bmp'), [System.Drawing.Imaging.ImageFormat]::Bmp)
$ban.Dispose()

Write-Host "ASSETS_READY dir=$OutputDir"
