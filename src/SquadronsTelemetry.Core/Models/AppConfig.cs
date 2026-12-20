using System.Globalization;
using System.Text.Json;

namespace SquadronsTelemetry.Core.Models;

public enum TransformMatrixLayout
{
    Auto = 0,
    RowTranslation4x4 = 1,     // Frostbite / DirectX (STAR WARS: Squadrons) — translation at f[12..14]
    ColumnTranslation4x4 = 2   // Ogre3D (Rebel Galaxy Outlaw) — translation at f[3], f[7], f[11]
}

/// <summary>
/// Configurable memory pointer chain & auto-detect profile for locating the player ship's 4x4 transform matrix
/// in supported offline/single-player titles (STAR WARS: Squadrons, Rebel Galaxy Outlaw, etc.).
/// </summary>
public sealed class PointerChainProfile
{
    public string Name { get; set; } = "Steam (Community Classic)";
    public string ProcessName { get; set; } = "starwarssquadrons";
    public string BaseOffsetHex { get; set; } = "0x03E9FA18";
    public string PointerOffsetsHex { get; set; } = "0x40, 0xC0, 0x88, 0x68, 0x3E0";

    /// <summary>
    /// Optional direct runtime address discovered via the Hands-Free Auto-Detector or 4x4 Matrix Scanner.
    /// When non-zero, overrides the static pointer chain until reset.
    /// </summary>
    public string DirectMatrixAddressHex { get; set; } = string.Empty;

    public TransformMatrixLayout MatrixLayout { get; set; } = TransformMatrixLayout.Auto;
    public bool SwapFrostbiteXZAxes { get; set; } = true;
    public bool InvertPitch { get; set; } = false;
    public bool InvertRoll { get; set; } = false;
    public bool InvertYaw { get; set; } = false;
    public bool PlayAutoDetectChime { get; set; } = true;

    public static long ParseHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return 0;

        string cleaned = hex.Trim();
        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[2..];

        return long.TryParse(cleaned, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long val)
            ? val
            : 0;
    }

    public long[] ParseOffsets()
    {
        if (string.IsNullOrWhiteSpace(PointerOffsetsHex))
            return Array.Empty<long>();

        var parts = PointerOffsetsHex.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new long[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            result[i] = ParseHex(parts[i]);
        }
        return result;
    }
}

public enum FlightRumbleGateMode
{
    GameFocusedAndActive = 0, // Game focused + Throttle > 10% or stick active (silent in stations/menus/desktop)
    GameFocusedOnly = 1,      // Game focused (even at 0% throttle)
    AlwaysWhenEngaged = 2     // Always active whenever UDP output is engaged
}

public sealed class MotionTuningSettings
{
    // Safe yet responsive defaults: 50% gain, 2.0G max, 25° max tilt, snappy 16 Hz filter & 135°/s slew cap.
    public float MasterGain { get; set; } = 0.50f;
    public float PitchGain { get; set; } = 1.0f;
    public float RollGain { get; set; } = 1.0f;
    public float YawGain { get; set; } = 1.0f;
    public float SurgeGain { get; set; } = 1.0f;
    public float SwayGain { get; set; } = 1.0f;
    public float HeaveGain { get; set; } = 1.0f;

    /// <summary>
    /// Low-pass filter cutoff frequency in Hz (higher = lower lag &amp; snappier, lower = smoother).
    /// </summary>
    public float SmoothingHz { get; set; } = 16.0f;

    /// <summary>
    /// Optional high-pass washout cutoff frequency in Hz for continuous angles (0 = hold tilt cleanly while stick is held).
    /// </summary>
    public float AngleWashoutHz { get; set; } = 0.0f;

    /// <summary>
    /// Smoothly folds 360-degree space barrel rolls via sin(roll) to eliminate violent +/-180 deg wrap snaps
    /// (automatically bypassed in Direct Stick Cueing where roll is already bounded linearly).
    /// </summary>
    public bool UseSpaceRollFolding { get; set; } = true;

    /// <summary>
    /// Soft maximum pitch angle sent to SimHub (degrees). Uses smooth tanh knee to avoid hard end-stop hits.
    /// </summary>
    public float MaxPitchAngleDeg { get; set; } = 25.0f;

    /// <summary>
    /// Soft maximum roll angle sent to SimHub (degrees).
    /// </summary>
    public float MaxRollAngleDeg { get; set; } = 25.0f;

    /// <summary>
    /// Maximum allowed angular rate sent to SimHub (deg/s).
    /// </summary>
    public float MaxAngularRateDegPerSec { get; set; } = 160.0f;

    /// <summary>
    /// Slew-rate limit on pitch and roll output (deg/s) so memory glitches or sudden steps can never jerk the rig.
    /// </summary>
    public float MaxAngleSlewDegPerSec { get; set; } = 135.0f;

    /// <summary>
    /// Safety clamp on linear acceleration sent to SimHub (in G).
    /// </summary>
    public float MaxGForceClamp { get; set; } = 2.0f;

    /// <summary>
    /// Slew-rate limit on linear G-force output (G/s) preventing abrupt impact spikes.
    /// </summary>
    public float MaxAccelSlewGPerSec { get; set; } = 9.0f;

    /// <summary>
    /// Smooth fade-in duration (seconds) when engaging output or switching telemetry sources.
    /// </summary>
    public float SoftStartSeconds { get; set; } = 1.2f;

    /// <summary>
    /// Teleport / menu-transition spike guard threshold (meters per frame).
    /// </summary>
    public float PositionSpikeThresholdMeters { get; set; } = 35.0f;

    // Cockpit haptics / ButtKicker / ShakeIt toggles and gains
    public bool EnableEngineRpmVibration { get; set; } = true;
    public bool EnableBoostGearKick { get; set; } = true;
    public bool EnableWeaponAbsHaptics { get; set; } = true;
    public bool EnableSuspensionHaptics { get; set; } = true;
    public bool EnableSpeedRoadRumble { get; set; } = true;
    public float HapticsStrength { get; set; } = 0.75f;
    public float RoadRumbleStrength { get; set; } = 0.70f;
    public float SkidMotionStrength { get; set; } = 1.0f;

    // Ambient low flight rumble (ButtKicker + subtle rig micro-vibration) & weapon/missile kicks
    public bool EnableFlightAmbientRumble { get; set; } = true;
    public FlightRumbleGateMode FlightRumbleGate { get; set; } = FlightRumbleGateMode.GameFocusedAndActive;
    public float FlightRumbleButtKickerStrength { get; set; } = 0.35f;
    public float FlightRumbleMotionStrength { get; set; } = 0.25f;
    public float WeaponRecoilMotionStrength { get; set; } = 0.60f;
    public float MissileLaunchStrength { get; set; } = 1.0f;
}

public sealed class HotasBindingSettings
{
    public int JoystickIndex { get; set; } = 0;
    public bool UseXInputGamepad { get; set; } = true;
    public bool UseKeyboardFallback { get; set; } = true;

    /// <summary>
    /// When true (Recommended), holding the flight stick holds a clean proportional pitch/roll tilt
    /// with zero 90°/180° gimbal flips or roll reversals.
    /// </summary>
    public bool UseDirectStickCueing { get; set; } = true;

    /// <summary>
    /// Stick response snappiness in Direct Stick Cueing mode (0.2 = silky smooth, 1.0 = snappy).
    /// </summary>
    public float StickResponsiveness { get; set; } = 0.85f;

    /// <summary>
    /// 2nd-order rotational ship inertia (0.0 = instant arcade, 0.55 = Rebel Galaxy Outlaw thruster mass/momentum, 1.0 = heavy freighter).
    /// Makes the ship take a brief realistic moment to start turning, accelerate in the stick direction, and smoothly counter-thrust when reversing direction.
    /// </summary>
    public float ShipInertia { get; set; } = 0.55f;

    // Axis slots: 0=X, 1=Y, 2=Z, 3=R(Rz), 4=U, 5=V
    public int PitchAxis { get; set; } = 1;
    public int RollAxis { get; set; } = 0;       // Also Steering Wheel axis in ArcadeRacing
    public int YawAxis { get; set; } = 3;
    public int ThrottleAxis { get; set; } = 2;   // Also Gas Pedal in ArcadeRacing
    public int BrakeAxis { get; set; } = 4;      // Brake Pedal in ArcadeRacing (or -1 if none)

    public bool InvertPitchAxis { get; set; } = false;
    public bool InvertRollAxis { get; set; } = false;
    public bool InvertYawAxis { get; set; } = false;
    public bool InvertThrottleAxis { get; set; } = true;
    public bool InvertBrakeAxis { get; set; } = false;

    public float Deadzone { get; set; } = 0.05f;

    // 1-based joystick button indices (0 = disabled)
    public int PrimaryFireButton { get; set; } = 1; // Or Shift Up in Racing
    public int BoostButton { get; set; } = 2;       // Or Nitro / Turbo
    public int DriftButton { get; set; } = 3;       // Or High Gear / Handbrake
    public int AuxFireButton { get; set; } = 4;     // Or Shift Down in Racing

    public string ShipPresetName { get; set; } = "T-65B X-Wing";
}

public sealed class HookSettings
{
    public int MameTcpPort { get; set; } = 20790;
    public int ExternalUdpPort { get; set; } = 20791;
    public string MameInstallPath { get; set; } = @"C:\MAME";
}

public sealed class SimHubOutputSettings
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 20780;
    public int TargetHz { get; set; } = 100;

    /// <summary>
    /// Defaults to false (Safe Standby) on first launch so the motion rig never moves unexpectedly on startup.
    /// </summary>
    public bool OutputEnabled { get; set; } = false;

    /// <summary>
    /// Loaded automatically from StarWarsSquadrons.simdef after running Sync with SimHub,
    /// or entered manually from SimHub's External Sim Editor.
    /// </summary>
    public uint GameSignature { get; set; } = 0;
    public uint TelemetrySignature { get; set; } = 0;
    public ushort LayoutMajorVersion { get; set; } = 1;
    public ushort LayoutMinorVersion { get; set; } = 0;

    public string SimHubInstallPath { get; set; } = @"C:\Program Files (x86)\SimHub";
    public string DefinitionFilePath { get; set; } = string.Empty;
}

public sealed class AppConfig
{
    public string ActiveGameId { get; set; } = "sw_squadrons";
    public TelemetrySourceMode ActiveSource { get; set; } = TelemetrySourceMode.ControllerPhysics;
    public Dictionary<string, TelemetrySourceMode> PerGameConnectionModes { get; set; } = new();
    public SimHubOutputSettings SimHub { get; set; } = new();
    public MotionTuningSettings Tuning { get; set; } = new();
    public PointerChainProfile MemoryProfile { get; set; } = new();
    public HotasBindingSettings Hotas { get; set; } = new();
    public HookSettings Hooks { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static AppConfig Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
            }
        }
        catch
        {
            // Fall back to defaults on corrupted config
        }
        return new AppConfig();
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(path, json);
    }
}
