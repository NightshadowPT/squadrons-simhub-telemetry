using System.Runtime.InteropServices;

namespace SquadronsTelemetry.Windows.Input;

/// <summary>
/// Registers a Windows global hotkey (default F9) so the player can trigger Hands-Free Auto-Detect
/// directly from inside a full-screen or borderless game without ever Alt-Tabbing to the desktop.
/// </summary>
public sealed class GlobalHotkeyRegistration : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_NONE = 0x0000;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint VK_F9 = 0x78;
    private const int HotkeyId = 0x51A0;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private IntPtr _hwnd;
    private bool _registered;

    public string ActiveHotkeyLabel { get; private set; } = "F9";

    public bool TryRegister(IntPtr hwnd)
    {
        Unregister();
        _hwnd = hwnd;
        if (_hwnd == IntPtr.Zero)
            return false;

        if (RegisterHotKey(_hwnd, HotkeyId, MOD_NONE, VK_F9))
        {
            _registered = true;
            ActiveHotkeyLabel = "F9";
            return true;
        }

        // Fallback if another overlay already grabbed bare F9
        if (RegisterHotKey(_hwnd, HotkeyId, MOD_CONTROL | MOD_SHIFT, VK_F9))
        {
            _registered = true;
            ActiveHotkeyLabel = "Ctrl+Shift+F9";
            return true;
        }

        ActiveHotkeyLabel = "Unavailable";
        return false;
    }

    public static bool IsAutoDetectHotkeyMessage(int msg, IntPtr wParam) =>
        msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId;

    public void Unregister()
    {
        if (_registered && _hwnd != IntPtr.Zero)
        {
            try { UnregisterHotKey(_hwnd, HotkeyId); } catch { }
        }
        _registered = false;
        _hwnd = IntPtr.Zero;
    }

    public void Dispose() => Unregister();
}
