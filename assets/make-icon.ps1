# Dessine app.ico : une photo posée sur un nuage.
Add-Type -AssemblyName System.Drawing
$images = foreach ($size in 16, 24, 32, 48, 64, 128, 256) {
    $bmp = New-Object Drawing.Bitmap $size, $size
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.ScaleTransform($size / 64, $size / 64)
    $blue = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(43, 95, 193))
    $g.FillEllipse($blue, 2, 24, 28, 28)
    $g.FillEllipse($blue, 14, 8, 34, 34)
    $g.FillEllipse($blue, 36, 24, 26, 26)
    $g.FillRectangle($blue, 16, 34, 34, 18)
    $g.FillRectangle([Drawing.Brushes]::White, 17, 25, 30, 21)
    $sun = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(245, 166, 35))
    $g.FillEllipse($sun, 36, 28, 7, 7)
    $green = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(46, 139, 87))
    $g.FillPolygon($green, [Drawing.PointF[]]@((New-Object Drawing.PointF 19, 44), (New-Object Drawing.PointF 28, 31), (New-Object Drawing.PointF 34, 39), (New-Object Drawing.PointF 38, 36), (New-Object Drawing.PointF 45, 44)))
    $g.Dispose()
    $ms = New-Object IO.MemoryStream
    $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
    , @($size, $ms.ToArray())
}
$out = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($i in $images) {
    $w.Write([byte]($i[0] % 256)); $w.Write([byte]($i[0] % 256)); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$i[1].Length); $w.Write([uint32]$offset); $offset += $i[1].Length
}
foreach ($i in $images) { $w.Write([byte[]]$i[1]) }
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'app.ico'), $out.ToArray())
