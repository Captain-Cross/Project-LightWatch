# File: Project-LightWatch-App/scripts/Publish-PreAlpha.ps1
# Purpose: Builds a slim, self-contained Portable ZIP (Flavor 2) for Windows 11 x64:
#          Root folder contains ONLY LightWatch.exe (tiny native stub with Logo #3),
#          README.txt, and app\ (pruned en-US-only runtime with ~69 MB of unused
#          WinAppSDK AI/ONNX/DirectML/Widgets/Search/Debug bloat removed).

$ErrorActionPreference = 'Stop'
$root    = Split-Path -Parent $PSScriptRoot
$version = '0.2.6-beta-1'
$pkgDir  = Join-Path $root "publish\LightWatch-Portable-v$version-win-x64"
$appDir  = Join-Path $pkgDir 'app'
$zipPath = Join-Path $root "publish\LightWatch-Portable-v$version-win-x64.zip"
$icoPath = Join-Path $root 'src\LightWatch.App\Assets\LightWatch.ico'

Write-Host "[1/5] Cleaning previous portable output..." -ForegroundColor Cyan
Remove-Item $pkgDir, $zipPath -Recurse -Force -ErrorAction SilentlyContinue
New-Item -Path $appDir -ItemType Directory -Force | Out-Null

Write-Host "[2/5] Publishing self-contained Release win-x64 into app\..." -ForegroundColor Cyan
dotnet publish (Join-Path $root 'src\LightWatch.App\LightWatch.App.csproj') `
    -c Release -r win-x64 --self-contained true `
    -p:Platform=x64 `
    -p:PublishReadyToRun=false `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $appDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

Write-Host "[3/5] Pruning debug symbols, unused WinAppSDK AI/ONNX/Widgets bloat & extra locales..." -ForegroundColor Cyan
Get-ChildItem $appDir -Filter '*.pdb' -Recurse | Remove-Item -Force
@('config', 'exports', 'logs') | ForEach-Object {
    Remove-Item (Join-Path $appDir $_) -Recurse -Force -ErrorAction SilentlyContinue
}
@('data\local_history.json', 'data\cloud_ranges_cache.json') | ForEach-Object {
    Remove-Item (Join-Path $appDir $_) -Force -ErrorAction SilentlyContinue
}

# Remove non-en-US satellite locale folders
Get-ChildItem $appDir -Directory | Where-Object {
    $_.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)+$' -and $_.Name -ne 'en-US'
} | Remove-Item -Recurse -Force

# Keep all WinAppSDK DLLs referenced by LightWatch.deps.json intact (only .pdb and extra locales are pruned)

# Ensure .pri resource index is present in app\
$priFiles = Get-ChildItem $appDir -Filter '*.pri' -ErrorAction SilentlyContinue
if (-not $priFiles) {
    $fallbackPri = Get-ChildItem (Join-Path $root 'src\LightWatch.App\obj'), (Join-Path $root 'src\LightWatch.App\bin') `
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

Write-Host "Pruning bundled servers.json (LWS-first) & debug dump DLLs...

# Strip bundled servers.json (LWS-first zero-hardcoded IP database) & unused crash-dump/debugger runtime files
Remove-Item -LiteralPath (Join-Path $appDir 'data\servers.json') -Force -ErrorAction SilentlyContinue
@(
    'createdump.exe',
    'Microsoft.DiaSymReader.Native.amd64.dll',
    'mscordaccore.dll',
    'mscordbi.dll'
) | ForEach-Object { Remove-Item -LiteralPath (Join-Path $appDir $_) -Force -ErrorAction SilentlyContinue }
Get-ChildItem -LiteralPath $appDir -Filter 'mscordaccore_*.dll' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host '[4/5] Building clean root LightWatch.exe launcher...'" -ForegroundColor Cyan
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

        if (!File.Exists(targetExe)) return 1;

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

@"
PROJECT LIGHTWATCH — PORTABLE v$version (Windows 11 x64)
======================================================
1. Extract this ENTIRE folder before running (do not run from inside the ZIP).
2. Double-click LightWatch.exe right here in this folder.
   - If Windows SmartScreen appears, click "More info" -> "Run anyway".
   - Approve the UAC prompt (required for Windows Filtering Platform server routing).
3. Click "Test Ping", click your preferred servers (Green), and launch Overwatch.
4. Emergency Panic Reset anytime (even in-game): Right Ctrl + Right Alt + Left Arrow.

Note: Keep the 'app' folder next to LightWatch.exe — all runtime files live inside it.
"@ | Set-Content -LiteralPath (Join-Path $pkgDir 'README.txt') -Encoding UTF8

Write-Host "[5/5] Compressing slim Portable ZIP..." -ForegroundColor Cyan
Compress-Archive -Path $pkgDir -DestinationPath $zipPath -CompressionLevel Optimal

$zipSizeMb = (Get-Item $zipPath).Length / 1MB
Write-Host ("[DONE] Portable ZIP ({0:N2} MB): {1}" -f $zipSizeMb, $zipPath) -ForegroundColor Green
