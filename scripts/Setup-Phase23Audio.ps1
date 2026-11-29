# File: Project-LightWatch-App/scripts/Setup-Phase23Audio.ps1
# Purpose: Generates unambiguous semantic voice cues + distinct DSP Hard Light HUD chimes
#          in src\LightWatch.App\Assets\Audio\ so visual load stays near zero in-game.

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$audioDir = Join-Path $root 'src\LightWatch.App\Assets\Audio'
New-Item -Path $audioDir -ItemType Directory -Force | Out-Null

Write-Host "[1/2] Generating self-describing voice cues..." -ForegroundColor Cyan

$voiceCues = @{
    'server_confirmed'   = 'Server confirmed'
    'server_flagged'     = 'Server flagged'
    'server_tagged'      = 'Server tagged'
    'server_excluded'    = 'Server excluded'
    'all_blocks_cleared' = 'All blocks cleared'
    'profile_1_active'   = 'Profile one active'
    'profile_2_active'   = 'Profile two active'
    'profile_3_active'   = 'Profile three active'
    'profiles_off'       = 'Profiles off'
    'lw_armed'           = 'Light Watch armed'
    'lw_passive'         = 'Light Watch passive'
    'reconnected'        = 'Rules restored'
    'new_server'         = 'New server detected'
    'ping_done'          = 'Ping test complete'
    'mode_competitive'   = 'Mode competitive'
    'mode_quickplay'     = 'Mode quick play'
    'mode_arcade'        = 'Mode arcade'
    'mode_custom'        = 'Mode custom'
}

$synthLines = ($voiceCues.GetEnumerator() | ForEach-Object { "    '$($_.Key)' = '$($_.Value)'" }) -join "`n"
$synthScript = @"
Add-Type -AssemblyName System.Speech
`$s = New-Object System.Speech.Synthesis.SpeechSynthesizer
`$s.Rate = 2
`$map = @{
$synthLines
}
foreach (`$k in `$map.Keys) {
    `$out = Join-Path '$audioDir' ("`$k.wav")
    `$s.SetOutputToWaveFile(`$out)
    `$s.Speak(`$map[`$k])
}
`$s.Dispose()
"@
powershell.exe -NoProfile -Command $synthScript

Write-Host "[2/2] Synthesizing distinct Hard Light HUD chimes..." -ForegroundColor Cyan

function Write-HardLightChimeWav {
    param(
        [string]$FilePath,
        [double[]]$NotesHz,
        [double]$NoteSeconds = 0.075,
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
            $attack = [Math]::Min(1.0, $t / 0.007)
            $decay = [Math]::Exp(-$t * 15.0)
            $env = $attack * $decay
            $val = (0.78 * [Math]::Sin(2.0 * [Math]::PI * $f * $t)) + (0.22 * [Math]::Sin(4.0 * [Math]::PI * $f * $t))
            $sample = [int]$pcm[$idx] + [int]([Math]::Round($val * $env * 14000.0))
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

Write-HardLightChimeWav (Join-Path $audioDir 'chime_confirm.wav')  @(783.99, 1046.5) 0.065 0.15
Write-HardLightChimeWav (Join-Path $audioDir 'chime_flag.wav')     @(440.0, 349.23) 0.075 0.16
Write-HardLightChimeWav (Join-Path $audioDir 'chime_exclude.wav')  @(523.25, 392.0, 311.13) 0.065 0.16
Write-HardLightChimeWav (Join-Path $audioDir 'chime_profile1.wav') @(659.25) 0.07 0.14
Write-HardLightChimeWav (Join-Path $audioDir 'chime_profile2.wav') @(659.25, 783.99) 0.065 0.14
Write-HardLightChimeWav (Join-Path $audioDir 'chime_profile3.wav') @(659.25, 783.99, 987.77) 0.06 0.15
Write-HardLightChimeWav (Join-Path $audioDir 'chime_mode.wav')     @(932.33, 1174.66) 0.05 0.12

Write-Host "[OK] Semantic voice cues & Hard Light HUD chimes ready!" -ForegroundColor Green