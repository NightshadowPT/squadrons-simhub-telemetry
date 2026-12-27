using System.Runtime.InteropServices;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Sources;

namespace SquadronsTelemetry.Windows.Input;

/// <summary>
/// Zero-dependency native Windows input reader supporting:
/// 1) WinMM Multimedia Joystick API (any HOTAS, flight stick, throttle, rudder pedals up to 16 devices, 6 axes + 32 buttons)
/// 2) XInput (Xbox / standard gamepads)
/// 3) Keyboard / Mouse fallback (W/S/A/D, Arrow keys, Shift=Boost, C=Drift, Space/LMB=Fire)
/// </summary>
public sealed class WindowsInputReader : IFlightInputProvider, IDisposable
{
    public sealed class ButtonCaptureBaseline
    {
        public required uint[] WinMmMasks { get; init; }
        public required bool[] GlobalKeysDown { get; init; }
    }

    public readonly record struct CapturedControllerInput(
        string DeviceGuid,
        string DeviceName,
        int WinMmJoystickIndex,
        int ButtonNumber,
        int VirtualKey = 0);

    private const uint JOY_RETURNALL = 0x000000FF;
    private const int JOYERR_NOERROR = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOYINFOEX
    {
        public uint dwSize;
        public uint dwFlags;
        public uint dwXpos;
        public uint dwYpos;
        public uint dwZpos;
        public uint dwRpos;
        public uint dwUpos;
        public uint dwVpos;
        public uint dwButtons;
        public uint dwButtonNumber;
        public uint dwPOV;
        public uint dwReserved1;
        public uint dwReserved2;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct JOYCAPSW
    {
        public ushort wMid;
        public ushort wPid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint wXmin;
        public uint wXmax;
        public uint wYmin;
        public uint wYmax;
        public uint wZmin;
        public uint wZmax;
        public uint wNumButtons;
        public uint wPeriodMin;
        public uint wPeriodMax;
        public uint wRmin;
        public uint wRmax;
        public uint wUmin;
        public uint wUmax;
        public uint wVmin;
        public uint wVmax;
        public uint wCaps;
        public uint wMaxAxes;
        public uint wNumAxes;
        public uint wMaxButtons;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szRegKey;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szOEMVxD;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_GAMEPAD
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_STATE
    {
        public uint dwPacketNumber;
        public XINPUT_GAMEPAD Gamepad;
    }

    [DllImport("winmm.dll")]
    private static extern uint joyGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern int joyGetPosEx(uint uJoyID, ref JOYINFOEX pji);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int joyGetDevCapsW(uint uJoyID, out JOYCAPSW pjc, uint cbjc);

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetState(uint dwUserIndex, out XINPUT_STATE pState);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private readonly DirectInputButtonHub _diHub = new();
    private readonly SquadronsTelemetry.Core.Safety.ShortcutModifierGuard _shortcutGuard = new();
    private readonly SquadronsTelemetry.Core.Safety.ShortcutModifierGuard _hotkeyShortcutGuard = new();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly Func<bool>? _isGameFocused;
    private float _keyboardThrottle = 0.5f;
    private float _keyboardOverlayThrottle;
    private double _lctrlSoloStartSec = -1.0;
    private uint _lastBrakeJoyId = uint.MaxValue;
    private int _lastBrakeAxisSlot = -1;
    private bool _brakeAxisInitialized;
    private bool _brakeAxisHasMoved;
    private float _brakeAxisRestSample;

    public WindowsInputReader(Func<bool>? isGameFocused = null)
    {
        _isGameFocused = isGameFocused;
    }

    private bool IsKeyboardInputAllowed() => _isGameFocused == null || _isGameFocused();

    public void SetWindowHandle(IntPtr hwnd) => _diHub.SetWindowHandle(hwnd);

    public IReadOnlyList<string> EnumerateDevices()
    {
        var list = new List<string>();

        // 1. Enumerate all DirectInput8 controllers (supports 128-button devices like VKB STECS, MOZA AB9, Virpil, WinWing)
        try
        {
            foreach (string diDev in _diHub.EnumerateDeviceDescriptions())
                list.Add(diDev);
        }
        catch
        {
            // DirectInput unavailable
        }

        // 2. Also list WinMM axis indices [0..15] for axis slot reference
        try
        {
            uint max = System.Math.Min(joyGetNumDevs(), 16u);
            var info = new JOYINFOEX
            {
                dwSize = (uint)Marshal.SizeOf<JOYINFOEX>(),
                dwFlags = JOY_RETURNALL
            };

            for (uint i = 0; i < max; i++)
            {
                if (joyGetPosEx(i, ref info) == JOYERR_NOERROR)
                {
                    string name = $"[WinMM {i}] Joystick #{i}";
                    if (joyGetDevCapsW(i, out var caps, (uint)Marshal.SizeOf<JOYCAPSW>()) == JOYERR_NOERROR &&
                        !string.IsNullOrWhiteSpace(caps.szPname))
                    {
                        name = $"[WinMM {i}] {caps.szPname} ({caps.wNumAxes} axes, {caps.wNumButtons} btns)";
                    }
                    list.Add(name);
                }
            }
        }
        catch
        {
            // Non-Windows or driver unavailable
        }

        try
        {
            for (uint i = 0; i < 4; i++)
            {
                if (XInputGetState(i, out _) == 0)
                    list.Add($"XInput Gamepad #{i}");
            }
        }
        catch
        {
            // XInput unavailable
        }

        if (list.Count == 0)
            list.Add("No HOTAS / Gamepad detected (Keyboard fallback active)");

        return list;
    }

    /// <summary>
    /// Finds the best matching WinMM joystick index for the given genre when no saved selection exists yet:
    /// prefers Simagic / steering wheels / pedals for Racing games and MOZA AB9 / VKB STECS / flight sticks for Flight games.
    /// </summary>
    public int FindPreferredWinMmJoystickIndex(bool isRacing)
    {
        string[] keywords = isRacing
            ? ["simagic", "alpha", "wheel", "pedal", "p1000", "p2000", "fanatec", "moza r", "g29", "g920", "g923", "t300", "thrustmaster"]
            : ["ab9", "moza", "vkb", "stecs", "gladiator", "gunfighter", "virpil", "winwing", "warthog", "hotas", "stick", "flight"];

        try
        {
            uint max = System.Math.Min(joyGetNumDevs(), 16u);
            var info = new JOYINFOEX
            {
                dwSize = (uint)Marshal.SizeOf<JOYINFOEX>(),
                dwFlags = JOY_RETURNALL
            };

            int firstConnected = -1;
            for (uint i = 0; i < max; i++)
            {
                if (joyGetPosEx(i, ref info) != JOYERR_NOERROR)
                    continue;

                if (firstConnected < 0)
                    firstConnected = (int)i;

                if (joyGetDevCapsW(i, out var caps, (uint)Marshal.SizeOf<JOYCAPSW>()) == JOYERR_NOERROR &&
                    !string.IsNullOrWhiteSpace(caps.szPname))
                {
                    foreach (string kw in keywords)
                    {
                        if (caps.szPname.Contains(kw, StringComparison.OrdinalIgnoreCase))
                            return (int)i;
                    }
                }
            }

            return firstConnected >= 0 ? firstConnected : 0;
        }
        catch
        {
            return 0;
        }
    }

    public FlightControlInput ReadInput(HotasBindingSettings bindings)
    {
        // Always poll DirectInput8 multi-device hub (covers VKB STECS 128 buttons, MOZA AB9, button boxes, etc.)
        _diHub.PollAll();

        // 1. Try WinMM HOTAS / Joystick for primary axes + combined multi-device buttons
        try
        {
            var joy = new JOYINFOEX
            {
                dwSize = (uint)Marshal.SizeOf<JOYINFOEX>(),
                dwFlags = JOY_RETURNALL
            };

            uint joyId = (uint)System.Math.Max(0, bindings.JoystickIndex);
            if (joyGetPosEx(joyId, ref joy) == JOYERR_NOERROR)
            {
                string devName = $"HOTAS #{joyId}";
                bool hasCaps = joyGetDevCapsW(joyId, out var caps, (uint)Marshal.SizeOf<JOYCAPSW>()) == JOYERR_NOERROR;
                if (hasCaps && !string.IsNullOrWhiteSpace(caps.szPname))
                {
                    devName = caps.szPname;
                }

                float[] axes =
                [
                    NormalizeSigned(joy.dwXpos),
                    NormalizeSigned(joy.dwYpos),
                    NormalizeSigned(joy.dwZpos),
                    NormalizeSigned(joy.dwRpos),
                    NormalizeSigned(joy.dwUpos),
                    NormalizeSigned(joy.dwVpos)
                ];

                float pitch = ApplyDeadzone(GetAxis(axes, bindings.PitchAxis), bindings.Deadzone) * (bindings.InvertPitchAxis ? -1f : 1f);
                float roll = ApplyDeadzone(GetAxis(axes, bindings.RollAxis), bindings.Deadzone) * (bindings.InvertRollAxis ? -1f : 1f);
                bool hasYawAxis = WinMmAxisCapabilities.HasAxis(caps.wCaps, hasCaps, bindings.YawAxis);
                float yaw = hasYawAxis
                    ? ApplyDeadzone(GetAxis(axes, bindings.YawAxis), bindings.Deadzone) * (bindings.InvertYawAxis ? -1f : 1f)
                    : 0f;

                float throttle;
                if (bindings.ThrottleDirectInputAxisIndex >= 0 &&
                    (!string.IsNullOrWhiteSpace(bindings.ThrottleDeviceId) || !string.IsNullOrWhiteSpace(bindings.ThrottleDeviceName)) &&
                    _diHub.TryGetAxisNormalized01(bindings.ThrottleDeviceId, bindings.ThrottleDeviceName, bindings.ThrottleDirectInputAxisIndex, bindings.InvertThrottleAxis, out float diThrottle))
                {
                    throttle = diThrottle;
                }
                else
                {
                    bool hasThrottleAxis = WinMmAxisCapabilities.HasAxis(caps.wCaps, hasCaps, bindings.ThrottleAxis);
                    throttle = WinMmAxisCapabilities.ResolveUnipolarAxis01(
                        GetAxis(axes, bindings.ThrottleAxis),
                        hasThrottleAxis,
                        bindings.InvertThrottleAxis);
                }

                if (_lastBrakeJoyId != joyId || _lastBrakeAxisSlot != bindings.BrakeAxis)
                {
                    _lastBrakeJoyId = joyId;
                    _lastBrakeAxisSlot = bindings.BrakeAxis;
                    _brakeAxisInitialized = false;
                    _brakeAxisHasMoved = false;
                    _brakeAxisRestSample = 0f;
                }

                bool hasBrakeAxis = WinMmAxisCapabilities.HasAxis(caps.wCaps, hasCaps, bindings.BrakeAxis);
                float brake = WinMmAxisCapabilities.ResolveBrakeAxis01(
                    GetAxis(axes, bindings.BrakeAxis),
                    hasBrakeAxis,
                    bindings.InvertBrakeAxis,
                    ref _brakeAxisHasMoved,
                    ref _brakeAxisRestSample,
                    ref _brakeAxisInitialized);

                bool fire1 = EvaluateActionButton(joyId, devName, joy.dwButtons, bindings.PrimaryFireDeviceId, bindings.PrimaryFireDeviceName, bindings.PrimaryFireJoystickIndex, bindings.PrimaryFireButton);
                bool boost = EvaluateActionButton(joyId, devName, joy.dwButtons, bindings.BoostDeviceId, bindings.BoostDeviceName, bindings.BoostJoystickIndex, bindings.BoostButton);
                bool drift = EvaluateActionButton(joyId, devName, joy.dwButtons, bindings.DriftDeviceId, bindings.DriftDeviceName, bindings.DriftJoystickIndex, bindings.DriftButton);
                bool fire2 = EvaluateActionButton(joyId, devName, joy.dwButtons, bindings.AuxFireDeviceId, bindings.AuxFireDeviceName, bindings.AuxFireJoystickIndex, bindings.AuxFireButton);

                var pressedList = new List<string>();
                // Show live pressed buttons from ALL DirectInput devices (VKB STECS, MOZA AB9, button boxes, etc.)
                _diHub.AppendAllPressedButtons(pressedList, maxToAdd: 6);
                if (pressedList.Count == 0)
                {
                    for (int b = 1; b <= 32; b++)
                    {
                        if (IsJoyButtonDown(joy.dwButtons, b))
                            pressedList.Add($"Btn #{b}");
                    }
                }

                // Coexistence Overlay A: XInput Gamepad alongside a plugged-in HOTAS (e.g. driving MAME with Xbox pad while MOZA AB9 is connected)
                if (bindings.UseXInputGamepad)
                {
                    try
                    {
                        for (uint i = 0; i < 4; i++)
                        {
                            if (XInputGetState(i, out var gpState) == 0)
                            {
                                var gp = gpState.Gamepad;
                                float gpPitch = ApplyDeadzone(gp.sThumbRY / 32767f, bindings.Deadzone) * (bindings.InvertPitchAxis ? 1f : -1f);
                                float gpYaw = ApplyDeadzone(gp.sThumbRX / 32767f, bindings.Deadzone) * (bindings.InvertYawAxis ? -1f : 1f);
                                float gpRoll = ApplyDeadzone(gp.sThumbLX / 32767f, bindings.Deadzone) * (bindings.InvertRollAxis ? -1f : 1f);
                                float gpRt = gp.bRightTrigger / 255f;
                                float gpLt = gp.bLeftTrigger / 255f;

                                bool gpActive = MathF.Abs(gpRoll) > 0.05f || MathF.Abs(gpPitch) > 0.05f ||
                                                MathF.Abs(gpYaw) > 0.05f || gpRt > 0.05f || gpLt > 0.05f || gp.wButtons != 0;
                                if (gpActive)
                                {
                                    if (MathF.Abs(roll) < 0.05f && MathF.Abs(gpRoll) > 0.05f) roll = gpRoll;
                                    if (MathF.Abs(pitch) < 0.05f && MathF.Abs(gpPitch) > 0.05f) pitch = gpPitch;
                                    if (MathF.Abs(yaw) < 0.05f && MathF.Abs(gpYaw) > 0.05f) yaw = gpYaw;
                                    if (gpRt > throttle) throttle = gpRt;
                                    if (gpLt > brake) brake = gpLt;
                                    if ((gp.wButtons & 0x0040) != 0 || (gp.wButtons & 0x1000) != 0) boost = true;
                                    if ((gp.wButtons & 0x2000) != 0) drift = true;
                                    if ((gp.wButtons & 0x4000) != 0) fire1 = true;
                                    if ((gp.wButtons & 0x0100) != 0 || (gp.wButtons & 0x0200) != 0) fire2 = true;
                                    devName = $"{devName} + XInput #{i}";
                                }
                                break;
                            }
                        }
                    }
                    catch
                    {
                        // XInput unavailable
                    }
                }

                // Coexistence Overlay B: Shortcut-guarded Keyboard driving & action keys alongside a plugged-in HOTAS
                // Hoist synchronous Win32 focus check once per frame (avoids redundant OpenProcess/GetForegroundWindow calls)
                bool hotasKbAllowed = IsKeyboardInputAllowed();
                if (bindings.UseKeyboardFallback)
                {
                    double nowSec = _clock.Elapsed.TotalSeconds;
                    bool altDown = IsKeyDown(0x12) || IsKeyDown(0xA4) || IsKeyDown(0xA5);
                    bool ctrlDown = IsKeyDown(0x11) || IsKeyDown(0xA2) || IsKeyDown(0xA3);
                    bool winDown = IsKeyDown(0x5B) || IsKeyDown(0x5C);
                    bool shiftDown = IsKeyDown(0x10) || IsKeyDown(0xA0) || IsKeyDown(0xA1);
                    bool tabDown = IsKeyDown(0x09);

                    bool guardBlocked = _shortcutGuard.UpdateFrame(altDown, ctrlDown, winDown, shiftDown, tabDown, nowSec);
                    bool kbAxisAllowed = hotasKbAllowed && !guardBlocked;

                    // Allow MAME's default solo Left-Ctrl gas pedal when held alone (> 80 ms) while game is focused
                    bool lctrlSolo = hotasKbAllowed && IsKeyDown(0xA2) && !altDown && !winDown && !shiftDown && !tabDown;
                    bool mameCtrlGas = false;
                    if (lctrlSolo)
                    {
                        if (_lctrlSoloStartSec < 0.0) _lctrlSoloStartSec = nowSec;
                        mameCtrlGas = (nowSec - _lctrlSoloStartSec) >= 0.08;
                    }
                    else
                    {
                        _lctrlSoloStartSec = -1.0;
                    }

                    bool kbGasDown = (kbAxisAllowed && (IsKeyDown(0x57) || IsKeyDown(0x26))) || mameCtrlGas;
                    if (kbGasDown)
                        _keyboardOverlayThrottle = System.Math.Min(1f, _keyboardOverlayThrottle + 0.045f);
                    else
                        _keyboardOverlayThrottle = System.Math.Max(0f, _keyboardOverlayThrottle - 0.04f);

                    if (_keyboardOverlayThrottle > throttle)
                        throttle = _keyboardOverlayThrottle;

                    if (kbAxisAllowed)
                    {
                        float kbSteer = (IsKeyDown(0x44) || IsKeyDown(0x27) ? 1f : 0f) - (IsKeyDown(0x41) || IsKeyDown(0x25) ? 1f : 0f);
                        if (MathF.Abs(roll) < 0.05f && MathF.Abs(kbSteer) > 0.01f)
                            roll = kbSteer;

                        float kbPitch = (IsKeyDown(0x28) ? 1f : 0f) - (IsKeyDown(0x26) ? 1f : 0f);
                        if (MathF.Abs(pitch) < 0.05f && MathF.Abs(kbPitch) > 0.01f)
                            pitch = kbPitch;

                        if (IsKeyDown(0x53) || IsKeyDown(0x28))
                            brake = System.Math.Max(brake, 1f);
                    }
                }

                if (IsActionKeyActive(bindings.PrimaryFireButton, bindings.PrimaryFireKeyVk, bindings.UseKeyboardFallback, hotasKbAllowed))
                {
                    fire1 = true;
                    pressedList.Add(HotasBindingSettings.FormatVirtualKeyName(bindings.PrimaryFireKeyVk));
                }
                if (IsActionKeyActive(bindings.BoostButton, bindings.BoostKeyVk, bindings.UseKeyboardFallback, hotasKbAllowed))
                {
                    boost = true;
                    pressedList.Add(HotasBindingSettings.FormatVirtualKeyName(bindings.BoostKeyVk));
                }
                if (IsActionKeyActive(bindings.DriftButton, bindings.DriftKeyVk, bindings.UseKeyboardFallback, hotasKbAllowed))
                {
                    drift = true;
                    pressedList.Add(HotasBindingSettings.FormatVirtualKeyName(bindings.DriftKeyVk));
                }
                if (IsActionKeyActive(bindings.AuxFireButton, bindings.AuxFireKeyVk, bindings.UseKeyboardFallback, hotasKbAllowed))
                {
                    fire2 = true;
                    pressedList.Add(HotasBindingSettings.FormatVirtualKeyName(bindings.AuxFireKeyVk));
                }

                return new FlightControlInput
                {
                    Pitch = pitch,
                    Roll = roll,
                    Yaw = yaw,
                    Throttle = throttle,
                    Brake = brake,
                    PrimaryFireHeld = fire1,
                    AuxFireHeld = fire2,
                    BoostHeld = boost,
                    DriftHeld = drift,
                    PressedButtonsText = pressedList.Count > 0 ? string.Join(", ", pressedList) : "None",
                    ActiveDeviceName = devName,
                    HasActiveDevice = true
                };
            }
        }
        catch
        {
            // Fall through to XInput
        }

        // 2. Try XInput Gamepad
        if (bindings.UseXInputGamepad)
        {
            try
            {
                for (uint i = 0; i < 4; i++)
                {
                    if (XInputGetState(i, out var state) == 0)
                    {
                        var gp = state.Gamepad;
                        float pitch = ApplyDeadzone(gp.sThumbRY / 32767f, bindings.Deadzone) * (bindings.InvertPitchAxis ? 1f : -1f);
                        float yaw = ApplyDeadzone(gp.sThumbRX / 32767f, bindings.Deadzone) * (bindings.InvertYawAxis ? -1f : 1f);
                        float roll = ApplyDeadzone(gp.sThumbLX / 32767f, bindings.Deadzone) * (bindings.InvertRollAxis ? -1f : 1f);
                        float throttleDelta = ApplyDeadzone(gp.sThumbLY / 32767f, bindings.Deadzone);
                        _keyboardThrottle = System.Math.Clamp(_keyboardThrottle + throttleDelta * 0.015f, 0f, 1f);

                        float rt = gp.bRightTrigger / 255f;
                        float lt = gp.bLeftTrigger / 255f;
                        float throttleOut = rt > 0.05f ? rt : _keyboardThrottle;

                        bool boost = (gp.wButtons & 0x0040) != 0 || (gp.wButtons & 0x1000) != 0; // L3 or A
                        bool drift = (gp.wButtons & 0x2000) != 0 || lt > 0.5f;                 // B or LT
                        bool fire = rt > 0.3f || (gp.wButtons & 0x4000) != 0;                  // RT or X
                        bool aux = (gp.wButtons & 0x0100) != 0 || (gp.wButtons & 0x0200) != 0; // LB/RB

                        var gpBtns = new List<string>();
                        if (fire) gpBtns.Add("Fire(RT/X)");
                        if (boost) gpBtns.Add("Boost(A/L3)");
                        if (drift) gpBtns.Add("Drift(B/LT)");
                        if (aux) gpBtns.Add("Aux(LB/RB)");

                        return new FlightControlInput
                        {
                            Pitch = pitch,
                            Roll = roll,
                            Yaw = yaw,
                            Throttle = throttleOut,
                            Brake = lt,
                            BoostHeld = boost,
                            DriftHeld = drift,
                            PrimaryFireHeld = fire,
                            AuxFireHeld = aux,
                            PressedButtonsText = gpBtns.Count > 0 ? string.Join(", ", gpBtns) : "None",
                            ActiveDeviceName = $"XInput Gamepad #{i}",
                            HasActiveDevice = true
                        };
                    }
                }
            }
            catch
            {
                // Fall through to Keyboard
            }
        }

        // 3. Keyboard / Mouse fallback
        if (bindings.UseKeyboardFallback)
        {
            try
            {
                bool kbAllowed = IsKeyboardInputAllowed();
                double nowSec = _clock.Elapsed.TotalSeconds;
                bool altDown = IsKeyDown(0x12) || IsKeyDown(0xA4) || IsKeyDown(0xA5);
                bool ctrlDown = IsKeyDown(0x11) || IsKeyDown(0xA2) || IsKeyDown(0xA3);
                bool winDown = IsKeyDown(0x5B) || IsKeyDown(0x5C);
                bool shiftDown = IsKeyDown(0x10) || IsKeyDown(0xA0) || IsKeyDown(0xA1);
                bool tabDown = IsKeyDown(0x09);

                // Always update ShortcutModifierGuard even when unfocused so Alt+Shift+Tab back into the game
                // properly arms modifier holdoff and latches Shift instead of firing Boost on frame 1 of focus!
                bool guardBlocked = _shortcutGuard.UpdateFrame(altDown, ctrlDown, winDown, shiftDown, tabDown, nowSec);
                bool anySystemShortcutHeld = !kbAllowed || guardBlocked;

                float pitch = anySystemShortcutHeld ? 0f : (IsKeyDown(0x28) ? 1f : 0f) - (IsKeyDown(0x26) ? 1f : 0f); // Down/Up arrows
                float roll = anySystemShortcutHeld ? 0f : (IsKeyDown(0x44) || IsKeyDown(0x27) ? 1f : 0f) - (IsKeyDown(0x41) || IsKeyDown(0x25) ? 1f : 0f);  // D/Right - A/Left
                float yaw = anySystemShortcutHeld ? 0f : (IsKeyDown(0x45) ? 1f : 0f) - (IsKeyDown(0x51) ? 1f : 0f);   // E/Q

                if (!anySystemShortcutHeld && (IsKeyDown(0x57) || IsKeyDown(0x26))) _keyboardThrottle = System.Math.Min(1f, _keyboardThrottle + 0.025f); // W / Up
                else _keyboardThrottle = System.Math.Max(0f, _keyboardThrottle - 0.015f);

                float brake = (!anySystemShortcutHeld && (IsKeyDown(0x53) || IsKeyDown(0x28))) ? 1f : 0f; // S / Down

                int fireVk = bindings.PrimaryFireKeyVk > 0 ? bindings.PrimaryFireKeyVk : 0x20;
                int boostVk = bindings.BoostKeyVk > 0 ? bindings.BoostKeyVk : 0x10;
                int driftVk = bindings.DriftKeyVk > 0 ? bindings.DriftKeyVk : 0x43;
                int auxVk = bindings.AuxFireKeyVk > 0 ? bindings.AuxFireKeyVk : 0x46;

                bool boostKey = _shortcutGuard.EvaluateActionKey(boostVk, IsVirtualKeyDown(boostVk), altDown, ctrlDown, winDown || !kbAllowed, shiftDown, tabDown, nowSec) && kbAllowed;
                bool driftKey = _shortcutGuard.EvaluateActionKey(driftVk, IsVirtualKeyDown(driftVk), altDown, ctrlDown, winDown || !kbAllowed, shiftDown, tabDown, nowSec) && kbAllowed;
                bool fireKey = _shortcutGuard.EvaluateActionKey(fireVk, IsVirtualKeyDown(fireVk), altDown, ctrlDown, winDown || !kbAllowed, shiftDown, tabDown, nowSec) && kbAllowed;
                bool auxKey = _shortcutGuard.EvaluateActionKey(auxVk, IsVirtualKeyDown(auxVk), altDown, ctrlDown, winDown || !kbAllowed, shiftDown, tabDown, nowSec) && kbAllowed;

                bool boost = boostKey || _diHub.IsButtonDown(bindings.BoostDeviceId, bindings.BoostDeviceName, bindings.BoostButton);
                bool drift = driftKey || _diHub.IsButtonDown(bindings.DriftDeviceId, bindings.DriftDeviceName, bindings.DriftButton);
                bool fire = fireKey || (!anySystemShortcutHeld && fireVk == 0x20 && IsKeyDown(0x01)) || _diHub.IsButtonDown(bindings.PrimaryFireDeviceId, bindings.PrimaryFireDeviceName, bindings.PrimaryFireButton);
                bool aux = auxKey || (!anySystemShortcutHeld && auxVk == 0x46 && IsKeyDown(0x02)) || _diHub.IsButtonDown(bindings.AuxFireDeviceId, bindings.AuxFireDeviceName, bindings.AuxFireButton);

                var keys = new List<string>();
                _diHub.AppendAllPressedButtons(keys, maxToAdd: 6);
                if (fireKey) keys.Add($"Fire({HotasBindingSettings.FormatVirtualKeyName(fireVk)})");
                if (boostKey) keys.Add($"Boost({HotasBindingSettings.FormatVirtualKeyName(boostVk)})");
                if (driftKey) keys.Add($"Drift({HotasBindingSettings.FormatVirtualKeyName(driftVk)})");
                if (auxKey) keys.Add($"Aux({HotasBindingSettings.FormatVirtualKeyName(auxVk)})");

                float throttleVal = _keyboardThrottle;
                if (bindings.ThrottleDirectInputAxisIndex >= 0 &&
                    (!string.IsNullOrWhiteSpace(bindings.ThrottleDeviceId) || !string.IsNullOrWhiteSpace(bindings.ThrottleDeviceName)) &&
                    _diHub.TryGetAxisNormalized01(bindings.ThrottleDeviceId, bindings.ThrottleDeviceName, bindings.ThrottleDirectInputAxisIndex, bindings.InvertThrottleAxis, out float diKbThrottle))
                {
                    throttleVal = diKbThrottle;
                }

                return new FlightControlInput
                {
                    Pitch = pitch,
                    Roll = roll,
                    Yaw = yaw,
                    Throttle = throttleVal,
                    Brake = brake,
                    BoostHeld = boost,
                    DriftHeld = drift,
                    PrimaryFireHeld = fire,
                    AuxFireHeld = aux,
                    PressedButtonsText = keys.Count > 0 ? string.Join(", ", keys) : "None",
                    ActiveDeviceName = "Keyboard / Mouse",
                    HasActiveDevice = false
                };
            }
            catch
            {
                // Non-Windows environment
            }
        }

        return new FlightControlInput { ActiveDeviceName = "None", HasActiveDevice = false };
    }

    public void BeginThrottleAxisCapture() => _diHub.BeginAxisCapture();
    public void EndThrottleAxisCapture() => _diHub.EndAxisCapture();
    public DirectInputButtonHub.CapturedDeviceAxis? PollCapturedThrottleAxis() => _diHub.PollCapturedAxis();

    /// <summary>
    /// Starts a 100 Hz latched DirectInput8 capture session across ALL attached USB HID controllers
    /// (128 buttons + 4 POV hats + 8 rocker/analog axes per device — covers VKB STECS, MOZA AB9, Virpil,
    /// WinWing, button boxes, etc.), plus snapshots WinMM joysticks (0..15) and global keyboard/mouse buttons.
    /// </summary>
    public ButtonCaptureBaseline CaptureAllInputBaselines()
    {
        _diHub.BeginCapture();
        return new ButtonCaptureBaseline
        {
            WinMmMasks = CaptureAllJoystickButtonMasks(),
            GlobalKeysDown = CaptureGlobalKeysSnapshot()
        };
    }

    public void EndInputCapture() => _diHub.EndCapture();

    /// <summary>
    /// Detects the first newly pressed button, POV hat, rocker axis, or global key/mouse button across ANY device.
    /// </summary>
    public CapturedControllerInput? DetectNewlyPressedControllerButton(ButtonCaptureBaseline baseline, int preferredJoystickIndex)
    {
        if (baseline == null)
            return null;

        // 1. DirectInput8 first (100 Hz latched — catches buttons #1..#128, POV hats, and spring-centered rocker axes!)
        var diHit = _diHub.PollCapturedHit();
        if (diHit is { } di)
        {
            return new CapturedControllerInput(
                DeviceGuid: di.DeviceGuid,
                DeviceName: di.DeviceName,
                WinMmJoystickIndex: -1,
                ButtonNumber: di.ButtonNumber);
        }

        // 2. Legacy WinMM fallback (for virtual/legacy drivers not exposed through DirectInput)
        var winMmHit = DetectNewlyPressedJoystickButton(baseline.WinMmMasks, preferredJoystickIndex);
        if (winMmHit is { } wm)
        {
            _diHub.EndCapture();
            string wmName = string.Empty;
            try
            {
                if (joyGetDevCapsW((uint)wm.JoystickIndex, out var caps, (uint)Marshal.SizeOf<JOYCAPSW>()) == JOYERR_NOERROR &&
                    !string.IsNullOrWhiteSpace(caps.szPname))
                {
                    wmName = caps.szPname.Trim();
                }
            }
            catch { }

            return new CapturedControllerInput(
                DeviceGuid: string.Empty,
                DeviceName: wmName,
                WinMmJoystickIndex: wm.JoystickIndex,
                ButtonNumber: wm.ButtonNumber);
        }

        // 3. Global keyboard & extra mouse buttons (MMB / Mouse4 / Mouse5 / synthetic VKB HID keyboard keys)
        int globalVk = DetectNewlyPressedGlobalKey(baseline.GlobalKeysDown);
        if (globalVk > 0)
        {
            _diHub.EndCapture();
            return new CapturedControllerInput(
                DeviceGuid: string.Empty,
                DeviceName: string.Empty,
                WinMmJoystickIndex: -1,
                ButtonNumber: 0,
                VirtualKey: globalVk);
        }

        return null;
    }

    private static bool[] CaptureGlobalKeysSnapshot()
    {
        var down = new bool[256];
        try
        {
            for (int vk = 0x04; vk <= 0xFE; vk++)
                down[vk] = IsKeyDown(vk);
        }
        catch { }
        return down;
    }

    private static int DetectNewlyPressedGlobalKey(bool[] baselineDown)
    {
        if (baselineDown == null || baselineDown.Length < 256)
            return 0;

        try
        {
            for (int vk = 0x04; vk <= 0xFE; vk++)
            {
                // Skip generic shift/ctrl/alt duplicates (prefer exact L/R VK 0xA0..0xA5), plus Esc/Del/Backspace/F12
                if (vk is 0x10 or 0x11 or 0x12 or 0x1B or 0x08 or 0x2E or 0x7B)
                    continue;

                bool cur = IsKeyDown(vk);
                if (cur && !baselineDown[vk])
                    return vk;

                if (!cur && baselineDown[vk])
                    baselineDown[vk] = false;
            }
        }
        catch { }
        return 0;
    }

    /// <summary>
    /// Snapshots the 32-bit button bitmasks of all connected WinMM joysticks (0..15).
    /// </summary>
    public uint[] CaptureAllJoystickButtonMasks()
    {
        var masks = new uint[16];
        try
        {
            uint max = System.Math.Min(joyGetNumDevs(), 16u);
            var info = new JOYINFOEX
            {
                dwSize = (uint)Marshal.SizeOf<JOYINFOEX>(),
                dwFlags = JOY_RETURNALL
            };
            for (uint i = 0; i < max; i++)
            {
                if (joyGetPosEx(i, ref info) == JOYERR_NOERROR)
                    masks[i] = info.dwButtons;
            }
        }
        catch
        {
            // Non-Windows or driver unavailable
        }
        return masks;
    }

    public (int JoystickIndex, int ButtonNumber)? DetectNewlyPressedJoystickButton(uint[] baselineMasks, int preferredJoystickIndex)
    {
        if (baselineMasks == null || baselineMasks.Length < 16)
            return null;

        try
        {
            uint max = System.Math.Min(joyGetNumDevs(), 16u);
            if (max == 0)
                return null;

            var info = new JOYINFOEX
            {
                dwSize = (uint)Marshal.SizeOf<JOYINFOEX>(),
                dwFlags = JOY_RETURNALL
            };

            // Check preferred joystick first
            if (preferredJoystickIndex >= 0 && preferredJoystickIndex < max)
            {
                if (joyGetPosEx((uint)preferredJoystickIndex, ref info) == JOYERR_NOERROR)
                {
                    uint newlyPressed = info.dwButtons & ~baselineMasks[preferredJoystickIndex];
                    baselineMasks[preferredJoystickIndex] &= info.dwButtons;
                    int btn = FindFirstSetButton(newlyPressed);
                    if (btn > 0)
                        return (preferredJoystickIndex, btn);
                }
            }

            // Check secondary joysticks / throttles / button boxes
            for (int i = 0; i < max; i++)
            {
                if (i == preferredJoystickIndex)
                    continue;
                if (joyGetPosEx((uint)i, ref info) == JOYERR_NOERROR)
                {
                    uint newlyPressed = info.dwButtons & ~baselineMasks[i];
                    baselineMasks[i] &= info.dwButtons;
                    int btn = FindFirstSetButton(newlyPressed);
                    if (btn > 0)
                        return (i, btn);
                }
            }
        }
        catch
        {
            // Non-Windows or driver unavailable
        }

        return null;
    }

    private bool EvaluateActionButton(
        uint primaryJoyId,
        string primaryDevName,
        uint primaryButtonsMask,
        string boundDeviceId,
        string boundDeviceName,
        int joyIndexOverride,
        int oneBasedButton)
    {
        if (oneBasedButton < 1 || oneBasedButton > DirectInputButtonHub.TotalSlotsPerDevice)
            return false;

        bool hasDiIdentity = !string.IsNullOrWhiteSpace(boundDeviceId) || !string.IsNullOrWhiteSpace(boundDeviceName);
        if (hasDiIdentity)
        {
            if (_diHub.IsButtonDown(boundDeviceId, boundDeviceName, oneBasedButton))
                return true;

            // Only fall back to WinMM primary mask if the bound device name matches the primary WinMM device
            // (so e.g. STECS: Btn #2 NEVER accidentally triggers on AB9: Btn #2!)
            if (oneBasedButton <= 32 &&
                !string.IsNullOrWhiteSpace(boundDeviceName) &&
                !string.IsNullOrWhiteSpace(primaryDevName) &&
                (primaryDevName.Contains(boundDeviceName, StringComparison.OrdinalIgnoreCase) ||
                 boundDeviceName.Contains(primaryDevName, StringComparison.OrdinalIgnoreCase)))
            {
                return IsJoyButtonDown(primaryButtonsMask, oneBasedButton);
            }

            return false;
        }

        return IsActionJoyButtonDown(primaryJoyId, primaryButtonsMask, joyIndexOverride, oneBasedButton);
    }

    private static int FindFirstSetButton(uint mask)
    {
        if (mask == 0)
            return 0;
        for (int b = 1; b <= 32; b++)
        {
            if ((mask & (1u << (b - 1))) != 0)
                return b;
        }
        return 0;
    }

    private static bool IsActionJoyButtonDown(uint primaryJoyId, uint primaryButtonsMask, int joyIndexOverride, int oneBasedButton)
    {
        if (oneBasedButton < 1 || oneBasedButton > 32)
            return false;

        if (joyIndexOverride < 0 || (uint)joyIndexOverride == primaryJoyId)
            return IsJoyButtonDown(primaryButtonsMask, oneBasedButton);

        try
        {
            var secondary = new JOYINFOEX
            {
                dwSize = (uint)Marshal.SizeOf<JOYINFOEX>(),
                dwFlags = JOY_RETURNALL
            };
            if (joyGetPosEx((uint)joyIndexOverride, ref secondary) == JOYERR_NOERROR)
                return IsJoyButtonDown(secondary.dwButtons, oneBasedButton);
        }
        catch
        {
            // Secondary device unavailable
        }
        return false;
    }

    private bool IsActionKeyActive(int joyButton, int keyVk, bool allowKeyboardFallback, bool? cachedKbAllowed = null)
    {
        if (keyVk <= 0)
            return false;
        if (!allowKeyboardFallback && joyButton > 0)
            return false;

        bool kbAllowed = cachedKbAllowed ?? IsKeyboardInputAllowed();
        double nowSec = _clock.Elapsed.TotalSeconds;
        bool altDown = IsKeyDown(0x12) || IsKeyDown(0xA4) || IsKeyDown(0xA5);
        bool ctrlDown = IsKeyDown(0x11) || IsKeyDown(0xA2) || IsKeyDown(0xA3);
        bool winDown = IsKeyDown(0x5B) || IsKeyDown(0x5C);
        bool shiftDown = IsKeyDown(0x10) || IsKeyDown(0xA0) || IsKeyDown(0xA1);
        bool tabDown = IsKeyDown(0x09);

        _shortcutGuard.UpdateFrame(altDown, ctrlDown, winDown, shiftDown, tabDown, nowSec);
        // Latch any key already held while unfocused so Alt+Shift+Tab back into the game cannot fire Boost on frame 1
        bool active = _shortcutGuard.EvaluateActionKey(keyVk, IsVirtualKeyDown(keyVk), altDown, ctrlDown, winDown || !kbAllowed, shiftDown, tabDown, nowSec);
        return kbAllowed && active;
    }

    /// <summary>
    /// Polls the user's configured in-game motion toggle hotkey (either a USB DirectInput/WinMM HOTAS/wheel/gamepad button
    /// or a keyboard key) across ALL telemetry sources (ControllerPhysics, MemoryReader, MAME, ExternalUDP).
    /// Strictly forbids VK_F12 (Soft E-STOP) and uses a dedicated ShortcutModifierGuard to reject OS shortcut chords.
    /// </summary>
    public bool IsMotionToggleHotkeyDown(
        int keyVk,
        int buttonNumber,
        int winMmJoyIndex,
        string? deviceGuid,
        string? deviceName,
        bool requireGameFocus)
    {
        try
        {
            if (buttonNumber > 0)
            {
                _diHub.PollAll();
                if (_diHub.IsButtonDown(deviceGuid, deviceName, buttonNumber))
                    return true;

                if (winMmJoyIndex >= 0 && buttonNumber <= 32)
                {
                    var info = new JOYINFOEX
                    {
                        dwSize = (uint)Marshal.SizeOf<JOYINFOEX>(),
                        dwFlags = JOY_RETURNALL
                    };
                    if (joyGetPosEx((uint)winMmJoyIndex, ref info) == JOYERR_NOERROR &&
                        IsJoyButtonDown(info.dwButtons, buttonNumber))
                    {
                        return true;
                    }
                }
                return false;
            }

            // Strictly reserve VK_F12 (0x7B) for Soft E-STOP
            if (keyVk <= 0 || keyVk == 0x7B)
                return false;

            bool kbAllowed = !requireGameFocus || IsKeyboardInputAllowed();
            double nowSec = _clock.Elapsed.TotalSeconds;
            bool altDown = IsKeyDown(0x12) || IsKeyDown(0xA4) || IsKeyDown(0xA5);
            bool ctrlDown = IsKeyDown(0x11) || IsKeyDown(0xA2) || IsKeyDown(0xA3);
            bool winDown = IsKeyDown(0x5B) || IsKeyDown(0x5C);
            bool shiftDown = IsKeyDown(0x10) || IsKeyDown(0xA0) || IsKeyDown(0xA1);
            bool tabDown = IsKeyDown(0x09);

            _hotkeyShortcutGuard.UpdateFrame(altDown, ctrlDown, winDown, shiftDown, tabDown, nowSec);
            bool active = _hotkeyShortcutGuard.EvaluateActionKey(
                keyVk,
                IsVirtualKeyDown(keyVk),
                altDown,
                ctrlDown,
                winDown || !kbAllowed,
                shiftDown,
                tabDown,
                nowSec);
            return kbAllowed && active;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsVirtualKeyDown(int vKey)
    {
        if (vKey <= 0)
            return false;
        if (vKey == 0x10)
            return IsKeyDown(0x10) || IsKeyDown(0xA0) || IsKeyDown(0xA1);
        if (vKey == 0x11)
            return IsKeyDown(0x11) || IsKeyDown(0xA2) || IsKeyDown(0xA3);
        if (vKey == 0x12)
            return IsKeyDown(0x12) || IsKeyDown(0xA4) || IsKeyDown(0xA5);
        return IsKeyDown(vKey);
    }

    private static float NormalizeSigned(uint raw) => (raw / 32767.5f) - 1.0f;

    private static float GetAxis(float[] axes, int idx) =>
        idx >= 0 && idx < axes.Length ? axes[idx] : 0f;

    private static float ApplyDeadzone(float value, float dz)
    {
        dz = System.Math.Clamp(dz, 0f, 0.45f);
        float abs = MathF.Abs(value);
        if (abs <= dz)
            return 0f;
        return MathF.CopySign((abs - dz) / (1f - dz), value);
    }

    private static bool IsJoyButtonDown(uint mask, int oneBasedButton)
    {
        if (oneBasedButton < 1 || oneBasedButton > 32)
            return false;
        return (mask & (1u << (oneBasedButton - 1))) != 0;
    }

    private static bool IsKeyDown(int vKey) => (GetAsyncKeyState(vKey) & 0x8000) != 0;

    public void Dispose() => _diHub.Dispose();
}
