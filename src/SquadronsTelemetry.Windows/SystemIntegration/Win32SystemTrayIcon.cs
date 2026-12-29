using System.Runtime.InteropServices;

namespace SquadronsTelemetry.Windows.SystemIntegration;

public enum TrayIconVisualState
{
    Standby = 0,       // Slate #94A3B8
    Live = 1,          // Emerald #22C55E
    Attention = 2,     // Signal Gold #FACC15
    EmergencyStop = 3  // Crimson #EF4444
}

/// <summary>
/// Lightweight pure-Win32 System Tray (<c>Shell_NotifyIconW</c>) icon with native context menu,
/// double-click / left-click restore, live color-coded state badge (Standby / LIVE / Attention / E-STOP),
/// and automatic recovery if Windows Explorer restarts.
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
    private IntPtr _baseIcon;
    private bool _ownsBaseIcon;
    private IntPtr _hIcon;
    private readonly Dictionary<TrayIconVisualState, IntPtr> _stateIcons = new();
    private TrayIconVisualState _visualState = TrayIconVisualState.Standby;
    private uint _taskbarCreatedMsg;
    private string _tooltip = "Motion Forge";
    private bool _added;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? ToggleMotionRequested;
    public event Action? ExitRequested;
    public Func<bool>? IsMotionRunningProvider { get; set; }

    public bool IsAttached => _added && !_disposed;
    public TrayIconVisualState VisualState => _visualState;

    public bool Attach(IntPtr hwnd, string tooltip = "Motion Forge")
    {
        if (_disposed || hwnd == IntPtr.Zero || !OperatingSystem.IsWindows())
            return false;

        _hwnd = hwnd;
        _tooltip = SanitizeTooltip(tooltip);
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        if (_baseIcon == IntPtr.Zero)
            (_baseIcon, _ownsBaseIcon) = LoadApplicationTrayIcon();

        _hIcon = ResolveStateIcon(_visualState);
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
    /// Updates the live color-coded tray icon state badge (Standby / Live / Attention / E-Stop) and optional tooltip.
    /// Zero allocations or shell calls when both state and tooltip are unchanged.
    /// </summary>
    public void SetVisualState(TrayIconVisualState state, string? tooltip = null)
    {
        if (_disposed || !_added || _hwnd == IntPtr.Zero)
            return;

        string nextTooltip = tooltip != null ? SanitizeTooltip(tooltip) : _tooltip;
        if (state == _visualState && nextTooltip == _tooltip)
            return;

        _visualState = state;
        _tooltip = nextTooltip;
        _hIcon = ResolveStateIcon(state);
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

    private IntPtr ResolveStateIcon(TrayIconVisualState state)
    {
        if (!OperatingSystem.IsWindows() || _baseIcon == IntPtr.Zero)
            return _baseIcon;

        if (_stateIcons.TryGetValue(state, out IntPtr cached) && cached != IntPtr.Zero)
            return cached;

        // Standby uses the clean forged anvil icon with a subtle slate dot; Live/Attention/E-Stop use bright dots
        (byte r, byte g, byte b) = state switch
        {
            TrayIconVisualState.Live => ((byte)0x22, (byte)0xC5, (byte)0x5E),
            TrayIconVisualState.Attention => ((byte)0xFA, (byte)0xCC, (byte)0x15),
            TrayIconVisualState.EmergencyStop => ((byte)0xEF, (byte)0x44, (byte)0x44),
            _ => ((byte)0x94, (byte)0xA3, (byte)0xB8)
        };

        IntPtr badged = CreateBadgedIcon(_baseIcon, r, g, b);
        if (badged != IntPtr.Zero)
        {
            _stateIcons[state] = badged;
            return badged;
        }
        return _baseIcon;
    }

    private static unsafe IntPtr CreateBadgedIcon(IntPtr baseIcon, byte dotR, byte dotG, byte dotB)
    {
        const int size = 32;
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr colorBmp = IntPtr.Zero;
        IntPtr maskBmp = IntPtr.Zero;
        IntPtr prevObj = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
                return IntPtr.Zero;

            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
                return IntPtr.Zero;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = size,
                    biHeight = -size, // top-down BGRA
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };

            colorBmp = CreateDIBSection(screenDc, ref bmi, 0, out IntPtr bitsPtr, IntPtr.Zero, 0);
            if (colorBmp == IntPtr.Zero || bitsPtr == IntPtr.Zero)
                return IntPtr.Zero;

            // Zero pixel buffer (fully transparent) then draw base forged anvil icon
            new Span<byte>(bitsPtr.ToPointer(), size * size * 4).Clear();
            prevObj = SelectObject(memDc, colorBmp);
            DrawIconEx(memDc, 0, 0, baseIcon, size, size, 0, IntPtr.Zero, 0x0003 /* DI_NORMAL */);
            SelectObject(memDc, prevObj);
            prevObj = IntPtr.Zero;

            // Composite crisp circular state badge in bottom-right corner (radius 6.2px + dark #0B0E13 border ring)
            byte* px = (byte*)bitsPtr.ToPointer();
            const double cx = 24.5;
            const double cy = 24.5;
            const double innerR = 5.2;
            const double outerR = 7.0;
            for (int y = 16; y < size; y++)
            {
                for (int x = 16; x < size; x++)
                {
                    double dist = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                    if (dist <= outerR)
                    {
                        int offset = (y * size + x) * 4;
                        if (dist <= innerR)
                        {
                            px[offset + 0] = dotB;
                            px[offset + 1] = dotG;
                            px[offset + 2] = dotR;
                            px[offset + 3] = 255;
                        }
                        else
                        {
                            px[offset + 0] = 0x13;
                            px[offset + 1] = 0x0E;
                            px[offset + 2] = 0x0B;
                            px[offset + 3] = 255;
                        }
                    }
                }
            }

            maskBmp = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
            var iconInfo = new ICONINFO
            {
                fIcon = true,
                hbmMask = maskBmp,
                hbmColor = colorBmp
            };
            return CreateIconIndirect(ref iconInfo);
        }
        catch
        {
            return IntPtr.Zero;
        }
        finally
        {
            if (prevObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, prevObj);
            if (maskBmp != IntPtr.Zero) DeleteObject(maskBmp);
            if (colorBmp != IntPtr.Zero) DeleteObject(colorBmp);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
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

        if (OperatingSystem.IsWindows())
        {
            foreach (var h in _stateIcons.Values)
            {
                if (h != IntPtr.Zero)
                {
                    try { DestroyIcon(h); } catch { }
                }
            }
            _stateIcons.Clear();

            if (_baseIcon != IntPtr.Zero)
            {
                if (_ownsBaseIcon)
                {
                    try { DestroyIcon(_baseIcon); } catch { }
                }
                _baseIcon = IntPtr.Zero;
                _ownsBaseIcon = false;
            }
        }
        _hIcon = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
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

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, IntPtr lpBits);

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
