# File: Project-LightWatch-App/scripts/Setup-Phase21Assets.ps1
# Purpose: Safely enriches data/servers.json with ISO-2 country codes & map coordinates,
#          downloads MIT-licensed SVG flags from lipis/flag-icons, and generates local
#          zero-latency WAV voice cues (replaceable anytime with Kenney CC0 WAV files).

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

# 1. Enrich data/servers.json without altering existing CIDRs or probe endpoints
$dbPath = Join-Path $root 'data\servers.json'
$meta = @{
    'gsg1'  = @{ cc = 'sg'; x = 0.788; y = 0.493 }
    'gtk1'  = @{ cc = 'jp'; x = 0.888; y = 0.302 }
    'icn1'  = @{ cc = 'kr'; x = 0.853; y = 0.291 }
    'tpe1'  = @{ cc = 'tw'; x = 0.838; y = 0.361 }
    'syd2'  = @{ cc = 'au'; x = 0.920; y = 0.688 }
    'mes1'  = @{ cc = 'bh'; x = 0.642; y = 0.352 }
    'gmec2' = @{ cc = 'sa'; x = 0.625; y = 0.376 }
    'ams1'  = @{ cc = 'nl'; x = 0.514; y = 0.209 }
    'cdg1'  = @{ cc = 'fr'; x = 0.507; y = 0.229 }
    'gew2'  = @{ cc = 'de'; x = 0.524; y = 0.222 }
    'gen1'  = @{ cc = 'fi'; x = 0.576; y = 0.164 }
    'ord1'  = @{ cc = 'us'; x = 0.257; y = 0.267 }
    'lax1'  = @{ cc = 'us'; x = 0.172; y = 0.311 }
    'gbr1'  = @{ cc = 'br'; x = 0.370; y = 0.631 }
}

$db = Get-Content -LiteralPath $dbPath -Raw | ConvertFrom-Json
foreach ($dc in $db.datacenters) {
    if ($meta.ContainsKey($dc.code)) {
        $m = $meta[$dc.code]
        $dc | Add-Member -NotePropertyName 'country_code' -NotePropertyValue $m.cc -Force
        $dc | Add-Member -NotePropertyName 'map_x' -NotePropertyValue $m.x -Force
        $dc | Add-Member -NotePropertyName 'map_y' -NotePropertyValue $m.y -Force
    }
}
$db | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $dbPath -Encoding UTF8
Write-Host "[OK] Updated data/servers.json with country_code, map_x, and map_y." -ForegroundColor Green

# 2. Download MIT-licensed 4x3 SVG country flags from lipis/flag-icons
$flagDir = Join-Path $root 'src\LightWatch.App\Assets\Flags'
$codes = @('sg','jp','kr','tw','au','bh','sa','nl','fr','de','fi','us','br')
foreach ($cc in $codes) {
    $dest = Join-Path $flagDir "$cc.svg"
    if (-not (Test-Path -LiteralPath $dest)) {
        $url = "https://raw.githubusercontent.com/lipis/flag-icons/main/flags/4x3/$cc.svg"
        Invoke-WebRequest -Uri $url -OutFile $dest -UseBasicParsing
        Write-Host "[OK] Downloaded flag: $cc.svg" -ForegroundColor Cyan
    }
}

# 3. Pre-render local offline WAV cues (swap any file with Kenney CC0 WAVs anytime)
$audioDir = Join-Path $root 'src\LightWatch.App\Assets\Audio'
$cues = @{
    'profile_1'        = 'Profile one'
    'profile_2'        = 'Profile two'
    'profile_3'        = 'Profile three'
    'profile_off'      = 'Profile disabled'
    'success'          = 'Success'
    'failure'          = 'Failure'
    'panic'            = 'Panic deactivated'
    'reconnected'      = 'Reconnected'
    'new_server'       = 'New server found'
    'ping_done'        = 'Ping test complete'
    'mode_competitive' = 'Competitive'
    'mode_quickplay'   = 'Quick play'
    'mode_arcade'      = 'Arcade'
    'mode_custom'      = 'Custom'
}

# Run speech synthesis via Windows PowerShell 5.1 (ships System.Speech built-in)
$synthScript = @"
Add-Type -AssemblyName System.Speech
`$s = New-Object System.Speech.Synthesis.SpeechSynthesizer
`$s.Rate = 1
`$map = @{
$(($cues.GetEnumerator() | ForEach-Object { "    '$($_.Key)' = '$($_.Value)'" }) -join "`n")
}
foreach (`$k in `$map.Keys) {
    `$out = Join-Path '$audioDir' ("`$k.wav")
    if (-not (Test-Path -LiteralPath `$out)) {
        `$s.SetOutputToWaveFile(`$out)
        `$s.Speak(`$map[`$k])
    }
}
`$s.Dispose()
"@
powershell.exe -NoProfile -Command $synthScript
Write-Host "[OK] Local WAV voice cues ready in src\LightWatch.App\Assets\Audio\" -ForegroundColor Green