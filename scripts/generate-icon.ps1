Add-Type -AssemblyName System.Drawing

function New-RoundedRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Render-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = $size * 0.06
    $w = $size - ($pad * 2)
    $radius = $size * 0.22

    # Background dark slate gradient
    $bgPath = New-RoundedRectPath $pad $pad $w $w $radius
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF 0, 0),
        (New-Object System.Drawing.PointF $size, $size),
        [System.Drawing.Color]::FromArgb(255, 15, 23, 42),
        [System.Drawing.Color]::FromArgb(255, 30, 41, 59)
    )
    $g.FillPath($bgBrush, $bgPath)

    $borderPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(180, 56, 189, 248)), ([Math]::Max(1.0, $size * 0.04))
    $g.DrawPath($borderPen, $bgPath)

    # Stylized drive box at bottom
    $driveX = $size * 0.20
    $driveY = $size * 0.56
    $driveW = $size * 0.60
    $driveH = $size * 0.24
    $drivePath = New-RoundedRectPath $driveX $driveY $driveW $driveH ($size * 0.06)
    $driveBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF $driveX, $driveY),
        (New-Object System.Drawing.PointF ($driveX + $driveW), ($driveY + $driveH)),
        [System.Drawing.Color]::FromArgb(255, 56, 189, 248),
        [System.Drawing.Color]::FromArgb(255, 37, 99, 235)
    )
    $g.FillPath($driveBrush, $drivePath)

    # Drive activity LED
    $ledSize = [Math]::Max(2.0, $size * 0.065)
    $ledBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 34, 197, 94))
    $g.FillEllipse($ledBrush, [float]($driveX + $driveW - $size * 0.14), [float]($driveY + ($driveH - $ledSize) / 2), [float]$ledSize, [float]$ledSize)

    # Curved transfer arrow above drive
    $arrowPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 248, 250, 252)), ([Math]::Max(1.5, $size * 0.085))
    $arrowPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $arrowPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $g.DrawArc($arrowPen, [float]($size * 0.26), [float]($size * 0.22), [float]($size * 0.44), [float]($size * 0.34), 195, 145)

    # Arrowhead
    $ax = $size * 0.69
    $ay = $size * 0.36
    $hs = $size * 0.11
    $pts = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF ([float]($ax + $hs * 0.35), [float]($ay + $hs * 0.25))),
        (New-Object System.Drawing.PointF ([float]($ax - $hs * 0.85), [float]($ay + $hs * 0.05))),
        (New-Object System.Drawing.PointF ([float]($ax + $hs * 0.20), [float]($ay - $hs * 0.95)))
    )
    $arrowHeadBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 56, 189, 248))
    $g.FillPolygon($arrowHeadBrush, $pts)

    $bgPath.Dispose(); $bgBrush.Dispose(); $borderPen.Dispose()
    $drivePath.Dispose(); $driveBrush.Dispose(); $ledBrush.Dispose()
    $arrowPen.Dispose(); $arrowHeadBrush.Dispose(); $g.Dispose()
    return $bmp
}

function Save-MultiResIco([string[]]$outPaths) {
    $sizes = @(16, 32, 48, 256)
    $pngStreams = @()
    foreach ($s in $sizes) {
        $bmp = Render-IconBitmap $s
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        $pngStreams += ,($s, $ms.ToArray())
        $ms.Dispose()
    }

    $icoStream = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($icoStream)
    $bw.Write([uint16]0) # Reserved
    $bw.Write([uint16]1) # Type = ICON
    $bw.Write([uint16]$pngStreams.Count)

    $offset = 6 + (16 * $pngStreams.Count)
    foreach ($entry in $pngStreams) {
        $s = $entry[0]
        $bytes = $entry[1]
        $wByte = if ($s -ge 256) { [byte]0 } else { [byte]$s }
        $bw.Write($wByte)
        $bw.Write($wByte)
        $bw.Write([byte]0) # ColorCount
        $bw.Write([byte]0) # Reserved
        $bw.Write([uint16]1) # Planes
        $bw.Write([uint16]32) # BitCount
        $bw.Write([uint32]$bytes.Length)
        $bw.Write([uint32]$offset)
        $offset += $bytes.Length
    }
    foreach ($entry in $pngStreams) {
        $bw.Write($entry[1])
    }
    $bw.Flush()
    $icoBytes = $icoStream.ToArray()
    $bw.Dispose()
    $icoStream.Dispose()

    foreach ($p in $outPaths) {
        $dir = Split-Path -Parent $p
        if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        [System.IO.File]::WriteAllBytes($p, $icoBytes)
        Write-Host "Generated icon: $p ($($icoBytes.Length) bytes)"
    }
}

$root = Split-Path -Parent $PSScriptRoot
Save-MultiResIco @(
    (Join-Path $root "src\SafeDriveMover.App\Assets\app.ico"),
    (Join-Path $root "src\SafeDriveMover.Installer\Assets\app.ico")
)
