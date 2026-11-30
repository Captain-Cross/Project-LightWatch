# File: Project-LightWatch-App/scripts/Build-ReleaseArtifacts.ps1
# Purpose: Builds BOTH release flavors in one shot:
#          1. publish\LightWatch-Portable-v2.4-win-x64.zip  (Portable ZIP)
#          2. publish\LightWatch-Setup-v2.4-win-x64.exe     (Single-file Inno Setup Installer)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

Stop-Process -Name LightWatch -Force -ErrorAction SilentlyContinue

# 1. Run core unit tests first
dotnet test (Join-Path $root 'tests\LightWatch.Core.Tests\LightWatch.Core.Tests.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw "Core unit tests failed." }

# 2. Build the slim Portable ZIP + staged folder
& (Join-Path $PSScriptRoot 'Publish-PreAlpha.ps1')

# 3. Compile the singular Inno Setup .exe installer
$isccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    throw "Inno Setup 6 (ISCC.exe) not found. Install via: winget install JRSoftware.InnoSetup"
}

Write-Host "[INFO] Compiling singular Inno Setup installer..." -ForegroundColor Cyan
& $iscc (Join-Path $PSScriptRoot 'LightWatch.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed." }

$setupExe = Join-Path $root 'publish\LightWatch-Setup-v2.4-win-x64.exe'
$setupMb = (Get-Item $setupExe).Length / 1MB
Write-Host ("[DONE] Singular Installer ({0:N2} MB): {1}" -f $setupMb, $setupExe) -ForegroundColor Green