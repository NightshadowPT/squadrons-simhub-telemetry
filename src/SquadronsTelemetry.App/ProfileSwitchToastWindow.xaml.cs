using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.App;

/// <summary>
/// Branded bottom-right desktop toast notification shown whenever Motion Forge automatically
/// switches game profiles (via direct running-game detection or MAME ROM detection).
/// Uses <c>WS_EX_NOACTIVATE</c> + <c>SW_SHOWNOACTIVATE</c> + <c>WM_MOUSEACTIVATE -&gt; MA_NOACTIVATE</c>
/// so it floats cleanly above games and desktop without ever stealing focus or minimizing fullscreen apps.
/// </summary>
public partial class ProfileSwitchToastWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTopMost = 0x00000008;
    private const int WsExNoActivate = 0x08000000;
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;
    private const int SwShowNoActivate = 4;
    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    private static readonly TimeSpan DefaultDisplayDuration = TimeSpan.FromSeconds(4.5);

    private readonly DispatcherTimer _dismissTimer;
    private HwndSource? _hwndSource;
    private bool _allowClose;
    private bool _isFadingOut;
    private bool _isHoverPaused;

    public ProfileSwitchToastWindow()
    {
        InitializeComponent();
        LoadCrispLogoIcon();

        _dismissTimer = new DispatcherTimer
        {
            Interval = DefaultDisplayDuration
        };
        _dismissTimer.Tick += (_, _) => BeginFadeOut();

        SourceInitialized += OnSourceInitialized;
        Closing += OnToastClosing;
    }

    /// <summary>
    /// Displays or updates the bottom-right popup in-place without activating or stealing focus.
    /// </summary>
    public void ShowNotification(AutoProfileSwitchNotification notification, TimeSpan? duration = null)
    {
        if (notification == null)
            return;

        TimeSpan activeDuration = duration ?? DefaultDisplayDuration;

        ApplyNotificationVisuals(notification);
        PositionBottomRight();

        _isFadingOut = false;
        _isHoverPaused = false;
        _dismissTimer.Stop();
        _dismissTimer.Interval = activeDuration;

        // Cancel any in-flight opacity / slide / countdown animations before starting fresh
        ToastRoot.BeginAnimation(OpacityProperty, null);
        ToastSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        CountdownBar.BeginAnimation(WidthProperty, null);

        bool wasVisible = IsVisible;
        if (!wasVisible)
        {
            ToastRoot.Opacity = 0.0;
            ToastSlideTransform.Y = 18.0;
            ShowWithoutActivating();
        }
        else
        {
            EnsureTopMostNoActivate();
            ToastRoot.Opacity = 1.0;
            ToastSlideTransform.Y = 0.0;
        }

        // Slide-up + fade-in entrance (or crisp micro-pulse if updating in-place on rapid MAME ROM refinement)
        var fadeIn = new DoubleAnimation(wasVisible ? 0.85 : 0.0, 1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        ToastRoot.BeginAnimation(OpacityProperty, fadeIn);

        var slideIn = new DoubleAnimation(wasVisible ? 4.0 : 18.0, 0.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        ToastSlideTransform.BeginAnimation(TranslateTransform.YProperty, slideIn);

        StartCountdownBar(activeDuration);
        _dismissTimer.Start();
    }

    /// <summary>
    /// Permanently closes the popup window during application shutdown.
    /// </summary>
    public void ForceClose()
    {
        _allowClose = true;
        _dismissTimer.Stop();
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        try { Close(); } catch { }
    }

    private void ApplyNotificationVisuals(AutoProfileSwitchNotification notification)
    {
        HeadlineText.Text = $"{notification.Headline}:";
        ProfileNameText.Text = notification.ProfileName;
        DetailLineText.Text = notification.DetailLine;
        SourceBadgeText.Text = notification.BadgeText;

        Color accentColor;
        Color badgeBg;
        Color badgeBorder;
        Color badgeFg;

        if (notification.IsPreview)
        {
            accentColor = Color.FromRgb(0xF9, 0x73, 0x16); // Forged Ember
            badgeBg = Color.FromArgb(0x22, 0xFA, 0xCC, 0x15);
            badgeBorder = Color.FromArgb(0x66, 0xFA, 0xCC, 0x15);
            badgeFg = Color.FromRgb(0xFA, 0xCC, 0x15);
        }
        else if (notification.IsMameDetection)
        {
            accentColor = Color.FromRgb(0x38, 0xBD, 0xF8); // Telemetry Cyan for MAME ROM switch
            badgeBg = Color.FromArgb(0x22, 0x38, 0xBD, 0xF8);
            badgeBorder = Color.FromArgb(0x66, 0x38, 0xBD, 0xF8);
            badgeFg = Color.FromRgb(0x38, 0xBD, 0xF8);
        }
        else
        {
            accentColor = Color.FromRgb(0xF9, 0x73, 0x16); // Forged Ember for Direct Game auto-detect
            badgeBg = Color.FromArgb(0x22, 0x22, 0xC5, 0x5E);
            badgeBorder = Color.FromArgb(0x66, 0x22, 0xC5, 0x5E);
            badgeFg = Color.FromRgb(0x4A, 0xDE, 0x80);
        }

        AccentStripe.Background = new SolidColorBrush(accentColor);
        CountdownBar.Background = new SolidColorBrush(accentColor);
        SourceBadgeBorder.Background = new SolidColorBrush(badgeBg);
        SourceBadgeBorder.BorderBrush = new SolidColorBrush(badgeBorder);
        SourceBadgeText.Foreground = new SolidColorBrush(badgeFg);
    }

    private void LoadCrispLogoIcon()
    {
        try
        {
            var bmp = new BitmapImage(new Uri("pack://application:,,,/Assets/motion_forge_app_icon_transparent.png", UriKind.Absolute));
            bmp.Freeze();
            LogoImage.Source = bmp;
            return;
        }
        catch
        {
            // Fall back to embedded AppIcon.ico below
        }

        try
        {
            var uri = new Uri("pack://application:,,,/Assets/AppIcon.ico", UriKind.Absolute);
            var decoder = new IconBitmapDecoder(uri, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapFrame? bestFrame = decoder.Frames
                .OrderByDescending(f => f.PixelWidth)
                .FirstOrDefault();

            if (bestFrame != null)
            {
                bestFrame.Freeze();
                LogoImage.Source = bestFrame;
                return;
            }
        }
        catch
        {
            // Fallback to direct BitmapImage below
        }

        try
        {
            LogoImage.Source = new BitmapImage(new Uri("pack://application:,,,/Assets/AppIcon.ico", UriKind.Absolute));
        }
        catch
        {
            // Safe ignore if asset missing in headless test runner
        }
    }

    private void PositionBottomRight()
    {
        Rect workArea = SystemParameters.WorkArea;
        const double edgePadding = 10.0;
        Left = workArea.Right - Width - edgePadding;
        Top = workArea.Bottom - Height - edgePadding;
    }

    private void ShowWithoutActivating()
    {
        var helper = new WindowInteropHelper(this);
        IntPtr hwnd = helper.EnsureHandle();
        ApplyNoActivateStyles(hwnd);

        // WPF Show() respects ShowActivated="False", and Win32 SW_SHOWNOACTIVATE guarantees zero focus steal
        Show();
        ShowWindow(hwnd, SwShowNoActivate);
        EnsureTopMostNoActivate();
    }

    private void EnsureTopMostNoActivate()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
        }
    }

    private void StartCountdownBar(TimeSpan duration)
    {
        double barWidth = Math.Max(0, Width - 26); // matches inner card width (412 - 24 margin - 2 border)
        CountdownBar.Width = barWidth;
        var shrink = new DoubleAnimation(barWidth, 0.0, duration);
        CountdownBar.BeginAnimation(WidthProperty, shrink);
    }

    private void BeginFadeOut()
    {
        if (_isFadingOut || !IsVisible)
            return;

        _isFadingOut = true;
        _dismissTimer.Stop();

        var fadeOut = new DoubleAnimation(ToastRoot.Opacity, 0.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (_isFadingOut)
            {
                Hide();
                _isFadingOut = false;
            }
        };
        ToastRoot.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnToastMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isFadingOut)
            return;
        _isHoverPaused = true;
        _dismissTimer.Stop();
        CountdownBar.BeginAnimation(WidthProperty, null);
    }

    private void OnToastMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isHoverPaused || _isFadingOut)
            return;
        _isHoverPaused = false;
        var resumeDuration = TimeSpan.FromSeconds(2.0);
        _dismissTimer.Interval = resumeDuration;
        StartCountdownBar(resumeDuration);
        _dismissTimer.Start();
    }

    private void OnDismissClick(object sender, RoutedEventArgs e)
    {
        BeginFadeOut();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        ApplyNoActivateStyles(hwnd);
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
    }

    private void OnToastClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private static void ApplyNoActivateStyles(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows())
            return;

        IntPtr exStyle = GetWindowLongPtr(hwnd, GwlExStyle);
        long updated = exStyle.ToInt64() | WsExToolWindow | WsExTopMost | WsExNoActivate;
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(updated));
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmMouseActivate)
        {
            handled = true;
            return new IntPtr(MaNoActivate);
        }
        return IntPtr.Zero;
    }

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}
