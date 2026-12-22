using System.Runtime.InteropServices;

namespace SquadronsTelemetry.Windows.Input;

/// <summary>
/// Registers Windows global hotkeys:
/// 1) Auto-Detect (F9, fallback Ctrl+Shift+F9)
/// 2) Soft E-Stop (F12, fallback Ctrl+Shift+F12) — works globally even while a game is fullscreen or in VR!
/// Also exposes a modifier-agnostic physical F12 key monitor (GetAsyncKeyState) so F12 / Shift+F12
/// unconditionally engages Soft E-Stop even if Steam/overlays reserved RegisterHotKey(VK_F12).
/// </summary>
public sealed class GlobalHotkeyRegistration : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_NONE = 0x0000;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_F9 = 0x78;
    private const uint VK_F12 = 0x7B;
    private const int AutoDetectHotkeyId = 0x51A0;
    private const int EmergencyStopHotkeyId = 0x51A1;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private IntPtr _hwnd;
    private bool _autoDetectRegistered;
    private bool _emergencyStopRegistered;

    public string ActiveHotkeyLabel { get; private set; } = "F9";
    public string ActiveEmergencyStopHotkeyLabel { get; private set; } = "F12";
    public bool IsEmergencyStopRegistered => _emergencyStopRegistered;
    public bool IsEmergencyStopFallback => _emergencyStopRegistered && !string.Equals(ActiveEmergencyStopHotkeyLabel, "F12", StringComparison.Ordinal);

    /// <summary>
    /// Modifier-agnostic physical F12 state check (works during Shift+F12 Boost, Ctrl+F12, Alt+F12,
    /// fullscreen/VR, and even when Steam/overlays steal RegisterHotKey for VK_F12).
    /// </summary>
    public static bool IsPhysicalF12Pressed()
    {
        try
        {
            return (GetAsyncKeyState((int)VK_F12) & 0x8000) != 0;
        }
        catch
        {
            return false;
        }
    }

    public bool TryRegister(IntPtr hwnd)
    {
        Unregister();
        _hwnd = hwnd;
        if (_hwnd == IntPtr.Zero)
            return false;

        // 1. Register global Auto-Detect hotkey (F9, fallback Ctrl+Shift+F9)
        if (RegisterHotKey(_hwnd, AutoDetectHotkeyId, MOD_NONE | MOD_NOREPEAT, VK_F9))
        {
            _autoDetectRegistered = true;
            ActiveHotkeyLabel = "F9";
        }
        else if (RegisterHotKey(_hwnd, AutoDetectHotkeyId, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_F9))
        {
            _autoDetectRegistered = true;
            ActiveHotkeyLabel = "Ctrl+Shift+F9";
        }
        else
        {
            ActiveHotkeyLabel = "Unavailable";
        }

        // 2. Register global Soft E-Stop hotkey (F12, fallback Ctrl+Shift+F12) — critical safety interlock
        if (RegisterHotKey(_hwnd, EmergencyStopHotkeyId, MOD_NONE | MOD_NOREPEAT, VK_F12))
        {
            _emergencyStopRegistered = true;
            ActiveEmergencyStopHotkeyLabel = "F12";
        }
        else if (RegisterHotKey(_hwnd, EmergencyStopHotkeyId, MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_F12))
        {
            _emergencyStopRegistered = true;
            ActiveEmergencyStopHotkeyLabel = "Ctrl+Shift+F12";
        }
        else
        {
            ActiveEmergencyStopHotkeyLabel = "F12 (HW Monitor)";
        }

        return _autoDetectRegistered || _emergencyStopRegistered;
    }

    public static bool IsAutoDetectHotkeyMessage(int msg, IntPtr wParam) =>
        msg == WM_HOTKEY && wParam.ToInt32() == AutoDetectHotkeyId;

    public static bool IsEmergencyStopHotkeyMessage(int msg, IntPtr wParam) =>
        msg == WM_HOTKEY && wParam.ToInt32() == EmergencyStopHotkeyId;

    public void Unregister()
    {
        if (_hwnd != IntPtr.Zero)
        {
            if (_autoDetectRegistered)
            {
                try { UnregisterHotKey(_hwnd, AutoDetectHotkeyId); } catch { }
            }
            if (_emergencyStopRegistered)
            {
                try { UnregisterHotKey(_hwnd, EmergencyStopHotkeyId); } catch { }
            }
        }
        _autoDetectRegistered = false;
        _emergencyStopRegistered = false;
        _hwnd = IntPtr.Zero;
    }

    public void Dispose() => Unregister();
}
