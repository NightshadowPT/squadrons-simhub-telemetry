using System.Numerics;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Sources;

public sealed record StarfighterSpec(
    string Name,
    string VehicleId,
    float MaxNormalSpeedMps,
    float MaxBoostSpeedMps,
    float ForwardAccelMs2,
    float BoostAccelMs2,
    float MaxPitchRateDegSec,
    float MaxRollRateDegSec,
    float MaxYawRateDegSec,
    float AngularDamping);

/// <summary>
/// Anti-cheat-safe 6DOF Starfighter flight-dynamics synthesizer driven directly by the player's
/// HOTAS / joystick / gamepad / keyboard inputs. Works in both online multiplayer and offline play.
/// </summary>
public sealed class FlightModelTelemetrySource : ITelemetrySource
{
    public static readonly IReadOnlyList<StarfighterSpec> ShipPresets = new List<StarfighterSpec>
    {
        new("T-65B X-Wing",       "sws_xwing",      40.3f, 69.4f, 24f, 52f, 92f, 165f, 75f, 6.5f),
        new("RZ-1 A-Wing",        "sws_awing",      45.8f, 77.8f, 32f, 65f, 118f, 210f, 95f, 8.0f),
        new("BTL-A4 Y-Wing",      "sws_ywing",      34.7f, 61.1f, 18f, 40f, 72f, 130f, 60f, 5.2f),
        new("UT-60D U-Wing",      "sws_uwing",      36.1f, 63.9f, 20f, 44f, 78f, 135f, 65f, 5.5f),
        new("TIE/ln Fighter",     "sws_tiefighter", 41.7f, 72.2f, 27f, 56f, 102f, 180f, 82f, 7.0f),
        new("TIE/in Interceptor", "sws_tieinter",   47.2f, 80.5f, 34f, 68f, 125f, 220f, 98f, 8.5f),
        new("TIE/sa Bomber",      "sws_tiebomber",  34.7f, 61.1f, 19f, 42f, 74f, 132f, 62f, 5.2f),
        new("TIE/d Defender",     "sws_tiedefender",44.4f, 76.4f, 31f, 64f, 112f, 195f, 88f, 7.8f)
    };

    private readonly IFlightInputProvider _inputProvider;
    private readonly Func<HotasBindingSettings> _getBindings;

    private Quaternion _orientation = Quaternion.Identity;
    private Vector3 _worldVelocity = Vector3.Zero;
    private Vector3 _prevLocalVelocity = Vector3.Zero;
    private Vector3 _worldPosition = new(0f, 500f, 0f);

    private float _pitchRateDeg;
    private float _rollRateDeg;
    private float _yawRateDeg;
    private float _boostCharge = 1.0f;

    public FlightModelTelemetrySource(
        IFlightInputProvider inputProvider,
        Func<HotasBindingSettings> getBindings)
    {
        _inputProvider = inputProvider;
        _getBindings = getBindings;
    }

    public TelemetrySourceMode Mode => TelemetrySourceMode.HotasFlightModel;
    public string DisplayName => "HOTAS / Controller Flight Model (Online-Safe)";
    public FlightControlInput LastInput { get; private set; } = new();

    public void Start()
    {
        ResetFlightState();
    }

    public void Stop()
    {
    }

    public void ResetFlightState()
    {
        _orientation = Quaternion.Identity;
        _worldVelocity = Vector3.Zero;
        _prevLocalVelocity = Vector3.Zero;
        _worldPosition = new Vector3(0f, 500f, 0f);
        _pitchRateDeg = 0f;
        _rollRateDeg = 0f;
        _yawRateDeg = 0f;
        _boostCharge = 1.0f;
    }

    public TelemetryFrame Sample(float dt)
    {
        dt = System.Math.Clamp(dt, 0.001f, 0.1f);
        var bindings = _getBindings();
        var spec = ShipPresets.FirstOrDefault(s => s.Name.Equals(bindings.ShipPresetName, StringComparison.OrdinalIgnoreCase))
                   ?? ShipPresets[0];

        FlightControlInput input = _inputProvider.ReadInput(bindings);
        LastInput = input;

        // Boost capacitor & drift logic
        bool boostActive = input.BoostHeld && _boostCharge > 0.04f;
        bool driftActive = input.DriftHeld && _worldVelocity.Length() > 15f;

        if (boostActive)
            _boostCharge = System.Math.Max(0f, _boostCharge - dt * 0.28f);
        else
            _boostCharge = System.Math.Min(1f, _boostCharge + dt * 0.16f);

        // Agile turn multiplier during drift (Squadrons signature drift maneuver!)
        float driftTurnMult = driftActive ? 1.45f : 1.0f;

        float targetPitchRate = input.Pitch * spec.MaxPitchRateDegSec * driftTurnMult;
        float targetRollRate = input.Roll * spec.MaxRollRateDegSec;
        float targetYawRate = input.Yaw * spec.MaxYawRateDegSec * driftTurnMult;

        float angBlend = 1f - MathF.Exp(-spec.AngularDamping * dt);
        _pitchRateDeg += (targetPitchRate - _pitchRateDeg) * angBlend;
        _rollRateDeg += (targetRollRate - _rollRateDeg) * angBlend;
        _yawRateDeg += (targetYawRate - _yawRateDeg) * angBlend;

        // Integrate local angular velocity onto orientation quaternion
        float dp = _pitchRateDeg * AngleMath.DegToRad * dt;
        float dy = _yawRateDeg * AngleMath.DegToRad * dt;
        float dr = -_rollRateDeg * AngleMath.DegToRad * dt;

        Quaternion dq = Quaternion.CreateFromYawPitchRoll(dy, dp, dr);
        _orientation = Quaternion.Normalize(_orientation * dq);

        // Compute ship local basis in world coordinates (+Z forward, +X right, +Y up)
        Vector3 forward = Vector3.Transform(Vector3.UnitZ, _orientation);
        Vector3 right = Vector3.Transform(Vector3.UnitX, _orientation);
        Vector3 up = Vector3.Transform(Vector3.UnitY, _orientation);

        float targetSpeed = boostActive
            ? spec.MaxBoostSpeedMps
            : input.Throttle * spec.MaxNormalSpeedMps;

        Vector3 desiredVelocity = forward * targetSpeed;

        // During a drift, lateral/inertial momentum persists much longer while the nose swings around!
        float velocityGrip = driftActive ? 1.15f : (boostActive ? 5.2f : 3.4f);
        float velBlend = 1f - MathF.Exp(-velocityGrip * dt);
        _worldVelocity = Vector3.Lerp(_worldVelocity, desiredVelocity, velBlend);

        _worldPosition += _worldVelocity * dt;

        // Project world velocity into ship-local frame
        Vector3 localVel = new(
            Vector3.Dot(_worldVelocity, right),
            Vector3.Dot(_worldVelocity, up),
            Vector3.Dot(_worldVelocity, forward));

        // Linear local acceleration (Surge, Sway, Heave) from velocity change + centripetal turn G-forces!
        Vector3 localAccel = (localVel - _prevLocalVelocity) / dt;
        _prevLocalVelocity = localVel;

        // Centripetal G cues felt by the pilot during high-speed pitch/yaw turns:
        // Pulling nose up (-PitchRate) creates positive downward/seat-pushing G (heave cue);
        // Turning right (+YawRate) pushes pilot left (sway cue).
        float fwdSpeed = localVel.Z;
        float pitchRadSec = _pitchRateDeg * AngleMath.DegToRad;
        float yawRadSec = _yawRateDeg * AngleMath.DegToRad;
        localAccel.Y += -pitchRadSec * fwdSpeed * 0.65f;
        localAccel.X += -yawRadSec * fwdSpeed * 0.55f;

        if (boostActive)
            localAccel.Z += spec.BoostAccelMs2 * 0.35f;

        var (pitchDeg, yawDeg, rollDeg) = AngleMath.ExtractSimHubEulerDegrees(_orientation);
        float speedKmh = _worldVelocity.Length() * 3.6f;

        float rpm = 1600f + input.Throttle * 6200f + (boostActive ? 2200f : 0f) + (driftActive ? 700f : 0f);
        rpm = System.Math.Clamp(rpm, 1000f, 10000f);

        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.HotasFlightModel,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            StatusMessage = input.HasActiveDevice
                ? $"HOTAS Active ({input.ActiveDeviceName})"
                : "Flight Model Active (Keyboard / Standby)",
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
            Throttle = input.Throttle,
            BoostActive = boostActive,
            DriftActive = driftActive,
            WeaponsFiring = input.PrimaryFireHeld || input.AuxFireHeld,
            BoostLevel = _boostCharge,
            EngineRpm = rpm,
            EngineMaxRpm = 10000f,
            Gear = boostActive ? "2" : "1",
            VehicleName = spec.Name,
            VehicleId = spec.VehicleId
        };
    }

    public void Dispose()
    {
    }
}
