using SharpDX.DirectInput;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Windows.Input;

/// <summary>
/// Universal multi-device DirectInput8 button &amp; POV hat reader supporting ALL attached USB HID
/// controllers simultaneously (VKB STECS with 64-128 buttons, MOZA AB9, Virpil, WinWing, Thrustmaster,
/// button boxes, wheels, pedals, and gamepads) with up to 128 logical buttons + 4 POV hats per device.
/// Uses CooperativeLevel.Background | NonExclusive so it reads cleanly while games are focused and never
/// interferes with game input or Exclusive FFB drivers.
/// </summary>
public sealed class DirectInputButtonHub : IDisposable
{
    public const int MaxButtonsPerDevice = 128;
    public const int PovBaseSlot = 129; // 129..144 => 4 POV hats x 4 cardinal directions
    public const int TotalSlotsPerDevice = 144;

    private sealed class DeviceEntry : IDisposable
    {
        public required Guid InstanceGuid { get; init; }
        public required string InstanceGuidString { get; init; }
        public required string ProductName { get; init; }
        public required string ShortName { get; init; }
        public required int ButtonCount { get; init; }
        public required int PovCount { get; init; }
        public required Joystick Joystick { get; init; }
        public JoystickState State = new();
        public readonly bool[] Slots = new bool[TotalSlotsPerDevice];
        public bool IsValid;

        public void Dispose()
        {
            try { Joystick.Unacquire(); } catch { }
            try { Joystick.Dispose(); } catch { }
        }
    }

    public readonly record struct CapturedDeviceButton(
        string DeviceGuid,
        string DeviceName,
        int ButtonNumber);

    private readonly object _lock = new();
    private DirectInput? _directInput;
    private readonly List<DeviceEntry> _devices = new();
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
            RefreshDevicesLocked();
        }
    }

    public void RefreshDevices()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            RefreshDevicesLocked();
        }
    }

    public IReadOnlyList<string> EnumerateDeviceDescriptions()
    {
        var list = new List<string>();
        lock (_lock)
        {
            if (_disposed)
                return list;
            RefreshDevicesLocked();
            foreach (var d in _devices)
            {
                string povNote = d.PovCount > 0 ? $", {d.PovCount} POV" : "";
                list.Add($"[DI] {d.ProductName} ({d.ButtonCount} btns{povNote})");
            }
        }
        return list;
    }

    /// <summary>
    /// Polls all connected DirectInput game controllers (rate-limited to avoid redundant calls within 4 ms).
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
                RefreshDevicesLocked();
            }

            if ((now - _lastPollUtc).TotalMilliseconds < 4.0)
                return;
            _lastPollUtc = now;

            PollAllLocked();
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

            return match.Slots[buttonNumber - 1];
        }
    }

    /// <summary>
    /// Appends currently pressed buttons from ALL connected DirectInput devices (e.g. "STECS: Btn #47")
    /// so the live button tester displays presses from throttles, sticks, and button boxes simultaneously.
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

                for (int i = 0; i < TotalSlotsPerDevice; i++)
                {
                    if (!d.Slots[i])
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

    /// <summary>
    /// Refreshes attached DirectInput devices and snapshots the exact 144-slot state of every device
    /// so click-to-bind only triggers on NEW presses (ignoring held toggle switches on VKB STECS, etc.).
    /// </summary>
    public Dictionary<string, bool[]> CaptureAllBaselines()
    {
        var baselines = new Dictionary<string, bool[]>(StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            if (_disposed)
                return baselines;

            RefreshDevicesLocked();
            PollAllLocked();

            foreach (var d in _devices)
            {
                var snap = new bool[TotalSlotsPerDevice];
                if (d.IsValid)
                    Array.Copy(d.Slots, snap, TotalSlotsPerDevice);
                baselines[d.InstanceGuidString] = snap;
            }
        }
        return baselines;
    }

    /// <summary>
    /// Detects the first newly pressed button or POV hat direction across ALL connected DirectInput controllers.
    /// </summary>
    public CapturedDeviceButton? DetectNewlyPressed(Dictionary<string, bool[]> baselines)
    {
        if (baselines == null)
            return null;

        lock (_lock)
        {
            if (_disposed || _devices.Count == 0)
                return null;

            PollAllLocked();

            foreach (var d in _devices)
            {
                if (!d.IsValid)
                    continue;

                if (!baselines.TryGetValue(d.InstanceGuidString, out var baseSlots))
                {
                    baseSlots = new bool[TotalSlotsPerDevice];
                    Array.Copy(d.Slots, baseSlots, TotalSlotsPerDevice);
                    baselines[d.InstanceGuidString] = baseSlots;
                    continue;
                }

                // Prefer standard buttons (1..128) before POV hats (129..144)
                for (int i = 0; i < TotalSlotsPerDevice; i++)
                {
                    bool cur = d.Slots[i];
                    if (cur && !baseSlots[i])
                    {
                        return new CapturedDeviceButton(d.InstanceGuidString, d.ProductName, i + 1);
                    }

                    // If a previously held toggle switch is released, clear its baseline so flicking it back registers!
                    if (!cur && baseSlots[i])
                        baseSlots[i] = false;
                }
            }
        }
        return null;
    }

    private void RefreshDevicesLocked()
    {
        _lastRefreshUtc = DateTime.UtcNow;
        try
        {
            _directInput ??= new DirectInput();
            var attached = _directInput.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly);

            var attachedGuids = new HashSet<Guid>();
            foreach (var inst in attached)
                attachedGuids.Add(inst.InstanceGuid);

            // Dispose detached devices
            for (int i = _devices.Count - 1; i >= 0; i--)
            {
                if (!attachedGuids.Contains(_devices[i].InstanceGuid))
                {
                    _devices[i].Dispose();
                    _devices.RemoveAt(i);
                }
            }

            // Add newly attached devices (or update cooperative level if hwnd just arrived)
            foreach (var inst in attached)
            {
                var existing = _devices.FirstOrDefault(d => d.InstanceGuid == inst.InstanceGuid);
                if (existing != null)
                {
                    if (_hwnd != IntPtr.Zero)
                    {
                        try
                        {
                            existing.Joystick.Unacquire();
                            existing.Joystick.SetCooperativeLevel(_hwnd, CooperativeLevel.Background | CooperativeLevel.NonExclusive);
                            existing.Joystick.Acquire();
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
                    if (_hwnd != IntPtr.Zero)
                    {
                        joy.SetCooperativeLevel(_hwnd, CooperativeLevel.Background | CooperativeLevel.NonExclusive);
                    }
                    joy.Acquire();

                    string name = string.IsNullOrWhiteSpace(inst.ProductName)
                        ? (string.IsNullOrWhiteSpace(inst.InstanceName) ? "USB Controller" : inst.InstanceName.Trim())
                        : inst.ProductName.Trim();

                    int btnCount = joy.Capabilities.ButtonCount;
                    int povCount = joy.Capabilities.PovCount;

                    _devices.Add(new DeviceEntry
                    {
                        InstanceGuid = inst.InstanceGuid,
                        InstanceGuidString = inst.InstanceGuid.ToString("D"),
                        ProductName = name,
                        ShortName = HotasBindingSettings.ShortenDeviceName(name),
                        ButtonCount = btnCount,
                        PovCount = povCount,
                        Joystick = joy
                    });
                }
                catch
                {
                    // Skip devices that cannot be opened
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
                d.Joystick.Poll();
                d.Joystick.GetCurrentState(ref d.State);
                FillSlotsFromState(d.State, d.Slots);
                d.IsValid = true;
            }
            catch
            {
                try
                {
                    d.Joystick.Acquire();
                    d.Joystick.Poll();
                    d.Joystick.GetCurrentState(ref d.State);
                    FillSlotsFromState(d.State, d.Slots);
                    d.IsValid = true;
                }
                catch
                {
                    d.IsValid = false;
                    Array.Clear(d.Slots, 0, d.Slots.Length);
                }
            }
        }
    }

    private static void FillSlotsFromState(JoystickState state, bool[] slots)
    {
        Array.Clear(slots, 0, slots.Length);

        var buttons = state.Buttons;
        if (buttons != null)
        {
            int count = System.Math.Min(buttons.Length, MaxButtonsPerDevice);
            for (int i = 0; i < count; i++)
                slots[i] = buttons[i];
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
                    slots[baseIdx + 0] = true; // Up
                else if (val <= 13500)
                    slots[baseIdx + 1] = true; // Right
                else if (val <= 22500)
                    slots[baseIdx + 2] = true; // Down
                else
                    slots[baseIdx + 3] = true; // Left
            }
        }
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
            foreach (var d in _devices)
                d.Dispose();
            _devices.Clear();
            try { _directInput?.Dispose(); } catch { }
            _directInput = null;
        }
    }
}
