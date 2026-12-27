namespace SquadronsTelemetry.Core.Models;

public enum GameGenre
{
    SpaceFlight = 0,
    CombatJet = 1,
    ArcadeRacing = 2,
    ArcadeMotorcycle = 3
}

public static class GameGenreExtensions
{
    /// <summary>
    /// Returns true for ground-contact arcade vehicles (cars and motorcycles) that use
    /// speed-proportional road rumble, tire skid/lean, off-road gravel, and real gearbox telemetry.
    /// </summary>
    public static bool IsGroundVehicle(this GameGenre genre) =>
        genre is GameGenre.ArcadeRacing or GameGenre.ArcadeMotorcycle;

    /// <summary>
    /// Returns true for airborne or space flight genres (SpaceFlight and CombatJet) that use
    /// flight-stick recoil, missile launches, afterburner sustain, and aerodynamic/high-G buffet.
    /// </summary>
    public static bool IsFlightGenre(this GameGenre genre) =>
        genre is GameGenre.SpaceFlight or GameGenre.CombatJet;

    public static string ToDisplayName(this GameGenre genre) => genre switch
    {
        GameGenre.SpaceFlight => "SPACE FLIGHT",
        GameGenre.CombatJet => "COMBAT JET",
        GameGenre.ArcadeRacing => "ARCADE RACING",
        GameGenre.ArcadeMotorcycle => "ARCADE MOTORCYCLE",
        _ => "SIMULATION"
    };
}

public enum TelemetrySourceMode : byte
{
    Idle = 0,
    MemoryReader = 1,
    ControllerPhysics = 2,
    TestSimulator = 3,
    MameTcpHook = 4,
    ExternalHookUdp = 5,
    MameHybridRacing = 6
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
/// Supports 6DOF Space Flight, Supersonic Combat Jets, Arcade Racing, and Arcade Motorcycles (including skidding, lean, &amp; ButtKicker haptics).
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
    public float ShiftKickImpulse { get; init; }    // 0..1 gear shift thump impulse for ButtKicker / ShakeIt
    public float HitImpactIntensity { get; init; }  // 0..1 detected incoming hit envelope (Hybrid Audio + Screen)
    public float HitDirectionX { get; init; }       // -1..+1 directional hit kick (+right when hit from left)
    public bool WeaponsFiring { get; init; }
    public bool MissileFired { get; init; }
    public bool IsMissileLaunching { get; init; }
    public float EngineRpm { get; init; }
    public float? SimHubEngineRpm { get; init; }
    public float? SimHubGroundSpeedKmh { get; init; }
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
    public string OutputGateStatus { get; init; } = "Active";
    public bool IsOutputGatedPaused { get; init; }
    public double PacketAgeSeconds { get; init; }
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
    public int ShifterActiveSlot { get; init; }
    public string ShifterDeviceName { get; init; } = string.Empty;
    public string PedalsDeviceName { get; init; } = string.Empty;
}

/// <summary>
/// Single frame snapshot stored in TelemetryEngine's 10-second (1,000-frame) diagnostic trace ring buffer.
/// Captures raw inputs, output gate status, processed Motion/ButtKicker/StickFFB outputs, ActiveEffects,
/// and exact serialized SimHubPacket fields for offline troubleshooting and JSON/CSV export.
/// </summary>
public sealed record DiagnosticTraceEntry
{
    public DateTime TimestampUtc { get; init; }
    public string OutputGateStatus { get; init; } = string.Empty;
    public bool IsOutputGatedPaused { get; init; }
    public TelemetrySourceMode SourceMode { get; init; }
    public GameGenre Genre { get; init; }

    // Raw inputs
    public float RawThrottle { get; init; }
    public float RawPitchDeg { get; init; }
    public float RawRollDeg { get; init; }
    public float RawYawRateDegPerSec { get; init; }
    public bool RawBoostActive { get; init; }
    public bool RawDriftActive { get; init; }
    public bool RawWeaponsFiring { get; init; }
    public bool RawMissileFired { get; init; }
    public float RawEngineRpm { get; init; }

    // Processed Motion Rig outputs
    public float PitchDeg { get; init; }
    public float RollDeg { get; init; }
    public float YawDeg { get; init; }
    public float SurgeG { get; init; }
    public float SwayG { get; init; }
    public float HeaveG { get; init; }
    public bool SafetyLimiterEngaged { get; init; }

    // Processed ButtKicker outputs
    public float SuspVelFL { get; init; }
    public float SuspVelFR { get; init; }
    public float SuspVelRL { get; init; }
    public float SuspVelRR { get; init; }
    public bool AbsPulse { get; init; }
    public float EngineRpm { get; init; }

    // Processed Stick FFB outputs
    public float StickFfbForceX { get; init; }
    public float StickFfbForceY { get; init; }
    public float StickFfbWeaponVibMag { get; init; }
    public float StickFfbWeaponVibFreqHz { get; init; }
    public float StickFfbEngineVibMag { get; init; }
    public float StickFfbEngineVibFreqHz { get; init; }
    public bool StickFfbActive { get; init; }
    public string StickFfbCueSummary { get; init; } = "IDLE";
    public string StickFfbActiveEffects { get; init; } = "None";

    // Active effects bitmask string
    public string ActiveEffects { get; init; } = "None";

    // Serialized SimHubTelemetryPacket fields
    public float PacketEngineRpm { get; init; }
    public float PacketGroundSpeedKmh { get; init; }
    public float PacketSuspVelFL { get; init; }
    public float PacketSuspVelFR { get; init; }
    public float PacketSuspVelRL { get; init; }
    public float PacketSuspVelRR { get; init; }
    public byte PacketAbsActive { get; init; }
    public string PacketGear { get; init; } = "1";
    public byte PacketIsSessionRunning { get; init; }
    public byte PacketIsSessionPaused { get; init; }
}
