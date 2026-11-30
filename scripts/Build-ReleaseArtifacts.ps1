# File: Project-LightWatch-App/scripts/Build-ReleaseArtifacts.ps1
# Purpose: Builds BOTH release flavors in one shot (Portable ZIP + Singular Inno Setup Installer).

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = '0.2.5-beta-1'

Stop-Process -Name LightWatch -Force -ErrorAction SilentlyContinue

# 1. Run core unit tests first
dotnet test (Join-Path $root 'tests\LightWatch.Core.Tests\LightWatch.Core.Tests.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw 'Core unit tests failed.' }

# 2. Render branded installer artwork & build Portable ZIP
& (Join-Path $PSScriptRoot 'Generate-InstallerArt.ps1')
& (Join-Path $PSScriptRoot 'Publish-PreAlpha.ps1')

# 3. Compile the singular Inno Setup .exe installer
$isccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    throw 'Inno Setup 6 (ISCC.exe) not found. Install via: winget install JRSoftware.InnoSetup'
}

Write-Host '[INFO] Compiling singular Inno Setup installer...' -ForegroundColor Cyan
& $iscc (Join-Path $PSScriptRoot 'LightWatch.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }

$setupExe = Join-Path $root ("publish\LightWatch-Setup-v" + $version + "-win-x64.exe")
$setupMb = (Get-Item -LiteralPath $setupExe).Length / 1MB
Write-Host ("[DONE] Singular Installer ({0:N2} MB): {1}" -f $setupMb, $setupExe) -ForegroundColor Green
