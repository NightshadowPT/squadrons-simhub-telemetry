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

public enum ButtKickerLayoutMode
{
    SingleUnderSeat = 0, // Single transducer under seat: symmetric FL=FR=RL=RR routing + transient ducking + soft-knee headroom limiter
    MultiCorner = 1      // Multi-transducer 4-corner setup: directional FL/FR/RL/RR routing
}

public enum TelemetryOutputGateMode
{
    AlwaysWhenStarted = 0,     // Streams whenever telemetry output is engaged
    OnlyWhenGameFocused = 1,   // Smoothly pauses to flat when game loses focus; soft-starts back on focus return
    GameFocusedAndPlaying = 2, // Requires focus + active play (pauses smoothly on menu/pause/idle standby/PauseSync)
    ManualHotkey = 3           // Starts flat/paused in menus; user activates/deactivates motion in-game via hotkey or HOTAS/wheel button
}

public sealed class MotionTuningSettings : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    // Safe yet responsive defaults: 50% gain, 2.0G max, 25° max tilt, snappy 16 Hz filter, 105°/s angle slew & 7.5 G/s accel slew.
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
    private float _maxAngleSlewDegPerSec = 105.0f;
    private float _maxGForceClamp = 2.0f;
    private float _maxAccelSlewGPerSec = 7.5f;
    private float _softStartSeconds = 1.2f;
    private float _positionSpikeThresholdMeters = 35.0f;

    // Cockpit haptics / ButtKicker / ShakeIt toggles, layout, and gains (non-motion effects)
    private ButtKickerLayoutMode _buttKickerLayout = ButtKickerLayoutMode.SingleUnderSeat;
    private TelemetryOutputGateMode _outputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;
    private float _idleStandbySeconds = 15.0f;
    private string _customGameWindowOverride = string.Empty;

    // Per-game manual in-game motion toggle hotkey (keyboard VK or USB HOTAS/wheel/gamepad button; default F10 = 0x79)
    public const int DefaultMotionToggleKeyVk = 0x79; // VK_F10 (never collides with F9 Auto-Detect or F12 Soft E-STOP)
    private int _motionToggleKeyVk = DefaultMotionToggleKeyVk;
    private int _motionToggleButton = 0;
    private int _motionToggleJoystickIndex = -1;
    private string _motionToggleDeviceId = string.Empty;
    private string _motionToggleDeviceName = string.Empty;
    private bool _motionHotkeyRequiresGameFocus = true;
    private bool _motionHotkeyVoiceEnabled = true;
    private float _motionHotkeyVoiceVolume = 0.85f;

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

    /// <summary>
    /// ButtKicker transducer layout (default SingleUnderSeat routes 100% energy symmetrically with transient ducking &amp; soft-knee headroom limiter).
    /// </summary>
    public ButtKickerLayoutMode ButtKickerLayout { get => _buttKickerLayout; set => SetField(ref _buttKickerLayout, value); }

    /// <summary>
    /// 3-Mode Telemetry Output Gate controlling when Motion, ButtKicker, and Stick FFB actively stream.
    /// </summary>
    public TelemetryOutputGateMode OutputGateMode { get => _outputGateMode; set => SetField(ref _outputGateMode, value); }

    /// <summary>
    /// Seconds of zero-throttle / zero-input inactivity in ControllerPhysics before GameFocusedAndPlaying smoothly parks flat.
    /// </summary>
    public float IdleStandbySeconds { get => _idleStandbySeconds; set => SetField(ref _idleStandbySeconds, value); }

    /// <summary>
    /// Optional custom process name or window title substring override for foreground game focus matching.
    /// </summary>
    public string CustomGameWindowOverride { get => _customGameWindowOverride; set => SetField(ref _customGameWindowOverride, value ?? string.Empty); }

    /// <summary>
    /// Windows Virtual-Key code for toggling in-game motion ON/OFF when OutputGateMode == ManualHotkey (default F10 = 0x79; F12 reserved for E-STOP).
    /// </summary>
    public int MotionToggleKeyVk { get => _motionToggleKeyVk; set => SetField(ref _motionToggleKeyVk, value); }

    /// <summary>
    /// Optional 1-based USB DirectInput/WinMM controller button/hat slot for toggling in-game motion ON/OFF (0 = unbound).
    /// </summary>
    public int MotionToggleButton { get => _motionToggleButton; set => SetField(ref _motionToggleButton, value); }

    /// <summary>
    /// Optional WinMM joystick index override (0..15) for MotionToggleButton (-1 = DirectInput / auto).
    /// </summary>
    public int MotionToggleJoystickIndex { get => _motionToggleJoystickIndex; set => SetField(ref _motionToggleJoystickIndex, value); }

    /// <summary>
    /// DirectInput device instance GUID for MotionToggleButton (empty = any / WinMM / keyboard).
    /// </summary>
    public string MotionToggleDeviceId { get => _motionToggleDeviceId; set => SetField(ref _motionToggleDeviceId, value ?? string.Empty); }

    /// <summary>
    /// Friendly DirectInput/WinMM device name for MotionToggleButton display.
    /// </summary>
    public string MotionToggleDeviceName { get => _motionToggleDeviceName; set => SetField(ref _motionToggleDeviceName, value ?? string.Empty); }

    /// <summary>
    /// When true (default), ManualHotkey mode automatically pauses and disarms motion whenever the game loses focus
    /// so Alt-Tabbing to desktop or returning to a pause menu stays flat until you press the hotkey again.
    /// </summary>
    public bool MotionHotkeyRequiresGameFocus { get => _motionHotkeyRequiresGameFocus; set => SetField(ref _motionHotkeyRequiresGameFocus, value); }

    /// <summary>
    /// When true (default), plays the sci-fi female cockpit voice confirmation ("Motion Activated" / "Motion Deactivated")
    /// whenever the in-game hotkey engages or disengages motion (while automatically suppressing WASAPI audio impact detection).
    /// </summary>
    public bool MotionHotkeyVoiceEnabled { get => _motionHotkeyVoiceEnabled; set => SetField(ref _motionHotkeyVoiceEnabled, value); }

    /// <summary>
    /// Playback volume (0.10..1.00, default 0.85) for the sci-fi female voice confirmation cues.
    /// </summary>
    public float MotionHotkeyVoiceVolume { get => _motionHotkeyVoiceVolume; set => SetField(ref _motionHotkeyVoiceVolume, value); }

    public string FormatMotionToggleHotkeyDisplay()
    {
        if (MotionToggleButton > 0)
            return HotasBindingSettings.FormatBindingDisplay(MotionToggleButton, 0, MotionToggleJoystickIndex, 0, MotionToggleDeviceName);
        if (MotionToggleKeyVk > 0)
            return $"Key: {HotasBindingSettings.FormatVirtualKeyName(MotionToggleKeyVk)}";
        return "Not Bound (Click to Bind)";
    }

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

    public MotionTuningSettings Clone() => new()
    {
        _masterGain = _masterGain,
        _pitchGain = _pitchGain,
        _rollGain = _rollGain,
        _yawGain = _yawGain,
        _surgeGain = _surgeGain,
        _swayGain = _swayGain,
        _heaveGain = _heaveGain,
        _smoothingHz = _smoothingHz,
        _angleWashoutHz = _angleWashoutHz,
        _useSpaceRollFolding = _useSpaceRollFolding,
        _maxPitchAngleDeg = _maxPitchAngleDeg,
        _maxRollAngleDeg = _maxRollAngleDeg,
        _maxAngularRateDegPerSec = _maxAngularRateDegPerSec,
        _maxAngleSlewDegPerSec = _maxAngleSlewDegPerSec,
        _maxGForceClamp = _maxGForceClamp,
        _maxAccelSlewGPerSec = _maxAccelSlewGPerSec,
        _softStartSeconds = _softStartSeconds,
        _positionSpikeThresholdMeters = _positionSpikeThresholdMeters,
        _buttKickerLayout = _buttKickerLayout,
        _outputGateMode = _outputGateMode,
        _idleStandbySeconds = _idleStandbySeconds,
        _customGameWindowOverride = _customGameWindowOverride,
        _motionToggleKeyVk = _motionToggleKeyVk,
        _motionToggleButton = _motionToggleButton,
        _motionToggleJoystickIndex = _motionToggleJoystickIndex,
        _motionToggleDeviceId = _motionToggleDeviceId,
        _motionToggleDeviceName = _motionToggleDeviceName,
        _motionHotkeyRequiresGameFocus = _motionHotkeyRequiresGameFocus,
        _motionHotkeyVoiceEnabled = _motionHotkeyVoiceEnabled,
        _motionHotkeyVoiceVolume = _motionHotkeyVoiceVolume,
        _enableEngineRpmVibration = _enableEngineRpmVibration,
        _enableBoostGearKick = _enableBoostGearKick,
        _enableWeaponAbsHaptics = _enableWeaponAbsHaptics,
        _enableSuspensionHaptics = _enableSuspensionHaptics,
        _enableSpeedRoadRumble = _enableSpeedRoadRumble,
        _hapticsStrength = _hapticsStrength,
        _engineRpmIntensity = _engineRpmIntensity,
        _weaponShakerIntensity = _weaponShakerIntensity,
        _missileShakerIntensity = _missileShakerIntensity,
        _boostShakerIntensity = _boostShakerIntensity,
        _boostSustainShakerIntensity = _boostSustainShakerIntensity,
        _driftBuffetShakerIntensity = _driftBuffetShakerIntensity,
        _offRoadAndCrashShakerIntensity = _offRoadAndCrashShakerIntensity,
        _roadRumbleStrength = _roadRumbleStrength,
        _skidMotionStrength = _skidMotionStrength,
        _engineRpmMotionStrength = _engineRpmMotionStrength,
        _weaponRecoilMotionStrength = _weaponRecoilMotionStrength,
        _missileLaunchStrength = _missileLaunchStrength,
        _boostMotionStrength = _boostMotionStrength,
        _boostSustainMotionStrength = _boostSustainMotionStrength,
        _enableFlightAmbientRumble = _enableFlightAmbientRumble,
        _flightRumbleGate = _flightRumbleGate,
        _flightRumbleButtKickerStrength = _flightRumbleButtKickerStrength,
        _flightRumbleMotionStrength = _flightRumbleMotionStrength
    };

    public void CopyFrom(MotionTuningSettings source)
    {
        MasterGain = source.MasterGain;
        PitchGain = source.PitchGain;
        RollGain = source.RollGain;
        YawGain = source.YawGain;
        SurgeGain = source.SurgeGain;
        SwayGain = source.SwayGain;
        HeaveGain = source.HeaveGain;
        SmoothingHz = source.SmoothingHz;
        AngleWashoutHz = source.AngleWashoutHz;
        UseSpaceRollFolding = source.UseSpaceRollFolding;
        MaxPitchAngleDeg = source.MaxPitchAngleDeg;
        MaxRollAngleDeg = source.MaxRollAngleDeg;
        MaxAngularRateDegPerSec = source.MaxAngularRateDegPerSec;
        MaxAngleSlewDegPerSec = source.MaxAngleSlewDegPerSec;
        MaxGForceClamp = source.MaxGForceClamp;
        MaxAccelSlewGPerSec = source.MaxAccelSlewGPerSec;
        SoftStartSeconds = source.SoftStartSeconds;
        PositionSpikeThresholdMeters = source.PositionSpikeThresholdMeters;
        ButtKickerLayout = source.ButtKickerLayout;
        OutputGateMode = source.OutputGateMode;
        IdleStandbySeconds = source.IdleStandbySeconds;
        CustomGameWindowOverride = source.CustomGameWindowOverride;
        MotionToggleKeyVk = source.MotionToggleKeyVk;
        MotionToggleButton = source.MotionToggleButton;
        MotionToggleJoystickIndex = source.MotionToggleJoystickIndex;
        MotionToggleDeviceId = source.MotionToggleDeviceId;
        MotionToggleDeviceName = source.MotionToggleDeviceName;
        MotionHotkeyRequiresGameFocus = source.MotionHotkeyRequiresGameFocus;
        MotionHotkeyVoiceEnabled = source.MotionHotkeyVoiceEnabled;
        MotionHotkeyVoiceVolume = source.MotionHotkeyVoiceVolume;
        EnableEngineRpmVibration = source.EnableEngineRpmVibration;
        EnableBoostGearKick = source.EnableBoostGearKick;
        EnableWeaponAbsHaptics = source.EnableWeaponAbsHaptics;
        EnableSuspensionHaptics = source.EnableSuspensionHaptics;
        EnableSpeedRoadRumble = source.EnableSpeedRoadRumble;
        HapticsStrength = source.HapticsStrength;
        EngineRpmIntensity = source.EngineRpmIntensity;
        WeaponShakerIntensity = source.WeaponShakerIntensity;
        MissileShakerIntensity = source.MissileShakerIntensity;
        BoostShakerIntensity = source.BoostShakerIntensity;
        BoostSustainShakerIntensity = source.BoostSustainShakerIntensity;
        DriftBuffetShakerIntensity = source.DriftBuffetShakerIntensity;
        OffRoadAndCrashShakerIntensity = source.OffRoadAndCrashShakerIntensity;
        RoadRumbleStrength = source.RoadRumbleStrength;
        SkidMotionStrength = source.SkidMotionStrength;
        EngineRpmMotionStrength = source.EngineRpmMotionStrength;
        WeaponRecoilMotionStrength = source.WeaponRecoilMotionStrength;
        MissileLaunchStrength = source.MissileLaunchStrength;
        BoostMotionStrength = source.BoostMotionStrength;
        BoostSustainMotionStrength = source.BoostSustainMotionStrength;
        EnableFlightAmbientRumble = source.EnableFlightAmbientRumble;
        FlightRumbleGate = source.FlightRumbleGate;
        FlightRumbleButtKickerStrength = source.FlightRumbleButtKickerStrength;
        FlightRumbleMotionStrength = source.FlightRumbleMotionStrength;
    }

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
    private float _wheelSteeringGain = 1.50f;
    private float _steeringReversalSmoothness = 0.45f;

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

    // Optional DirectInput8 separate throttle/gas device (e.g. VKB STECS throttle or Simagic Pedals)
    private string _throttleDeviceId = string.Empty;
    private string _throttleDeviceName = string.Empty;
    private int _throttleDirectInputAxisIndex = -1; // -1 = use primary JoystickIndex + ThrottleAxis

    // Optional DirectInput8 separate brake pedal device (e.g. Simagic P1000/P2000 separate USB pedals)
    private string _brakeDeviceId = string.Empty;
    private string _brakeDeviceName = string.Empty;
    private int _brakeDirectInputAxisIndex = -1; // -1 = auto-read from assigned Pedals controller or primary JoystickIndex + BrakeAxis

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

    /// <summary>
    /// Racing wheel steering lock gain (0.50x..3.50x, default 1.65x). Scales raw wheel deflection smoothly via tanh
    /// so 270° arcade turns (even on 540°–900° direct-drive wheel bases) deliver full, rich side-to-side roll and sway.
    /// </summary>
    public float WheelSteeringGain { get => _wheelSteeringGain; set => SetField(ref _wheelSteeringGain, value); }

    /// <summary>
    /// Critically-damped 2nd-order chassis weight-transfer softness (0.0 = crisp arcade, 0.45 = balanced default, 1.0 = plush GT suspension).
    /// Softens left-to-right steering direction reversals with zero bounce or overshoot.
    /// </summary>
    public float SteeringReversalSmoothness { get => _steeringReversalSmoothness; set => SetField(ref _steeringReversalSmoothness, value); }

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

    public string BrakeDeviceId { get => _brakeDeviceId; set => SetField(ref _brakeDeviceId, value ?? string.Empty); }
    public string BrakeDeviceName { get => _brakeDeviceName; set => SetField(ref _brakeDeviceName, value ?? string.Empty); }
    public int BrakeDirectInputAxisIndex { get => _brakeDirectInputAxisIndex; set => SetField(ref _brakeDirectInputAxisIndex, value); }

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

    public static string FormatBrakeBindingDisplay(string? deviceName, int diAxisIndex)
    {
        if (diAxisIndex >= 0 && !string.IsNullOrWhiteSpace(deviceName))
            return $"{ShortenDeviceName(deviceName)}: {FormatAxisName(diAxisIndex)}";
        return "Detect Brake";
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
        if (name.Contains("SIMAGIC", StringComparison.OrdinalIgnoreCase))
            return "Simagic";
        if (name.Contains("P1000", StringComparison.OrdinalIgnoreCase))
            return "P1000";
        if (name.Contains("P2000", StringComparison.OrdinalIgnoreCase))
            return "P2000";
        if (name.Contains("DS-8X", StringComparison.OrdinalIgnoreCase) || name.Contains("Q1S", StringComparison.OrdinalIgnoreCase))
            return "Shifter";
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
        _wheelSteeringGain = _wheelSteeringGain,
        _steeringReversalSmoothness = _steeringReversalSmoothness,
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
        _brakeDeviceId = _brakeDeviceId,
        _brakeDeviceName = _brakeDeviceName,
        _brakeDirectInputAxisIndex = _brakeDirectInputAxisIndex,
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
        WheelSteeringGain = source.WheelSteeringGain;
        SteeringReversalSmoothness = source.SteeringReversalSmoothness;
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
        BrakeDeviceId = source.BrakeDeviceId;
        BrakeDeviceName = source.BrakeDeviceName;
        BrakeDirectInputAxisIndex = source.BrakeDirectInputAxisIndex;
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
/// Per-game controller assignments for Flight/Space sims (Flight Stick + Throttle, defaulting to MOZA AB9 &amp; VKB STECS)
/// and Driving/Racing &amp; Bikes games (Wheel + Pedals + Shifter, defaulting to Simagic Wheel, Pedals &amp; Shifter).
/// </summary>
public sealed class ControllerAssignmentSettings : System.ComponentModel.INotifyPropertyChanged
{
    public const string DefaultFlightStickLabel = "Auto (Prefer MOZA AB9)";
    public const string DefaultFlightThrottleLabel = "Auto (Prefer VKB STECS)";
    public const string DefaultRacingWheelLabel = "Auto (Prefer Simagic Wheel)";
    public const string DefaultRacingPedalsLabel = "Auto (Prefer Simagic Pedals)";
    public const string DefaultRacingShifterLabel = "Auto (Prefer Simagic Shifter)";
    public const string NoneLabel = "None / Disabled";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private string _flightStickDevice = DefaultFlightStickLabel;
    private string _flightThrottleDevice = DefaultFlightThrottleLabel;
    private string _racingWheelDevice = DefaultRacingWheelLabel;
    private string _racingPedalsDevice = DefaultRacingPedalsLabel;
    private string _racingShifterDevice = DefaultRacingShifterLabel;

    public string FlightStickDevice { get => _flightStickDevice; set => SetField(ref _flightStickDevice, string.IsNullOrWhiteSpace(value) ? DefaultFlightStickLabel : value); }
    public string FlightThrottleDevice { get => _flightThrottleDevice; set => SetField(ref _flightThrottleDevice, string.IsNullOrWhiteSpace(value) ? DefaultFlightThrottleLabel : value); }
    public string RacingWheelDevice { get => _racingWheelDevice; set => SetField(ref _racingWheelDevice, string.IsNullOrWhiteSpace(value) ? DefaultRacingWheelLabel : value); }
    public string RacingPedalsDevice { get => _racingPedalsDevice; set => SetField(ref _racingPedalsDevice, string.IsNullOrWhiteSpace(value) ? DefaultRacingPedalsLabel : value); }
    public string RacingShifterDevice { get => _racingShifterDevice; set => SetField(ref _racingShifterDevice, string.IsNullOrWhiteSpace(value) ? DefaultRacingShifterLabel : value); }

    public ControllerAssignmentSettings Clone() => new()
    {
        _flightStickDevice = _flightStickDevice,
        _flightThrottleDevice = _flightThrottleDevice,
        _racingWheelDevice = _racingWheelDevice,
        _racingPedalsDevice = _racingPedalsDevice,
        _racingShifterDevice = _racingShifterDevice
    };

    public void CopyFrom(ControllerAssignmentSettings source)
    {
        if (source == null)
            return;
        FlightStickDevice = source.FlightStickDevice;
        FlightThrottleDevice = source.FlightThrottleDevice;
        RacingWheelDevice = source.RacingWheelDevice;
        RacingPedalsDevice = source.RacingPedalsDevice;
        RacingShifterDevice = source.RacingShifterDevice;
    }

    public void Sanitize()
    {
        if (string.IsNullOrWhiteSpace(_flightStickDevice)) _flightStickDevice = DefaultFlightStickLabel;
        if (string.IsNullOrWhiteSpace(_flightThrottleDevice)) _flightThrottleDevice = DefaultFlightThrottleLabel;
        if (string.IsNullOrWhiteSpace(_racingWheelDevice)) _racingWheelDevice = DefaultRacingWheelLabel;
        if (string.IsNullOrWhiteSpace(_racingPedalsDevice)) _racingPedalsDevice = DefaultRacingPedalsLabel;
        if (string.IsNullOrWhiteSpace(_racingShifterDevice)) _racingShifterDevice = DefaultRacingShifterLabel;
    }

    public static bool IsAutoSelection(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.StartsWith("Auto (", StringComparison.OrdinalIgnoreCase);

    public static bool IsDisabledSelection(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Equals(NoneLabel, StringComparison.OrdinalIgnoreCase);

    private void SetField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
    }
}

/// <summary>
/// DirectInput Force Feedback (FFB) settings for force-feedback flight stick bases (MOZA AB9 / AB6)
/// and driving steering wheels + pedals (Simagic Wheel &amp; Pedals).
/// Never overrides MOZA Cockpit / SimPro Manager's centering spring or damping — layers additive effects
/// within a strict hardware torque safety cap.
/// </summary>
public sealed class StickFfbSettings : System.ComponentModel.INotifyPropertyChanged
{
    public const string AutoDetectDeviceLabel = "Auto (Prefer MOZA AB9)";
    public const string AutoDetectWheelLabel = "Auto (Prefer Simagic Wheel)";
    public const string AutoDetectPedalsLabel = "Auto (Prefer Simagic Pedals)";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private bool _enabled = true;
    private string _preferredDeviceName = AutoDetectDeviceLabel;
    private string _secondaryPedalsDeviceName = AutoDetectPedalsLabel;
    private bool _enablePedalHaptics = true;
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
    public string SecondaryPedalsDeviceName { get => _secondaryPedalsDeviceName; set => SetField(ref _secondaryPedalsDeviceName, string.IsNullOrWhiteSpace(value) ? AutoDetectPedalsLabel : value); }
    public bool EnablePedalHaptics { get => _enablePedalHaptics; set => SetField(ref _enablePedalHaptics, value); }

    /// <summary>
    /// Conservative master force multiplier (default 40%, internally safety-capped at 75% DI max).
    /// </summary>
    public float MasterGain { get => _masterGain; set => SetField(ref _masterGain, value); }
    public float GunRecoilGain { get => _gunRecoilGain; set => SetField(ref _gunRecoilGain, value); }
    public float MissileKickGain { get => _missileKickGain; set => SetField(ref _missileKickGain, value); }
    public float BoostRumbleGain { get => _boostRumbleGain; set => SetField(ref _boostRumbleGain, value); }
    /// <summary>
    /// Independent sustained afterburner / turbo vibration strength after the initial kick (0 = OFF).
    /// </summary>
    public float BoostSustainGain { get => _boostSustainGain; set => SetField(ref _boostSustainGain, value); }
    /// <summary>
    /// Engine RPM vibration strength on the stick or wheel (kept as EngineAndBuffetGain for backward-compatible config loading).
    /// </summary>
    public float EngineAndBuffetGain { get => _engineAndBuffetGain; set => SetField(ref _engineAndBuffetGain, value); }
    /// <summary>
    /// Independent Drift / High-G / Skid buffet vibration strength on the stick or wheel (0 = OFF).
    /// </summary>
    public float BuffetGain { get => _buffetGain; set => SetField(ref _buffetGain, value); }
    public float DynamicGLoadGain { get => _dynamicGLoadGain; set => SetField(ref _dynamicGLoadGain, value); }
    public bool InvertPitchForce { get => _invertPitchForce; set => SetField(ref _invertPitchForce, value); }

    public StickFfbSettings Clone() => new()
    {
        _enabled = _enabled,
        _preferredDeviceName = _preferredDeviceName,
        _secondaryPedalsDeviceName = _secondaryPedalsDeviceName,
        _enablePedalHaptics = _enablePedalHaptics,
        _masterGain = _masterGain,
        _gunRecoilGain = _gunRecoilGain,
        _missileKickGain = _missileKickGain,
        _boostRumbleGain = _boostRumbleGain,
        _boostSustainGain = _boostSustainGain,
        _engineAndBuffetGain = _engineAndBuffetGain,
        _buffetGain = _buffetGain,
        _dynamicGLoadGain = _dynamicGLoadGain,
        _invertPitchForce = _invertPitchForce
    };

    public void CopyFrom(StickFfbSettings source)
    {
        Enabled = source.Enabled;
        PreferredDeviceName = source.PreferredDeviceName;
        SecondaryPedalsDeviceName = source.SecondaryPedalsDeviceName;
        EnablePedalHaptics = source.EnablePedalHaptics;
        MasterGain = source.MasterGain;
        GunRecoilGain = source.GunRecoilGain;
        MissileKickGain = source.MissileKickGain;
        BoostRumbleGain = source.BoostRumbleGain;
        BoostSustainGain = source.BoostSustainGain;
        EngineAndBuffetGain = source.EngineAndBuffetGain;
        BuffetGain = source.BuffetGain;
        DynamicGLoadGain = source.DynamicGLoadGain;
        InvertPitchForce = source.InvertPitchForce;
    }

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

    public ImpactDetectionSettings Clone() => new()
    {
        _enabled = _enabled,
        _mode = _mode,
        _requireGameFocus = _requireGameFocus,
        _suppressDuringSelfFire = _suppressDuringSelfFire,
        _audioSensitivity = _audioSensitivity,
        _screenFlashSensitivity = _screenFlashSensitivity,
        _shieldDropThresholdPct = _shieldDropThresholdPct,
        _motionHitStrength = _motionHitStrength,
        _buttKickerHitStrength = _buttKickerHitStrength,
        _stickFfbHitStrength = _stickFfbHitStrength,
        PerGameShieldRegions = new Dictionary<string, NormalizedScreenRect>(PerGameShieldRegions, StringComparer.OrdinalIgnoreCase)
    };

    public void CopyFrom(ImpactDetectionSettings source)
    {
        Enabled = source.Enabled;
        Mode = source.Mode;
        RequireGameFocus = source.RequireGameFocus;
        SuppressDuringSelfFire = source.SuppressDuringSelfFire;
        AudioSensitivity = source.AudioSensitivity;
        ScreenFlashSensitivity = source.ScreenFlashSensitivity;
        ShieldDropThresholdPct = source.ShieldDropThresholdPct;
        MotionHitStrength = source.MotionHitStrength;
        ButtKickerHitStrength = source.ButtKickerHitStrength;
        StickFfbHitStrength = source.StickFfbHitStrength;
        if (source.PerGameShieldRegions != null)
        {
            foreach (var kvp in source.PerGameShieldRegions)
                PerGameShieldRegions[kvp.Key] = kvp.Value;
        }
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
/// Auto-saved per-game tuning snapshot preserving Motion Rig, ButtKicker, Output Gate,
/// Stick FFB (MOZA AB9), and Hybrid Impact Detection settings independently per game Id.
/// </summary>
public sealed class PerGameTuningProfile
{
    public string GameId { get; set; } = string.Empty;
    public string ProfileName { get; set; } = string.Empty;
    public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
    public MotionTuningSettings Tuning { get; set; } = new();
    public StickFfbSettings StickFfb { get; set; } = new();
    public ImpactDetectionSettings Impact { get; set; } = new();

    public PerGameTuningProfile Clone() => new()
    {
        GameId = GameId,
        ProfileName = ProfileName,
        SavedAtUtc = SavedAtUtc,
        Tuning = (Tuning ?? new MotionTuningSettings()).Clone(),
        StickFfb = (StickFfb ?? new StickFfbSettings()).Clone(),
        Impact = (Impact ?? new ImpactDetectionSettings()).Clone()
    };
}

public sealed class HookSettings
{
    public int MameTcpPort { get; set; } = 20790;
    public int ExternalUdpPort { get; set; } = 20791;
    public string MameInstallPath { get; set; } = @"C:\MAME";

    /// <summary>
    /// Tunable safety, smoothing, slew-rate, and gain configuration for the OutRun 6-variable MVP motion profile.
    /// </summary>
    public OutRunMotionProfileSettings OutRunMvp { get; set; } = new();
}

/// <summary>
/// Configurable gains, smoothing factors, slew-rate limits, clamps, and crash cooldowns
/// for the OutRun 6-variable MVP motion profile (speed, curvature, slope, offroad_flag, crash_flag, gear).
/// </summary>
public sealed class OutRunMotionProfileSettings : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private bool _enabled = true;
    private float _maxSpeedKmh = 293f;
    private float _globalGain = 0.38f;

    // Physical axis scaling at normalized +/-1.0 (before GlobalGain = 0.38 and TelemetryEngine MasterGain = 0.70)
    private float _maxRollDeg = 32.0f;
    private float _maxPitchDeg = 26.0f;
    private float _maxSwayG = 2.80f;
    private float _maxSurgeG = 2.60f;
    private float _maxHeaveG = 2.00f;
    private float _surgePitchWeight = 0.78f;
    private float _slopePitchWeight = 0.45f;
    private float _accelNormDivisor = 0.50f;

    // Exponential low-pass smoothing alphas (referenced to 60 Hz, dt-compensated)
    private float _rollSmoothingAlpha = 0.18f;
    private float _pitchSmoothingAlpha = 0.18f;
    private float _surgeSmoothingAlpha = 0.20f;
    private float _swaySmoothingAlpha = 0.20f;
    private float _heaveSmoothingAlpha = 0.28f;

    // Hard slew-rate limiters (max normalized delta per second on each axis)
    private float _rollSlewPerSec = 2.6f;
    private float _pitchSlewPerSec = 2.4f;
    private float _surgeSlewPerSec = 3.0f;
    private float _swaySlewPerSec = 2.8f;
    private float _heaveSlewPerSec = 4.5f;

    // Off-road vertical chatter (scaled by speed when offroad_flag == 1)
    private float _offRoadChatterAmplitude = 0.32f;
    private float _offRoadChatterFreqHz = 18.0f;

    // Crash rising-edge damped impulse & cooldown (prevents repeated slams during flip/spinout)
    private float _crashPeakAmplitude = 0.55f;
    private float _crashDurationSeconds = 0.24f;
    private float _crashCooldownSeconds = 0.65f;

    // Gear shift (0 <-> 1) subtle surge pulse + ButtKicker/ShakeIt cue
    private float _shiftKickSurgeAmplitude = 0.22f;
    private float _shiftKickDurationSeconds = 0.11f;
    private float _shiftKickButtKickerImpulse = 0.75f;

    // Paused / attract / zero-speed / stale-frame smooth decay gate
    private float _staleStreamTimeoutSeconds = 0.40f;
    private float _zeroSpeedThreshold = 0.005f;
    private float _decayRatePerSec = 4.5f;

    // Incoming packet sanity bounds (out-of-range/NaN packets are dropped before entering filter)
    private float _maxValidSpeed = 1.50f;
    private float _maxValidAxisMagnitude = 1.50f;

    public bool Enabled { get => _enabled; set => SetField(ref _enabled, value); }
    public float MaxSpeedKmh { get => _maxSpeedKmh; set => SetField(ref _maxSpeedKmh, value); }
    public float GlobalGain { get => _globalGain; set => SetField(ref _globalGain, value); }

    public float MaxRollDeg { get => _maxRollDeg; set => SetField(ref _maxRollDeg, value); }
    public float MaxPitchDeg { get => _maxPitchDeg; set => SetField(ref _maxPitchDeg, value); }
    public float MaxSwayG { get => _maxSwayG; set => SetField(ref _maxSwayG, value); }
    public float MaxSurgeG { get => _maxSurgeG; set => SetField(ref _maxSurgeG, value); }
    public float MaxHeaveG { get => _maxHeaveG; set => SetField(ref _maxHeaveG, value); }
    public float SurgePitchWeight { get => _surgePitchWeight; set => SetField(ref _surgePitchWeight, value); }
    public float SlopePitchWeight { get => _slopePitchWeight; set => SetField(ref _slopePitchWeight, value); }
    public float AccelNormDivisor { get => _accelNormDivisor; set => SetField(ref _accelNormDivisor, value); }

    public float RollSmoothingAlpha { get => _rollSmoothingAlpha; set => SetField(ref _rollSmoothingAlpha, value); }
    public float PitchSmoothingAlpha { get => _pitchSmoothingAlpha; set => SetField(ref _pitchSmoothingAlpha, value); }
    public float SurgeSmoothingAlpha { get => _surgeSmoothingAlpha; set => SetField(ref _surgeSmoothingAlpha, value); }
    public float SwaySmoothingAlpha { get => _swaySmoothingAlpha; set => SetField(ref _swaySmoothingAlpha, value); }
    public float HeaveSmoothingAlpha { get => _heaveSmoothingAlpha; set => SetField(ref _heaveSmoothingAlpha, value); }

    public float RollSlewPerSec { get => _rollSlewPerSec; set => SetField(ref _rollSlewPerSec, value); }
    public float PitchSlewPerSec { get => _pitchSlewPerSec; set => SetField(ref _pitchSlewPerSec, value); }
    public float SurgeSlewPerSec { get => _surgeSlewPerSec; set => SetField(ref _surgeSlewPerSec, value); }
    public float SwaySlewPerSec { get => _swaySlewPerSec; set => SetField(ref _swaySlewPerSec, value); }
    public float HeaveSlewPerSec { get => _heaveSlewPerSec; set => SetField(ref _heaveSlewPerSec, value); }

    public float OffRoadChatterAmplitude { get => _offRoadChatterAmplitude; set => SetField(ref _offRoadChatterAmplitude, value); }
    public float OffRoadChatterFreqHz { get => _offRoadChatterFreqHz; set => SetField(ref _offRoadChatterFreqHz, value); }

    public float CrashPeakAmplitude { get => _crashPeakAmplitude; set => SetField(ref _crashPeakAmplitude, value); }
    public float CrashDurationSeconds { get => _crashDurationSeconds; set => SetField(ref _crashDurationSeconds, value); }
    public float CrashCooldownSeconds { get => _crashCooldownSeconds; set => SetField(ref _crashCooldownSeconds, value); }

    public float ShiftKickSurgeAmplitude { get => _shiftKickSurgeAmplitude; set => SetField(ref _shiftKickSurgeAmplitude, value); }
    public float ShiftKickDurationSeconds { get => _shiftKickDurationSeconds; set => SetField(ref _shiftKickDurationSeconds, value); }
    public float ShiftKickButtKickerImpulse { get => _shiftKickButtKickerImpulse; set => SetField(ref _shiftKickButtKickerImpulse, value); }

    public float StaleStreamTimeoutSeconds { get => _staleStreamTimeoutSeconds; set => SetField(ref _staleStreamTimeoutSeconds, value); }
    public float ZeroSpeedThreshold { get => _zeroSpeedThreshold; set => SetField(ref _zeroSpeedThreshold, value); }
    public float DecayRatePerSec { get => _decayRatePerSec; set => SetField(ref _decayRatePerSec, value); }

    public float MaxValidSpeed { get => _maxValidSpeed; set => SetField(ref _maxValidSpeed, value); }
    public float MaxValidAxisMagnitude { get => _maxValidAxisMagnitude; set => SetField(ref _maxValidAxisMagnitude, value); }

    private void SetField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
    }
}

/// <summary>
/// Centralized ButtKicker / tactile bass-shaker tuning &amp; hardware-protection configuration.
/// Keeps every tactile effect's frequency band, gain, damped attack/decay envelope, re-trigger cooldown,
/// chatter low-pass cap, pause/idle decay gate, and master soft-limiter ceiling in one place.
/// </summary>
public sealed class ButtKickerTactileSettings : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    // ── Master Soft Limiter & Safety Gate (Combined Output Normalized [0.0, 1.0]) ──
    private float _masterOutputCeiling = 0.85f;
    private float _softLimiterKnee = 0.68f;
    private float _pauseIdleDecayRatePerSec = 8.0f;
    private float _staleTelemetryTimeoutSeconds = 0.40f;
    private float _chatterLowPassCutoffHz = 70.0f;
    private bool _disableBinaryAbsClackWhenSuspensionActive = true;

    // ── Safe Frequency Bands (Hz) ──
    // Impacts / Shifts / Crashes: 28–42 Hz (never < 25 Hz to avoid mechanical piston bottoming-out)
    private float _hitImpactFreqHz = 29.0f;
    private float _crashThumpFreqHz = 30.0f;
    private float _missileThumpFreqHz = 31.0f;
    private float _gearShiftThumpFreqHz = 32.0f;
    private float _turboKickFreqHz = 34.0f;
    private float _primaryGunFreqHz = 38.0f;

    // Continuous Engine / Speed / Ambient Hums: 35–55 Hz (staggered so simultaneous effects never stack on identical Hz)
    private float _engineRpmFreqMinHz = 36.0f;
    private float _engineRpmFreqMaxHz = 46.0f;
    private float _speedRoadFreqMinHz = 43.0f;
    private float _speedRoadFreqMaxHz = 53.0f;
    private float _driftBuffetFreqHz = 48.0f;
    private float _afterburnerSustainFreqHz = 52.0f;

    // Synthesized Chatter / Rumble: capped <= 65–75 Hz (smooth sinusoids + LPF, zero rectified Abs(Sin) rattle)
    private float _offRoadChatterFreqHz = 58.0f;
    private float _tireSkidChatterFreqHz = 64.0f;

    // ── Normalized Per-Effect Base Gains (scaled by user sliders & HapticsStrength before master limiter) ──
    private float _engineRpmGainRacing = 0.30f;
    private float _engineRpmGainFlight = 0.48f;
    private float _speedRoadGain = 0.42f;
    private float _tireSkidGain = 0.38f;
    private float _offRoadGain = 0.46f;
    private float _crashImpactGain = 0.56f;
    private float _gearShiftGain = 0.35f;
    private float _turboKickGain = 0.54f;
    private float _primaryGunGain = 0.52f;
    private float _missileLaunchGain = 0.56f;
    private float _afterburnerSustainGain = 0.46f;
    private float _driftBuffetGain = 0.40f;
    private float _hitImpactGain = 0.65f;

    // ── Damped Impulse Envelopes (Attack: 15–20 ms raised-cosine; Decay: crisp 62 ms shift thump, 115–240 ms impacts) ──
    private float _crashAttackMs = 16.0f;
    private float _crashDecayMs = 220.0f;
    private float _gearShiftAttackMs = 18.0f;
    private float _gearShiftDecayMs = 62.0f;
    private float _turboKickAttackMs = 18.0f;
    private float _turboKickDecayMs = 175.0f;
    private float _primaryGunAttackMs = 16.0f;
    private float _primaryGunDecayMs = 115.0f;
    private float _missileAttackMs = 18.0f;
    private float _missileDecayMs = 240.0f;
    private float _hitImpactAttackMs = 15.0f;
    private float _hitImpactDecayMs = 210.0f;

    // Continuous effect smooth onset/release times (prevents binary toggle clicks)
    private float _continuousAttackMs = 35.0f;
    private float _continuousReleaseMs = 120.0f;

    // ── Minimum Re-Trigger Cooldowns (ms) — prevents rapid-fire transducer machine-gunning ──
    private float _gearShiftCooldownMs = 280.0f;
    private float _smallBumpCooldownMs = 180.0f;
    private float _primaryGunCooldownMs = 150.0f;
    private float _turboKickCooldownMs = 250.0f;
    private float _crashCooldownMs = 650.0f;
    private float _hitImpactCooldownMs = 250.0f;
    private float _missileCooldownMs = 750.0f;

    public float MasterOutputCeiling { get => _masterOutputCeiling; set => SetField(ref _masterOutputCeiling, value); }
    public float SoftLimiterKnee { get => _softLimiterKnee; set => SetField(ref _softLimiterKnee, value); }
    public float PauseIdleDecayRatePerSec { get => _pauseIdleDecayRatePerSec; set => SetField(ref _pauseIdleDecayRatePerSec, value); }
    public float StaleTelemetryTimeoutSeconds { get => _staleTelemetryTimeoutSeconds; set => SetField(ref _staleTelemetryTimeoutSeconds, value); }
    public float ChatterLowPassCutoffHz { get => _chatterLowPassCutoffHz; set => SetField(ref _chatterLowPassCutoffHz, value); }
    public bool DisableBinaryAbsClackWhenSuspensionActive { get => _disableBinaryAbsClackWhenSuspensionActive; set => SetField(ref _disableBinaryAbsClackWhenSuspensionActive, value); }

    public float HitImpactFreqHz { get => _hitImpactFreqHz; set => SetField(ref _hitImpactFreqHz, value); }
    public float CrashThumpFreqHz { get => _crashThumpFreqHz; set => SetField(ref _crashThumpFreqHz, value); }
    public float MissileThumpFreqHz { get => _missileThumpFreqHz; set => SetField(ref _missileThumpFreqHz, value); }
    public float GearShiftThumpFreqHz { get => _gearShiftThumpFreqHz; set => SetField(ref _gearShiftThumpFreqHz, value); }
    public float TurboKickFreqHz { get => _turboKickFreqHz; set => SetField(ref _turboKickFreqHz, value); }
    public float PrimaryGunFreqHz { get => _primaryGunFreqHz; set => SetField(ref _primaryGunFreqHz, value); }

    public float EngineRpmFreqMinHz { get => _engineRpmFreqMinHz; set => SetField(ref _engineRpmFreqMinHz, value); }
    public float EngineRpmFreqMaxHz { get => _engineRpmFreqMaxHz; set => SetField(ref _engineRpmFreqMaxHz, value); }
    public float SpeedRoadFreqMinHz { get => _speedRoadFreqMinHz; set => SetField(ref _speedRoadFreqMinHz, value); }
    public float SpeedRoadFreqMaxHz { get => _speedRoadFreqMaxHz; set => SetField(ref _speedRoadFreqMaxHz, value); }
    public float DriftBuffetFreqHz { get => _driftBuffetFreqHz; set => SetField(ref _driftBuffetFreqHz, value); }
    public float AfterburnerSustainFreqHz { get => _afterburnerSustainFreqHz; set => SetField(ref _afterburnerSustainFreqHz, value); }

    public float OffRoadChatterFreqHz { get => _offRoadChatterFreqHz; set => SetField(ref _offRoadChatterFreqHz, value); }
    public float TireSkidChatterFreqHz { get => _tireSkidChatterFreqHz; set => SetField(ref _tireSkidChatterFreqHz, value); }

    public float EngineRpmGainRacing { get => _engineRpmGainRacing; set => SetField(ref _engineRpmGainRacing, value); }
    public float EngineRpmGainFlight { get => _engineRpmGainFlight; set => SetField(ref _engineRpmGainFlight, value); }
    public float SpeedRoadGain { get => _speedRoadGain; set => SetField(ref _speedRoadGain, value); }
    public float TireSkidGain { get => _tireSkidGain; set => SetField(ref _tireSkidGain, value); }
    public float OffRoadGain { get => _offRoadGain; set => SetField(ref _offRoadGain, value); }
    public float CrashImpactGain { get => _crashImpactGain; set => SetField(ref _crashImpactGain, value); }
    public float GearShiftGain { get => _gearShiftGain; set => SetField(ref _gearShiftGain, value); }
    public float TurboKickGain { get => _turboKickGain; set => SetField(ref _turboKickGain, value); }
    public float PrimaryGunGain { get => _primaryGunGain; set => SetField(ref _primaryGunGain, value); }
    public float MissileLaunchGain { get => _missileLaunchGain; set => SetField(ref _missileLaunchGain, value); }
    public float AfterburnerSustainGain { get => _afterburnerSustainGain; set => SetField(ref _afterburnerSustainGain, value); }
    public float DriftBuffetGain { get => _driftBuffetGain; set => SetField(ref _driftBuffetGain, value); }
    public float HitImpactGain { get => _hitImpactGain; set => SetField(ref _hitImpactGain, value); }

    public float CrashAttackMs { get => _crashAttackMs; set => SetField(ref _crashAttackMs, value); }
    public float CrashDecayMs { get => _crashDecayMs; set => SetField(ref _crashDecayMs, value); }
    public float GearShiftAttackMs { get => _gearShiftAttackMs; set => SetField(ref _gearShiftAttackMs, value); }
    public float GearShiftDecayMs { get => _gearShiftDecayMs; set => SetField(ref _gearShiftDecayMs, value); }
    public float TurboKickAttackMs { get => _turboKickAttackMs; set => SetField(ref _turboKickAttackMs, value); }
    public float TurboKickDecayMs { get => _turboKickDecayMs; set => SetField(ref _turboKickDecayMs, value); }
    public float PrimaryGunAttackMs { get => _primaryGunAttackMs; set => SetField(ref _primaryGunAttackMs, value); }
    public float PrimaryGunDecayMs { get => _primaryGunDecayMs; set => SetField(ref _primaryGunDecayMs, value); }
    public float MissileAttackMs { get => _missileAttackMs; set => SetField(ref _missileAttackMs, value); }
    public float MissileDecayMs { get => _missileDecayMs; set => SetField(ref _missileDecayMs, value); }
    public float HitImpactAttackMs { get => _hitImpactAttackMs; set => SetField(ref _hitImpactAttackMs, value); }
    public float HitImpactDecayMs { get => _hitImpactDecayMs; set => SetField(ref _hitImpactDecayMs, value); }

    public float ContinuousAttackMs { get => _continuousAttackMs; set => SetField(ref _continuousAttackMs, value); }
    public float ContinuousReleaseMs { get => _continuousReleaseMs; set => SetField(ref _continuousReleaseMs, value); }

    public float GearShiftCooldownMs { get => _gearShiftCooldownMs; set => SetField(ref _gearShiftCooldownMs, value); }
    public float SmallBumpCooldownMs { get => _smallBumpCooldownMs; set => SetField(ref _smallBumpCooldownMs, value); }
    public float PrimaryGunCooldownMs { get => _primaryGunCooldownMs; set => SetField(ref _primaryGunCooldownMs, value); }
    public float TurboKickCooldownMs { get => _turboKickCooldownMs; set => SetField(ref _turboKickCooldownMs, value); }
    public float CrashCooldownMs { get => _crashCooldownMs; set => SetField(ref _crashCooldownMs, value); }
    public float HitImpactCooldownMs { get => _hitImpactCooldownMs; set => SetField(ref _hitImpactCooldownMs, value); }
    public float MissileCooldownMs { get => _missileCooldownMs; set => SetField(ref _missileCooldownMs, value); }

    private void SetField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
    }
}

public sealed class SimHubOutputSettings : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private string _host = "127.0.0.1";
    private int _port = 20780;
    private int _targetHz = 100;
    private bool _outputEnabled = false;
    private uint _gameSignature = 0;
    private uint _telemetrySignature = 0;
    private ushort _layoutMajorVersion = 1;
    private ushort _layoutMinorVersion = 0;
    private string _simHubInstallPath = @"C:\Program Files (x86)\SimHub";
    private string _definitionFilePath = string.Empty;

    public string Host { get => _host; set => SetField(ref _host, value ?? "127.0.0.1"); }
    public int Port { get => _port; set => SetField(ref _port, value); }
    public int TargetHz { get => _targetHz; set => SetField(ref _targetHz, value); }

    /// <summary>
    /// Defaults to false (Safe Standby) on first launch so the motion rig never moves unexpectedly on startup.
    /// </summary>
    public bool OutputEnabled { get => _outputEnabled; set => SetField(ref _outputEnabled, value); }

    /// <summary>
    /// Loaded automatically from StarWarsSquadrons.simdef after running Sync with SimHub,
    /// or entered manually from SimHub's External Sim Editor.
    /// </summary>
    public uint GameSignature { get => _gameSignature; set => SetField(ref _gameSignature, value); }
    public uint TelemetrySignature { get => _telemetrySignature; set => SetField(ref _telemetrySignature, value); }
    public ushort LayoutMajorVersion { get => _layoutMajorVersion; set => SetField(ref _layoutMajorVersion, value); }
    public ushort LayoutMinorVersion { get => _layoutMinorVersion; set => SetField(ref _layoutMinorVersion, value); }

    public string SimHubInstallPath { get => _simHubInstallPath; set => SetField(ref _simHubInstallPath, value ?? string.Empty); }
    public string DefinitionFilePath { get => _definitionFilePath; set => SetField(ref _definitionFilePath, value ?? string.Empty); }

    private void SetField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
    }
}

public sealed class AppConfig
{
    public const int CurrentSchemaVersion = 5;

    private readonly object _saveLock = new();

    public int ConfigSchemaVersion { get; set; } = CurrentSchemaVersion;
    public string ActiveGameId { get; set; } = "sw_squadrons";
    public bool AutoSwitchRunningGame { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public AppStartupWindowMode StartupWindowMode { get; set; } = AppStartupWindowMode.Normal;
    public bool MinimizeToSystemTray { get; set; } = true;
    public bool IsSidebarCollapsed { get; set; } = false;

    /// <summary>
    /// Global physical ButtKicker / bass-shaker hardware layout &amp; SimHub ShakeIt channel routing,
    /// persisted once across all games rather than per-game.
    /// </summary>
    public ButtKickerLayoutMode GlobalButtKickerLayout { get; set; } = ButtKickerLayoutMode.SingleUnderSeat;
    public bool GlobalEnableEngineRpmVibration { get; set; } = true;
    public bool GlobalEnableBoostGearKick { get; set; } = true;
    public bool GlobalEnableWeaponAbsHaptics { get; set; } = true;
    public bool GlobalEnableSuspensionHaptics { get; set; } = true;
    public bool GlobalEnableSpeedRoadRumble { get; set; } = true;

    /// <summary>
    /// Optional eyes-free / VR cockpit audio notifications alongside Motion Activated / Deactivated.
    /// </summary>
    public bool VoiceAlertGameSwitched { get; set; } = false;
    public bool VoiceAlertEmergencyStop { get; set; } = true;

    /// <summary>
    /// Shows a branded non-focus-stealing bottom-right desktop popup whenever Motion Forge
    /// automatically switches profiles (via running game detection or MAME ROM detection).
    /// </summary>
    public bool ShowProfileSwitchPopup { get; set; } = true;

    /// <summary>
    /// Pinned favorite and recently played game profile IDs for the grouped, searchable Game Picker.
    /// </summary>
    public List<string> FavoriteGameIds { get; set; } = new();
    public List<string> RecentGameIds { get; set; } = new();

    public TelemetrySourceMode ActiveSource { get; set; } = TelemetrySourceMode.ControllerPhysics;
    public Dictionary<string, TelemetrySourceMode> PerGameConnectionModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Dynamically discovered MAME games (beyond the built-in catalog) persisted so each MAME game keeps
    /// its own selectable profile entry in the GAME dropdown across restarts.
    /// </summary>
    public List<CustomMameGameEntry> CustomMameGames { get; set; } = new();

    /// <summary>
    /// Per-game auto-saved tuning snapshots (Motion + ButtKicker + Stick/Wheel FFB + Impact Detection) keyed by game Id.
    /// </summary>
    public Dictionary<string, PerGameTuningProfile> PerGameTuningProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Per-game auto-saved controller device assignments (Flight Stick + Throttle for flight sims;
    /// Steering Wheel + Pedals + Shifter for driving games) keyed by game Id.
    /// </summary>
    public Dictionary<string, ControllerAssignmentSettings> PerGameControllers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Per-ship (per-vehicle) autosaved joystick / HOTAS configurations keyed by "{gameId}::{shipPresetName}".
    /// </summary>
    public Dictionary<string, HotasBindingSettings> PerShipHotasProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Remembers the last selected ship/vehicle preset for each game so switching back restores your exact ship.
    /// </summary>
    public Dictionary<string, string> PerGameLastShipPreset { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Remembers the last selected Test Rig Simulator maneuver per game (falls back to genre default when not set).
    /// </summary>
    public Dictionary<string, SimulatorManeuver> PerGameLastManeuver { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public SimHubOutputSettings SimHub { get; set; } = new();
    public MotionTuningSettings Tuning { get; set; } = new();
    public PointerChainProfile MemoryProfile { get; set; } = new();
    public HotasBindingSettings Hotas { get; set; } = new();
    public ControllerAssignmentSettings Controllers { get; set; } = new();
    public StickFfbSettings StickFfb { get; set; } = new();
    public ImpactDetectionSettings Impact { get; set; } = new();
    public HookSettings Hooks { get; set; } = new();
    public ButtKickerTactileSettings Tactile { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public const string MameGameId = "mame_arcade_racing";
    public const string MameFlightGameId = "mame_arcade_flight";

    public static bool IsMameGameId(string? gameId) =>
        !string.IsNullOrWhiteSpace(gameId) &&
        gameId.Trim().StartsWith("mame_", StringComparison.OrdinalIgnoreCase);

    public static bool IsGenericMameGameId(string? gameId) =>
        !string.IsNullOrWhiteSpace(gameId) &&
        (gameId.Trim().Equals(MameGameId, StringComparison.OrdinalIgnoreCase) ||
         gameId.Trim().Equals(MameFlightGameId, StringComparison.OrdinalIgnoreCase));

    public void SaveActiveControllersProfile(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId))
            return;

        Controllers.Sanitize();
        PerGameControllers[gameId.Trim()] = Controllers.Clone();
    }

    public bool SwitchGameControllersProfile(string outgoingGameId, string targetGameId, bool saveOutgoing = true)
    {
        if (saveOutgoing && !string.IsNullOrWhiteSpace(outgoingGameId))
            SaveActiveControllersProfile(outgoingGameId);

        if (string.IsNullOrWhiteSpace(targetGameId))
            return false;

        string targetKey = targetGameId.Trim();
        if (PerGameControllers.TryGetValue(targetKey, out var saved) && saved != null)
        {
            saved.Sanitize();
            Controllers.CopyFrom(saved);
            return true;
        }

        // First visit to a dedicated per-game MAME profile (e.g. "mame_outrun"): inherit saved generic MAME controller assignments if present
        if (IsMameGameId(targetKey) && !IsGenericMameGameId(targetKey))
        {
            string romToken = targetKey["mame_".Length..];
            var romInfo = Sources.MameRomCatalog.Resolve(romToken);
            string baseMameKey = romInfo.Genre.IsGroundVehicle() ? MameGameId : MameFlightGameId;
            if (PerGameControllers.TryGetValue(baseMameKey, out var baseCtrl) && baseCtrl != null)
            {
                baseCtrl.Sanitize();
                Controllers.CopyFrom(baseCtrl);
                PerGameControllers[targetKey] = baseCtrl.Clone();
                return true;
            }
        }

        // First visit to this game: initialize clean genre defaults (MOZA AB9 + VKB STECS / Simagic Wheel + Pedals + Shifter)
        var defaults = new ControllerAssignmentSettings();
        Controllers.CopyFrom(defaults);
        PerGameControllers[targetKey] = defaults.Clone();
        return false;
    }

    /// <summary>
    /// Applies tailored controller &amp; FFB defaults for a first-time game profile (only when no saved
    /// per-game selection exists yet): Racing profiles cater to Simagic Wheel, Pedals &amp; Shifter (with Wheel &amp; Pedals FFB);
    /// Flight/Space profiles cater to MOZA AB9 Stick &amp; VKB STECS Throttle (with AB9 Stick FFB).
    /// </summary>
    public static void ApplyGenreControllerDefaults(
        HotasBindingSettings hotas,
        StickFfbSettings? stickFfb,
        GameGenre genre,
        bool? defaultInvertPitch = null,
        bool? defaultInvertRoll = null)
    {
        if (genre.IsGroundVehicle())
        {
            // Simagic Wheel, Pedals & Shifter defaults: tight 2% deadzone, non-inverted pedals/wheel, Wheel & Pedals FFB on Simagic
            hotas.RollAxis = 0;      // Steering Wheel X
            hotas.ThrottleAxis = 2;  // Gas Pedal Z (or separate Simagic Pedals DI axis)
            hotas.BrakeAxis = 4;     // Brake Pedal U (or separate Simagic Pedals DI axis)
            hotas.Deadzone = 0.02f;
            hotas.InvertPitchAxis = defaultInvertPitch ?? false;
            hotas.InvertRollAxis = defaultInvertRoll ?? false;
            hotas.InvertThrottleAxis = false;
            hotas.InvertBrakeAxis = false;
            if (stickFfb != null)
            {
                stickFfb.Enabled = true;
                stickFfb.PreferredDeviceName = StickFfbSettings.AutoDetectWheelLabel;
                stickFfb.SecondaryPedalsDeviceName = StickFfbSettings.AutoDetectPedalsLabel;
                stickFfb.EnablePedalHaptics = true;
            }
        }
        else
        {
            // MOZA AB9 & VKB STECS defaults: flight stick axes, inverted throttle lever, Direct Stick Cueing, AB9 FFB enabled
            hotas.PitchAxis = 1;
            hotas.RollAxis = 0;
            hotas.YawAxis = 3;
            hotas.ThrottleAxis = 2;
            hotas.BrakeAxis = 4;
            hotas.Deadzone = 0.05f;
            hotas.UseDirectStickCueing = true;
            hotas.InvertPitchAxis = defaultInvertPitch ?? false;
            hotas.InvertRollAxis = defaultInvertRoll ?? false;
            hotas.InvertThrottleAxis = true;
            hotas.InvertBrakeAxis = false;
            if (stickFfb != null)
            {
                stickFfb.Enabled = true;
                stickFfb.PreferredDeviceName = StickFfbSettings.AutoDetectDeviceLabel;
            }
        }
    }

    public static string BuildShipProfileKey(string gameId, string shipPresetName) =>
        $"{(gameId ?? string.Empty).Trim()}::{(shipPresetName ?? string.Empty).Trim()}";

    /// <summary>
    /// Builds a canonical per-ROM tuning profile key for MAME classics (e.g. "mame_arcade_racing::outrun",
    /// "mame_arcade_racing::aburner"). Falls back to <see cref="MameGameId"/> when <paramref name="romFamily"/> is empty.
    /// </summary>
    public static string BuildMameRomProfileKey(string? romFamily)
    {
        if (string.IsNullOrWhiteSpace(romFamily))
            return MameGameId;

        string norm = romFamily.Trim().ToLowerInvariant();
        string prefix = MameGameId + "::";
        if (norm.StartsWith(prefix, StringComparison.Ordinal))
            return norm.Length > prefix.Length ? norm : MameGameId;

        return $"{MameGameId}::{norm}";
    }

    /// <summary>
    /// Extracts the normalized MAME ROM family from a per-ROM profile key (e.g. "mame_arcade_racing::outrun" -> "outrun").
    /// </summary>
    public static bool TryParseMameRomProfileKey(string? profileKey, out string romFamily)
    {
        if (!string.IsNullOrWhiteSpace(profileKey))
        {
            string trimmed = profileKey.Trim();
            string prefix = MameGameId + "::";
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && trimmed.Length > prefix.Length)
            {
                romFamily = trimmed[prefix.Length..].Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(romFamily))
                    return true;
            }
        }

        romFamily = string.Empty;
        return false;
    }

    /// <summary>
    /// Applies genre-appropriate motion safety limits (roll folding, pitch/roll tilt caps, and G clamp)
    /// when initializing a brand-new per-ROM MAME tuning profile without clobbering user gain or output-gate choices.
    /// </summary>
    public static void ApplyGenreSafetyDefaults(MotionTuningSettings tuning, GameGenre genre)
    {
        switch (genre)
        {
            case GameGenre.ArcadeMotorcycle:
                tuning.UseSpaceRollFolding = false;
                tuning.MaxPitchAngleDeg = 16f;
                tuning.MaxRollAngleDeg = 28f;
                tuning.MaxGForceClamp = 2.2f;
                break;

            case GameGenre.CombatJet:
                tuning.UseSpaceRollFolding = true;
                tuning.MaxPitchAngleDeg = 28f;
                tuning.MaxRollAngleDeg = 30f;
                tuning.MaxGForceClamp = 2.6f;
                break;

            case GameGenre.SpaceFlight:
                tuning.UseSpaceRollFolding = true;
                tuning.MaxPitchAngleDeg = 25f;
                tuning.MaxRollAngleDeg = 26f;
                tuning.MaxGForceClamp = 2.2f;
                break;

            case GameGenre.ArcadeRacing:
            default:
                tuning.UseSpaceRollFolding = false;
                tuning.MaxPitchAngleDeg = 14f;
                tuning.MaxRollAngleDeg = 20f;
                tuning.MaxGForceClamp = 2.2f;
                break;
        }
    }

    public void SaveActiveGameTuningProfile(string gameId, string? profileName = null)
    {
        if (string.IsNullOrWhiteSpace(gameId))
            return;

        string normalizedId = gameId.Trim();
        string resolvedName;
        if (!string.IsNullOrWhiteSpace(profileName))
        {
            resolvedName = profileName.Trim();
        }
        else if (PerGameTuningProfiles.TryGetValue(normalizedId, out var existing) && !string.IsNullOrWhiteSpace(existing.ProfileName))
        {
            resolvedName = existing.ProfileName;
        }
        else if (TryParseMameRomProfileKey(normalizedId, out string romFamily))
        {
            resolvedName = Sources.MameRomCatalog.Resolve(romFamily).DisplayName;
        }
        else
        {
            resolvedName = normalizedId;
        }

        PerGameTuningProfiles[normalizedId] = new PerGameTuningProfile
        {
            GameId = normalizedId,
            ProfileName = resolvedName,
            SavedAtUtc = DateTime.UtcNow,
            Tuning = Tuning.Clone(),
            StickFfb = StickFfb.Clone(),
            Impact = Impact.Clone()
        };
    }

    /// <summary>
    /// Switches active Motion, ButtKicker, Stick FFB, and Impact Detection settings between games or MAME per-ROM keys:
    /// saves <paramref name="outgoingGameId"/> first (if requested), then restores <paramref name="targetGameId"/>
    /// if a saved profile exists. When switching to a brand-new per-game MAME profile (<c>mame_&lt;romFamily&gt;</c>
    /// or legacy <c>mame_arcade_racing::&lt;romFamily&gt;</c>), seamlessly inherits any existing saved legacy per-ROM
    /// or base MAME defaults and applies genre-appropriate safety limits.
    /// Returns true if an existing saved tuning profile was restored.
    /// </summary>
    public bool SwitchGameTuningProfile(string outgoingGameId, string targetGameId, bool saveOutgoing = true)
    {
        if (string.IsNullOrWhiteSpace(targetGameId))
            return false;

        if (saveOutgoing && !string.IsNullOrWhiteSpace(outgoingGameId))
            SaveActiveGameTuningProfile(outgoingGameId);

        string targetId = targetGameId.Trim();
        if (PerGameTuningProfiles.TryGetValue(targetId, out var saved))
        {
            if (saved.Tuning != null)
                Tuning.CopyFrom(saved.Tuning);
            if (saved.StickFfb != null)
                StickFfb.CopyFrom(saved.StickFfb);
            if (saved.Impact != null)
                Impact.CopyFrom(saved.Impact);
            return true;
        }

        if (TryParseMameRomProfileKey(targetId, out string romFamily))
        {
            if (PerGameTuningProfiles.TryGetValue(MameGameId, out var baseMame))
            {
                if (baseMame.Tuning != null)
                    Tuning.CopyFrom(baseMame.Tuning);
                if (baseMame.StickFfb != null)
                    StickFfb.CopyFrom(baseMame.StickFfb);
                if (baseMame.Impact != null)
                    Impact.CopyFrom(baseMame.Impact);
            }

            var romInfo = Sources.MameRomCatalog.Resolve(romFamily);
            ApplyGenreSafetyDefaults(Tuning, romInfo.Genre);
        }
        else if (IsMameGameId(targetId) && !IsGenericMameGameId(targetId))
        {
            // Dedicated first-class per-game MAME profile (e.g. "mame_outrun"):
            // 1. Check if a legacy "mame_arcade_racing::<romFamily>" profile was saved previously -> migrate cleanly!
            string romToken = targetId["mame_".Length..];
            string legacyRomKey = BuildMameRomProfileKey(romToken);
            if (PerGameTuningProfiles.TryGetValue(legacyRomKey, out var legacySaved))
            {
                if (legacySaved.Tuning != null)
                    Tuning.CopyFrom(legacySaved.Tuning);
                if (legacySaved.StickFfb != null)
                    StickFfb.CopyFrom(legacySaved.StickFfb);
                if (legacySaved.Impact != null)
                    Impact.CopyFrom(legacySaved.Impact);
                return true;
            }

            // 2. Otherwise inherit from the matching generic MAME base profile (Racing vs Flight) if saved, then apply genre safety defaults
            var romInfo = Sources.MameRomCatalog.Resolve(romToken);
            string baseMameKey = romInfo.Genre.IsGroundVehicle() ? MameGameId : MameFlightGameId;
            if (PerGameTuningProfiles.TryGetValue(baseMameKey, out var baseMame))
            {
                if (baseMame.Tuning != null)
                    Tuning.CopyFrom(baseMame.Tuning);
                if (baseMame.StickFfb != null)
                    StickFfb.CopyFrom(baseMame.StickFfb);
                if (baseMame.Impact != null)
                    Impact.CopyFrom(baseMame.Impact);
            }

            ApplyGenreSafetyDefaults(Tuning, romInfo.Genre);
        }

        return false;
    }

    /// <summary>
    /// Convenience wrapper for switching directly to a MAME ROM family's per-ROM tuning profile
    /// with optional explicit genre override (e.g. from the MAME Lua v3 adapter).
    /// </summary>
    public bool SwitchMameRomTuningProfile(
        string outgoingProfileKey,
        string romFamily,
        GameGenre? genreOverride = null,
        bool saveOutgoing = true)
    {
        string targetKey = BuildMameRomProfileKey(romFamily);
        bool restored = SwitchGameTuningProfile(outgoingProfileKey, targetKey, saveOutgoing);
        if (!restored && genreOverride.HasValue)
            ApplyGenreSafetyDefaults(Tuning, genreOverride.Value);
        return restored;
    }

    /// <summary>
    /// Serializes a game's tuning profile (or current live settings if matching ActiveGameId / unspecified)
    /// to indented JSON for sharing or backup.
    /// </summary>
    public string ExportProfileJson(string? gameId = null)
    {
        string targetId = string.IsNullOrWhiteSpace(gameId) ? ActiveGameId : gameId.Trim();
        PerGameTuningProfile snapshot;
        if (!targetId.Equals(ActiveGameId, StringComparison.OrdinalIgnoreCase) &&
            PerGameTuningProfiles.TryGetValue(targetId, out var saved))
        {
            snapshot = saved.Clone();
        }
        else
        {
            snapshot = new PerGameTuningProfile
            {
                GameId = targetId,
                ProfileName = targetId,
                SavedAtUtc = DateTime.UtcNow,
                Tuning = Tuning.Clone(),
                StickFfb = StickFfb.Clone(),
                Impact = Impact.Clone()
            };
        }

        return JsonSerializer.Serialize(snapshot, JsonOptions);
    }

    /// <summary>
    /// Imports a JSON-serialized <see cref="PerGameTuningProfile"/>, stores it in <see cref="PerGameTuningProfiles"/>,
    /// and optionally applies it immediately to the active live settings (firing INPC updates for UI bindings).
    /// Returns null safely if the JSON is empty or invalid.
    /// </summary>
    public PerGameTuningProfile? ImportProfileJson(
        string json,
        string? targetGameIdOverride = null,
        bool applyImmediately = true)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var imported = JsonSerializer.Deserialize<PerGameTuningProfile>(json, JsonOptions);
            if (imported == null)
                return null;

            imported.Tuning ??= new MotionTuningSettings();
            imported.StickFfb ??= new StickFfbSettings();
            imported.Impact ??= new ImpactDetectionSettings();
            imported.Impact.PerGameShieldRegions = new Dictionary<string, NormalizedScreenRect>(
                imported.Impact.PerGameShieldRegions ?? new(), StringComparer.OrdinalIgnoreCase);

            string targetId = !string.IsNullOrWhiteSpace(targetGameIdOverride)
                ? targetGameIdOverride.Trim()
                : (!string.IsNullOrWhiteSpace(imported.GameId) ? imported.GameId.Trim() : ActiveGameId);

            imported.GameId = targetId;
            if (string.IsNullOrWhiteSpace(imported.ProfileName))
                imported.ProfileName = targetId;

            SanitizeTuningSafetyBounds(imported.Tuning);
            SanitizeStickFfbSafetyBounds(imported.StickFfb);
            SanitizeImpactSafetyBounds(imported.Impact);

            PerGameTuningProfiles[targetId] = imported.Clone();

            if (applyImmediately)
            {
                Tuning.CopyFrom(imported.Tuning);
                StickFfb.CopyFrom(imported.StickFfb);
                Impact.CopyFrom(imported.Impact);
            }

            return imported;
        }
        catch
        {
            return null;
        }
    }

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
        bool? defaultInvertRoll = null,
        GameGenre? genreDefaults = null,
        int? preferredJoystickIndex = null)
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

        // Brand-new profile (no prior saved selection): apply genre-tailored defaults (Simagic vs MOZA AB9/VKB STECS)
        Hotas.ShipPresetName = targetShipPresetName;
        if (genreDefaults.HasValue)
        {
            ApplyGenreControllerDefaults(Hotas, stickFfb: null, genreDefaults.Value, defaultInvertPitch, defaultInvertRoll);
            if (preferredJoystickIndex.HasValue && preferredJoystickIndex.Value >= 0)
                Hotas.JoystickIndex = preferredJoystickIndex.Value;
        }
        else
        {
            if (defaultInvertPitch.HasValue)
                Hotas.InvertPitchAxis = defaultInvertPitch.Value;
            if (defaultInvertRoll.HasValue)
                Hotas.InvertRollAxis = defaultInvertRoll.Value;
        }
        SaveActiveShipHotasProfile(gameId);
        return false;
    }

    public const string FlattenedPerGameHotasSlot = "GameDefault";

    /// <summary>
    /// Flattened per-game HOTAS profile switcher that supersedes legacy per-ship presets while
    /// seamlessly migrating any previously saved "{gameId}::&lt;ship&gt;" bindings so users never lose bindings.
    /// </summary>
    public bool SwitchGameHotasProfile(
        string outgoingGameId,
        string targetGameId,
        bool saveOutgoing = true,
        bool? defaultInvertPitch = null,
        bool? defaultInvertRoll = null,
        GameGenre? genreDefaults = null,
        int? preferredJoystickIndex = null)
    {
        if (string.IsNullOrWhiteSpace(targetGameId))
            return false;

        if (saveOutgoing && !string.IsNullOrWhiteSpace(outgoingGameId))
            SaveActiveGameHotasProfile(outgoingGameId);

        string flatKey = BuildShipProfileKey(targetGameId, FlattenedPerGameHotasSlot);
        if (PerShipHotasProfiles.TryGetValue(flatKey, out var savedFlat) && savedFlat != null)
        {
            var copy = savedFlat.Clone();
            copy.ShipPresetName = FlattenedPerGameHotasSlot;
            Hotas.CopyFrom(copy);
            PerGameLastShipPreset[targetGameId] = FlattenedPerGameHotasSlot;
            return true;
        }

        // Seamless migration: check if user had a previously saved per-ship profile for this game
        HotasBindingSettings? migrated = null;
        if (PerGameLastShipPreset.TryGetValue(targetGameId, out var lastShip) && !string.IsNullOrWhiteSpace(lastShip))
        {
            string legacyKey = BuildShipProfileKey(targetGameId, lastShip);
            if (PerShipHotasProfiles.TryGetValue(legacyKey, out var legacySaved))
                migrated = legacySaved;
        }
        if (migrated == null)
        {
            string prefix = targetGameId.Trim() + "::";
            var firstLegacy = PerShipHotasProfiles.FirstOrDefault(kvp =>
                kvp.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && kvp.Value != null);
            migrated = firstLegacy.Value;
        }

        if (migrated != null)
        {
            var copy = migrated.Clone();
            copy.ShipPresetName = FlattenedPerGameHotasSlot;
            Hotas.CopyFrom(copy);
            PerShipHotasProfiles[flatKey] = copy.Clone();
            PerGameLastShipPreset[targetGameId] = FlattenedPerGameHotasSlot;
            return true;
        }

        // Brand-new game profile: apply clean genre defaults
        var fresh = new HotasBindingSettings { ShipPresetName = FlattenedPerGameHotasSlot };
        if (genreDefaults.HasValue)
        {
            ApplyGenreControllerDefaults(fresh, stickFfb: null, genreDefaults.Value, defaultInvertPitch, defaultInvertRoll);
            if (preferredJoystickIndex.HasValue && preferredJoystickIndex.Value >= 0)
                fresh.JoystickIndex = preferredJoystickIndex.Value;
        }
        else
        {
            if (defaultInvertPitch.HasValue)
                fresh.InvertPitchAxis = defaultInvertPitch.Value;
            if (defaultInvertRoll.HasValue)
                fresh.InvertRollAxis = defaultInvertRoll.Value;
        }
        Hotas.CopyFrom(fresh);
        SaveActiveGameHotasProfile(targetGameId);
        return false;
    }

    public void SaveActiveGameHotasProfile(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId))
            return;

        Hotas.ShipPresetName = FlattenedPerGameHotasSlot;
        string flatKey = BuildShipProfileKey(gameId, FlattenedPerGameHotasSlot);
        PerShipHotasProfiles[flatKey] = Hotas.Clone();
        PerGameLastShipPreset[gameId] = FlattenedPerGameHotasSlot;
    }

    /// <summary>
    /// Applies the user's global physical ButtKicker hardware layout &amp; ShakeIt channel routing
    /// onto the active MotionTuningSettings so physical rig wiring persists consistently across all games.
    /// </summary>
    public void ApplyGlobalTactileHardwareToTuning()
    {
        if (!Enum.IsDefined(GlobalButtKickerLayout))
            GlobalButtKickerLayout = ButtKickerLayoutMode.SingleUnderSeat;

        Tuning.ButtKickerLayout = GlobalButtKickerLayout;
        Tuning.EnableEngineRpmVibration = GlobalEnableEngineRpmVibration;
        Tuning.EnableBoostGearKick = GlobalEnableBoostGearKick;
        Tuning.EnableWeaponAbsHaptics = GlobalEnableWeaponAbsHaptics;
        Tuning.EnableSuspensionHaptics = GlobalEnableSuspensionHaptics;
        Tuning.EnableSpeedRoadRumble = GlobalEnableSpeedRoadRumble;
    }

    /// <summary>
    /// Captures the current ButtKicker hardware layout &amp; ShakeIt channel routing from active Tuning
    /// into the global hardware properties.
    /// </summary>
    public void CaptureGlobalTactileHardwareFromTuning()
    {
        GlobalButtKickerLayout = Enum.IsDefined(Tuning.ButtKickerLayout)
            ? Tuning.ButtKickerLayout
            : ButtKickerLayoutMode.SingleUnderSeat;
        GlobalEnableEngineRpmVibration = Tuning.EnableEngineRpmVibration;
        GlobalEnableBoostGearKick = Tuning.EnableBoostGearKick;
        GlobalEnableWeaponAbsHaptics = Tuning.EnableWeaponAbsHaptics;
        GlobalEnableSuspensionHaptics = Tuning.EnableSuspensionHaptics;
        GlobalEnableSpeedRoadRumble = Tuning.EnableSpeedRoadRumble;
    }

    /// <summary>
    /// Enforces finite, hardware-safe bounds across Tuning, StickFfb, Impact, Tactile, Hotas, and all stored per-game
    /// profiles on JSON load/import so corrupted or hand-edited files can never bypass safety guards (MED-9, MED-11).
    /// </summary>
    public void SanitizeSafetyBounds()
    {
        SanitizeTuningSafetyBounds(Tuning);
        SanitizeStickFfbSafetyBounds(StickFfb);
        SanitizeImpactSafetyBounds(Impact);
        SanitizeTactileSafetyBounds(Tactile);
        SanitizeHotasSafetyBounds(Hotas);
        foreach (var profile in PerGameTuningProfiles.Values)
        {
            if (profile.Tuning != null) SanitizeTuningSafetyBounds(profile.Tuning);
            if (profile.StickFfb != null) SanitizeStickFfbSafetyBounds(profile.StickFfb);
            if (profile.Impact != null) SanitizeImpactSafetyBounds(profile.Impact);
        }
        foreach (var shipHotas in PerShipHotasProfiles.Values)
        {
            if (shipHotas != null) SanitizeHotasSafetyBounds(shipHotas);
        }
    }

    private static float ClampFinite(float value, float min, float max, float fallback)
        => float.IsFinite(value) ? System.Math.Clamp(value, min, max) : fallback;

    public static void SanitizeTuningSafetyBounds(MotionTuningSettings t)
    {
        t.MasterGain = ClampFinite(t.MasterGain, 0f, 2.0f, 0.50f);
        t.PitchGain = ClampFinite(t.PitchGain, 0f, 2.0f, 1.0f);
        t.RollGain = ClampFinite(t.RollGain, 0f, 2.0f, 1.0f);
        t.YawGain = ClampFinite(t.YawGain, 0f, 2.0f, 1.0f);
        t.SurgeGain = ClampFinite(t.SurgeGain, 0f, 2.0f, 1.0f);
        t.SwayGain = ClampFinite(t.SwayGain, 0f, 2.0f, 1.0f);
        t.HeaveGain = ClampFinite(t.HeaveGain, 0f, 2.0f, 1.0f);
        t.SmoothingHz = ClampFinite(t.SmoothingHz, 1.0f, 30.0f, 16.0f);
        t.AngleWashoutHz = ClampFinite(t.AngleWashoutHz, 0.0f, 1.5f, 0.0f);
        t.MaxPitchAngleDeg = ClampFinite(t.MaxPitchAngleDeg, 5.0f, 35.0f, 25.0f);
        t.MaxRollAngleDeg = ClampFinite(t.MaxRollAngleDeg, 5.0f, 35.0f, 25.0f);
        t.MaxAngularRateDegPerSec = ClampFinite(t.MaxAngularRateDegPerSec, 20.0f, 360.0f, 160.0f);
        t.MaxAngleSlewDegPerSec = ClampFinite(t.MaxAngleSlewDegPerSec, 10.0f, 180.0f, 105.0f);
        t.MaxGForceClamp = ClampFinite(t.MaxGForceClamp, 0.3f, 3.0f, 2.0f);
        t.MaxAccelSlewGPerSec = ClampFinite(t.MaxAccelSlewGPerSec, 0.5f, 15.0f, 7.5f);
        t.SoftStartSeconds = ClampFinite(t.SoftStartSeconds, 0.1f, 5.0f, 1.2f);
        t.PositionSpikeThresholdMeters = ClampFinite(t.PositionSpikeThresholdMeters, 5.0f, 200.0f, 35.0f);
        t.IdleStandbySeconds = ClampFinite(t.IdleStandbySeconds, 1.0f, 300.0f, 15.0f);

        // Per-effect Motion & ButtKicker strengths
        t.EngineRpmMotionStrength = ClampFinite(t.EngineRpmMotionStrength, 0f, 2.0f, 0.45f);
        t.WeaponRecoilMotionStrength = ClampFinite(t.WeaponRecoilMotionStrength, 0f, 2.0f, 0.85f);
        t.MissileLaunchStrength = ClampFinite(t.MissileLaunchStrength, 0f, 2.0f, 1.15f);
        t.BoostMotionStrength = ClampFinite(t.BoostMotionStrength, 0f, 2.0f, 1.0f);
        t.BoostSustainMotionStrength = ClampFinite(t.BoostSustainMotionStrength, 0f, 2.0f, 0.70f);
        t.SkidMotionStrength = ClampFinite(t.SkidMotionStrength, 0f, 2.0f, 0.85f);
        t.HapticsStrength = ClampFinite(t.HapticsStrength, 0f, 2.0f, 0.85f);
        t.EngineRpmIntensity = ClampFinite(t.EngineRpmIntensity, 0f, 2.0f, 0.65f);
        t.WeaponShakerIntensity = ClampFinite(t.WeaponShakerIntensity, 0f, 2.0f, 1.0f);
        t.MissileShakerIntensity = ClampFinite(t.MissileShakerIntensity, 0f, 2.0f, 1.15f);
        t.BoostShakerIntensity = ClampFinite(t.BoostShakerIntensity, 0f, 2.0f, 1.0f);
        t.BoostSustainShakerIntensity = ClampFinite(t.BoostSustainShakerIntensity, 0f, 2.0f, 0.75f);
        t.DriftBuffetShakerIntensity = ClampFinite(t.DriftBuffetShakerIntensity, 0f, 2.0f, 0.85f);
        t.RoadRumbleStrength = ClampFinite(t.RoadRumbleStrength, 0f, 2.0f, 0.60f);
        t.OffRoadAndCrashShakerIntensity = ClampFinite(t.OffRoadAndCrashShakerIntensity, 0f, 2.0f, 1.0f);

        // Fail-safe enum validation: corrupted JSON enum values fail safe to OnlyWhenGameFocused (never AlwaysWhenStarted!)
        if (!Enum.IsDefined(t.OutputGateMode))
            t.OutputGateMode = TelemetryOutputGateMode.OnlyWhenGameFocused;
        if (!Enum.IsDefined(t.ButtKickerLayout))
            t.ButtKickerLayout = ButtKickerLayoutMode.SingleUnderSeat;

        // Sanitize manual motion toggle hotkey: strictly forbid F12 (0x7B, reserved for Soft E-STOP) and out-of-range slots
        if (t.MotionToggleKeyVk < 0 || t.MotionToggleKeyVk > 0xFE || t.MotionToggleKeyVk == 0x7B)
            t.MotionToggleKeyVk = MotionTuningSettings.DefaultMotionToggleKeyVk;
        t.MotionToggleButton = System.Math.Clamp(t.MotionToggleButton, 0, 192);
        t.MotionToggleJoystickIndex = System.Math.Clamp(t.MotionToggleJoystickIndex, -1, 15);
        t.MotionHotkeyVoiceVolume = ClampFinite(t.MotionHotkeyVoiceVolume, 0.10f, 1.00f, 0.85f);
    }

    public static void SanitizeStickFfbSafetyBounds(StickFfbSettings s)
    {
        s.MasterGain = ClampFinite(s.MasterGain, 0f, 1.0f, 0.55f);
        s.GunRecoilGain = ClampFinite(s.GunRecoilGain, 0f, 2.0f, 1.0f);
        s.MissileKickGain = ClampFinite(s.MissileKickGain, 0f, 2.0f, 1.15f);
        s.BoostRumbleGain = ClampFinite(s.BoostRumbleGain, 0f, 2.0f, 1.0f);
        s.BoostSustainGain = ClampFinite(s.BoostSustainGain, 0f, 2.0f, 0.80f);
        s.EngineAndBuffetGain = ClampFinite(s.EngineAndBuffetGain, 0f, 2.0f, 0.70f);
        s.BuffetGain = ClampFinite(s.BuffetGain, 0f, 2.0f, 0.80f);
        s.DynamicGLoadGain = ClampFinite(s.DynamicGLoadGain, 0f, 1.5f, 0.45f);
    }

    public static void SanitizeImpactSafetyBounds(ImpactDetectionSettings imp)
    {
        imp.AudioSensitivity = ClampFinite(imp.AudioSensitivity, 0.1f, 1.0f, 0.62f);
        imp.ScreenFlashSensitivity = ClampFinite(imp.ScreenFlashSensitivity, 0.1f, 1.0f, 0.65f);
        imp.ShieldDropThresholdPct = ClampFinite(imp.ShieldDropThresholdPct, 1.5f, 25.0f, 5.0f);
        imp.MotionHitStrength = ClampFinite(imp.MotionHitStrength, 0f, 2.0f, 0.90f);
        imp.ButtKickerHitStrength = ClampFinite(imp.ButtKickerHitStrength, 0f, 2.0f, 1.0f);
        imp.StickFfbHitStrength = ClampFinite(imp.StickFfbHitStrength, 0f, 2.0f, 1.0f);
        if (!Enum.IsDefined(imp.Mode))
            imp.Mode = ImpactDetectionMode.HybridConfirmed;
    }

    public static void SanitizeTactileSafetyBounds(ButtKickerTactileSettings tac)
    {
        tac.MasterOutputCeiling = ClampFinite(tac.MasterOutputCeiling, 0.25f, 1.0f, 0.85f);
        tac.SoftLimiterKnee = ClampFinite(tac.SoftLimiterKnee, 0.15f, tac.MasterOutputCeiling - 0.05f, 0.65f);
        tac.PauseIdleDecayRatePerSec = ClampFinite(tac.PauseIdleDecayRatePerSec, 1.5f, 30.0f, 8.0f);
        tac.StaleTelemetryTimeoutSeconds = ClampFinite(tac.StaleTelemetryTimeoutSeconds, 0.15f, 5.0f, 0.50f);
        tac.ChatterLowPassCutoffHz = ClampFinite(tac.ChatterLowPassCutoffHz, 20.0f, 75.0f, 70.0f);

        // Safe frequency bands (28-42 Hz impacts, 35-55 Hz continuous, 40-75 Hz chatter)
        tac.HitImpactFreqHz = ClampFinite(tac.HitImpactFreqHz, 28f, 45f, 30f);
        tac.CrashThumpFreqHz = ClampFinite(tac.CrashThumpFreqHz, 28f, 45f, 32f);
        tac.MissileThumpFreqHz = ClampFinite(tac.MissileThumpFreqHz, 28f, 45f, 34f);
        tac.GearShiftThumpFreqHz = ClampFinite(tac.GearShiftThumpFreqHz, 28f, 45f, 36f);
        tac.TurboKickFreqHz = ClampFinite(tac.TurboKickFreqHz, 28f, 45f, 38f);
        tac.PrimaryGunFreqHz = ClampFinite(tac.PrimaryGunFreqHz, 28f, 45f, 40f);

        tac.EngineRpmFreqMinHz = ClampFinite(tac.EngineRpmFreqMinHz, 35f, 50f, 36f);
        tac.EngineRpmFreqMaxHz = ClampFinite(tac.EngineRpmFreqMaxHz, tac.EngineRpmFreqMinHz + 2f, 55f, 46f);
        tac.SpeedRoadFreqMinHz = ClampFinite(tac.SpeedRoadFreqMinHz, 35f, 50f, 43f);
        tac.SpeedRoadFreqMaxHz = ClampFinite(tac.SpeedRoadFreqMaxHz, tac.SpeedRoadFreqMinHz + 2f, 55f, 53f);
        tac.DriftBuffetFreqHz = ClampFinite(tac.DriftBuffetFreqHz, 35f, 55f, 48f);
        tac.AfterburnerSustainFreqHz = ClampFinite(tac.AfterburnerSustainFreqHz, 35f, 55f, 52f);
        tac.OffRoadChatterFreqHz = ClampFinite(tac.OffRoadChatterFreqHz, 40f, 75f, 56f);
        tac.TireSkidChatterFreqHz = ClampFinite(tac.TireSkidChatterFreqHz, 40f, 75f, 62f);

        // Safe tactile gains
        tac.EngineRpmGainRacing = ClampFinite(tac.EngineRpmGainRacing, 0f, 1.5f, 0.42f);
        tac.EngineRpmGainFlight = ClampFinite(tac.EngineRpmGainFlight, 0f, 1.5f, 0.36f);
        tac.SpeedRoadGain = ClampFinite(tac.SpeedRoadGain, 0f, 1.5f, 0.32f);
        tac.TireSkidGain = ClampFinite(tac.TireSkidGain, 0f, 1.5f, 0.34f);
        tac.OffRoadGain = ClampFinite(tac.OffRoadGain, 0f, 1.5f, 0.32f);
        tac.CrashImpactGain = ClampFinite(tac.CrashImpactGain, 0f, 1.5f, 0.65f);
        tac.GearShiftGain = ClampFinite(tac.GearShiftGain, 0f, 1.5f, 0.42f);
        tac.TurboKickGain = ClampFinite(tac.TurboKickGain, 0f, 1.5f, 0.56f);
        tac.PrimaryGunGain = ClampFinite(tac.PrimaryGunGain, 0f, 1.5f, 0.44f);
        tac.MissileLaunchGain = ClampFinite(tac.MissileLaunchGain, 0f, 1.5f, 0.62f);
        tac.AfterburnerSustainGain = ClampFinite(tac.AfterburnerSustainGain, 0f, 1.5f, 0.42f);
        tac.DriftBuffetGain = ClampFinite(tac.DriftBuffetGain, 0f, 1.5f, 0.36f);
        tac.HitImpactGain = ClampFinite(tac.HitImpactGain, 0f, 1.5f, 0.68f);

        // Safe impulse envelopes & continuous ramps (ms)
        tac.CrashAttackMs = ClampFinite(tac.CrashAttackMs, 10f, 60f, 18f);
        tac.CrashDecayMs = ClampFinite(tac.CrashDecayMs, 60f, 500f, 220f);
        tac.GearShiftAttackMs = ClampFinite(tac.GearShiftAttackMs, 10f, 60f, 16f);
        tac.GearShiftDecayMs = ClampFinite(tac.GearShiftDecayMs, 60f, 500f, 130f);
        tac.TurboKickAttackMs = ClampFinite(tac.TurboKickAttackMs, 10f, 60f, 18f);
        tac.TurboKickDecayMs = ClampFinite(tac.TurboKickDecayMs, 60f, 500f, 175f);
        tac.PrimaryGunAttackMs = ClampFinite(tac.PrimaryGunAttackMs, 10f, 60f, 16f);
        tac.PrimaryGunDecayMs = ClampFinite(tac.PrimaryGunDecayMs, 60f, 500f, 115f);
        tac.MissileAttackMs = ClampFinite(tac.MissileAttackMs, 10f, 60f, 18f);
        tac.MissileDecayMs = ClampFinite(tac.MissileDecayMs, 60f, 500f, 240f);
        tac.HitImpactAttackMs = ClampFinite(tac.HitImpactAttackMs, 10f, 60f, 15f);
        tac.HitImpactDecayMs = ClampFinite(tac.HitImpactDecayMs, 60f, 500f, 210f);
        tac.ContinuousAttackMs = ClampFinite(tac.ContinuousAttackMs, 10f, 200f, 35f);
        tac.ContinuousReleaseMs = ClampFinite(tac.ContinuousReleaseMs, 30f, 500f, 120f);

        // Minimum re-trigger cooldowns (ms)
        tac.GearShiftCooldownMs = ClampFinite(tac.GearShiftCooldownMs, 80f, 2000f, 200f);
        tac.SmallBumpCooldownMs = ClampFinite(tac.SmallBumpCooldownMs, 80f, 2000f, 180f);
        tac.PrimaryGunCooldownMs = ClampFinite(tac.PrimaryGunCooldownMs, 80f, 2000f, 150f);
        tac.TurboKickCooldownMs = ClampFinite(tac.TurboKickCooldownMs, 100f, 2000f, 250f);
        tac.CrashCooldownMs = ClampFinite(tac.CrashCooldownMs, 250f, 3000f, 650f);
        tac.HitImpactCooldownMs = ClampFinite(tac.HitImpactCooldownMs, 100f, 2000f, 250f);
        tac.MissileCooldownMs = ClampFinite(tac.MissileCooldownMs, 250f, 3000f, 750f);
    }

    public static void SanitizeHotasSafetyBounds(HotasBindingSettings h)
    {
        h.Deadzone = ClampFinite(h.Deadzone, 0f, 0.45f, 0.05f);
        h.StickResponsiveness = ClampFinite(h.StickResponsiveness, 0.2f, 1.0f, 0.85f);
        h.ShipInertia = ClampFinite(h.ShipInertia, 0f, 1.0f, 0.55f);
        h.WheelSteeringGain = ClampFinite(h.WheelSteeringGain, 0.50f, 3.50f, 1.50f);
        h.SteeringReversalSmoothness = ClampFinite(h.SteeringReversalSmoothness, 0f, 1.0f, 0.45f);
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
                cfg.PerGameTuningProfiles = new Dictionary<string, PerGameTuningProfile>(
                    cfg.PerGameTuningProfiles ?? new(), StringComparer.OrdinalIgnoreCase);
                foreach (var profile in cfg.PerGameTuningProfiles.Values)
                {
                    profile.Tuning ??= new MotionTuningSettings();
                    profile.StickFfb ??= new StickFfbSettings();
                    profile.Impact ??= new ImpactDetectionSettings();
                    profile.Impact.PerGameShieldRegions = new Dictionary<string, NormalizedScreenRect>(
                        profile.Impact.PerGameShieldRegions ?? new(), StringComparer.OrdinalIgnoreCase);
                }
                cfg.PerGameControllers = new Dictionary<string, ControllerAssignmentSettings>(
                    cfg.PerGameControllers ?? new(), StringComparer.OrdinalIgnoreCase);
                foreach (var c in cfg.PerGameControllers.Values)
                    c?.Sanitize();
                cfg.Controllers ??= new ControllerAssignmentSettings();
                cfg.Controllers.Sanitize();

                cfg.CustomMameGames ??= new();
                cfg.PerShipHotasProfiles = new Dictionary<string, HotasBindingSettings>(
                    cfg.PerShipHotasProfiles ?? new(), StringComparer.OrdinalIgnoreCase);
                cfg.PerGameLastShipPreset = new Dictionary<string, string>(
                    cfg.PerGameLastShipPreset ?? new(), StringComparer.OrdinalIgnoreCase);
                cfg.PerGameLastManeuver = new Dictionary<string, SimulatorManeuver>(
                    cfg.PerGameLastManeuver ?? new(), StringComparer.OrdinalIgnoreCase);
                cfg.StickFfb ??= new StickFfbSettings();
                cfg.Impact ??= new ImpactDetectionSettings();
                cfg.Hooks ??= new HookSettings();
                cfg.Hooks.OutRunMvp ??= new OutRunMotionProfileSettings();
                cfg.Tactile ??= new ButtKickerTactileSettings();
                cfg.Impact.PerGameShieldRegions = new Dictionary<string, NormalizedScreenRect>(
                    cfg.Impact.PerGameShieldRegions ?? new(), StringComparer.OrdinalIgnoreCase);

                if (cfg.ConfigSchemaVersion < 2)
                    cfg.ApplyV27RgoDefaultsMigration();
                if (cfg.ConfigSchemaVersion < 3)
                    cfg.ApplyV225RacingFfbDefaultsMigration();
                if (cfg.ConfigSchemaVersion < 4)
                    cfg.AutoSwitchRunningGame = true;
                if (cfg.ConfigSchemaVersion < 5)
                    cfg.ApplyV225RacingImpactDefaultsMigration();

                bool hasGlobalTactileKey = json.Contains("\"GlobalButtKickerLayout\"", StringComparison.OrdinalIgnoreCase);
                if (!hasGlobalTactileKey)
                    cfg.CaptureGlobalTactileHardwareFromTuning();

                cfg.ConfigSchemaVersion = CurrentSchemaVersion;
                cfg.SanitizeSafetyBounds();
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

    /// <summary>
    /// One-time migration for configs upgraded from &lt;= v2.24.0-alpha.1:
    /// switches saved MAME Racing &amp; Bikes profiles (and per-ROM racing sub-profiles) off MOZA AB9
    /// onto Simagic Wheel &amp; Pedals Force Feedback. Leaves Rebel Galaxy Outlaw and all flight profiles untouched.
    /// </summary>
    private void ApplyV225RacingFfbDefaultsMigration()
    {
        foreach (var kvp in PerGameTuningProfiles)
        {
            bool isMameRacingProfile =
                kvp.Key.Equals(MameGameId, StringComparison.OrdinalIgnoreCase) ||
                (TryParseMameRomProfileKey(kvp.Key, out string romFam) &&
                 Sources.MameRomCatalog.Resolve(romFam).Genre.IsGroundVehicle());

            if (!isMameRacingProfile || kvp.Value?.StickFfb == null)
                continue;

            var ffb = kvp.Value.StickFfb;
            if (string.IsNullOrWhiteSpace(ffb.PreferredDeviceName) ||
                ffb.PreferredDeviceName.Equals(StickFfbSettings.AutoDetectDeviceLabel, StringComparison.OrdinalIgnoreCase) ||
                ffb.PreferredDeviceName.Contains("AB9", StringComparison.OrdinalIgnoreCase) ||
                ffb.PreferredDeviceName.Contains("MOZA", StringComparison.OrdinalIgnoreCase))
            {
                ffb.PreferredDeviceName = StickFfbSettings.AutoDetectWheelLabel;
                ffb.SecondaryPedalsDeviceName = StickFfbSettings.AutoDetectPedalsLabel;
                ffb.EnablePedalHaptics = true;
                ffb.Enabled = true;
            }
        }

        if (ActiveGameId.Equals(MameGameId, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(StickFfb.PreferredDeviceName) ||
             StickFfb.PreferredDeviceName.Equals(StickFfbSettings.AutoDetectDeviceLabel, StringComparison.OrdinalIgnoreCase) ||
             StickFfb.PreferredDeviceName.Contains("AB9", StringComparison.OrdinalIgnoreCase)))
        {
            StickFfb.PreferredDeviceName = StickFfbSettings.AutoDetectWheelLabel;
            StickFfb.SecondaryPedalsDeviceName = StickFfbSettings.AutoDetectPedalsLabel;
            StickFfb.EnablePedalHaptics = true;
            StickFfb.Enabled = true;
        }
    }

    /// <summary>
    /// One-time migration for configs upgraded from &lt;= v2.25.0-alpha.16:
    /// disables the space-combat Audio + Screen Damage Flash hit detector on ground-vehicle MAME racing profiles
    /// (where arcade red/white curbs, taillights, and FM drum beats caused phantom ButtKicker bumps; real crashes
    /// come directly from verified MAME Lua telemetry). Leaves Rebel Galaxy Outlaw and all flight/space profiles untouched.
    /// </summary>
    private void ApplyV225RacingImpactDefaultsMigration()
    {
        static bool IsGroundVehicleProfileId(string? id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return false;
            if (id.Equals(MameGameId, StringComparison.OrdinalIgnoreCase))
                return true;
            if (TryParseMameRomProfileKey(id, out string romFam))
                return Sources.MameRomCatalog.Resolve(romFam).Genre.IsGroundVehicle();
            var builtIn = GameProfileCatalog.Profiles.FirstOrDefault(p =>
                p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            return builtIn != null && builtIn.Genre.IsGroundVehicle();
        }

        foreach (var kvp in PerGameTuningProfiles)
        {
            if (kvp.Value?.Impact != null && IsGroundVehicleProfileId(kvp.Key))
                kvp.Value.Impact.Enabled = false;
        }

        if (IsGroundVehicleProfileId(ActiveGameId))
            Impact.Enabled = false;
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

/// <summary>
/// Persisted descriptor for a dynamically discovered MAME game (beyond the built-in catalog)
/// so its dedicated per-game profile remains selectable in the GAME dropdown across restarts.
/// </summary>
public sealed class CustomMameGameEntry
{
    public string Id { get; set; } = string.Empty;
    public string RomFamily { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public GameGenre Genre { get; set; } = GameGenre.ArcadeRacing;
}

/// <summary>
/// Controls whether Motion Forge opens its main window normally or starts minimized to the Windows System Tray.
/// </summary>
public enum AppStartupWindowMode
{
    Normal = 0,
    Minimized = 1
}
