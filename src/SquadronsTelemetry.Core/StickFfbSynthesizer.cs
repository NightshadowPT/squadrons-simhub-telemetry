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
    private const float HardSafetyCeiling = 0.75f; // Protects wrists on 12 Nm bases like MOZA AB9
    private const float MissileDurationSec = 0.45f;
    private const float MissileCooldownSec = 0.75f;

    private float _clock;
    private float _softEnableFade;
    private float _gunPulseTimer;
    private int _gunSide = 1;
    private float _missileTimer;
    private float _missileCooldown;
    private int _missileWingSide = 1;
    private bool _prevBoost;
    private float _boostKickTimer;
    private float _boostElapsedSec;
    private float _boostSustainFade;
    private float _smoothLoadX;
    private float _smoothLoadY;

    // One-shot UI test triggers (safe short bursts so user can test their MOZA AB9 right from the app)
    private volatile float _testGunRemaining;
    private volatile bool _testMissileRequested;

    public void TriggerTestGunBurst() => _testGunRemaining = 0.55f;
    public void TriggerTestMissileLaunch() => _testMissileRequested = true;

    public void Reset()
    {
        _softEnableFade = 0f;
        _gunPulseTimer = 0f;
        _missileTimer = 0f;
        _missileCooldown = 0f;
        _prevBoost = false;
        _boostKickTimer = 0f;
        _boostElapsedSec = 0f;
        _boostSustainFade = 0f;
        _smoothLoadX = 0f;
        _smoothLoadY = 0f;
        _testGunRemaining = 0f;
        _testMissileRequested = false;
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
        dt = System.Math.Clamp(dt, 0.001f, 0.1f);
        _clock += dt;

        if (!settings.Enabled || isEmergencyParked || settings.MasterGain <= 0.005f)
        {
            _softEnableFade = 0f;
            _missileTimer = 0f;
            _boostKickTimer = 0f;
            _boostElapsedSec = 0f;
            _boostSustainFade = 0f;
            _testGunRemaining = 0f;
            _testMissileRequested = false;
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
        // send ZERO gameplay/joystick/impact signals to the AB9!
        // Only allow explicit short UI test clicks (Test Gun Burst / Test Missile Kick) to play out and immediately stop.
        bool effectiveMotionEnabled = motionEnabled && !processed.IsOutputGatedPaused;
        if (!effectiveMotionEnabled && !testGuns && !testMissile && _missileTimer <= 0.001f)
        {
            _softEnableFade = 0f;
            _gunPulseTimer = 0.105f;
            _prevBoost = false;
            _boostKickTimer = 0f;
            _boostElapsedSec = 0f;
            _boostSustainFade = 0f;
            _smoothLoadX = 0f;
            _smoothLoadY = 0f;
            return StickFfbCommand.Zero;
        }

        // Smooth 0.35s fade-in when enabling or clearing E-Stop so the stick never snaps unexpectedly
        _softEnableFade = System.Math.Min(1f, _softEnableFade + dt / 0.35f);

        float master = System.Math.Clamp(settings.MasterGain, 0f, 1.0f) * HardSafetyCeiling * _softEnableFade;
        float pitchSign = settings.InvertPitchForce ? -1f : 1f;
        bool isRacing = raw.Genre.IsGroundVehicle();

        bool gunsActive = (effectiveMotionEnabled && !isRacing && raw.WeaponsFiring) || testGuns;
        bool missileTrigger = (effectiveMotionEnabled && !isRacing && raw.MissileFired) || testMissile;
        bool boostActive = effectiveMotionEnabled && !isRacing && raw.BoostActive;

        float cfX = 0f;
        float cfY = 0f;
        float wVibMag = 0f;
        float wVibFreq = 16f;
        float wDirX = 0f;
        float wDirY = -1f;
        float eVibMag = 0f;
        float eVibFreq = 18f;

        var cues = new List<string>(6);
        var activeEffects = ActiveStickFfbEffects.None;

        // 1) Primary Guns (Fire 1 — Machine Gun / Autocannon / Laser Recoil)
        float gunGain = System.Math.Clamp(settings.GunRecoilGain, 0f, 2f);
        if (gunsActive && gunGain > 0.01f)
        {
            _gunPulseTimer += dt;
            if (_gunPulseTimer >= 0.105f)
            {
                _gunPulseTimer = 0f;
                _gunSide = -_gunSide; // Alternate left/right wing-mounted cannon kick
            }

            bool kickWindow = _gunPulseTimer < 0.042f;
            // Crisp periodic cannon percussion (~17 Hz) + alternating wing lateral bite
            wVibMag = System.Math.Max(wVibMag, 0.56f * gunGain);
            wVibFreq = 17.5f;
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

        // 2) Fire 2 — Missile Launch (Heavy Tube-Ejection Clunk + Rocket-Motor Ignition Whoosh)
        if (_missileCooldown > 0f)
            _missileCooldown = System.Math.Max(0f, _missileCooldown - dt);
        if (_missileTimer > 0f)
            _missileTimer = System.Math.Max(0f, _missileTimer - dt);

        if (missileTrigger && (_missileCooldown <= 0f || testMissile))
        {
            _missileTimer = MissileDurationSec;
            _missileCooldown = MissileCooldownSec;
            _missileWingSide = -_missileWingSide;
        }

        float missileGain = System.Math.Clamp(settings.MissileKickGain, 0f, 2f);
        if (_missileTimer > 0.001f && missileGain > 0.01f)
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

        // 2b) Incoming Hit Impact (Hybrid Audio + Screen Shield/Flash Detector)
        float hitEnv = effectiveMotionEnabled ? System.Math.Clamp(processed.HitImpactIntensity, 0f, 1f) : 0f;
        float hitGain = System.Math.Clamp(hitImpactStrength, 0f, 2f);
        if (hitEnv > 0.02f && hitGain > 0.01f)
        {
            float hitDirX = System.Math.Clamp(processed.HitDirectionX, -1f, 1f);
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
            activeEffects |= ActiveStickFfbEffects.HitImpact;
        }

        // 3) 2-Phase Deterministic Afterburner:
        //    Phase 1 (0.00s..0.15s): Crisp Ignition Kick (BoostRumbleGain)
        //    Phase 2 (0.08s..0.18s handoff -> steady while held): Afterburner Sustain Vibration (BoostSustainGain)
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

        // Phase 1: Initial Boost / Afterburner Ignition Kick
        float boostKickGain = System.Math.Clamp(settings.BoostRumbleGain, 0f, 2f);
        if (_boostKickTimer > 0.001f && boostKickGain > 0.01f)
        {
            float kickEnv = _boostKickTimer / boostKickDuration;
            cfY += -(0.34f * kickEnv) * boostKickGain * pitchSign;
            float kickVib = 0.48f * kickEnv * boostKickGain;
            if (kickVib > eVibMag)
            {
                eVibMag = kickVib;
                eVibFreq = 22f;
            }
            cues.Add("BOOST KICK");
            activeEffects |= ActiveStickFfbEffects.BoostRoar;
        }

        // Phase 2: Sustained Afterburner Vibration (independent slider; 0.00x = OFF!)
        float boostSustainGain = System.Math.Clamp(settings.BoostSustainGain, 0f, 2f);
        if (boostSustainSmooth > 0.02f && boostSustainGain > 0.01f)
        {
            cfY += -(0.10f * boostSustainSmooth) * boostSustainGain * pitchSign;
            float sustainVib = 0.42f * boostSustainSmooth * boostSustainGain;
            if (sustainVib > eVibMag)
            {
                eVibMag = sustainVib;
                eVibFreq = 26f;
            }
            cues.Add("AB SUSTAIN");
            activeEffects |= ActiveStickFfbEffects.BoostSustain;
        }

        // 4a) Engine RPM Vibration (works in both Flight & Racing; strictly monotonic 0..100% throttle/RPM; 0.00x = OFF)
        float engGain = System.Math.Clamp(settings.EngineAndBuffetGain, 0f, 2f);
        if (effectiveMotionEnabled && engGain > 0.01f)
        {
            float rpmNorm = raw.EngineMaxRpm > 0f && raw.EngineRpm > 50f
                ? System.Math.Clamp(raw.EngineRpm / raw.EngineMaxRpm, 0f, 1f)
                : 0f;
            float throttleNorm = raw.Throttle <= 0.015f
                ? 0f
                : System.Math.Clamp((raw.Throttle - 0.015f) / 0.985f, 0f, 1f);
            float engineLevel = isRacing
                ? rpmNorm
                : (raw.EngineRpm > 50f ? (throttleNorm > 0f ? throttleNorm : rpmNorm) : 0f);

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
        float buffetGain = System.Math.Clamp(settings.BuffetGain, 0f, 2f);
        if (effectiveMotionEnabled && buffetGain > 0.01f)
        {
            float turnRateSum = MathF.Abs(processed.RollRateDegPerSec) + MathF.Abs(processed.PitchRateDegPerSec);
            float highGRateBuffet = turnRateSum > 140f
                ? System.Math.Clamp((turnRateSum - 140f) / 220f, 0f, 0.45f)
                : 0f;
            float buffetLevel = isRacing
                ? System.Math.Clamp(raw.SkidIntensity * 0.75f + raw.OffRoadIntensity * 0.65f, 0f, 1f)
                : System.Math.Clamp(
                    (raw.DriftActive ? 0.55f : 0f) +
                    raw.OffRoadIntensity * 0.50f +
                    highGRateBuffet,
                    0f, 1f);

            if (buffetLevel > 0.12f && (processed.IsFlightRumbleActive || raw.DriftActive || raw.SkidIntensity > 0.15f || (isRacing && raw.OffRoadIntensity > 0.15f)))
            {
                float buffetMag = buffetLevel * 0.42f * buffetGain;
                if (buffetMag > eVibMag)
                {
                    eVibMag = buffetMag;
                    eVibFreq = isRacing ? 18f + buffetLevel * 12f : 14f + buffetLevel * 10f;
                }
                cues.Add(isRacing ? "SKID" : "BUFFET");
                activeEffects |= ActiveStickFfbEffects.DriftSkidBuffet;
            }
        }

        // 5) Optional Subtle Dynamic G-Load Stick Weight (light resistance proportional to turn/pitch Gs)
        float gLoadGain = System.Math.Clamp(settings.DynamicGLoadGain, 0f, 2f);
        if (effectiveMotionEnabled && !isRacing && gLoadGain > 0.01f && processed.IsSessionRunning && (processed.IsFlightRumbleActive || boostActive || MathF.Abs(raw.PitchDegrees) > 3f || MathF.Abs(raw.RollDegrees) > 3f))
        {
            float targetLoadX = System.Math.Clamp(processed.SwayG * 0.14f, -0.30f, 0.30f) * gLoadGain;
            float targetLoadY = System.Math.Clamp(-processed.HeaveG * 0.12f - processed.SurgeG * 0.08f, -0.32f, 0.32f) * gLoadGain * pitchSign;
            float alpha = 1f - MathF.Exp(-8f * dt);
            _smoothLoadX += (targetLoadX - _smoothLoadX) * alpha;
            _smoothLoadY += (targetLoadY - _smoothLoadY) * alpha;
            cfX += _smoothLoadX;
            cfY += _smoothLoadY;
            if (MathF.Abs(_smoothLoadX) + MathF.Abs(_smoothLoadY) > 0.015f)
                activeEffects |= ActiveStickFfbEffects.DynamicGLoad;
        }
        else
        {
            float alpha = 1f - MathF.Exp(-10f * dt);
            _smoothLoadX *= (1f - alpha);
            _smoothLoadY *= (1f - alpha);
        }

        // Apply master gain & strict final hardware safety clamp
        float finalCfX = System.Math.Clamp(cfX * master, -0.85f, 0.85f);
        float finalCfY = System.Math.Clamp(cfY * master, -0.85f, 0.85f);
        float finalWVib = System.Math.Clamp(wVibMag * master, 0f, 0.85f);
        float finalEVib = System.Math.Clamp(eVibMag * master, 0f, 0.85f);

        return new StickFfbCommand
        {
            ConstantForceX = finalCfX,
            ConstantForceY = finalCfY,
            WeaponVibMagnitude = finalWVib,
            WeaponVibFreqHz = System.Math.Clamp(wVibFreq, 8f, 60f),
            WeaponVibDirX = wDirX,
            WeaponVibDirY = MathF.Abs(wDirX) + MathF.Abs(wDirY) < 0.01f ? -1f : wDirY,
            EngineVibMagnitude = finalEVib,
            EngineVibFreqHz = System.Math.Clamp(eVibFreq, 8f, 60f),
            ActiveCueSummary = cues.Count > 0 ? string.Join(" + ", cues) : "IDLE",
            ActiveEffects = activeEffects
        };
    }
}
