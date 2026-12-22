using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Safety;

public readonly record struct UniversalSafetyEvaluation(
    TelemetryFrame SanitizedFrame,
    bool HasNonFiniteInput,
    bool DiscontinuityDetected,
    bool IsStaleStream,
    bool CrashDampened,
    bool SafetyEngaged);

/// <summary>
/// Always-active underlying hardware safety layer protecting ALL current AND future games/hooks
/// configured in Motion Forge. Runs unconditionally inside TelemetryEngine.ProcessFrame before
/// any gain, low-pass filter, slew limiter, ButtKicker synthesizer, or DirectInput Stick FFB runs.
///
/// Guarantees enforced across every game and telemetry source:
/// 1) Full finite/NaN/Infinity watchdog across ALL 9 motion channels (angles, angular rates, linear accels)
///    plus throttle, speed, RPM, skid, off-road, crash, shift, and hit fields.
/// 2) Universal 1-frame attitude/orientation discontinuity guard (&gt;45° pitch or &gt;60° roll jump on live hooks
///    triggers a discontinuity flag and zeros single-frame acceleration/rate spikes so slew limiters glide cleanly).
/// 3) Universal stale-hook stream detection (PacketAgeSeconds &gt; 0.45 s on live external hooks smoothly decays
///    all motion and tactile outputs back to flat 0.0 instead of holding a frozen tilt angle).
/// 4) Universal crash/collision rising-edge cooldown (650 ms) &amp; damped impact window (220 ms) so multi-frame
///    crash/flip/spinout flags in any existing or future game cannot repeatedly slam the rig.
/// </summary>
public sealed class UniversalMotionSafetyGuard
{
    public const double StaleHookThresholdSeconds = 0.45;
    public const float MaxSingleFramePitchJumpDeg = 45.0f;
    public const float MaxSingleFrameRollJumpDeg = 60.0f;
    public const float CrashCooldownSeconds = 0.65f;
    public const float CrashImpulseWindowSeconds = 0.22f;
    private const float CrashTriggerThreshold = 0.12f;
    private const float CrashRearmThreshold = 0.08f;

    private bool _hasPrevAttitude;
    private float _prevPitchDeg;
    private float _prevRollDeg;
    private TelemetrySourceMode _prevSourceMode;

    private bool _crashLatched;
    private float _crashCooldownTimer;
    private float _crashImpulseElapsed;
    private float _crashPeakValue;
    private bool _crashImpulseActive;

    public void Reset()
    {
        _hasPrevAttitude = false;
        _prevPitchDeg = 0f;
        _prevRollDeg = 0f;
        _prevSourceMode = TelemetrySourceMode.Idle;
        _crashLatched = false;
        _crashCooldownTimer = 0f;
        _crashImpulseElapsed = 0f;
        _crashPeakValue = 0f;
        _crashImpulseActive = false;
    }

    public void ResetAttitudeBaseline()
    {
        _hasPrevAttitude = false;
        _prevPitchDeg = 0f;
        _prevRollDeg = 0f;
    }

    private static float Sanitize(float value, float fallback = 0f)
        => float.IsFinite(value) ? value : fallback;

    private static double Sanitize(double value, double fallback = 0.0)
        => double.IsFinite(value) ? value : fallback;

    public UniversalSafetyEvaluation Evaluate(TelemetryFrame raw, float dt, bool isActiveContext)
    {
        dt = System.Math.Clamp(Sanitize(dt, 0.01f), 0.001f, 0.25f);

        // 1) Full 9-channel finite watchdog (Angles + Angular Rates + Linear Accelerations)
        bool primaryFinite =
            float.IsFinite(raw.PitchDegrees) &&
            float.IsFinite(raw.RollDegrees) &&
            float.IsFinite(raw.YawDegrees) &&
            float.IsFinite(raw.PitchRateDegPerSec) &&
            float.IsFinite(raw.RollRateDegPerSec) &&
            float.IsFinite(raw.YawRateDegPerSec) &&
            float.IsFinite(raw.LocalSurgeMs2) &&
            float.IsFinite(raw.LocalSwayMs2) &&
            float.IsFinite(raw.LocalHeaveMs2);

        bool hasNonFinite = !primaryFinite;
        bool safetyEngaged = hasNonFinite;

        float pitch = Sanitize(raw.PitchDegrees);
        float roll = Sanitize(raw.RollDegrees);
        float yaw = Sanitize(raw.YawDegrees);
        float pitchRate = Sanitize(raw.PitchRateDegPerSec);
        float rollRate = Sanitize(raw.RollRateDegPerSec);
        float yawRate = Sanitize(raw.YawRateDegPerSec);
        float surge = Sanitize(raw.LocalSurgeMs2);
        float sway = Sanitize(raw.LocalSwayMs2);
        float heave = Sanitize(raw.LocalHeaveMs2);
        float crashIn = System.Math.Clamp(Sanitize(raw.CrashImpact), 0f, 1f);
        float hitIn = System.Math.Clamp(Sanitize(raw.HitImpactIntensity), 0f, 1f);
        double packetAge = Sanitize(raw.PacketAgeSeconds, 0.0);

        // 2) Universal Stale-Hook Stream Guard (protects ALL MAME ROMs, External UDP hooks, and future hook sources)
        bool isExternalHook = raw.SourceMode is TelemetrySourceMode.MameTcpHook or TelemetrySourceMode.ExternalHookUdp;
        bool isStaleStream = isExternalHook &&
                             raw.IsSessionRunning &&
                             raw.IsDataValid &&
                             !raw.IsSessionPaused &&
                             packetAge > StaleHookThresholdSeconds;
        if (isStaleStream)
            safetyEngaged = true;

        // 3) Universal 1-Frame Attitude Discontinuity Guard (protects MemoryReader, MAME, ExternalUDP, and future hooks)
        bool discontinuity = raw.DiscontinuityTriggered || hasNonFinite;
        if (raw.SourceMode != _prevSourceMode)
        {
            _hasPrevAttitude = false;
            _prevSourceMode = raw.SourceMode;
        }

        bool liveTrackable = isActiveContext &&
                             !isStaleStream &&
                             !hasNonFinite &&
                             raw.IsSessionRunning &&
                             raw.IsDataValid &&
                             !raw.IsSessionPaused &&
                             raw.SourceMode != TelemetrySourceMode.TestSimulator;

        if (liveTrackable)
        {
            if (_hasPrevAttitude && !raw.DiscontinuityTriggered)
            {
                float dPitch = MathF.Abs(AngleMath.ShortestAngleDeltaDeg(pitch, _prevPitchDeg));
                float dRoll = MathF.Abs(AngleMath.ShortestAngleDeltaDeg(roll, _prevRollDeg));

                if (dPitch > MaxSingleFramePitchJumpDeg || dRoll > MaxSingleFrameRollJumpDeg)
                {
                    discontinuity = true;
                    safetyEngaged = true;
                    // Neutralize single-frame derivative/acceleration spikes; slew limiters will smoothly glide attitude.
                    pitchRate = 0f;
                    rollRate = 0f;
                    yawRate = 0f;
                    surge = 0f;
                    sway = 0f;
                    heave = 0f;
                }
            }

            _prevPitchDeg = pitch;
            _prevRollDeg = roll;
            _hasPrevAttitude = true;
        }
        else if (!isActiveContext || !raw.IsSessionRunning || raw.IsSessionPaused || isStaleStream)
        {
            _hasPrevAttitude = false;
        }

        // 4) Universal Crash/Collision Rising-Edge Cooldown & Sustained-Slam Dampener (all current & future games)
        if (_crashCooldownTimer > 0f)
            _crashCooldownTimer = System.Math.Max(0f, _crashCooldownTimer - dt);

        bool crashDampened = false;
        float crashOut = crashIn;

        if (!isActiveContext || isStaleStream || raw.IsSessionPaused || !raw.IsSessionRunning)
        {
            _crashLatched = false;
            _crashImpulseActive = false;
            _crashImpulseElapsed = 0f;
            _crashPeakValue = 0f;
            crashOut = 0f;
        }
        else
        {
            if (crashIn < CrashRearmThreshold)
                _crashLatched = false;

            if (crashIn >= CrashTriggerThreshold)
            {
                if (!_crashLatched && _crashCooldownTimer <= 0f)
                {
                    // Fresh rising-edge crash impact: allow full initial peak on frame 0, then decay smoothly over 220 ms
                    _crashLatched = true;
                    _crashCooldownTimer = CrashCooldownSeconds;
                    _crashImpulseActive = true;
                    _crashImpulseElapsed = 0f;
                    _crashPeakValue = crashIn;
                    crashOut = crashIn;
                }
                else if (_crashImpulseActive)
                {
                    _crashImpulseElapsed += dt;
                    if (_crashImpulseElapsed >= CrashImpulseWindowSeconds)
                    {
                        _crashImpulseActive = false;
                        crashOut = 0f;
                        crashDampened = true;
                    }
                    else
                    {
                        float env = MathF.Exp(-10.0f * _crashImpulseElapsed);
                        crashOut = System.Math.Min(crashIn, _crashPeakValue * env);
                        if (crashOut < crashIn - 0.05f)
                            crashDampened = true;
                    }
                }
                else
                {
                    // Sustained crash flag held across flip/spinout animation or re-triggered within cooldown -> suppress!
                    crashOut = 0f;
                    crashDampened = true;
                }

                if (crashDampened)
                {
                    safetyEngaged = true;
                    // Dampen raw crash-driven braking/heave slam when sustained crash flag is suppressed
                    surge *= 0.30f;
                    heave *= 0.30f;
                }
            }
            else if (_crashImpulseActive)
            {
                _crashImpulseElapsed += dt;
                if (_crashImpulseElapsed >= CrashImpulseWindowSeconds)
                {
                    _crashImpulseActive = false;
                    crashOut = 0f;
                }
                else
                {
                    crashOut = System.Math.Max(crashIn, _crashPeakValue * MathF.Exp(-10.0f * _crashImpulseElapsed));
                }
            }
        }

        // Build fully sanitized frame (zero NaN/Inf can escape Layer 1 into any downstream system)
        var sanitized = raw with
        {
            PitchDegrees = pitch,
            RollDegrees = roll,
            YawDegrees = yaw,
            PitchRateDegPerSec = pitchRate,
            RollRateDegPerSec = rollRate,
            YawRateDegPerSec = yawRate,
            LocalSurgeMs2 = surge,
            LocalSwayMs2 = sway,
            LocalHeaveMs2 = heave,
            LocalVelocityForwardMps = Sanitize(raw.LocalVelocityForwardMps),
            LocalVelocityLateralMps = Sanitize(raw.LocalVelocityLateralMps),
            LocalVelocityUpMps = Sanitize(raw.LocalVelocityUpMps),
            PositionNorth = Sanitize(raw.PositionNorth),
            PositionEast = Sanitize(raw.PositionEast),
            PositionUp = Sanitize(raw.PositionUp),
            SpeedKmh = System.Math.Max(0f, Sanitize(raw.SpeedKmh)),
            Throttle = System.Math.Clamp(Sanitize(raw.Throttle), 0f, 1f),
            Brake = System.Math.Clamp(Sanitize(raw.Brake), 0f, 1f),
            BoostLevel = System.Math.Clamp(Sanitize(raw.BoostLevel), 0f, 1f),
            SkidIntensity = System.Math.Clamp(Sanitize(raw.SkidIntensity), 0f, 1f),
            OffRoadIntensity = System.Math.Clamp(Sanitize(raw.OffRoadIntensity), 0f, 1f),
            CrashImpact = crashOut,
            ShiftKickImpulse = System.Math.Clamp(Sanitize(raw.ShiftKickImpulse), 0f, 1f),
            HitImpactIntensity = hitIn,
            HitDirectionX = System.Math.Clamp(Sanitize(raw.HitDirectionX), -1f, 1f),
            EngineRpm = System.Math.Max(0f, Sanitize(raw.EngineRpm)),
            EngineMaxRpm = System.Math.Max(1000f, Sanitize(raw.EngineMaxRpm, 10000f)),
            PacketAgeSeconds = System.Math.Max(0.0, packetAge),
            DiscontinuityTriggered = discontinuity
        };

        return new UniversalSafetyEvaluation(
            SanitizedFrame: sanitized,
            HasNonFiniteInput: hasNonFinite,
            DiscontinuityDetected: discontinuity,
            IsStaleStream: isStaleStream,
            CrashDampened: crashDampened,
            SafetyEngaged: safetyEngaged);
    }
}
