# Regenerates src\BassSplit\Assets\BassSplit.ico (the app/window icon).
# Mark: three bottom-aligned bars falling off to the right (bass emphasis) on a dark rounded tile.
param([string]$Out = "$PSScriptRoot\..\src\BassSplit\Assets\BassSplit.ico")
Add-Type -AssemblyName System.Drawing

function New-Rounded([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = [Math]::Min($r * 2, [Math]::Min($w, $h))
    if ($d -le 0) { $p.AddRectangle((New-Object System.Drawing.RectangleF $x, $y, $w, $h)); return $p }
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-Frame([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    $tile = New-Rounded 0 0 $s $s ($s * 0.23)
    $top = [System.Drawing.Color]::FromArgb(255, 42, 47, 56)
    $bot = [System.Drawing.Color]::FromArgb(255, 24, 27, 33)
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF 0, $s), $top, $bot
    $g.FillPath($grad, $tile)
    if ($s -ge 32) {
        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(40, 255, 255, 255)), ([Math]::Max(1, $s / 64))
        $inner = New-Rounded 0.5 0.5 ($s - 1) ($s - 1) ($s * 0.23)
        $g.DrawPath($pen, $inner)
    }

    # Bars on a pixel grid so small sizes stay crisp.
    $pad = [Math]::Round($s * 0.22)
    $avail = $s - 2 * $pad
    $gap = [Math]::Max(1, [Math]::Round($avail * 0.14))
    $bw = [Math]::Floor(($avail - 2 * $gap) / 3)
    $x0 = [Math]::Round(($s - (3 * $bw + 2 * $gap)) / 2)
    $base = $s - $pad
    $heights = @(1.0, 0.64, 0.36)
    $alphas = @(255, 200, 140)
    for ($i = 0; $i -lt 3; $i++) {
        $h = [Math]::Round($avail * $heights[$i])
        $x = $x0 + $i * ($bw + $gap)
        $c = [System.Drawing.Color]::FromArgb($alphas[$i], 79, 209, 189)
        $b = New-Object System.Drawing.SolidBrush $c
        $bar = New-Rounded $x ($base - $h) $bw $h ([Math]::Min($bw / 2, $s * 0.05))
        $g.FillPath($b, $bar)
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    if ($s -ge 256) {
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    } else {
        # Classic DIB entry (BITMAPINFOHEADER + bottom-up BGRA + AND mask) for maximum compatibility.
        $bw = New-Object System.IO.BinaryWriter $ms
        $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
        $bw.Write([UInt32]40); $bw.Write([Int32]$s); $bw.Write([Int32]($s * 2))
        $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]0)
        $bw.Write([UInt32]($s * $s * 4 + $maskRow * $s)); $bw.Write([Int32]0); $bw.Write([Int32]0)
        $bw.Write([UInt32]0); $bw.Write([UInt32]0)
        for ($y = $s - 1; $y -ge 0; $y--) {
            for ($x = 0; $x -lt $s; $x++) {
                $c = $bmp.GetPixel($x, $y)
                $bw.Write([byte]$c.B); $bw.Write([byte]$c.G); $bw.Write([byte]$c.R); $bw.Write([byte]$c.A)
            }
        }
        $bw.Write((New-Object byte[] ($maskRow * $s)))
        $bw.Flush()
    }
    $bmp.Dispose()
    return ,$ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$frames = foreach ($s in $sizes) { ,(New-Frame $s) }
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
$fs = [System.IO.File]::Create($Out)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $frames[$i].Length
    $w.Write([byte]($s % 256)); $w.Write([byte]($s % 256)); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32); $w.Write([UInt32]$len); $w.Write([UInt32]$offset)
    $offset += $len
}
foreach ($f in $frames) { $w.Write($f) }
$w.Close()
Write-Output "wrote $Out"
