using SharpDX.DirectInput;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Windows.Input;

/// <summary>
/// Universal multi-device DirectInput8 button, POV hat, and spring-centered rocker/axis reader supporting
/// ALL attached USB HID controllers simultaneously (VKB STECS + STEM/ATEM virtual controllers with 128 buttons,
/// rocker switches &amp; analog rockers, MOZA AB9, Virpil, WinWing, Thrustmaster, button boxes, wheels, pedals,
/// and gamepads).
///
/// Slot layout per device (1-based):
/// - 1..128   : Standard DirectInput buttons (Btn #1..#128)
/// - 129..144 : POV Hats 1..4 cardinal directions (Hat1 Up/Right/Down/Left .. Hat4)
/// - 145..160 : Analog axes &amp; spring-centered rocker paddles (Axis X+/X- .. Slider2+/Slider2-)
///
/// Features 100 Hz edge-latching during Listen Mode so even brief momentary pulses or spring-return
/// rocker flicks are never missed between 30 FPS UI refreshes.
/// </summary>
public sealed class DirectInputButtonHub : IDisposable
{
    public const int MaxButtonsPerDevice = 128;
    public const int PovBaseSlot = 129;       // 129..144 => 4 POV hats x 4 directions
    public const int DigitalSlotCount = 144;  // 1..144 (buttons + POV hats)
    public const int AxisBaseSlot = 145;      // 145..160 => 8 axes x 2 directions (+/-)
    public const int AxisCount = 8;
    public const int TotalSlotsPerDevice = 160;

    // DirectInput default axis range is 0..65535 (center ~32767)
    private const int AxisActiveHigh = 47000;       // > ~72% full scale
    private const int AxisActiveLow = 18500;        // < ~28% full scale
    private const int AxisCaptureMinDelta = 16000;  // Must deliberately deflect >= ~25% away from baseline

    private sealed class DeviceEntry : IDisposable
    {
        public required Guid InstanceGuid { get; init; }
        public required string InstanceGuidString { get; init; }
        public required string ProductName { get; init; }
        public required string ShortName { get; init; }
        public required int ButtonCount { get; init; }
        public required int AxisCount { get; init; }
        public required int PovCount { get; init; }
        public required Joystick Joystick { get; init; }
        public JoystickState State = new();
        public readonly bool[] DigitalSlots = new bool[DigitalSlotCount];
        public readonly int[] Axes = new int[DirectInputButtonHub.AxisCount];
        public bool HasCooperativeLevel;
        public bool IsValid;

        public void Dispose()
        {
            try { Joystick.Unacquire(); } catch { }
            try { Joystick.Dispose(); } catch { }
        }
    }

    private sealed class CaptureSession
    {
        public readonly Dictionary<string, bool[]> BaseDigital = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int[]> BaseAxes = new(StringComparer.OrdinalIgnoreCase);
        public CapturedDeviceButton? LatchedHit;
    }

    public readonly record struct CapturedDeviceButton(
        string DeviceGuid,
        string DeviceName,
        int ButtonNumber);

    private readonly object _lock = new();
    private DirectInput? _directInput;
    private readonly List<DeviceEntry> _devices = new();
    private CaptureSession? _activeCapture;
    private IntPtr _hwnd = IntPtr.Zero;
    private DateTime _lastPollUtc = DateTime.MinValue;
    private DateTime _lastRefreshUtc = DateTime.MinValue;
    private bool _disposed;

    public void SetWindowHandle(IntPtr hwnd)
    {
        lock (_lock)
        {
            if (_hwnd == hwnd)
                return;
            _hwnd = hwnd;
            RefreshDevicesLocked(forceReapplyCoopLevel: true);
        }
    }

    public void RefreshDevices()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            RefreshDevicesLocked(forceReapplyCoopLevel: false);
        }
    }

    public IReadOnlyList<string> EnumerateDeviceDescriptions()
    {
        var list = new List<string>();
        lock (_lock)
        {
            if (_disposed)
                return list;
            RefreshDevicesLocked(forceReapplyCoopLevel: false);
            foreach (var d in _devices)
            {
                string povNote = d.PovCount > 0 ? $", {d.PovCount} POV" : "";
                list.Add($"[DI] {d.ProductName} ({d.AxisCount} axes, {d.ButtonCount} btns{povNote})");
            }
        }
        return list;
    }

    /// <summary>
    /// Polls all connected DirectInput controllers (called at ~100 Hz from telemetry loop).
    /// When Listen Mode is active, immediately latches any newly pressed button, POV hat, or deflected
    /// rocker axis at full 100 Hz resolution so even brief momentary pulses are never missed.
    /// </summary>
    public void PollAll()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            DateTime now = DateTime.UtcNow;
            if (_devices.Count == 0 && (now - _lastRefreshUtc).TotalSeconds >= 3.0)
            {
                RefreshDevicesLocked(forceReapplyCoopLevel: false);
            }

            if ((now - _lastPollUtc).TotalMilliseconds < 4.0)
                return;
            _lastPollUtc = now;

            PollAllLocked();
            UpdateCaptureLatchLocked();
        }
    }

    public bool IsButtonDown(string? deviceGuid, string? deviceName, int buttonNumber)
    {
        if (buttonNumber < 1 || buttonNumber > TotalSlotsPerDevice)
            return false;

        lock (_lock)
        {
            if (_disposed || _devices.Count == 0)
                return false;

            DeviceEntry? match = FindDeviceLocked(deviceGuid, deviceName);
            if (match == null || !match.IsValid)
                return false;

            if (buttonNumber <= DigitalSlotCount)
                return match.DigitalSlots[buttonNumber - 1];

            int axisIdx = (buttonNumber - AxisBaseSlot) / 2;
            bool isPositive = ((buttonNumber - AxisBaseSlot) % 2) == 0;
            if (axisIdx < 0 || axisIdx >= AxisCount)
                return false;

            int raw = match.Axes[axisIdx];
            return isPositive ? raw >= AxisActiveHigh : raw <= AxisActiveLow;
        }
    }

    /// <summary>
    /// Appends currently pressed buttons and POV hats from ALL connected DirectInput devices
    /// (e.g. "STECS: Btn #47", "AB9: Btn #1") so the live button tester displays presses from every controller.
    /// </summary>
    public void AppendAllPressedButtons(List<string> target, int maxToAdd = 8)
    {
        lock (_lock)
        {
            if (_disposed || _devices.Count == 0)
                return;

            int added = 0;
            foreach (var d in _devices)
            {
                if (!d.IsValid)
                    continue;

                for (int i = 0; i < DigitalSlotCount; i++)
                {
                    if (!d.DigitalSlots[i])
                        continue;

                    string btnLabel = HotasBindingSettings.FormatButtonSlotName(i + 1);
                    string full = $"{d.ShortName}: {btnLabel}";
                    if (!target.Contains(full))
                    {
                        target.Add(full);
                        if (++added >= maxToAdd)
                            return;
                    }
                }
            }
        }
    }

    public enum ControllerHardwareRole
    {
        FlightStick = 0,
        FlightThrottle = 1,
        RacingWheel = 2,
        RacingPedals = 3,
        RacingShifter = 4
    }

    public readonly record struct CapturedDeviceAxis(
        string DeviceGuid,
        string DeviceName,
        int AxisIndex);

    private Dictionary<string, int[]>? _axisCaptureBaselines;

    /// <summary>
    /// Returns clean deduplicated product names of all currently connected DirectInput controllers.
    /// </summary>
    public IReadOnlyList<string> EnumerateProductNames()
    {
        var list = new List<string>();
        lock (_lock)
        {
            if (_disposed)
                return list;
            RefreshDevicesLocked(forceReapplyCoopLevel: false);
            foreach (var d in _devices)
            {
                if (!string.IsNullOrWhiteSpace(d.ProductName) &&
                    !list.Contains(d.ProductName, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(d.ProductName);
                }
            }
        }
        return list;
    }

    /// <summary>
    /// Resolves the best matching connected DirectInput controller for a user's selection or Auto role preference
    /// (MOZA AB9, VKB STECS, Simagic Wheel, Simagic Pedals, Simagic Shifter). Returns null if none match or disabled.
    /// </summary>
    public string? ResolveControllerName(string? selection, ControllerHardwareRole role)
    {
        if (ControllerAssignmentSettings.IsDisabledSelection(selection))
            return null;

        lock (_lock)
        {
            if (_disposed || _devices.Count == 0)
                return null;
            return FindDeviceForRoleLocked(selection, role)?.ProductName;
        }
    }

    /// <summary>
    /// Reads a signed -1..+1 axis value from a controller matched by explicit selection or hardware role.
    /// Supports both standard unsigned 0..65535 (center 32767.5) and signed -32768..+32767 DirectInput drivers.
    /// </summary>
    public bool TryGetSignedAxisForRole(string? selection, ControllerHardwareRole role, int axisIndex, out float valueSigned, out string resolvedName)
    {
        valueSigned = 0f;
        resolvedName = string.Empty;
        if (axisIndex < 0 || axisIndex >= AxisCount || ControllerAssignmentSettings.IsDisabledSelection(selection))
            return false;

        lock (_lock)
        {
            if (_disposed || _devices.Count == 0)
                return false;

            DeviceEntry? match = FindDeviceForRoleLocked(selection, role);
            if (match == null || !match.IsValid || match.AxisCount <= 0)
                return false;

            int raw = match.Axes[axisIndex];
            valueSigned = NormalizeDirectInputAxisSigned(raw);
            resolvedName = match.ProductName;
            return true;
        }
    }

    public static float NormalizeDirectInputAxisSigned(int raw) =>
        raw < 0
            ? System.Math.Clamp(raw / 32768f, -1f, 1f)
            : System.Math.Clamp((raw / 32767.5f) - 1f, -1f, 1f);

    /// <summary>
    /// Reads raw 0..65535 DirectInput axes from a controller matched by explicit selection or hardware role
    /// (e.g., separate Simagic P1000/P2000 USB pedals).
    /// </summary>
    public bool TryGetRawAxesForRole(string? selection, ControllerHardwareRole role, int[] destination, out int axisCount, out string resolvedName)
    {
        axisCount = 0;
        resolvedName = string.Empty;
        if (destination.Length < AxisCount || ControllerAssignmentSettings.IsDisabledSelection(selection))
            return false;

        lock (_lock)
        {
            if (_disposed || _devices.Count == 0)
                return false;

            DeviceEntry? match = FindDeviceForRoleLocked(selection, role);
            if (match == null || !match.IsValid)
                return false;

            Array.Copy(match.Axes, destination, AxisCount);
            axisCount = match.AxisCount;
            resolvedName = match.ProductName;
            return true;
        }
    }

    /// <summary>
    /// Reads the first currently active digital button/gate slot (1..144) on a controller matched by role
    /// (e.g., Simagic DS-8X / Q1S shifter gear switch or sequential paddle).
    /// </summary>
    public bool TryGetFirstActiveDigitalSlotForRole(string? selection, ControllerHardwareRole role, out int activeSlot, out string resolvedName)
    {
        activeSlot = 0;
        resolvedName = string.Empty;
        if (ControllerAssignmentSettings.IsDisabledSelection(selection))
            return false;

        lock (_lock)
        {
            if (_disposed || _devices.Count == 0)
                return false;

            DeviceEntry? match = FindDeviceForRoleLocked(selection, role);
            if (match == null || !match.IsValid)
                return false;

            resolvedName = match.ProductName;
            for (int i = 0; i < DigitalSlotCount; i++)
            {
                if (match.DigitalSlots[i])
                {
                    activeSlot = i + 1;
                    return true;
                }
            }
            return true; // Device is connected and valid, currently in Neutral (activeSlot == 0)
        }
    }

    /// <summary>
    /// Reads a normalized 0..1 axis value from a bound DirectInput controller (e.g. a separate VKB STECS throttle
    /// paired with a MOZA AB9 stick, or separate Simagic P1000/P2000 pedals).
    /// </summary>
    public bool TryGetAxisNormalized01(string? deviceGuid, string? deviceName, int axisIndex, bool invert, out float value01)
    {
        value01 = 0f;
        if (axisIndex < 0 || axisIndex >= AxisCount)
            return false;

        lock (_lock)
        {
            if (_disposed || _devices.Count == 0)
                return false;

            DeviceEntry? match = FindDeviceLocked(deviceGuid, deviceName);
            if (match == null || !match.IsValid)
                return false;

            float norm = System.Math.Clamp(match.Axes[axisIndex] / 65535f, 0f, 1f);
            value01 = invert ? (1f - norm) : norm;
            return true;
        }
    }

    private DeviceEntry? FindDeviceForRoleLocked(string? selection, ControllerHardwareRole role)
    {
        if (ControllerAssignmentSettings.IsDisabledSelection(selection))
            return null;

        if (!ControllerAssignmentSettings.IsAutoSelection(selection))
            return FindDeviceLocked(null, selection);

        DeviceEntry? best = null;
        int bestScore = 0;
        foreach (var d in _devices)
        {
            int score = ScoreDeviceForRole(d.ProductName, d.AxisCount, d.ButtonCount, role);
            if (score > bestScore)
            {
                bestScore = score;
                best = d;
            }
        }
        return bestScore > 0 ? best : null;
    }

    public static int ScoreDeviceForRole(string? productName, int axisCount, int buttonCount, ControllerHardwareRole role)
    {
        string name = productName ?? string.Empty;
        bool isPedals = ContainsAny(name, "p1000", "p2000", "p500", "pedal", "heusinkveld", "crp", "sr-p", "tlcm", "t-lcm", "csl pedal", "clubsport pedal");
        bool isShifter = ContainsAny(name, "ds-8x", "ds8x", "q1s", "q1 ", "shifter", "tb-1", "tb1", "th8a", "th8s", "shh", "handbrake", "sequential");
        bool isSimagic = ContainsAny(name, "simagic");
        bool isSimagicWheelbase = isSimagic && !isPedals && !isShifter && ContainsAny(name, "alpha", "evo", "mini", "ultimate", "m10", "base", "wheelbase");
        bool isWheel = !isPedals && !isShifter && (
            isSimagic ||
            ContainsAny(name, "alpha", "wheel", "gt neo", "gts", "fx ", "evo", "fanatec", "dd1", "dd2", "csl dd", "moza r", "r5", "r9", "r12", "r16", "r21", "g29", "g920", "g923", "t300", "t500", "t818", "ts-pc", "simucube", "asetek"));
        bool isFlightStick = ContainsAny(name, "ab9", "ab6", "gladiator", "gunfighter", "virpil", "warthog", "f-16", "f16", "f-18", "stick", "joystick", "flight");
        bool isThrottle = ContainsAny(name, "stecs", "throttle", "twcs", "cm3", "orion", "x56 throttle", "x52 throttle", "warthog throttle");

        return role switch
        {
            // Flight stick MUST expose >= 2 analog axes (prevents 0-axis MOZA grip/LED endpoints from hijacking Pitch/Roll!)
            ControllerHardwareRole.FlightStick =>
                axisCount < 2 ? 0 :
                ContainsAny(name, "ab9") ? 120 :
                (ContainsAny(name, "ab6", "moza") && !ContainsAny(name, "moza r", "wheel", "pedal")) ? 105 :
                (isFlightStick && !isThrottle && !isWheel && !isPedals && !isShifter) ? 80 : 0,

            // Flight throttle MUST expose >= 1 analog axis (prevents 0-axis VKB STEM/ATEM button boxes from hijacking Throttle!)
            ControllerHardwareRole.FlightThrottle =>
                axisCount <= 0 ? 0 :
                ContainsAny(name, "stecs") ? 120 :
                isThrottle ? 95 : 0,

            // Steering wheel MUST expose >= 1 analog axis (prevents 0-axis Simagic rims/USB hubs from hijacking steering!)
            ControllerHardwareRole.RacingWheel =>
                axisCount <= 0 ? 0 :
                isSimagicWheelbase ? 135 :
                (isSimagic && !isPedals && !isShifter) ? 115 :
                (isWheel && !isFlightStick && !isThrottle) ? 90 : 0,

            ControllerHardwareRole.RacingPedals =>
                axisCount <= 0 ? 0 :
                (isSimagic && isPedals) || ContainsAny(name, "p1000", "p2000", "p500") ? 120 :
                isPedals ? 95 :
                // Fallback: combined wheel+pedal base if no standalone pedals device exists
                (isSimagic && !isShifter && axisCount >= 3) ? 35 : 0,

            ControllerHardwareRole.RacingShifter =>
                (isSimagic && isShifter) || ContainsAny(name, "ds-8x", "ds8x", "q1s") ? 120 :
                isShifter ? 95 : 0,

            _ => 0
        };
    }

    private static bool ContainsAny(string text, params string[] keywords)
    {
        foreach (string kw in keywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public void BeginAxisCapture()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            RefreshDevicesLocked(forceReapplyCoopLevel: false);
            PollAllLocked();

            var snap = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in _devices)
            {
                var arr = new int[AxisCount];
                if (d.IsValid)
                    Array.Copy(d.Axes, arr, AxisCount);
                else
                    Array.Fill(arr, 32767);
                snap[d.InstanceGuidString] = arr;
            }
            _axisCaptureBaselines = snap;
        }
    }

    public void EndAxisCapture()
    {
        lock (_lock)
        {
            _axisCaptureBaselines = null;
        }
    }

    /// <summary>
    /// Detects the first DirectInput axis across ANY connected USB controller (VKB STECS, Warthog, pedals, etc.)
    /// that moves by at least ~15% full travel from its starting position.
    /// </summary>
    public CapturedDeviceAxis? PollCapturedAxis()
    {
        lock (_lock)
        {
            if (_disposed || _axisCaptureBaselines == null || _devices.Count == 0)
                return null;

            PollAllLocked();

            int bestDelta = 10000; // ~15% of 65535 full range
            CapturedDeviceAxis? best = null;

            foreach (var d in _devices)
            {
                if (!d.IsValid)
                    continue;

                if (!_axisCaptureBaselines.TryGetValue(d.InstanceGuidString, out var baseAxes))
                {
                    baseAxes = new int[AxisCount];
                    Array.Copy(d.Axes, baseAxes, AxisCount);
                    _axisCaptureBaselines[d.InstanceGuidString] = baseAxes;
                    continue;
                }

                for (int a = 0; a < AxisCount; a++)
                {
                    int delta = System.Math.Abs(d.Axes[a] - baseAxes[a]);
                    if (delta > bestDelta)
                    {
                        bestDelta = delta;
                        best = new CapturedDeviceAxis(d.InstanceGuidString, d.ProductName, a);
                    }
                }
            }

            if (best != null)
                _axisCaptureBaselines = null;

            return best;
        }
    }

    /// <summary>
    /// Starts a 100 Hz latched listen-to-bind capture session across ALL attached DirectInput controllers.
    /// Snapshots every button (1..128), POV hat (1..4), and axis (0..7) so already-held toggle switches
    /// and stationary throttle levers never false-trigger.
    /// </summary>
    public void BeginCapture()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            RefreshDevicesLocked(forceReapplyCoopLevel: false);
            PollAllLocked();

            var session = new CaptureSession();
            foreach (var d in _devices)
            {
                var dSnap = new bool[DigitalSlotCount];
                var aSnap = new int[AxisCount];
                if (d.IsValid)
                {
                    Array.Copy(d.DigitalSlots, dSnap, DigitalSlotCount);
                    Array.Copy(d.Axes, aSnap, AxisCount);
                }
                else
                {
                    Array.Fill(aSnap, 32767);
                }
                session.BaseDigital[d.InstanceGuidString] = dSnap;
                session.BaseAxes[d.InstanceGuidString] = aSnap;
            }
            _activeCapture = session;
        }
    }

    public void EndCapture()
    {
        lock (_lock)
        {
            _activeCapture = null;
        }
    }

    /// <summary>
    /// Polls once and returns any captured button, POV hat, or rocker axis hit latched since <see cref="BeginCapture"/>.
    /// </summary>
    public CapturedDeviceButton? PollCapturedHit()
    {
        lock (_lock)
        {
            if (_disposed || _activeCapture == null)
                return null;

            if (_activeCapture.LatchedHit is { } already)
            {
                _activeCapture = null;
                return already;
            }

            PollAllLocked();
            UpdateCaptureLatchLocked();

            if (_activeCapture.LatchedHit is { } hit)
            {
                _activeCapture = null;
                return hit;
            }

            return null;
        }
    }

    private void UpdateCaptureLatchLocked()
    {
        var session = _activeCapture;
        if (session == null || session.LatchedHit != null)
            return;

        // Pass 1: Digital buttons (1..128) & POV hats (129..144) ALWAYS take priority over analog axes!
        foreach (var d in _devices)
        {
            if (!d.IsValid)
                continue;

            if (!session.BaseDigital.TryGetValue(d.InstanceGuidString, out var baseDig))
            {
                baseDig = new bool[DigitalSlotCount];
                Array.Copy(d.DigitalSlots, baseDig, DigitalSlotCount);
                session.BaseDigital[d.InstanceGuidString] = baseDig;
                continue;
            }

            for (int i = 0; i < DigitalSlotCount; i++)
            {
                bool cur = d.DigitalSlots[i];
                if (cur && !baseDig[i])
                {
                    session.LatchedHit = new CapturedDeviceButton(d.InstanceGuidString, d.ProductName, i + 1);
                    return;
                }

                // If a held switch was released after Listen Mode started, clear its baseline so pressing/flicking it back triggers!
                if (!cur && baseDig[i])
                    baseDig[i] = false;
            }
        }

        // Pass 2: Analog spring-centered rocker paddles / ministicks / triggers (slots 145..160)
        foreach (var d in _devices)
        {
            if (!d.IsValid)
                continue;

            if (!session.BaseAxes.TryGetValue(d.InstanceGuidString, out var baseAxes))
            {
                baseAxes = new int[AxisCount];
                Array.Copy(d.Axes, baseAxes, AxisCount);
                session.BaseAxes[d.InstanceGuidString] = baseAxes;
                continue;
            }

            for (int a = 0; a < AxisCount; a++)
            {
                int cur = d.Axes[a];
                int delta = cur - baseAxes[a];
                if (delta >= AxisCaptureMinDelta && cur >= AxisActiveHigh)
                {
                    int slot = AxisBaseSlot + (a * 2); // Axis +
                    session.LatchedHit = new CapturedDeviceButton(d.InstanceGuidString, d.ProductName, slot);
                    return;
                }
                if (delta <= -AxisCaptureMinDelta && cur <= AxisActiveLow)
                {
                    int slot = AxisBaseSlot + (a * 2) + 1; // Axis -
                    session.LatchedHit = new CapturedDeviceButton(d.InstanceGuidString, d.ProductName, slot);
                    return;
                }
            }
        }
    }

    private void RefreshDevicesLocked(bool forceReapplyCoopLevel)
    {
        _lastRefreshUtc = DateTime.UtcNow;
        try
        {
            _directInput ??= new DirectInput();

            // Enumerate DeviceClass.All and exclude only mouse/keyboard/pointer/remote so VKB virtual
            // controllers, STEM/ATEM HID sub-endpoints, supplemental button boxes, and throttles are ALWAYS discovered!
            var allAttached = _directInput.GetDevices(DeviceClass.All, DeviceEnumerationFlags.AttachedOnly);
            var controllers = new List<DeviceInstance>();
            var attachedGuids = new HashSet<Guid>();

            foreach (var inst in allAttached)
            {
                if (inst.Type is DeviceType.Keyboard or DeviceType.Mouse or DeviceType.ScreenPointer or DeviceType.Remote)
                    continue;
                if (attachedGuids.Add(inst.InstanceGuid))
                    controllers.Add(inst);
            }

            // Dispose detached devices
            for (int i = _devices.Count - 1; i >= 0; i--)
            {
                if (!attachedGuids.Contains(_devices[i].InstanceGuid))
                {
                    _devices[i].Dispose();
                    _devices.RemoveAt(i);
                }
            }

            // Add newly attached devices (and only reapply CooperativeLevel if hwnd changed, never disrupting active reads!)
            foreach (var inst in controllers)
            {
                var existing = _devices.FirstOrDefault(d => d.InstanceGuid == inst.InstanceGuid);
                if (existing != null)
                {
                    if (_hwnd != IntPtr.Zero && (forceReapplyCoopLevel || !existing.HasCooperativeLevel))
                    {
                        try
                        {
                            existing.Joystick.Unacquire();
                            existing.Joystick.SetCooperativeLevel(_hwnd, CooperativeLevel.Background | CooperativeLevel.NonExclusive);
                            existing.Joystick.Acquire();
                            existing.HasCooperativeLevel = true;
                        }
                        catch
                        {
                            // Keep existing state if re-acquiring fails temporarily
                        }
                    }
                    continue;
                }

                try
                {
                    var joy = new Joystick(_directInput, inst.InstanceGuid);
                    bool coopSet = false;
                    if (_hwnd != IntPtr.Zero)
                    {
                        joy.SetCooperativeLevel(_hwnd, CooperativeLevel.Background | CooperativeLevel.NonExclusive);
                        coopSet = true;
                    }
                    joy.Acquire();

                    string name = string.IsNullOrWhiteSpace(inst.ProductName)
                        ? (string.IsNullOrWhiteSpace(inst.InstanceName) ? "USB Controller" : inst.InstanceName.Trim())
                        : inst.ProductName.Trim();

                    var caps = joy.Capabilities;
                    _devices.Add(new DeviceEntry
                    {
                        InstanceGuid = inst.InstanceGuid,
                        InstanceGuidString = inst.InstanceGuid.ToString("D"),
                        ProductName = name,
                        ShortName = HotasBindingSettings.ShortenDeviceName(name),
                        ButtonCount = caps.ButtonCount,
                        AxisCount = caps.AxeCount,
                        PovCount = caps.PovCount,
                        Joystick = joy,
                        HasCooperativeLevel = coopSet
                    });
                }
                catch
                {
                    // Skip non-joystick HID devices that cannot be opened as a Joystick
                }
            }
        }
        catch
        {
            // Non-Windows or DirectInput unavailable
        }
    }

    private void PollAllLocked()
    {
        foreach (var d in _devices)
        {
            try
            {
                // Poll() is a no-op or can throw on some interrupt-driven virtual HID endpoints; never let Poll() skip GetCurrentState()!
                try { d.Joystick.Poll(); } catch { }
                d.Joystick.GetCurrentState(ref d.State);
                FillSlotsFromState(d.State, d.DigitalSlots, d.Axes);
                d.IsValid = true;
            }
            catch
            {
                try
                {
                    d.Joystick.Acquire();
                    try { d.Joystick.Poll(); } catch { }
                    d.Joystick.GetCurrentState(ref d.State);
                    FillSlotsFromState(d.State, d.DigitalSlots, d.Axes);
                    d.IsValid = true;
                }
                catch
                {
                    d.IsValid = false;
                    Array.Clear(d.DigitalSlots, 0, d.DigitalSlots.Length);
                }
            }
        }
    }

    private static void FillSlotsFromState(JoystickState state, bool[] digitalSlots, int[] axes)
    {
        Array.Clear(digitalSlots, 0, digitalSlots.Length);

        var buttons = state.Buttons;
        if (buttons != null)
        {
            int count = System.Math.Min(buttons.Length, MaxButtonsPerDevice);
            for (int i = 0; i < count; i++)
                digitalSlots[i] = buttons[i];
        }

        var povs = state.PointOfViewControllers;
        if (povs != null)
        {
            int pCount = System.Math.Min(povs.Length, 4);
            for (int h = 0; h < pCount; h++)
            {
                int val = povs[h];
                if (val < 0 || val >= 36000)
                    continue;

                int baseIdx = (PovBaseSlot - 1) + (h * 4);
                // 4-way cardinal sectors (supports diagonals cleanly without dead zones)
                if (val >= 31500 || val <= 4500)
                    digitalSlots[baseIdx + 0] = true; // Up
                else if (val <= 13500)
                    digitalSlots[baseIdx + 1] = true; // Right
                else if (val <= 22500)
                    digitalSlots[baseIdx + 2] = true; // Down
                else
                    digitalSlots[baseIdx + 3] = true; // Left
            }
        }

        axes[0] = state.X;
        axes[1] = state.Y;
        axes[2] = state.Z;
        axes[3] = state.RotationX;
        axes[4] = state.RotationY;
        axes[5] = state.RotationZ;
        var sliders = state.Sliders;
        axes[6] = sliders is { Length: > 0 } ? sliders[0] : 32767;
        axes[7] = sliders is { Length: > 1 } ? sliders[1] : 32767;
    }

    private DeviceEntry? FindDeviceLocked(string? deviceGuid, string? deviceName)
    {
        if (!string.IsNullOrWhiteSpace(deviceGuid))
        {
            foreach (var d in _devices)
            {
                if (string.Equals(d.InstanceGuidString, deviceGuid, StringComparison.OrdinalIgnoreCase))
                    return d;
            }
        }

        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            foreach (var d in _devices)
            {
                if (string.Equals(d.ProductName, deviceName, StringComparison.OrdinalIgnoreCase))
                    return d;
            }
            foreach (var d in _devices)
            {
                if (d.ProductName.Contains(deviceName, StringComparison.OrdinalIgnoreCase))
                    return d;
            }
        }

        return null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _activeCapture = null;
            foreach (var d in _devices)
                d.Dispose();
            _devices.Clear();
            try { _directInput?.Dispose(); } catch { }
            _directInput = null;
        }
    }
}
