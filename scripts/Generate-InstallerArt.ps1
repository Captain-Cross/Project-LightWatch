# File: Project-LightWatch-App/scripts/Generate-InstallerArt.ps1
# Purpose: Renders crisp HiDPI 24-bit BMP wizard artwork for Inno Setup 6 using
#          Assets\LightWatchLogo.png and the Domina Obsidian / Cyan / Gold palette.

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$logoPath = Join-Path $root 'src\LightWatch.App\Assets\LightWatchLogo.png'
$outDir = Join-Path $root 'scripts\installer_art'
New-Item -Path $outDir -ItemType Directory -Force | Out-Null

$sidebarPath = Join-Path $outDir 'wizard_sidebar.bmp'
$smallPath   = Join-Path $outDir 'wizard_small.bmp'

$logo = [System.Drawing.Image]::FromFile($logoPath)

try {
    # 1. Left Wizard Sidebar (328x628 24-bit BMP — 2x HiDPI crisp)
    $bmp = New-Object System.Drawing.Bitmap 328, 628, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit

    $bgRect = New-Object System.Drawing.Rectangle 0, 0, 328, 628
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $bgRect,
        [System.Drawing.Color]::FromArgb(14, 24, 42),
        [System.Drawing.Color]::FromArgb(7, 12, 22),
        115.0)
    $customSidebar = Join-Path $outDir 'sidebar_source.png'
    if (Test-Path $customSidebar) {
        $bgImg = [System.Drawing.Image]::FromFile($customSidebar)
        $g.DrawImage($bgImg, $bgRect)
        $bgImg.Dispose()
        $scrim = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(115, 7, 12, 22))
        $g.FillRectangle($scrim, $bgRect)
    } else {
        $g.FillRectangle($bgBrush, $bgRect)
    }

    # Subtle angular Vishkar Hard Light grid lines
    $cyanPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(42, 40, 200, 255), 1.5)
    $goldPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(70, 217, 179, 95), 1.5)
    $g.DrawLine($cyanPen, 0, 120, 328, 30)
    $g.DrawLine($cyanPen, 0, 500, 328, 410)
    $g.DrawLine($goldPen, 0, 520, 328, 430)
    $g.DrawLine($goldPen, 325, 0, 325, 628)

    # Centered Logo
    $g.DrawImage($logo, 94, 150, 140, 140)

    # Title & Tagline
    $titleFont = New-Object System.Drawing.Font('Segoe UI', 15, [System.Drawing.FontStyle]::Bold)
    $subFont   = New-Object System.Drawing.Font('Segoe UI', 9.5, [System.Drawing.FontStyle]::Regular)
    $goldBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(217, 179, 95))
    $ivoryBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(244, 241, 234))
    $mutedBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(159, 176, 199))
    $fmt = New-Object System.Drawing.StringFormat
    $fmt.Alignment = [System.Drawing.StringAlignment]::Center

    $g.DrawString('PROJECT LIGHTWATCH', $titleFont, $ivoryBrush, (New-Object System.Drawing.RectangleF 12, 312, 304, 34), $fmt)
    $g.DrawString('HARD LIGHT ROUTING ENGINE', $subFont, $goldBrush, (New-Object System.Drawing.RectangleF 12, 346, 304, 24), $fmt)
    $g.DrawString('Native Windows Filtering Platform', $subFont, $mutedBrush, (New-Object System.Drawing.RectangleF 12, 540, 304, 22), $fmt)
    $g.DrawString('100% Open Source (GPL-3.0)', $subFont, $mutedBrush, (New-Object System.Drawing.RectangleF 12, 562, 304, 22), $fmt)

    $bmp.Save($sidebarPath, [System.Drawing.Imaging.ImageFormat]::Bmp)
    $g.Dispose(); $bmp.Dispose()

    # 2. Top-Right Small Header Icon (110x116 24-bit BMP)
    $sbmp = New-Object System.Drawing.Bitmap 110, 116, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $sg = [System.Drawing.Graphics]::FromImage($sbmp)
    $sg.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $sg.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $sg.Clear([System.Drawing.Color]::FromArgb(12, 20, 34))
    $sg.DrawImage($logo, 15, 18, 80, 80)
    $sbmp.Save($smallPath, [System.Drawing.Imaging.ImageFormat]::Bmp)
    $sg.Dispose(); $sbmp.Dispose()

    Write-Host ('[OK] Generated branded Inno Setup artwork in ' + $outDir) -ForegroundColor Green
}
finally {
    $logo.Dispose()
}