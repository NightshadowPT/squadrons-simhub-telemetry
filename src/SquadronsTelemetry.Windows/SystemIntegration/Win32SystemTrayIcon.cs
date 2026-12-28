using System.Runtime.InteropServices;

namespace SquadronsTelemetry.Windows.SystemIntegration;

/// <summary>
/// Lightweight pure-Win32 System Tray (<c>Shell_NotifyIconW</c>) icon with native context menu,
/// double-click / left-click restore, and automatic recovery if Windows Explorer restarts.
/// Avoids referencing System.Windows.Forms so WPF types remain unambiguous.
/// </summary>
public sealed class Win32SystemTrayIcon : IDisposable
{
    public const int CallbackMessageId = 0x8000 + 0x42; // WM_APP + 0x42

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;

    private const uint MenuCmdOpen = 1001;
    private const uint MenuCmdToggleMotion = 1002;
    private const uint MenuCmdExit = 1003;

    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private bool _ownsIcon;
    private uint _taskbarCreatedMsg;
    private string _tooltip = "Motion Forge";
    private bool _added;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? ToggleMotionRequested;
    public event Action? ExitRequested;
    public Func<bool>? IsMotionRunningProvider { get; set; }

    public bool IsAttached => _added && !_disposed;

    public bool Attach(IntPtr hwnd, string tooltip = "Motion Forge")
    {
        if (_disposed || hwnd == IntPtr.Zero || !OperatingSystem.IsWindows())
            return false;

        _hwnd = hwnd;
        _tooltip = SanitizeTooltip(tooltip);
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        if (_hIcon == IntPtr.Zero)
            (_hIcon, _ownsIcon) = LoadApplicationTrayIcon();

        return AddOrUpdateIcon(NimAdd);
    }

    public void UpdateTooltip(string tooltip)
    {
        if (_disposed || !_added || _hwnd == IntPtr.Zero)
            return;

        string cleaned = SanitizeTooltip(tooltip);
        if (cleaned == _tooltip)
            return;

        _tooltip = cleaned;
        AddOrUpdateIcon(NimModify);
    }

    /// <summary>
    /// Hooks into the host window's WndProc to handle tray icon clicks, context menu, and Explorer restarts.
    /// </summary>
    public bool ProcessWindowMessage(int msg, IntPtr wParam, IntPtr lParam)
    {
        if (_disposed)
            return false;

        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg && _hwnd != IntPtr.Zero)
        {
            _added = false;
            AddOrUpdateIcon(NimAdd);
            return false;
        }

        if (msg != CallbackMessageId)
            return false;

        int mouseEvent = (int)(lParam.ToInt64() & 0xFFFF);
        switch (mouseEvent)
        {
            case WmLButtonDblClk:
            case WmLButtonUp:
                OpenRequested?.Invoke();
                return true;

            case WmRButtonUp:
            case WmContextMenu:
                ShowContextMenu();
                return true;
        }

        return false;
    }

    private void ShowContextMenu()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero)
            return;

        try
        {
            bool motionRunning = IsMotionRunningProvider?.Invoke() ?? false;
            AppendMenuW(hMenu, MfString, (UIntPtr)MenuCmdOpen, "Open Motion Forge");
            AppendMenuW(hMenu, MfString, (UIntPtr)MenuCmdToggleMotion, motionRunning ? "Stop Motion (Park Flat)" : "Start Motion");
            AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MfString, (UIntPtr)MenuCmdExit, "Exit Motion Forge");
            SetMenuDefaultItem(hMenu, MenuCmdOpen, false);

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenuEx(hMenu, TpmReturnCmd | TpmRightButton, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case MenuCmdOpen:
                    OpenRequested?.Invoke();
                    break;
                case MenuCmdToggleMotion:
                    ToggleMotionRequested?.Invoke();
                    break;
                case MenuCmdExit:
                    ExitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private bool AddOrUpdateIcon(uint message)
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = CallbackMessageId,
            hIcon = _hIcon,
            szTip = _tooltip
        };

        bool ok = Shell_NotifyIconW(message, ref data);
        if (message == NimAdd)
            _added = ok;
        return ok;
    }

    private static (IntPtr IconHandle, bool OwnsHandle) LoadApplicationTrayIcon()
    {
        try
        {
            string exePath = WindowsStartupService.GetCurrentExecutablePath();
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                uint extracted = ExtractIconExW(exePath, 0, out IntPtr largeIcon, out IntPtr smallIcon, 1);
                if (extracted > 0)
                {
                    if (smallIcon != IntPtr.Zero)
                    {
                        if (largeIcon != IntPtr.Zero)
                            DestroyIcon(largeIcon);
                        return (smallIcon, true);
                    }
                    if (largeIcon != IntPtr.Zero)
                        return (largeIcon, true);
                }
            }
        }
        catch
        {
            // Fall back to default application icon below
        }

        // Standard Windows shared application icon fallback (IDI_APPLICATION = 32512; must not be destroyed)
        return (LoadIconW(IntPtr.Zero, (IntPtr)32512), false);
    }

    private static string SanitizeTooltip(string? tooltip)
    {
        string text = string.IsNullOrWhiteSpace(tooltip) ? "Motion Forge" : tooltip.Trim();
        return text.Length <= 120 ? text : text[..120];
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_added && _hwnd != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            try
            {
                var data = new NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                    hWnd = _hwnd,
                    uID = 1
                };
                Shell_NotifyIconW(NimDelete, ref data);
            }
            catch
            {
                // Ignore shell teardown errors
            }
            _added = false;
        }

        if (_hIcon != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            if (_ownsIcon)
            {
                try { DestroyIcon(_hIcon); } catch { }
            }
            _hIcon = IntPtr.Zero;
            _ownsIcon = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, [MarshalAs(UnmanagedType.Bool)] bool fByPos);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
