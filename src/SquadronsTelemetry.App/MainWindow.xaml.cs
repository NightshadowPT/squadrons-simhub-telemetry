using System.Windows;
using System.Windows.Threading;
using SquadronsTelemetry.App.ViewModels;

namespace SquadronsTelemetry.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _uiTimer;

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

        Closed += (_, _) =>
        {
            _uiTimer.Stop();
            _vm.Dispose();
        };
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        var history = _vm.RefreshLiveUi();
        ForcesWaveform.UpdateSamples(history);
        AnglesWaveform.UpdateSamples(history);
    }
}
