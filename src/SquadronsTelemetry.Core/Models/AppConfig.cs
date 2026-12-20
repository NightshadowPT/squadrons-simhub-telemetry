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

public sealed class MotionTuningSettings : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    // Safe yet responsive defaults: 50% gain, 2.0G max, 25° max tilt, snappy 16 Hz filter & 135°/s slew cap.
    private float _masterGain = 0.50f;
    private float _pitchGain = 1.0f;
    private float _rollGain = 1.0f;
    private float _yawGain = 1.0f;
    private float _surgeGain = 1.0f;
    private float _swayGain = 1.0f;
    private float _heaveGain = 1.0f;
    private float _smoothingHz = 16.0f;
    private float _angleWashoutHz = 0.0f;
    private bool _useSpaceRollFolding = true;
    private float _maxPitchAngleDeg = 25.0f;
    private float _maxRollAngleDeg = 25.0f;
    private float _maxAngularRateDegPerSec = 160.0f;
    private float _maxAngleSlewDegPerSec = 135.0f;
    private float _maxGForceClamp = 2.0f;
    private float _maxAccelSlewGPerSec = 9.0f;
    private float _softStartSeconds = 1.2f;
    private float _positionSpikeThresholdMeters = 35.0f;

    // Cockpit haptics / ButtKicker / ShakeIt toggles and gains (non-motion effects)
    private bool _enableEngineRpmVibration = true;
    private bool _enableBoostGearKick = true;
    private bool _enableWeaponAbsHaptics = true;
    private bool _enableSuspensionHaptics = true;
    private bool _enableSpeedRoadRumble = true;
    private float _hapticsStrength = 0.75f;
    private float _engineRpmIntensity = 1.0f;
    private float _weaponShakerIntensity = 1.0f;
    private float _missileShakerIntensity = 1.0f;
    private float _boostShakerIntensity = 1.0f;
    private float _boostSustainShakerIntensity = 0.80f;
    private float _driftBuffetShakerIntensity = 1.0f;
    private float _offRoadAndCrashShakerIntensity = 1.0f;
    private float _roadRumbleStrength = 0.70f;
    private float _skidMotionStrength = 1.0f;

    // Motion rig per-effect strengths (0.00x = OFF on Motion Rig only)
    private float _engineRpmMotionStrength = 0.45f;
    private float _weaponRecoilMotionStrength = 0.60f;
    private float _missileLaunchStrength = 1.0f;
    private float _boostMotionStrength = 0.60f;
    private float _boostSustainMotionStrength = 0.60f;

    // Legacy properties retained for backward-compatible JSON deserialization
    private bool _enableFlightAmbientRumble = false;
    private FlightRumbleGateMode _flightRumbleGate = FlightRumbleGateMode.AlwaysWhenEngaged;
    private float _flightRumbleButtKickerStrength = 0.0f;
    private float _flightRumbleMotionStrength = 0.25f;

    public float MasterGain { get => _masterGain; set => SetField(ref _masterGain, value); }
    public float PitchGain { get => _pitchGain; set => SetField(ref _pitchGain, value); }
    public float RollGain { get => _rollGain; set => SetField(ref _rollGain, value); }
    public float YawGain { get => _yawGain; set => SetField(ref _yawGain, value); }
    public float SurgeGain { get => _surgeGain; set => SetField(ref _surgeGain, value); }
    public float SwayGain { get => _swayGain; set => SetField(ref _swayGain, value); }
    public float HeaveGain { get => _heaveGain; set => SetField(ref _heaveGain, value); }

    /// <summary>
    /// Low-pass filter cutoff frequency in Hz (higher = lower lag &amp; snappier, lower = smoother).
    /// </summary>
    public float SmoothingHz { get => _smoothingHz; set => SetField(ref _smoothingHz, value); }

    /// <summary>
    /// Optional high-pass washout cutoff frequency in Hz for continuous angles (0 = hold tilt cleanly while stick is held).
    /// </summary>
    public float AngleWashoutHz { get => _angleWashoutHz; set => SetField(ref _angleWashoutHz, value); }

    /// <summary>
    /// Smoothly folds 360-degree space barrel rolls via sin(roll) to eliminate violent +/-180 deg wrap snaps
    /// (automatically bypassed in Direct Stick Cueing where roll is already bounded linearly).
    /// </summary>
    public bool UseSpaceRollFolding { get => _useSpaceRollFolding; set => SetField(ref _useSpaceRollFolding, value); }

    /// <summary>
    /// Soft maximum pitch angle sent to SimHub (degrees). Uses smooth tanh knee to avoid hard end-stop hits.
    /// </summary>
    public float MaxPitchAngleDeg { get => _maxPitchAngleDeg; set => SetField(ref _maxPitchAngleDeg, value); }

    /// <summary>
    /// Soft maximum roll angle sent to SimHub (degrees).
    /// </summary>
    public float MaxRollAngleDeg { get => _maxRollAngleDeg; set => SetField(ref _maxRollAngleDeg, value); }

    /// <summary>
    /// Maximum allowed angular rate sent to SimHub (deg/s).
    /// </summary>
    public float MaxAngularRateDegPerSec { get => _maxAngularRateDegPerSec; set => SetField(ref _maxAngularRateDegPerSec, value); }

    /// <summary>
    /// Slew-rate limit on pitch and roll output (deg/s) so memory glitches or sudden steps can never jerk the rig.
    /// </summary>
    public float MaxAngleSlewDegPerSec { get => _maxAngleSlewDegPerSec; set => SetField(ref _maxAngleSlewDegPerSec, value); }

    /// <summary>
    /// Safety clamp on linear acceleration sent to SimHub (in G).
    /// </summary>
    public float MaxGForceClamp { get => _maxGForceClamp; set => SetField(ref _maxGForceClamp, value); }

    /// <summary>
    /// Slew-rate limit on linear G-force output (G/s) preventing abrupt impact spikes.
    /// </summary>
    public float MaxAccelSlewGPerSec { get => _maxAccelSlewGPerSec; set => SetField(ref _maxAccelSlewGPerSec, value); }

    /// <summary>
    /// Smooth fade-in duration (seconds) when engaging output or switching telemetry sources.
    /// </summary>
    public float SoftStartSeconds { get => _softStartSeconds; set => SetField(ref _softStartSeconds, value); }

    /// <summary>
    /// Teleport / menu-transition spike guard threshold (meters per frame).
    /// </summary>
    public float PositionSpikeThresholdMeters { get => _positionSpikeThresholdMeters; set => SetField(ref _positionSpikeThresholdMeters, value); }

    public bool EnableEngineRpmVibration { get => _enableEngineRpmVibration; set => SetField(ref _enableEngineRpmVibration, value); }
    public bool EnableBoostGearKick { get => _enableBoostGearKick; set => SetField(ref _enableBoostGearKick, value); }
    public bool EnableWeaponAbsHaptics { get => _enableWeaponAbsHaptics; set => SetField(ref _enableWeaponAbsHaptics, value); }
    public bool EnableSuspensionHaptics { get => _enableSuspensionHaptics; set => SetField(ref _enableSuspensionHaptics, value); }
    public bool EnableSpeedRoadRumble { get => _enableSpeedRoadRumble; set => SetField(ref _enableSpeedRoadRumble, value); }
    public float HapticsStrength { get => _hapticsStrength; set => SetField(ref _hapticsStrength, value); }
    public float EngineRpmIntensity { get => _engineRpmIntensity; set => SetField(ref _engineRpmIntensity, value); }
    public float WeaponShakerIntensity { get => _weaponShakerIntensity; set => SetField(ref _weaponShakerIntensity, value); }
    public float MissileShakerIntensity { get => _missileShakerIntensity; set => SetField(ref _missileShakerIntensity, value); }
    public float BoostShakerIntensity { get => _boostShakerIntensity; set => SetField(ref _boostShakerIntensity, value); }
    public float BoostSustainShakerIntensity { get => _boostSustainShakerIntensity; set => SetField(ref _boostSustainShakerIntensity, value); }
    public float DriftBuffetShakerIntensity { get => _driftBuffetShakerIntensity; set => SetField(ref _driftBuffetShakerIntensity, value); }
    public float OffRoadAndCrashShakerIntensity { get => _offRoadAndCrashShakerIntensity; set => SetField(ref _offRoadAndCrashShakerIntensity, value); }
    public float RoadRumbleStrength { get => _roadRumbleStrength; set => SetField(ref _roadRumbleStrength, value); }
    public float SkidMotionStrength { get => _skidMotionStrength; set => SetField(ref _skidMotionStrength, value); }

    public float EngineRpmMotionStrength { get => _engineRpmMotionStrength; set => SetField(ref _engineRpmMotionStrength, value); }
    public float WeaponRecoilMotionStrength { get => _weaponRecoilMotionStrength; set => SetField(ref _weaponRecoilMotionStrength, value); }
    public float MissileLaunchStrength { get => _missileLaunchStrength; set => SetField(ref _missileLaunchStrength, value); }
    public float BoostMotionStrength { get => _boostMotionStrength; set => SetField(ref _boostMotionStrength, value); }
    public float BoostSustainMotionStrength { get => _boostSustainMotionStrength; set => SetField(ref _boostSustainMotionStrength, value); }

    public bool EnableFlightAmbientRumble { get => _enableFlightAmbientRumble; set => SetField(ref _enableFlightAmbientRumble, value); }
    public FlightRumbleGateMode FlightRumbleGate { get => _flightRumbleGate; set => SetField(ref _flightRumbleGate, value); }
    public float FlightRumbleButtKickerStrength { get => _flightRumbleButtKickerStrength; set => SetField(ref _flightRumbleButtKickerStrength, value); }
    public float FlightRumbleMotionStrength { get => _flightRumbleMotionStrength; set => SetField(ref _flightRumbleMotionStrength, value); }

    private void SetField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
    }
}

public sealed class HotasBindingSettings : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private int _joystickIndex;
    private bool _useXInputGamepad = true;
    private bool _useKeyboardFallback = true;
    private bool _useDirectStickCueing = true;
    private float _stickResponsiveness = 0.85f;
    private float _shipInertia = 0.55f;

    // Axis slots: 0=X, 1=Y, 2=Z, 3=R(Rz), 4=U, 5=V
    private int _pitchAxis = 1;
    private int _rollAxis = 0;       // Also Steering Wheel axis in ArcadeRacing
    private int _yawAxis = 3;
    private int _throttleAxis = 2;   // Also Gas Pedal in ArcadeRacing
    private int _brakeAxis = 4;      // Brake Pedal in ArcadeRacing (or -1 if none)

    private bool _invertPitchAxis;
    private bool _invertRollAxis;
    private bool _invertYawAxis;
    private bool _invertThrottleAxis = true;
    private bool _invertBrakeAxis;

    private float _deadzone = 0.05f;

    // 1-based button indices (0 = disabled; 1..128 = controller buttons; 129..144 = POV Hats 1..4 Up/Right/Down/Left)
    private int _primaryFireButton = 1; // Or Shift Up in Racing
    private int _boostButton = 2;       // Or Nitro / Turbo
    private int _driftButton = 3;       // Or High Gear / Handbrake
    private int _auxFireButton = 4;     // Missiles / Fire 2 (or Shift Down in Racing)

    // Optional WinMM joystick index override per action (-1 = use primary JoystickIndex, 0..15 = specific device)
    private int _primaryFireJoystickIndex = -1;
    private int _boostJoystickIndex = -1;
    private int _driftJoystickIndex = -1;
    private int _auxFireJoystickIndex = -1;

    // Optional DirectInput8 separate throttle device (e.g. VKB STECS throttle paired with MOZA AB9 stick)
    private string _throttleDeviceId = string.Empty;
    private string _throttleDeviceName = string.Empty;
    private int _throttleDirectInputAxisIndex = -1; // -1 = use primary JoystickIndex + ThrottleAxis

    // Optional DirectInput8 device identity per action (supports 128-button devices like VKB STECS, Virpil, WinWing, MOZA AB9)
    private string _primaryFireDeviceId = string.Empty;
    private string _primaryFireDeviceName = string.Empty;
    private string _boostDeviceId = string.Empty;
    private string _boostDeviceName = string.Empty;
    private string _driftDeviceId = string.Empty;
    private string _driftDeviceName = string.Empty;
    private string _auxFireDeviceId = string.Empty;
    private string _auxFireDeviceName = string.Empty;

    // Optional Windows Virtual-Key codes for keyboard bindings / fallback (0 = none)
    private int _primaryFireKeyVk = 0x20; // Space
    private int _boostKeyVk = 0x10;       // Shift
    private int _driftKeyVk = 0x43;       // C
    private int _auxFireKeyVk = 0x46;     // F

    private string _shipPresetName = "T-65B X-Wing";

    public int JoystickIndex { get => _joystickIndex; set => SetField(ref _joystickIndex, value); }
    public bool UseXInputGamepad { get => _useXInputGamepad; set => SetField(ref _useXInputGamepad, value); }
    public bool UseKeyboardFallback { get => _useKeyboardFallback; set => SetField(ref _useKeyboardFallback, value); }

    /// <summary>
    /// When true (Recommended), holding the flight stick holds a clean proportional pitch/roll tilt
    /// with zero 90°/180° gimbal flips or roll reversals.
    /// </summary>
    public bool UseDirectStickCueing { get => _useDirectStickCueing; set => SetField(ref _useDirectStickCueing, value); }

    /// <summary>
    /// Stick response snappiness in Direct Stick Cueing mode (0.2 = silky smooth, 1.0 = snappy).
    /// </summary>
    public float StickResponsiveness { get => _stickResponsiveness; set => SetField(ref _stickResponsiveness, value); }

    /// <summary>
    /// 2nd-order rotational ship inertia (0.0 = instant arcade, 0.55 = Rebel Galaxy Outlaw thruster mass/momentum, 1.0 = heavy freighter).
    /// Makes the ship take a brief realistic moment to start turning, accelerate in the stick direction, and smoothly counter-thrust when reversing direction.
    /// </summary>
    public float ShipInertia { get => _shipInertia; set => SetField(ref _shipInertia, value); }

    public int PitchAxis { get => _pitchAxis; set => SetField(ref _pitchAxis, value); }
    public int RollAxis { get => _rollAxis; set => SetField(ref _rollAxis, value); }
    public int YawAxis { get => _yawAxis; set => SetField(ref _yawAxis, value); }
    public int ThrottleAxis { get => _throttleAxis; set => SetField(ref _throttleAxis, value); }
    public int BrakeAxis { get => _brakeAxis; set => SetField(ref _brakeAxis, value); }

    public bool InvertPitchAxis { get => _invertPitchAxis; set => SetField(ref _invertPitchAxis, value); }
    public bool InvertRollAxis { get => _invertRollAxis; set => SetField(ref _invertRollAxis, value); }
    public bool InvertYawAxis { get => _invertYawAxis; set => SetField(ref _invertYawAxis, value); }
    public bool InvertThrottleAxis { get => _invertThrottleAxis; set => SetField(ref _invertThrottleAxis, value); }
    public bool InvertBrakeAxis { get => _invertBrakeAxis; set => SetField(ref _invertBrakeAxis, value); }

    public float Deadzone { get => _deadzone; set => SetField(ref _deadzone, value); }

    public int PrimaryFireButton { get => _primaryFireButton; set => SetField(ref _primaryFireButton, value); }
    public int BoostButton { get => _boostButton; set => SetField(ref _boostButton, value); }
    public int DriftButton { get => _driftButton; set => SetField(ref _driftButton, value); }
    public int AuxFireButton { get => _auxFireButton; set => SetField(ref _auxFireButton, value); }

    public int PrimaryFireJoystickIndex { get => _primaryFireJoystickIndex; set => SetField(ref _primaryFireJoystickIndex, value); }
    public int BoostJoystickIndex { get => _boostJoystickIndex; set => SetField(ref _boostJoystickIndex, value); }
    public int DriftJoystickIndex { get => _driftJoystickIndex; set => SetField(ref _driftJoystickIndex, value); }
    public int AuxFireJoystickIndex { get => _auxFireJoystickIndex; set => SetField(ref _auxFireJoystickIndex, value); }

    public string ThrottleDeviceId { get => _throttleDeviceId; set => SetField(ref _throttleDeviceId, value ?? string.Empty); }
    public string ThrottleDeviceName { get => _throttleDeviceName; set => SetField(ref _throttleDeviceName, value ?? string.Empty); }
    public int ThrottleDirectInputAxisIndex { get => _throttleDirectInputAxisIndex; set => SetField(ref _throttleDirectInputAxisIndex, value); }

    public string PrimaryFireDeviceId { get => _primaryFireDeviceId; set => SetField(ref _primaryFireDeviceId, value ?? string.Empty); }
    public string PrimaryFireDeviceName { get => _primaryFireDeviceName; set => SetField(ref _primaryFireDeviceName, value ?? string.Empty); }
    public string BoostDeviceId { get => _boostDeviceId; set => SetField(ref _boostDeviceId, value ?? string.Empty); }
    public string BoostDeviceName { get => _boostDeviceName; set => SetField(ref _boostDeviceName, value ?? string.Empty); }
    public string DriftDeviceId { get => _driftDeviceId; set => SetField(ref _driftDeviceId, value ?? string.Empty); }
    public string DriftDeviceName { get => _driftDeviceName; set => SetField(ref _driftDeviceName, value ?? string.Empty); }
    public string AuxFireDeviceId { get => _auxFireDeviceId; set => SetField(ref _auxFireDeviceId, value ?? string.Empty); }
    public string AuxFireDeviceName { get => _auxFireDeviceName; set => SetField(ref _auxFireDeviceName, value ?? string.Empty); }

    public int PrimaryFireKeyVk { get => _primaryFireKeyVk; set => SetField(ref _primaryFireKeyVk, value); }
    public int BoostKeyVk { get => _boostKeyVk; set => SetField(ref _boostKeyVk, value); }
    public int DriftKeyVk { get => _driftKeyVk; set => SetField(ref _driftKeyVk, value); }
    public int AuxFireKeyVk { get => _auxFireKeyVk; set => SetField(ref _auxFireKeyVk, value); }

    public string ShipPresetName { get => _shipPresetName; set => SetField(ref _shipPresetName, value); }

    public static string FormatAxisName(int axisIndex) => axisIndex switch
    {
        0 => "Axis X",
        1 => "Axis Y",
        2 => "Axis Z",
        3 => "Axis Rx",
        4 => "Axis Ry",
        5 => "Axis Rz",
        6 => "Slider 1",
        7 => "Slider 2",
        _ => $"Axis {axisIndex}"
    };

    public static string FormatThrottleBindingDisplay(string? deviceName, int diAxisIndex)
    {
        if (diAxisIndex >= 0 && !string.IsNullOrWhiteSpace(deviceName))
            return $"{ShortenDeviceName(deviceName)}: {FormatAxisName(diAxisIndex)}";
        return "Detect Throttle";
    }

    public static string FormatButtonSlotName(int slot)
    {
        if (slot >= 1 && slot <= 128)
            return $"Btn #{slot}";
        if (slot >= 129 && slot <= 144)
        {
            int hatNum = ((slot - 129) / 4) + 1;
            string dir = ((slot - 129) % 4) switch
            {
                0 => "Up",
                1 => "Right",
                2 => "Down",
                _ => "Left"
            };
            return $"Hat{hatNum} {dir}";
        }
        if (slot >= 145 && slot <= 160)
        {
            int axisIdx = (slot - 145) / 2;
            string sign = ((slot - 145) % 2) == 0 ? "+" : "-";
            string axisName = axisIdx switch
            {
                0 => "Axis X",
                1 => "Axis Y",
                2 => "Axis Z",
                3 => "Axis Rx",
                4 => "Axis Ry",
                5 => "Axis Rz",
                6 => "Slider1",
                _ => "Slider2"
            };
            return $"{axisName}{sign}";
        }
        return "Unbound";
    }

    public static string ShortenDeviceName(string? productName)
    {
        if (string.IsNullOrWhiteSpace(productName))
            return string.Empty;

        string name = productName.Trim();
        if (name.Contains("STECS", StringComparison.OrdinalIgnoreCase))
            return "STECS";
        if (name.Contains("AB9", StringComparison.OrdinalIgnoreCase))
            return "AB9";
        if (name.Contains("AB6", StringComparison.OrdinalIgnoreCase))
            return "AB6";
        if (name.Contains("MOZA", StringComparison.OrdinalIgnoreCase))
            return "MOZA";
        if (name.Contains("Gladiator", StringComparison.OrdinalIgnoreCase))
            return "VKB";
        if (name.Contains("Gunfighter", StringComparison.OrdinalIgnoreCase))
            return "VKB";
        if (name.Contains("VKB", StringComparison.OrdinalIgnoreCase))
            return "VKB";
        if (name.Contains("VPC", StringComparison.OrdinalIgnoreCase) || name.Contains("VIRPIL", StringComparison.OrdinalIgnoreCase))
            return "VPC";
        if (name.Contains("WINWING", StringComparison.OrdinalIgnoreCase))
            return "WW";
        if (name.Contains("Warthog", StringComparison.OrdinalIgnoreCase))
            return "Warthog";
        if (name.Contains("Xbox", StringComparison.OrdinalIgnoreCase))
            return "Xbox";

        return name.Length <= 8 ? name : name[..8].TrimEnd();
    }

    public static string FormatBindingDisplay(
        int joyButton,
        int keyVk,
        int joyIndexOverride = -1,
        int primaryJoyIndex = 0,
        string? deviceName = null)
    {
        if (joyButton >= 1 && joyButton <= 160)
        {
            string slotLabel = FormatButtonSlotName(joyButton);
            if (!string.IsNullOrWhiteSpace(deviceName))
                return $"{ShortenDeviceName(deviceName)}: {slotLabel}";
            if (joyIndexOverride >= 0 && joyIndexOverride != primaryJoyIndex)
                return $"J{joyIndexOverride}: {slotLabel}";
            return slotLabel;
        }

        if (keyVk > 0)
            return $"Key: {FormatVirtualKeyName(keyVk)}";

        return "Unbound";
    }

    public static string FormatVirtualKeyName(int vk)
    {
        if (vk >= 0x41 && vk <= 0x5A)
            return ((char)vk).ToString();
        if (vk >= 0x30 && vk <= 0x39)
            return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x87)
            return $"F{vk - 0x6F}";
        if (vk >= 0x60 && vk <= 0x69)
            return $"Num {vk - 0x60}";

        return vk switch
        {
            0x01 => "LMB",
            0x02 => "RMB",
            0x04 => "MMB",
            0x05 => "Mouse4",
            0x06 => "Mouse5",
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x10 => "Shift",
            0x11 => "Ctrl",
            0x12 => "Alt",
            0x14 => "CapsLock",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "PgUp",
            0x22 => "PgDn",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2D => "Ins",
            0x2E => "Del",
            0x6A => "Num *",
            0x6B => "Num +",
            0x6D => "Num -",
            0x6E => "Num .",
            0x6F => "Num /",
            0xA0 => "LShift",
            0xA1 => "RShift",
            0xA2 => "LCtrl",
            0xA3 => "RCtrl",
            0xA4 => "LAlt",
            0xA5 => "RAlt",
            0xBA => ";",
            0xBB => "=",
            0xBC => ",",
            0xBD => "-",
            0xBE => ".",
            0xBF => "/",
            0xC0 => "`",
            0xDB => "[",
            0xDC => "\\",
            0xDD => "]",
            0xDE => "'",
            _ => $"0x{vk:X2}"
        };
    }

    public HotasBindingSettings Clone() => new()
    {
        _joystickIndex = _joystickIndex,
        _useXInputGamepad = _useXInputGamepad,
        _useKeyboardFallback = _useKeyboardFallback,
        _useDirectStickCueing = _useDirectStickCueing,
        _stickResponsiveness = _stickResponsiveness,
        _shipInertia = _shipInertia,
        _pitchAxis = _pitchAxis,
        _rollAxis = _rollAxis,
        _yawAxis = _yawAxis,
        _throttleAxis = _throttleAxis,
        _brakeAxis = _brakeAxis,
        _invertPitchAxis = _invertPitchAxis,
        _invertRollAxis = _invertRollAxis,
        _invertYawAxis = _invertYawAxis,
        _invertThrottleAxis = _invertThrottleAxis,
        _invertBrakeAxis = _invertBrakeAxis,
        _deadzone = _deadzone,
        _primaryFireButton = _primaryFireButton,
        _boostButton = _boostButton,
        _driftButton = _driftButton,
        _auxFireButton = _auxFireButton,
        _primaryFireJoystickIndex = _primaryFireJoystickIndex,
        _boostJoystickIndex = _boostJoystickIndex,
        _driftJoystickIndex = _driftJoystickIndex,
        _auxFireJoystickIndex = _auxFireJoystickIndex,
        _throttleDeviceId = _throttleDeviceId,
        _throttleDeviceName = _throttleDeviceName,
        _throttleDirectInputAxisIndex = _throttleDirectInputAxisIndex,
        _primaryFireDeviceId = _primaryFireDeviceId,
        _primaryFireDeviceName = _primaryFireDeviceName,
        _boostDeviceId = _boostDeviceId,
        _boostDeviceName = _boostDeviceName,
        _driftDeviceId = _driftDeviceId,
        _driftDeviceName = _driftDeviceName,
        _auxFireDeviceId = _auxFireDeviceId,
        _auxFireDeviceName = _auxFireDeviceName,
        _primaryFireKeyVk = _primaryFireKeyVk,
        _boostKeyVk = _boostKeyVk,
        _driftKeyVk = _driftKeyVk,
        _auxFireKeyVk = _auxFireKeyVk,
        _shipPresetName = _shipPresetName
    };

    public void CopyFrom(HotasBindingSettings source)
    {
        JoystickIndex = source.JoystickIndex;
        UseXInputGamepad = source.UseXInputGamepad;
        UseKeyboardFallback = source.UseKeyboardFallback;
        UseDirectStickCueing = source.UseDirectStickCueing;
        StickResponsiveness = source.StickResponsiveness;
        ShipInertia = source.ShipInertia;
        PitchAxis = source.PitchAxis;
        RollAxis = source.RollAxis;
        YawAxis = source.YawAxis;
        ThrottleAxis = source.ThrottleAxis;
        BrakeAxis = source.BrakeAxis;
        InvertPitchAxis = source.InvertPitchAxis;
        InvertRollAxis = source.InvertRollAxis;
        InvertYawAxis = source.InvertYawAxis;
        InvertThrottleAxis = source.InvertThrottleAxis;
        InvertBrakeAxis = source.InvertBrakeAxis;
        Deadzone = source.Deadzone;
        PrimaryFireButton = source.PrimaryFireButton;
        BoostButton = source.BoostButton;
        DriftButton = source.DriftButton;
        AuxFireButton = source.AuxFireButton;
        PrimaryFireJoystickIndex = source.PrimaryFireJoystickIndex;
        BoostJoystickIndex = source.BoostJoystickIndex;
        DriftJoystickIndex = source.DriftJoystickIndex;
        AuxFireJoystickIndex = source.AuxFireJoystickIndex;
        ThrottleDeviceId = source.ThrottleDeviceId;
        ThrottleDeviceName = source.ThrottleDeviceName;
        ThrottleDirectInputAxisIndex = source.ThrottleDirectInputAxisIndex;
        PrimaryFireDeviceId = source.PrimaryFireDeviceId;
        PrimaryFireDeviceName = source.PrimaryFireDeviceName;
        BoostDeviceId = source.BoostDeviceId;
        BoostDeviceName = source.BoostDeviceName;
        DriftDeviceId = source.DriftDeviceId;
        DriftDeviceName = source.DriftDeviceName;
        AuxFireDeviceId = source.AuxFireDeviceId;
        AuxFireDeviceName = source.AuxFireDeviceName;
        PrimaryFireKeyVk = source.PrimaryFireKeyVk;
        BoostKeyVk = source.BoostKeyVk;
        DriftKeyVk = source.DriftKeyVk;
        AuxFireKeyVk = source.AuxFireKeyVk;
        ShipPresetName = source.ShipPresetName;
    }

    private void SetField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
    }
}

/// <summary>
/// DirectInput Force Feedback (FFB) settings for force-feedback flight stick bases such as the MOZA AB9 / AB6.
/// Never overrides MOZA Cockpit's centering spring or damping — layers additive recoil, missile, boost, engine hum,
/// buffet, and optional G-load effects within a strict torque safety cap.
/// </summary>
public sealed class StickFfbSettings : System.ComponentModel.INotifyPropertyChanged
{
    public const string AutoDetectDeviceLabel = "Auto (Prefer MOZA AB9)";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private bool _enabled = true;
    private string _preferredDeviceName = AutoDetectDeviceLabel;
    private float _masterGain = 0.40f;
    private float _gunRecoilGain = 1.00f;
    private float _missileKickGain = 1.00f;
    private float _boostRumbleGain = 0.80f;
    private float _boostSustainGain = 0.55f;
    private float _engineAndBuffetGain = 0.50f;
    private float _buffetGain = 0.50f;
    private float _dynamicGLoadGain = 0.25f;
    private bool _invertPitchForce;

    public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }
    public string PreferredDeviceName { get => _preferredDeviceName; set => SetField(ref _preferredDeviceName, value); }

    /// <summary>
    /// Conservative master force multiplier (default 40%, internally safety-capped at 75% DI max for 12 Nm bases like MOZA AB9).
    /// </summary>
    public float MasterGain { get => _masterGain; set => SetField(ref _masterGain, value); }
    public float GunRecoilGain { get => _gunRecoilGain; set => SetField(ref _gunRecoilGain, value); }
    public float MissileKickGain { get => _missileKickGain; set => SetField(ref _missileKickGain, value); }
    public float BoostRumbleGain { get => _boostRumbleGain; set => SetField(ref _boostRumbleGain, value); }
    /// <summary>
    /// Independent sustained afterburner vibration strength on the stick after the initial kick (0 = OFF).
    /// </summary>
    public float BoostSustainGain { get => _boostSustainGain; set => SetField(ref _boostSustainGain, value); }
    /// <summary>
    /// Engine / jet-turbine hum strength on the flight stick (kept as EngineAndBuffetGain for backward-compatible config loading).
    /// </summary>
    public float EngineAndBuffetGain { get => _engineAndBuffetGain; set => SetField(ref _engineAndBuffetGain, value); }
    /// <summary>
    /// Independent Drift / High-G / Skid buffet vibration strength on the flight stick (0 = OFF).
    /// </summary>
    public float BuffetGain { get => _buffetGain; set => SetField(ref _buffetGain, value); }
    public float DynamicGLoadGain { get => _dynamicGLoadGain; set => SetField(ref _dynamicGLoadGain, value); }
    public bool InvertPitchForce { get => _invertPitchForce; set => SetField(ref _invertPitchForce, value); }

    private void SetField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
    }
}

public enum ImpactDetectionMode
{
    HybridConfirmed = 0, // Audio transient confirmed by screen flash, OR shield/hull bar drop, OR strong screen damage flash (zero music false hits)
    HybridEither = 1,    // Either gated audio transient OR screen flash / shield bar drop (maximum sensitivity)
    AudioOnly = 2,       // WASAPI loopback audio transient detection only (with self-fire suppression — works in VR & MAME)
    ScreenOnly = 3       // Screen damage flash & shield/hull bar drop only (100% immune to music/sound)
}

public sealed record NormalizedScreenRect(float Left, float Top, float Width, float Height)
{
    public bool IsValid => Width > 0.005f && Height > 0.005f && Left >= 0f && Top >= 0f && Left + Width <= 1.001f && Top + Height <= 1.001f;
}

/// <summary>
/// Hybrid Impact / Hit Detection settings combining Gated WASAPI Audio Transient Detection
/// and Screen Edge Damage Flash + Shield/Hull Bar Watching.
/// </summary>
public sealed class ImpactDetectionSettings : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private bool _enabled = true;
    private ImpactDetectionMode _mode = ImpactDetectionMode.HybridConfirmed;
    private bool _requireGameFocus = true;
    private bool _suppressDuringSelfFire = true;
    private float _audioSensitivity = 0.60f;
    private float _screenFlashSensitivity = 0.60f;
    private float _shieldDropThresholdPct = 3.5f;
    private float _motionHitStrength = 0.75f;
    private float _buttKickerHitStrength = 1.00f;
    private float _stickFfbHitStrength = 1.00f;

    public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }
    public ImpactDetectionMode Mode { get => _mode; set => SetField(ref _mode, value); }
    public bool RequireGameFocus { get => _requireGameFocus; set => SetField(ref _requireGameFocus, value); }
    public bool SuppressDuringSelfFire { get => _suppressDuringSelfFire; set => SetField(ref _suppressDuringSelfFire, value); }
    public float AudioSensitivity { get => _audioSensitivity; set => SetField(ref _audioSensitivity, value); }
    public float ScreenFlashSensitivity { get => _screenFlashSensitivity; set => SetField(ref _screenFlashSensitivity, value); }
    public float ShieldDropThresholdPct { get => _shieldDropThresholdPct; set => SetField(ref _shieldDropThresholdPct, value); }
    public float MotionHitStrength { get => _motionHitStrength; set => SetField(ref _motionHitStrength, value); }
    public float ButtKickerHitStrength { get => _buttKickerHitStrength; set => SetField(ref _buttKickerHitStrength, value); }
    public float StickFfbHitStrength { get => _stickFfbHitStrength; set => SetField(ref _stickFfbHitStrength, value); }

    /// <summary>
    /// Optional per-game normalized screen region (0..1) drawn over the player's Shield or Hull Bar.
    /// </summary>
    public Dictionary<string, NormalizedScreenRect> PerGameShieldRegions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool UsesAudio => Enabled && Mode is ImpactDetectionMode.HybridConfirmed or ImpactDetectionMode.HybridEither or ImpactDetectionMode.AudioOnly;
    public bool UsesScreen => Enabled && Mode is ImpactDetectionMode.HybridConfirmed or ImpactDetectionMode.HybridEither or ImpactDetectionMode.ScreenOnly;

    private void SetField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
    }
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
    public const int CurrentSchemaVersion = 2;

    private readonly object _saveLock = new();

    public int ConfigSchemaVersion { get; set; } = CurrentSchemaVersion;
    public string ActiveGameId { get; set; } = "sw_squadrons";
    public bool AutoSwitchRunningGame { get; set; } = true;
    public TelemetrySourceMode ActiveSource { get; set; } = TelemetrySourceMode.ControllerPhysics;
    public Dictionary<string, TelemetrySourceMode> PerGameConnectionModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Per-ship (per-vehicle) autosaved joystick / HOTAS configurations keyed by "{gameId}::{shipPresetName}".
    /// </summary>
    public Dictionary<string, HotasBindingSettings> PerShipHotasProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Remembers the last selected ship/vehicle preset for each game so switching back restores your exact ship.
    /// </summary>
    public Dictionary<string, string> PerGameLastShipPreset { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public SimHubOutputSettings SimHub { get; set; } = new();
    public MotionTuningSettings Tuning { get; set; } = new();
    public PointerChainProfile MemoryProfile { get; set; } = new();
    public HotasBindingSettings Hotas { get; set; } = new();
    public StickFfbSettings StickFfb { get; set; } = new();
    public ImpactDetectionSettings Impact { get; set; } = new();
    public HookSettings Hooks { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string BuildShipProfileKey(string gameId, string shipPresetName) =>
        $"{(gameId ?? string.Empty).Trim()}::{(shipPresetName ?? string.Empty).Trim()}";

    public void SaveActiveShipHotasProfile(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId) || string.IsNullOrWhiteSpace(Hotas.ShipPresetName))
            return;

        string key = BuildShipProfileKey(gameId, Hotas.ShipPresetName);
        PerShipHotasProfiles[key] = Hotas.Clone();
        PerGameLastShipPreset[gameId] = Hotas.ShipPresetName;
    }

    /// <summary>
    /// Switches the active HOTAS settings to <paramref name="targetShipPresetName"/> for <paramref name="gameId"/>:
    /// saves the outgoing ship's profile first, then loads the saved profile for the target ship (or initializes a new one
    /// preserving the user's existing hardware axes &amp; buttons and applying the game's default pitch/roll invert settings).
    /// Returns true if an existing saved per-ship profile was restored.
    /// </summary>
    public bool SwitchShipHotasProfile(
        string gameId,
        string targetShipPresetName,
        bool saveOutgoing = true,
        bool? defaultInvertPitch = null,
        bool? defaultInvertRoll = null)
    {
        if (string.IsNullOrWhiteSpace(gameId) || string.IsNullOrWhiteSpace(targetShipPresetName))
            return false;

        if (saveOutgoing && !string.IsNullOrWhiteSpace(Hotas.ShipPresetName))
            SaveActiveShipHotasProfile(gameId);

        string targetKey = BuildShipProfileKey(gameId, targetShipPresetName);
        if (PerShipHotasProfiles.TryGetValue(targetKey, out var saved))
        {
            var copy = saved.Clone();
            copy.ShipPresetName = targetShipPresetName;
            Hotas.CopyFrom(copy);
            PerGameLastShipPreset[gameId] = targetShipPresetName;
            return true;
        }

        // Brand-new ship: keep hardware axes/buttons/device, apply game-specific default pitch/roll invert if specified
        Hotas.ShipPresetName = targetShipPresetName;
        if (defaultInvertPitch.HasValue)
            Hotas.InvertPitchAxis = defaultInvertPitch.Value;
        if (defaultInvertRoll.HasValue)
            Hotas.InvertRollAxis = defaultInvertRoll.Value;
        SaveActiveShipHotasProfile(gameId);
        return false;
    }

    public static AppConfig Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                // Detect pre-v2.7 configs that lacked ConfigSchemaVersion so we can apply one-time RGO defaults cleanly
                bool hasSchemaKey = json.Contains("\"ConfigSchemaVersion\"", StringComparison.OrdinalIgnoreCase);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
                if (!hasSchemaKey)
                    cfg.ConfigSchemaVersion = 1;

                // Ensure case-insensitive dictionaries after JSON deserialization
                cfg.PerGameConnectionModes = new Dictionary<string, TelemetrySourceMode>(
                    cfg.PerGameConnectionModes ?? new(), StringComparer.OrdinalIgnoreCase);
                cfg.PerShipHotasProfiles = new Dictionary<string, HotasBindingSettings>(
                    cfg.PerShipHotasProfiles ?? new(), StringComparer.OrdinalIgnoreCase);
                cfg.PerGameLastShipPreset = new Dictionary<string, string>(
                    cfg.PerGameLastShipPreset ?? new(), StringComparer.OrdinalIgnoreCase);
                cfg.StickFfb ??= new StickFfbSettings();
                cfg.Impact ??= new ImpactDetectionSettings();
                cfg.Impact.PerGameShieldRegions = new Dictionary<string, NormalizedScreenRect>(
                    cfg.Impact.PerGameShieldRegions ?? new(), StringComparer.OrdinalIgnoreCase);

                if (cfg.ConfigSchemaVersion < CurrentSchemaVersion)
                {
                    cfg.ApplyV27RgoDefaultsMigration();
                    cfg.ConfigSchemaVersion = CurrentSchemaVersion;
                }

                return cfg;
            }
        }
        catch
        {
            // Fall back to defaults on corrupted config
        }
        return new AppConfig();
    }

    /// <summary>
    /// One-time migration for configs upgraded from &lt;= v2.6.0:
    /// defaults Rebel Galaxy Outlaw to HOTAS/Gamepad Physics and enables Invert Pitch &amp; Roll by default.
    /// Any future changes made by the user in v2.7.0+ are preserved permanently.
    /// </summary>
    private void ApplyV27RgoDefaultsMigration()
    {
        const string rgoId = "rebel_galaxy_outlaw";
        PerGameConnectionModes[rgoId] = TelemetrySourceMode.ControllerPhysics;
        if (ActiveGameId.Equals(rgoId, StringComparison.OrdinalIgnoreCase) && ActiveSource == TelemetrySourceMode.MemoryReader)
            ActiveSource = TelemetrySourceMode.ControllerPhysics;

        foreach (var kvp in PerShipHotasProfiles)
        {
            if (kvp.Key.StartsWith(rgoId + "::", StringComparison.OrdinalIgnoreCase))
            {
                if (!kvp.Value.InvertPitchAxis && !kvp.Value.InvertRollAxis)
                {
                    kvp.Value.InvertPitchAxis = true;
                    kvp.Value.InvertRollAxis = true;
                }
            }
        }

        if (ActiveGameId.Equals(rgoId, StringComparison.OrdinalIgnoreCase) &&
            !Hotas.InvertPitchAxis && !Hotas.InvertRollAxis)
        {
            Hotas.InvertPitchAxis = true;
            Hotas.InvertRollAxis = true;
        }
    }

    public void Save(string path)
    {
        lock (_saveLock)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(this, JsonOptions);
            string tempPath = path + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
    }
}
