<#
  Genera el icono de Nexora AI (app, lanzador e instalador) y las imágenes del asistente de instalación.
  Diseño: mosaico Solarized, hexágono cian (ingeniería), prompt de terminal ">_" y destello violeta (agente IA).
  Uso:  powershell -ExecutionPolicy Bypass -File installer\tools\make-icons.ps1
#>
param([string]$Root = (Resolve-Path "$PSScriptRoot\..\..").Path)
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function C([string]$hex, [int]$a = 255) {
    $hex = $hex.TrimStart('#')
    [System.Drawing.Color]::FromArgb($a, [Convert]::ToInt32($hex.Substring(0,2),16), [Convert]::ToInt32($hex.Substring(2,2),16), [Convert]::ToInt32($hex.Substring(4,2),16))
}

function RoundedRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); return $p
}

function Hexagon([float]$cx, [float]$cy, [float]$r) {
    $pts = for ($i = 0; $i -lt 6; $i++) {
        $a = [Math]::PI / 180 * (60 * $i - 90)
        New-Object System.Drawing.PointF ($cx + $r * [Math]::Cos($a)), ($cy + $r * [Math]::Sin($a))
    }
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.AddPolygon([System.Drawing.PointF[]]$pts); return $p
}

function Star([float]$cx, [float]$cy, [float]$r, [float]$inner) {
    $pts = for ($i = 0; $i -lt 8; $i++) {
        $a = [Math]::PI / 4 * $i - [Math]::PI / 2
        $rr = if ($i % 2 -eq 0) { $r } else { $r * $inner }
        New-Object System.Drawing.PointF ($cx + $rr * [Math]::Cos($a)), ($cy + $rr * [Math]::Sin($a))
    }
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.AddPolygon([System.Drawing.PointF[]]$pts); return $p
}

# Dibuja el icono en (ox, oy) con lado s.
function Draw-Icon($g, [float]$ox, [float]$oy, [float]$s, [bool]$tile = $true) {
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $small = $s -le 24
    if ($tile) {
        $pad = if ($small) { 0 } else { $s * 0.04 }
        $rect = RoundedRect ($ox + $pad) ($oy + $pad) ($s - 2 * $pad) ($s - 2 * $pad) ($s * 0.22)
        $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Object System.Drawing.PointF $ox, $oy), (New-Object System.Drawing.PointF ($ox + $s), ($oy + $s)), (C '0A4554'), (C '002B36'))
        $g.FillPath($grad, $rect)
        if (-not $small) { $g.DrawPath((New-Object System.Drawing.Pen (C '2AA198' 90), ([Math]::Max(1, $s * 0.012))), $rect) }
    }
    $cx = $ox + $s * 0.5; $cy = $oy + $s * 0.53
    # Hexágono (tuerca de ingeniería)
    $hexR = $s * $(if ($small) { 0.40 } else { 0.33 })
    $hexPen = New-Object System.Drawing.Pen (C '2AA198'), ([Math]::Max(1.6, $s * 0.058))
    $hexPen.LineJoin = 'Round'
    $g.DrawPath($hexPen, (Hexagon $cx $cy $hexR))
    # Prompt ">_"
    $w = [Math]::Max(1.6, $s * 0.062)
    $chev = New-Object System.Drawing.Pen (C 'FDF6E3'), $w
    $chev.StartCap = 'Round'; $chev.EndCap = 'Round'; $chev.LineJoin = 'Round'
    $u = $hexR
    $g.DrawLines($chev, [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF ($cx - $u * 0.42), ($cy - $u * 0.34)),
        (New-Object System.Drawing.PointF ($cx - $u * 0.06), ($cy)),
        (New-Object System.Drawing.PointF ($cx - $u * 0.42), ($cy + $u * 0.34))))
    $under = New-Object System.Drawing.Pen (C 'B58900'), $w
    $under.StartCap = 'Round'; $under.EndCap = 'Round'
    $g.DrawLine($under, ($cx + $u * 0.08), ($cy + $u * 0.34), ($cx + $u * 0.46), ($cy + $u * 0.34))
    # Destello del agente (IA)
    if (-not $small) {
        $sx = $ox + $s * 0.76; $sy = $oy + $s * 0.22
        $g.FillPath((New-Object System.Drawing.SolidBrush (C '6C71C4')), (Star $sx $sy ($s * 0.13) 0.32))
        $g.FillPath((New-Object System.Drawing.SolidBrush (C '2AA198')), (Star $sx $sy ($s * 0.055) 0.35))
    }
}

function New-Canvas([int]$w, [int]$h) {
    $bmp = New-Object System.Drawing.Bitmap $w, $h, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp); $g.Clear([System.Drawing.Color]::Transparent)
    return @($bmp, $g)
}

function Save-Icon([int]$size, [string]$path, [bool]$tile = $true, [string]$bg = $null) {
    $bmp, $g = New-Canvas $size $size
    if ($bg) { $g.Clear((C $bg)) }
    Draw-Icon $g 0 0 $size $tile
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png); $g.Dispose(); $bmp.Dispose()
}

function Save-Centered([int]$w, [int]$h, [float]$scale, [string]$path, [string]$bg = $null) {
    $bmp, $g = New-Canvas $w $h
    if ($bg) { $g.Clear((C $bg)) }
    $s = [Math]::Min($w, $h) * $scale
    Draw-Icon $g (($w - $s) / 2) (($h - $s) / 2) $s
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png); $g.Dispose(); $bmp.Dispose()
}

# ---------- ICO multi-tamaño (entradas PNG) ----------
$assets = Join-Path $Root 'Assets'
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("nexora-icons-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $tmp | Out-Null
$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
$pngs = foreach ($s in $sizes) { $p = Join-Path $tmp "$s.png"; Save-Icon $s $p; $p }
$ms = New-Object IO.MemoryStream; $bw = New-Object IO.BinaryWriter $ms
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
$datas = foreach ($p in $pngs) { ,[IO.File]::ReadAllBytes($p) }
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $d = $datas[$i]
    $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$d.Length); $bw.Write([uint32]$offset); $offset += $d.Length
}
foreach ($d in $datas) { $bw.Write($d) }
[IO.File]::WriteAllBytes((Join-Path $assets 'AppIcon.ico'), $ms.ToArray())
Copy-Item (Join-Path $tmp '256.png') (Join-Path $assets 'AppIcon-256.png') -Force

# ---------- Recursos del manifiesto (MSIX / menú Inicio) ----------
Save-Icon 88 (Join-Path $assets 'Square44x44Logo.scale-200.png')
Save-Icon 48 (Join-Path $assets 'Square44x44Logo.targetsize-48_altform-lightunplated.png')
Save-Icon 24 (Join-Path $assets 'Square44x44Logo.targetsize-24_altform-unplated.png')
Save-Centered 300 300 0.78 (Join-Path $assets 'Square150x150Logo.scale-200.png')
Save-Centered 620 300 0.70 (Join-Path $assets 'Wide310x150Logo.scale-200.png')
Save-Icon 50 (Join-Path $assets 'StoreLogo.png')
Save-Icon 48 (Join-Path $assets 'LockScreenLogo.scale-200.png')
Save-Centered 1240 600 0.42 (Join-Path $assets 'SplashScreen.scale-200.png') '002B36'

# ---------- Imágenes del asistente de instalación ----------
$wiz = Join-Path $Root 'installer\assets'
New-Item -ItemType Directory -Force $wiz | Out-Null
foreach ($scale in 100, 150, 200) {
    $f = $scale / 100
    $w = [int](164 * $f); $h = [int](314 * $f)
    $bmp, $g = New-Canvas $w $h
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Object System.Drawing.Point 0, 0), (New-Object System.Drawing.Point 0, $h), (C '073642'), (C '002B36'))
    $g.FillRectangle($grad, 0, 0, $w, $h)
    # Retícula hexagonal tenue
    $grid = New-Object System.Drawing.Pen (C '2AA198' 26), ([Math]::Max(1, $f))
    $r = 18 * $f
    for ($row = -1; $row -lt ($h / ($r * 1.5)) + 1; $row++) {
        for ($col = -1; $col -lt ($w / ($r * 1.732)) + 1; $col++) {
            $x = $col * $r * 1.732 + ($(if ($row % 2) { $r * 0.866 } else { 0 })); $y = $row * $r * 1.5
            $g.DrawPath($grid, (Hexagon $x $y $r))
        }
    }
    $icon = 96 * $f
    Draw-Icon $g (($w - $icon) / 2) (70 * $f) $icon
    $g.TextRenderingHint = 'AntiAliasGridFit'
    $fmt = New-Object System.Drawing.StringFormat; $fmt.Alignment = 'Center'
    $g.DrawString('Nexora AI', (New-Object System.Drawing.Font 'Segoe UI Semibold', (15 * $f), ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)), (New-Object System.Drawing.SolidBrush (C 'FDF6E3')), (New-Object System.Drawing.RectangleF 0, (182 * $f), $w, (24 * $f)), $fmt)
    $g.DrawString("Agente de ingeniería`nautónomo", (New-Object System.Drawing.Font 'Segoe UI', (10.5 * $f), ([System.Drawing.FontStyle]::Regular), ([System.Drawing.GraphicsUnit]::Pixel)), (New-Object System.Drawing.SolidBrush (C '93A1A1')), (New-Object System.Drawing.RectangleF 0, (206 * $f), $w, (34 * $f)), $fmt)
    $g.FillRectangle((New-Object System.Drawing.SolidBrush (C '2AA198')), [float](($w - 28 * $f) / 2), [float](250 * $f), [float](28 * $f), [float]([Math]::Max(2, 2 * $f)))
    $bmp.Save((Join-Path $wiz "wizard-$scale.png"), [System.Drawing.Imaging.ImageFormat]::Png); $g.Dispose(); $bmp.Dispose()

    $sz = [int](55 * $f)
    Save-Icon $sz (Join-Path $wiz "wizard-small-$scale.png")
}

# Fondo de las páginas del asistente: Solarized Base03 con retícula muy tenue.
$bmp, $g = New-Canvas 1200 900
$g.Clear((C '002B36'))
$grid = New-Object System.Drawing.Pen (C '2AA198' 14), 1.2
for ($row = -1; $row -lt 30; $row++) { for ($col = -1; $col -lt 30; $col++) {
    $r = 34; $x = $col * $r * 1.732 + ($(if ($row % 2) { $r * 0.866 } else { 0 })); $y = $row * $r * 1.5
    $g.DrawPath($grid, (Hexagon $x $y $r)) } }
$bmp.Save((Join-Path $wiz 'wizard-back.png'), [System.Drawing.Imaging.ImageFormat]::Png); $g.Dispose(); $bmp.Dispose()

Remove-Item $tmp -Recurse -Force
"Iconos generados en $assets y $wiz"
