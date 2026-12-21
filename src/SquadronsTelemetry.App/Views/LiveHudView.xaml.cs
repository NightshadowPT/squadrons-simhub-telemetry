using System.Windows.Controls;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.App.Views;

public partial class LiveHudView : UserControl
{
    public LiveHudView()
    {
        InitializeComponent();
    }

    public void UpdateWaveforms(TelemetryFrame[] history)
    {
        ForcesWaveform.UpdateSamples(history);
        AnglesWaveform.UpdateSamples(history);
    }
}
