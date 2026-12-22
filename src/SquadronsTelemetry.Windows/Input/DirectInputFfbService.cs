using System.Diagnostics;
using SharpDX.DirectInput;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Output;

namespace SquadronsTelemetry.Windows.Input;

/// <summary>
/// Native Windows DirectInput8 Force Feedback driver targeting the MOZA AB9 / AB6 FFB Flight Bases
/// and other standard DirectInput PID force-feedback sticks.
///
/// Key engineering safeguards:
/// - Auto-prioritizes MOZA AB9 / AB6 (VID 0x346E or "MOZA" / "AB9" name).
/// - Uses CooperativeLevel.Exclusive | Background so FFB works while games (like Rebel Galaxy Outlaw) are focused,
///   without blocking non-exclusive joystick input reading.
/// - NEVER resets the base or disables AutoCenter, preserving MOZA Cockpit's centering spring, damping, and soft limits.
/// - Pre-allocates 3 lightweight reusable effect slots (ConstantForce + Weapon Sine + Engine/Buffet Sine), rate-limited
///   with monotonic Stopwatch timestamps and deadband filtering to prevent USB/HID saturation or motor ticking.
/// - Immediately yields after fresh USB connect/reconnect so TelemetryEngine resets Soft-Enable fade before torque ramps.
/// - Instantly stops all forces and unacquires on disable, E-Stop [F12], or exit.
/// </summary>
public sealed class DirectInputFfbService : IStickFfbService
{
    private const int DiMaxForce = 10000;
    private const int ActiveThreshold = 140; // Below ~1.4% force -> cleanly Stop() the effect for silent motors
    private const double MinUpdateIntervalMs = 15.5; // Clean 16.7 ms (60 Hz) @ 60 Hz AND clean 20 ms (50 Hz) @ 100/200 Hz
    private const double ReconnectRetrySeconds = 2.5;
    private const float FreqDeadbandHz = 0.75f; // Linear Hz deadband across 18-60 Hz (avoids 3.6-10.4 Hz us non-linearity)

    private readonly object _lock = new();
    private DirectInput? _directInput;
    private Joystick? _joystick;
    private Effect? _constantEffect;
    private Effect? _weaponPeriodicEffect;
    private Effect? _enginePeriodicEffect;

    private IntPtr _hwnd = IntPtr.Zero;
    private string _connectedDeviceName = string.Empty;
    private string _lastPreferredSetting = StickFfbSettings.AutoDetectDeviceLabel;
    private string _statusText = "Waiting for window initialization...";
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
    private int _connectGeneration;
    private bool _emergencyInhibited;
    private bool _disposed;

    public bool IsConnected { get { lock (_lock) return _joystick != null && _constantEffect != null; } }
    public string ConnectedDeviceName { get { lock (_lock) return _connectedDeviceName; } }
    public string StatusText { get { lock (_lock) return _statusText; } }
    public int ConnectGeneration { get { lock (_lock) return _connectGeneration; } }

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
                if (_joystick != null)
                {
                    try { _joystick.Unacquire(); } catch { }
                    ReleaseDeviceLocked();
                }
                _statusText = "SOFT E-STOP ACTIVE — AB9 Motors Inhibited";
            }
            else
            {
                // Explicit E-Stop clear allows immediate smooth reconnection without a 2.5 s blackout
                _lastConnectAttemptTicks = 0;
                _lastSendTicks = 0;
            }
        }
    }

    public IReadOnlyList<string> EnumerateFfbDevices()
    {
        var list = new List<string> { StickFfbSettings.AutoDetectDeviceLabel };
        lock (_lock)
        {
            try
            {
                EnsureDirectInputLocked();
                if (_directInput == null)
                    return list;

                var devices = GetCandidateFfbDevicesLocked();
                foreach (var dev in devices)
                {
                    string label = FormatDeviceLabel(dev);
                    if (!list.Contains(label, StringComparer.OrdinalIgnoreCase))
                        list.Add(label);
                }
            }
            catch
            {
                // Non-Windows or DirectInput unavailable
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
                if (_joystick != null)
                    ReleaseDeviceLocked();
                return;
            }

            if (!settings.Enabled)
            {
                if (_joystick != null)
                    ReleaseDeviceLocked();
                _statusText = "Stick FFB Disabled";
                return;
            }

            if (_hwnd == IntPtr.Zero)
            {
                _statusText = "Waiting for window handle...";
                return;
            }

            string preferred = string.IsNullOrWhiteSpace(settings.PreferredDeviceName)
                ? StickFfbSettings.AutoDetectDeviceLabel
                : settings.PreferredDeviceName;

            if (!string.Equals(preferred, _lastPreferredSetting, StringComparison.OrdinalIgnoreCase))
            {
                _lastPreferredSetting = preferred;
                ReleaseDeviceLocked();
                _lastConnectAttemptTicks = 0;
                _lastSendTicks = 0;
            }

            if (_joystick == null)
            {
                if (ElapsedSeconds(_lastConnectAttemptTicks) < ReconnectRetrySeconds)
                    return;

                _lastConnectAttemptTicks = Stopwatch.GetTimestamp();
                if (!TryConnectLocked(preferred))
                    return;

                // HIGH-1 fix: Clear retry throttle on successful connect so subsequent StopAll()->reconnect
                // (e.g. Test Gun -> Test Missile or Start -> Stop -> Start within 2.5 s) never blacks out the AB9,
                // and yield with _lastSendTicks = 0 so RunLoop observes ConnectGeneration++ on tick N+1 and ramps from 0.0.
                _lastConnectAttemptTicks = 0;
                _lastSendTicks = 0;
                return;
            }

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
            }
            catch (SharpDX.SharpDXException ex)
            {
                // Handle transient device loss (e.g., USB sleep, MOZA Cockpit profile switch, or exclusive focus steal)
                _statusText = $"FFB device lost ({ex.ResultCode.Code:X8}) — reconnecting...";
                ReleaseDeviceLocked();
                _lastConnectAttemptTicks = Stopwatch.GetTimestamp();
            }
            catch (Exception ex)
            {
                _statusText = $"FFB warning: {ex.Message}";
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

            // Stop active DirectInput effects immediately while keeping _joystick acquired
            // so returning focus / unpausing resumes with zero reconnect latency or USB thrashing.
            // If any hardware Stop() call fails, force-release the device fail-safely.
            if (StopPlayingEffectsLocked() && _joystick != null)
                ReleaseDeviceLocked();
        }
    }

    public void StopAll()
    {
        lock (_lock)
        {
            // Do NOT stamp _lastConnectAttemptTicks on normal Standby/Stop/Test teardown:
            // emergency lockout is enforced by _emergencyInhibited, while normal Stops and Standby test clicks
            // must be able to reconnect immediately (zero 2.5 s blackout!).
            _lastSendTicks = 0;
            StopPlayingEffectsLocked();
            if (_joystick != null)
            {
                try { _joystick.Unacquire(); } catch { }
                ReleaseDeviceLocked();
            }
            if (!_emergencyInhibited && !_statusText.StartsWith("Stick FFB Disabled", StringComparison.Ordinal))
                _statusText = "Standby — AB9 idle (Click START MOTION to enable FFB)";
        }
    }

    private void EnsureDirectInputLocked()
    {
        _directInput ??= new DirectInput();
    }

    private List<DeviceInstance> GetCandidateFfbDevicesLocked()
    {
        var result = new List<DeviceInstance>();
        if (_directInput == null)
            return result;

        // First query all devices advertising ForceFeedback capability
        foreach (var d in _directInput.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly | DeviceEnumerationFlags.ForceFeedback))
            result.Add(d);

        // Also include any MOZA flight base even if driver delayed advertising the FFB flag in enumeration
        foreach (var d in _directInput.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly))
        {
            if (IsMozaDevice(d) && !result.Any(x => x.InstanceGuid == d.InstanceGuid))
                result.Add(d);
        }

        // Sort so MOZA AB9 / AB6 always appear first
        result.Sort((a, b) => GetDevicePriority(b).CompareTo(GetDevicePriority(a)));
        return result;
    }

    private bool TryConnectLocked(string preferredDeviceName)
    {
        try
        {
            EnsureDirectInputLocked();
            if (_directInput == null)
                return false;

            var candidates = GetCandidateFfbDevicesLocked();
            if (candidates.Count == 0)
            {
                _statusText = "No DirectInput FFB stick detected (plug in MOZA AB9 & ensure Game FFB enabled in MOZA Cockpit)";
                return false;
            }

            DeviceInstance? target = null;
            if (!string.Equals(preferredDeviceName, StickFfbSettings.AutoDetectDeviceLabel, StringComparison.OrdinalIgnoreCase))
            {
                target = candidates.FirstOrDefault(d =>
                    FormatDeviceLabel(d).Equals(preferredDeviceName, StringComparison.OrdinalIgnoreCase) ||
                    (d.InstanceName?.Contains(preferredDeviceName, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (d.ProductName?.Contains(preferredDeviceName, StringComparison.OrdinalIgnoreCase) ?? false));
            }

            target ??= candidates[0];

            var stick = new Joystick(_directInput, target.InstanceGuid);
            // Exclusive + Background is required by DirectInput8 to drive FFB while the game window has focus.
            // Games using NonExclusive DirectInput / WinMM / RawInput continue reading stick axes normally.
            stick.SetCooperativeLevel(_hwnd, CooperativeLevel.Exclusive | CooperativeLevel.Background);
            stick.Acquire();

            // Pre-allocate our 3 lightweight reusable effects without touching AutoCenter or base spring!
            var cf = CreateConstantForceEffect(stick);
            var wPeriodic = CreatePeriodicSineEffect(stick, 18f);
            var ePeriodic = CreatePeriodicSineEffect(stick, 20f);

            _joystick = stick;
            _constantEffect = cf;
            _weaponPeriodicEffect = wPeriodic;
            _enginePeriodicEffect = ePeriodic;
            _connectedDeviceName = FormatDeviceLabel(target);
            _constantPlaying = false;
            _weaponPlaying = false;
            _enginePlaying = false;
            _lastCfX = _lastCfY = _lastWMag = _lastWDirX = _lastWDirY = _lastEMag = 0;
            _lastWFreqHz = _lastEFreqHz = 0f;
            _connectGeneration++;

            _statusText = $"CONNECTED — {_connectedDeviceName}";
            return true;
        }
        catch (Exception ex)
        {
            ReleaseDeviceLocked();
            _statusText = $"Waiting for FFB stick ({ex.Message})";
            return false;
        }
    }

    private static Effect CreateConstantForceEffect(Joystick stick)
    {
        var effParams = new EffectParameters
        {
            Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
            Duration = int.MaxValue,
            SamplePeriod = 0,
            Gain = DiMaxForce,
            TriggerButton = -1,
            TriggerRepeatInterval = 0,
            Axes = [(int)JoystickOffset.X, (int)JoystickOffset.Y],
            Directions = [0, DiMaxForce],
            Parameters = new ConstantForce { Magnitude = 0 }
        };
        return new Effect(stick, EffectGuid.ConstantForce, effParams);
    }

    private static float SanitizeFinite(float v, float fallback = 0f) => float.IsFinite(v) ? v : fallback;

    private static Effect CreatePeriodicSineEffect(Joystick stick, float initialFreqHz)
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
            Axes = [(int)JoystickOffset.X, (int)JoystickOffset.Y],
            Directions = [0, DiMaxForce],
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
        float safeY = System.Math.Clamp(SanitizeFinite(fy), -StickFfbSynthesizer.HardSafetyCeiling, StickFfbSynthesizer.HardSafetyCeiling);

        int ix = (int)MathF.Round(safeX * DiMaxForce);
        int iy = (int)MathF.Round(safeY * DiMaxForce);
        int mag = (int)MathF.Round(MathF.Sqrt((float)ix * ix + (float)iy * iy));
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

        var p = new EffectParameters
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

        int dx = (int)MathF.Round(System.Math.Clamp(SanitizeFinite(dirX), -1f, 1f) * DiMaxForce);
        int dy = (int)MathF.Round(System.Math.Clamp(SanitizeFinite(dirY, -1f), -1f, 1f) * DiMaxForce);
        if (dx == 0 && dy == 0)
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
            Axes = [(int)JoystickOffset.X, (int)JoystickOffset.Y],
            Directions = [dx, dy],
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

        // 45-degree diagonal periodic rumble excites both X and Y servo motors smoothly for rich engine hum / buffet
        var p = new EffectParameters
        {
            Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
            Axes = [(int)JoystickOffset.X, (int)JoystickOffset.Y],
            Directions = [7071, 7071],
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
            // Never retry with Start if the device was lost or unacquired — propagate cleanly for reconnect!
            if (ex.ResultCode == ResultCode.InputLost ||
                ex.ResultCode == ResultCode.NotAcquired ||
                ex.ResultCode == ResultCode.OtherApplicationHasPriority)
            {
                throw;
            }

            // Some HID PID firmware rejects NoRestart on frequency updates — cleanly restart with Start flag
            effect.SetParameters(parameters, baseFlags | EffectParameterFlags.Start);
            isPlaying = true;
        }
    }

    /// <summary>
    /// Stops each DirectInput effect inside its own isolated try/catch so a fault on one effect
    /// can never skip stopping the remaining servo channels (MED-2). Returns true if any Stop() failed.
    /// </summary>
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

        return anyFailed;
    }

    private void ReleaseDeviceLocked()
    {
        StopPlayingEffectsLocked();

        try { _constantEffect?.Dispose(); } catch { }
        try { _weaponPeriodicEffect?.Dispose(); } catch { }
        try { _enginePeriodicEffect?.Dispose(); } catch { }
        try { _joystick?.Unacquire(); } catch { }
        try { _joystick?.Dispose(); } catch { }

        _constantEffect = null;
        _weaponPeriodicEffect = null;
        _enginePeriodicEffect = null;
        _joystick = null;
        _connectedDeviceName = string.Empty;
    }

    private static bool IsMozaDevice(DeviceInstance d)
    {
        string name = $"{d.ProductName} {d.InstanceName}";
        if (name.Contains("MOZA", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("AB9", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("AB6", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Standard Windows DirectInput ProductGuid embeds USB VID in low 16 bits of Data1 (MOZA = 0x346E)
        byte[] bytes = d.ProductGuid.ToByteArray();
        ushort vid = BitConverter.ToUInt16(bytes, 0);
        return vid == 0x346E;
    }

    private static int GetDevicePriority(DeviceInstance d)
    {
        string name = $"{d.ProductName} {d.InstanceName}";
        if (name.Contains("AB9", StringComparison.OrdinalIgnoreCase)) return 100;
        if (name.Contains("MOZA", StringComparison.OrdinalIgnoreCase) || IsMozaDevice(d)) return 90;
        if (d.Type == DeviceType.Flight || d.Type == DeviceType.Joystick) return 50;
        return 20;
    }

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
