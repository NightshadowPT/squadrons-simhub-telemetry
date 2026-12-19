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
public sealed class WindowsInputReader : IFlightInputProvider
{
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

    private float _keyboardThrottle = 0.5f;

    public IReadOnlyList<string> EnumerateDevices()
    {
        var list = new List<string>();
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
                    string name = $"Joystick #{i}";
                    if (joyGetDevCapsW(i, out var caps, (uint)Marshal.SizeOf<JOYCAPSW>()) == JOYERR_NOERROR &&
                        !string.IsNullOrWhiteSpace(caps.szPname))
                    {
                        name = $"[{i}] {caps.szPname} ({caps.wNumAxes} axes, {caps.wNumButtons} btns)";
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

    public FlightControlInput ReadInput(HotasBindingSettings bindings)
    {
        // 1. Try WinMM HOTAS / Joystick first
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
                if (joyGetDevCapsW(joyId, out var caps, (uint)Marshal.SizeOf<JOYCAPSW>()) == JOYERR_NOERROR &&
                    !string.IsNullOrWhiteSpace(caps.szPname))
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
                float yaw = ApplyDeadzone(GetAxis(axes, bindings.YawAxis), bindings.Deadzone) * (bindings.InvertYawAxis ? -1f : 1f);

                float rawThrottle = GetAxis(axes, bindings.ThrottleAxis);
                if (bindings.InvertThrottleAxis) rawThrottle = -rawThrottle;
                float throttle = System.Math.Clamp((rawThrottle + 1f) * 0.5f, 0f, 1f);

                float brake = 0f;
                if (bindings.BrakeAxis >= 0 && bindings.BrakeAxis < axes.Length)
                {
                    float rawBrake = GetAxis(axes, bindings.BrakeAxis);
                    if (bindings.InvertBrakeAxis) rawBrake = -rawBrake;
                    brake = System.Math.Clamp((rawBrake + 1f) * 0.5f, 0f, 1f);
                }

                bool fire1 = IsJoyButtonDown(joy.dwButtons, bindings.PrimaryFireButton);
                bool boost = IsJoyButtonDown(joy.dwButtons, bindings.BoostButton);
                bool drift = IsJoyButtonDown(joy.dwButtons, bindings.DriftButton);
                bool fire2 = IsJoyButtonDown(joy.dwButtons, bindings.AuxFireButton);

                var pressedList = new List<string>();
                for (int b = 1; b <= 32; b++)
                {
                    if (IsJoyButtonDown(joy.dwButtons, b))
                        pressedList.Add($"Btn #{b}");
                }

                // Also allow mixing keyboard action keys (Space/Shift/C/F) while flying with a HOTAS!
                if (bindings.UseKeyboardFallback)
                {
                    if (IsKeyDown(0x20)) { fire1 = true; pressedList.Add("Space"); }
                    if (IsKeyDown(0xA0) || IsKeyDown(0x10)) { boost = true; pressedList.Add("Shift"); }
                    if (IsKeyDown(0x43)) { drift = true; pressedList.Add("C"); }
                    if (IsKeyDown(0x46) || IsKeyDown(0xA3)) { fire2 = true; pressedList.Add("AuxKey"); }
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
                float pitch = (IsKeyDown(0x28) ? 1f : 0f) - (IsKeyDown(0x26) ? 1f : 0f); // Down/Up arrows
                float roll = (IsKeyDown(0x44) || IsKeyDown(0x27) ? 1f : 0f) - (IsKeyDown(0x41) || IsKeyDown(0x25) ? 1f : 0f);  // D/Right - A/Left
                float yaw = (IsKeyDown(0x45) ? 1f : 0f) - (IsKeyDown(0x51) ? 1f : 0f);   // E/Q

                if (IsKeyDown(0x57) || IsKeyDown(0x26)) _keyboardThrottle = System.Math.Min(1f, _keyboardThrottle + 0.025f); // W / Up
                else _keyboardThrottle = System.Math.Max(0f, _keyboardThrottle - 0.015f);

                float brake = (IsKeyDown(0x53) || IsKeyDown(0x28)) ? 1f : 0f; // S / Down

                bool boost = IsKeyDown(0xA0) || IsKeyDown(0x10); // Left Shift
                bool drift = IsKeyDown(0x43);                     // C
                bool fire = IsKeyDown(0x20) || IsKeyDown(0x01);  // Space or Left Mouse
                bool aux = IsKeyDown(0x46) || IsKeyDown(0x02);   // F or Right Mouse

                var keys = new List<string>();
                if (fire) keys.Add("Fire(Space/LMB)");
                if (boost) keys.Add("Boost(Shift)");
                if (drift) keys.Add("Drift(C)");
                if (aux) keys.Add("Aux(F/RMB)");

                return new FlightControlInput
                {
                    Pitch = pitch,
                    Roll = roll,
                    Yaw = yaw,
                    Throttle = _keyboardThrottle,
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
}
