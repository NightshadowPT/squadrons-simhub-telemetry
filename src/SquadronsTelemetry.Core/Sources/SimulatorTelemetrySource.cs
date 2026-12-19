using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Built-in Starfighter Test Telemetry Generator with:
/// - Guaranteed dead-flat (0°, 0 G) startup hold + smooth S-curve ramp-in when engaging telemetry
/// - Smooth cosine crossfade whenever switching between maneuvers so the motion rig never jolts
/// </summary>
public sealed class SimulatorTelemetrySource : ITelemetrySource
{
    private const float InitialFlatHoldSeconds = 0.6f;
    private const float RampInSeconds = 1.4f;
    private const float ManeuverCrossfadeSeconds = 0.85f;

    private readonly object _sync = new();
    private SimulatorManeuver _activeManeuver = SimulatorManeuver.DogfightOrbit;

    private double _t;
    private float _flatHoldRemaining = InitialFlatHoldSeconds;
    private double _posN;
    private double _posE;
    private double _posU = 500.0;

    private TelemetryFrame _lastOutput = CreateFlatFrame(SimulatorManeuver.DogfightOrbit);
    private TelemetryFrame? _blendFrom;
    private float _blendElapsed;
    private float _blendDuration;

    public TelemetrySourceMode Mode => TelemetrySourceMode.TestSimulator;
    public string DisplayName => "Built-in Flight Test Simulator";

    public SimulatorManeuver ActiveManeuver
    {
        get
        {
            lock (_sync) return _activeManeuver;
        }
        set
        {
            lock (_sync)
            {
                if (_activeManeuver == value)
                    return;

                // Snapshot current output and smoothly crossfade into the new maneuver starting cleanly at t=0
                _blendFrom = _lastOutput;
                _blendElapsed = 0f;
                _blendDuration = ManeuverCrossfadeSeconds;
                _activeManeuver = value;
                _t = 0.0;
                _flatHoldRemaining = 0f;
            }
        }
    }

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
        ResetToFlat();
    }

    public void Stop()
    {
    }

    /// <summary>
    /// Resets the test simulator to a completely flat, level platform (0° pitch, 0° roll, 0 G)
    /// with a brief flat hold followed by a smooth ramp-in.
    /// </summary>
    public void ResetToFlat()
    {
        lock (_sync)
        {
            _t = 0.0;
            _flatHoldRemaining = InitialFlatHoldSeconds;
            _blendFrom = null;
            _blendElapsed = 0f;
            _blendDuration = 0f;
            _lastOutput = CreateFlatFrame(_activeManeuver);
        }
    }

    public TelemetryFrame Sample(float dt)
    {
        dt = System.Math.Clamp(dt, 0.001f, 0.1f);

        lock (_sync)
        {
            SimulatorManeuver maneuver = _activeManeuver;

            // During initial flat hold (e.g. immediately after engaging UDP), emit strictly flat 0° / 0 G
            if (_flatHoldRemaining > 0f && maneuver != SimulatorManeuver.ManualSliders)
            {
                _flatHoldRemaining = System.Math.Max(0f, _flatHoldRemaining - dt);
                _lastOutput = CreateFlatFrame(maneuver);
                return _lastOutput;
            }

            _t += dt;
            float t = (float)_t;

            // Smoothstep S-curve ramp from 0 -> 1 over RampInSeconds so every maneuver leaves flat smoothly
            float rampLin = System.Math.Clamp(t / RampInSeconds, 0f, 1f);
            float ramp = rampLin * rampLin * (3f - 2f * rampLin);

            TelemetryFrame target = EvaluateManeuver(maneuver, t, ramp, dt);

            // Smooth cosine crossfade when switching between maneuvers to prevent any rig jolt
            if (_blendFrom != null && _blendDuration > 0f)
            {
                _blendElapsed += dt;
                float u = System.Math.Clamp(_blendElapsed / _blendDuration, 0f, 1f);
                float w = 0.5f - 0.5f * MathF.Cos(MathF.PI * u); // C1 smooth cosine blend

                target = LerpFrame(_blendFrom, target, w);
                if (u >= 1f)
                    _blendFrom = null;
            }

            _lastOutput = target;
            return target;
        }
    }

    private TelemetryFrame EvaluateManeuver(SimulatorManeuver maneuver, float t, float ramp, float dt)
    {
        float pitch = 0f, roll = 0f, yaw = 0f;
        float pitchRate = 0f, rollRate = 0f, yawRate = 0f;
        float surgeMs2 = 0f, swayMs2 = 0f, heaveMs2 = 0f;
        float speedKmh = 140f, throttle = 0.5f, boostLevel = 0.7f;
        bool boost = false, drift = false, weapons = false;

        switch (maneuver)
        {
            case SimulatorManeuver.DogfightOrbit:
                // All trig cues start strictly at 0 at t=0 (sin(0)=0) and scale smoothly by ramp
                pitch = 18f * MathF.Sin(t * 0.75f) * ramp;
                pitchRate = 18f * 0.75f * MathF.Cos(t * 0.75f) * ramp;
                roll = 40f * MathF.Sin(t * 0.55f) * ramp;
                rollRate = 40f * 0.55f * MathF.Cos(t * 0.55f) * ramp;
                yaw = AngleMath.Wrap360(t * 28f * ramp);
                yawRate = 28f * ramp;
                surgeMs2 = 6.5f * MathF.Sin(t * 0.9f) * ramp;
                swayMs2 = 7.5f * MathF.Sin(t * 0.55f) * ramp;
                heaveMs2 = 8.0f * MathF.Sin(t * 0.75f) * ramp;
                throttle = 0.5f + 0.25f * MathF.Sin(t * 0.9f) * ramp;
                speedKmh = 135f + 55f * throttle;
                weapons = t > 2.5f && (t % 4.0f) > 3.1f;
                break;

            case SimulatorManeuver.BarrelRoll:
                roll = AngleMath.Wrap180(t * 140f * ramp);
                rollRate = 140f * ramp;
                pitch = 10f * MathF.Sin(t * 1.2f) * ramp;
                pitchRate = 12f * MathF.Cos(t * 1.2f) * ramp;
                yaw = AngleMath.Wrap360(t * 15f * ramp);
                yawRate = 15f * ramp;
                heaveMs2 = 10f * MathF.Sin(t * 1.2f) * ramp;
                swayMs2 = 6f * MathF.Sin(t * 2.4f) * ramp;
                surgeMs2 = 3.5f * ramp;
                throttle = 0.5f + 0.3f * ramp;
                speedKmh = 140f + 70f * ramp;
                break;

            case SimulatorManeuver.BoostAndDrift:
                float cycle = t % 6.0f;
                boost = ramp > 0.5f && cycle < 2.2f;
                drift = ramp > 0.5f && cycle >= 2.2f && cycle < 4.2f;
                float phaseSmooth = boost
                    ? MathF.Sin(MathF.PI * (cycle / 2.2f))
                    : (drift ? MathF.Sin(MathF.PI * ((cycle - 2.2f) / 2.0f)) : 0f);
                surgeMs2 = (boost ? 18f * phaseSmooth : (drift ? -10f * phaseSmooth : 1.5f * MathF.Sin(t))) * ramp;
                swayMs2 = (drift ? 14f * phaseSmooth : 0f) * ramp;
                heaveMs2 = (boost ? 3.0f * phaseSmooth : 0f) * ramp;
                roll = (drift ? 30f * phaseSmooth : 6f * MathF.Sin(t)) * ramp;
                yawRate = (drift ? 85f * phaseSmooth : 10f) * ramp;
                yaw = AngleMath.Wrap360(t * 30f * ramp);
                pitch = (boost ? -8f * phaseSmooth : 4f * MathF.Sin(t)) * ramp;
                throttle = boost ? 1.0f : (drift ? 0.35f : 0.6f);
                boostLevel = boost ? MathF.Max(0f, 1f - cycle / 2.2f) : MathF.Min(1f, (cycle - 2.2f) / 3.8f);
                speedKmh = boost ? 285f : (drift ? 195f : 155f);
                break;

            case SimulatorManeuver.WeaponRun:
                pitch = 12f * MathF.Sin(t * 1.1f) * ramp;
                roll = 20f * MathF.Sin(t * 0.8f) * ramp;
                yaw = AngleMath.Wrap360(t * 12f * ramp);
                yawRate = 12f * ramp;
                weapons = ramp > 0.5f && (t % 2.0f) < 1.1f;
                surgeMs2 = (weapons ? -2.2f : 4.0f) * ramp;
                heaveMs2 = 5f * MathF.Sin(t * 1.1f) * ramp;
                swayMs2 = 4f * MathF.Sin(t * 0.8f) * ramp;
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
            StatusMessage = $"Simulator: {maneuver}",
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

    private static TelemetryFrame CreateFlatFrame(SimulatorManeuver maneuver) => new()
    {
        SourceMode = TelemetrySourceMode.TestSimulator,
        IsSessionRunning = true,
        IsSessionPaused = false,
        IsDataValid = true,
        StatusMessage = $"Simulator: {maneuver} (Leveling flat...)",
        YawDegrees = 0f,
        PitchDegrees = 0f,
        RollDegrees = 0f,
        YawRateDegPerSec = 0f,
        PitchRateDegPerSec = 0f,
        RollRateDegPerSec = 0f,
        LocalSurgeMs2 = 0f,
        LocalSwayMs2 = 0f,
        LocalHeaveMs2 = 0f,
        SpeedKmh = 0f,
        Throttle = 0f,
        BoostLevel = 0.7f,
        EngineRpm = 1800f,
        EngineMaxRpm = 10000f,
        Gear = "1",
        VehicleName = "T-65B X-Wing (Test Sim)",
        VehicleId = "sws_test_xwing"
    };

    private static TelemetryFrame LerpFrame(TelemetryFrame a, TelemetryFrame b, float w)
    {
        static float Lerp(float x, float y, float t) => x + (y - x) * t;
        float yawDelta = AngleMath.ShortestAngleDeltaDeg(b.YawDegrees, a.YawDegrees);
        float rollDelta = AngleMath.ShortestAngleDeltaDeg(b.RollDegrees, a.RollDegrees);

        return b with
        {
            StatusMessage = $"{b.StatusMessage} (Transitioning...)",
            YawDegrees = AngleMath.Wrap360(a.YawDegrees + yawDelta * w),
            PitchDegrees = Lerp(a.PitchDegrees, b.PitchDegrees, w),
            RollDegrees = AngleMath.Wrap180(a.RollDegrees + rollDelta * w),
            YawRateDegPerSec = Lerp(a.YawRateDegPerSec, b.YawRateDegPerSec, w),
            PitchRateDegPerSec = Lerp(a.PitchRateDegPerSec, b.PitchRateDegPerSec, w),
            RollRateDegPerSec = Lerp(a.RollRateDegPerSec, b.RollRateDegPerSec, w),
            LocalSurgeMs2 = Lerp(a.LocalSurgeMs2, b.LocalSurgeMs2, w),
            LocalSwayMs2 = Lerp(a.LocalSwayMs2, b.LocalSwayMs2, w),
            LocalHeaveMs2 = Lerp(a.LocalHeaveMs2, b.LocalHeaveMs2, w),
            LocalVelocityForwardMps = Lerp(a.LocalVelocityForwardMps, b.LocalVelocityForwardMps, w),
            LocalVelocityLateralMps = Lerp(a.LocalVelocityLateralMps, b.LocalVelocityLateralMps, w),
            LocalVelocityUpMps = Lerp(a.LocalVelocityUpMps, b.LocalVelocityUpMps, w),
            SpeedKmh = Lerp(a.SpeedKmh, b.SpeedKmh, w),
            Throttle = Lerp(a.Throttle, b.Throttle, w),
            BoostLevel = Lerp(a.BoostLevel, b.BoostLevel, w),
            EngineRpm = Lerp(a.EngineRpm, b.EngineRpm, w),
            BoostActive = w > 0.6f && b.BoostActive,
            DriftActive = w > 0.6f && b.DriftActive,
            WeaponsFiring = w > 0.6f && b.WeaponsFiring
        };
    }

    public void Dispose()
    {
    }
}
