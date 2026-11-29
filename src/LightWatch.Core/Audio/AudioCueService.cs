// File: Project-LightWatch-App/src/LightWatch.Core/Audio/AudioCueService.cs
// Purpose: Zero-latency local WAV voice & UI cue engine. Preloads Assets/Audio/*.wav into RAM,
//          applies in-memory 16-bit PCM volume scaling, and fires via Shared-Mode winmm PlaySoundW
//          (sub-5ms latency, never takes Exclusive Mode from Overwatch or Discord).

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using LightWatch.Core.Native;

namespace LightWatch.Core.Audio;

[SupportedOSPlatform("windows")]
public sealed class AudioCueService : IDisposable
{
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;

    [DllImport("winmm.dll", SetLastError = true)]
    private static extern bool PlaySound(IntPtr pszSound, IntPtr hmod, uint fdwSound);

    private readonly ConcurrentDictionary<string, byte[]> _wavCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _playLock = new();
    private GCHandle _activeHandle;
    private bool _hasActiveHandle;
    private bool _disposed;

    public int LoadedCueCount => _wavCache.Count;

    public int PreloadDirectory(string audioDirectory)
    {
        _wavCache.Clear();
        if (string.IsNullOrWhiteSpace(audioDirectory) || !Directory.Exists(audioDirectory))
        {
            return 0;
        }

        foreach (string file in Directory.EnumerateFiles(audioDirectory, "*.wav"))
        {
            try
            {
                string key = Path.GetFileNameWithoutExtension(file);
                byte[] data = File.ReadAllBytes(file);
                if (data.Length > 44)
                {
                    _wavCache[key] = data;
                }
            }
            catch { }
        }

        return _wavCache.Count;
    }

    public void PlayCue(string cueKey, bool enabled = true, double volume = 0.85)
    {
        if (!enabled || _disposed || volume <= 0.01) return;

        if (!_wavCache.TryGetValue(cueKey, out byte[]? rawWav))
        {
            // Fallback tone if local WAVs have not been generated yet
            string fallbackAction = cueKey.ToLowerInvariant() switch
            {
                "panic" => "PANIC_DISCONNECT",
                "reconnected" => "RECONNECT",
                "success" => "UPVOTE",
                "failure" => "DOWNVOTE",
                _ => "WARNING"
            };
            RawInputHotkeyListener.PlayAudioCueAsync(fallbackAction, enabled: true);
            return;
        }

        double clampedVol = Math.Clamp(volume, 0.0, 1.0);
        byte[] playbackBuffer = clampedVol >= 0.99 ? rawWav : ScalePcm16Wav(rawWav, clampedVol);

        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_playLock)
            {
                if (_disposed) return;

                // Stop any currently playing cue before releasing its pinned handle
                PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
                ReleaseActiveHandleInternal();

                _activeHandle = GCHandle.Alloc(playbackBuffer, GCHandleType.Pinned);
                _hasActiveHandle = true;
                PlaySound(_activeHandle.AddrOfPinnedObject(), IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
            }
        });
    }

    /// <summary>
    /// Scales standard 16-bit PCM WAV sample data in memory without altering headers.
    /// </summary>
    public static byte[] ScalePcm16Wav(byte[] wavBytes, double volume)
    {
        if (wavBytes.Length < 44) return wavBytes;
        if (Encoding.ASCII.GetString(wavBytes, 0, 4) != "RIFF" ||
            Encoding.ASCII.GetString(wavBytes, 8, 4) != "WAVE")
        {
            return wavBytes;
        }

        // Verify PCM format (1) and 16 bits per sample
        short audioFormat = BitConverter.ToInt16(wavBytes, 20);
        short bitsPerSample = BitConverter.ToInt16(wavBytes, 34);
        if (audioFormat != 1 || bitsPerSample != 16) return wavBytes;

        int pos = 12;
        int dataOffset = -1;
        int dataSize = 0;
        while (pos + 8 <= wavBytes.Length)
        {
            string chunkId = Encoding.ASCII.GetString(wavBytes, pos, 4);
            int chunkSize = BitConverter.ToInt32(wavBytes, pos + 4);
            if (chunkId == "data")
            {
                dataOffset = pos + 8;
                dataSize = Math.Min(chunkSize, wavBytes.Length - dataOffset);
                break;
            }
            pos += 8 + chunkSize + (chunkSize % 2);
        }

        if (dataOffset < 0 || dataSize < 2) return wavBytes;

        byte[] scaled = new byte[wavBytes.Length];
        Buffer.BlockCopy(wavBytes, 0, scaled, 0, wavBytes.Length);

        int end = dataOffset + dataSize - 1;
        for (int i = dataOffset; i < end; i += 2)
        {
            short sample = (short)(scaled[i] | (scaled[i + 1] << 8));
            int adjusted = (int)Math.Round(sample * volume);
            short clamped = (short)Math.Clamp(adjusted, short.MinValue, short.MaxValue);
            scaled[i] = (byte)(clamped & 0xFF);
            scaled[i + 1] = (byte)((clamped >> 8) & 0xFF);
        }

        return scaled;
    }

    private void ReleaseActiveHandleInternal()
    {
        if (_hasActiveHandle)
        {
            _activeHandle.Free();
            _hasActiveHandle = false;
        }
    }

    public void Dispose()
    {
        lock (_playLock)
        {
            if (_disposed) return;
            _disposed = true;
            PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
            ReleaseActiveHandleInternal();
        }
    }
}