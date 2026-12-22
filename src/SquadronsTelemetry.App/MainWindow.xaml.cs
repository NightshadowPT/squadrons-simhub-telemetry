using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using SquadronsTelemetry.App.ViewModels;
using SquadronsTelemetry.Windows.Input;

namespace SquadronsTelemetry.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _uiTimer;
    private readonly GlobalHotkeyRegistration _globalHotkey = new();
    private HwndSource? _hwndSource;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        _uiTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33) // ~30 FPS crisp UI updates without starving 100 Hz telemetry thread
        };
        _uiTimer.Tick += OnUiTick;
        _uiTimer.Start();

        SourceInitialized += OnSourceInitialized;
        PreviewKeyDown += OnWindowPreviewKeyDown;

        Closed += (_, _) =>
        {
            _uiTimer.Stop();
            _hwndSource?.RemoveHook(WndProc);
            _globalHotkey.Dispose();
            _vm.Dispose();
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
        var history = _vm.RefreshLiveUi();
        LiveHudTabView.UpdateWaveforms(history);
    }
}
