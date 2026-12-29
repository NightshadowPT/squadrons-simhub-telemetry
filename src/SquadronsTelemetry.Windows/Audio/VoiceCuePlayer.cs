using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SquadronsTelemetry.Windows.Audio;

/// <summary>
/// Thread-safe, low-latency WASAPI shared-mode WAV voice cue player for Motion Forge cockpit announcements
/// ("Motion Activated" / "Motion Deactivated").
/// - Caches the bundled 48 kHz studio-mastered WAV files in RAM on first use (zero disk latency during gameplay).
/// - Resamples automatically via WdlResamplingSampleProvider if the user's audio device runs at a different rate (e.g. 44.1 / 96 / 192 kHz).
/// - Preempts any currently playing cue cleanly on rapid toggles so voices never overlap or clip.
/// - Never throws if no audio output device is connected (e.g., muted/headless/unplugged).
/// </summary>
public sealed class VoiceCuePlayer : IDisposable
{
    public const string ActivatedFileName = "motion_activated.wav";
    public const string DeactivatedFileName = "motion_deactivated.wav";

    private readonly string _audioDirectory;
    private readonly object _lock = new();

    private byte[]? _activatedWavBytes;
    private byte[]? _deactivatedWavBytes;
    private bool _assetsLoaded;
    private bool _disposed;

    private WasapiOut? _activeOut;
    private WaveFileReader? _activeReader;
    private MemoryStream? _activeStream;
    private long _playbackGeneration;

    public VoiceCuePlayer(string? audioDirectory = null)
    {
        _audioDirectory = string.IsNullOrWhiteSpace(audioDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "Assets", "Audio")
            : audioDirectory;
    }

    public bool HasVoiceAssets
    {
        get
        {
            EnsureAssetsLoaded();
            return _activatedWavBytes is { Length: > 44 } && _deactivatedWavBytes is { Length: > 44 };
        }
    }

    /// <summary>
    /// Preloads both voice cue WAV assets into memory so the very first in-game hotkey toggle is instant.
    /// </summary>
    public void Preload() => EnsureAssetsLoaded();

    /// <summary>
    /// Plays the sci-fi female cockpit voice cue ("Motion Activated" or "Motion Deactivated") asynchronously
    /// without blocking the caller (safe to invoke from hotkey polling or UI thread).
    /// </summary>
    public void PlayMotionStateCue(bool activated, float volume = 0.85f)
    {
        if (_disposed)
            return;

        float clampedVol = System.Math.Clamp(float.IsFinite(volume) ? volume : 0.85f, 0.0f, 1.0f);
        if (clampedVol <= 0.001f)
            return;

        EnsureAssetsLoaded();
        byte[]? wavBytes = activated ? _activatedWavBytes : _deactivatedWavBytes;
        if (wavBytes is not { Length: > 44 })
            return;

        _ = Task.Run(() => PlayWavBytesInternal(wavBytes, clampedVol));
    }

    /// <summary>
    /// Plays a crisp, unmistakable low-frequency double-pulse cockpit alert when Soft E-STOP latches
    /// (safe for VR/eyes-free awareness without jarring distortion).
    /// </summary>
    public void PlayEmergencyStopCue(float volume = 0.85f)
    {
        if (_disposed)
            return;

        float clampedVol = System.Math.Clamp(float.IsFinite(volume) ? volume : 0.85f, 0.0f, 1.0f);
        if (clampedVol <= 0.001f)
            return;

        byte[] wav = SynthesizeToneSequenceWav(
            [(440f, 330f, 130), (0f, 0f, 45), (330f, 220f, 210)],
            amplitude: 0.42f);
        _ = Task.Run(() => PlayWavBytesInternal(wav, clampedVol));
    }

    /// <summary>
    /// Plays a subtle rising two-tone cockpit confirmation chime when Auto-Detect switches game profiles.
    /// </summary>
    public void PlayGameSwitchedCue(float volume = 0.65f)
    {
        if (_disposed)
            return;

        float clampedVol = System.Math.Clamp(float.IsFinite(volume) ? volume : 0.65f, 0.0f, 1.0f);
        if (clampedVol <= 0.001f)
            return;

        byte[] wav = SynthesizeToneSequenceWav(
            [(523.25f, 523.25f, 75), (0f, 0f, 25), (659.25f, 783.99f, 120)],
            amplitude: 0.28f);
        _ = Task.Run(() => PlayWavBytesInternal(wav, clampedVol));
    }

    private static byte[] SynthesizeToneSequenceWav((float StartHz, float EndHz, int DurationMs)[] segments, float amplitude)
    {
        const int sampleRate = 48000;
        int totalSamples = 0;
        foreach (var seg in segments)
            totalSamples += (int)(sampleRate * (seg.DurationMs / 1000.0));

        using var ms = new MemoryStream(44 + totalSamples * 2);
        using var bw = new BinaryWriter(ms);
        int dataBytes = totalSamples * 2;
        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);

        double phase = 0.0;
        foreach (var seg in segments)
        {
            int count = (int)(sampleRate * (seg.DurationMs / 1000.0));
            int fadeSamples = System.Math.Max(1, System.Math.Min(count / 5, sampleRate / 100));
            for (int i = 0; i < count; i++)
            {
                if (seg.StartHz <= 1f)
                {
                    bw.Write((short)0);
                    continue;
                }
                double t = (double)i / System.Math.Max(1, count - 1);
                double freq = seg.StartHz + (seg.EndHz - seg.StartHz) * t;
                phase += 2.0 * System.Math.PI * freq / sampleRate;
                double env = 1.0;
                if (i < fadeSamples)
                    env = (double)i / fadeSamples;
                else if (i > count - fadeSamples)
                    env = (double)(count - i) / fadeSamples;
                double sample = (Math.Sin(phase) * 0.80 + Math.Sin(phase * 2.0) * 0.20) * amplitude * env;
                short pcm = (short)System.Math.Clamp(Math.Round(sample * 32767.0), -32767.0, 32767.0);
                bw.Write(pcm);
            }
        }
        bw.Flush();
        return ms.ToArray();
    }

    public void StopCurrent()
    {
        lock (_lock)
        {
            _playbackGeneration++;
            DisposeActiveLocked();
        }
    }

    private void EnsureAssetsLoaded()
    {
        if (_assetsLoaded)
            return;

        lock (_lock)
        {
            if (_assetsLoaded)
                return;

            _activatedWavBytes = TryReadFile(Path.Combine(_audioDirectory, ActivatedFileName));
            _deactivatedWavBytes = TryReadFile(Path.Combine(_audioDirectory, DeactivatedFileName));
            _assetsLoaded = true;
        }
    }

    private static byte[]? TryReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private void PlayWavBytesInternal(byte[] wavBytes, float volume)
    {
        WasapiOut? newOut = null;
        WaveFileReader? newReader = null;
        MemoryStream? newStream = null;
        long gen;

        lock (_lock)
        {
            if (_disposed)
                return;

            gen = ++_playbackGeneration;
            DisposeActiveLocked();

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                int deviceRate = device.AudioClient.MixFormat.SampleRate;
                int deviceChannels = device.AudioClient.MixFormat.Channels;

                newStream = new MemoryStream(wavBytes, writable: false);
                newReader = new WaveFileReader(newStream);

                ISampleProvider provider = newReader.ToSampleProvider();

                // Match device sample rate cleanly if the endpoint isn't running at 48 kHz
                if (deviceRate > 0 && provider.WaveFormat.SampleRate != deviceRate)
                    provider = new WdlResamplingSampleProvider(provider, deviceRate);

                // Ensure stereo/mono channel compatibility
                if (provider.WaveFormat.Channels == 1 && deviceChannels >= 2)
                    provider = new MonoToStereoSampleProvider(provider);
                else if (provider.WaveFormat.Channels == 2 && deviceChannels == 1)
                    provider = new StereoToMonoSampleProvider(provider);

                var volProvider = new VolumeSampleProvider(provider) { Volume = volume };

                newOut = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: false, latency: 60);
                newOut.PlaybackStopped += (_, _) =>
                {
                    lock (_lock)
                    {
                        if (_playbackGeneration == gen)
                            DisposeActiveLocked();
                    }
                };

                newOut.Init(volProvider);
                _activeOut = newOut;
                _activeReader = newReader;
                _activeStream = newStream;
                newOut.Play();
            }
            catch
            {
                // Safely clean up on missing audio endpoint, RDP audio glitch, or exclusive-mode lock
                try { newOut?.Dispose(); } catch { }
                try { newReader?.Dispose(); } catch { }
                try { newStream?.Dispose(); } catch { }
            }
        }
    }

    private void DisposeActiveLocked()
    {
        if (_activeOut != null)
        {
            try { _activeOut.Stop(); } catch { }
            try { _activeOut.Dispose(); } catch { }
            _activeOut = null;
        }
        if (_activeReader != null)
        {
            try { _activeReader.Dispose(); } catch { }
            _activeReader = null;
        }
        if (_activeStream != null)
        {
            try { _activeStream.Dispose(); } catch { }
            _activeStream = null;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _playbackGeneration++;
            DisposeActiveLocked();
        }
    }
}
