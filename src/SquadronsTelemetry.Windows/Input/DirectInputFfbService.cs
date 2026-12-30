using System.Diagnostics;
using SharpDX.DirectInput;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Diagnostics;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Output;

namespace SquadronsTelemetry.Windows.Input;

/// <summary>
/// Native Windows DirectInput8 Force Feedback driver supporting BOTH:
///   1) Flight / Space profiles -> 2-axis FFB Flight Sticks (MOZA AB9 / AB6, Rhino, FFB2)
///   2) Driving / Racing &amp; Bikes profiles -> 1-axis FFB Steering Wheels (Simagic Alpha / Mini / U / Evo, Fanatec, etc.)
///      PLUS optional secondary DirectInput Pedals haptic channel (Simagic P1000 / P2000 HPR when exposed via DI FFB).
///
/// Key engineering safeguards:
/// - Strict genre isolation: in Racing mode, auto-detect NEVER selects or energizes a flight stick (MOZA AB9 / AB6)!
/// - Auto-detects 1-axis steering wheels vs 2-axis flight sticks via ForceFeedbackActuator capability enumeration so
///   1-axis wheels (Simagic Alpha) never fail with DIERR_INVALIDPARAM on 2-axis [X, Y] effect creation.
/// - All UI-facing status properties (IsConnected, ConnectedDeviceName, StatusText, SecondaryPedalsStatusText) are
///   lock-free volatile fields so the 30 Hz WPF UI thread can NEVER stall on a USB/DirectInput driver lock!
/// - Preserves MOZA Cockpit &amp; SimPro Manager centering springs, damping, and soft limits (never resets AutoCenter).
/// - Instantly stops all forces and unacquires on disable, E-Stop [F12], genre switch, or exit.
/// </summary>
public sealed class DirectInputFfbService : IStickFfbService
{
    private const int DiMaxForce = 10000;
    private const int ActiveThreshold = 140; // Below ~1.4% force -> cleanly Stop() the effect for silent motors
    private const double MinUpdateIntervalMs = 15.5; // Clean 16.7 ms (60 Hz) @ 60 Hz AND clean 20 ms (50 Hz) @ 100/200 Hz
    private const double ReconnectRetrySeconds = 2.5;
    private const float FreqDeadbandHz = 0.75f; // Linear Hz deadband across 18-60 Hz

    private readonly object _lock = new();
    private DirectInput? _directInput;

    // Primary FFB device (Flight Stick in Flight mode; Steering Wheel in Racing mode)
    private Joystick? _joystick;
    private Guid _primaryGuid;
    private bool _primaryIsSingleAxis;
    private Effect? _constantEffect;
    private Effect? _weaponPeriodicEffect;
    private Effect? _enginePeriodicEffect;

    // Optional Secondary Pedals FFB device (Racing mode only, e.g., Simagic Pedals exposing DI FFB)
    private Joystick? _pedalsJoystick;
    private bool _pedalsIsSingleAxis = true;
    private Effect? _pedalsPeriodicEffect;
    private bool _pedalsPlaying;
    private int _lastPedalsMag;
    private float _lastPedalsFreqHz;
    private string _lastPreferredPedalsSetting = StickFfbSettings.AutoDetectPedalsLabel;

    private IntPtr _hwnd = IntPtr.Zero;
    private volatile bool _isRacingMode;
    private volatile bool _isConnected;
    private volatile string _connectedDeviceName = string.Empty;
    private volatile string _statusText = "Waiting for window initialization...";
    private volatile bool _isSecondaryPedalsConnected;
    private volatile string _secondaryPedalsStatusText = "Not active";
    private volatile int _connectGeneration;
    private volatile bool _hasPrimaryAxes;
    private volatile float _latestPrimaryAxisX;
    private volatile float _latestPrimaryAxisY;
    private volatile float _latestPrimaryAxisZ;
    private volatile float _latestPrimaryAxisRx;
    private volatile float _latestPrimaryAxisRy;
    private volatile float _latestPrimaryAxisRz;
    private JoystickState _ffbPrimaryState = new();

    private string _lastPreferredSetting = StickFfbSettings.AutoDetectDeviceLabel;
    private long _lastConnectAttemptTicks;
    private long _lastSendTicks;

    private bool _constantPlaying;
    private bool _weaponPlaying;
    private bool _enginePlaying;
    private int _lastCfX;
    private int _lastCfY;
    private int _lastWMag;
    private float _lastWFreqHz;
    private int _lastWDirX;
    private int _lastWDirY;
    private int _lastEMag;
    private float _lastEFreqHz;
    private bool _emergencyInhibited;
    private bool _disposed;

    // Strictly lock-free UI properties (zero risk of blocking WPF UI thread on DirectInput driver calls!)
    public bool IsConnected => _isConnected;
    public string ConnectedDeviceName => _connectedDeviceName;
    public string StatusText => _statusText;
    public bool IsSecondaryPedalsConnected => _isSecondaryPedalsConnected;
    public string SecondaryPedalsStatusText => _secondaryPedalsStatusText;
    public int ConnectGeneration => _connectGeneration;

    /// <summary>
    /// Lock-free readback of the primary FFB steering wheel X-axis (-1..+1) sampled directly from the
    /// already-acquired Exclusive FFB handle so Exclusive DirectInput FFB never locks out steering reads!
    /// </summary>
    public bool TryGetLatestWheelAxisX(out float valueSigned, out string deviceName)
    {
        if (_isRacingMode && _isConnected && _hasPrimaryAxes)
        {
            valueSigned = _latestPrimaryAxisX;
            deviceName = _connectedDeviceName;
            return true;
        }
        valueSigned = 0f;
        deviceName = string.Empty;
        return false;
    }

    /// <summary>
    /// Lock-free readback of the primary FFB flight stick axes (-1..+1) sampled directly from the
    /// already-acquired Exclusive FFB handle (e.g. MOZA AB9) so Exclusive FFB never locks out Pitch/Roll/Yaw!
    /// </summary>
    public bool TryGetLatestFlightStickAxes(int pitchAxis, int rollAxis, int yawAxis, out float pitchSigned, out float rollSigned, out float yawSigned, out string deviceName)
    {
        if (!_isRacingMode && _isConnected && _hasPrimaryAxes)
        {
            pitchSigned = ReadCachedAxisSigned(pitchAxis);
            rollSigned = ReadCachedAxisSigned(rollAxis);
            yawSigned = ReadCachedAxisSigned(yawAxis);
            deviceName = _connectedDeviceName;
            return true;
        }
        pitchSigned = 0f;
        rollSigned = 0f;
        yawSigned = 0f;
        deviceName = string.Empty;
        return false;
    }

    private float ReadCachedAxisSigned(int slot) => slot switch
    {
        0 => _latestPrimaryAxisX,
        1 => _latestPrimaryAxisY,
        2 => _latestPrimaryAxisZ,
        3 => _latestPrimaryAxisRx,
        4 => _latestPrimaryAxisRy,
        5 => _latestPrimaryAxisRz,
        _ => 0f
    };

    private static double ElapsedSeconds(long sinceTicks) =>
        sinceTicks == 0 ? double.PositiveInfinity : Stopwatch.GetElapsedTime(sinceTicks).TotalSeconds;

    private static double ElapsedMilliseconds(long sinceTicks) =>
        sinceTicks == 0 ? double.PositiveInfinity : Stopwatch.GetElapsedTime(sinceTicks).TotalMilliseconds;

    public void SetWindowHandle(IntPtr hwnd)
    {
        lock (_lock)
        {
            _hwnd = hwnd;
            _lastConnectAttemptTicks = 0;
            _lastSendTicks = 0;
        }
    }

    public void SetRacingMode(bool isRacing)
    {
        lock (_lock)
        {
            if (_isRacingMode == isRacing)
                return;

            _isRacingMode = isRacing;
            ReleaseDeviceLocked();
            _lastConnectAttemptTicks = 0;
            _lastSendTicks = 0;
            _statusText = isRacing
                ? "Standby — Simagic Wheel & Pedals idle (Click START MOTION to enable FFB)"
                : "Standby — AB9 idle (Click START MOTION to enable FFB)";
            _secondaryPedalsStatusText = isRacing
                ? "Simagic Pedals: Standby"
                : "Not active (Flight profile)";
            AppDiagnosticsLogger.Info("FFB", $"Switched FFB target mode -> {(isRacing ? "Racing (Simagic Wheel & Pedals)" : "Flight (MOZA AB9)")}");
        }
    }

    public void SetEmergencyInhibit(bool inhibited)
    {
        lock (_lock)
        {
            _emergencyInhibited = inhibited;
            if (inhibited)
            {
                _lastConnectAttemptTicks = Stopwatch.GetTimestamp();
                _lastSendTicks = 0;
                StopPlayingEffectsLocked();
                ReleaseDeviceLocked();
                _statusText = _isRacingMode
                    ? "SOFT E-STOP ACTIVE — Wheel & Pedals FFB Inhibited"
                    : "SOFT E-STOP ACTIVE — AB9 Motors Inhibited";
            }
            else
            {
                _lastConnectAttemptTicks = 0;
                _lastSendTicks = 0;
            }
        }
    }

    public IReadOnlyList<string> EnumerateFfbDevices() => EnumerateFfbDevices(_isRacingMode);

    public IReadOnlyList<string> EnumerateFfbDevices(bool isRacing)
    {
        string autoLabel = isRacing
            ? StickFfbSettings.AutoDetectWheelLabel
            : StickFfbSettings.AutoDetectDeviceLabel;
        var list = new List<string> { autoLabel };

        lock (_lock)
        {
            try
            {
                EnsureDirectInputLocked();
                if (_directInput == null)
                    return list;

                var devices = GetCandidateFfbDevicesLocked(isRacing);
                foreach (var dev in devices)
                {
                    string label = FormatDeviceLabel(dev);
                    if (!list.Contains(label, StringComparer.OrdinalIgnoreCase))
                        list.Add(label);
                }
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("FFB", $"EnumerateFfbDevices failed: {ex.Message}");
            }
        }
        return list;
    }

    public void ApplyCommand(StickFfbCommand command, StickFfbSettings settings)
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            if (_emergencyInhibited)
            {
                if (_joystick != null || _pedalsJoystick != null)
                    ReleaseDeviceLocked();
                return;
            }

            if (!settings.Enabled)
            {
                if (_joystick != null || _pedalsJoystick != null)
                    ReleaseDeviceLocked();
                _statusText = _isRacingMode ? "Wheel & Pedals FFB Disabled" : "Stick FFB Disabled";
                _secondaryPedalsStatusText = _isRacingMode ? "Disabled" : "Not active";
                return;
            }

            if (_hwnd == IntPtr.Zero)
            {
                _statusText = "Waiting for window handle...";
                return;
            }

            string defaultAuto = _isRacingMode
                ? StickFfbSettings.AutoDetectWheelLabel
                : StickFfbSettings.AutoDetectDeviceLabel;
            string preferred = string.IsNullOrWhiteSpace(settings.PreferredDeviceName)
                ? defaultAuto
                : settings.PreferredDeviceName;
            string preferredPedals = string.IsNullOrWhiteSpace(settings.SecondaryPedalsDeviceName)
                ? StickFfbSettings.AutoDetectPedalsLabel
                : settings.SecondaryPedalsDeviceName;

            if (!string.Equals(preferred, _lastPreferredSetting, StringComparison.OrdinalIgnoreCase) ||
                (_isRacingMode && !string.Equals(preferredPedals, _lastPreferredPedalsSetting, StringComparison.OrdinalIgnoreCase)))
            {
                _lastPreferredSetting = preferred;
                _lastPreferredPedalsSetting = preferredPedals;
                ReleaseDeviceLocked();
                _lastConnectAttemptTicks = 0;
                _lastSendTicks = 0;
            }

            if (_joystick == null)
            {
                if (ElapsedSeconds(_lastConnectAttemptTicks) < ReconnectRetrySeconds)
                    return;

                _lastConnectAttemptTicks = Stopwatch.GetTimestamp();
                if (!TryConnectLocked(preferred, preferredPedals, settings.EnablePedalHaptics))
                    return;

                // Clear retry throttle on successful connect so subsequent StopAll()->reconnect never blacks out,
                // and yield with _lastSendTicks = 0 so RunLoop observes ConnectGeneration++ on tick N+1 and ramps from 0.0.
                _lastConnectAttemptTicks = 0;
                _lastSendTicks = 0;
                return;
            }

            // Sample live primary axes directly from the already-acquired Exclusive FFB handle (zero conflict on Simagic Alpha & MOZA AB9!)
            SamplePrimaryAxesLocked();

            // Always run hardware-boundary NaN/Infinity sanitization + 0.75 composite torque ceiling
            // and 18-60 Hz periodic frequency clamp before touching DirectInput actuators.
            command = StickFfbSynthesizer.EnforceHardwareSafety(command);

            // If command is completely idle, stop any active effects immediately (don't wait for rate limit!)
            if (!command.IsActive)
            {
                if (StopPlayingEffectsLocked())
                    ReleaseDeviceLocked();
                return;
            }

            if (ElapsedMilliseconds(_lastSendTicks) < MinUpdateIntervalMs)
                return;
            _lastSendTicks = Stopwatch.GetTimestamp();

            bool isReleasing = string.Equals(command.ActiveCueSummary, "RELEASING", StringComparison.Ordinal);

            try
            {
                UpdateConstantForceLocked(command.ConstantForceX, command.ConstantForceY, isReleasing);
                UpdateWeaponPeriodicLocked(command.WeaponVibMagnitude, command.WeaponVibFreqHz, command.WeaponVibDirX, command.WeaponVibDirY, isReleasing);
                UpdateEnginePeriodicLocked(command.EngineVibMagnitude, command.EngineVibFreqHz, isReleasing);
                if (_isRacingMode && settings.EnablePedalHaptics && _pedalsPeriodicEffect != null)
                    UpdatePedalsPeriodicLocked(command, isReleasing);
            }
            catch (SharpDX.SharpDXException ex)
            {
                _statusText = $"FFB device lost ({ex.ResultCode.Code:X8}) — reconnecting...";
                AppDiagnosticsLogger.Warn("FFB", $"DirectInput device lost (0x{ex.ResultCode.Code:X8}): {ex.Message}");
                ReleaseDeviceLocked();
                _lastConnectAttemptTicks = Stopwatch.GetTimestamp();
            }
            catch (Exception ex)
            {
                _statusText = $"FFB warning: {ex.Message}";
                AppDiagnosticsLogger.Warn("FFB", $"DirectInput update error: {ex.Message}");
                ReleaseDeviceLocked();
                _lastConnectAttemptTicks = Stopwatch.GetTimestamp();
            }
        }
    }

    public void PauseEffects()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            if (StopPlayingEffectsLocked() && (_joystick != null || _pedalsJoystick != null))
                ReleaseDeviceLocked();
        }
    }

    public void StopAll()
    {
        lock (_lock)
        {
            _lastSendTicks = 0;
            StopPlayingEffectsLocked();
            ReleaseDeviceLocked();
            if (!_emergencyInhibited &&
                !_statusText.StartsWith("Stick FFB Disabled", StringComparison.Ordinal) &&
                !_statusText.StartsWith("Wheel & Pedals FFB Disabled", StringComparison.Ordinal))
            {
                _statusText = _isRacingMode
                    ? "Standby — Simagic Wheel & Pedals idle (Click START MOTION to enable FFB)"
                    : "Standby — AB9 idle (Click START MOTION to enable FFB)";
            }
        }
    }

    private void EnsureDirectInputLocked()
    {
        _directInput ??= new DirectInput();
    }

    private List<DeviceInstance> GetCandidateFfbDevicesLocked(bool isRacing)
    {
        var result = new List<DeviceInstance>();
        if (_directInput == null)
            return result;

        // First query all devices advertising ForceFeedback capability
        foreach (var d in _directInput.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly | DeviceEnumerationFlags.ForceFeedback))
            result.Add(d);

        // Also include MOZA flight bases (flight) or Simagic wheelbases/pedals (racing) if driver delayed advertising the FFB flag
        foreach (var d in _directInput.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly))
        {
            bool includeFallback = isRacing ? (IsSimagicDevice(d) || IsDrivingWheelDevice(d)) : IsMozaFlightDevice(d);
            if (includeFallback && !result.Any(x => x.InstanceGuid == d.InstanceGuid))
                result.Add(d);
        }

        // Strict genre sort: Simagic wheels first in Racing (flight sticks penalized to negative); MOZA AB9 first in Flight
        result.Sort((a, b) => GetDevicePriority(b, isRacing).CompareTo(GetDevicePriority(a, isRacing)));
        return result;
    }

    private bool TryConnectLocked(string preferredDeviceName, string preferredPedalsName, bool enablePedalHaptics)
    {
        try
        {
            EnsureDirectInputLocked();
            if (_directInput == null)
                return false;

            bool isRacing = _isRacingMode;
            var candidates = GetCandidateFfbDevicesLocked(isRacing);
            if (candidates.Count == 0)
            {
                _statusText = isRacing
                    ? "No FFB steering wheel detected (plug in Simagic Wheel & enable DirectInput FFB in SimPro Manager)"
                    : "No DirectInput FFB stick detected (plug in MOZA AB9 & ensure Game FFB enabled in MOZA Cockpit)";
                _secondaryPedalsStatusText = isRacing ? "Simagic Pedals: Waiting for wheel/pedals" : "Not active";
                return false;
            }

            bool isAuto = ControllerAssignmentSettings.IsAutoSelection(preferredDeviceName) ||
                          preferredDeviceName.Equals(StickFfbSettings.AutoDetectDeviceLabel, StringComparison.OrdinalIgnoreCase) ||
                          preferredDeviceName.Equals(StickFfbSettings.AutoDetectWheelLabel, StringComparison.OrdinalIgnoreCase);

            DeviceInstance? target = null;
            if (!isAuto)
            {
                target = candidates.FirstOrDefault(d =>
                    FormatDeviceLabel(d).Equals(preferredDeviceName, StringComparison.OrdinalIgnoreCase) ||
                    (d.InstanceName?.Contains(preferredDeviceName, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (d.ProductName?.Contains(preferredDeviceName, StringComparison.OrdinalIgnoreCase) ?? false));
            }

            if (target == null)
            {
                if (isRacing)
                {
                    // CRITICAL: In Racing mode, NEVER fall back onto a flight stick (MOZA AB9 / AB6)!
                    target = candidates.FirstOrDefault(d => GetDevicePriority(d, isRacing: true) > 0);
                    if (target == null)
                    {
                        _statusText = "No FFB steering wheel found (MOZA AB9 flight stick excluded in Racing mode — connect Simagic Wheel)";
                        _secondaryPedalsStatusText = "Simagic Pedals: Driven via SimHub / SimPro HPR";
                        return false;
                    }
                }
                else
                {
                    target = candidates[0];
                }
            }

            var device = new Joystick(_directInput, target.InstanceGuid);
            device.SetCooperativeLevel(_hwnd, CooperativeLevel.Exclusive | CooperativeLevel.Background);
            device.Acquire();

            // Auto-detect 1-axis steering wheel vs 2-axis flight stick so Simagic Alpha (1-axis X) NEVER throws INVALIDPARAM!
            bool singleAxis = DetectIsSingleAxisFfb(device, isRacing);
            var cf = CreateConstantForceEffect(device, singleAxis);
            var wPeriodic = CreatePeriodicSineEffect(device, 18f, singleAxis);
            var ePeriodic = CreatePeriodicSineEffect(device, 20f, singleAxis);

            _joystick = device;
            _primaryGuid = target.InstanceGuid;
            _primaryIsSingleAxis = singleAxis;
            _constantEffect = cf;
            _weaponPeriodicEffect = wPeriodic;
            _enginePeriodicEffect = ePeriodic;
            _connectedDeviceName = FormatDeviceLabel(target);
            _isConnected = true;
            _constantPlaying = false;
            _weaponPlaying = false;
            _enginePlaying = false;
            _lastCfX = _lastCfY = _lastWMag = _lastWDirX = _lastWDirY = _lastEMag = 0;
            _lastWFreqHz = _lastEFreqHz = 0f;
            _connectGeneration++;

            // In Racing mode, optionally connect secondary DirectInput Pedals FFB device if Simagic Pedals expose one
            if (isRacing && enablePedalHaptics)
                TryConnectSecondaryPedalsLocked(candidates, preferredPedalsName);
            else
                _secondaryPedalsStatusText = isRacing ? "Pedal Haptics Disabled" : "Not active (Flight profile)";

            string axisTag = singleAxis ? "1-Axis Wheel" : "2-Axis Stick";
            _statusText = $"CONNECTED ({axisTag}) — {_connectedDeviceName}";
            AppDiagnosticsLogger.Info("FFB", $"Connected primary FFB device: '{_connectedDeviceName}' ({axisTag}, RacingMode={isRacing}) | Pedals: {_secondaryPedalsStatusText}");
            return true;
        }
        catch (Exception ex)
        {
            ReleaseDeviceLocked();
            _statusText = _isRacingMode
                ? $"Waiting for Simagic Wheel FFB ({ex.Message})"
                : $"Waiting for FFB stick ({ex.Message})";
            AppDiagnosticsLogger.Warn("FFB", $"TryConnectLocked failed (RacingMode={_isRacingMode}): {ex.Message}");
            return false;
        }
    }

    private void TryConnectSecondaryPedalsLocked(List<DeviceInstance> candidates, string preferredPedalsName)
    {
        _isSecondaryPedalsConnected = false;
        if (_directInput == null || ControllerAssignmentSettings.IsDisabledSelection(preferredPedalsName))
        {
            _secondaryPedalsStatusText = "Pedal Haptics Disabled";
            return;
        }

        bool isAuto = ControllerAssignmentSettings.IsAutoSelection(preferredPedalsName) ||
                      preferredPedalsName.Equals(StickFfbSettings.AutoDetectPedalsLabel, StringComparison.OrdinalIgnoreCase);

        DeviceInstance? pedalTarget = null;
        foreach (var d in candidates)
        {
            if (d.InstanceGuid == _primaryGuid)
                continue;
            if (IsMozaFlightDevice(d))
                continue;

            string label = FormatDeviceLabel(d);
            if (!isAuto && (label.Equals(preferredPedalsName, StringComparison.OrdinalIgnoreCase) ||
                            label.Contains(preferredPedalsName, StringComparison.OrdinalIgnoreCase)))
            {
                pedalTarget = d;
                break;
            }
            if (isAuto && IsPedalsDevice(d))
            {
                pedalTarget = d;
                break;
            }
        }

        if (pedalTarget == null)
        {
            // Normal for Simagic P1000/P2000 HPR reactors (SimHub / SimPro Manager drives HPR over HID telemetry rather than DI PID)
            _secondaryPedalsStatusText = "Simagic Pedals: Driven via SimHub / SimPro HPR (no separate DI FFB endpoint)";
            return;
        }

        try
        {
            var pedals = new Joystick(_directInput, pedalTarget.InstanceGuid);
            pedals.SetCooperativeLevel(_hwnd, CooperativeLevel.Exclusive | CooperativeLevel.Background);
            pedals.Acquire();
            bool singleAxis = DetectIsSingleAxisFfb(pedals, isRacing: true);
            var eff = CreatePeriodicSineEffect(pedals, 28f, singleAxis);
            _pedalsJoystick = pedals;
            _pedalsIsSingleAxis = singleAxis;
            _pedalsPeriodicEffect = eff;
            _pedalsPlaying = false;
            _lastPedalsMag = 0;
            _lastPedalsFreqHz = 0f;
            _isSecondaryPedalsConnected = true;
            _secondaryPedalsStatusText = $"CONNECTED — {FormatDeviceLabel(pedalTarget)}";
        }
        catch (Exception ex)
        {
            try { _pedalsPeriodicEffect?.Dispose(); } catch { }
            try { _pedalsJoystick?.Unacquire(); } catch { }
            try { _pedalsJoystick?.Dispose(); } catch { }
            _pedalsPeriodicEffect = null;
            _pedalsJoystick = null;
            _isSecondaryPedalsConnected = false;
            _secondaryPedalsStatusText = $"Simagic Pedals: Via SimHub / SimPro HPR ({ex.Message})";
        }
    }

    private static bool DetectIsSingleAxisFfb(Joystick device, bool isRacing)
    {
        try
        {
            var actuators = device.GetObjects(DeviceObjectTypeFlags.ForceFeedbackActuator);
            if (actuators.Count == 1)
                return true;
            if (actuators.Count >= 2)
                return false;
        }
        catch
        {
            // Fall back to genre heuristic if capability enumeration is unsupported by driver
        }
        return isRacing;
    }

    private static Effect CreateConstantForceEffect(Joystick stick, bool singleAxis)
    {
        var effParams = new EffectParameters
        {
            Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
            Duration = int.MaxValue,
            SamplePeriod = 0,
            Gain = DiMaxForce,
            TriggerButton = -1,
            TriggerRepeatInterval = 0,
            Axes = singleAxis ? [(int)JoystickOffset.X] : [(int)JoystickOffset.X, (int)JoystickOffset.Y],
            Directions = singleAxis ? [DiMaxForce] : [0, DiMaxForce],
            Parameters = new ConstantForce { Magnitude = 0 }
        };
        return new Effect(stick, EffectGuid.ConstantForce, effParams);
    }

    private static float SanitizeFinite(float v, float fallback = 0f) => float.IsFinite(v) ? v : fallback;

    private static Effect CreatePeriodicSineEffect(Joystick stick, float initialFreqHz, bool singleAxis)
    {
        float safeFreq = System.Math.Clamp(
            SanitizeFinite(initialFreqHz, StickFfbSynthesizer.MinSafePeriodicFreqHz),
            StickFfbSynthesizer.MinSafePeriodicFreqHz,
            StickFfbSynthesizer.MaxSafePeriodicFreqHz);
        int periodMicros = (int)(1_000_000f / safeFreq);
        var effParams = new EffectParameters
        {
            Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
            Duration = int.MaxValue,
            SamplePeriod = 0,
            Gain = DiMaxForce,
            TriggerButton = -1,
            TriggerRepeatInterval = 0,
            Axes = singleAxis ? [(int)JoystickOffset.X] : [(int)JoystickOffset.X, (int)JoystickOffset.Y],
            Directions = singleAxis ? [DiMaxForce] : [0, DiMaxForce],
            Parameters = new PeriodicForce
            {
                Magnitude = 0,
                Offset = 0,
                Phase = 0,
                Period = periodMicros
            }
        };
        return new Effect(stick, EffectGuid.Sine, effParams);
    }

    private void UpdateConstantForceLocked(float fx, float fy, bool isReleasing)
    {
        if (_constantEffect == null)
            return;

        float safeX = System.Math.Clamp(SanitizeFinite(fx), -StickFfbSynthesizer.HardSafetyCeiling, StickFfbSynthesizer.HardSafetyCeiling);
        float safeY = _primaryIsSingleAxis
            ? 0f
            : System.Math.Clamp(SanitizeFinite(fy), -StickFfbSynthesizer.HardSafetyCeiling, StickFfbSynthesizer.HardSafetyCeiling);

        int ix = (int)MathF.Round(safeX * DiMaxForce);
        int iy = (int)MathF.Round(safeY * DiMaxForce);
        int mag = _primaryIsSingleAxis
            ? System.Math.Abs(ix)
            : (int)MathF.Round(MathF.Sqrt((float)ix * ix + (float)iy * iy));
        int maxAllowedDi = (int)MathF.Round(StickFfbSynthesizer.HardSafetyCeiling * DiMaxForce);
        mag = System.Math.Min(mag, maxAllowedDi);

        if (mag < ActiveThreshold)
        {
            if (_constantPlaying)
            {
                _constantEffect.Stop();
                _constantPlaying = false;
                _lastCfX = 0;
                _lastCfY = 0;
            }
            return;
        }

        int deadband = isReleasing ? 40 : 120;
        if (_constantPlaying && System.Math.Abs(ix - _lastCfX) < deadband && System.Math.Abs(iy - _lastCfY) < deadband)
            return;

        _lastCfX = ix;
        _lastCfY = iy;

        var p = _primaryIsSingleAxis
            ? new EffectParameters
            {
                Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
                Axes = [(int)JoystickOffset.X],
                Directions = [ix >= 0 ? DiMaxForce : -DiMaxForce],
                Parameters = new ConstantForce { Magnitude = ix }
            }
            : new EffectParameters
            {
                Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
                Axes = [(int)JoystickOffset.X, (int)JoystickOffset.Y],
                Directions = [ix, iy],
                Parameters = new ConstantForce { Magnitude = mag }
            };

        UpdateEffectSafe(_constantEffect, p, includeDirection: true, ref _constantPlaying);
    }

    private void UpdateWeaponPeriodicLocked(float magnitude, float freqHz, float dirX, float dirY, bool isReleasing)
    {
        if (_weaponPeriodicEffect == null)
            return;

        float safeMag = System.Math.Clamp(SanitizeFinite(magnitude), 0f, StickFfbSynthesizer.HardSafetyCeiling);
        float safeFreq = System.Math.Clamp(
            SanitizeFinite(freqHz, StickFfbSynthesizer.MinSafePeriodicFreqHz),
            StickFfbSynthesizer.MinSafePeriodicFreqHz,
            StickFfbSynthesizer.MaxSafePeriodicFreqHz);

        int mag = (int)MathF.Round(safeMag * DiMaxForce);
        int period = (int)MathF.Round(1_000_000f / safeFreq);

        if (mag < ActiveThreshold)
        {
            if (_weaponPlaying)
            {
                _weaponPeriodicEffect.Stop();
                _weaponPlaying = false;
                _lastWMag = 0;
                _lastWFreqHz = 0f;
            }
            return;
        }

        int dx = (int)MathF.Round(System.Math.Clamp(SanitizeFinite(dirX, 1f), -1f, 1f) * DiMaxForce);
        int dy = _primaryIsSingleAxis ? 0 : (int)MathF.Round(System.Math.Clamp(SanitizeFinite(dirY, -1f), -1f, 1f) * DiMaxForce);
        if (_primaryIsSingleAxis && dx == 0)
            dx = DiMaxForce;
        else if (!_primaryIsSingleAxis && dx == 0 && dy == 0)
            dy = DiMaxForce;

        int magDeadband = isReleasing ? 40 : 140;
        bool dirChanged = System.Math.Abs(dx - _lastWDirX) >= 1200 || System.Math.Abs(dy - _lastWDirY) >= 1200;
        bool freqChanged = MathF.Abs(safeFreq - _lastWFreqHz) >= FreqDeadbandHz;
        bool magChanged = System.Math.Abs(mag - _lastWMag) >= magDeadband;

        if (_weaponPlaying && !magChanged && !freqChanged && !dirChanged)
            return;

        bool sendDir = !_weaponPlaying || dirChanged;
        _lastWMag = mag;
        _lastWFreqHz = safeFreq;
        _lastWDirX = dx;
        _lastWDirY = dy;

        var p = new EffectParameters
        {
            Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
            Axes = _primaryIsSingleAxis ? [(int)JoystickOffset.X] : [(int)JoystickOffset.X, (int)JoystickOffset.Y],
            Directions = _primaryIsSingleAxis ? [dx] : [dx, dy],
            Parameters = new PeriodicForce
            {
                Magnitude = mag,
                Offset = 0,
                Phase = 0,
                Period = period
            }
        };

        UpdateEffectSafe(_weaponPeriodicEffect, p, includeDirection: sendDir, ref _weaponPlaying);
    }

    private void UpdateEnginePeriodicLocked(float magnitude, float freqHz, bool isReleasing)
    {
        if (_enginePeriodicEffect == null)
            return;

        float safeMag = System.Math.Clamp(SanitizeFinite(magnitude), 0f, StickFfbSynthesizer.HardSafetyCeiling);
        float safeFreq = System.Math.Clamp(
            SanitizeFinite(freqHz, StickFfbSynthesizer.MinSafePeriodicFreqHz),
            StickFfbSynthesizer.MinSafePeriodicFreqHz,
            StickFfbSynthesizer.MaxSafePeriodicFreqHz);

        int mag = (int)MathF.Round(safeMag * DiMaxForce);
        int period = (int)MathF.Round(1_000_000f / safeFreq);

        if (mag < ActiveThreshold)
        {
            if (_enginePlaying)
            {
                _enginePeriodicEffect.Stop();
                _enginePlaying = false;
                _lastEMag = 0;
                _lastEFreqHz = 0f;
            }
            return;
        }

        int magDeadband = isReleasing ? 40 : 140;
        if (_enginePlaying && System.Math.Abs(mag - _lastEMag) < magDeadband && MathF.Abs(safeFreq - _lastEFreqHz) < FreqDeadbandHz)
            return;

        bool sendDir = !_enginePlaying;
        _lastEMag = mag;
        _lastEFreqHz = safeFreq;

        var p = new EffectParameters
        {
            Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
            Axes = _primaryIsSingleAxis ? [(int)JoystickOffset.X] : [(int)JoystickOffset.X, (int)JoystickOffset.Y],
            Directions = _primaryIsSingleAxis ? [DiMaxForce] : [7071, 7071],
            Parameters = new PeriodicForce
            {
                Magnitude = mag,
                Offset = 0,
                Phase = 0,
                Period = period
            }
        };

        UpdateEffectSafe(_enginePeriodicEffect, p, includeDirection: sendDir, ref _enginePlaying);
    }

    private void UpdatePedalsPeriodicLocked(StickFfbCommand cmd, bool isReleasing)
    {
        if (_pedalsPeriodicEffect == null)
            return;

        // Route tactile racing pulses (Shift/Curb/Brake/Crash + Skid/Engine vibration) safely to secondary DI FFB pedals
        float combinedMag = System.Math.Max(
            System.Math.Clamp(SanitizeFinite(cmd.WeaponVibMagnitude), 0f, StickFfbSynthesizer.HardSafetyCeiling),
            System.Math.Clamp(SanitizeFinite(cmd.EngineVibMagnitude) * 0.85f, 0f, StickFfbSynthesizer.HardSafetyCeiling));
        float targetFreq = cmd.WeaponVibMagnitude >= cmd.EngineVibMagnitude ? cmd.WeaponVibFreqHz : cmd.EngineVibFreqHz;
        float safeFreq = System.Math.Clamp(
            SanitizeFinite(targetFreq, 28f),
            StickFfbSynthesizer.MinSafePeriodicFreqHz,
            StickFfbSynthesizer.MaxSafePeriodicFreqHz);

        int mag = (int)MathF.Round(combinedMag * DiMaxForce);
        int period = (int)MathF.Round(1_000_000f / safeFreq);

        if (mag < ActiveThreshold)
        {
            if (_pedalsPlaying)
            {
                try { _pedalsPeriodicEffect.Stop(); } catch { }
                _pedalsPlaying = false;
                _lastPedalsMag = 0;
                _lastPedalsFreqHz = 0f;
            }
            return;
        }

        int deadband = isReleasing ? 40 : 140;
        if (_pedalsPlaying && System.Math.Abs(mag - _lastPedalsMag) < deadband && MathF.Abs(safeFreq - _lastPedalsFreqHz) < FreqDeadbandHz)
            return;

        bool sendDir = !_pedalsPlaying;
        _lastPedalsMag = mag;
        _lastPedalsFreqHz = safeFreq;

        var p = new EffectParameters
        {
            Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
            Axes = _pedalsIsSingleAxis ? [(int)JoystickOffset.X] : [(int)JoystickOffset.X, (int)JoystickOffset.Y],
            Directions = _pedalsIsSingleAxis ? [DiMaxForce] : [7071, 7071],
            Parameters = new PeriodicForce
            {
                Magnitude = mag,
                Offset = 0,
                Phase = 0,
                Period = period
            }
        };

        try
        {
            UpdateEffectSafe(_pedalsPeriodicEffect, p, includeDirection: sendDir, ref _pedalsPlaying);
        }
        catch
        {
            // Never let a secondary pedal glitch tear down primary steering wheel FFB
            _pedalsPlaying = false;
        }
    }

    private static void UpdateEffectSafe(Effect effect, EffectParameters parameters, bool includeDirection, ref bool isPlaying)
    {
        EffectParameterFlags baseFlags = EffectParameterFlags.TypeSpecificParameters;
        if (includeDirection)
            baseFlags |= EffectParameterFlags.Direction;

        try
        {
            effect.SetParameters(parameters, baseFlags | EffectParameterFlags.NoRestart);
            if (!isPlaying)
            {
                effect.Start(1, EffectPlayFlags.None);
                isPlaying = true;
            }
        }
        catch (SharpDX.SharpDXException ex)
        {
            if (ex.ResultCode == ResultCode.InputLost ||
                ex.ResultCode == ResultCode.NotAcquired ||
                ex.ResultCode == ResultCode.OtherApplicationHasPriority)
            {
                throw;
            }

            effect.SetParameters(parameters, baseFlags | EffectParameterFlags.Start);
            isPlaying = true;
        }
    }

    private bool StopPlayingEffectsLocked()
    {
        bool anyFailed = false;

        if (_constantPlaying)
        {
            _constantPlaying = false;
            try { _constantEffect?.Stop(); } catch { anyFailed = true; }
        }
        if (_weaponPlaying)
        {
            _weaponPlaying = false;
            try { _weaponPeriodicEffect?.Stop(); } catch { anyFailed = true; }
        }
        if (_enginePlaying)
        {
            _enginePlaying = false;
            try { _enginePeriodicEffect?.Stop(); } catch { anyFailed = true; }
        }
        if (_pedalsPlaying)
        {
            _pedalsPlaying = false;
            try { _pedalsPeriodicEffect?.Stop(); } catch { anyFailed = true; }
        }

        return anyFailed;
    }

    private void SamplePrimaryAxesLocked()
    {
        if (_joystick == null)
            return;
        try
        {
            try { _joystick.Poll(); } catch { }
            _joystick.GetCurrentState(ref _ffbPrimaryState);
            _latestPrimaryAxisX = DirectInputButtonHub.NormalizeDirectInputAxisSigned(_ffbPrimaryState.X);
            _latestPrimaryAxisY = DirectInputButtonHub.NormalizeDirectInputAxisSigned(_ffbPrimaryState.Y);
            _latestPrimaryAxisZ = DirectInputButtonHub.NormalizeDirectInputAxisSigned(_ffbPrimaryState.Z);
            _latestPrimaryAxisRx = DirectInputButtonHub.NormalizeDirectInputAxisSigned(_ffbPrimaryState.RotationX);
            _latestPrimaryAxisRy = DirectInputButtonHub.NormalizeDirectInputAxisSigned(_ffbPrimaryState.RotationY);
            _latestPrimaryAxisRz = DirectInputButtonHub.NormalizeDirectInputAxisSigned(_ffbPrimaryState.RotationZ);
            _hasPrimaryAxes = true;
        }
        catch
        {
            // Never interrupt FFB updates on transient poll errors
        }
    }

    private void ReleaseDeviceLocked()
    {
        StopPlayingEffectsLocked();

        try { _constantEffect?.Dispose(); } catch { }
        try { _weaponPeriodicEffect?.Dispose(); } catch { }
        try { _enginePeriodicEffect?.Dispose(); } catch { }
        try { _joystick?.Unacquire(); } catch { }
        try { _joystick?.Dispose(); } catch { }

        try { _pedalsPeriodicEffect?.Dispose(); } catch { }
        try { _pedalsJoystick?.Unacquire(); } catch { }
        try { _pedalsJoystick?.Dispose(); } catch { }

        _constantEffect = null;
        _weaponPeriodicEffect = null;
        _enginePeriodicEffect = null;
        _joystick = null;
        _primaryGuid = Guid.Empty;
        _isConnected = false;
        _connectedDeviceName = string.Empty;
        _hasPrimaryAxes = false;
        _latestPrimaryAxisX = 0f;
        _latestPrimaryAxisY = 0f;
        _latestPrimaryAxisZ = 0f;
        _latestPrimaryAxisRx = 0f;
        _latestPrimaryAxisRy = 0f;
        _latestPrimaryAxisRz = 0f;

        _pedalsPeriodicEffect = null;
        _pedalsJoystick = null;
        _isSecondaryPedalsConnected = false;
    }

    private static bool IsMozaFlightDevice(DeviceInstance d)
    {
        string name = $"{d.ProductName} {d.InstanceName}";
        if (name.Contains("AB9", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("AB6", StringComparison.OrdinalIgnoreCase))
            return true;

        // MOZA Racing wheelbases ("MOZA R9/R12/R5") are NOT flight sticks
        if (name.Contains("MOZA R", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Wheel", StringComparison.OrdinalIgnoreCase))
            return false;

        if (name.Contains("MOZA", StringComparison.OrdinalIgnoreCase))
            return true;

        byte[] bytes = d.ProductGuid.ToByteArray();
        ushort vid = BitConverter.ToUInt16(bytes, 0);
        return vid == 0x346E && d.Type != DeviceType.Driving;
    }

    private static bool IsSimagicDevice(DeviceInstance d)
    {
        string name = $"{d.ProductName} {d.InstanceName}";
        if (name.Contains("Simagic", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Alpha", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("P1000", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("P2000", StringComparison.OrdinalIgnoreCase))
            return true;

        byte[] bytes = d.ProductGuid.ToByteArray();
        ushort vid = BitConverter.ToUInt16(bytes, 0);
        return vid is 0x3670 or 0x0483 && d.Type == DeviceType.Driving;
    }

    private static bool IsPedalsDevice(DeviceInstance d)
    {
        string name = $"{d.ProductName} {d.InstanceName}";
        return name.Contains("P1000", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("P2000", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("P500", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Pedal", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("HPR", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDrivingWheelDevice(DeviceInstance d)
    {
        if (IsPedalsDevice(d))
            return false;
        string name = $"{d.ProductName} {d.InstanceName}";
        return d.Type == DeviceType.Driving ||
               name.Contains("Simagic", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Alpha", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Wheel", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Fanatec", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Simucube", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Asetek", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("G29", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("G920", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("G923", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("T300", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("T818", StringComparison.OrdinalIgnoreCase);
    }

    public static int ScoreFfbDeviceName(string? name, bool isDrivingType, bool isFlightOrJoystickType, bool isRacing)
    {
        string n = name ?? string.Empty;
        bool isAb9 = n.Contains("AB9", StringComparison.OrdinalIgnoreCase) || n.Contains("AB6", StringComparison.OrdinalIgnoreCase);
        bool isFlightStick = isAb9 ||
                             n.Contains("Gladiator", StringComparison.OrdinalIgnoreCase) ||
                             n.Contains("Gunfighter", StringComparison.OrdinalIgnoreCase) ||
                             n.Contains("Virpil", StringComparison.OrdinalIgnoreCase) ||
                             n.Contains("Warthog", StringComparison.OrdinalIgnoreCase) ||
                             n.Contains("Rhino", StringComparison.OrdinalIgnoreCase) ||
                             n.Contains("Flight", StringComparison.OrdinalIgnoreCase);
        bool isPedals = n.Contains("P1000", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("P2000", StringComparison.OrdinalIgnoreCase) ||
                        n.Contains("Pedal", StringComparison.OrdinalIgnoreCase);
        bool isSimagicWheel = !isPedals && (n.Contains("Simagic", StringComparison.OrdinalIgnoreCase) || n.Contains("Alpha", StringComparison.OrdinalIgnoreCase));
        bool isWheel = !isPedals && !isFlightStick && (isSimagicWheel || isDrivingType ||
                       n.Contains("Wheel", StringComparison.OrdinalIgnoreCase) ||
                       n.Contains("Fanatec", StringComparison.OrdinalIgnoreCase) ||
                       n.Contains("Simucube", StringComparison.OrdinalIgnoreCase) ||
                       n.Contains("MOZA R", StringComparison.OrdinalIgnoreCase));

        if (isRacing)
        {
            if (isFlightStick) return -100; // Strictly exclude MOZA AB9 / flight sticks in Racing mode!
            if (isSimagicWheel) return 120;
            if (isWheel) return 90;
            if (isPedals) return 40;
            return 0;
        }
        else
        {
            if (isAb9) return 120;
            if (n.Contains("MOZA", StringComparison.OrdinalIgnoreCase) && !isWheel) return 100;
            if (isFlightStick) return 80;
            if (isFlightOrJoystickType && !isWheel && !isPedals) return 50;
            if (isWheel || isPedals) return -50; // Do not auto-grab a racing wheel in Flight mode
            return 20;
        }
    }

    private static int GetDevicePriority(DeviceInstance d, bool isRacing) =>
        ScoreFfbDeviceName(
            $"{d.ProductName} {d.InstanceName}",
            isDrivingType: d.Type == DeviceType.Driving,
            isFlightOrJoystickType: d.Type is DeviceType.Flight or DeviceType.Joystick,
            isRacing: isRacing);

    private static string FormatDeviceLabel(DeviceInstance d)
    {
        string name = !string.IsNullOrWhiteSpace(d.ProductName)
            ? d.ProductName.Trim()
            : (!string.IsNullOrWhiteSpace(d.InstanceName) ? d.InstanceName.Trim() : d.InstanceGuid.ToString("D"));
        return name;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            ReleaseDeviceLocked();
            try { _directInput?.Dispose(); } catch { }
            _directInput = null;
        }
    }
}
