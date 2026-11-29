# File: Project-LightWatch-App/scripts/Setup-Phase22Assets.ps1
# Purpose: Phase 2.2 Pass A asset generator:
#          1. Downloads public-domain Natural Earth 1:110m land GeoJSON and renders a glowing
#             Vishkar Hard Light 1000x500 SVG world map (Assets\Map\world_map.svg).
#          2. Aligns data/servers.json map_x/map_y to the exact projection & adds 137.221.112.0/24 to gsg1.
#          3. Renders Locked Logo #3 (Panopticon Diamond-Eye inside Broken Utopaea Ring) to
#             Assets\LightWatchLogo.png (512x512) and multi-size Assets\LightWatch.ico.
#          4. Synthesizes crisp futuristic Hard Light HUD chime WAVs into Assets\Audio\.

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$inv = [System.Globalization.CultureInfo]::InvariantCulture

$assetsDir = Join-Path $root 'src\LightWatch.App\Assets'
$mapDir    = Join-Path $assetsDir 'Map'
$audioDir  = Join-Path $assetsDir 'Audio'
New-Item -Path $mapDir -ItemType Directory -Force | Out-Null
New-Item -Path $audioDir -ItemType Directory -Force | Out-Null

# =============================================================================
# 1. Build Real Natural Earth 1:110m Holographic Vector World Map (world_map.svg)
# =============================================================================
Write-Host "[1/4] Downloading Natural Earth 1:110m land coastlines..." -ForegroundColor Cyan
$geoUrl = 'https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/ne_110m_land.geojson'
$geoRaw = (Invoke-WebRequest -Uri $geoUrl -UseBasicParsing).Content | ConvertFrom-Json

$pathBuilder = [System.Text.StringBuilder]::new()

function Add-RingPath {
    param($Ring)
    if ($null -eq $Ring -or $Ring.Count -lt 3) { return }

    # Skip Antarctica (below -58 deg) so playable continents fill the 1000x500 viewport cleanly
    $latSum = 0.0
    foreach ($pt in $Ring) { $latSum += [double]$pt[1] }
    if (($latSum / $Ring.Count) -lt -58.0) { return }

    $first = $true
    foreach ($pt in $Ring) {
        $lon = [double]$pt[0]
        $lat = [Math]::Max(-58.0, [Math]::Min(82.0, [double]$pt[1]))
        $x = [Math]::Round((($lon + 180.0) / 360.0) * 1000.0, 1)
        $y = [Math]::Round(((82.0 - $lat) / 140.0) * 500.0, 1)
        $xs = $x.ToString('0.0', $inv)
        $ys = $y.ToString('0.0', $inv)
        if ($first) {
            [void]$pathBuilder.Append("M$xs,$ys")
            $first = $false
        } else {
            [void]$pathBuilder.Append("L$xs,$ys")
        }
    }
    [void]$pathBuilder.Append('Z ')
}

foreach ($feat in $geoRaw.features) {
    $geom = $feat.geometry
    if ($geom.type -eq 'Polygon') {
        foreach ($ring in $geom.coordinates) { Add-RingPath $ring }
    } elseif ($geom.type -eq 'MultiPolygon') {
        foreach ($poly in $geom.coordinates) {
            foreach ($ring in $poly) { Add-RingPath $ring }
        }
    }
}

$landPathData = $pathBuilder.ToString().Trim()

$gridBuilder = [System.Text.StringBuilder]::new()
for ($gx = 0; $gx -le 1000; $gx += 50) {
    [void]$gridBuilder.AppendLine("    <line x1=`"$gx`" y1=`"0`" x2=`"$gx`" y2=`"500`" stroke=`"#28C8FF`" stroke-opacity=`"0.07`" stroke-width=`"0.7`"/>")
}
for ($gy = 0; $gy -le 500; $gy += 50) {
    [void]$gridBuilder.AppendLine("    <line x1=`"0`" y1=`"$gy`" x2=`"1000`" y2=`"$gy`" stroke=`"#28C8FF`" stroke-opacity=`"0.07`" stroke-width=`"0.7`"/>")
}

$svgContent = @"
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1000 500" width="1000" height="500">
  <defs>
    <radialGradient id="oceanGlow" cx="52%" cy="45%" r="65%">
      <stop offset="0%" stop-color="#0E2238" stop-opacity="0.72"/>
      <stop offset="60%" stop-color="#091321" stop-opacity="0.88"/>
      <stop offset="100%" stop-color="#060B14" stop-opacity="0.96"/>
    </radialGradient>
    <linearGradient id="landFill" x1="0%" y1="0%" x2="0%" y2="100%">
      <stop offset="0%" stop-color="#15324B" stop-opacity="0.85"/>
      <stop offset="100%" stop-color="#0B1C2D" stop-opacity="0.92"/>
    </linearGradient>
  </defs>

  <rect width="1000" height="500" fill="url(#oceanGlow)"/>

  <g>
$($gridBuilder.ToString().TrimEnd())
    <line x1="0" y1="292.9" x2="1000" y2="292.9" stroke="#28C8FF" stroke-opacity="0.18" stroke-width="0.9" stroke-dasharray="4 4"/>
    <line x1="500" y1="0" x2="500" y2="500" stroke="#28C8FF" stroke-opacity="0.14" stroke-width="0.9" stroke-dasharray="4 4"/>
  </g>

  <path d="$landPathData" fill="none" stroke="#28C8FF" stroke-opacity="0.22" stroke-width="3.0" stroke-linejoin="round"/>
  <path d="$landPathData" fill="url(#landFill)" stroke="#52D9FF" stroke-opacity="0.86" stroke-width="0.95" stroke-linejoin="round"/>
</svg>
"@

$mapSvgPath = Join-Path $mapDir 'world_map.svg'
Set-Content -LiteralPath $mapSvgPath -Value $svgContent -Encoding UTF8
Write-Host "[OK] Built Natural Earth vector map: $mapSvgPath" -ForegroundColor Green

# =============================================================================
# 2. Align data/servers.json Coordinates & Add Newly Discovered gsg1 Subnet
# =============================================================================
Write-Host "[2/4] Updating data/servers.json map coordinates & gsg1 spillover subnet..." -ForegroundColor Cyan
$dbPath = Join-Path $root 'data\servers.json'
$coords = @{
    'lax1'  = @{ x = 0.172; y = 0.343 }
    'ord1'  = @{ x = 0.257; y = 0.287 }
    'gbr1'  = @{ x = 0.371; y = 0.754 }
    'ams1'  = @{ x = 0.498; y = 0.190 }
    'cdg1'  = @{ x = 0.486; y = 0.256 }
    'gew2'  = @{ x = 0.542; y = 0.228 }
    'gen1'  = @{ x = 0.576; y = 0.153 }
    'gmec2' = @{ x = 0.614; y = 0.422 }
    'mes1'  = @{ x = 0.666; y = 0.382 }
    'gsg1'  = @{ x = 0.788; y = 0.576 }
    'tpe1'  = @{ x = 0.838; y = 0.407 }
    'icn1'  = @{ x = 0.853; y = 0.317 }
    'gtk1'  = @{ x = 0.896; y = 0.331 }
    'syd2'  = @{ x = 0.920; y = 0.828 }
}

$db = Get-Content -LiteralPath $dbPath -Raw | ConvertFrom-Json
foreach ($dc in $db.datacenters) {
    if ($coords.ContainsKey($dc.code)) {
        $dc | Add-Member -NotePropertyName 'map_x' -NotePropertyValue $coords[$dc.code].x -Force
        $dc | Add-Member -NotePropertyName 'map_y' -NotePropertyValue $coords[$dc.code].y -Force
    }
    if ($dc.code -eq 'gsg1') {
        $v4 = [System.Collections.Generic.List[string]]::new()
        foreach ($c in $dc.cidrs_v4) { $v4.Add($c) }
        if (-not $v4.Contains('137.221.112.0/24')) {
            $v4.Add('137.221.112.0/24')
            $dc.cidrs_v4 = $v4.ToArray()
        }
    }
}
$db | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $dbPath -Encoding UTF8
Write-Host "[OK] Updated servers.json coordinates and verified 137.221.112.0/24 under gsg1." -ForegroundColor Green

# =============================================================================
# 3. Render Locked Logo #3 (Panopticon Diamond-Eye) -> PNG + Multi-Size .ICO
# =============================================================================
Write-Host "[3/4] Generating Locked Logo #3 (LightWatchLogo.png + LightWatch.ico)..." -ForegroundColor Cyan
$logoHelper = Join-Path $env:TEMP 'lw_render_logo3.ps1'
@'
param([string]$OutDir)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function Render-Logo3Bitmap {
    param([int]$Size)
    $bmp = [System.Drawing.Bitmap]::new($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    [float]$s  = $Size
    [float]$cx = $s * 0.5
    [float]$cy = $s * 0.5

    # 1. Deep Obsidian Rounded-Square Badge Background
    [float]$pad = $s * 0.04
    [float]$w   = $s - ($pad * 2.0)
    [float]$r   = $s * 0.22
    $bgPath = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $bgPath.AddArc($pad, $pad, $r, $r, 180.0, 90.0)
    $bgPath.AddArc(($pad + $w - $r), $pad, $r, $r, 270.0, 90.0)
    $bgPath.AddArc(($pad + $w - $r), ($pad + $w - $r), $r, $r, 0.0, 90.0)
    $bgPath.AddArc($pad, ($pad + $w - $r), $r, $r, 90.0, 90.0)
    $bgPath.CloseFigure()

    $bgBrush = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
        [System.Drawing.PointF]::new(0.0, 0.0),
        [System.Drawing.PointF]::new($s, $s),
        [System.Drawing.Color]::FromArgb(255, 16, 24, 38),
        [System.Drawing.Color]::FromArgb(255, 8, 12, 20))
    $g.FillPath($bgBrush, $bgPath)

    $edgePen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(110, 40, 200, 255), [float][Math]::Max(1.0, $s * 0.014))
    $g.DrawPath($edgePen, $bgPath)

    # 2. Soft Cyan Radial Core Glow
    [float]$glowR = $s * 0.36
    $glowPath = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $glowPath.AddEllipse(($cx - $glowR), ($cy - $glowR), ($glowR * 2.0), ($glowR * 2.0))
    $glowBrush = [System.Drawing.Drawing2D.PathGradientBrush]::new($glowPath)
    $glowBrush.CenterColor = [System.Drawing.Color]::FromArgb(115, 40, 200, 255)
    $glowBrush.SurroundColors = [System.Drawing.Color[]]@([System.Drawing.Color]::FromArgb(0, 40, 200, 255))
    $g.FillPath($glowBrush, $glowPath)

    # 3. Broken Utopaea Ring (Ceramic Ivory White Outer Arcs)
    [float]$ringR = $s * 0.33
    $ringRect = [System.Drawing.RectangleF]::new(($cx - $ringR), ($cy - $ringR), ($ringR * 2.0), ($ringR * 2.0))
    $whitePen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(255, 244, 241, 234), [float][Math]::Max(1.8, $s * 0.068))
    $whitePen.StartCap = [System.Drawing.Drawing2D.LineCap]::Flat
    $whitePen.EndCap = [System.Drawing.Drawing2D.LineCap]::Flat
    $g.DrawArc($whitePen, $ringRect, -70.0, 140.0)
    $g.DrawArc($whitePen, $ringRect, 110.0, 140.0)

    # 4. Brushed Vishkar Gold Inner Trim Arcs
    [float]$goldR = $s * 0.275
    $goldRect = [System.Drawing.RectangleF]::new(($cx - $goldR), ($cy - $goldR), ($goldR * 2.0), ($goldR * 2.0))
    $goldPen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(255, 217, 179, 95), [float][Math]::Max(1.2, $s * 0.028))
    $g.DrawArc($goldPen, $goldRect, -64.0, 128.0)
    $g.DrawArc($goldPen, $goldRect, 116.0, 128.0)

    # 5. Panopticon Hard Light Faceted Diamond-Eye (Electric Cyan)
    [float]$dw = $s * 0.19
    [float]$dh = $s * 0.285
    $top    = [System.Drawing.PointF]::new($cx, ($cy - $dh))
    $right  = [System.Drawing.PointF]::new(($cx + $dw), $cy)
    $bottom = [System.Drawing.PointF]::new($cx, ($cy + $dh))
    $left   = [System.Drawing.PointF]::new(($cx - $dw), $cy)
    $center = [System.Drawing.PointF]::new($cx, $cy)

    $bTL = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 115, 238, 255))
    $bTR = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 40, 200, 255))
    $bBL = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 26, 172, 238))
    $bBR = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 14, 130, 205))

    $g.FillPolygon($bTL, [System.Drawing.PointF[]]@($top, $center, $left))
    $g.FillPolygon($bTR, [System.Drawing.PointF[]]@($top, $right, $center))
    $g.FillPolygon($bBL, [System.Drawing.PointF[]]@($left, $center, $bottom))
    $g.FillPolygon($bBR, [System.Drawing.PointF[]]@($center, $right, $bottom))

    # Inner Crystalline Beacon Core
    [float]$iw = $s * 0.068
    [float]$ih = $s * 0.145
    $innerPts = [System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new($cx, ($cy - $ih)),
        [System.Drawing.PointF]::new(($cx + $iw), $cy),
        [System.Drawing.PointF]::new($cx, ($cy + $ih)),
        [System.Drawing.PointF]::new(($cx - $iw), $cy)
    )
    $coreBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(245, 232, 252, 255))
    $g.FillPolygon($coreBrush, $innerPts)

    $facetPen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(210, 186, 246, 255), [float][Math]::Max(1.0, $s * 0.013))
    $g.DrawPolygon($facetPen, [System.Drawing.PointF[]]@($top, $right, $bottom, $left))

    $g.Dispose()
    return $bmp
}

# Save 512x512 crisp PNG for Title Bar & In-App Branding
$png512 = Render-Logo3Bitmap 512
$pngPath = Join-Path $OutDir 'LightWatchLogo.png'
$png512.Save($pngPath, [System.Drawing.Imaging.ImageFormat]::Png)
$png512.Dispose()

# Pack Multi-Resolution PNG-in-ICO (16, 24, 32, 48, 64, 256)
$sizes = @(16, 24, 32, 48, 64, 256)
$frames = @()
foreach ($sz in $sizes) {
    $b = Render-Logo3Bitmap $sz
    $ms = [System.IO.MemoryStream]::new()
    $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $frames += ,@($sz, $ms.ToArray())
    $ms.Dispose()
    $b.Dispose()
}

$icoPath = Join-Path $OutDir 'LightWatch.ico'
$fs = [System.IO.File]::Open($icoPath, [System.IO.FileMode]::Create)
$bw = [System.IO.BinaryWriter]::new($fs)
$bw.Write([uint16]0)
$bw.Write([uint16]1)
$bw.Write([uint16]$frames.Count)

$offset = 6 + (16 * $frames.Count)
foreach ($fr in $frames) {
    $sz = [int]$fr[0]
    $bytes = [byte[]]$fr[1]
    $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]$bytes.Length)
    $bw.Write([uint32]$offset)
    $offset += $bytes.Length
}
foreach ($fr in $frames) {
    $bw.Write([byte[]]$fr[1])
}
$bw.Dispose()
$fs.Dispose()
'@ | Set-Content -LiteralPath $logoHelper -Encoding UTF8

powershell.exe -NoProfile -ExecutionPolicy Bypass -File $logoHelper $assetsDir
$exitCode = $LASTEXITCODE
Remove-Item -LiteralPath $logoHelper -Force -ErrorAction SilentlyContinue
if ($exitCode -ne 0) { throw "Logo generator failed with exit code $exitCode." }
Write-Host "[OK] Created Assets\LightWatchLogo.png and Assets\LightWatch.ico" -ForegroundColor Green

# =============================================================================
# 4. Synthesize Overwatch-Style Hard Light HUD Chime WAVs (Zero Dependencies)
# =============================================================================
Write-Host "[4/4] Synthesizing Overwatch-style Hard Light HUD chimes..." -ForegroundColor Cyan

function Write-HardLightChimeWav {
    param(
        [string]$FilePath,
        [double[]]$NotesHz,
        [double]$NoteSeconds = 0.085,
        [double]$TailSeconds = 0.16
    )
    $sr = 44100
    $totalSec = ($NotesHz.Count * $NoteSeconds) + $TailSeconds
    $totalSamples = [int]($sr * $totalSec)
    $pcm = New-Object short[] $totalSamples

    for ($n = 0; $n -lt $NotesHz.Count; $n++) {
        $f = $NotesHz[$n]
        $startSample = [int]($n * $NoteSeconds * $sr)
        $durSamples = [int](($NoteSeconds + $TailSeconds) * $sr)
        for ($i = 0; $i -lt $durSamples; $i++) {
            $idx = $startSample + $i
            if ($idx -ge $totalSamples) { break }
            $t = $i / [double]$sr
            $attack = [Math]::Min(1.0, $t / 0.008)
            $decay = [Math]::Exp(-$t * 14.0)
            $env = $attack * $decay
            $val = (0.78 * [Math]::Sin(2.0 * [Math]::PI * $f * $t)) + (0.22 * [Math]::Sin(4.0 * [Math]::PI * $f * $t))
            $sample = [int]$pcm[$idx] + [int]([Math]::Round($val * $env * 14500.0))
            $pcm[$idx] = [short][Math]::Max(-32767, [Math]::Min(32767, $sample))
        }
    }

    $dataBytes = $totalSamples * 2
    $fs = [System.IO.File]::Open($FilePath, [System.IO.FileMode]::Create)
    $bw = [System.IO.BinaryWriter]::new($fs)
    $bw.Write([System.Text.Encoding]::ASCII.GetBytes('RIFF'))
    $bw.Write([int](36 + $dataBytes))
    $bw.Write([System.Text.Encoding]::ASCII.GetBytes('WAVEfmt '))
    $bw.Write([int]16)
    $bw.Write([int16]1)
    $bw.Write([int16]1)
    $bw.Write([int]$sr)
    $bw.Write([int]($sr * 2))
    $bw.Write([int16]2)
    $bw.Write([int16]16)
    $bw.Write([System.Text.Encoding]::ASCII.GetBytes('data'))
    $bw.Write([int]$dataBytes)
    foreach ($sVal in $pcm) { $bw.Write($sVal) }
    $bw.Dispose()
    $fs.Dispose()
}

Write-HardLightChimeWav (Join-Path $audioDir 'ow_notify.wav')  @(880.0, 1318.5) 0.075 0.16
Write-HardLightChimeWav (Join-Path $audioDir 'ow_launch.wav')  @(523.25, 659.25, 1046.5) 0.08 0.22
Write-HardLightChimeWav (Join-Path $audioDir 'ow_close.wav')   @(659.25, 440.0) 0.09 0.18
Write-HardLightChimeWav (Join-Path $audioDir 'ow_party.wav')   @(587.33, 783.99, 1174.66) 0.07 0.20
Write-HardLightChimeWav (Join-Path $audioDir 'ow_confirm.wav') @(783.99, 1046.5) 0.07 0.16
Write-HardLightChimeWav (Join-Path $audioDir 'ow_panic.wav')   @(987.77, 493.88) 0.085 0.18

Write-Host "[OK] Phase 2.2 Pass A assets complete!" -ForegroundColor Green