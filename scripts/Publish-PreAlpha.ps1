# File: Project-LightWatch-App/scripts/Publish-PreAlpha.ps1
# Purpose: Builds a clean, noob-proof 1-EXE shareable Pre-Alpha ZIP for friends:
#          Root folder contains ONLY LightWatch.exe (tiny native stub with Logo #3),
#          README.txt, and app\ (pruned en-US-only self-contained WinUI 3 + .NET 10 runtime).

$ErrorActionPreference = 'Stop'
$root    = Split-Path -Parent $PSScriptRoot
$pkgDir  = Join-Path $root 'publish\LightWatch-PreAlpha-v2.3-win-x64'
$appDir  = Join-Path $pkgDir 'app'
$zipPath = Join-Path $root 'publish\LightWatch-PreAlpha-v2.3-win-x64.zip'
$icoPath = Join-Path $root 'src\LightWatch.App\Assets\LightWatch.ico'

Write-Host "[1/5] Cleaning previous pre-alpha output..." -ForegroundColor Cyan
Remove-Item $pkgDir, $zipPath -Recurse -Force -ErrorAction SilentlyContinue
New-Item -Path $appDir -ItemType Directory -Force | Out-Null

Write-Host "[2/5] Publishing self-contained Release win-x64 into app\..." -ForegroundColor Cyan
dotnet publish (Join-Path $root 'src\LightWatch.App\LightWatch.App.csproj') `
    -c Release -r win-x64 --self-contained true `
    -p:PublishReadyToRun=false `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $appDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

Write-Host "[3/5] Pruning debug symbols, personal folders & ~60 unused locale folders..." -ForegroundColor Cyan
Get-ChildItem $appDir -Filter '*.pdb' -Recurse | Remove-Item -Force
@('config', 'exports', 'logs') | ForEach-Object {
    Remove-Item (Join-Path $appDir $_) -Recurse -Force -ErrorAction SilentlyContinue
}
@('data\local_history.json', 'data\cloud_ranges_cache.json') | ForEach-Object {
    Remove-Item (Join-Path $appDir $_) -Force -ErrorAction SilentlyContinue
}

# Remove non-en-US Windows App SDK satellite locale folders (e.g. ar-SA, as-IN, zh-CN...)
Get-ChildItem $appDir -Directory | Where-Object {
    $_.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)+$' -and $_.Name -ne 'en-US'
} | Remove-Item -Recurse -Force

# Ensure .pri resource index is present in app\
$priFiles = Get-ChildItem $appDir -Filter '*.pri' -ErrorAction SilentlyContinue
if (-not $priFiles) {
    $fallbackPri = Get-ChildItem (Join-Path $root 'src\LightWatch.App\obj\Release'), (Join-Path $root 'src\LightWatch.App\bin\Release') `
        -Filter '*.pri' -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -in @('LightWatch.pri', 'resources.pri') } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $fallbackPri) { throw "Missing LightWatch.pri / resources.pri in Release output." }
    Copy-Item $fallbackPri.FullName -Destination (Join-Path $appDir $fallbackPri.Name) -Force
}

foreach ($req in @('LightWatch.exe', 'data\servers.json', 'Assets\LightWatch.ico', 'Assets\Map\world_map.svg')) {
    if (-not (Test-Path (Join-Path $appDir $req))) {
        throw "Missing required file in app\: $req"
    }
}

Write-Host "[4/5] Building clean root LightWatch.exe launcher with Logo #3..." -ForegroundColor Cyan
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "Built-in .NET Framework csc.exe not found at $csc" }

$stubCs = Join-Path $env:TEMP 'LightWatchRootLauncher.cs'
@'
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string appDir = Path.Combine(baseDir, "app");
        string targetExe = Path.Combine(appDir, "LightWatch.exe");

        if (!File.Exists(targetExe))
        {
            return 1;
        }

        var sb = new StringBuilder();
        foreach (string a in args)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
        }

        var psi = new ProcessStartInfo
        {
            FileName = targetExe,
            Arguments = sb.ToString(),
            WorkingDirectory = appDir,
            UseShellExecute = true
        };

        try
        {
            Process.Start(psi);
            return 0;
        }
        catch
        {
            return 1;
        }
    }
}
'@ | Set-Content -LiteralPath $stubCs -Encoding UTF8

$rootExe = Join-Path $pkgDir 'LightWatch.exe'
& $csc /nologo /target:winexe /optimize+ /platform:x64 /win32icon:$icoPath /out:$rootExe $stubCs
$cscExit = $LASTEXITCODE
Remove-Item $stubCs -Force -ErrorAction SilentlyContinue
if ($cscExit -ne 0) { throw "Root launcher compilation failed." }

# Write concise Quick Start README.txt
@"
PROJECT LIGHTWATCH — PRE-ALPHA v2.3 (Windows 11 x64)
====================================================
1. Extract this ENTIRE folder before running (do not run from inside the ZIP).
2. Double-click LightWatch.exe right here in this folder.
   - If Windows SmartScreen appears, click "More info" -> "Run anyway".
   - Approve the UAC prompt (required for Windows Filtering Platform server routing).
3. Click "Test Ping", click your preferred servers (Green), and launch Overwatch.
4. Emergency Panic Reset anytime (even in-game): Right Ctrl + Right Alt + Left Arrow.

Note: Keep the 'app' folder next to LightWatch.exe — all runtime files live inside it.
"@ | Set-Content -LiteralPath (Join-Path $pkgDir 'README.txt') -Encoding UTF8

Write-Host "[5/5] Compressing clean Pre-Alpha ZIP..." -ForegroundColor Cyan
Compress-Archive -Path $pkgDir -DestinationPath $zipPath -CompressionLevel Optimal

$rootItems = (Get-ChildItem $pkgDir).Name -join ', '
$zipSizeMb = (Get-Item $zipPath).Length / 1MB
Write-Host ""
Write-Host "[DONE] Root folder items: $rootItems" -ForegroundColor Green
Write-Host ("[DONE] Shareable ZIP ({0:N2} MB): {1}" -f $zipSizeMb, $zipPath) -ForegroundColor Green