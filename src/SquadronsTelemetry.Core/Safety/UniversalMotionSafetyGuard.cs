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
/// 1) Full 9-channel finite &amp; magnitude sanity watchdog (rejects NaN, Infinity, AND corrupt finite floats like 1e38f
///    that could otherwise poison LPFs or evade modulo wrap checks).
/// 2) Universal attitude/orientation discontinuity guard with 1-frame glitch persistence rejection,
///    dt-scaled aerobatic tolerance, vertical-loop gimbal-lock exemption (|pitch| &gt; 75°), and Yaw teleport detection.
/// 3) Universal stale-hook stream detection for ANY non-local source (including future TelemetrySourceMode enum values)
///    reporting PacketAgeSeconds &gt; 0.45 s.
/// 4) Universal rising-edge cooldown (650 ms) &amp; sustained-slam dampener for BOTH CrashImpact AND raw hook HitImpactIntensity.
/// </summary>
public sealed class UniversalMotionSafetyGuard
{
    public const double StaleHookThresholdSeconds = 0.45;
    public const float MaxSingleFramePitchJumpDeg = 45.0f;
    public const float MaxSingleFrameRollJumpDeg = 60.0f;
    public const float MaxSingleFrameYawJumpDeg = 90.0f;
    public const float MaxSanityAngleDeg = 720.0f;
    public const float MaxSanityRateDegPerSec = 2000.0f;
    public const float MaxSanityAccelMs2 = 200.0f;
    public const float CrashCooldownSeconds = 0.65f;
    public const float CrashImpulseWindowSeconds = 0.22f;
    public const float HitCooldownSeconds = 0.65f;
    public const float HitFullHoldSeconds = 0.12f;
    public const float HitImpulseWindowSeconds = 0.28f;
    private const float CrashTriggerThreshold = 0.12f;
    private const float CrashRearmThreshold = 0.08f;
    private const float CrashAttackTrackSeconds = 0.025f;

    private bool _hasPrevAttitude;
    private float _prevPitchDeg;
    private float _prevRollDeg;
    private float _prevYawDeg;
    private bool _pendingAttitudeJump;
    private TelemetrySourceMode _prevSourceMode;

    private bool _crashLatched;
    private float _crashCooldownTimer;
    private float _crashImpulseElapsed;
    private float _crashPeakValue;
    private bool _crashImpulseActive;

    private bool _hitLatched;
    private float _hitCooldownTimer;
    private float _hitImpulseElapsed;
    private float _hitPeakValue;
    private bool _hitImpulseActive;

    public void Reset()
    {
        _hasPrevAttitude = false;
        _prevPitchDeg = 0f;
        _prevRollDeg = 0f;
        _prevYawDeg = 0f;
        _pendingAttitudeJump = false;
        _prevSourceMode = TelemetrySourceMode.Idle;
        _crashLatched = false;
        _crashCooldownTimer = 0f;
        _crashImpulseElapsed = 0f;
        _crashPeakValue = 0f;
        _crashImpulseActive = false;
        _hitLatched = false;
        _hitCooldownTimer = 0f;
        _hitImpulseElapsed = 0f;
        _hitPeakValue = 0f;
        _hitImpulseActive = false;
    }

    public void ResetAttitudeBaseline()
    {
        _hasPrevAttitude = false;
        _prevPitchDeg = 0f;
        _prevRollDeg = 0f;
        _prevYawDeg = 0f;
        _pendingAttitudeJump = false;
    }

    private static bool IsSaneFloat(float value, float maxAbs)
        => float.IsFinite(value) && MathF.Abs(value) <= maxAbs;

    private static float Sanitize(float value, float fallback = 0f)
        => float.IsFinite(value) ? value : fallback;

    private static float SanitizeBounded(float value, float maxAbs)
        => IsSaneFloat(value, maxAbs) ? value : 0f;

    private static double Sanitize(double value, double fallback = 0.0)
        => double.IsFinite(value) ? value : fallback;

    public UniversalSafetyEvaluation Evaluate(TelemetryFrame raw, float dt, bool isActiveContext)
    {
        dt = System.Math.Clamp(Sanitize(dt, 0.01f), 0.001f, 0.25f);

        // 1) Full 9-channel finite & magnitude sanity watchdog (blocks NaN, Infinity, AND corrupt finite floats like 1e38f)
        bool primarySane =
            IsSaneFloat(raw.PitchDegrees, MaxSanityAngleDeg) &&
            IsSaneFloat(raw.RollDegrees, MaxSanityAngleDeg) &&
            IsSaneFloat(raw.YawDegrees, MaxSanityAngleDeg) &&
            IsSaneFloat(raw.PitchRateDegPerSec, MaxSanityRateDegPerSec) &&
            IsSaneFloat(raw.RollRateDegPerSec, MaxSanityRateDegPerSec) &&
            IsSaneFloat(raw.YawRateDegPerSec, MaxSanityRateDegPerSec) &&
            IsSaneFloat(raw.LocalSurgeMs2, MaxSanityAccelMs2) &&
            IsSaneFloat(raw.LocalSwayMs2, MaxSanityAccelMs2) &&
            IsSaneFloat(raw.LocalHeaveMs2, MaxSanityAccelMs2);

        bool hasNonFinite = !primarySane;
        bool safetyEngaged = hasNonFinite;

        float pitch = SanitizeBounded(raw.PitchDegrees, MaxSanityAngleDeg);
        float roll = SanitizeBounded(raw.RollDegrees, MaxSanityAngleDeg);
        float yaw = SanitizeBounded(raw.YawDegrees, MaxSanityAngleDeg);
        float pitchRate = SanitizeBounded(raw.PitchRateDegPerSec, MaxSanityRateDegPerSec);
        float rollRate = SanitizeBounded(raw.RollRateDegPerSec, MaxSanityRateDegPerSec);
        float yawRate = SanitizeBounded(raw.YawRateDegPerSec, MaxSanityRateDegPerSec);
        float surge = SanitizeBounded(raw.LocalSurgeMs2, MaxSanityAccelMs2);
        float sway = SanitizeBounded(raw.LocalSwayMs2, MaxSanityAccelMs2);
        float heave = SanitizeBounded(raw.LocalHeaveMs2, MaxSanityAccelMs2);
        float crashIn = System.Math.Clamp(Sanitize(raw.CrashImpact), 0f, 1f);
        float hitIn = System.Math.Clamp(Sanitize(raw.HitImpactIntensity), 0f, 1f);
        double packetAge = Sanitize(raw.PacketAgeSeconds, 0.0);

        // 2) Universal Stale-Hook Stream Guard: protects ALL non-local sources (including any future TelemetrySourceMode!)
        bool isLocalSyntheticSource = raw.SourceMode is
            TelemetrySourceMode.Idle or
            TelemetrySourceMode.ControllerPhysics or
            TelemetrySourceMode.TestSimulator;
        bool isStaleStream = !isLocalSyntheticSource &&
                             raw.IsSessionRunning &&
                             raw.IsDataValid &&
                             !raw.IsSessionPaused &&
                             packetAge > StaleHookThresholdSeconds;
        if (isStaleStream)
            safetyEngaged = true;

        // 3) Universal Attitude Discontinuity Guard (with 1-frame glitch persistence rejection, dt-scaled aerobatic tolerance,
        //    vertical-loop gimbal-lock exemption |pitch| > 75°, and 1-frame Yaw teleport detection)
        bool discontinuity = raw.DiscontinuityTriggered || hasNonFinite;
        if (raw.SourceMode != _prevSourceMode)
        {
            ResetAttitudeBaseline();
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
                float dYaw = MathF.Abs(AngleMath.ShortestAngleDeltaDeg(yaw, _prevYawDeg));

                bool nearVerticalGimbal = MathF.Abs(pitch) > 75f || MathF.Abs(_prevPitchDeg) > 75f;
                float pitchLimit = MaxSingleFramePitchJumpDeg + 150f * dt;
                float rollLimit = MaxSingleFrameRollJumpDeg + 260f * dt;
                float yawLimit = MaxSingleFrameYawJumpDeg + 260f * dt;

                bool attitudeJump =
                    dPitch > pitchLimit ||
                    (!nearVerticalGimbal && dRoll > rollLimit) ||
                    (!nearVerticalGimbal && dYaw > yawLimit);

                if (attitudeJump)
                {
                    discontinuity = true;
                    safetyEngaged = true;

                    if (!_pendingAttitudeJump)
                    {
                        // 1-frame glitch filter: hold prior valid attitude for 1 frame so a single corrupt sample
                        // cannot kick _pitchLp/_rollLp OR trigger a second discontinuity on the recovery frame!
                        _pendingAttitudeJump = true;
                        pitch = _prevPitchDeg;
                        roll = _prevRollDeg;
                        yaw = _prevYawDeg;
                    }
                    else
                    {
                        // Jump persisted for 2 consecutive frames -> genuine respawn/teleport: accept new baseline cleanly
                        _pendingAttitudeJump = false;
                        _prevPitchDeg = pitch;
                        _prevRollDeg = roll;
                        _prevYawDeg = yaw;
                    }
                }
                else
                {
                    _pendingAttitudeJump = false;
                    _prevPitchDeg = pitch;
                    _prevRollDeg = roll;
                    _prevYawDeg = yaw;
                }
            }
            else
            {
                _pendingAttitudeJump = false;
                _prevPitchDeg = pitch;
                _prevRollDeg = roll;
                _prevYawDeg = yaw;
                _hasPrevAttitude = true;
            }
        }
        else if (!isActiveContext || !raw.IsSessionRunning || raw.IsSessionPaused || isStaleStream)
        {
            ResetAttitudeBaseline();
        }

        // Whenever any channel is non-finite/corrupt OR a discontinuity occurs (local or upstream),
        // zero ALL 6 rate & linear acceleration channels so no single-frame spike escapes into LPFs!
        if (hasNonFinite || discontinuity)
        {
            pitchRate = 0f;
            rollRate = 0f;
            yawRate = 0f;
            surge = 0f;
            sway = 0f;
            heave = 0f;
            if (hasNonFinite && _hasPrevAttitude)
            {
                pitch = _prevPitchDeg;
                roll = _prevRollDeg;
                yaw = _prevYawDeg;
            }
        }

        // 4) Universal Crash/Collision Rising-Edge Cooldown (650 ms) & Sustained-Slam Dampener (all current & future games)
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
                    if (_crashImpulseElapsed <= CrashAttackTrackSeconds && crashIn > _crashPeakValue)
                    {
                        // Allow 2-3 frame rising crash ramps to reach their true peak without premature clipping
                        _crashPeakValue = crashIn;
                        crashOut = crashIn;
                    }
                    else if (_crashImpulseElapsed >= CrashImpulseWindowSeconds)
                    {
                        _crashImpulseActive = false;
                        crashOut = 0f;
                        crashDampened = true;
                    }
                    else
                    {
                        float env = MathF.Exp(-10.0f * System.Math.Max(0f, _crashImpulseElapsed - CrashAttackTrackSeconds));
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
                    // Strictly monotonic ceiling: never jump upward above crashIn (fixes OutRun MVP 80 ms upward step!)
                    float ceiling = _crashPeakValue * MathF.Exp(-10.0f * System.Math.Max(0f, _crashImpulseElapsed - CrashAttackTrackSeconds));
                    crashOut = System.Math.Min(crashIn, ceiling);
                }
            }
        }

        // 5) Universal Raw-Hook HitImpactIntensity Cooldown (650 ms) & Sustained-Slam Guard (HIGH-9)
        // Allows discrete impacts up to 120 ms full hold + smooth 160 ms decay, then suppresses sustained hit=1.0 slams!
        if (_hitCooldownTimer > 0f)
            _hitCooldownTimer = System.Math.Max(0f, _hitCooldownTimer - dt);

        float hitOut = hitIn;
        if (!isActiveContext || isStaleStream || raw.IsSessionPaused || !raw.IsSessionRunning)
        {
            _hitLatched = false;
            _hitImpulseActive = false;
            _hitImpulseElapsed = 0f;
            _hitPeakValue = 0f;
            hitOut = 0f;
        }
        else
        {
            if (hitIn < CrashRearmThreshold)
                _hitLatched = false;

            if (hitIn >= CrashTriggerThreshold)
            {
                if (!_hitLatched && _hitCooldownTimer <= 0f)
                {
                    _hitLatched = true;
                    _hitCooldownTimer = HitCooldownSeconds;
                    _hitImpulseActive = true;
                    _hitImpulseElapsed = 0f;
                    _hitPeakValue = hitIn;
                    hitOut = hitIn;
                }
                else if (_hitImpulseActive)
                {
                    _hitImpulseElapsed += dt;
                    if (_hitImpulseElapsed <= HitFullHoldSeconds)
                    {
                        _hitPeakValue = System.Math.Max(_hitPeakValue, hitIn);
                        hitOut = hitIn;
                    }
                    else if (_hitImpulseElapsed >= HitImpulseWindowSeconds)
                    {
                        _hitImpulseActive = false;
                        hitOut = 0f;
                        safetyEngaged = true;
                    }
                    else
                    {
                        float tNorm = (_hitImpulseElapsed - HitFullHoldSeconds) / (HitImpulseWindowSeconds - HitFullHoldSeconds);
                        hitOut = System.Math.Min(hitIn, _hitPeakValue * MathF.Exp(-3.5f * tNorm));
                        if (hitOut < hitIn - 0.05f)
                            safetyEngaged = true;
                    }
                }
                else
                {
                    // Sustained multi-frame raw hook hit=1.0 slam suppressed!
                    hitOut = 0f;
                    safetyEngaged = true;
                }
            }
            else if (_hitImpulseActive)
            {
                _hitImpulseElapsed += dt;
                if (_hitImpulseElapsed >= HitImpulseWindowSeconds)
                {
                    _hitImpulseActive = false;
                    hitOut = 0f;
                }
                else
                {
                    hitOut = hitIn;
                }
            }
        }

        // Build fully sanitized frame (zero NaN/Inf/1e38f can escape Layer 1 into any downstream system)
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
            LocalVelocityForwardMps = SanitizeBounded(raw.LocalVelocityForwardMps, 2000f),
            LocalVelocityLateralMps = SanitizeBounded(raw.LocalVelocityLateralMps, 2000f),
            LocalVelocityUpMps = SanitizeBounded(raw.LocalVelocityUpMps, 2000f),
            PositionNorth = Sanitize(raw.PositionNorth),
            PositionEast = Sanitize(raw.PositionEast),
            PositionUp = Sanitize(raw.PositionUp),
            SpeedKmh = System.Math.Clamp(Sanitize(raw.SpeedKmh), 0f, 5000f),
            Throttle = System.Math.Clamp(Sanitize(raw.Throttle), 0f, 1f),
            Brake = System.Math.Clamp(Sanitize(raw.Brake), 0f, 1f),
            BoostLevel = System.Math.Clamp(Sanitize(raw.BoostLevel), 0f, 1f),
            SkidIntensity = System.Math.Clamp(Sanitize(raw.SkidIntensity), 0f, 1f),
            OffRoadIntensity = System.Math.Clamp(Sanitize(raw.OffRoadIntensity), 0f, 1f),
            CrashImpact = crashOut,
            ShiftKickImpulse = System.Math.Clamp(Sanitize(raw.ShiftKickImpulse), 0f, 1f),
            HitImpactIntensity = hitOut,
            HitDirectionX = System.Math.Clamp(Sanitize(raw.HitDirectionX), -1f, 1f),
            EngineRpm = System.Math.Clamp(Sanitize(raw.EngineRpm), 0f, 50000f),
            EngineMaxRpm = System.Math.Clamp(Sanitize(raw.EngineMaxRpm, 10000f), 1000f, 50000f),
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
