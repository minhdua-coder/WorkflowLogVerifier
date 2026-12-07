# Tạo src/App/Assets/app.ico (+ app.png) — chạy lại nếu muốn đổi thiết kế:  powershell -File tools\make-icon.ps1
Add-Type -AssemblyName System.Drawing

$root = Split-Path $PSScriptRoot -Parent
$outDir = Join-Path $root 'src\App\Assets'
New-Item -ItemType Directory -Force $outDir | Out-Null

function New-IconBitmap([int]$S) {
    $bmp = New-Object System.Drawing.Bitmap $S, $S, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.Clear([System.Drawing.Color]::Transparent)
    $u = $S / 256.0

    # nền bo góc, gradient chàm -> xanh ngọc
    $r = 56 * $u; $m = 6 * $u; $w = $S - 2 * $m
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($m, $m, $r, $r, 180, 90); $path.AddArc($m + $w - $r, $m, $r, $r, 270, 90)
    $path.AddArc($m + $w - $r, $m + $w - $r, $r, $r, 0, 90); $path.AddArc($m, $m + $w - $r, $r, $r, 90, 90)
    $path.CloseFigure()
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, 0)), ([System.Drawing.PointF]::new($S, $S)), ([System.Drawing.Color]::FromArgb(255, 54, 48, 163)), ([System.Drawing.Color]::FromArgb(255, 13, 148, 136))
    $g.FillPath($bg, $path)

    # đường nối các node (luồng chạy từ trái sang phải, có nhánh)
    $line = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(235, 255, 255, 255)), (13 * $u)
    $line.StartCap = 'Round'; $line.EndCap = 'Round'; $line.LineJoin = 'Round'
    $p1 = [System.Drawing.PointF]::new(66 * $u, 80 * $u)    # node 1
    $p2 = [System.Drawing.PointF]::new(128 * $u, 80 * $u)   # node 2
    $p3 = [System.Drawing.PointF]::new(190 * $u, 80 * $u)   # node 3
    $g.DrawLine($line, $p1, $p2); $g.DrawLine($line, $p2, $p3)
    $g.DrawBezier($line, $p3, [System.Drawing.PointF]::new(190 * $u, 135 * $u), [System.Drawing.PointF]::new(128 * $u, 125 * $u), [System.Drawing.PointF]::new(128 * $u, 168 * $u))

    # node
    $white = [System.Drawing.Brushes]::White
    foreach ($p in @($p1, $p2, $p3)) { $rad = 19 * $u; $g.FillEllipse($white, $p.X - $rad, $p.Y - $rad, 2 * $rad, 2 * $rad) }

    # huy hiệu "đạt" (xanh lá + dấu tích) ở node cuối
    $c = [System.Drawing.PointF]::new(128 * $u, 182 * $u); $br = 36 * $u
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 255, 255, 255))), $c.X - $br - 5 * $u, $c.Y - $br - 5 * $u, 2 * ($br + 5 * $u), 2 * ($br + 5 * $u))
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 22, 163, 74))), $c.X - $br, $c.Y - $br, 2 * $br, 2 * $br)
    $tick = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), (13 * $u)
    $tick.StartCap = 'Round'; $tick.EndCap = 'Round'; $tick.LineJoin = 'Round'
    $g.DrawLines($tick, @([System.Drawing.PointF]::new($c.X - 17 * $u, $c.Y + 1 * $u), [System.Drawing.PointF]::new($c.X - 5 * $u, $c.Y + 13 * $u), [System.Drawing.PointF]::new($c.X + 18 * $u, $c.Y - 12 * $u)))

    $g.Dispose()
    return $bmp
}

$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = @()
foreach ($s in $sizes) {
    $bmp = New-IconBitmap $s
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , @{ Size = $s; Bytes = $ms.ToArray() }
    if ($s -eq 256) { $bmp.Save((Join-Path $outDir 'app.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
}

# ghép ICO (mỗi ảnh nhúng dạng PNG)
$fs = [System.IO.File]::Create((Join-Path $outDir 'app.ico'))
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$pngs.Count)
$offset = 6 + 16 * $pngs.Count
foreach ($p in $pngs) {
    $dim = if ($p.Size -ge 256) { 0 } else { $p.Size }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$p.Bytes.Length); $bw.Write([uint32]$offset)
    $offset += $p.Bytes.Length
}
foreach ($p in $pngs) { $bw.Write($p.Bytes) }
$bw.Close(); $fs.Close()
Write-Host "Đã tạo $outDir\app.ico ($($pngs.Count) kích cỡ) và app.png"
