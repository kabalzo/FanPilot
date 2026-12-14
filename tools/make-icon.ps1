<#
  Generates assets\fanpilot.ico (multi-size) and assets\fanpilot-256.png.
  Usage: powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
#>
param([string]$OutDir = (Join-Path $PSScriptRoot '..\assets'))

Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $OutDir | Out-Null

function New-RoundedPath([System.Drawing.RectangleF]$r, [single]$rad) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $rad * 2
    $p.AddArc($r.X, $r.Y, $d, $d, 180, 90)
    $p.AddArc($r.Right - $d, $r.Y, $d, $d, 270, 90)
    $p.AddArc($r.Right - $d, $r.Bottom - $d, $d, $d, 0, 90)
    $p.AddArc($r.X, $r.Bottom - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-FanBitmap([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = [single][Math]::Max(0.5, $s * 0.04)
    $rect = New-Object System.Drawing.RectangleF $pad, $pad, ($s - 2 * $pad), ($s - 2 * $pad)
    $bg = New-RoundedPath $rect ([single]($s * 0.24))
    $c1 = [System.Drawing.Color]::FromArgb(255, 37, 99, 235)    # blue
    $c2 = [System.Drawing.Color]::FromArgb(255, 6, 182, 212)    # cyan
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $c1, $c2, ([single]45)
    $g.FillPath($brush, $bg)

    $cx = [single]($s / 2); $cy = [single]($s / 2)
    $R = [single]($s * 0.355)
    $hub = [single]($s * 0.08)
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(242, 255, 255, 255))
    # polar helper: angle in degrees, 0 = up, clockwise positive
    function P([single]$r, [single]$deg) { $a = $deg * [Math]::PI / 180; return New-Object System.Drawing.PointF ([single]($r * [Math]::Sin($a))), ([single](-$r * [Math]::Cos($a))) }
    for ($i = 0; $i -lt 5; $i++) {
        $blade = New-Object System.Drawing.Drawing2D.GraphicsPath
        $a0 = P ($hub * 1.5) -18; $k1 = P ($R * 0.62) -14; $k2 = P ($R * 1.02) 8; $tip = P ($R * 0.98) 44
        $d1 = P ($R * 0.70) 52; $d2 = P ($R * 0.42) 36; $b0 = P ($hub * 1.5) 22
        $blade.AddBezier($a0, $k1, $k2, $tip)
        $blade.AddBezier($tip, $d1, $d2, $b0)
        $blade.CloseFigure()
        $m = New-Object System.Drawing.Drawing2D.Matrix
        $m.Translate($cx, $cy)
        $m.Rotate([single]($i * 72))
        $blade.Transform($m)
        $g.FillPath($white, $blade)
    }
    if ($s -ge 24) {
        $ringR = [single]($s * 0.40)
        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(150, 255, 255, 255)), ([single][Math]::Max(1, $s * 0.035))
        $g.DrawEllipse($pen, $cx - $ringR, $cy - $ringR, 2 * $ringR, 2 * $ringR)
    }
    $hubR = [single]($s * 0.12)
    $g.FillEllipse($white, $cx - $hubR, $cy - $hubR, 2 * $hubR, 2 * $hubR)
    $inner = New-Object System.Drawing.SolidBrush $c1
    $hr2 = [single]($s * 0.055)
    $g.FillEllipse($inner, $cx - $hr2, $cy - $hr2, 2 * $hr2, 2 * $hr2)
    $g.Dispose()
    return $bmp
}

function Get-DibBytes([System.Drawing.Bitmap]$bmp) {
    $w = $bmp.Width; $h = $bmp.Height
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter $ms
    # BITMAPINFOHEADER
    $bw.Write([int]40); $bw.Write([int]$w); $bw.Write([int]($h * 2)); $bw.Write([int16]1); $bw.Write([int16]32)
    $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0)
    $data = $bmp.LockBits((New-Object System.Drawing.Rectangle 0, 0, $w, $h), [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $stride = $data.Stride
    $buf = New-Object byte[] ($stride * $h)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $buf, 0, $buf.Length)
    $bmp.UnlockBits($data)
    for ($y = $h - 1; $y -ge 0; $y--) { $bw.Write($buf, $y * $stride, $w * 4) }   # bottom-up BGRA
    $maskStride = [int]([Math]::Ceiling($w / 32.0) * 4)
    $bw.Write((New-Object byte[] ($maskStride * $h)))                                # AND mask (alpha used instead)
    $bw.Flush()
    return ,($ms.ToArray())
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = @()
foreach ($s in $sizes) {
    $bmp = New-FanBitmap $s
    if ($s -ge 128) {
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bytes = $ms.ToArray()
        if ($s -eq 256) { [System.IO.File]::WriteAllBytes((Join-Path $OutDir 'fanpilot-256.png'), $bytes) }
    } else {
        $bytes = [byte[]](Get-DibBytes $bmp)
    }
    $images += , @($s, $bytes)
    $bmp.Dispose()
}

$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($img in $images) {
    $s = $img[0]; $len = $img[1].Length
    $dim = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]$len); $w.Write([int]$offset)
    $offset += $len
}
foreach ($img in $images) { $w.Write([byte[]]$img[1]) }
$w.Flush()
$icoPath = Join-Path $OutDir 'fanpilot.ico'
[System.IO.File]::WriteAllBytes($icoPath, $out.ToArray())
Write-Host "Wrote $icoPath ($($out.Length) bytes)"
