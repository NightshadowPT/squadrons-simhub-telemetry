using System.Runtime.InteropServices;

namespace SquadronsTelemetry.Windows.SystemIntegration;

/// <summary>
/// Applies native Windows 10 (1809+) and Windows 11 dark title bar styling via DWM attributes
/// (<c>DWMWA_USE_IMMERSIVE_DARK_MODE</c>, <c>DWMWA_CAPTION_COLOR</c>, <c>DWMWA_BORDER_COLOR</c>,
/// and <c>DWMWA_TEXT_COLOR</c>) so Motion Forge never shows a glaring white title bar, including
/// after launching hidden to System Tray and restoring via <c>ShowFromTray</c>.
/// </summary>
public static class DwmDarkTitleBar
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    // Forged Graphite & Ember Accent caption tokens (Win32 COLORREF is 0x00BBGGRR)
    private const int CaptionColorRef = 0x00130E0B; // #0B0E13 (BgCanvas)
    private const int BorderColorRef = 0x00413026;  // #263041 (BorderSubtle)
    private const int TextColorRef = 0x00F6EDE6;    // #E6EDF6 (TextPrimary)

    /// <summary>
    /// Applies immersive dark mode + Forged Graphite caption/border/text colors to the window handle.
    /// Safe no-op on older Windows versions or non-Windows test hosts.
    /// </summary>
    public static void Apply(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows())
            return;

        try
        {
            int enableDark = 1;
            int hr = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref enableDark, sizeof(int));
            if (hr != 0)
            {
                // Windows 10 1809–1909 fallback attribute ID
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref enableDark, sizeof(int));
            }

            // Windows 11 Build 22000+ exact Forged Graphite caption/border/text match (harmlessly ignored on Win10)
            int caption = CaptionColorRef;
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(int));

            int border = BorderColorRef;
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));

            int text = TextColorRef;
            _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref text, sizeof(int));
        }
        catch
        {
            // Never fail window initialization on older DWM builds
        }
    }

    /// <summary>
    /// Re-applies DWM attributes and forces a non-client frame repaint (useful after restoring from System Tray).
    /// </summary>
    public static void RefreshFrame(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows())
            return;

        Apply(hwnd);
        try
        {
            _ = SetWindowPos(
                hwnd,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
        catch
        {
            // Ignore non-fatal frame refresh failures
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);
}
