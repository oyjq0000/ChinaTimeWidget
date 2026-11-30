# Generate TaskbarChinaClock.ico (compile-time exe icon via csc -win32icon).
# Mirrors AppIcon.DrawMark in TaskbarChinaClock.cs (keep in sync if logo changes):
# runtime tray/form icon is drawn by AppIcon at run time, this file covers the
# exe icon in Explorer/taskbar. Rerun this script after changing the logo.
# ASCII only; all GDI+ args precomputed into variables (PS comma-precedence quirks).
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$out = Join-Path $PSScriptRoot 'TaskbarChinaClock.ico'
$sizes = @(16, 20, 24, 32, 48, 64, 128, 256)

function New-SealPathF([float]$x, [float]$y, [float]$w, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc(($x + $w - $d), $y, $d, $d, 270, 90)
    $p.AddArc(($x + $w - $d), ($y + $w - $d), $d, $d, 0, 90)
    $p.AddArc($x, ($y + $w - $d), $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Draw-Mark([System.Drawing.Graphics]$g, [int]$size) {
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $s = [float]$size

    $side = $s * 0.88
    $x = ($s - $side) / 2
    $radius = $side * 0.28
    $sealRect = New-Object System.Drawing.RectangleF($x, $x, $side, $side)
    $sp = New-SealPathF $x $x $side $radius
    $gb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $sealRect,
        [System.Drawing.Color]::FromArgb(255, 226, 84, 62),
        [System.Drawing.Color]::FromArgb(255, 172, 36, 22),
        [System.Drawing.Drawing2D.LinearGradientMode]::Vertical)
    $g.FillPath($gb, $sp)
    $sp.Dispose(); $gb.Dispose()

    $cx = $s / 2; $cy = $s / 2
    $hourLen = $s * 0.22; $minLen = $s * 0.32
    $aH = 300.0 * [math]::PI / 180.0
    $aM = 60.0 * [math]::PI / 180.0
    $sinH = [math]::Sin($aH); $cosH = [math]::Cos($aH)
    $sinM = [math]::Sin($aM); $cosM = [math]::Cos($aM)
    $hx = $cx + ($hourLen * $sinH); $hy = $cy - ($hourLen * $cosH)
    $mx = $cx + ($minLen * $sinM);  $my = $cy - ($minLen * $cosM)
    $hourW = [math]::Max(1.5, $s * 0.082)
    $minW  = [math]::Max(1.2, $s * 0.060)
    $hubR  = [math]::Max(1.0, $s * 0.052)

    $white = [System.Drawing.Color]::White
    $penH = New-Object System.Drawing.Pen($white, $hourW)
    $penH.StartCap = 'Round'; $penH.EndCap = 'Round'
    $penM = New-Object System.Drawing.Pen($white, $minW)
    $penM.StartCap = 'Round'; $penM.EndCap = 'Round'
    $g.DrawLine($penH, $cx, $cy, $hx, $hy)
    $g.DrawLine($penM, $cx, $cy, $mx, $my)
    $penH.Dispose(); $penM.Dispose()

    $hubBrush = New-Object System.Drawing.SolidBrush($white)
    $g.FillEllipse($hubBrush, ($cx - $hubR), ($cy - $hubR), ($hubR * 2), ($hubR * 2))
    $hubBrush.Dispose()
}

$frames = @()
foreach ($sz in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap($sz, $sz)
    $ig = [System.Drawing.Graphics]::FromImage($bmp)
    Draw-Mark $ig $sz
    $ig.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $frames += ,@($sz, $ms.ToArray())
    $ms.Dispose(); $bmp.Dispose()
}

$outMs = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter($outMs)
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$frames.Count)
$offset = 6 + 16 * $frames.Count
foreach ($f in $frames) {
    $sz = $f[0]; $len = $f[1].Length
    $wb = if ($sz -ge 256) { 0 } else { $sz }
    $bw.Write([byte]$wb); $bw.Write([byte]$wb)
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$len); $bw.Write([uint32]$offset)
    $offset += $len
}
foreach ($f in $frames) { $bw.Write($f[1]) }
$bw.Flush()
[IO.File]::WriteAllBytes($out, $outMs.ToArray())
$bw.Dispose(); $outMs.Dispose()
Write-Host ("saved " + $out + "  bytes=" + (Get-Item $out).Length)
