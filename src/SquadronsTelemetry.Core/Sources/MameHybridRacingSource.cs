using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Lock-free snapshot of live MAME game telemetry consumed by <see cref="MameHybridRacingSource"/>.
/// </summary>
public readonly record struct MameHybridTelemetrySnapshot(
    bool IsConnected,
    bool InGame,
    bool Paused,
    double PacketAgeSeconds,
    string RomName,
    string RomFamily,
    string AdapterName,
    MameRomInfo RomInfo,
    float SpeedKmh,
    float SpeedNorm,
    float RpmNorm,
    string Gear,
    bool GearHigh,
    float SkidIntensity,
    float OffRoadIntensity,
    float CrashIntensity,
    bool CrashFlag,
    bool TurboBoost,
    float RoadCurve,
    float MotorX,
    float Steer = 0f,
    string GameName = "",
    string ParentRom = "");

/// <summary>
/// MAME Racing Hybrid Telemetry Source (Simagic Wheel &amp; Pedals + Live MAME Game Telemetry):
///   - Steering Wheel (direct 100 Hz Windows controller input + MAME :ADC.0 fusion) -> Left/Right movement (Roll + Sway + Yaw), scaled by real game speed
///   - Gas &amp; Brake Pedals (direct 100 Hz Windows controller input) -> Accelerate / Brake motion (Surge + Pitch squat/dive)
///   - Live MAME Game Telemetry (60 Hz verified Lua plugin) -> Real Speed, Engine RPM, Gear Shift Kick, Skidding, Off-Road &amp; Crash Impacts
/// Smoothly decays to flat whenever MAME is paused, in attract/title menus, disconnected, or stale.
/// </summary>
public sealed class MameHybridRacingSource : ITelemetrySource
{
    private readonly IFlightInputProvider _inputProvider;
    private readonly Func<HotasBindingSettings> _getBindings;
    private readonly MameTcpBridgeSource _mameSource;
    private readonly Func<HookSettings> _getHookSettings;

    // Smooth kinematic & transient state (Sample thread)
    private float _simTime;
    private float _headingDeg;
    private double _posN;
    private double _posE;

    private bool _hasPrevGameState;
    private float _filteredSpeedMps;
    private float _prevFilteredSpeedMps;
    private float _smoothAccelMs2;
    private bool _sawLiveMameSpeed;
    private float _fallbackSpeedNorm;
    private string _prevGear = "1";
    private int _prevShifterSlot;
    private float _shiftCooldownRemaining;
    private bool _prevCrashActive;

    private float _smoothRollDeg;
    private float _smoothPitchDeg;
    private float _smoothSurgeMs2;
    private float _smoothSwayMs2;
    private float _smoothHeaveMs2;
    private readonly RacingSteeringConditioner _steeringConditioner = new();

    // Damped impulse generators (shift kick + crash impact with cooldown)
    private float _shiftKickElapsed = -1f;
    private float _shiftKickDir = 1f;
    private float _crashPulseElapsed = -1f;
    private float _crashCooldownRemaining;
    private float _crashPeak;

    public MameHybridRacingSource(
        IFlightInputProvider inputProvider,
        Func<HotasBindingSettings> getBindings,
        MameTcpBridgeSource mameSource,
        Func<HookSettings> getHookSettings)
    {
        _inputProvider = inputProvider;
        _getBindings = getBindings;
        _mameSource = mameSource;
        _getHookSettings = getHookSettings;
    }

    public TelemetrySourceMode Mode => TelemetrySourceMode.MameHybridRacing;
    public string DisplayName => "MAME Hybrid Telemetry (Wheel/Pedals + Live Game Speed/Shift/Skid/Crash)";
    public FlightControlInput LastInput { get; private set; } = new();

    public void Start()
    {
        ResetState();
        _mameSource.Start();
    }

    public void Stop()
    {
        _mameSource.Stop();
        ResetState();
    }

    public void Dispose()
    {
        ResetState();
    }

    private void ResetState()
    {
        _hasPrevGameState = false;
        _filteredSpeedMps = 0f;
        _prevFilteredSpeedMps = 0f;
        _smoothAccelMs2 = 0f;
        _sawLiveMameSpeed = false;
        _fallbackSpeedNorm = 0f;
        _prevGear = "1";
        _prevShifterSlot = 0;
        _shiftCooldownRemaining = 0f;
        _prevCrashActive = false;
        _smoothRollDeg = 0f;
        _smoothPitchDeg = 0f;
        _smoothSurgeMs2 = 0f;
        _smoothSwayMs2 = 0f;
        _smoothHeaveMs2 = 0f;
        _steeringConditioner.Reset();
        _shiftKickElapsed = -1f;
        _shiftKickDir = 1f;
        _crashPulseElapsed = -1f;
        _crashCooldownRemaining = 0f;
        _crashPeak = 0f;
    }

    public TelemetryFrame Sample(float dt)
    {
        dt = System.Math.Clamp(float.IsFinite(dt) ? dt : 0.01f, 0.001f, 0.1f);
        _simTime += dt;

        if (_crashCooldownRemaining > 0f)
            _crashCooldownRemaining = System.Math.Max(0f, _crashCooldownRemaining - dt);
        if (_shiftCooldownRemaining > 0f)
            _shiftCooldownRemaining = System.Math.Max(0f, _shiftCooldownRemaining - dt);

        HotasBindingSettings bindings = _getBindings();
        FlightControlInput ctrl = _inputProvider.ReadInput(bindings);
        MameHybridTelemetrySnapshot snap = _mameSource.GetHybridSnapshot();

        // Direct 100 Hz Wheel & Pedals inputs (Simagic / DirectInput / WinMM / XInput)
        // fused with MAME's calibrated :ADC.0 steering lock via a smooth C∞ tanh lock curve
        // (zero infinite-slope snap through center, strong side-to-side tilt for 270° turns even on 540°–900° DD wheels).
        float directWheelRaw = System.Math.Clamp(SanitizeFinite(ctrl.Roll, 0f), -1f, 1f);
        float directWheelCurved = RacingSteeringConditioner.ApplySteeringCurve(directWheelRaw, bindings.WheelSteeringGain);
        float mameSteer = System.Math.Clamp(SanitizeFinite(snap.Steer, 0f), -1f, 1f) * (bindings.InvertRollAxis ? -1f : 1f);

        float wheelSteerTarget;
        if (MathF.Abs(directWheelCurved) >= 0.02f)
        {
            // Prefer instant 100 Hz direct wheel, and smoothly scale up when MAME's 270-deg arcade lock reaches higher deflection in the same direction
            wheelSteerTarget = (MathF.Sign(mameSteer) == MathF.Sign(directWheelCurved) && MathF.Abs(mameSteer) > MathF.Abs(directWheelCurved))
                ? mameSteer
                : directWheelCurved;
        }
        else if (MathF.Abs(mameSteer) >= 0.02f)
        {
            wheelSteerTarget = mameSteer;
        }
        else
        {
            wheelSteerTarget = directWheelCurved;
        }

        // Critically-damped 2nd-order weight-transfer damper softens left<->right direction reversals with zero overshoot
        float wheelSteer = _steeringConditioner.Step(wheelSteerTarget, bindings.SteeringReversalSmoothness, dt);

        LastInput = ctrl with { Roll = wheelSteerTarget };
        float gasPedal = System.Math.Clamp(SanitizeFinite(ctrl.Throttle, 0f), 0f, 1f);
        float brakePedal = System.Math.Clamp(SanitizeFinite(ctrl.Brake, 0f), 0f, 1f);

        // If MAME is disconnected, paused, in attract/title menus, or stale -> smoothly decay to flat 0.0
        var outRunCfg = _getHookSettings().OutRunMvp;
        float staleTimeout = System.Math.Clamp(outRunCfg.StaleStreamTimeoutSeconds, 0.15f, 1.90f);
        bool streamFresh = snap.IsConnected && snap.PacketAgeSeconds <= staleTimeout;
        bool activeRace = streamFresh && snap.InGame && !snap.Paused;

        if (!snap.IsConnected)
        {
            DecayToFlat(dt);
            return new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameHybridRacing,
                Genre = GameGenre.ArcadeRacing,
                DirectStickAngles = true,
                IsSessionRunning = false,
                IsSessionPaused = true,
                IsDataValid = false,
                StatusMessage = $"Hybrid Waiting for MAME Lua (Wheel: {ctrl.ActiveDeviceName})",
                YawDegrees = SanitizeFinite(_headingDeg, 0f),
                PitchDegrees = SanitizeFinite(_smoothPitchDeg, 0f),
                RollDegrees = SanitizeFinite(_smoothRollDeg, 0f),
                LocalSurgeMs2 = SanitizeFinite(_smoothSurgeMs2, 0f),
                LocalSwayMs2 = SanitizeFinite(_smoothSwayMs2, 0f),
                LocalHeaveMs2 = SanitizeFinite(_smoothHeaveMs2, 0f),
                Throttle = gasPedal,
                Brake = brakePedal,
                EngineRpm = 0f,
                EngineMaxRpm = 8500f,
                Gear = "1",
                VehicleName = "MAME Hybrid Racing",
                VehicleId = "mame_hybrid",
                PacketAgeSeconds = double.IsFinite(snap.PacketAgeSeconds) ? snap.PacketAgeSeconds : 999.0
            };
        }

        MameRomInfo rom = snap.RomInfo;
        GameGenre genre = rom.Genre.IsGroundVehicle() ? rom.Genre : GameGenre.ArcadeRacing;
        bool isBike = genre == GameGenre.ArcadeMotorcycle;

        float rawSpeedKmh = activeRace ? System.Math.Clamp(SanitizeFinite(snap.SpeedKmh, 0f), 0f, 500f) : 0f;
        float rawSpeedNorm = activeRace ? System.Math.Clamp(SanitizeFinite(snap.SpeedNorm, 0f), 0f, 1.25f) : 0f;
        if (activeRace && rawSpeedKmh > 1.0f)
        {
            _sawLiveMameSpeed = true;
            _fallbackSpeedNorm = rawSpeedNorm;
        }
        else if (activeRace && !_sawLiveMameSpeed && (gasPedal > 0.04f || _fallbackSpeedNorm > 0.005f))
        {
            // Graceful pedal-speed fallback ONLY if MAME has not yet reported live HUD speed (e.g. non-standard ROM revision)
            // Stationary start line with gas == 0 stays strictly at 0.0!
            float maxForGear = !snap.GearHigh ? 0.62f : 1.0f;
            float accel = gasPedal * (!snap.GearHigh ? 0.52f : 0.36f);
            float decel = brakePedal * 0.85f + 0.12f * _fallbackSpeedNorm;
            _fallbackSpeedNorm = System.Math.Clamp(_fallbackSpeedNorm + (accel - decel) * dt, 0f, maxForGear);
            if (_fallbackSpeedNorm < 0.004f && gasPedal <= 0.04f) _fallbackSpeedNorm = 0f;
            rawSpeedNorm = _fallbackSpeedNorm;
            rawSpeedKmh = _fallbackSpeedNorm * 293f;
        }
        else if (!activeRace)
        {
            _fallbackSpeedNorm = 0f;
        }

        float speedKmh = rawSpeedKmh;
        float speedNorm = rawSpeedNorm;
        float speedMps = speedKmh / 3.6f;

        float targetRollDeg = 0f;
        float targetPitchDeg = 0f;
        float targetSurgeMs2 = 0f;
        float targetSwayMs2 = 0f;
        float targetHeaveMs2 = 0f;
        float yawRate = 0f;

        float shiftKickImpulse = 0f;
        bool shiftKickActive = false;
        float crashEnvelope = 0f;
        float skid = activeRace ? System.Math.Clamp(snap.SkidIntensity, 0f, 1f) : 0f;
        float offroad = activeRace ? System.Math.Clamp(snap.OffRoadIntensity, 0f, 1f) : 0f;
        bool isSkidding = skid > 0.12f;

        if (activeRace)
        {
            // 1. Low-pass filtered speed derivative: eliminates OutRun's integer km/h stair-step sawtooth spikes!
            float realAccelMs2;
            if (!_hasPrevGameState)
            {
                _filteredSpeedMps = speedMps;
                _prevFilteredSpeedMps = speedMps;
                _smoothAccelMs2 = 0f;
                realAccelMs2 = 0f;
            }
            else
            {
                float speedLpAlpha = 1f - MathF.Exp(-dt / 0.14f);
                _filteredSpeedMps += (speedMps - _filteredSpeedMps) * speedLpAlpha;
                float rawDeriv = System.Math.Clamp((_filteredSpeedMps - _prevFilteredSpeedMps) / dt, -10f, 8f);
                float accelLpAlpha = 1f - MathF.Exp(-dt / 0.12f);
                _smoothAccelMs2 += (rawDeriv - _smoothAccelMs2) * accelLpAlpha;
                _prevFilteredSpeedMps = _filteredSpeedMps;
                realAccelMs2 = _smoothAccelMs2;
            }

            // 2. GEAR SHIFT KICK from MAME Game Telemetry (Low <-> High or 1..4) OR hardware Shifter slot change
            //    320 ms deduplication cooldown guarantees physical shifter + MAME :SERVICE never double-fire back-to-back!
            string currentGear = string.IsNullOrWhiteSpace(snap.Gear) ? "1" : snap.Gear;
            bool mameGearChanged = _hasPrevGameState && !string.Equals(currentGear, _prevGear, StringComparison.Ordinal);
            bool hwShifterChanged = _hasPrevGameState && ctrl.ShifterActiveSlot > 0 && ctrl.ShifterActiveSlot != _prevShifterSlot;
            if ((mameGearChanged || hwShifterChanged) && _shiftCooldownRemaining <= 0f)
            {
                bool upshift = mameGearChanged
                    ? CompareGearOrder(currentGear, _prevGear) >= 0
                    : ctrl.ShifterActiveSlot >= _prevShifterSlot;
                _shiftKickElapsed = 0f;
                _shiftKickDir = upshift ? 1f : -0.78f;
                _shiftCooldownRemaining = 0.32f;
            }
            if (ctrl.ShifterActiveSlot > 0)
                _prevShifterSlot = ctrl.ShifterActiveSlot;

            float shiftSurgeMs2 = 0f;
            const float shiftDuration = 0.14f;
            if (_shiftKickElapsed >= 0f)
            {
                _shiftKickElapsed += dt;
                if (_shiftKickElapsed <= shiftDuration)
                {
                    float u = _shiftKickElapsed / shiftDuration;
                    float env = MathF.Sin(MathF.PI * u);
                    shiftSurgeMs2 = env * 4.8f * _shiftKickDir;
                    shiftKickImpulse = System.Math.Clamp(env * 0.90f, 0f, 1f);
                    shiftKickActive = true;
                }
                else
                {
                    _shiftKickElapsed = -1f;
                }
            }

            // 3. CRASH IMPACT from MAME Game Telemetry (rising edge + 650 ms cooldown + damped 240 ms impulse)
            bool crashNow = snap.CrashFlag || snap.CrashIntensity > 0.15f;
            if (crashNow && !_prevCrashActive && _crashCooldownRemaining <= 0f)
            {
                _crashPulseElapsed = 0f;
                _crashPeak = System.Math.Clamp(System.Math.Max(snap.CrashIntensity, 0.72f), 0.45f, 1.0f);
                _crashCooldownRemaining = System.Math.Clamp(outRunCfg.CrashCooldownSeconds, 0.35f, 2.0f);
            }

            float crashSurgeMs2 = 0f;
            float crashHeaveMs2 = 0f;
            const float crashDuration = 0.30f;
            if (_crashPulseElapsed >= 0f)
            {
                _crashPulseElapsed += dt;
                if (_crashPulseElapsed <= crashDuration)
                {
                    float u = _crashPulseElapsed / crashDuration;
                    float decay = MathF.Exp(-2.6f * u);
                    float osc = MathF.Sin(MathF.PI * 2.5f * u);
                    crashEnvelope = System.Math.Clamp(_crashPeak * decay, 0f, 1f);
                    crashSurgeMs2 = -18.5f * crashEnvelope;
                    crashHeaveMs2 = -11.5f * crashEnvelope * osc;
                }
                else
                {
                    _crashPulseElapsed = -1f;
                }
            }

            // 4. PEDALS -> ACCELERATE / BRAKE MOTION (Surge + Pitch squat/dive)
            //    - Gas pedal drives forward acceleration surge (+Surge) & nose-up squat (-Pitch), suppressed during a crash impact
            //    - Brake pedal drives braking surge (-Surge) & nose-down dive (+Pitch), gated to 0 when stationary
            float launchAuthority = speedKmh > 2.0f ? 1.0f : 0.35f;
            float topSpeedTaper = 0.55f + 0.45f * System.Math.Clamp(1f - speedNorm * 0.65f, 0f, 1f);
            float crashGasSuppress = System.Math.Clamp(1f - crashEnvelope * 2.0f, 0f, 1f);
            float gasSurgeMs2 = gasPedal * 9.5f * launchAuthority * topSpeedTaper * crashGasSuppress;

            float brakeSpeedGate = System.Math.Clamp(speedNorm / 0.10f, 0f, 1f);
            float brakeSurgeMs2 = -brakePedal * 15.5f * brakeSpeedGate;

            float turboSurgeMs2 = snap.TurboBoost ? 6.5f : 0f;

            // Blend direct pedal authority (instant 100 Hz response) with smoothed real game speed derivative
            targetSurgeMs2 = System.Math.Clamp(
                gasSurgeMs2 + brakeSurgeMs2 + (realAccelMs2 * 0.40f) + turboSurgeMs2 + shiftSurgeMs2 + crashSurgeMs2,
                -22f, 20f);

            // SimHub Pitch convention: -Pitch = nose up (acceleration squat), +Pitch = nose down (braking dive)
            targetPitchDeg = System.Math.Clamp(-targetSurgeMs2 * 0.62f, -14f, 14f);

            // 5. STEERING WHEEL -> LEFT / RIGHT MOTION (Roll + Sway + Yaw), scaled by real MAME Game Speed!
            //    Zero roll when stationary (speed == 0), strong progressive cornering authority as speed climbs.
            float speedAuthority = speedKmh <= 1.5f
                ? 0f
                : System.Math.Clamp(0.38f + 0.68f * MathF.Sqrt(System.Math.Clamp(speedNorm, 0f, 1.15f)), 0f, 1.18f);

            float steerLateral = wheelSteer * speedAuthority;
            // Skid adds unmistakable rear-end lateral shudder + tail-out yaw
            float skidSign = MathF.Abs(wheelSteer) > 0.08f ? MathF.Sign(wheelSteer) : 1f;
            float skidSwayJitter = isSkidding ? MathF.Sin(_simTime * 36f) * skid * 5.6f : 0f;
            float skidHeaveChatter = isSkidding ? MathF.Cos(_simTime * 29f) * skid * 2.4f : 0f;

            targetSwayMs2 = System.Math.Clamp(steerLateral * 24.0f + skidSwayJitter, -24f, 24f);
            // Cars tilt outward opposite to turn (-RollDeg on right turn); bikes lean into turn (+RollDeg)
            float rollSign = isBike ? 1f : -1f;
            float maxSteerRollDeg = isBike ? 34.0f : 28.0f;
            targetRollDeg = System.Math.Clamp(rollSign * steerLateral * maxSteerRollDeg + snap.MotorX * 2.4f, -34f, 34f);

            yawRate = steerLateral * 88f + (isSkidding ? skidSign * skid * 48f : 0f);
            _headingDeg = AngleMath.Wrap360(_headingDeg + yawRate * dt);

            // 6. HEAVE: Off-road gravel chatter + Skid tire scrub + Crash thump + subtle speed road texture
            float offroadHeave = offroad * (MathF.Sin(_simTime * 42f) * 5.2f + MathF.Cos(_simTime * 27f) * 2.8f);
            float speedRoadHeave = speedNorm * 0.75f * MathF.Sin(_simTime * (14f + speedNorm * 26f));
            targetHeaveMs2 = System.Math.Clamp(offroadHeave + skidHeaveChatter + crashHeaveMs2 + speedRoadHeave, -18f, 18f);

            _prevGear = currentGear;
            _prevCrashActive = crashNow;
            _hasPrevGameState = true;
        }
        else
        {
            _shiftKickElapsed = -1f;
            _crashPulseElapsed = -1f;
            _hasPrevGameState = false;
            _filteredSpeedMps = 0f;
            _prevFilteredSpeedMps = 0f;
            _smoothAccelMs2 = 0f;
            _prevCrashActive = snap.CrashFlag;
        }

        // Smooth 100 Hz chassis filter (responsive while racing without snappy direction-change jolts; gentle return to flat when paused)
        float attAlpha = 1f - MathF.Exp((activeRace ? -14f : -6f) * dt);
        float accAlpha = 1f - MathF.Exp((activeRace ? -15f : -6f) * dt);
        float nextPitchDeg = _smoothPitchDeg + (targetPitchDeg - _smoothPitchDeg) * attAlpha;
        float nextRollDeg = _smoothRollDeg + (targetRollDeg - _smoothRollDeg) * attAlpha;
        float pitchRate = System.Math.Clamp((nextPitchDeg - _smoothPitchDeg) / dt, -500f, 500f);
        float rollRate = System.Math.Clamp((nextRollDeg - _smoothRollDeg) / dt, -500f, 500f);

        _smoothPitchDeg = nextPitchDeg;
        _smoothRollDeg = nextRollDeg;
        _smoothSurgeMs2 += (targetSurgeMs2 - _smoothSurgeMs2) * accAlpha;
        _smoothSwayMs2 += (targetSwayMs2 - _smoothSwayMs2) * accAlpha;
        _smoothHeaveMs2 += (targetHeaveMs2 - _smoothHeaveMs2) * accAlpha;

        if (!activeRace)
        {
            if (MathF.Abs(_smoothPitchDeg) < 0.01f) _smoothPitchDeg = 0f;
            if (MathF.Abs(_smoothRollDeg) < 0.01f) _smoothRollDeg = 0f;
            if (MathF.Abs(_smoothSurgeMs2) < 0.01f) _smoothSurgeMs2 = 0f;
            if (MathF.Abs(_smoothSwayMs2) < 0.01f) _smoothSwayMs2 = 0f;
            if (MathF.Abs(_smoothHeaveMs2) < 0.01f) _smoothHeaveMs2 = 0f;
        }

        // Position integration
        float yawRad = _headingDeg * AngleMath.DegToRad;
        _posN += MathF.Cos(yawRad) * speedMps * dt;
        _posE += MathF.Sin(yawRad) * speedMps * dt;

        // Live Engine RPM (prefers OutRun's real 20-bar HUD rev counter when available!)
        float rpm;
        if (!activeRace)
        {
            rpm = 950f;
        }
        else if (snap.RpmNorm >= 0f)
        {
            rpm = 1100f + snap.RpmNorm * (rom.MaxRpm - 1100f);
        }
        else
        {
            float gearRatio = !snap.GearHigh
                ? System.Math.Clamp(speedNorm / 0.62f, 0f, 1f)
                : System.Math.Clamp((speedNorm - 0.16f) / 0.84f, 0f, 1f);
            rpm = 1350f + gearRatio * (rom.MaxRpm - 1350f) + (isSkidding ? 650f * skid : 0f);
        }

        string status;
        if (snap.Paused)
            status = $"MAME Hybrid Paused ({snap.RomName}) — Decaying to flat";
        else if (!snap.InGame)
            status = $"MAME Hybrid Attract/Menu ({snap.RomName}) — Holding flat";
        else if (!streamFresh)
            status = $"MAME Hybrid Stream Stale ({snap.RomName}) — Decaying to flat";
        else
            status = $"MAME Hybrid: {rom.DisplayName} | {speedKmh:F0} km/h | Gear {snap.Gear} | Wheel {wheelSteer:+0.00;-0.00}" +
                     $"{(shiftKickActive ? " [SHIFT]" : "")}" +
                     $"{(isSkidding ? " [SKID]" : "")}" +
                     $"{(offroad > 0.08f ? " [OFF-ROAD]" : "")}" +
                     $"{(crashEnvelope > 0.05f ? " [CRASH]" : "")}";

        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.MameHybridRacing,
            Genre = genre,
            DirectStickAngles = true,
            IsSessionRunning = snap.InGame && !snap.Paused,
            IsSessionPaused = snap.Paused || !snap.InGame,
            IsDataValid = true,
            StatusMessage = status,
            YawDegrees = SanitizeFinite(_headingDeg, 0f),
            PitchDegrees = SanitizeFinite(_smoothPitchDeg, 0f),
            RollDegrees = SanitizeFinite(_smoothRollDeg, 0f),
            YawRateDegPerSec = SanitizeFinite(yawRate, 0f),
            PitchRateDegPerSec = SanitizeFinite(pitchRate, 0f),
            RollRateDegPerSec = SanitizeFinite(rollRate, 0f),
            LocalSurgeMs2 = SanitizeFinite(_smoothSurgeMs2, 0f),
            LocalSwayMs2 = SanitizeFinite(_smoothSwayMs2, 0f),
            LocalHeaveMs2 = SanitizeFinite(_smoothHeaveMs2, 0f),
            LocalVelocityForwardMps = SanitizeFinite(speedMps, 0f),
            LocalVelocityLateralMps = isSkidding ? SanitizeFinite(MathF.Sign(_smoothSwayMs2) * skid * speedMps * 0.22f, 0f) : 0f,
            PositionNorth = SanitizeFinite(_posN, 0.0),
            PositionEast = SanitizeFinite(_posE, 0.0),
            PositionUp = 0.0,
            SpeedKmh = SanitizeFinite(speedKmh, 0f),
            Throttle = gasPedal,
            Brake = brakePedal,
            BoostActive = snap.TurboBoost,
            DriftActive = isSkidding,
            SkidIntensity = SanitizeFinite(skid, 0f),
            OffRoadIntensity = SanitizeFinite(offroad, 0f),
            CrashImpact = SanitizeFinite(crashEnvelope, 0f),
            ShiftKickImpulse = SanitizeFinite(shiftKickImpulse, 0f),
            HitImpactIntensity = 0f, // Single crash channel (CrashImpact) — prevents double-firing Motion + ButtKicker crash impulses!
            BoostLevel = SanitizeFinite(snap.TurboBoost ? 1.0f : 0f, 0f),
            EngineRpm = System.Math.Clamp(SanitizeFinite(rpm, 950f), 900f, rom.MaxRpm),
            EngineMaxRpm = rom.MaxRpm,
            Gear = string.IsNullOrWhiteSpace(snap.Gear) ? "1" : snap.Gear,
            VehicleName = rom.DisplayName,
            VehicleId = rom.VehicleId,
            PacketAgeSeconds = double.IsFinite(snap.PacketAgeSeconds) ? snap.PacketAgeSeconds : 0.0
        };
    }

    private void DecayToFlat(float dt)
    {
        float alpha = 1f - MathF.Exp(-6f * dt);
        _smoothPitchDeg += (0f - _smoothPitchDeg) * alpha;
        _smoothRollDeg += (0f - _smoothRollDeg) * alpha;
        _smoothSurgeMs2 += (0f - _smoothSurgeMs2) * alpha;
        _smoothSwayMs2 += (0f - _smoothSwayMs2) * alpha;
        _smoothHeaveMs2 += (0f - _smoothHeaveMs2) * alpha;
        if (MathF.Abs(_smoothPitchDeg) < 0.01f) _smoothPitchDeg = 0f;
        if (MathF.Abs(_smoothRollDeg) < 0.01f) _smoothRollDeg = 0f;
        if (MathF.Abs(_smoothSurgeMs2) < 0.01f) _smoothSurgeMs2 = 0f;
        if (MathF.Abs(_smoothSwayMs2) < 0.01f) _smoothSwayMs2 = 0f;
        if (MathF.Abs(_smoothHeaveMs2) < 0.01f) _smoothHeaveMs2 = 0f;
        _shiftKickElapsed = -1f;
        _crashPulseElapsed = -1f;
        _hasPrevGameState = false;
        _filteredSpeedMps = 0f;
        _prevFilteredSpeedMps = 0f;
        _smoothAccelMs2 = 0f;
        _fallbackSpeedNorm = 0f;
    }

    private static int CompareGearOrder(string current, string prev)
    {
        if (int.TryParse(current, out int curN) && int.TryParse(prev, out int prevN))
            return curN.CompareTo(prevN);
        return string.Compare(current, prev, StringComparison.OrdinalIgnoreCase);
    }

    private static float SanitizeFinite(float v, float fallback) => float.IsFinite(v) ? v : fallback;
    private static double SanitizeFinite(double v, double fallback) => double.IsFinite(v) ? v : fallback;
}
