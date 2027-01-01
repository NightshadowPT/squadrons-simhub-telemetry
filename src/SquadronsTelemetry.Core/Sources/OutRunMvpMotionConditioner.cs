using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Direct 6-variable OutRun telemetry sample emitted per frame from MAME Lua:
/// speed (0..1), curvature (-1..+1), slope (-1..+1), offroad_flag (0/1), crash_flag (0/1), gear (0=Low, 1=High).
/// </summary>
public readonly record struct OutRunMvpRawSample(
    float Speed,
    float Curvature,
    float Slope,
    bool OffRoadFlag,
    bool CrashFlag,
    bool GearHigh,
    bool InGame = true,
    bool Paused = false,
    float Throttle = 0f,
    float Brake = 0f,
    float Skid = 0f,
    float ExactSpeedKmh = -1f,
    float ExactRpmNorm = -1f);

/// <summary>
/// Conditioned, safety-clamped motion and tactile output ready for the existing SimHub TelemetryFrame pipeline.
/// </summary>
public readonly record struct OutRunMvpConditionedOutput(
    float RollNorm,
    float PitchNorm,
    float SurgeNorm,
    float SwayNorm,
    float HeaveNorm,
    float RollDegrees,
    float PitchDegrees,
    float YawRateDegPerSec,
    float LocalSurgeMs2,
    float LocalSwayMs2,
    float LocalHeaveMs2,
    float SpeedNorm,
    float SpeedKmh,
    float EngineRpm,
    string Gear,
    bool GearHigh,
    float OffRoadIntensity,
    float CrashImpact,
    float ShiftKickImpulse,
    bool ShiftKickActive,
    bool IsDecayingToFlat);

/// <summary>
/// Conditioning stage translating OutRun's 6 direct variables into smooth, actuator-safe motion &amp; tactile channels:
///   1) Sanity validation (drops NaN/Infinity/out-of-range samples before entering filters)
///   2) Translation: Roll/Sway = speed * curvature, Pitch = surge delta + slope, Heave = off-road chatter + rising-edge damped crash impulse, Gear toggle shift kick
///   3) Safety &amp; comfort limiters: dt-compensated exponential low-pass smoothing, per-axis slew-rate limiters, hard [-1, 1] clamp + global gain (default 0.38), crash cooldown (650 ms), and smooth zero-speed/pause/timeout decay to flat 0.0.
/// </summary>
public sealed class OutRunMvpMotionConditioner
{
    private const float GravityMs2 = 9.80665f;

    private readonly SlewRateLimiter _rollSlew = new();
    private readonly SlewRateLimiter _pitchSlew = new();
    private readonly SlewRateLimiter _surgeSlew = new();
    private readonly SlewRateLimiter _swaySlew = new();
    private readonly SlewRateLimiter _heaveSlew = new();

    private bool _hasPrevSample;
    private float _prevSpeed;
    private float _lastAccelNorm;
    private float _timeSinceSpeedDelta;
    private bool _prevGearHigh;
    private bool _prevCrashFlag;

    private float _lpRoll;
    private float _lpPitch;
    private float _lpSurge;
    private float _lpSway;
    private float _lpHeave;

    private float _chatterPhase;
    private float _crashPulseElapsed = -1f;
    private float _crashCooldownRemaining;
    private float _shiftKickElapsed = -1f;
    private float _shiftKickDirection = 1f;

    /// <summary>
    /// Validates an incoming 6-variable OutRun sample before it enters any filter or state machine.
    /// Rejects NaN, Infinity, or out-of-range values.
    /// </summary>
    public static bool TryValidate(
        OutRunMvpRawSample sample,
        OutRunMotionProfileSettings? settings,
        out string? rejectionReason)
    {
        var cfg = settings ?? new OutRunMotionProfileSettings();
        float maxSpeed = System.Math.Max(1.0f, float.IsFinite(cfg.MaxValidSpeed) ? cfg.MaxValidSpeed : 1.50f);
        float maxAxis = System.Math.Max(1.0f, float.IsFinite(cfg.MaxValidAxisMagnitude) ? cfg.MaxValidAxisMagnitude : 1.50f);

        if (!float.IsFinite(sample.Speed) || sample.Speed < -0.05f || sample.Speed > maxSpeed)
        {
            rejectionReason = $"Out-of-range speed ({sample.Speed})";
            return false;
        }

        if (!float.IsFinite(sample.Curvature) || MathF.Abs(sample.Curvature) > maxAxis)
        {
            rejectionReason = $"Out-of-range curvature ({sample.Curvature})";
            return false;
        }

        if (!float.IsFinite(sample.Slope) || MathF.Abs(sample.Slope) > maxAxis)
        {
            rejectionReason = $"Out-of-range slope ({sample.Slope})";
            return false;
        }

        rejectionReason = null;
        return true;
    }

    public void Reset()
    {
        _hasPrevSample = false;
        _prevSpeed = 0f;
        _lastAccelNorm = 0f;
        _timeSinceSpeedDelta = 0f;
        _prevGearHigh = false;
        _prevCrashFlag = false;

        _lpRoll = 0f;
        _lpPitch = 0f;
        _lpSurge = 0f;
        _lpSway = 0f;
        _lpHeave = 0f;

        _rollSlew.Reset(0f);
        _pitchSlew.Reset(0f);
        _surgeSlew.Reset(0f);
        _swaySlew.Reset(0f);
        _heaveSlew.Reset(0f);

        _chatterPhase = 0f;
        _crashPulseElapsed = -1f;
        _crashCooldownRemaining = 0f;
        _shiftKickElapsed = -1f;
        _shiftKickDirection = 1f;
    }

    /// <summary>
    /// Advances the OutRun MVP motion profile by <paramref name="dt"/> seconds.
    /// When <paramref name="streamFresh"/> is false, or the game is paused/attract/zero-speed,
    /// all motion targets smoothly decay back to 0.0 instead of holding a tilted angle.
    /// </summary>
    public OutRunMvpConditionedOutput Step(
        OutRunMvpRawSample sample,
        float dt,
        bool streamFresh,
        OutRunMotionProfileSettings? settings = null,
        float crashMotionScale = 1f,
        float skidMotionScale = 1f,
        float shiftMotionScale = 1f)
    {
        var cfg = settings ?? new OutRunMotionProfileSettings();
        dt = System.Math.Clamp(float.IsFinite(dt) ? dt : (1f / 60f), 0.001f, 0.1f);
        float crashScale = System.Math.Clamp(float.IsFinite(crashMotionScale) ? crashMotionScale : 1f, 0f, 2f);
        float skidScale = System.Math.Clamp(float.IsFinite(skidMotionScale) ? skidMotionScale : 1f, 0f, 2f);
        float shiftScale = System.Math.Clamp(float.IsFinite(shiftMotionScale) ? shiftMotionScale : 1f, 0f, 2f);

        if (_crashCooldownRemaining > 0f)
            _crashCooldownRemaining = System.Math.Max(0f, _crashCooldownRemaining - dt);

        float speed = System.Math.Clamp(float.IsFinite(sample.Speed) ? sample.Speed : 0f, 0f, 1f);
        float curvature = System.Math.Clamp(float.IsFinite(sample.Curvature) ? sample.Curvature : 0f, -1f, 1f);
        float slope = System.Math.Clamp(float.IsFinite(sample.Slope) ? sample.Slope : 0f, -1f, 1f);
        float throttle = System.Math.Clamp(float.IsFinite(sample.Throttle) ? sample.Throttle : 0f, 0f, 1f);
        float brake = System.Math.Clamp(float.IsFinite(sample.Brake) ? sample.Brake : 0f, 0f, 1f);
        float zeroThresh = System.Math.Clamp(cfg.ZeroSpeedThreshold, 0.0001f, 0.1f);

        bool gateActive = streamFresh && sample.InGame && !sample.Paused && speed > zeroThresh;

        float rollTarget = 0f;
        float swayTarget = 0f;
        float surgeTarget = 0f;
        float pitchTarget = 0f;
        float heaveTarget = 0f;
        float offRoadIntensity = 0f;
        float crashEnvelope = 0f;
        float shiftKickImpulse = 0f;
        bool shiftKickActive = false;

        if (gateActive)
        {
            // 1. Roll & Sway: speed * curvature (zero roll when stationary, natural scaling at high speed)
            float lateral = System.Math.Clamp(speed * curvature, -1f, 1f);
            rollTarget = lateral;
            swayTarget = lateral;

            // 2. Longitudinal acceleration/braking delta: (speed - prev_speed) / effectiveDt
            // Handles 100 Hz TelemetryEngine sampling a 60 Hz MAME stream without zeroing accelNorm on repeated ticks!
            float accelDiv = System.Math.Max(0.15f, float.IsFinite(cfg.AccelNormDivisor) ? cfg.AccelNormDivisor : 0.50f);
            float accelNorm;
            if (!_hasPrevSample)
            {
                accelNorm = 0f;
                _lastAccelNorm = 0f;
                _timeSinceSpeedDelta = 0f;
            }
            else if (MathF.Abs(speed - _prevSpeed) > 1e-6f)
            {
                float effectiveDt = System.Math.Max(dt, _timeSinceSpeedDelta + dt);
                accelNorm = System.Math.Clamp(((speed - _prevSpeed) / effectiveDt) / accelDiv, -1f, 1f);
                _lastAccelNorm = accelNorm;
                _timeSinceSpeedDelta = 0f;
            }
            else
            {
                _timeSinceSpeedDelta += dt;
                if (_timeSinceSpeedDelta <= 0.035f)
                {
                    // Hold last valid 60 Hz speed derivative between adjacent 100 Hz ticks
                    accelNorm = _lastAccelNorm;
                }
                else
                {
                    _lastAccelNorm *= MathF.Exp(-14f * dt);
                    if (MathF.Abs(_lastAccelNorm) < 0.005f) _lastAccelNorm = 0f;
                    accelNorm = _lastAccelNorm;
                }
            }

            // 3. Gear shift kick / thump on ANY gear toggle (0 -> 1 or 1 -> 0)
            if (_hasPrevSample && sample.GearHigh != _prevGearHigh)
            {
                _shiftKickElapsed = 0f;
                _shiftKickDirection = sample.GearHigh ? 1f : -0.75f;
            }

            float shiftSurgePulse = 0f;
            float shiftDur = System.Math.Clamp(cfg.ShiftKickDurationSeconds, 0.03f, 0.40f);
            if (_shiftKickElapsed >= 0f)
            {
                _shiftKickElapsed += dt;
                if (_shiftKickElapsed <= shiftDur)
                {
                    float u = _shiftKickElapsed / shiftDur;
                    float env = MathF.Sin(MathF.PI * u);
                    shiftSurgePulse = shiftScale > 0.005f
                        ? env * System.Math.Clamp(cfg.ShiftKickSurgeAmplitude, 0f, 0.6f) * _shiftKickDirection * shiftScale
                        : 0f;
                    shiftKickImpulse = System.Math.Clamp(env * System.Math.Clamp(cfg.ShiftKickButtKickerImpulse, 0f, 1.5f), 0f, 1f);
                    shiftKickActive = true;
                }
                else
                {
                    _shiftKickElapsed = -1f;
                }
            }

            // Optional direct pedal surge cue so full gas / heavy braking remain tactile even near top speed
            float pedalSurgeCue = (throttle * 0.28f) - (brake * 0.58f);
            surgeTarget = System.Math.Clamp(accelNorm + pedalSurgeCue + shiftSurgePulse, -1f, 1f);

            // 4. Pitch (Surge + Elevation):
            //    SimHub convention: +Pitch = nose down (braking / downhill), -Pitch = nose up (accel / uphill)
            float surgePitchW = System.Math.Clamp(cfg.SurgePitchWeight, 0f, 1.5f);
            float slopePitchW = System.Math.Clamp(cfg.SlopePitchWeight, 0f, 1.5f);
            pitchTarget = System.Math.Clamp((-surgeTarget * surgePitchW) + (-slope * slopePitchW), -1f, 1f);

            // 5. Heave: Off-road low-amplitude high-frequency vertical chatter scaled by speed
            float chatterHeave = 0f;
            if (sample.OffRoadFlag)
            {
                float freqHz = System.Math.Clamp(cfg.OffRoadChatterFreqHz, 6f, 35f);
                _chatterPhase += dt * freqHz * MathF.Tau;
                if (_chatterPhase > 1000f * MathF.Tau)
                    _chatterPhase -= 1000f * MathF.Tau;

                float amp = System.Math.Clamp(cfg.OffRoadChatterAmplitude, 0f, 0.75f);
                float wave = 0.75f * MathF.Sin(_chatterPhase) + 0.25f * MathF.Cos(_chatterPhase * 1.63f);
                chatterHeave = wave * amp * speed;
                offRoadIntensity = System.Math.Clamp(0.25f + 0.75f * speed, 0f, 1f);
            }

            // 6. Crash rising-edge (0 -> 1) damped impulse + cooldown (ignores sustained crash_flag during flip/spinout)
            if (sample.CrashFlag && !_prevCrashFlag && _crashCooldownRemaining <= 0f)
            {
                _crashPulseElapsed = 0f;
                _crashCooldownRemaining = System.Math.Clamp(cfg.CrashCooldownSeconds, 0.20f, 3.0f);
            }

            float crashHeave = 0f;
            float crashDur = System.Math.Clamp(cfg.CrashDurationSeconds, 0.08f, 0.80f);
            if (_crashPulseElapsed >= 0f)
            {
                _crashPulseElapsed += dt;
                if (_crashPulseElapsed <= crashDur)
                {
                    float u = _crashPulseElapsed / crashDur;
                    float peak = System.Math.Clamp(cfg.CrashPeakAmplitude, 0.05f, 0.85f);
                    float decay = MathF.Exp(-4.2f * u);
                    float osc = MathF.Sin(MathF.PI * 2.5f * u);
                    crashEnvelope = System.Math.Clamp(peak * decay, 0f, 1f);
                    if (crashScale > 0.005f)
                    {
                        crashHeave = -peak * decay * osc * crashScale;
                        // Brief damped braking jolt on crash edge without slamming full travel
                        surgeTarget = System.Math.Clamp(surgeTarget - peak * decay * 0.55f * crashScale, -1f, 1f);
                        pitchTarget = System.Math.Clamp((-surgeTarget * surgePitchW) + (-slope * slopePitchW), -1f, 1f);
                    }
                }
                else
                {
                    _crashPulseElapsed = -1f;
                }
            }

            // 6b. Real tire skid lateral shudder + heave scrub (from OutRun Z80 INIT_SLIP / fallback)
            float skidNorm = System.Math.Clamp(float.IsFinite(sample.Skid) ? sample.Skid : 0f, 0f, 1f);
            float skidHeave = 0f;
            if (skidNorm > 0.10f && skidScale > 0.005f)
            {
                _chatterPhase += dt * 19f * MathF.Tau;
                if (_chatterPhase > 1000f * MathF.Tau)
                    _chatterPhase -= 1000f * MathF.Tau;
                swayTarget = System.Math.Clamp(swayTarget + MathF.Sin(_chatterPhase) * skidNorm * 0.24f * skidScale, -1f, 1f);
                skidHeave = MathF.Cos(_chatterPhase * 1.37f) * skidNorm * 0.14f * skidScale;
            }

            heaveTarget = System.Math.Clamp(chatterHeave + crashHeave + skidHeave, -1f, 1f);
        }
        else
        {
            // Paused / attract / zero-speed / stale stream: stop active transient pulses,
            // decay smoothly to 0.0, and drop derivative history so resume re-anchors cleanly without spikes.
            _crashPulseElapsed = -1f;
            _shiftKickElapsed = -1f;
        }

        // Update edge-detection history ONLY while gateActive (fresh, in-game, unpaused, moving)
        // so stale gaps or pauses never divide (newSpeed - stalePrevSpeed)/dt or fire phantom shift kicks on resume!
        if (gateActive)
        {
            _prevSpeed = speed;
            _prevGearHigh = sample.GearHigh;
            _prevCrashFlag = sample.CrashFlag;
            _hasPrevSample = true;
        }
        else
        {
            _hasPrevSample = false;
            _prevSpeed = 0f;
            _lastAccelNorm = 0f;
            _timeSinceSpeedDelta = 0f;
            _prevCrashFlag = sample.CrashFlag;
        }

        // ── Conditioning Stage (Low-Pass Exponential Smoothing -> Slew-Rate Limiter -> Hard Clamp & Global Gain) ──
        float rollAlpha = gateActive
            ? EffectiveAlpha(cfg.RollSmoothingAlpha, dt)
            : DecayAlpha(cfg.DecayRatePerSec, dt);
        float pitchAlpha = gateActive
            ? EffectiveAlpha(cfg.PitchSmoothingAlpha, dt)
            : DecayAlpha(cfg.DecayRatePerSec, dt);
        float surgeAlpha = gateActive
            ? EffectiveAlpha(cfg.SurgeSmoothingAlpha, dt)
            : DecayAlpha(cfg.DecayRatePerSec, dt);
        float swayAlpha = gateActive
            ? EffectiveAlpha(cfg.SwaySmoothingAlpha, dt)
            : DecayAlpha(cfg.DecayRatePerSec, dt);
        float heaveAlpha = gateActive
            ? EffectiveAlpha(cfg.HeaveSmoothingAlpha, dt)
            : DecayAlpha(cfg.DecayRatePerSec, dt);

        _lpRoll += (rollTarget - _lpRoll) * rollAlpha;
        _lpPitch += (pitchTarget - _lpPitch) * pitchAlpha;
        _lpSurge += (surgeTarget - _lpSurge) * surgeAlpha;
        _lpSway += (swayTarget - _lpSway) * swayAlpha;
        _lpHeave += (heaveTarget - _lpHeave) * heaveAlpha;

        if (!gateActive)
        {
            if (MathF.Abs(_lpRoll) < 0.0005f) _lpRoll = 0f;
            if (MathF.Abs(_lpPitch) < 0.0005f) _lpPitch = 0f;
            if (MathF.Abs(_lpSurge) < 0.0005f) _lpSurge = 0f;
            if (MathF.Abs(_lpSway) < 0.0005f) _lpSway = 0f;
            if (MathF.Abs(_lpHeave) < 0.0005f) _lpHeave = 0f;
        }

        float slewedRoll = _rollSlew.Update(_lpRoll, dt, System.Math.Max(0.2f, cfg.RollSlewPerSec));
        float slewedPitch = _pitchSlew.Update(_lpPitch, dt, System.Math.Max(0.2f, cfg.PitchSlewPerSec));
        float slewedSurge = _surgeSlew.Update(_lpSurge, dt, System.Math.Max(0.2f, cfg.SurgeSlewPerSec));
        float slewedSway = _swaySlew.Update(_lpSway, dt, System.Math.Max(0.2f, cfg.SwaySlewPerSec));
        float slewedHeave = _heaveSlew.Update(_lpHeave, dt, System.Math.Max(0.2f, cfg.HeaveSlewPerSec));

        // Hard clamp to [-1.0, 1.0], apply configurable global comfort gain (default 0.38), then clamp again
        float gain = System.Math.Clamp(float.IsFinite(cfg.GlobalGain) ? cfg.GlobalGain : 0.38f, 0f, 1.5f);
        float rollNorm = System.Math.Clamp(System.Math.Clamp(slewedRoll, -1f, 1f) * gain, -1f, 1f);
        float pitchNorm = System.Math.Clamp(System.Math.Clamp(slewedPitch, -1f, 1f) * gain, -1f, 1f);
        float surgeNorm = System.Math.Clamp(System.Math.Clamp(slewedSurge, -1f, 1f) * gain, -1f, 1f);
        float swayNorm = System.Math.Clamp(System.Math.Clamp(slewedSway, -1f, 1f) * gain, -1f, 1f);
        float heaveNorm = System.Math.Clamp(System.Math.Clamp(slewedHeave, -1f, 1f) * gain, -1f, 1f);

        // Physical SimHub conversion (SimHub: +Roll right / outward car roll on right turn = -RollDeg, +Pitch nose down, +Sway right, +Surge forward, +Heave up)
        float maxRollDeg = System.Math.Clamp(cfg.MaxRollDeg, 1f, 35f);
        float maxPitchDeg = System.Math.Clamp(cfg.MaxPitchDeg, 1f, 30f);
        float maxSwayG = System.Math.Clamp(cfg.MaxSwayG, 0.1f, 3.0f);
        float maxSurgeG = System.Math.Clamp(cfg.MaxSurgeG, 0.1f, 3.0f);
        float maxHeaveG = System.Math.Clamp(cfg.MaxHeaveG, 0.1f, 3.0f);

        float rollDeg = -rollNorm * maxRollDeg;
        float pitchDeg = pitchNorm * maxPitchDeg;
        float surgeMs2 = surgeNorm * maxSurgeG * GravityMs2;
        float swayMs2 = swayNorm * maxSwayG * GravityMs2;
        float heaveMs2 = heaveNorm * maxHeaveG * GravityMs2;
        float yawRate = gateActive ? (swayNorm * 58f) : 0f;

        float maxKmh = System.Math.Clamp(cfg.MaxSpeedKmh, 100f, 500f);
        float speedKmh = gateActive
            ? (float.IsFinite(sample.ExactSpeedKmh) && sample.ExactSpeedKmh >= 0f
                ? System.Math.Clamp(sample.ExactSpeedKmh, 0f, 500f)
                : speed * maxKmh)
            : 0f;

        // Realistic 2-speed Ferrari Testarossa RPM profile (uses live OutRun HUD rev counter when available!)
        float maxRpm = 8500f;
        float rpm;
        if (!gateActive)
        {
            rpm = 950f;
        }
        else if (float.IsFinite(sample.ExactRpmNorm) && sample.ExactRpmNorm >= 0f)
        {
            rpm = 1100f + System.Math.Clamp(sample.ExactRpmNorm, 0f, 1f) * (maxRpm - 1100f);
        }
        else if (!sample.GearHigh)
        {
            // Low gear: revs briskly across 0..62% speed
            float gearRatio = System.Math.Clamp(speed / 0.62f, 0f, 1f);
            rpm = 1400f + gearRatio * (maxRpm - 1400f);
        }
        else
        {
            // High gear: drops RPM on upshift, climbs smoothly to 8500 RPM at 293 km/h
            float gearRatio = System.Math.Clamp((speed - 0.18f) / 0.82f, 0f, 1f);
            rpm = 2400f + gearRatio * (maxRpm - 2400f);
        }

        return new OutRunMvpConditionedOutput(
            RollNorm: Sanitize(rollNorm),
            PitchNorm: Sanitize(pitchNorm),
            SurgeNorm: Sanitize(surgeNorm),
            SwayNorm: Sanitize(swayNorm),
            HeaveNorm: Sanitize(heaveNorm),
            RollDegrees: Sanitize(rollDeg),
            PitchDegrees: Sanitize(pitchDeg),
            YawRateDegPerSec: Sanitize(yawRate),
            LocalSurgeMs2: Sanitize(surgeMs2),
            LocalSwayMs2: Sanitize(swayMs2),
            LocalHeaveMs2: Sanitize(heaveMs2),
            SpeedNorm: gateActive ? speed : 0f,
            SpeedKmh: Sanitize(speedKmh),
            EngineRpm: System.Math.Clamp(Sanitize(rpm), 900f, maxRpm),
            Gear: sample.GearHigh ? "2" : "1",
            GearHigh: sample.GearHigh,
            OffRoadIntensity: Sanitize(offRoadIntensity),
            CrashImpact: Sanitize(crashEnvelope),
            ShiftKickImpulse: Sanitize(shiftKickImpulse),
            ShiftKickActive: shiftKickActive,
            IsDecayingToFlat: !gateActive);
    }

    private static float EffectiveAlpha(float alpha60Hz, float dt)
    {
        float a = System.Math.Clamp(float.IsFinite(alpha60Hz) ? alpha60Hz : 0.18f, 0.01f, 0.99f);
        return 1f - MathF.Pow(1f - a, dt * 60f);
    }

    private static float DecayAlpha(float decayRatePerSec, float dt)
    {
        float rate = System.Math.Clamp(float.IsFinite(decayRatePerSec) ? decayRatePerSec : 4.5f, 0.5f, 20f);
        return 1f - MathF.Exp(-rate * dt);
    }

    private static float Sanitize(float v) => float.IsFinite(v) ? v : 0f;
}
