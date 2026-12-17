# ==============================================================================
# Generador de Iconos Modernos Multi-Resolución (.ico: 256, 64, 48, 32, 16 px)
# - assets/app.ico        -> Sistema Gestión
# - assets/interpases.ico -> Sistema Interpases
# ==============================================================================
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$Root = Split-Path -Parent $PSScriptRoot
$AssetsDir = Join-Path $Root "assets"
New-Item -ItemType Directory -Force -Path $AssetsDir | Out-Null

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

function Render-GestionBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [float]$size
    $pad = $s * 0.04
    $w = $s - ($pad * 2)
    $r = $w * 0.24

    # Squircle background gradient: Deep Midnight -> Electric Blue -> Cyan
    $bgPath = New-RoundedRectPath $pad $pad $w $w $r
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        [System.Drawing.PointF]::new([float]$pad, [float]$pad),
        [System.Drawing.PointF]::new([float]($pad + $w), [float]($pad + $w)),
        [System.Drawing.Color]::FromArgb(255, 15, 23, 42),
        [System.Drawing.Color]::FromArgb(255, 6, 182, 212)
    )
    $cb = New-Object System.Drawing.Drawing2D.ColorBlend
    $cb.Colors = @(
        [System.Drawing.Color]::FromArgb(255, 15, 23, 42),
        [System.Drawing.Color]::FromArgb(255, 37, 99, 235),
        [System.Drawing.Color]::FromArgb(255, 14, 165, 233)
    )
    $cb.Positions = @([float]0.0, [float]0.55, [float]1.0)
    $bgBrush.InterpolationColors = $cb
    $g.FillPath($bgBrush, $bgPath)

    # Subtle ambient glow top-left
    $glowPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $glowPath.AddEllipse($pad - $w * 0.15, $pad - $w * 0.25, $w * 0.95, $w * 0.75)
    $g.SetClip($bgPath)
    $glowBrush = New-Object System.Drawing.Drawing2D.PathGradientBrush($glowPath)
    $glowBrush.CenterColor = [System.Drawing.Color]::FromArgb(62, 255, 255, 255)
    $glowBrush.SurroundColors = @([System.Drawing.Color]::FromArgb(0, 255, 255, 255))
    $g.FillPath($glowBrush, $glowPath)
    $g.ResetClip()

    # Inner crisp border highlight
    $rimPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(70, 255, 255, 255), [Math]::Max(1.0, $s * 0.018))
    $rimPath = New-RoundedRectPath ($pad + $s * 0.01) ($pad + $s * 0.01) ($w - $s * 0.02) ($w - $s * 0.02) ($r * 0.96)
    $g.DrawPath($rimPen, $rimPath)

    # Modern Geometric Dashboard / Analytics Bars + Ascending Pulse Line
    $barW = $w * 0.155
    $barR = $barW * 0.34
    $baseY = $pad + $w * 0.78
    $gap = $w * 0.075
    $startX = $pad + ($w - ($barW * 3 + $gap * 2)) / 2.0

    $bars = @(
        @{ x = $startX;                     h = $w * 0.26; alpha = 210 },
        @{ x = $startX + $barW + $gap;      h = $w * 0.40; alpha = 235 },
        @{ x = $startX + ($barW + $gap)*2;  h = $w * 0.54; alpha = 255 }
    )
    foreach ($b in $bars) {
        $by = $baseY - $b.h
        $bp = New-RoundedRectPath $b.x $by $barW $b.h $barR
        $bb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            [System.Drawing.PointF]::new([float]$b.x, [float]$by),
            [System.Drawing.PointF]::new([float]$b.x, [float]$baseY),
            [System.Drawing.Color]::FromArgb($b.alpha, 255, 255, 255),
            [System.Drawing.Color]::FromArgb([int]($b.alpha * 0.82), 207, 250, 254)
        )
        $g.FillPath($bb, $bp)
        $bb.Dispose(); $bp.Dispose()
    }

    # Ascending trend arc + glowing dot above bars
    $pt1 = [System.Drawing.PointF]::new([float]($startX + $barW * 0.5), [float]($baseY - $w * 0.38))
    $pt2 = [System.Drawing.PointF]::new([float]($startX + $barW * 1.5 + $gap), [float]($baseY - $w * 0.50))
    $pt3 = [System.Drawing.PointF]::new([float]($startX + $barW * 2.5 + $gap * 2), [float]($baseY - $w * 0.64))
    $linePen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(245, 165, 243, 252), [float][Math]::Max(1.4, $s * 0.042))
    $linePen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $linePen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $linePen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $g.DrawLines($linePen, @($pt1, $pt2, $pt3))

    $dotR = [Math]::Max(1.6, $s * 0.052)
    $dotBr = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $g.FillEllipse($dotBr, $pt3.X - $dotR, $pt3.Y - $dotR, $dotR * 2, $dotR * 2)

    $dotBr.Dispose(); $linePen.Dispose(); $rimPen.Dispose(); $rimPath.Dispose()
    $glowBrush.Dispose(); $glowPath.Dispose(); $bgBrush.Dispose(); $bgPath.Dispose(); $g.Dispose()
    return $bmp
}

function Render-InterpasesBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [float]$size
    $pad = $s * 0.04
    $w = $s - ($pad * 2)
    $r = $w * 0.24

    # Squircle background gradient: Deep Slate/Indigo -> Teal -> Emerald
    $bgPath = New-RoundedRectPath $pad $pad $w $w $r
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        [System.Drawing.PointF]::new([float]$pad, [float]$pad),
        [System.Drawing.PointF]::new([float]($pad + $w), [float]($pad + $w)),
        [System.Drawing.Color]::FromArgb(255, 17, 24, 39),
        [System.Drawing.Color]::FromArgb(255, 16, 185, 129)
    )
    $cb = New-Object System.Drawing.Drawing2D.ColorBlend
    $cb.Colors = @(
        [System.Drawing.Color]::FromArgb(255, 30, 27, 75),
        [System.Drawing.Color]::FromArgb(255, 13, 148, 136),
        [System.Drawing.Color]::FromArgb(255, 16, 185, 129)
    )
    $cb.Positions = @([float]0.0, [float]0.55, [float]1.0)
    $bgBrush.InterpolationColors = $cb
    $g.FillPath($bgBrush, $bgPath)

    # Top ambient glass highlight
    $glowPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $glowPath.AddEllipse($pad - $w * 0.15, $pad - $w * 0.25, $w * 0.95, $w * 0.75)
    $g.SetClip($bgPath)
    $glowBrush = New-Object System.Drawing.Drawing2D.PathGradientBrush($glowPath)
    $glowBrush.CenterColor = [System.Drawing.Color]::FromArgb(62, 255, 255, 255)
    $glowBrush.SurroundColors = @([System.Drawing.Color]::FromArgb(0, 255, 255, 255))
    $g.FillPath($glowBrush, $glowPath)
    $g.ResetClip()

    # Crisp glass rim
    $rimPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(75, 255, 255, 255), [Math]::Max(1.0, $s * 0.018))
    $rimPath = New-RoundedRectPath ($pad + $s * 0.01) ($pad + $s * 0.01) ($w - $s * 0.02) ($w - $s * 0.02) ($r * 0.96)
    $g.DrawPath($rimPen, $rimPath)

    # Sleek Bidirectional Transfer Arrows (Upper -> Right in pure White, Lower -> Left in luminous Mint)
    $stroke = [Math]::Max(1.8, $s * 0.088)

    # Top arrow (->)
    $penTop = New-Object System.Drawing.Pen([System.Drawing.Color]::White, $stroke)
    $penTop.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $penTop.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $penTop.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    $y1 = $pad + $w * 0.36
    $xL1 = $pad + $w * 0.23
    $xR1 = $pad + $w * 0.77
    $ah = $w * 0.14
    $g.DrawLine($penTop, $xL1, $y1, $xR1, $y1)
    $g.DrawLines($penTop, @(
        [System.Drawing.PointF]::new([float]($xR1 - $ah), [float]($y1 - $ah)),
        [System.Drawing.PointF]::new([float]$xR1, [float]$y1),
        [System.Drawing.PointF]::new([float]($xR1 - $ah), [float]($y1 + $ah))
    ))

    # Bottom arrow (<-)
    $penBot = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(245, 167, 243, 208), $stroke)
    $penBot.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $penBot.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $penBot.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    $y2 = $pad + $w * 0.64
    $xL2 = $pad + $w * 0.23
    $xR2 = $pad + $w * 0.77
    $g.DrawLine($penBot, $xR2, $y2, $xL2, $y2)
    $g.DrawLines($penBot, @(
        [System.Drawing.PointF]::new([float]($xL2 + $ah), [float]($y2 - $ah)),
        [System.Drawing.PointF]::new([float]$xL2, [float]$y2),
        [System.Drawing.PointF]::new([float]($xL2 + $ah), [float]($y2 + $ah))
    ))

    $penTop.Dispose(); $penBot.Dispose(); $rimPen.Dispose(); $rimPath.Dispose()
    $glowBrush.Dispose(); $glowPath.Dispose(); $bgBrush.Dispose(); $bgPath.Dispose(); $g.Dispose()
    return $bmp
}

function Save-MultiSizeIco([string]$outPath, [scriptblock]$renderer, [string]$previewPngPath) {
    $sizes = @(256, 64, 48, 32, 16)
    $frames = @()
    foreach ($sz in $sizes) {
        $bmp = & $renderer $sz
        if ($sz -eq 256 -and $previewPngPath) {
            $bmp.Save($previewPngPath, [System.Drawing.Imaging.ImageFormat]::Png)
        }
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $frames += @{ size = $sz; bytes = $ms.ToArray() }
        $ms.Dispose()
        $bmp.Dispose()
    }

    $icoMs = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($icoMs)
    $bw.Write([uint16]0)               # Reserved
    $bw.Write([uint16]1)               # Type = ICO
    $bw.Write([uint16]$frames.Count)   # Count

    $offset = 6 + (16 * $frames.Count)
    foreach ($f in $frames) {
        $dim = if ($f.size -ge 256) { [byte]0 } else { [byte]$f.size }
        $bw.Write($dim)
        $bw.Write($dim)
        $bw.Write([byte]0)
        $bw.Write([byte]0)
        $bw.Write([uint16]1)
        $bw.Write([uint16]32)
        $bw.Write([uint32]$f.bytes.Length)
        $bw.Write([uint32]$offset)
        $offset += $f.bytes.Length
    }
    foreach ($f in $frames) {
        $bw.Write($f.bytes)
    }
    $bw.Flush()
    [System.IO.File]::WriteAllBytes($outPath, $icoMs.ToArray())
    $bw.Close()
    $icoMs.Dispose()
}

$AppIco = Join-Path $AssetsDir "app.ico"
$IntIco = Join-Path $AssetsDir "interpases.ico"
$ScratchDir = "C:\Users\Josea\.gemini\antigravity\brain\7f5e4e55-b08b-4605-9907-1891f9b2aa63\scratch"
$Prev1 = if (Test-Path $ScratchDir) { Join-Path $ScratchDir "logo_gestion.png" } else { $null }
$Prev2 = if (Test-Path $ScratchDir) { Join-Path $ScratchDir "logo_interpases.png" } else { $null }

Save-MultiSizeIco $AppIco { param($sz) Render-GestionBitmap $sz } $Prev1
Save-MultiSizeIco $IntIco { param($sz) Render-InterpasesBitmap $sz } $Prev2

Write-Host "Iconos generados correctamente:"
Get-Item $AppIco, $IntIco | Select-Object Name, Length | Format-Table -AutoSize
