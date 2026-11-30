# File: Project-LightWatch-App/scripts/Setup-Phase24Audio.ps1
# Purpose: Generates TeamSpeak-inspired voice cues + crisp Hard Light DSP chimes for
#          Discord link/unlink, teammate join/leave, squad disbanded, promoted, and kicked.

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$audioDir = Join-Path $root 'src\LightWatch.App\Assets\Audio'
New-Item -Path $audioDir -ItemType Directory -Force | Out-Null

Write-Host "[1/2] Generating TeamSpeak-style squad & Discord voice cues..." -ForegroundColor Cyan

$voiceCues = @{
    'discord_linked'    = 'Discord connected'
    'discord_unlinked'  = 'Discord disconnected'
    'teammate_joined'   = 'User joined your squad'
    'teammate_left'     = 'User left your squad'
    'squad_disbanded'   = 'Squad disbanded'
    'promoted_leader'   = 'You are now squad leader'
    'kicked_from_squad' = 'You were removed from the squad'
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

Write-Host "[2/2] Synthesizing crisp TeamSpeak-inspired Hard Light chimes..." -ForegroundColor Cyan

function Write-HardLightChimeWav {
    param(
        [string]$FilePath,
        [double[]]$NotesHz,
        [double]$NoteSeconds = 0.068,
        [double]$TailSeconds = 0.15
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
            $attack = [Math]::Min(1.0, $t / 0.006)
            $decay = [Math]::Exp(-$t * 16.0)
            $env = $attack * $decay
            $val = (0.80 * [Math]::Sin(2.0 * [Math]::PI * $f * $t)) + (0.20 * [Math]::Sin(4.0 * [Math]::PI * $f * $t))
            $sample = [int]$pcm[$idx] + [int]([Math]::Round($val * $env * 13500.0))
            $pcm[$idx] = [short][Math]::Max(-32767, [Math]::Min(32767, $sample))
        }
    }

    $dataBytes = $totalSamples * 2
    $fs = [System.IO.File]::Open($FilePath, [System.IO.FileMode]::Create)
    $bw = [System.IO.BinaryWriter]::new($fs)
    $bw.Write([System.Text.Encoding]::ASCII.GetBytes('RIFF'))
    $bw.Write([int](36 + $dataBytes))
    $bw.Write([System.Text.Encoding]::ASCII.GetBytes('WAVEfmt '))
    $bw.Write([int]16); $bw.Write([int16]1); $bw.Write([int16]1)
    $bw.Write([int]$sr); $bw.Write([int]($sr * 2)); $bw.Write([int16]2); $bw.Write([int16]16)
    $bw.Write([System.Text.Encoding]::ASCII.GetBytes('data'))
    $bw.Write([int]$dataBytes)
    foreach ($sVal in $pcm) { $bw.Write($sVal) }
    $bw.Dispose(); $fs.Dispose()
}

Write-HardLightChimeWav (Join-Path $audioDir 'chime_ts_join.wav')    @(587.33, 880.0) 0.06 0.14
Write-HardLightChimeWav (Join-Path $audioDir 'chime_ts_leave.wav')   @(659.25, 440.0) 0.06 0.14
Write-HardLightChimeWav (Join-Path $audioDir 'chime_ts_disband.wav') @(523.25, 392.0, 293.66) 0.065 0.18
Write-HardLightChimeWav (Join-Path $audioDir 'chime_ts_link.wav')    @(523.25, 659.25, 1046.5) 0.055 0.15
Write-HardLightChimeWav (Join-Path $audioDir 'chime_ts_unlink.wav')  @(783.99, 523.25, 349.23) 0.06 0.15

Write-Host "[OK] TeamSpeak-style audio cues ready!" -ForegroundColor Green
