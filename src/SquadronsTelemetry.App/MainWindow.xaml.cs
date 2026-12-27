using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using SquadronsTelemetry.App.ViewModels;
using SquadronsTelemetry.Core.Diagnostics;
using SquadronsTelemetry.Windows.Input;

namespace SquadronsTelemetry.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _uiTimer;
    private readonly GlobalHotkeyRegistration _globalHotkey = new();
    private readonly CancellationTokenSource _watchdogCts = new();
    private readonly Thread _watchdogThread;
    private HwndSource? _hwndSource;
    private bool _inUiTick;
    private long _lastUiHeartbeatTicks = Stopwatch.GetTimestamp();

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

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
        PreviewKeyDown += OnWindowPreviewKeyDown;

        Closed += (_, _) =>
        {
            try { _watchdogCts.Cancel(); } catch { }
            _uiTimer.Stop();
            _hwndSource?.RemoveHook(WndProc);
            _globalHotkey.Dispose();
            _vm.Dispose();
            try { _watchdogThread.Join(300); } catch { }
            _watchdogCts.Dispose();
        };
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
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        _vm.AttachWindowHandle(hwnd);
        _globalHotkey.TryRegister(hwnd);
        _vm.SetGlobalHotkeyLabel(_globalHotkey.ActiveHotkeyLabel);
        _vm.SetEmergencyStopHotkeyStatus(_globalHotkey.ActiveEmergencyStopHotkeyLabel, _globalHotkey.IsEmergencyStopRegistered, _globalHotkey.IsEmergencyStopFallback);
        AppDiagnosticsLogger.Info("WINDOW", $"MainWindow initialized (HWND=0x{hwnd.ToInt64():X}, Hotkey={_globalHotkey.ActiveHotkeyLabel}, EStop={_globalHotkey.ActiveEmergencyStopHotkeyLabel}).");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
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
