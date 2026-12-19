using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Built-in Starfighter Test Telemetry Generator so users can verify SimHub Motion,
/// Wind Sim, and ShakeIt Bass Shaker profiles safely before launching the game.
/// </summary>
public sealed class SimulatorTelemetrySource : ITelemetrySource
{
    private double _t;
    private double _posN;
    private double _posE;
    private double _posU = 500.0;

    public TelemetrySourceMode Mode => TelemetrySourceMode.TestSimulator;
    public string DisplayName => "Built-in Flight Test Simulator";

    public SimulatorManeuver ActiveManeuver { get; set; } = SimulatorManeuver.DogfightOrbit;

    // Manual override sliders (active when ActiveManeuver == ManualSliders)
    public float ManualPitchDeg { get; set; }
    public float ManualRollDeg { get; set; }
    public float ManualYawDeg { get; set; }
    public float ManualSurgeG { get; set; }
    public float ManualSwayG { get; set; }
    public float ManualHeaveG { get; set; }
    public float ManualThrottle { get; set; } = 0.5f;
    public bool ManualBoost { get; set; }
    public bool ManualWeapons { get; set; }

    public void Start()
    {
        _t = 0;
    }

    public void Stop()
    {
    }

    public TelemetryFrame Sample(float dt)
    {
        dt = System.Math.Clamp(dt, 0.001f, 0.1f);
        _t += dt;
        float t = (float)_t;

        float pitch = 0f, roll = 0f, yaw = 0f;
        float pitchRate = 0f, rollRate = 0f, yawRate = 0f;
        float surgeMs2 = 0f, swayMs2 = 0f, heaveMs2 = 0f;
        float speedKmh = 160f, throttle = 0.65f, boostLevel = 0.7f;
        bool boost = false, drift = false, weapons = false;

        switch (ActiveManeuver)
        {
            case SimulatorManeuver.DogfightOrbit:
                pitch = 18f * MathF.Sin(t * 0.75f);
                pitchRate = 18f * 0.75f * MathF.Cos(t * 0.75f);
                roll = 42f * MathF.Sin(t * 0.55f);
                rollRate = 42f * 0.55f * MathF.Cos(t * 0.55f);
                yaw = AngleMath.Wrap360(t * 28f);
                yawRate = 28f;
                surgeMs2 = 6.5f * MathF.Sin(t * 0.9f);
                swayMs2 = 7.5f * MathF.Sin(t * 0.55f);
                heaveMs2 = 9.0f * MathF.Cos(t * 0.75f);
                throttle = 0.65f + 0.25f * MathF.Sin(t * 0.9f);
                speedKmh = 135f + 55f * throttle;
                weapons = (t % 4.0f) > 3.1f;
                break;

            case SimulatorManeuver.BarrelRoll:
                roll = AngleMath.Wrap180(t * 140f);
                rollRate = 140f;
                pitch = 10f * MathF.Sin(t * 1.2f);
                pitchRate = 12f * MathF.Cos(t * 1.2f);
                yaw = AngleMath.Wrap360(t * 15f);
                yawRate = 15f;
                heaveMs2 = 12f * MathF.Sin(t * 1.2f);
                swayMs2 = 6f * MathF.Cos(t * 2.4f);
                surgeMs2 = 3.5f;
                throttle = 0.8f;
                speedKmh = 210f;
                break;

            case SimulatorManeuver.BoostAndDrift:
                float cycle = t % 6.0f;
                boost = cycle < 2.2f;
                drift = cycle >= 2.2f && cycle < 4.2f;
                surgeMs2 = boost ? 22f : (drift ? -12f : 2f);
                swayMs2 = drift ? 16f * MathF.Sin((cycle - 2.2f) * MathF.PI) : 0f;
                heaveMs2 = boost ? 3.5f : 0f;
                roll = drift ? 35f * MathF.Sin((cycle - 2.2f) * MathF.PI) : 6f * MathF.Sin(t);
                yawRate = drift ? 95f : 10f;
                yaw = AngleMath.Wrap360(t * 35f);
                pitch = boost ? -8f : 4f * MathF.Sin(t);
                throttle = boost ? 1.0f : (drift ? 0.35f : 0.6f);
                boostLevel = boost ? MathF.Max(0f, 1f - cycle / 2.2f) : MathF.Min(1f, (cycle - 2.2f) / 3.8f);
                speedKmh = boost ? 285f : (drift ? 195f : 155f);
                break;

            case SimulatorManeuver.WeaponRun:
                pitch = 12f * MathF.Sin(t * 1.1f);
                roll = 20f * MathF.Sin(t * 0.8f);
                yaw = AngleMath.Wrap360(t * 12f);
                yawRate = 12f;
                weapons = (t % 2.0f) < 1.1f;
                surgeMs2 = weapons ? -2.2f : 4.5f;
                heaveMs2 = 5f * MathF.Cos(t * 1.1f);
                swayMs2 = 4f * MathF.Sin(t * 0.8f);
                throttle = 0.72f;
                speedKmh = 185f;
                break;

            case SimulatorManeuver.ManualSliders:
                pitch = ManualPitchDeg;
                roll = ManualRollDeg;
                yaw = AngleMath.Wrap360(ManualYawDeg);
                surgeMs2 = ManualSurgeG * 9.80665f;
                swayMs2 = ManualSwayG * 9.80665f;
                heaveMs2 = ManualHeaveG * 9.80665f;
                throttle = System.Math.Clamp(ManualThrottle, 0f, 1f);
                boost = ManualBoost;
                boostLevel = boost ? 1f : 0.5f;
                weapons = ManualWeapons;
                speedKmh = throttle * 220f + (boost ? 90f : 0f);
                break;
        }

        float fwdMps = speedKmh / 3.6f;
        float yawRad = yaw * AngleMath.DegToRad;
        _posN += MathF.Cos(yawRad) * fwdMps * dt;
        _posE += MathF.Sin(yawRad) * fwdMps * dt;

        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.TestSimulator,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            StatusMessage = $"Simulator: {ActiveManeuver}",
            YawDegrees = yaw,
            PitchDegrees = pitch,
            RollDegrees = roll,
            YawRateDegPerSec = yawRate,
            PitchRateDegPerSec = pitchRate,
            RollRateDegPerSec = rollRate,
            LocalSurgeMs2 = surgeMs2,
            LocalSwayMs2 = swayMs2,
            LocalHeaveMs2 = heaveMs2,
            LocalVelocityForwardMps = fwdMps,
            LocalVelocityLateralMps = drift ? fwdMps * 0.35f : 0f,
            LocalVelocityUpMps = 0f,
            PositionNorth = _posN,
            PositionEast = _posE,
            PositionUp = _posU,
            SpeedKmh = speedKmh,
            Throttle = throttle,
            BoostActive = boost,
            DriftActive = drift,
            WeaponsFiring = weapons,
            BoostLevel = boostLevel,
            EngineRpm = 1800f + throttle * 6200f + (boost ? 2000f : 0f),
            EngineMaxRpm = 10000f,
            Gear = boost ? "2" : "1",
            VehicleName = "T-65B X-Wing (Test Sim)",
            VehicleId = "sws_test_xwing"
        };
    }

    public void Dispose()
    {
    }
}
