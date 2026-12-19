using System.Text.Json;

namespace SquadronsTelemetry.Core.Models;

public enum TelemetrySourceMode : byte
{
    Idle = 0,
    MemoryReader = 1,
    HotasFlightModel = 2,
    TestSimulator = 3
}

public enum SimulatorManeuver
{
    DogfightOrbit = 0,
    BarrelRoll = 1,
    BoostAndDrift = 2,
    WeaponRun = 3,
    ManualSliders = 4
}

/// <summary>
/// Canonical telemetry snapshot captured from any source (memory, HOTAS flight model, or test simulator)
/// in SimHub's coordinate convention.
/// </summary>
public sealed record TelemetryFrame
{
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public TelemetrySourceMode SourceMode { get; init; }
    public bool IsSessionRunning { get; init; }
    public bool IsSessionPaused { get; init; }
    public bool IsDataValid { get; init; }
    public string StatusMessage { get; init; } = "Standby";

    // Attitude (SimHub convention: Pitch +nose down, Roll +tilt right, Yaw +clockwise from North)
    public float YawDegrees { get; init; }
    public float PitchDegrees { get; init; }
    public float RollDegrees { get; init; }

    // Angular velocity (deg/s)
    public float YawRateDegPerSec { get; init; }
    public float PitchRateDegPerSec { get; init; }
    public float RollRateDegPerSec { get; init; }

    // Local linear acceleration (m/s², excluding gravity; +Surge forward, +Sway right, +Heave up)
    public float LocalSurgeMs2 { get; init; }
    public float LocalSwayMs2 { get; init; }
    public float LocalHeaveMs2 { get; init; }

    // Local linear velocity (m/s)
    public float LocalVelocityForwardMps { get; init; }
    public float LocalVelocityLateralMps { get; init; }
    public float LocalVelocityUpMps { get; init; }

    // World position (m)
    public double PositionNorth { get; init; }
    public double PositionEast { get; init; }
    public double PositionUp { get; init; }

    // Speed, throttle, boost, and starfighter state
    public float SpeedKmh { get; init; }
    public float Throttle { get; init; }          // 0..1
    public float BoostLevel { get; init; }        // 0..1
    public bool BoostActive { get; init; }
    public bool DriftActive { get; init; }
    public bool WeaponsFiring { get; init; }
    public float EngineRpm { get; init; }
    public float EngineMaxRpm { get; init; } = 10000f;
    public string Gear { get; init; } = "1";
    public string VehicleName { get; init; } = "T-65B X-Wing";
    public string VehicleId { get; init; } = "sws_starfighter";

    // Haptics / ShakeIt mapped channels
    public bool AbsPulse { get; init; }
    public float SuspVelFL { get; init; }
    public float SuspVelFR { get; init; }
    public float SuspVelRL { get; init; }
    public float SuspVelRR { get; init; }

    // Diagnostics & Safety
    public bool DiscontinuityTriggered { get; init; }
    public bool SafetyLimiterEngaged { get; init; }
    public bool IsEmergencyParked { get; init; }
    public float SurgeG => LocalSurgeMs2 / 9.80665f;
    public float SwayG => LocalSwayMs2 / 9.80665f;
    public float HeaveG => LocalHeaveMs2 / 9.80665f;
}

/// <summary>
/// Normalized controller / HOTAS / keyboard flight inputs fed into the starfighter flight-dynamics model.
/// </summary>
public sealed record FlightControlInput
{
    public float Pitch { get; init; }          // -1 (nose up / pull back) .. +1 (nose down / push forward)
    public float Roll { get; init; }           // -1 (left) .. +1 (right)
    public float Yaw { get; init; }            // -1 (left) .. +1 (right)
    public float Throttle { get; init; } = 0.5f; // 0..1
    public bool BoostHeld { get; init; }
    public bool DriftHeld { get; init; }
    public bool PrimaryFireHeld { get; init; }
    public bool AuxFireHeld { get; init; }
    public string ActiveDeviceName { get; init; } = "None";
    public bool HasActiveDevice { get; init; }
}
