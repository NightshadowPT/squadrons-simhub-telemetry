using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Output;

/// <summary>
/// Inputs passed from <see cref="TelemetryEngine"/> into <see cref="ButtKickerTactileSynthesizer"/> each frame.
/// </summary>
public readonly record struct ButtKickerSynthesizerInput(
    TelemetryFrame Raw,
    bool Active,
    bool IsEmergencyParked,
    bool IsRacing,
    float SmoothFade,
    float BaseEngineLevel,
    float EngineRpmScale,
    float EngineRumbleSmooth,
    float BoostSustainSmooth,
    float CombinedHitEnv,
    float CombinedHitDirX,
    float DisplayRpm,
    float DisplayRpmMax);

/// <summary>
/// Normalized, soft-limited, rattle-free ButtKicker / ShakeIt output for the 4 suspension channels,
/// ABS telemetry flag, SimHub Engine RPM, and active UI indicator bitmask.
/// </summary>
public readonly record struct ButtKickerSynthesizerOutput(
    float SuspVelFL,
    float SuspVelFR,
    float SuspVelRL,
    float SuspVelRR,
    bool AbsPulse,
    float SimHubEngineRpm,
    ActiveOutputEffects ActiveEffects,
    bool WasSoftLimited,
    bool IsDecayingToSilent);

/// <summary>
/// Hardware-safe ButtKicker / bass-shaker tactile DSP synthesizer:
///   1) Damped raised-cosine attack (15–20 ms) + exponential decay (100–250 ms) envelopes on ALL event-driven
///      transients (Gear Shift, Crash, Turbo/Boost Kick, Primary Gun, Missile Launch, Incoming Hit Impact) — ZERO raw square steps.
///   2) Staggered, alias-free pure sinusoidal modulation + low-pass filtered chatter (ZERO rectified Abs(Sin) cusps)
///      mapped cleanly onto safe 28–42 Hz (impacts), 35–55 Hz (continuous), and &lt;= 65–75 Hz (chatter) SimHub bands.
///   3) Per-event minimum re-trigger cooldowns preventing rapid-fire transducer machine-gunning.
///   4) Smooth C1-continuous soft-knee master output limiter keeping combined output normalized to [0.0, 1.0]
///      with a configurable ceiling (default 0.85) so stacked effects never clip the amplifier.
///   5) Idle / pause / menu / stale-telemetry safety gate that smoothly decays all tactile outputs to 0.0.
/// </summary>
public sealed class ButtKickerTactileSynthesizer
{
    private const float TwoPi = MathF.PI * 2f;

    // Event-driven damped impulse channels (each enforces smooth attack, exp decay, and re-trigger cooldown)
    private readonly DampedImpulseChannel _crashImpulse = new();
    private readonly DampedImpulseChannel _gearShiftImpulse = new();
    private readonly DampedImpulseChannel _turboKickImpulse = new();
    private readonly DampedImpulseChannel _primaryGunImpulse = new();
    private readonly DampedImpulseChannel _missileImpulse = new();
    private readonly DampedImpulseChannel _hitImpactImpulse = new();

    // Rising-edge trackers for binary / threshold triggers
    private bool _prevCrashActive;
    private bool _prevShiftActive;
    private bool _prevBoostActive;
    private bool _prevMissileActive;
    private bool _prevHitActive;
    private bool _gunSideToggle;
    private float _absSkidCooldown;

    // Continuous smooth onset/release envelopes (prevents binary toggle clicks on Drift/OffRoad/Skid/Road)
    private float _roadSmooth;
    private float _skidSmooth;
    private float _offRoadSmooth;
    private float _driftSmooth;
    private float _jetBuffetSmooth;
    private float _singleSeatDuckAmount;

    // Staggered phase accumulators (no two continuous effects share the same frequency)
    private float _enginePhase;
    private float _roadPhase;
    private float _afterburnerPhase;
    private float _driftPhase;
    private float _offRoadPhaseA;
    private float _offRoadPhaseB;
    private float _skidPhase;

    // Low-pass filters capping chatter/rumble smoothness
    private readonly LowPassFilter _offRoadLpfL = new();
    private readonly LowPassFilter _offRoadLpfR = new();
    private readonly LowPassFilter _skidLpf = new();

    // Final output state for smooth idle/pause decay gate (zero instant cut clicks!)
    private float _outFL;
    private float _outFR;
    private float _outRL;
    private float _outRR;
    private float _outSimHubRpm;

    /// <summary>
    /// Smooth C1-continuous soft-knee master output limiter keeping combined tactile output
    /// normalized within [0.0, 1.0] and asymptotically bounded by <paramref name="ceiling"/> (default 0.85).
    /// Strictly 1:1 linear below <paramref name="knee"/> so single-effect slider scaling remains exact.
    /// </summary>
    public static float ApplyMasterSoftLimiter(float rawValue, float knee, float ceiling, out bool wasLimited)
    {
        if (!float.IsFinite(rawValue) || rawValue <= 0f)
        {
            wasLimited = false;
            return 0f;
        }

        float safeCeiling = System.Math.Clamp(float.IsFinite(ceiling) ? ceiling : 0.85f, 0.15f, 1.0f);
        float safeKnee = System.Math.Clamp(float.IsFinite(knee) ? knee : safeCeiling * 0.80f, 0.05f, safeCeiling - 0.02f);

        if (rawValue <= safeKnee)
        {
            wasLimited = false;
            return rawValue;
        }

        wasLimited = true;
        float headroom = safeCeiling - safeKnee;
        float limited = safeKnee + headroom * MathF.Tanh((rawValue - safeKnee) / headroom);
        return System.Math.Clamp(limited, 0f, safeCeiling);
    }

    public void Reset()
    {
        _crashImpulse.Reset();
        _gearShiftImpulse.Reset();
        _turboKickImpulse.Reset();
        _primaryGunImpulse.Reset();
        _missileImpulse.Reset();
        _hitImpactImpulse.Reset();

        _prevCrashActive = false;
        _prevShiftActive = false;
        _prevBoostActive = false;
        _prevMissileActive = false;
        _prevHitActive = false;
        _gunSideToggle = false;
        _absSkidCooldown = 0f;

        _roadSmooth = 0f;
        _skidSmooth = 0f;
        _offRoadSmooth = 0f;
        _driftSmooth = 0f;
        _jetBuffetSmooth = 0f;
        _singleSeatDuckAmount = 0f;

        _enginePhase = 0f;
        _roadPhase = 0f;
        _afterburnerPhase = 0f;
        _driftPhase = 0f;
        _offRoadPhaseA = 0f;
        _offRoadPhaseB = 0f;
        _skidPhase = 0f;

        _offRoadLpfL.Reset(0f);
        _offRoadLpfR.Reset(0f);
        _skidLpf.Reset(0f);

        _outFL = 0f;
        _outFR = 0f;
        _outRL = 0f;
        _outRR = 0f;
        _outSimHubRpm = 0f;
    }

    public ButtKickerSynthesizerOutput Step(
        in ButtKickerSynthesizerInput input,
        MotionTuningSettings tuning,
        ImpactDetectionSettings impactCfg,
        ButtKickerTactileSettings cfg,
        float dt)
    {
        dt = System.Math.Clamp(float.IsFinite(dt) ? dt : 0.01f, 0.001f, 0.1f);
        cfg ??= new ButtKickerTactileSettings();

        if (input.IsEmergencyParked)
        {
            Reset();
            return new ButtKickerSynthesizerOutput(0f, 0f, 0f, 0f, false, 0f, ActiveOutputEffects.None, false, false);
        }

        if (_absSkidCooldown > 0f)
            _absSkidCooldown = System.Math.Max(0f, _absSkidCooldown - dt);

        // Idle / pause / menu / stale-telemetry safety gate: smoothly decay all tactile outputs & RPM to 0.0
        if (!input.Active)
        {
            _prevCrashActive = false;
            _prevShiftActive = false;
            _prevBoostActive = false;
            _prevMissileActive = false;
            _prevHitActive = false;

            // Advance cooldown timers while paused so stale pulses finish naturally
            _crashImpulse.Step(dt);
            _gearShiftImpulse.Step(dt);
            _turboKickImpulse.Step(dt);
            _primaryGunImpulse.Step(dt);
            _missileImpulse.Step(dt);
            _hitImpactImpulse.Step(dt);

            float decayRate = System.Math.Clamp(float.IsFinite(cfg.PauseIdleDecayRatePerSec) ? cfg.PauseIdleDecayRatePerSec : 8.0f, 1.5f, 30.0f);
            float decayFactor = MathF.Exp(-decayRate * dt);
            _roadSmooth *= decayFactor;
            _skidSmooth *= decayFactor;
            _offRoadSmooth *= decayFactor;
            _driftSmooth *= decayFactor;
            _jetBuffetSmooth *= decayFactor;
            _singleSeatDuckAmount *= decayFactor;

            _outFL *= decayFactor;
            _outFR *= decayFactor;
            _outRL *= decayFactor;
            _outRR *= decayFactor;
            _outSimHubRpm *= decayFactor;

            if (_outFL < 0.001f) _outFL = 0f;
            if (_outFR < 0.001f) _outFR = 0f;
            if (_outRL < 0.001f) _outRL = 0f;
            if (_outRR < 0.001f) _outRR = 0f;
            if (_outSimHubRpm < 10f) _outSimHubRpm = 0f;

            bool stillDecaying = _outFL > 0f || _outFR > 0f || _outRL > 0f || _outRR > 0f || _outSimHubRpm > 0f;
            return new ButtKickerSynthesizerOutput(
                SuspVelFL: _outFL,
                SuspVelFR: _outFR,
                SuspVelRL: _outRL,
                SuspVelRR: _outRR,
                AbsPulse: false,
                SimHubEngineRpm: _outSimHubRpm,
                ActiveEffects: ActiveOutputEffects.None,
                WasSoftLimited: false,
                IsDecayingToSilent: stillDecaying);
        }

        var raw = input.Raw;
        bool isRacing = input.IsRacing;
        bool isSingleUnderSeat = tuning.ButtKickerLayout == ButtKickerLayoutMode.SingleUnderSeat;

        float hScale = ClampFinite(tuning.HapticsStrength, 0f, 2f, 0.85f) * ClampFinite(input.SmoothFade, 0f, 1f, 0f);
        float roadScale = ClampFinite(tuning.RoadRumbleStrength, 0f, 2f, 0.60f) * hScale;
        float weaponShakerScale = ClampFinite(tuning.WeaponShakerIntensity, 0f, 2f, 1f);
        float missileShakerScale = ClampFinite(tuning.MissileShakerIntensity, 0f, 2f, 1f);
        float boostKickShakerScale = ClampFinite(tuning.BoostShakerIntensity, 0f, 2f, 1f);
        float boostSustainShakerScale = ClampFinite(tuning.BoostSustainShakerIntensity, 0f, 2f, 0.75f);
        float driftBuffetScale = ClampFinite(tuning.DriftBuffetShakerIntensity, 0f, 2f, 0.85f);
        float offRoadScale = ClampFinite(tuning.OffRoadAndCrashShakerIntensity, 0f, 2f, 1f);
        float hitBkStr = ClampFinite(impactCfg.ButtKickerHitStrength, 0f, 2f, 1f);
        float rpmScale = ClampFinite(tuning.EngineRpmIntensity, 0f, 2f, 0.65f);

        // ── 1. Trigger & Step Damped Impulse Envelopes (15–20 ms smooth attack + 100–250 ms exp decay + cooldowns) ──

        // 1a. Turbo / Afterburner Ignition Kick (rising edge on BoostActive)
        bool boostNow = raw.BoostActive;
        if (boostNow && !_prevBoostActive)
        {
            _turboKickImpulse.Trigger(1.0f, ClampFinite(cfg.TurboKickAttackMs, 10f, 60f, 18f), ClampFinite(cfg.TurboKickDecayMs, 60f, 500f, 175f), ClampFinite(cfg.TurboKickCooldownMs, 100f, 2000f, 250f));
        }
        _prevBoostActive = boostNow;
        float turboKickEnv = _turboKickImpulse.Step(dt);

        // 1b. Racing Crash Impact (rising edge on CrashImpact > 0.05 with 500–800 ms cooldown)
        bool crashNow = isRacing && raw.CrashImpact > 0.05f;
        if (crashNow && !_prevCrashActive)
        {
            float crashMag = ClampFinite(raw.CrashImpact, 0.25f, 1.0f, 0.5f);
            _crashImpulse.Trigger(crashMag, ClampFinite(cfg.CrashAttackMs, 10f, 60f, 18f), ClampFinite(cfg.CrashDecayMs, 60f, 500f, 220f), ClampFinite(cfg.CrashCooldownMs, 250f, 3000f, 650f));
        }
        _prevCrashActive = crashNow;
        float crashEnv = isRacing ? _crashImpulse.Step(dt) : 0f;

        // 1c. Gear Shift Thump (rising edge on ShiftKickImpulse > 0.02 with crisp 18 ms attack, 55 ms decay, 280 ms cooldown)
        bool shiftNow = isRacing && raw.ShiftKickImpulse > 0.02f;
        if (shiftNow && !_prevShiftActive)
        {
            float shiftMag = ClampFinite(raw.ShiftKickImpulse, 0.35f, 1.0f, 0.5f);
            _gearShiftImpulse.Trigger(shiftMag, ClampFinite(cfg.GearShiftAttackMs, 10f, 60f, 18f), ClampFinite(cfg.GearShiftDecayMs, 45f, 350f, 55f), ClampFinite(cfg.GearShiftCooldownMs, 80f, 2000f, 280f));
        }
        else if (shiftNow)
        {
            _gearShiftImpulse.BoostMagnitudeDuringAttack(raw.ShiftKickImpulse);
        }
        _prevShiftActive = shiftNow;
        float shiftEnv = isRacing ? _gearShiftImpulse.Step(dt) : 0f;

        // 1d. Primary Weapon / Cannon Recoil (auto-retriggers while held at >= PrimaryGunCooldownMs, smooth attack/decay)
        if (!isRacing && raw.WeaponsFiring && _primaryGunImpulse.CanTrigger)
        {
            _gunSideToggle = !_gunSideToggle;
            _primaryGunImpulse.Trigger(1.0f, ClampFinite(cfg.PrimaryGunAttackMs, 10f, 60f, 16f), ClampFinite(cfg.PrimaryGunDecayMs, 60f, 500f, 115f), ClampFinite(cfg.PrimaryGunCooldownMs, 80f, 2000f, 150f));
        }
        float gunEnv = !isRacing ? _primaryGunImpulse.Step(dt) : 0f;

        // 1e. Missile Launch Kick + Whoosh (rising edge with 750 ms reload cooldown)
        bool missileNow = !isRacing && raw.MissileFired;
        if (missileNow && !_prevMissileActive)
        {
            _missileImpulse.Trigger(1.0f, ClampFinite(cfg.MissileAttackMs, 10f, 60f, 18f), ClampFinite(cfg.MissileDecayMs, 60f, 500f, 240f), ClampFinite(cfg.MissileCooldownMs, 250f, 3000f, 750f));
        }
        _prevMissileActive = missileNow;
        float missileEnv = !isRacing ? _missileImpulse.Step(dt) : 0f;

        // 1f. Incoming Hit Impact (rising edge on CombinedHitEnv > 0.02 with cooldown; tracks full peak during attack)
        //     In racing mode, suppress duplicate hit impulse while dedicated CrashImpact is already firing.
        bool hitNow = input.CombinedHitEnv > 0.02f && !(isRacing && raw.CrashImpact > 0.05f);
        if (hitNow && !_prevHitActive)
        {
            float hitMag = ClampFinite(input.CombinedHitEnv, 0.30f, 1.0f, 0.5f);
            _hitImpactImpulse.Trigger(hitMag, ClampFinite(cfg.HitImpactAttackMs, 10f, 60f, 15f), ClampFinite(cfg.HitImpactDecayMs, 60f, 500f, 210f), ClampFinite(cfg.HitImpactCooldownMs, 100f, 2000f, 250f));
        }
        else if (hitNow)
        {
            _hitImpactImpulse.BoostMagnitudeDuringAttack(input.CombinedHitEnv);
        }
        _prevHitActive = hitNow;
        float hitEnv = _hitImpactImpulse.Step(dt);

        // ── 2. Smooth Continuous Onset/Release Envelopes (eliminates binary step clicks) ──
        float contAttackSec = ClampFinite(cfg.ContinuousAttackMs, 10f, 200f, 35f) * 0.001f;
        float contReleaseSec = ClampFinite(cfg.ContinuousReleaseMs, 30f, 500f, 120f) * 0.001f;

        float speedNorm = isRacing ? ClampFinite(raw.SpeedKmh / 260f, 0f, 1.25f, 0f) : 0f;
        float roadTarget = (isRacing && speedNorm > 0.04f) ? ClampFinite(speedNorm, 0f, 1.0f, 0f) : 0f;
        float skidTarget = (isRacing && raw.SkidIntensity > 0.12f) ? ClampFinite(raw.SkidIntensity, 0f, 1.0f, 0f) : 0f;
        float offRoadTarget = (isRacing && raw.OffRoadIntensity > 0.05f) ? ClampFinite(raw.OffRoadIntensity, 0f, 1.0f, 0f) : 0f;
        float driftTarget = (!isRacing && raw.DriftActive) ? 1.0f : 0f;
        float jetBuffetTarget = (!isRacing && raw.OffRoadIntensity > 0.05f) ? ClampFinite(raw.OffRoadIntensity, 0f, 1.0f, 0f) : 0f;

        _roadSmooth = StepSmoothEnvelope(_roadSmooth, roadTarget, contAttackSec, contReleaseSec, dt);
        _skidSmooth = StepSmoothEnvelope(_skidSmooth, skidTarget, contAttackSec, contReleaseSec, dt);
        _offRoadSmooth = StepSmoothEnvelope(_offRoadSmooth, offRoadTarget, contAttackSec, contReleaseSec, dt);
        _driftSmooth = StepSmoothEnvelope(_driftSmooth, driftTarget, contAttackSec, contReleaseSec, dt);
        _jetBuffetSmooth = StepSmoothEnvelope(_jetBuffetSmooth, jetBuffetTarget, contAttackSec, contReleaseSec, dt);

        // ── 3. Single Under-Seat Smart Transient Priority Soft-Ducking ──
        float transientPriority = 0f;
        if (isSingleUnderSeat && hScale > 0.001f)
        {
            if (missileEnv > 0.01f && missileShakerScale > 0.001f)
                transientPriority = System.Math.Max(transientPriority, System.Math.Clamp(missileEnv * missileShakerScale, 0f, 1f));
            if (hitEnv > 0.01f && hitBkStr > 0.01f)
                transientPriority = System.Math.Max(transientPriority, System.Math.Clamp(hitEnv * hitBkStr, 0f, 1f));
            if (turboKickEnv > 0.01f && boostKickShakerScale > 0.005f)
                transientPriority = System.Math.Max(transientPriority, System.Math.Clamp(turboKickEnv * boostKickShakerScale, 0f, 1f));
            if (gunEnv > 0.01f && weaponShakerScale > 0.005f)
                transientPriority = System.Math.Max(transientPriority, System.Math.Clamp(gunEnv * weaponShakerScale, 0f, 1f));
            if (crashEnv > 0.01f && offRoadScale > 0.001f)
                transientPriority = System.Math.Max(transientPriority, System.Math.Clamp(crashEnv * offRoadScale, 0f, 1f));
            if (shiftEnv > 0.01f && weaponShakerScale > 0.005f && tuning.EnableBoostGearKick)
                transientPriority = System.Math.Max(transientPriority, System.Math.Clamp(shiftEnv * 0.10f, 0f, 1f));
        }

        float duckRate = transientPriority > _singleSeatDuckAmount ? 55.0f : 8.0f;
        _singleSeatDuckAmount += (transientPriority - _singleSeatDuckAmount) * (1f - MathF.Exp(-duckRate * dt));
        if (_singleSeatDuckAmount < 0.001f && transientPriority == 0f)
            _singleSeatDuckAmount = 0f;
        float bgDuckFactor = isSingleUnderSeat ? (1.0f - 0.48f * _singleSeatDuckAmount) : 1.0f;

        // ── 4. Advance Staggered Alias-Free Phase Accumulators & Chatter LPF Cutoff ──
        // Staggered envelope modulation rates keep all continuous channels distinct and strictly alias-free at 60–100 Hz
        // while SimHub ShakeIt's ToneOutput carrier sits cleanly in the 36–54 Hz band (zero dual-oscillator overlap).
        float engineMinHz = ClampFinite(cfg.EngineRpmFreqMinHz, 35f, 50f, 36f);
        float engineMaxHz = ClampFinite(cfg.EngineRpmFreqMaxHz, engineMinHz + 2f, 55f, 46f);
        float engineModHz = MapPhysicalToEnvelopeHz(engineMinHz + (engineMaxHz - engineMinHz) * ClampFinite(input.BaseEngineLevel, 0f, 1f, 0f), 12.2f, 17.0f, 35f, 55f);
        _enginePhase = (_enginePhase + TwoPi * engineModHz * dt) % TwoPi;

        float roadMinHz = ClampFinite(cfg.SpeedRoadFreqMinHz, 35f, 50f, 43f);
        float roadMaxHz = ClampFinite(cfg.SpeedRoadFreqMaxHz, roadMinHz + 2f, 55f, 53f);
        float roadModHz = MapPhysicalToEnvelopeHz(roadMinHz + (roadMaxHz - roadMinHz) * ClampFinite(speedNorm, 0f, 1f, 0f), 9.6f, 14.2f, 35f, 55f);
        _roadPhase = (_roadPhase + TwoPi * roadModHz * dt) % TwoPi;

        float driftModHz = MapPhysicalToEnvelopeHz(ClampFinite(cfg.DriftBuffetFreqHz, 35f, 55f, 48f), 14.5f, 18.0f, 35f, 55f);
        _driftPhase = (_driftPhase + TwoPi * driftModHz * dt) % TwoPi;

        float abModHz = MapPhysicalToEnvelopeHz(ClampFinite(cfg.AfterburnerSustainFreqHz, 35f, 55f, 52f), 17.5f, 21.0f, 35f, 55f);
        _afterburnerPhase = (_afterburnerPhase + TwoPi * abModHz * dt) % TwoPi;

        // Chatter waves (pure smooth sinusoids, ZERO rectified Abs(Sin) cusps) + LPF capped <= ChatterLowPassCutoffHz
        float offRoadModHz = MapPhysicalToEnvelopeHz(ClampFinite(cfg.OffRoadChatterFreqHz, 40f, 75f, 56f), 18.0f, 22.5f, 40f, 75f);
        _offRoadPhaseA = (_offRoadPhaseA + TwoPi * offRoadModHz * dt) % TwoPi;
        _offRoadPhaseB = (_offRoadPhaseB + TwoPi * (offRoadModHz * 0.67f) * dt) % TwoPi;

        float skidModHz = MapPhysicalToEnvelopeHz(ClampFinite(cfg.TireSkidChatterFreqHz, 40f, 75f, 62f), 20.0f, 24.5f, 40f, 75f);
        _skidPhase = (_skidPhase + TwoPi * skidModHz * dt) % TwoPi;

        // Effective LPF cutoff capped by both configured ChatterLowPassCutoffHz (65–75 Hz) and Nyquist-safe smoothing
        float chatterLpfHz = System.Math.Min(
            ClampFinite(cfg.ChatterLowPassCutoffHz, 20f, 75f, 70f),
            0.35f / dt);

        var activeEffects = ActiveOutputEffects.None;
        bool absPulse = false;
        float suspFL = 0f, suspFR = 0f, suspRL = 0f, suspRR = 0f;

        // SingleUnderSeat anti-stacking accumulators:
        // - Ambient continuous layers (Engine RPM, Road Texture, Afterburner Sustain) combine via RMS and duck smoothly
        //   under impacts (bgDuckFactor).
        // - Active surface/maneuver layers (Tire Skid, Off-Road, Drift, Jet Buffet) combine with the ducked ambient bus
        //   via RMS power-sum so simultaneous continuous effects never stack linearly into a loud clipped bass wall,
        //   while keeping individual sliders (such as OffRoadAndCrashShakerIntensity) 100% linear!
        // - Transient impulses (Gun, Missile, Boost Kick, Crash, Gear Shift, Hit) also combine via RMS power-sum.
        float monoBgSqSum = 0f;
        float monoSurfaceSqSum = 0f;
        float monoTransSqSum = 0f;

        // ── 5. Synthesize Racing vs Flight/Space Tactile Mix ──
        if (isRacing)
        {
            // 5a. Speed-Proportional Road Texture Rumble (Continuous, 43–53 Hz band)
            if (tuning.EnableSpeedRoadRumble && tuning.EnableSuspensionHaptics && _roadSmooth > 0.005f && roadScale > 0.001f)
            {
                float roadWave = 0.50f + 0.50f * MathF.Sin(_roadPhase);
                float roadAmp = _roadSmooth * cfg.SpeedRoadGain * roadScale * roadWave;
                if (isSingleUnderSeat)
                    monoBgSqSum += roadAmp * roadAmp;
                else
                    AddWeighted(roadAmp * bgDuckFactor, frontWeight: 0.90f, rearWeight: 1.00f, ref suspFL, ref suspFR, ref suspRL, ref suspRR);
                activeEffects |= ActiveOutputEffects.ButtKickerRoadRumble;
            }

            // 5b. Tire Skid / Slip Chatter (Smooth low-passed sinusoid <= 64 Hz — ZERO Abs(Sin) cusps!)
            float skidShakerScale = driftBuffetScale;
            if (_skidSmooth > 0.005f && skidShakerScale > 0.001f && hScale > 0.001f)
            {
                // Optional debounced ABS telemetry flag for SimHub dashboards (MotionForge.siprofile mutes binary ABSActive audio!)
                if (raw.SkidIntensity > 0.25f && tuning.EnableWeaponAbsHaptics && skidShakerScale >= 0.25f && hScale >= 0.15f && _absSkidCooldown <= 0f)
                {
                    absPulse = true;
                    _absSkidCooldown = ClampFinite(cfg.SmallBumpCooldownMs, 100f, 500f, 180f) * 0.001f;
                }

                if (tuning.EnableSuspensionHaptics)
                {
                    float rawSkid = (0.12f + 0.88f * (0.50f + 0.50f * MathF.Sin(_skidPhase))) * _skidSmooth * cfg.TireSkidGain * skidShakerScale * hScale;
                    float filteredSkid = System.Math.Max(0f, _skidLpf.Update(rawSkid, dt, chatterLpfHz));
                    if (isSingleUnderSeat)
                        monoSurfaceSqSum += filteredSkid * filteredSkid;
                    else
                        AddWeighted(filteredSkid, frontWeight: 0.60f, rearWeight: 1.00f, ref suspFL, ref suspFR, ref suspRL, ref suspRR);
                }
                if (tuning.EnableSuspensionHaptics || tuning.EnableWeaponAbsHaptics)
                    activeEffects |= ActiveOutputEffects.ButtKickerDriftSkid;
            }
            else
            {
                _skidLpf.Update(0f, dt, chatterLpfHz);
            }

            // 5c. Off-Road Gravel & Curbs (Smooth low-passed dual-sine <= 58 Hz) + Racing Crash Damped Impulse (30 Hz, 650 ms cooldown)
            bool hasOffRoad = _offRoadSmooth > 0.005f;
            bool hasCrash = crashEnv > 0.005f;
            if (tuning.EnableSuspensionHaptics && offRoadScale > 0.001f && hScale > 0.001f && (hasOffRoad || hasCrash))
            {
                float offL = 0f, offR = 0f;
                if (hasOffRoad)
                {
                    float waveL = 0.50f + 0.50f * (0.72f * MathF.Sin(_offRoadPhaseA) + 0.28f * MathF.Cos(_offRoadPhaseB));
                    float waveR = 0.50f + 0.50f * (0.72f * MathF.Cos(_offRoadPhaseA * 0.93f) + 0.28f * MathF.Sin(_offRoadPhaseB * 1.07f));
                    offL = System.Math.Max(0f, _offRoadLpfL.Update(_offRoadSmooth * waveL * cfg.OffRoadGain * offRoadScale * hScale, dt, chatterLpfHz));
                    offR = System.Math.Max(0f, _offRoadLpfR.Update(_offRoadSmooth * waveR * cfg.OffRoadGain * offRoadScale * hScale, dt, chatterLpfHz));
                }
                else
                {
                    _offRoadLpfL.Update(0f, dt, chatterLpfHz);
                    _offRoadLpfR.Update(0f, dt, chatterLpfHz);
                }

                float crashAmp = hasCrash ? crashEnv * cfg.CrashImpactGain * offRoadScale * hScale : 0f;
                if (isSingleUnderSeat)
                {
                    float offMono = 0.5f * (offL + offR);
                    monoSurfaceSqSum += offMono * offMono;
                    monoTransSqSum += crashAmp * crashAmp;
                }
                else
                {
                    suspFL += offL + crashAmp;
                    suspFR += offR + crashAmp;
                    suspRL += offL + crashAmp;
                    suspRR += offR + crashAmp;
                }
                activeEffects |= ActiveOutputEffects.ButtKickerOffRoadCrash;
            }
            else
            {
                _offRoadLpfL.Update(0f, dt, chatterLpfHz);
                _offRoadLpfR.Update(0f, dt, chatterLpfHz);
            }

            // 5d. Turbo / Nitro Ignition Kick (Damped impulse, 34 Hz band, 250 ms cooldown)
            if (tuning.EnableSuspensionHaptics && turboKickEnv > 0.005f && boostKickShakerScale > 0.005f && hScale > 0.001f)
            {
                float turboAmp = turboKickEnv * cfg.TurboKickGain * boostKickShakerScale * hScale;
                if (isSingleUnderSeat)
                    monoTransSqSum += turboAmp * turboAmp;
                else
                    AddWeighted(turboAmp, frontWeight: 0.45f, rearWeight: 1.00f, ref suspFL, ref suspFR, ref suspRL, ref suspRR);
                activeEffects |= ActiveOutputEffects.ButtKickerBoostShaker;
            }

            // 5e. Gear-Shift Thump (Damped impulse, 32 Hz band, crisp 55 ms decay, 280 ms cooldown;
            //     wired to "Gear Shift / ABS Pulse" slider (WeaponShakerIntensity) so 0.00x is 100% silent & lights IsBkGunLive!)
            if (tuning.EnableSuspensionHaptics && tuning.EnableBoostGearKick && shiftEnv > 0.005f && weaponShakerScale > 0.005f && hScale > 0.001f)
            {
                float shiftAmp = shiftEnv * cfg.GearShiftGain * weaponShakerScale * hScale;
                if (isSingleUnderSeat)
                    monoTransSqSum += shiftAmp * shiftAmp;
                else
                    AddWeighted(shiftAmp, frontWeight: 0.35f, rearWeight: 1.00f, ref suspFL, ref suspFR, ref suspRL, ref suspRR);
                activeEffects |= ActiveOutputEffects.ButtKickerGunShaker;
            }
        }
        else
        {
            // 5f. Flight/Space Primary Weapon / Cannon Recoil (Damped impulse, 38 Hz band, 150 ms cooldown — ZERO raw ABS clack!)
            if (raw.WeaponsFiring && weaponShakerScale > 0.005f && hScale > 0.001f &&
                (tuning.EnableSuspensionHaptics || tuning.EnableWeaponAbsHaptics))
            {
                activeEffects |= ActiveOutputEffects.ButtKickerGunShaker;
            }
            if (gunEnv > 0.005f && weaponShakerScale > 0.005f && hScale > 0.001f)
            {
                if (tuning.EnableSuspensionHaptics)
                {
                    float gunAmp = gunEnv * cfg.PrimaryGunGain * weaponShakerScale * hScale;
                    if (isSingleUnderSeat)
                    {
                        monoTransSqSum += gunAmp * gunAmp;
                    }
                    else
                    {
                        float leftW = _gunSideToggle ? 1.00f : 0.55f;
                        float rightW = _gunSideToggle ? 0.55f : 1.00f;
                        suspFL += gunAmp * leftW;
                        suspFR += gunAmp * rightW;
                        suspRL += gunAmp * leftW * 0.90f;
                        suspRR += gunAmp * rightW * 0.90f;
                    }
                    activeEffects |= ActiveOutputEffects.ButtKickerGunShaker;
                }
                else if (!cfg.DisableBinaryAbsClackWhenSuspensionActive && tuning.EnableWeaponAbsHaptics && weaponShakerScale >= 0.25f && hScale >= 0.15f)
                {
                    absPulse = true;
                }
            }

            // 5g. Missile Launch Heavy Thump + Smooth Exponential Tail (Damped impulse, 31 Hz band, 750 ms cooldown — ZERO square step or ABS clack!)
            if (missileEnv > 0.005f && missileShakerScale > 0.001f && hScale > 0.001f)
            {
                if (!cfg.DisableBinaryAbsClackWhenSuspensionActive && !tuning.EnableSuspensionHaptics &&
                    tuning.EnableWeaponAbsHaptics && missileShakerScale >= 0.25f && hScale >= 0.15f)
                {
                    absPulse = true;
                }

                if (tuning.EnableSuspensionHaptics)
                {
                    float missileAmp = missileEnv * cfg.MissileLaunchGain * missileShakerScale * hScale;
                    if (isSingleUnderSeat)
                        monoTransSqSum += missileAmp * missileAmp;
                    else
                        AddWeighted(missileAmp, frontWeight: 1.00f, rearWeight: 0.88f, ref suspFL, ref suspFR, ref suspRL, ref suspRR);
                }
                if (tuning.EnableSuspensionHaptics || tuning.EnableWeaponAbsHaptics)
                    activeEffects |= ActiveOutputEffects.ButtKickerMissileShaker;
            }

            // 5h. Flight Afterburner Kick (34 Hz damped impulse) + Afterburner Sustain (52 Hz smooth wave) + Drift / High-G Buffet (48 Hz smooth wave)
            if (tuning.EnableSuspensionHaptics && hScale > 0.001f)
            {
                float kickAmp = turboKickEnv * cfg.TurboKickGain * boostKickShakerScale * hScale;

                // Crossfade Sustain smoothly out of the ignition Kick so Phase 1 and Phase 2 never double-stack!
                float kickHandoffAtten = 1.0f - 0.75f * turboKickEnv;
                float abWave = 0.55f + 0.45f * MathF.Sin(_afterburnerPhase);
                float abSustainAmp = input.BoostSustainSmooth > 0.02f && boostSustainShakerScale > 0.005f
                    ? input.BoostSustainSmooth * kickHandoffAtten * cfg.AfterburnerSustainGain * abWave * boostSustainShakerScale * hScale
                    : 0f;

                float driftWave = 0.50f + 0.50f * MathF.Sin(_driftPhase);
                float driftAmp = _driftSmooth * cfg.DriftBuffetGain * driftWave * driftBuffetScale * hScale;
                float buffetAmp = _jetBuffetSmooth * cfg.DriftBuffetGain * driftWave * driftBuffetScale * hScale;

                if (kickAmp > 0.005f)
                    activeEffects |= ActiveOutputEffects.ButtKickerBoostShaker;
                if (abSustainAmp > 0.005f)
                    activeEffects |= ActiveOutputEffects.ButtKickerBoostSustain;
                if ((_driftSmooth > 0.01f || _jetBuffetSmooth > 0.01f) && driftBuffetScale > 0.005f)
                    activeEffects |= ActiveOutputEffects.ButtKickerDriftSkid;

                if (isSingleUnderSeat)
                {
                    monoTransSqSum += kickAmp * kickAmp;
                    monoBgSqSum += abSustainAmp * abSustainAmp;
                    monoSurfaceSqSum += driftAmp * driftAmp;
                    monoSurfaceSqSum += buffetAmp * buffetAmp;
                }
                else
                {
                    float abDucked = abSustainAmp * bgDuckFactor;
                    float totalRear = kickAmp + abDucked + driftAmp + buffetAmp;
                    suspFL += buffetAmp * 0.50f + abDucked * 0.45f;
                    suspFR += buffetAmp * 0.50f + abDucked * 0.45f;
                    suspRL += totalRear;
                    suspRR += totalRear;
                }
            }
        }

        // ── 6. Hybrid Incoming Hit Impact (Damped impulse, 29 Hz band, 500 ms cooldown — ZERO square plateau or ABS clack!) ──
        if (hitEnv > 0.005f && hitBkStr > 0.01f && hScale > 0.001f)
        {
            if (tuning.EnableSuspensionHaptics)
            {
                float hitAmp = hitEnv * cfg.HitImpactGain * hitBkStr * hScale;
                if (isSingleUnderSeat)
                {
                    monoTransSqSum += hitAmp * hitAmp;
                }
                else
                {
                    float leftBias = System.Math.Clamp(1.0f + input.CombinedHitDirX * 0.45f, 0.55f, 1.45f);
                    float rightBias = System.Math.Clamp(1.0f - input.CombinedHitDirX * 0.45f, 0.55f, 1.45f);
                    suspFL += hitAmp * leftBias;
                    suspRL += hitAmp * leftBias;
                    suspFR += hitAmp * rightBias;
                    suspRR += hitAmp * rightBias;
                }
            }
            if (tuning.EnableSuspensionHaptics || tuning.EnableWeaponAbsHaptics)
                activeEffects |= ActiveOutputEffects.ButtKickerHitImpact;
        }

        // ── 7. Continuous Engine RPM Vibration (36–46 Hz band, strictly monotonic 0% -> 100%, 100% linear) ──
        bool bkEngineEnabled = tuning.EnableEngineRpmVibration && rpmScale > 0.005f && hScale > 0.005f;
        float simHubRpmOut = 0f;

        if (bkEngineEnabled && tuning.EnableSuspensionHaptics && (raw.EngineRpm > 50f || input.DisplayRpm > 50f) && input.BaseEngineLevel > 0.01f && input.EngineRumbleSmooth > 0.01f)
        {
            float engineWave = 0.50f + 0.50f * MathF.Sin(_enginePhase);
            float baseGain = isRacing
                ? ClampFinite(cfg.EngineRpmGainRacing, 0f, 1.5f, 0.42f)
                : ClampFinite(cfg.EngineRpmGainFlight, 0f, 1.5f, 0.36f);
            float bkEngineAmp = input.EngineRpmScale * input.EngineRumbleSmooth * rpmScale * baseGain * hScale * engineWave;
            if (isSingleUnderSeat)
                monoBgSqSum += bkEngineAmp * bkEngineAmp;
            else
                AddWeighted(bkEngineAmp * bgDuckFactor, frontWeight: 0.55f, rearWeight: 1.00f, ref suspFL, ref suspFR, ref suspRL, ref suspRR);
            activeEffects |= ActiveOutputEffects.ButtKickerEngineRpm;

            if (isRacing && input.DisplayRpm > 50f)
                simHubRpmOut = System.Math.Clamp(input.DisplayRpm, 0f, input.DisplayRpmMax * 0.88f);
        }
        else if (bkEngineEnabled && !tuning.EnableSuspensionHaptics && input.DisplayRpm > 50f)
        {
            simHubRpmOut = System.Math.Clamp(input.DisplayRpm, 0f, input.DisplayRpmMax * 0.78f);
            activeEffects |= ActiveOutputEffects.ButtKickerEngineRpm;
        }
        else if (bkEngineEnabled && isRacing && input.DisplayRpm > 50f)
        {
            // LOW-NEW-3 fix: if raw.EngineRpm drops to 0 one tick before pause flips, preserve smooth displayRpm decay
            simHubRpmOut = System.Math.Clamp(input.DisplayRpm, 0f, input.DisplayRpmMax * 0.88f);
            activeEffects |= ActiveOutputEffects.ButtKickerEngineRpm;
        }

        if (isSingleUnderSeat)
        {
            float duckedBgSq = monoBgSqSum * bgDuckFactor * bgDuckFactor;
            float monoCombined = MathF.Sqrt(duckedBgSq + monoSurfaceSqSum) + MathF.Sqrt(monoTransSqSum);
            suspFL = monoCombined;
            suspFR = monoCombined;
            suspRL = monoCombined;
            suspRR = monoCombined;
        }

        // ── 8. Master Soft Limiter (Normalized [0.0, 1.0], configurable ceiling default 0.85) ──
        float ceiling = ClampFinite(cfg.MasterOutputCeiling, 0.25f, 1.0f, 0.85f);
        float knee = ClampFinite(cfg.SoftLimiterKnee, 0.15f, ceiling - 0.05f, 0.65f);
        suspFL = ApplyMasterSoftLimiter(float.IsFinite(suspFL) ? suspFL : 0f, knee, ceiling, out bool limFL);
        suspFR = ApplyMasterSoftLimiter(float.IsFinite(suspFR) ? suspFR : 0f, knee, ceiling, out bool limFR);
        suspRL = ApplyMasterSoftLimiter(float.IsFinite(suspRL) ? suspRL : 0f, knee, ceiling, out bool limRL);
        suspRR = ApplyMasterSoftLimiter(float.IsFinite(suspRR) ? suspRR : 0f, knee, ceiling, out bool limRR);

        _outFL = suspFL;
        _outFR = suspFR;
        _outRL = suspRL;
        _outRR = suspRR;
        _outSimHubRpm = float.IsFinite(simHubRpmOut) ? simHubRpmOut : 0f;

        return new ButtKickerSynthesizerOutput(
            SuspVelFL: suspFL,
            SuspVelFR: suspFR,
            SuspVelRL: suspRL,
            SuspVelRR: suspRR,
            AbsPulse: absPulse,
            SimHubEngineRpm: _outSimHubRpm,
            ActiveEffects: activeEffects,
            WasSoftLimited: limFL || limFR || limRL || limRR,
            IsDecayingToSilent: false);
    }

    private static float ClampFinite(float value, float min, float max, float fallback)
        => float.IsFinite(value) ? System.Math.Clamp(value, min, max) : fallback;

    private static void AddWeighted(
        float amp,
        float frontWeight,
        float rearWeight,
        ref float fl,
        ref float fr,
        ref float rl,
        ref float rr)
    {
        fl += amp * frontWeight;
        fr += amp * frontWeight;
        rl += amp * rearWeight;
        rr += amp * rearWeight;
    }

    private static float StepSmoothEnvelope(float current, float target, float attackSec, float releaseSec, float dt)
    {
        float tau = target > current ? attackSec : releaseSec;
        float alpha = 1f - MathF.Exp(-dt / System.Math.Max(0.005f, tau));
        float next = current + (target - current) * alpha;
        if (target <= 0f && next < 0.001f)
            return 0f;
        return System.Math.Clamp(next, 0f, 1f);
    }

    private static float MapPhysicalToEnvelopeHz(float physHz, float envMinHz, float envMaxHz, float physMinHz, float physMaxHz)
    {
        float u = System.Math.Clamp((physHz - physMinHz) / System.Math.Max(1f, physMaxHz - physMinHz), 0f, 1f);
        return envMinHz + u * (envMaxHz - envMinHz);
    }

    /// <summary>
    /// Smooth C1 damped transient impulse generator:
    ///   - Raised-cosine attack (15–20 ms, guaranteed >= 1.6*dt so even 60 Hz never steps 0 -> 1 in 1 frame)
    ///   - Smooth exponential decay (45–350 ms: crisp 55 ms gear-shift detents, 115–240 ms impacts)
    ///   - Enforced minimum re-trigger cooldown (prevents rapid-fire transducer rattle)
    /// </summary>
    internal sealed class DampedImpulseChannel
    {
        private bool _active;
        private float _elapsed;
        private float _attackSec = 0.016f;
        private float _decaySec = 0.160f;
        private float _magnitude;
        private float _cooldownRemaining;

        public bool CanTrigger => _cooldownRemaining <= 0f;

        public void Reset()
        {
            _active = false;
            _elapsed = 0f;
            _magnitude = 0f;
            _cooldownRemaining = 0f;
        }

        public bool Trigger(float magnitude, float attackMs, float decayMs, float cooldownMs)
        {
            if (_cooldownRemaining > 0f)
                return false;

            _active = true;
            _elapsed = 0f;
            _magnitude = System.Math.Clamp(float.IsFinite(magnitude) ? magnitude : 0f, 0f, 1f);
            _attackSec = System.Math.Clamp(float.IsFinite(attackMs) ? attackMs : 16f, 15f, 35f) * 0.001f;
            _decaySec = System.Math.Clamp(float.IsFinite(decayMs) ? decayMs : 160f, 45f, 350f) * 0.001f;
            _cooldownRemaining = System.Math.Clamp(float.IsFinite(cooldownMs) ? cooldownMs : 180f, 100f, 1500f) * 0.001f;
            return true;
        }

        /// <summary>
        /// Allows a pre-shaped upstream trigger (such as HybridImpactDetector's attack ramp or OutRun ShiftKick)
        /// to raise the impulse's peak magnitude smoothly during its attack phase without double-attenuating it.
        /// </summary>
        public void BoostMagnitudeDuringAttack(float candidateMagnitude)
        {
            if (!_active || _elapsed > _attackSec * 2.0f || !float.IsFinite(candidateMagnitude))
                return;

            float clamped = System.Math.Clamp(candidateMagnitude, 0f, 1f);
            if (clamped > _magnitude)
                _magnitude = clamped;
        }

        public float Step(float dt)
        {
            if (_cooldownRemaining > 0f)
                _cooldownRemaining = System.Math.Max(0f, _cooldownRemaining - dt);

            if (!_active)
                return 0f;

            _elapsed += dt;
            // Ensure attack spans >1 frame even at 60 Hz so output never jumps 0 -> 1 in a single sample
            float effectiveAttack = System.Math.Max(_attackSec, dt * 1.6f);

            if (_elapsed < effectiveAttack)
            {
                float u = _elapsed / effectiveAttack;
                float env = 0.5f * (1f - MathF.Cos(MathF.PI * u));
                return _magnitude * env;
            }

            float decayNorm = (_elapsed - effectiveAttack) / _decaySec;
            if (decayNorm >= 1.35f)
            {
                _active = false;
                return 0f;
            }

            float expEnv = MathF.Exp(-3.0f * decayNorm);
            if (expEnv < 0.005f)
            {
                _active = false;
                return 0f;
            }

            return _magnitude * expEnv;
        }
    }
}
