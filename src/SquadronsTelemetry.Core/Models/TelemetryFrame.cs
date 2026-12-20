namespace SquadronsTelemetry.Core.Models;

public enum GameGenre
{
    SpaceFlight = 0,
    CombatJet = 1,
    ArcadeRacing = 2
}

public enum TelemetrySourceMode : byte
{
    Idle = 0,
    MemoryReader = 1,
    ControllerPhysics = 2,
    TestSimulator = 3,
    MameTcpHook = 4,
    ExternalHookUdp = 5
}

public enum SimulatorManeuver
{
    DogfightOrbit = 0,
    BarrelRoll = 1,
    BoostAndDrift = 2,
    WeaponRun = 3,
    ArcadeCircuit = 4,
    HighSpeedSkid = 5,
    OffRoadRumble = 6,
    ManualSliders = 7
}

/// <summary>
/// Canonical telemetry snapshot captured from any game hook or physics model in SimHub's coordinate convention.
/// Supports 6DOF Space Flight, Supersonic Combat Jets, and Arcade Racing (including skidding & ButtKicker haptics).
/// </summary>
public sealed record TelemetryFrame
{
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public TelemetrySourceMode SourceMode { get; init; }
    public GameGenre Genre { get; init; } = GameGenre.SpaceFlight;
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

    // Speed, throttle, boost, skid/drift, off-road, and vehicle identity
    public float SpeedKmh { get; init; }
    public float Throttle { get; init; }            // 0..1
    public float Brake { get; init; }               // 0..1
    public float BoostLevel { get; init; }          // 0..1 (or SkidIntensity in ArcadeRacing)
    public bool BoostActive { get; init; }          // Boost / Afterburner / Nitro
    public bool DriftActive { get; init; }          // Space Drift / Car Skidding
    public float SkidIntensity { get; init; }       // 0..1 lateral tire slip / skid intensity
    public float OffRoadIntensity { get; init; }    // 0..1 off-road gravel / curb / stall buffet
    public float CrashImpact { get; init; }         // 0..1 collision / hit impulse
    public float HitImpactIntensity { get; init; }  // 0..1 detected incoming hit envelope (Hybrid Audio + Screen)
    public float HitDirectionX { get; init; }       // -1..+1 directional hit kick (+right when hit from left)
    public bool WeaponsFiring { get; init; }
    public bool MissileFired { get; init; }
    public bool IsMissileLaunching { get; init; }
    public float EngineRpm { get; init; }
    public float? SimHubEngineRpm { get; init; }
    public float EngineMaxRpm { get; init; } = 10000f;
    public string Gear { get; init; } = "1";
    public string VehicleName { get; init; } = "T-65B X-Wing";
    public string VehicleId { get; init; } = "sws_xwing";

    // Haptics / ShakeIt / ButtKicker mapped channels
    public bool AbsPulse { get; init; }
    public float SuspVelFL { get; init; }
    public float SuspVelFR { get; init; }
    public float SuspVelRL { get; init; }
    public float SuspVelRR { get; init; }

    // Diagnostics & Safety
    public bool DirectStickAngles { get; init; }
    public bool IsFlightRumbleActive { get; init; }
    public ActiveOutputEffects ActiveEffects { get; init; }
    public bool DiscontinuityTriggered { get; init; }
    public bool SafetyLimiterEngaged { get; init; }
    public bool IsEmergencyParked { get; init; }
    public float SurgeG => LocalSurgeMs2 / 9.80665f;
    public float SwayG => LocalSwayMs2 / 9.80665f;
    public float HeaveG => LocalHeaveMs2 / 9.80665f;
}

/// <summary>
/// Per-device bitmask indicating which Motion Rig and ButtKicker / ShakeIt effects are actively firing right now.
/// </summary>
[Flags]
public enum ActiveOutputEffects : uint
{
    None = 0,

    // Section 1: Motion Rig
    MotionEngineRumble     = 1u << 0,
    MotionGunRecoil        = 1u << 1,
    MotionMissileKick      = 1u << 2,
    MotionBoostKick        = 1u << 3,
    MotionDriftSkidBuffet  = 1u << 4,
    MotionHitImpact        = 1u << 5,
    MotionBoostSustain     = 1u << 6,

    // Section 3: ButtKicker / ShakeIt Haptics
    ButtKickerEngineHum      = 1u << 10,
    ButtKickerGunShaker      = 1u << 11,
    ButtKickerMissileShaker  = 1u << 12,
    ButtKickerBoostShaker    = 1u << 13,
    ButtKickerDriftSkid      = 1u << 14,
    ButtKickerHitImpact      = 1u << 15,
    ButtKickerEngineRpm      = 1u << 16,
    ButtKickerRoadRumble     = 1u << 17,
    ButtKickerOffRoadCrash   = 1u << 18,
    ButtKickerBoostSustain   = 1u << 19
}

/// <summary>
/// Normalized hardware inputs (HOTAS, joystick, steering wheel/pedals, XInput gamepad, keyboard)
/// fed into either the 6DOF Flight Model or Arcade Racing Physics Model.
/// </summary>
public sealed record FlightControlInput
{
    public float Pitch { get; init; }          // Flight: -1 (nose up) .. +1 (nose down) | Racing: brake (-1) / gas (+1) fallback
    public float Roll { get; init; }           // Flight: -1 (left) .. +1 (right) | Racing: steering wheel -1 (left) .. +1 (right)
    public float Yaw { get; init; }            // Flight: rudder -1..+1
    public float Throttle { get; init; } = 0.0f; // 0..1 (Gas pedal / Flight throttle)
    public float Brake { get; init; } = 0.0f;    // 0..1 (Brake pedal / Airbrake)
    public bool BoostHeld { get; init; }         // Boost / Afterburner / Nitro
    public bool DriftHeld { get; init; }         // Space Drift / Handbrake / High Gear toggle
    public bool PrimaryFireHeld { get; init; }   // Primary weapon / Shift Up
    public bool AuxFireHeld { get; init; }       // Aux weapon / Shift Down
    public string PressedButtonsText { get; init; } = "None";
    public string ActiveDeviceName { get; init; } = "None";
    public bool HasActiveDevice { get; init; }
}
