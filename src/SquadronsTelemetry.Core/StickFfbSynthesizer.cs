using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core;

/// <summary>
/// Pure-math, 100 Hz Force Feedback synthesizer for dual-servo flight sticks such as the MOZA AB9 (12 Nm).
/// Synthesizes tactile machine-gun/cannon recoil, 2-phase missile ejection + rocket whoosh, afterburner roar,
/// smart focus-gated ambient engine hum, high-G/drift/skid buffet, and optional dynamic G-load stick weight.
/// Strictly safety-bounded (75% hardware ceiling + soft ramp + instant kill on E-Stop).
/// </summary>
public sealed class StickFfbSynthesizer
{
    public const float HardSafetyCeiling = 0.70f; // Per-channel wrist protection ceiling on 12 Nm bases (<= 8.4 Nm single slot)
    public const float CompositeTorqueCeiling = 0.75f; // Universal 3-slot additive ceiling: <= 9.0 Nm continuous rating (reserves >=25% headroom for MOZA Cockpit spring)
    public const float MinSafePeriodicFreqHz = 18.0f; // Above ~14 Hz desk/chair structural resonance
    public const float MaxSafePeriodicFreqHz = 60.0f;
    private const float PauseReleaseDecayRate = 12.0f; // ~240 ms smooth exponential release on pause/focus-loss (eliminates harsh 30ms HID steps)
    private const float ReleaseZeroThreshold = 0.014f; // Matches DirectInput ActiveThreshold (1.4%)
    private const float MissileDurationSec = 0.45f;
    private const float MissileCooldownSec = 0.75f;

    private float _clock;
    private float _softEnableFade;
    private float _gunPulseTimer;
    private int _gunSide = 1;
    private float _missileTimer;
    private float _missileCooldown;
    private int _missileWingSide = 1;
    private bool _isTestMissileActive;
    private bool _prevBoost;
    private float _boostKickTimer;
    private float _boostElapsedSec;
    private float _boostSustainFade;
    private float _smoothLoadX;
    private float _smoothLoadY;

    // Track last active output so Pause / Focus-Loss / Stop smoothly fades out in hand (~240 ms)
    // instead of snapping from high load to 0 in a single frame. E-Stop remains instant zero.
    private float _lastOutCfX;
    private float _lastOutCfY;
    private float _lastOutWVib;
    private float _lastOutEVib;
    private float _lastOutWFreq = MinSafePeriodicFreqHz;
    private float _lastOutEFreq = MinSafePeriodicFreqHz;
    private float _lastOutWDirX;
    private float _lastOutWDirY = -1f;

    // One-shot UI test triggers (safe short bursts so user can test their MOZA AB9 right from the app)
    private volatile float _testGunRemaining;
    private volatile bool _testMissileRequested;

    public void TriggerTestGunBurst() => _testGunRemaining = 0.55f;
    public void TriggerTestMissileLaunch() => _testMissileRequested = true;
    public void ResetSoftEnableFade() => _softEnableFade = 0f;

    public void Reset()
    {
        _softEnableFade = 0f;
        _gunPulseTimer = 0f;
        _missileTimer = 0f;
        _missileCooldown = 0f;
        _isTestMissileActive = false;
        _prevBoost = false;
        _boostKickTimer = 0f;
        _boostElapsedSec = 0f;
        _boostSustainFade = 0f;
        _smoothLoadX = 0f;
        _smoothLoadY = 0f;
        _testGunRemaining = 0f;
        _testMissileRequested = false;
        ClearLastOutput();
    }

    private void ClearLastOutput()
    {
        _lastOutCfX = 0f;
        _lastOutCfY = 0f;
        _lastOutWVib = 0f;
        _lastOutEVib = 0f;
        _lastOutWFreq = MinSafePeriodicFreqHz;
        _lastOutEFreq = MinSafePeriodicFreqHz;
        _lastOutWDirX = 0f;
        _lastOutWDirY = -1f;
    }

    private static float SanitizeFinite(float value, float fallback = 0f)
        => float.IsFinite(value) ? value : fallback;

    /// <summary>
    /// Always-active hardware boundary sanitizer and composite torque limiter.
    /// Ensures NaN/Infinity never reaches DirectInput, 2D ConstantForce stays &lt;= HardSafetyCeiling (0.70),
    /// periodic frequencies stay inside [18, 60] Hz, and the sum of all 3 additive DirectInput slots
    /// (|ConstantForce| + WeaponVib + EngineVib) strictly never exceeds CompositeTorqueCeiling (0.75 = 9.0 Nm on AB9).
    /// </summary>
    public static StickFfbCommand EnforceHardwareSafety(StickFfbCommand cmd)
    {
        float cfX = SanitizeFinite(cmd.ConstantForceX);
        float cfY = SanitizeFinite(cmd.ConstantForceY);
        float wVib = System.Math.Clamp(SanitizeFinite(cmd.WeaponVibMagnitude), 0f, HardSafetyCeiling);
        float eVib = System.Math.Clamp(SanitizeFinite(cmd.EngineVibMagnitude), 0f, HardSafetyCeiling);

        // Preserve exact 2D ConstantForce direction while bounding vector magnitude <= HardSafetyCeiling (0.70)
        float cfMag = MathF.Sqrt(cfX * cfX + cfY * cfY);
        if (cfMag > HardSafetyCeiling && cfMag > 1e-6f)
        {
            float cfScale = HardSafetyCeiling / cfMag;
            cfX *= cfScale;
            cfY *= cfScale;
            cfMag = HardSafetyCeiling;
        }

        // Enforce 3-slot additive composite torque ceiling (<= 75% = 9.0 Nm continuous rating on MOZA AB9)
        float composite = cfMag + wVib + eVib;
        if (composite > CompositeTorqueCeiling && composite > 1e-6f)
        {
            float scale = CompositeTorqueCeiling / composite;
            cfX *= scale;
            cfY *= scale;
            wVib *= scale;
            eVib *= scale;
        }

        float wFreq = System.Math.Clamp(SanitizeFinite(cmd.WeaponVibFreqHz, MinSafePeriodicFreqHz), MinSafePeriodicFreqHz, MaxSafePeriodicFreqHz);
        float eFreq = System.Math.Clamp(SanitizeFinite(cmd.EngineVibFreqHz, MinSafePeriodicFreqHz), MinSafePeriodicFreqHz, MaxSafePeriodicFreqHz);
        float wDirX = System.Math.Clamp(SanitizeFinite(cmd.WeaponVibDirX), -1f, 1f);
        float wDirY = System.Math.Clamp(SanitizeFinite(cmd.WeaponVibDirY, -1f), -1f, 1f);
        if (MathF.Abs(wDirX) + MathF.Abs(wDirY) < 0.01f)
            wDirY = -1f;

        return new StickFfbCommand
        {
            ConstantForceX = cfX,
            ConstantForceY = cfY,
            WeaponVibMagnitude = wVib,
            WeaponVibFreqHz = wFreq,
            WeaponVibDirX = wDirX,
            WeaponVibDirY = wDirY,
            EngineVibMagnitude = eVib,
            EngineVibFreqHz = eFreq,
            ActiveCueSummary = cmd.ActiveCueSummary,
            ActiveEffects = cmd.ActiveEffects
        };
    }

    public StickFfbCommand Synthesize(
        TelemetryFrame raw,
        TelemetryFrame processed,
        StickFfbSettings settings,
        bool isEmergencyParked,
        float dt,
        float hitImpactStrength = 1.0f,
        bool motionEnabled = true)
    {
        dt = System.Math.Clamp(SanitizeFinite(dt, 0.01f), 0.001f, 0.1f);
        _clock += dt;

        float safeMasterGain = System.Math.Clamp(SanitizeFinite(settings.MasterGain), 0f, 1.0f);
        if (!settings.Enabled || isEmergencyParked || safeMasterGain <= 0.005f)
        {
            _softEnableFade = 0f;
            _missileTimer = 0f;
            _isTestMissileActive = false;
            _boostKickTimer = 0f;
            _boostElapsedSec = 0f;
            _boostSustainFade = 0f;
            _smoothLoadX = 0f;
            _smoothLoadY = 0f;
            _testGunRemaining = 0f;
            _testMissileRequested = false;
            ClearLastOutput();
            return StickFfbCommand.Zero;
        }

        // Track explicit UI test bursts
        bool testGuns = false;
        if (_testGunRemaining > 0f)
        {
            _testGunRemaining = System.Math.Max(0f, _testGunRemaining - dt);
            testGuns = true;
        }

        bool testMissile = _testMissileRequested;
        if (testMissile)
            _testMissileRequested = false;

        // When Motion is NOT enabled (Standby / Stopping) OR Output Gate is paused (unfocused / game menu / idle standby),
        // stop generating ALL gameplay signals immediately (including in-flight gameplay missiles!) and smoothly fade
        // any active load to 0 over ~240 ms. Only explicit UI test clicks (Test Gun / Test Missile) play out while paused.
        bool effectiveMotionEnabled = motionEnabled && !processed.IsOutputGatedPaused;
        bool testMissilePlaying = testMissile || (_isTestMissileActive && _missileTimer > 0.001f);
        if (!effectiveMotionEnabled && !testGuns && !testMissilePlaying)
        {
            _softEnableFade = 0f;
            _gunPulseTimer = 0.105f;
            _missileTimer = 0f;
            _isTestMissileActive = false;
            _prevBoost = false;
            _boostKickTimer = 0f;
            _boostElapsedSec = 0f;
            _boostSustainFade = 0f;
            _smoothLoadX = 0f;
            _smoothLoadY = 0f;

            bool hadActiveForce =
                MathF.Abs(_lastOutCfX) > 0.001f ||
                MathF.Abs(_lastOutCfY) > 0.001f ||
                _lastOutWVib > 0.001f ||
                _lastOutEVib > 0.001f;

            if (!hadActiveForce)
            {
                ClearLastOutput();
                return StickFfbCommand.Zero;
            }

            float decay = MathF.Exp(-PauseReleaseDecayRate * dt);
            _lastOutCfX *= decay;
            _lastOutCfY *= decay;
            _lastOutWVib *= decay;
            _lastOutEVib *= decay;

            float remCfMag = MathF.Sqrt(_lastOutCfX * _lastOutCfX + _lastOutCfY * _lastOutCfY);
            if (remCfMag < ReleaseZeroThreshold && _lastOutWVib < ReleaseZeroThreshold && _lastOutEVib < ReleaseZeroThreshold)
            {
                ClearLastOutput();
                return StickFfbCommand.Zero;
            }

            return EnforceHardwareSafety(new StickFfbCommand
            {
                ConstantForceX = _lastOutCfX,
                ConstantForceY = _lastOutCfY,
                WeaponVibMagnitude = _lastOutWVib,
                WeaponVibFreqHz = _lastOutWFreq,
                WeaponVibDirX = _lastOutWDirX,
                WeaponVibDirY = _lastOutWDirY,
                EngineVibMagnitude = _lastOutEVib,
                EngineVibFreqHz = _lastOutEFreq,
                ActiveCueSummary = "RELEASING",
                ActiveEffects = ActiveStickFfbEffects.None
            });
        }

        // Smooth 0.35s fade-in when enabling or clearing E-Stop so the stick never snaps unexpectedly
        _softEnableFade = System.Math.Min(1f, _softEnableFade + dt / 0.35f);

        float master = safeMasterGain * HardSafetyCeiling * _softEnableFade;
        float pitchSign = settings.InvertPitchForce ? -1f : 1f;
        bool isRacing = raw.Genre.IsGroundVehicle();

        bool gunsActive = (effectiveMotionEnabled && !isRacing && raw.WeaponsFiring) || testGuns;
        bool missileTrigger = (effectiveMotionEnabled && !isRacing && raw.MissileFired) || testMissile;
        bool boostActive = effectiveMotionEnabled && raw.BoostActive;

        float cfX = 0f;
        float cfY = 0f;
        float wVibMag = 0f;
        float wVibFreq = MinSafePeriodicFreqHz;
        float wDirX = isRacing ? 1f : 0f;
        float wDirY = isRacing ? 0f : -1f;
        float eVibMag = 0f;
        float eVibFreq = MinSafePeriodicFreqHz;

        var cues = new List<string>(6);
        var activeEffects = ActiveStickFfbEffects.None;

        // 1) Primary Guns (Flight) / Gear Shift & ABS Pulse (Racing)
        float gunGain = System.Math.Clamp(SanitizeFinite(settings.GunRecoilGain), 0f, 2f);
        if (isRacing)
        {
            float shiftEnv = effectiveMotionEnabled ? System.Math.Clamp(SanitizeFinite(raw.ShiftKickImpulse), 0f, 1f) : 0f;
            if ((shiftEnv > 0.04f || testGuns) && gunGain > 0.01f)
            {
                float kick = testGuns ? 0.65f : shiftEnv;
                cfX += 0.24f * kick * gunGain;
                wVibMag = System.Math.Max(wVibMag, 0.52f * kick * gunGain);
                wVibFreq = 28.0f;
                wDirX = 1.0f;
                wDirY = 0f;
                cues.Add(testGuns ? "TEST SHIFT" : "SHIFT");
                activeEffects |= ActiveStickFfbEffects.GunRecoil;
            }
            _gunPulseTimer = 0.105f;
        }
        else if (gunsActive && gunGain > 0.01f)
        {
            _gunPulseTimer += dt;
            if (_gunPulseTimer >= 0.105f)
            {
                _gunPulseTimer = 0f;
                _gunSide = -_gunSide; // Alternate left/right wing-mounted cannon kick
            }

            bool kickWindow = _gunPulseTimer < 0.042f;
            // Crisp periodic cannon percussion (~18 Hz) + alternating wing lateral bite
            wVibMag = System.Math.Max(wVibMag, 0.56f * gunGain);
            wVibFreq = 18.0f;
            wDirX = _gunSide * 0.38f;
            wDirY = -1.0f * pitchSign;

            // Rhythmic backward recoil pulse on each shot
            if (kickWindow)
            {
                cfY += -0.34f * gunGain * pitchSign;
                cfX += _gunSide * 0.10f * gunGain;
            }
            else
            {
                cfY += -0.10f * gunGain * pitchSign;
            }

            cues.Add(testGuns ? "TEST GUNS" : "GUNS");
            activeEffects |= ActiveStickFfbEffects.GunRecoil;
        }
        else
        {
            _gunPulseTimer = 0.105f;
        }

        // 2) Fire 2 — Missile Launch (Flight) / Hard Brake & Curb Kick (Racing)
        if (_missileCooldown > 0f)
            _missileCooldown = System.Math.Max(0f, _missileCooldown - dt);
        if (_missileTimer > 0f)
        {
            _missileTimer = System.Math.Max(0f, _missileTimer - dt);
            if (_missileTimer <= 0.001f)
                _isTestMissileActive = false;
        }

        if (missileTrigger && (_missileCooldown <= 0f || testMissile))
        {
            _missileTimer = MissileDurationSec;
            _missileCooldown = MissileCooldownSec;
            _missileWingSide = -_missileWingSide;
            _isTestMissileActive = testMissile;
        }

        float missileGain = System.Math.Clamp(SanitizeFinite(settings.MissileKickGain), 0f, 2f);
        if (isRacing)
        {
            float rawBrake = effectiveMotionEnabled ? System.Math.Clamp(SanitizeFinite(raw.Brake), 0f, 1f) : 0f;
            float rawOffRoadCurb = effectiveMotionEnabled ? System.Math.Clamp(SanitizeFinite(raw.OffRoadIntensity), 0f, 1f) : 0f;
            float speedFactor = System.Math.Clamp(SanitizeFinite(raw.SpeedKmh) / 140f, 0f, 1f);
            float brakePulse = rawBrake > 0.35f && speedFactor > 0.12f ? (rawBrake - 0.35f) / 0.65f * speedFactor : 0f;
            float curbOrBrake = System.Math.Max(brakePulse * 0.65f, rawOffRoadCurb * 0.85f);
            if (testMissile || (_isTestMissileActive && _missileTimer > 0.001f))
                curbOrBrake = System.Math.Max(curbOrBrake, 0.72f);

            if (curbOrBrake > 0.06f && missileGain > 0.01f)
            {
                float vib = 0.56f * curbOrBrake * missileGain;
                if (vib >= wVibMag)
                {
                    wVibMag = vib;
                    wVibFreq = 24f + curbOrBrake * 14f;
                    wDirX = 1.0f;
                    wDirY = 0f;
                }
                cues.Add((_isTestMissileActive && _missileTimer > 0.001f) ? "TEST CURB/SKID" : (rawOffRoadCurb > brakePulse ? "CURB/GRAVEL" : "BRAKE ABS"));
                activeEffects |= ActiveStickFfbEffects.MissileKick;
            }
        }
        else if (_missileTimer > 0.001f && missileGain > 0.01f)
        {
            float elapsed = MissileDurationSec - _missileTimer;
            if (elapsed < 0.095f)
            {
                // Phase 1: Sharp tube-ejection jolt + asymmetric underwing pylon kick
                float env = 1f - (elapsed / 0.095f) * 0.30f;
                cfY += -0.82f * missileGain * env * pitchSign;
                cfX += _missileWingSide * 0.28f * missileGain * env;
                wVibMag = System.Math.Max(wVibMag, 0.78f * missileGain * env);
                wVibFreq = 28f;
                wDirX = _missileWingSide * 0.45f;
                wDirY = -1.0f * pitchSign;
            }
            else
            {
                // Phase 2: Rocket-motor ignition whoosh decaying smoothly from 42 Hz -> 30 Hz
                float tNorm = (elapsed - 0.095f) / (MissileDurationSec - 0.095f);
                float decay = MathF.Exp(-3.0f * tNorm);
                cfY += -0.22f * missileGain * decay * pitchSign;
                float whooshMag = 0.68f * missileGain * decay;
                if (whooshMag >= wVibMag)
                {
                    wVibMag = whooshMag;
                    wVibFreq = 42f - 12f * tNorm;
                    wDirX = _missileWingSide * 0.25f;
                    wDirY = -1.0f * pitchSign;
                }
            }
            cues.Add("MISSILE");
            activeEffects |= ActiveStickFfbEffects.MissileKick;
        }

        // 2b) Incoming Hit Impact (Flight) / Crash & Collision Impact (Racing)
        float rawCrashEnv = isRacing && effectiveMotionEnabled ? System.Math.Clamp(SanitizeFinite(raw.CrashImpact), 0f, 1f) : 0f;
        float hitEnv = effectiveMotionEnabled
            ? System.Math.Max(System.Math.Clamp(SanitizeFinite(processed.HitImpactIntensity), 0f, 1f), rawCrashEnv)
            : 0f;
        float hitGain = System.Math.Clamp(SanitizeFinite(hitImpactStrength, 1.0f), 0f, 2f);
        if (hitEnv > 0.02f && hitGain > 0.01f)
        {
            float hitDirX = System.Math.Clamp(SanitizeFinite(processed.HitDirectionX), -1f, 1f);
            if (isRacing)
            {
                // Racing steering wheel collision jolt strictly on X axis (oscillating kick safely capped by EnforceHardwareSafety)
                float wheelKickSign = MathF.Abs(hitDirX) > 0.1f
                    ? MathF.Sign(hitDirX)
                    : (MathF.Sin(_clock * 48f) >= 0f ? 1f : -1f);
                cfX += wheelKickSign * 0.62f * hitEnv * hitGain;
                float crashVib = 0.80f * hitEnv * hitGain;
                if (crashVib >= wVibMag)
                {
                    wVibMag = crashVib;
                    wVibFreq = 30f - (1f - hitEnv) * 8f;
                    wDirX = 1.0f;
                    wDirY = 0f;
                }
                cues.Add("CRASH IMPACT!");
            }
            else
            {
                cfX += hitDirX * 0.68f * hitEnv * hitGain;
                cfY += -0.58f * hitEnv * hitGain * pitchSign;
                float hitVib = 0.84f * hitEnv * hitGain;
                if (hitVib >= wVibMag)
                {
                    wVibMag = hitVib;
                    wVibFreq = 32f - (1f - hitEnv) * 10f; // Crisp 32 Hz shield crack decaying to 22 Hz hull ring
                    wDirX = MathF.Abs(hitDirX) > 0.1f ? hitDirX : 0.45f;
                    wDirY = -0.85f * pitchSign;
                }
                cues.Add("HIT IMPACT!");
            }
            activeEffects |= ActiveStickFfbEffects.HitImpact;
        }

        // 3) 2-Phase Deterministic Afterburner / Turbo:
        //    Phase 1 (0.00s..0.15s): Crisp Ignition Kick (BoostRumbleGain)
        //    Phase 2 (0.08s..0.18s handoff -> steady while held): Sustain Vibration (BoostSustainGain)
        const float boostKickDuration = 0.15f;
        if (boostActive && !_prevBoost)
        {
            _boostKickTimer = boostKickDuration;
            _boostElapsedSec = 0f;
        }
        _prevBoost = boostActive;

        if (_boostKickTimer > 0f)
            _boostKickTimer = System.Math.Max(0f, _boostKickTimer - dt);

        if (boostActive)
        {
            _boostElapsedSec += dt;
            float targetSustain = System.Math.Clamp((_boostElapsedSec - 0.08f) / 0.10f, 0f, 1f);
            _boostSustainFade += System.Math.Clamp(targetSustain - _boostSustainFade, -dt / 0.06f, dt / 0.06f);
        }
        else
        {
            _boostElapsedSec = 0f;
            _boostSustainFade = System.Math.Max(0f, _boostSustainFade - dt / 0.14f);
        }
        float boostSustainSmooth = _boostSustainFade * _boostSustainFade * (3f - 2f * _boostSustainFade);

        // Phase 1: Initial Boost / Turbo Ignition Kick
        float boostKickGain = System.Math.Clamp(SanitizeFinite(settings.BoostRumbleGain), 0f, 2f);
        if (_boostKickTimer > 0.001f && boostKickGain > 0.01f)
        {
            float kickEnv = _boostKickTimer / boostKickDuration;
            if (!isRacing)
                cfY += -(0.34f * kickEnv) * boostKickGain * pitchSign;
            float kickVib = 0.48f * kickEnv * boostKickGain;
            if (kickVib > eVibMag)
            {
                eVibMag = kickVib;
                eVibFreq = 22f;
            }
            cues.Add(isRacing ? "TURBO KICK" : "BOOST KICK");
            activeEffects |= ActiveStickFfbEffects.BoostRoar;
        }

        // Phase 2: Sustained Afterburner / Turbo Vibration (independent slider; 0.00x = OFF!)
        float boostSustainGain = System.Math.Clamp(SanitizeFinite(settings.BoostSustainGain), 0f, 2f);
        if (boostSustainSmooth > 0.02f && boostSustainGain > 0.01f)
        {
            if (!isRacing)
                cfY += -(0.10f * boostSustainSmooth) * boostSustainGain * pitchSign;
            float sustainVib = 0.42f * boostSustainSmooth * boostSustainGain;
            if (sustainVib > eVibMag)
            {
                eVibMag = sustainVib;
                eVibFreq = 26f;
            }
            cues.Add(isRacing ? "TURBO" : "AB SUSTAIN");
            activeEffects |= ActiveStickFfbEffects.BoostSustain;
        }

        // 4a) Engine RPM Vibration (works in both Flight & Racing; strictly monotonic 0..100% throttle/RPM; 0.00x = OFF)
        float engGain = System.Math.Clamp(SanitizeFinite(settings.EngineAndBuffetGain), 0f, 2f);
        if (effectiveMotionEnabled && engGain > 0.01f)
        {
            float rawRpm = SanitizeFinite(raw.EngineRpm);
            float rawMaxRpm = SanitizeFinite(raw.EngineMaxRpm);
            float rawThrottle = SanitizeFinite(raw.Throttle);

            float rpmNorm = rawMaxRpm > 0f && rawRpm > 50f
                ? System.Math.Clamp(rawRpm / rawMaxRpm, 0f, 1f)
                : 0f;
            float throttleNorm = rawThrottle <= 0.015f
                ? 0f
                : System.Math.Clamp((rawThrottle - 0.015f) / 0.985f, 0f, 1f);
            float engineLevel = isRacing
                ? rpmNorm
                : (rawRpm > 50f ? (throttleNorm > 0f ? throttleNorm : rpmNorm) : 0f);

            if (engineLevel > 0.01f)
            {
                float levelFactor = 0.18f + 0.82f * engineLevel;
                float hum = 0.18f * levelFactor * engGain;
                if (hum > eVibMag)
                {
                    eVibMag = hum;
                    eVibFreq = isRacing ? (18f + 14f * engineLevel) : (20f + 12f * engineLevel);
                }
                cues.Add("ENGINE RPM");
                activeEffects |= ActiveStickFfbEffects.EngineHum;
            }
        }

        // 4b) High-G / Drift / Skid Buffet (independently tunable via BuffetGain; 0 = OFF)
        // Frequency floor raised to >= 18 Hz (18-28 Hz flight / 18-30 Hz racing) to avoid ~14 Hz desk/chair resonance.
        float buffetGain = System.Math.Clamp(SanitizeFinite(settings.BuffetGain), 0f, 2f);
        if (effectiveMotionEnabled && buffetGain > 0.01f)
        {
            float rawSkid = System.Math.Clamp(SanitizeFinite(raw.SkidIntensity), 0f, 1f);
            float rawOffRoad = System.Math.Clamp(SanitizeFinite(raw.OffRoadIntensity), 0f, 1f);
            float turnRateSum = MathF.Abs(SanitizeFinite(processed.RollRateDegPerSec)) + MathF.Abs(SanitizeFinite(processed.PitchRateDegPerSec));
            float highGRateBuffet = turnRateSum > 140f
                ? System.Math.Clamp((turnRateSum - 140f) / 220f, 0f, 0.45f)
                : 0f;
            float buffetLevel = isRacing
                ? System.Math.Clamp(rawSkid * 0.75f + rawOffRoad * 0.65f, 0f, 1f)
                : System.Math.Clamp(
                    (raw.DriftActive ? 0.55f : 0f) +
                    rawOffRoad * 0.50f +
                    highGRateBuffet,
                    0f, 1f);

            if (buffetLevel > 0.12f && (processed.IsFlightRumbleActive || raw.DriftActive || rawSkid > 0.15f || (isRacing && rawOffRoad > 0.15f)))
            {
                float buffetMag = buffetLevel * 0.42f * buffetGain;
                if (buffetMag > eVibMag)
                {
                    eVibMag = buffetMag;
                    eVibFreq = isRacing ? 18f + buffetLevel * 12f : 18f + buffetLevel * 10f;
                }
                cues.Add(isRacing ? "SKID" : "BUFFET");
                activeEffects |= ActiveStickFfbEffects.DriftSkidBuffet;
            }
        }

        // 5) Optional Dynamic G-Load Stick Weight (Flight) / Self-Aligning Cornering Torque (Racing Wheel X-Axis)
        float gLoadGain = System.Math.Clamp(SanitizeFinite(settings.DynamicGLoadGain), 0f, 2f);
        float rawPitchDeg = SanitizeFinite(raw.PitchDegrees);
        float rawRollDeg = SanitizeFinite(raw.RollDegrees);
        if (effectiveMotionEnabled && isRacing && gLoadGain > 0.01f && processed.IsSessionRunning && SanitizeFinite(raw.SpeedKmh) > 5f)
        {
            // Self-aligning cornering resistance on the steering wheel (lightens smoothly when tires lose grip in a skid!)
            float gripFactor = 1f - 0.55f * System.Math.Clamp(SanitizeFinite(raw.SkidIntensity), 0f, 1f);
            float steerAlignSign = settings.InvertPitchForce ? 1f : -1f;
            float targetWheelX = System.Math.Clamp(steerAlignSign * SanitizeFinite(processed.SwayG) * 0.34f * gripFactor, -0.45f, 0.45f) * gLoadGain;
            float alpha = 1f - MathF.Exp(-10f * dt);
            _smoothLoadX = SanitizeFinite(_smoothLoadX) + (targetWheelX - SanitizeFinite(_smoothLoadX)) * alpha;
            _smoothLoadY = 0f;
            cfX += _smoothLoadX;
            if (MathF.Abs(_smoothLoadX) > 0.015f)
            {
                cues.Add("CORNER LOAD");
                activeEffects |= ActiveStickFfbEffects.DynamicGLoad;
            }
        }
        else if (effectiveMotionEnabled && !isRacing && gLoadGain > 0.01f && processed.IsSessionRunning && (processed.IsFlightRumbleActive || boostActive || MathF.Abs(rawPitchDeg) > 3f || MathF.Abs(rawRollDeg) > 3f))
        {
            float targetLoadX = System.Math.Clamp(SanitizeFinite(processed.SwayG) * 0.14f, -0.30f, 0.30f) * gLoadGain;
            float targetLoadY = System.Math.Clamp(-SanitizeFinite(processed.HeaveG) * 0.12f - SanitizeFinite(processed.SurgeG) * 0.08f, -0.32f, 0.32f) * gLoadGain * pitchSign;
            float alpha = 1f - MathF.Exp(-8f * dt);
            _smoothLoadX = SanitizeFinite(_smoothLoadX) + (targetLoadX - SanitizeFinite(_smoothLoadX)) * alpha;
            _smoothLoadY = SanitizeFinite(_smoothLoadY) + (targetLoadY - SanitizeFinite(_smoothLoadY)) * alpha;
            cfX += _smoothLoadX;
            cfY += _smoothLoadY;
            if (MathF.Abs(_smoothLoadX) + MathF.Abs(_smoothLoadY) > 0.015f)
                activeEffects |= ActiveStickFfbEffects.DynamicGLoad;
        }
        else
        {
            float alpha = 1f - MathF.Exp(-10f * dt);
            _smoothLoadX = SanitizeFinite(_smoothLoadX) * (1f - alpha);
            _smoothLoadY = SanitizeFinite(_smoothLoadY) * (1f - alpha);
        }

        // Apply master gain & strict always-active composite hardware torque ceiling (<= 0.75 / 9.0 Nm across all 3 slots)
        var rawCmd = new StickFfbCommand
        {
            ConstantForceX = SanitizeFinite(cfX) * master,
            ConstantForceY = SanitizeFinite(cfY) * master,
            WeaponVibMagnitude = System.Math.Max(0f, SanitizeFinite(wVibMag) * master),
            WeaponVibFreqHz = wVibFreq,
            WeaponVibDirX = wDirX,
            WeaponVibDirY = wDirY,
            EngineVibMagnitude = System.Math.Max(0f, SanitizeFinite(eVibMag) * master),
            EngineVibFreqHz = eVibFreq,
            ActiveCueSummary = cues.Count > 0 ? string.Join(" + ", cues) : "IDLE",
            ActiveEffects = activeEffects
        };

        var safeCmd = EnforceHardwareSafety(rawCmd);

        _lastOutCfX = safeCmd.ConstantForceX;
        _lastOutCfY = safeCmd.ConstantForceY;
        _lastOutWVib = safeCmd.WeaponVibMagnitude;
        _lastOutEVib = safeCmd.EngineVibMagnitude;
        _lastOutWFreq = safeCmd.WeaponVibFreqHz;
        _lastOutEFreq = safeCmd.EngineVibFreqHz;
        _lastOutWDirX = safeCmd.WeaponVibDirX;
        _lastOutWDirY = safeCmd.WeaponVibDirY;

        return safeCmd;
    }
}
