using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using SquadronsTelemetry.App.ViewModels;
using SquadronsTelemetry.Core.Diagnostics;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Windows.Input;
using SquadronsTelemetry.Windows.SystemIntegration;

namespace SquadronsTelemetry.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _uiTimer;
    private readonly GlobalHotkeyRegistration _globalHotkey = new();
    private readonly Win32SystemTrayIcon _trayIcon = new();
    private ProfileSwitchToastWindow? _profileSwitchToast;
    private readonly CancellationTokenSource _watchdogCts = new();
    private readonly Thread _watchdogThread;
    private HwndSource? _hwndSource;
    private bool _inUiTick;
    private bool _hwndInitialized;
    private bool _resourcesDisposed;
    private bool _confirmedLiveExit;
    private long _lastUiHeartbeatTicks = Stopwatch.GetTimestamp();

    public bool ShouldStartMinimized => _vm.Config.StartupWindowMode == AppStartupWindowMode.Minimized;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;
        _vm.AutoProfileSwitched += OnAutoProfileSwitched;

        _trayIcon.IsMotionRunningProvider = () => _vm.OutputEnabled;
        _trayIcon.OpenRequested += () => Dispatcher.BeginInvoke(ShowFromTray);
        _trayIcon.ToggleMotionRequested += () => Dispatcher.BeginInvoke(() =>
        {
            if (_vm.ToggleOutputCommand.CanExecute(null))
                _vm.ToggleOutputCommand.Execute(null);
        });
        _trayIcon.ExitRequested += () => Dispatcher.BeginInvoke(() =>
        {
            _confirmedLiveExit = true;
            try { Close(); } catch { }
            ShutdownResources();
            Application.Current?.Shutdown();
        });

        // CRITICAL: Use Background priority (4), strictly below Input (5), so mouse clicks and keyboard events
        // are NEVER starved if a UI refresh takes longer than 33 ms!
        _uiTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(33) // ~30 FPS smooth UI updates without starving clicks or 100 Hz telemetry
        };
        _uiTimer.Tick += OnUiTick;
        _uiTimer.Start();

        _watchdogThread = new Thread(() => RunUiHangWatchdog(_watchdogCts.Token))
        {
            Name = "MotionForgeUiWatchdog",
            IsBackground = true
        };
        _watchdogThread.Start();

        SourceInitialized += OnSourceInitialized;
        StateChanged += OnWindowStateChanged;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Closing += OnWindowClosing;

        Closed += (_, _) =>
        {
            ShutdownResources();
            Application.Current?.Shutdown();
        };
    }

    private void OnAutoProfileSwitched(AutoProfileSwitchNotification notification)
    {
        if (_resourcesDisposed)
            return;

        void ShowToast()
        {
            if (_resourcesDisposed)
                return;
            _profileSwitchToast ??= new ProfileSwitchToastWindow();
            _profileSwitchToast.ShowNotification(notification);
        }

        if (Dispatcher.CheckAccess())
            ShowToast();
        else
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(ShowToast));
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_confirmedLiveExit || !_vm.IsOutputTransmitting)
            return;

        var result = MessageBox.Show(
            "Motion Forge is currently transmitting LIVE telemetry to your motion rig.\n\n" +
            "• Yes: Park rig flat and exit Motion Forge\n" +
            "• No: Keep motion running and hide to the System Tray\n" +
            "• Cancel: Return to Motion Forge",
            "Motion Forge — Motion Is Live",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);

        if (result == MessageBoxResult.Cancel)
        {
            e.Cancel = true;
            return;
        }

        if (result == MessageBoxResult.No)
        {
            e.Cancel = true;
            ShowInTaskbar = false;
            Hide();
            return;
        }

        _confirmedLiveExit = true;
    }

    private void ShutdownResources()
    {
        if (_resourcesDisposed)
            return;
        _resourcesDisposed = true;

        try { _watchdogCts.Cancel(); } catch { }
        _uiTimer.Stop();
        _vm.AutoProfileSwitched -= OnAutoProfileSwitched;
        _profileSwitchToast?.ForceClose();
        _profileSwitchToast = null;
        _hwndSource?.RemoveHook(WndProc);
        _trayIcon.Dispose();
        _globalHotkey.Dispose();
        _vm.Dispose();
        try { _watchdogThread.Join(300); } catch { }
        _watchdogCts.Dispose();
    }

    /// <summary>
    /// Initializes the underlying Win32 HWND, global hotkeys, and System Tray icon without showing the window,
    /// allowing Motion Forge to launch silently into the System Tray right after the splash screen fades out.
    /// </summary>
    public void StartHiddenInTray()
    {
        ShowInTaskbar = false;
        var helper = new WindowInteropHelper(this);
        IntPtr hwnd = helper.EnsureHandle();
        InitializeNativeWindowHooks(hwnd);
        Hide();
    }

    /// <summary>
    /// Restores Motion Forge from the System Tray and brings it to the foreground.
    /// </summary>
    public void ShowFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        DwmDarkTitleBar.RefreshFrame(hwnd);
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized &&
            _vm.Config.MinimizeToSystemTray &&
            _trayIcon.IsAttached)
        {
            ShowInTaskbar = false;
            Hide();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_vm.IsListeningForBind)
            return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.None)
            return;

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (_vm.HandleBindKeyDown(vk))
            e.Handled = true;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        InitializeNativeWindowHooks(hwnd);
    }

    private void InitializeNativeWindowHooks(IntPtr hwnd)
    {
        if (_hwndInitialized || hwnd == IntPtr.Zero)
            return;
        _hwndInitialized = true;

        DwmDarkTitleBar.Apply(hwnd);
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        _vm.AttachWindowHandle(hwnd);
        _globalHotkey.TryRegister(hwnd);
        _vm.SetGlobalHotkeyLabel(_globalHotkey.ActiveHotkeyLabel);
        _vm.SetEmergencyStopHotkeyStatus(_globalHotkey.ActiveEmergencyStopHotkeyLabel, _globalHotkey.IsEmergencyStopRegistered, _globalHotkey.IsEmergencyStopFallback);
        _trayIcon.Attach(hwnd, _vm.CurrentTrayTooltip);
        _trayIcon.SetVisualState(_vm.CurrentTrayVisualState, _vm.CurrentTrayTooltip);
        AppDiagnosticsLogger.Info("WINDOW", $"MainWindow initialized (HWND=0x{hwnd.ToInt64():X}, Hotkey={_globalHotkey.ActiveHotkeyLabel}, EStop={_globalHotkey.ActiveEmergencyStopHotkeyLabel}, Tray={_trayIcon.IsAttached}).");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_trayIcon.ProcessWindowMessage(msg, wParam, lParam))
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (GlobalHotkeyRegistration.IsEmergencyStopHotkeyMessage(msg, wParam))
        {
            handled = true;
            _vm.TriggerGlobalEmergencyStop();
        }
        else if (GlobalHotkeyRegistration.IsAutoDetectHotkeyMessage(msg, wParam))
        {
            handled = true;
            _vm.TriggerGlobalAutoDetect();
        }
        return IntPtr.Zero;
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        Interlocked.Exchange(ref _lastUiHeartbeatTicks, Stopwatch.GetTimestamp());
        if (_inUiTick)
            return;

        _inUiTick = true;
        long startTicks = Stopwatch.GetTimestamp();
        try
        {
            var history = _vm.RefreshLiveUi();
            LiveHudTabView.UpdateWaveforms(history);
            if (_trayIcon.IsAttached)
                _trayIcon.SetVisualState(_vm.CurrentTrayVisualState, _vm.CurrentTrayTooltip);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("UI", "Unhandled exception during OnUiTick", ex);
        }
        finally
        {
            _inUiTick = false;
            double elapsedMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
            if (elapsedMs >= 250.0)
            {
                AppDiagnosticsLogger.Warn("UI-SLOW", $"UI tick took {elapsedMs:F0} ms | {_vm.GetDiagnosticsSummary()}");
            }
        }
    }

    private void RunUiHangWatchdog(CancellationToken ct)
    {
        bool hangReported = false;
        long hangStartTicks = 0;

        while (!ct.IsCancellationRequested)
        {
            if (ct.WaitHandle.WaitOne(1000))
                break;

            try
            {
                // Probe the UI Dispatcher asynchronously (non-blocking) to verify responsiveness even when minimized/idle
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                {
                    Interlocked.Exchange(ref _lastUiHeartbeatTicks, Stopwatch.GetTimestamp());
                }));
            }
            catch
            {
                break;
            }

            long lastTicks = Interlocked.Read(ref _lastUiHeartbeatTicks);
            double silentSec = Stopwatch.GetElapsedTime(lastTicks).TotalSeconds;

            if (silentSec >= 2.5 && !hangReported)
            {
                hangReported = true;
                hangStartTicks = lastTicks;
                AppDiagnosticsLogger.Warn("UI-HANG", $"UI thread unresponsive for {silentSec:F1}s | {_vm.GetDiagnosticsSummary()}");
            }
            else if (silentSec < 1.5 && hangReported)
            {
                double totalHangSec = Stopwatch.GetElapsedTime(hangStartTicks).TotalSeconds;
                hangReported = false;
                AppDiagnosticsLogger.Info("UI-HANG", $"UI thread recovered after ~{totalHangSec:F1}s | {_vm.GetDiagnosticsSummary()}");
            }
        }
    }
}
