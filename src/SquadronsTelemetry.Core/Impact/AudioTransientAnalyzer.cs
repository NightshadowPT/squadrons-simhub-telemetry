namespace SquadronsTelemetry.Core.Impact;

public readonly record struct AudioTransientReading(
    float TransientScore01,
    float SubBassLevel01,
    float MidCrackLevel01,
    float StereoDirectionX);

/// <summary>
/// Zero-allocation, dual-band audio transient analyzer designed for game hit / explosion detection.
/// Isolates sub-bass thump (35–140 Hz) and metallic/shield crack (300–1400 Hz) against an adaptive
/// 1.4-second background noise floor so steady music or engine drone raises the floor instead of false-triggering.
/// Also computes stereo pan balance so left/right impacts push the motion rig and MOZA AB9 directionally.
/// </summary>
public sealed class AudioTransientAnalyzer
{
    private readonly object _lock = new();

    // 1-pole filter states (mono sum + stereo L/R sub-bass for directional hit panning)
    private float _subLp140;
    private float _subHp35;
    private float _midLp1400;
    private float _midHp300;
    private float _leftLp180;
    private float _rightLp180;

    // Fast impact envelopes (~18 ms) vs slow adaptive background floors (~1.4 s)
    private float _fastSubEnv;
    private float _slowSubFloor = 0.015f;
    private float _fastMidEnv;
    private float _slowMidFloor = 0.010f;
    private float _fastLeftEnv;
    private float _fastRightEnv;

    private float _peakHoldTransient;
    private float _lastDirectionX;

    public void Reset()
    {
        lock (_lock)
        {
            _subLp140 = _subHp35 = _midLp1400 = _midHp300 = _leftLp180 = _rightLp180 = 0f;
            _fastSubEnv = _fastMidEnv = _fastLeftEnv = _fastRightEnv = 0f;
            _slowSubFloor = 0.015f;
            _slowMidFloor = 0.010f;
            _peakHoldTransient = 0f;
            _lastDirectionX = 0f;
        }
    }

    /// <summary>
    /// Feeds interleaved 32-bit IEEE float PCM samples (from WASAPI Loopback or unit tests).
    /// </summary>
    public AudioTransientReading ProcessPcmSamples(ReadOnlySpan<float> interleaved, int channels, int sampleRate)
    {
        if (interleaved.IsEmpty || channels <= 0 || sampleRate < 8000)
            return default;

        int frames = interleaved.Length / channels;
        if (frames <= 0)
            return default;

        float dt = 1f / sampleRate;
        float aLp140 = 1f - MathF.Exp(-2f * MathF.PI * 140f * dt);
        float aHp35 = 1f - MathF.Exp(-2f * MathF.PI * 35f * dt);
        float aLp1400 = 1f - MathF.Exp(-2f * MathF.PI * 1400f * dt);
        float aHp300 = 1f - MathF.Exp(-2f * MathF.PI * 300f * dt);
        float aLp180 = 1f - MathF.Exp(-2f * MathF.PI * 180f * dt);

        float fastAlpha = 1f - MathF.Exp(-dt / 0.016f);
        float slowAlpha = 1f - MathF.Exp(-dt / 1.40f);

        lock (_lock)
        {
            float chunkMaxTransient = 0f;
            float chunkSubPeak = 0f;
            float chunkMidPeak = 0f;

            for (int f = 0; f < frames; f++)
            {
                int idx = f * channels;
                float left = interleaved[idx];
                float right = channels >= 2 ? interleaved[idx + 1] : left;
                float mono = 0.5f * (left + right);
                if (!float.IsFinite(mono))
                    continue;

                // Band 1: Sub-bass thump (35–140 Hz)
                _subLp140 += (mono - _subLp140) * aLp140;
                _subHp35 += (_subLp140 - _subHp35) * aHp35;
                float subSample = MathF.Abs(_subLp140 - _subHp35);

                // Band 2: Shield / hull metallic crack (300–1400 Hz)
                _midLp1400 += (mono - _midLp1400) * aLp1400;
                _midHp300 += (_midLp1400 - _midHp300) * aHp300;
                float midSample = MathF.Abs(_midLp1400 - _midHp300);

                // Stereo low-frequency energy for left/right hit panning
                _leftLp180 += (left - _leftLp180) * aLp180;
                _rightLp180 += (right - _rightLp180) * aLp180;

                _fastSubEnv += (subSample - _fastSubEnv) * fastAlpha;
                _fastMidEnv += (midSample - _fastMidEnv) * fastAlpha;
                _fastLeftEnv += (MathF.Abs(_leftLp180) - _fastLeftEnv) * fastAlpha;
                _fastRightEnv += (MathF.Abs(_rightLp180) - _fastRightEnv) * fastAlpha;

                // Adaptive noise floor tracks steady music/engine drone slowly, never letting spikes pull it up abruptly
                float clampedSubForFloor = System.Math.Min(_fastSubEnv, _slowSubFloor * 2.5f + 0.02f);
                float clampedMidForFloor = System.Math.Min(_fastMidEnv, _slowMidFloor * 2.5f + 0.015f);
                _slowSubFloor += (clampedSubForFloor - _slowSubFloor) * slowAlpha;
                _slowMidFloor += (clampedMidForFloor - _slowMidFloor) * slowAlpha;

                float subFloor = System.Math.Max(0.018f, _slowSubFloor);
                float midFloor = System.Math.Max(0.012f, _slowMidFloor);

                // Positive excess SNR over adaptive background floor
                float subExcess = System.Math.Max(0f, (_fastSubEnv - subFloor * 1.45f) / (subFloor * 2.4f + 0.06f));
                float midExcess = System.Math.Max(0f, (_fastMidEnv - midFloor * 1.50f) / (midFloor * 2.6f + 0.05f));

                // Require real absolute energy so whisper-quiet silence clicks never trigger
                float absEnergyGate = System.Math.Clamp((_fastSubEnv * 2.8f + _fastMidEnv * 2.2f) / 0.14f, 0f, 1f);
                float transient = System.Math.Clamp((subExcess * 0.65f + midExcess * 0.35f) * absEnergyGate, 0f, 1f);

                if (transient > chunkMaxTransient)
                {
                    chunkMaxTransient = transient;
                    float lrSum = _fastLeftEnv + _fastRightEnv + 0.0001f;
                    // Positive direction = impact came from left -> push rig/stick RIGHT (away from blast)
                    _lastDirectionX = System.Math.Clamp((_fastLeftEnv - _fastRightEnv) / lrSum, -1f, 1f);
                }
                if (_fastSubEnv > chunkSubPeak) chunkSubPeak = _fastSubEnv;
                if (_fastMidEnv > chunkMidPeak) chunkMidPeak = _fastMidEnv;
            }

            // Hold transient peak briefly so the 100 Hz telemetry loop never misses a fast audio chunk
            _peakHoldTransient = System.Math.Max(_peakHoldTransient * 0.85f, chunkMaxTransient);

            return new AudioTransientReading(
                TransientScore01: _peakHoldTransient,
                SubBassLevel01: System.Math.Clamp(chunkSubPeak * 4f, 0f, 1f),
                MidCrackLevel01: System.Math.Clamp(chunkMidPeak * 5f, 0f, 1f),
                StereoDirectionX: _lastDirectionX);
        }
    }

    /// <summary>
    /// Consumes &amp; decays the latest held audio transient reading for the 100 Hz telemetry loop.
    /// </summary>
    public AudioTransientReading SampleAndDecay(float dt)
    {
        lock (_lock)
        {
            // If no audio arrived recently (device stopped/silent), decay smoothly to zero
            float decay = MathF.Exp(-dt * 12f);
            float score = _peakHoldTransient;
            _peakHoldTransient *= decay;

            return new AudioTransientReading(
                TransientScore01: score,
                SubBassLevel01: System.Math.Clamp(_fastSubEnv * 4f, 0f, 1f),
                MidCrackLevel01: System.Math.Clamp(_fastMidEnv * 5f, 0f, 1f),
                StereoDirectionX: _lastDirectionX);
        }
    }
}
