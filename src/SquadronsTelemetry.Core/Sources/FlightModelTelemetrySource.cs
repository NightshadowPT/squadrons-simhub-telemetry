using System.Numerics;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Online-safe multi-genre vehicle physics synthesizer driven directly by hardware inputs
/// (HOTAS, joystick, steering wheel &amp; pedals, Xbox/XInput gamepad, or keyboard):
///   - SpaceFlight / CombatJet Direct Stick Cueing (Recommended Default):
///       Instant low-latency proportional pitch &amp; roll (hold stick right = stay cleanly banked right,
///       release = smoothly level; zero 90° gimbal flip, zero 180° roll reversal!), crisp throttle push/pull
///       Surge acceleration cues, and turn G-forces.
///   - Optional 360° Inertial Space Model (when UseDirectStickCueing = false)
///   - ArcadeRacing (OutRun, MAME, Cannonball): steering cornering roll/sway, braking dive, launch squat, tire skidding &amp; gear shifts
/// </summary>
public sealed class FlightModelTelemetrySource : ITelemetrySource
{
    private readonly IFlightInputProvider _inputProvider;
    private readonly Func<HotasBindingSettings> _getBindings;
    private readonly Func<GameProfile> _getGameProfile;

    // Direct Stick Cueing + 2nd-order Ship Inertia state (zero gimbal flip, authentic thruster mass)
    private float _directPitchDeg;
    private float _directRollDeg;
    private float _directPitchVel;
    private float _directRollVel;
    private float _directYawAccelVel;
    private float _directHeadingDeg;
    private float _directSpeedMps;
    private float _smoothedThrottle;

    // 360° Inertial Flight state (optional legacy mode)
    private Quaternion _orientation = Quaternion.Identity;
    private Vector3 _worldVelocity = Vector3.Zero;
    private Vector3 _prevLocalVelocity = Vector3.Zero;
    private Vector3 _worldPosition = new(0f, 500f, 0f);
    private float _pitchRateDeg;
    private float _rollRateDeg;
    private float _yawRateDeg;
    private float _boostCharge = 1.0f;

    // Arcade Racing state
    private float _carSpeedMps;
    private float _carHeadingDeg;
    private float _carSimTime;
    private int _carGear = 1;
    private bool _prevShiftUp;
    private bool _prevShiftDown;
    private readonly RacingSteeringConditioner _carSteeringConditioner = new();

    public FlightModelTelemetrySource(
        IFlightInputProvider inputProvider,
        Func<HotasBindingSettings> getBindings,
        Func<GameProfile>? getGameProfile = null)
    {
        _inputProvider = inputProvider;
        _getBindings = getBindings;
        _getGameProfile = getGameProfile ?? (() => GameProfileCatalog.Profiles[0]);
    }

    public TelemetrySourceMode Mode => TelemetrySourceMode.ControllerPhysics;
    public string DisplayName => "Controller Physics (HOTAS Flight / Wheel Racing — Online-Safe)";
    public FlightControlInput LastInput { get; private set; } = new();

    public void Start() => ResetFlightState();
    public void Stop() { }

    public void ResetFlightState()
    {
        _directPitchDeg = 0f;
        _directRollDeg = 0f;
        _directPitchVel = 0f;
        _directRollVel = 0f;
        _directYawAccelVel = 0f;
        _directHeadingDeg = 0f;
        _directSpeedMps = 0f;
        _smoothedThrottle = 0f;

        _orientation = Quaternion.Identity;
        _worldVelocity = Vector3.Zero;
        _prevLocalVelocity = Vector3.Zero;
        _worldPosition = new Vector3(0f, 500f, 0f);
        _pitchRateDeg = 0f;
        _rollRateDeg = 0f;
        _yawRateDeg = 0f;
        _boostCharge = 1.0f;
        _carSpeedMps = 0f;
        _carHeadingDeg = 0f;
        _carGear = 1;
        _carSteeringConditioner.Reset();
    }

    public TelemetryFrame Sample(float dt)
    {
        dt = System.Math.Clamp(dt, 0.001f, 0.1f);
        var bindings = _getBindings();
        var profile = _getGameProfile();
        var spec = profile.Vehicles.FirstOrDefault(s => s.Name.Equals(bindings.ShipPresetName, StringComparison.OrdinalIgnoreCase))
                   ?? profile.Vehicles[0];

        FlightControlInput input = _inputProvider.ReadInput(bindings);
        LastInput = input;

        if (spec.Genre.IsGroundVehicle())
            return SampleArcadeRacing(dt, input, spec, bindings);

        return bindings.UseDirectStickCueing
            ? SampleDirectStickFlight(dt, input, spec, profile, bindings)
            : SampleInertial360Flight(dt, input, spec);
    }

    /// <summary>
    /// Direct Stick Cueing with configurable 2nd-order Ship Thruster Inertia (Rebel Galaxy Outlaw feel):
    /// - When ShipInertia > 0 (default 55%): ship takes a brief moment to overcome rotational mass, accelerates
    ///   smoothly in the joystick direction, and counter-thrusts smoothly through momentum when changing direction!
    /// - Holding stick right still holds a clean right bank (zero 90° gimbal flip, zero 180° roll reversal!)
    /// - Separates Primary Fire (lasers/autocannons) from Fire 2 / Aux (heavy missile launch thump + whoosh).
    /// </summary>
    private TelemetryFrame SampleDirectStickFlight(
        float dt,
        FlightControlInput input,
        VehiclePreset spec,
        GameProfile profile,
        HotasBindingSettings bindings)
    {
        bool isJet = spec.Genre == GameGenre.CombatJet;
        // Never drop boostActive while the pilot is physically holding afterburner — eliminates
        // the Kick -> Sustain -> Kick stutter loop caused by _boostCharge oscillating around 0.04!
        bool boostActive = input.BoostHeld;
        bool driftActive = !isJet && input.DriftHeld && (_directSpeedMps > 12f || input.Throttle > 0.15f);

        if (boostActive)
            _boostCharge = System.Math.Max(0f, _boostCharge - dt * (isJet ? 0.15f : 0.22f));
        else
            _boostCharge = System.Math.Min(1f, _boostCharge + dt * 0.22f);

        float resp = System.Math.Clamp(bindings.StickResponsiveness, 0.2f, 1.0f);
        float inertia = System.Math.Clamp(bindings.ShipInertia, 0.0f, 1.0f);
        // Heavier ships (Platypus, Y-Wing, Durston) naturally have slightly more inertia than nimble interceptors (Coyote, A-Wing)
        float shipAgilityScale = System.Math.Clamp(spec.AngularDamping / 7.0f, 0.72f, 1.25f);

        float maxPitch = System.Math.Max(15f, profile.DefaultMaxPitchDeg);
        float maxRoll = System.Math.Max(15f, profile.DefaultMaxRollDeg);
        float turnMult = driftActive ? 1.25f : 1.0f;

        float targetPitchDeg = System.Math.Clamp(input.Pitch * maxPitch * 1.15f * turnMult, -45f, 45f);
        float targetRollDeg = System.Math.Clamp(input.Roll * maxRoll * 1.15f, -45f, 45f);
        float targetYawRate = input.Yaw * spec.MaxYawRateDegSec * turnMult;

        float pitchAccelCue = 0f;
        float rollAccelCue = 0f;

        if (inertia < 0.02f)
        {
            // Pure 1st-order instant response (0% inertia)
            float stickK = 12f + resp * 38f;
            float stickBlend = 1f - MathF.Exp(-stickK * dt);
            float prevP = _directPitchDeg;
            float prevR = _directRollDeg;
            _directPitchDeg += (targetPitchDeg - _directPitchDeg) * stickBlend;
            _directRollDeg += (targetRollDeg - _directRollDeg) * stickBlend;
            _directPitchVel = (_directPitchDeg - prevP) / dt;
            _directRollVel = (_directRollDeg - prevR) / dt;
            _yawRateDeg += (targetYawRate - _yawRateDeg) * stickBlend;
            _directYawAccelVel = 0f;
        }
        else
        {
            // 2nd-order rotational thruster inertia (starts gently from rest, accelerates into turn, brakes & reverses smoothly!)
            // Default RGO (inertia=0.55, resp=0.85): omega ≈ 7.2..11.5 rad/s, zeta ≈ 0.88 (authentic mass, no annoying bounce)
            float omega = System.Math.Clamp((17.5f - inertia * 12.2f) * (0.65f + resp * 0.45f) * shipAgilityScale, 3.2f, 24.0f);
            float zeta = 0.93f - inertia * 0.09f; // 0.84..0.93: smooth heavy S-curve acceleration & reversal momentum

            int subSteps = System.Math.Max(2, (int)MathF.Ceiling(dt * omega * 4.0f));
            float subDt = dt / subSteps;
            for (int s = 0; s < subSteps; s++)
            {
                float pAcc = omega * omega * (targetPitchDeg - _directPitchDeg) - 2f * zeta * omega * _directPitchVel;
                _directPitchVel += pAcc * subDt;
                _directPitchDeg += _directPitchVel * subDt;

                float rAcc = omega * omega * (targetRollDeg - _directRollDeg) - 2f * zeta * omega * _directRollVel;
                _directRollVel += rAcc * subDt;
                _directRollDeg += _directRollVel * subDt;

                // Yaw rate also builds momentum smoothly with thruster inertia
                float yAcc = omega * omega * (targetYawRate - _yawRateDeg) - 2f * zeta * omega * _directYawAccelVel;
                _directYawAccelVel += yAcc * subDt;
                _yawRateDeg += _directYawAccelVel * subDt;

                pitchAccelCue = pAcc;
                rollAccelCue = rAcc;
            }
        }

        _directPitchDeg = System.Math.Clamp(_directPitchDeg, -50f, 50f);
        _directRollDeg = System.Math.Clamp(_directRollDeg, -50f, 50f);
        _directHeadingDeg = AngleMath.Wrap360(_directHeadingDeg + (_yawRateDeg + _directRollDeg * 0.55f) * dt);

        // Speed & crisp throttle push/pull Surge acceleration cues!
        // Keep speed ramp smooth and realistic without rocketing past SimHub's DefaultMaxSpeed (300 km/h) during boost.
        float effThrottle = System.Math.Clamp(input.Throttle - input.Brake * 0.65f, 0f, 1f);
        float normalSpeedMps = effThrottle * System.Math.Min(spec.MaxNormalSpeedMps, 65f);
        float targetSpeedMps = boostActive
            ? System.Math.Max(normalSpeedMps, System.Math.Min(spec.MaxBoostSpeedMps, 76f))
            : normalSpeedMps;

        float speedBlend = 1f - MathF.Exp(-(boostActive ? 4.5f : 2.8f) * dt);
        float prevSpeed = _directSpeedMps;
        _directSpeedMps += (targetSpeedMps - _directSpeedMps) * speedBlend;
        float speedAccelMs2 = (_directSpeedMps - prevSpeed) / dt;

        float throtChase = 1f - MathF.Exp(-2.6f * dt);
        float throttleDelta = effThrottle - _smoothedThrottle;
        _smoothedThrottle += throttleDelta * throtChase;

        float surgeMs2 = (throttleDelta * spec.ForwardAccelMs2 * 1.35f) + (speedAccelMs2 * 0.25f);
        if (input.Brake > 0.05f)
            surgeMs2 -= input.Brake * spec.ForwardAccelMs2 * 0.65f;

        // Turn G-forces follow the inertial ship attitude smoothly (plus subtle thruster kick on reversal!)
        float normPitch = _directPitchDeg / System.Math.Max(15f, maxPitch);
        float normRoll = _directRollDeg / System.Math.Max(15f, maxRoll);
        float normYaw = _yawRateDeg / System.Math.Max(30f, spec.MaxYawRateDegSec);
        float speedFactor = System.Math.Clamp(0.35f + (_directSpeedMps / System.Math.Max(20f, spec.MaxNormalSpeedMps)) * 0.65f, 0.35f, 1.3f);

        float heaveMs2 = (-normPitch * 11.0f * speedFactor * turnMult) - System.Math.Clamp(pitchAccelCue * 0.008f, -3.5f, 3.5f);
        float swayMs2 = ((-normYaw * 9.0f + normRoll * 4.5f) * speedFactor * (driftActive ? 1.45f : 1.0f)) + System.Math.Clamp(rollAccelCue * 0.008f, -3.5f, 3.5f);

        // High-G aerodynamic stall buffet for combat jets when pulling hard pitch
        float buffet = isJet && MathF.Abs(normPitch) > 0.68f
            ? System.Math.Clamp((MathF.Abs(normPitch) - 0.68f) * 3.0f, 0f, 1f)
            : 0f;

        float yawRad = _directHeadingDeg * AngleMath.DegToRad;
        _worldPosition.Z += MathF.Cos(yawRad) * _directSpeedMps * dt;
        _worldPosition.X += MathF.Sin(yawRad) * _directSpeedMps * dt;

        float speedKmh = _directSpeedMps * 3.6f;
        // Keep EngineRpm smoothly proportional from 0% to 100% throttle (zero jump at 2% throttle, safely below redline)
        float rpm = (effThrottle <= 0.015f && !driftActive)
            ? 0f
            : System.Math.Clamp(
                (effThrottle < 0.08f
                    ? (effThrottle / 0.08f) * 1400f
                    : 1400f + ((effThrottle - 0.08f) / 0.92f) * (spec.MaxRpm * 0.85f - 1400f))
                + (driftActive ? 400f : 0f),
                0f, spec.MaxRpm * 0.90f);

        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = spec.Genre,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            StatusMessage = input.HasActiveDevice
                ? $"Direct HOTAS ({input.ActiveDeviceName})"
                : "Direct Physics (Keyboard / Standby)",
            YawDegrees = _directHeadingDeg,
            PitchDegrees = _directPitchDeg,
            RollDegrees = _directRollDeg,
            YawRateDegPerSec = _yawRateDeg,
            PitchRateDegPerSec = _directPitchVel,
            RollRateDegPerSec = _directRollVel,
            LocalSurgeMs2 = surgeMs2,
            LocalSwayMs2 = swayMs2,
            LocalHeaveMs2 = heaveMs2,
            LocalVelocityForwardMps = _directSpeedMps,
            LocalVelocityLateralMps = driftActive ? normRoll * _directSpeedMps * 0.25f : 0f,
            LocalVelocityUpMps = 0f,
            PositionNorth = _worldPosition.Z,
            PositionEast = _worldPosition.X,
            PositionUp = _worldPosition.Y,
            SpeedKmh = speedKmh,
            Throttle = effThrottle,
            Brake = input.Brake,
            BoostActive = boostActive,
            DriftActive = driftActive,
            OffRoadIntensity = buffet,
            WeaponsFiring = input.PrimaryFireHeld,
            MissileFired = input.AuxFireHeld,
            BoostLevel = _boostCharge,
            EngineRpm = rpm,
            EngineMaxRpm = spec.MaxRpm,
            Gear = boostActive ? "2" : "1",
            VehicleName = spec.Name,
            VehicleId = spec.VehicleId
        };
    }

    private TelemetryFrame SampleInertial360Flight(float dt, FlightControlInput input, VehiclePreset spec)
    {
        bool isJet = spec.Genre == GameGenre.CombatJet;

        bool boostActive = input.BoostHeld;
        bool driftActive = !isJet && input.DriftHeld && _worldVelocity.Length() > 15f;

        if (boostActive)
            _boostCharge = System.Math.Max(0f, _boostCharge - dt * (isJet ? 0.15f : 0.22f));
        else
            _boostCharge = System.Math.Min(1f, _boostCharge + dt * 0.22f);

        float turnMult = driftActive ? 1.45f : (isJet && input.Brake > 0.3f ? 1.25f : 1.0f);

        float targetPitchRate = input.Pitch * spec.MaxPitchRateDegSec * turnMult;
        float targetRollRate = input.Roll * spec.MaxRollRateDegSec;
        float targetYawRate = input.Yaw * spec.MaxYawRateDegSec * turnMult;

        float angBlend = 1f - MathF.Exp(-spec.AngularDamping * dt);
        _pitchRateDeg += (targetPitchRate - _pitchRateDeg) * angBlend;
        _rollRateDeg += (targetRollRate - _rollRateDeg) * angBlend;
        _yawRateDeg += (targetYawRate - _yawRateDeg) * angBlend;

        float dp = _pitchRateDeg * AngleMath.DegToRad * dt;
        float dy = _yawRateDeg * AngleMath.DegToRad * dt;
        float dr = -_rollRateDeg * AngleMath.DegToRad * dt;

        Quaternion dq = Quaternion.CreateFromYawPitchRoll(dy, dp, dr);
        _orientation = Quaternion.Normalize(_orientation * dq);

        Vector3 forward = Vector3.Transform(Vector3.UnitZ, _orientation);
        Vector3 right = Vector3.Transform(Vector3.UnitX, _orientation);
        Vector3 up = Vector3.Transform(Vector3.UnitY, _orientation);

        float effThrottle = System.Math.Clamp(input.Throttle - input.Brake * 0.6f, isJet ? 0.25f : 0f, 1f);
        float targetSpeed = boostActive
            ? spec.MaxBoostSpeedMps
            : effThrottle * spec.MaxNormalSpeedMps;

        Vector3 desiredVelocity = forward * targetSpeed;
        float velocityGrip = driftActive ? 1.15f : (boostActive ? 5.2f : 3.4f);
        float velBlend = 1f - MathF.Exp(-velocityGrip * dt);
        _worldVelocity = Vector3.Lerp(_worldVelocity, desiredVelocity, velBlend);
        _worldPosition += _worldVelocity * dt;

        Vector3 localVel = new(
            Vector3.Dot(_worldVelocity, right),
            Vector3.Dot(_worldVelocity, up),
            Vector3.Dot(_worldVelocity, forward));

        Vector3 localAccel = (localVel - _prevLocalVelocity) / dt;
        _prevLocalVelocity = localVel;

        float fwdSpeed = localVel.Z;
        float pitchRadSec = _pitchRateDeg * AngleMath.DegToRad;
        float yawRadSec = _yawRateDeg * AngleMath.DegToRad;
        float gScale = isJet ? 0.14f : 0.65f;
        localAccel.Y += -pitchRadSec * fwdSpeed * gScale;
        localAccel.X += -yawRadSec * fwdSpeed * (gScale * 0.85f);

        float buffet = isJet && MathF.Abs(_pitchRateDeg) > spec.MaxPitchRateDegSec * 0.65f
            ? System.Math.Clamp((MathF.Abs(_pitchRateDeg) / spec.MaxPitchRateDegSec - 0.65f) * 2.5f, 0f, 1f)
            : 0f;

        var (pitchDeg, yawDeg, rollDeg) = AngleMath.ExtractSimHubEulerDegrees(_orientation);
        float speedKmh = _worldVelocity.Length() * 3.6f;

        float rpm = (effThrottle <= 0.015f && !driftActive)
            ? 0f
            : System.Math.Clamp(
                (effThrottle < 0.08f
                    ? (effThrottle / 0.08f) * 1400f
                    : 1400f + ((effThrottle - 0.08f) / 0.92f) * (spec.MaxRpm * 0.85f - 1400f))
                + (driftActive ? 400f : 0f),
                0f, spec.MaxRpm * 0.90f);

        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = spec.Genre,
            DirectStickAngles = false,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            StatusMessage = input.HasActiveDevice
                ? $"360° Inertial Physics ({input.ActiveDeviceName})"
                : "360° Inertial Physics (Keyboard / Standby)",
            YawDegrees = yawDeg,
            PitchDegrees = pitchDeg,
            RollDegrees = rollDeg,
            YawRateDegPerSec = _yawRateDeg,
            PitchRateDegPerSec = _pitchRateDeg,
            RollRateDegPerSec = _rollRateDeg,
            LocalSurgeMs2 = localAccel.Z,
            LocalSwayMs2 = localAccel.X,
            LocalHeaveMs2 = localAccel.Y,
            LocalVelocityForwardMps = localVel.Z,
            LocalVelocityLateralMps = localVel.X,
            LocalVelocityUpMps = localVel.Y,
            PositionNorth = _worldPosition.Z,
            PositionEast = _worldPosition.X,
            PositionUp = _worldPosition.Y,
            SpeedKmh = speedKmh,
            Throttle = effThrottle,
            Brake = input.Brake,
            BoostActive = boostActive,
            DriftActive = driftActive,
            OffRoadIntensity = buffet,
            WeaponsFiring = input.PrimaryFireHeld,
            MissileFired = input.AuxFireHeld,
            BoostLevel = _boostCharge,
            EngineRpm = rpm,
            EngineMaxRpm = spec.MaxRpm,
            Gear = boostActive ? "2" : "1",
            VehicleName = spec.Name,
            VehicleId = spec.VehicleId
        };
    }

    private TelemetryFrame SampleArcadeRacing(float dt, FlightControlInput input, VehiclePreset spec, HotasBindingSettings bindings)
    {
        _carSimTime += dt;

        // Strictly linear wheel input + C2-smooth critically-damped 2nd-order weight-transfer damper
        // (zero center jolt, zero early flatline; WheelSteeringGain scales output Roll & Sway tilt linearly!)
        float steerTarget = RacingSteeringConditioner.SanitizeLinearWheel(input.Roll);
        float steer = _carSteeringConditioner.Step(steerTarget, bindings.SteeringReversalSmoothness, dt);
        float steeringGain = RacingSteeringConditioner.ClampSteeringGain(bindings.WheelSteeringGain);
        float gas = System.Math.Clamp(input.Throttle, 0f, 1f);
        float brake = System.Math.Clamp(input.Brake, 0f, 1f);
        bool nitro = input.BoostHeld;
        bool handbrakeOrHighGear = input.DriftHeld;

        if (input.PrimaryFireHeld && !_prevShiftUp)
            _carGear = System.Math.Min(spec.MaxGears, _carGear + 1);
        if (input.AuxFireHeld && !_prevShiftDown)
            _carGear = System.Math.Max(1, _carGear - 1);
        _prevShiftUp = input.PrimaryFireHeld;
        _prevShiftDown = input.AuxFireHeld;

        float maxSpeedMps = nitro ? spec.MaxBoostSpeedMps : spec.MaxNormalSpeedMps;
        float drag = 0.0016f * _carSpeedMps * _carSpeedMps + 0.65f;
        float driveAccel = gas * (nitro ? spec.BoostAccelMs2 : spec.ForwardAccelMs2);
        bool handbrakeEngaged = handbrakeOrHighGear && spec.MaxGears != 2;
        float brakeDecel = brake * 26.0f + (handbrakeEngaged && _carSpeedMps > 20f ? 6.0f : 0f);

        float netAccel = driveAccel - brakeDecel - (_carSpeedMps > 0.2f ? drag : 0f);
        float prevSpeed = _carSpeedMps;
        _carSpeedMps = System.Math.Clamp(_carSpeedMps + netAccel * dt, 0f, maxSpeedMps);
        float actualSurgeMs2 = (_carSpeedMps - prevSpeed) / dt;

        float speedKmh = _carSpeedMps * 3.6f;
        float speedNorm = System.Math.Clamp(_carSpeedMps / System.Math.Max(20f, spec.MaxNormalSpeedMps), 0f, 1.2f);

        int autoGear = System.Math.Clamp(1 + (int)(speedNorm * (spec.MaxGears - 0.05f)), 1, spec.MaxGears);
        int activeGear = spec.MaxGears == 2 ? (handbrakeOrHighGear || speedNorm > 0.48f ? 2 : 1) : autoGear;
        if (_carGear > 1 && spec.MaxGears > 2) activeGear = _carGear;

        float cornerDemand = MathF.Abs(steer) * speedNorm;
        float skid = handbrakeOrHighGear && speedNorm > 0.3f && MathF.Abs(steer) > 0.2f
            ? System.Math.Clamp(0.65f + MathF.Abs(steer) * 0.35f, 0f, 1f)
            : (cornerDemand > 0.58f ? System.Math.Clamp((cornerDemand - 0.58f) * 2.4f, 0f, 1f) : 0f);
        bool isSkidding = skid > 0.15f;

        // Progressive cornering authority (sqrt speed ramp + 0.35 desk-test floor so turning the Simagic wheel
        // produces clear, smooth feedback even before flooring the gas pedal!)
        float speedCurve = MathF.Sqrt(System.Math.Clamp(speedNorm, 0f, 1.15f));
        float steerAuthority = 0.35f + 0.85f * speedCurve;
        float steerLateral = steer * steerAuthority;

        float skidChatter = isSkidding ? MathF.Sin(_carSimTime * 40f) * skid * 4.2f : 0f;
        float swayMs2 = System.Math.Clamp(steerLateral * 22.0f * steeringGain + skidChatter, -45f, 45f);
        float yawRate = steer * System.Math.Max(0.25f, speedNorm) * spec.MaxYawRateDegSec + (isSkidding ? MathF.Sign(steer) * skid * 38f : 0f);
        _carHeadingDeg = AngleMath.Wrap360(_carHeadingDeg + yawRate * dt);

        bool isMotorcycle = spec.Genre == GameGenre.ArcadeMotorcycle;
        float pitchDeg = System.Math.Clamp(
            -actualSurgeMs2 * (isMotorcycle ? 0.58f : 0.52f) + (isMotorcycle && nitro ? -5.0f : 0f),
            isMotorcycle ? -16f : -12f,
            14f);
        float rollDeg = isMotorcycle
            ? System.Math.Clamp(steer * (8f + 24f * speedCurve) * steeringGain, -55f, 55f)
            : System.Math.Clamp(-steerLateral * 26.0f * steeringGain, -55f, 55f);
        float heaveMs2 = speedNorm * 0.9f * MathF.Sin(_carSimTime * (15f + speedNorm * 30f));

        float gearSpan = 1f / System.Math.Max(1, spec.MaxGears);
        float gearLocal = System.Math.Clamp((speedNorm - (activeGear - 1) * gearSpan * 0.85f) / gearSpan, 0f, 1f);
        float rpm = 1200f + gearLocal * (spec.MaxRpm - 1800f) + (isSkidding ? 850f * skid : 0f);
        rpm = System.Math.Clamp(rpm, 950f, spec.MaxRpm);

        float yawRad = _carHeadingDeg * AngleMath.DegToRad;
        _worldPosition.Z += MathF.Cos(yawRad) * _carSpeedMps * dt;
        _worldPosition.X += MathF.Sin(yawRad) * _carSpeedMps * dt;

        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = spec.Genre,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            StatusMessage = $"{(isMotorcycle ? "Arcade Motorcycle" : "Arcade Racing")} Physics ({input.ActiveDeviceName}) | {speedKmh:F0} km/h{(isSkidding ? " [SKID]" : "")}",
            YawDegrees = _carHeadingDeg,
            PitchDegrees = pitchDeg,
            RollDegrees = rollDeg,
            YawRateDegPerSec = yawRate,
            LocalSurgeMs2 = actualSurgeMs2,
            LocalSwayMs2 = swayMs2,
            LocalHeaveMs2 = heaveMs2,
            LocalVelocityForwardMps = _carSpeedMps,
            LocalVelocityLateralMps = isSkidding ? MathF.Sign(steer) * skid * _carSpeedMps * 0.25f : 0f,
            PositionNorth = _worldPosition.Z,
            PositionEast = _worldPosition.X,
            PositionUp = 0,
            SpeedKmh = speedKmh,
            Throttle = gas,
            Brake = brake,
            BoostActive = nitro,
            DriftActive = isSkidding,
            SkidIntensity = skid,
            BoostLevel = skid,
            EngineRpm = rpm,
            EngineMaxRpm = spec.MaxRpm,
            Gear = activeGear.ToString(),
            VehicleName = spec.Name,
            VehicleId = spec.VehicleId
        };
    }

    public void Dispose() { }
}
