using System.Collections.ObjectModel;
using System.Globalization;
using SquadronsTelemetry.Core.Protocol;
using SquadronsTelemetry.Windows.SimHub;

namespace SquadronsTelemetry.App.ViewModels;

public sealed partial class MainViewModel
{
    public ObservableCollection<SimHubHealthCheckItem> SimHubHealthChecks { get; } = new();

    public bool IsSimHubReady => _simHubHealth.IsFullyConfigured;
    public bool ShowSimHubAttentionBanner => !_simHubHealth.IsFullyConfigured;
    public string SimHubHealthBadgeText => _simHubHealth.SummaryTitle;
    public string SimHubHealthSummaryDetail => _simHubHealth.SummaryDetail;
    public string SimHubExpectedNameText => _simHubHealth.ExpectedSimHubName;
    public string SimHubInstalledNameText => _simHubHealth.InstalledSimHubName;
    public string ShakeItProfileFileNameText => SimHubInstallerService.ShakeItProfileFileName;

    public string GameSignatureHex
    {
        get => $"0x{Config.SimHub.GameSignature:X8}";
        set
        {
            if (TryParseUIntHex(value, out uint parsed))
            {
                Config.SimHub.GameSignature = parsed;
                OnPropertyChanged();
                RefreshSimHubHealthCheck();
            }
        }
    }

    public string TelemetrySignatureHex
    {
        get => $"0x{Config.SimHub.TelemetrySignature:X8}";
        set
        {
            if (TryParseUIntHex(value, out uint parsed))
            {
                Config.SimHub.TelemetrySignature = parsed;
                OnPropertyChanged();
                RefreshSimHubHealthCheck();
            }
        }
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set { _isBusy = value; OnPropertyChanged(); SyncSimHubCommand.RaiseCanExecuteChanged(); }
    }

    private string _simHubSyncMessage = "Click '1-Click Sync & Install to SimHub' to verify signatures, install your External Sim definition, and install MotionForge.siprofile.";
    public string SimHubSyncMessage { get => _simHubSyncMessage; set { _simHubSyncMessage = value; OnPropertyChanged(); } }

    private void RefreshSimHubHealthCheck()
    {
        _lastHealthCheckUtc = DateTime.UtcNow;
        var report = SimHubInstallerService.InspectSimHubInstallation(Config.SimHub, _lastSimHubSyncUtc);
        _simHubHealth = report;
        PopulateHealthChecks(report);

        OnPropertyChanged(nameof(IsSimHubReady));
        OnPropertyChanged(nameof(ShowSimHubAttentionBanner));
        OnPropertyChanged(nameof(SimHubHealthBadgeText));
        OnPropertyChanged(nameof(SimHubHealthSummaryDetail));
        OnPropertyChanged(nameof(SimHubExpectedNameText));
        OnPropertyChanged(nameof(SimHubInstalledNameText));
        OnPropertyChanged(nameof(SimHubPillState));
        OnPropertyChanged(nameof(SimHubPillText));
    }

    private void PopulateHealthChecks(SimHubHealthReport report)
    {
        SimHubHealthChecks.Clear();
        foreach (var item in report.Checks)
            SimHubHealthChecks.Add(item);
    }

    private void LoadSignaturesFromSimDef()
    {
        // Prefer reading live signatures from SimHub's installed .simdef if it matches our current bundled name, else local bundled .simdef
        var bundled = SimHubDefReader.TryRead(Config.SimHub.DefinitionFilePath);
        var installed = SimHubDefReader.TryRead(SimHubInstallerService.GetInstalledSimDefPath());

        var chosen = (installed != null && installed.HasValidSignatures &&
                      (bundled == null || string.Equals(installed.Name, bundled.Name, StringComparison.Ordinal)))
            ? installed
            : (bundled is { HasValidSignatures: true } ? bundled : installed);

        if (chosen != null && chosen.HasValidSignatures)
        {
            Config.SimHub.GameSignature = chosen.GameSignature;
            Config.SimHub.TelemetrySignature = chosen.TelemetrySignature;
            Config.SimHub.LayoutMajorVersion = chosen.LayoutMajorVersion;
            Config.SimHub.LayoutMinorVersion = chosen.LayoutMinorVersion;
        }
    }

    private void ReloadSimDef()
    {
        Config.SimHub.DefinitionFilePath = SimHubInstallerService.ResolveCurrentBundledSimDefPath(Config.SimHub.DefinitionFilePath);
        LoadSignaturesFromSimDef();
        OnPropertyChanged(nameof(GameSignatureHex));
        OnPropertyChanged(nameof(TelemetrySignatureHex));
        OnPropertyChanged(nameof(Config));
        RefreshSimHubHealthCheck();
        SimHubSyncMessage = _simHubHealth.SummaryDetail;
    }

    private async Task SyncSimHubAsync()
    {
        IsBusy = true;
        SimHubSyncMessage = "Syncing .simdef against SimHub.Plugins.dll and installing ShakeIt profile (MotionForge.siprofile)...";
        try
        {
            var result = await SimHubInstallerService.SyncAndInstallAsync(Config.SimHub);
            SimHubSyncMessage = result.Message;
            if (result.Success)
            {
                _lastSimHubSyncUtc = DateTime.UtcNow;
                Config.Save(_configPath);
            }
            OnPropertyChanged(nameof(GameSignatureHex));
            OnPropertyChanged(nameof(TelemetrySignatureHex));
            OnPropertyChanged(nameof(Config));
            RefreshSimHubHealthCheck();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenShakeItProfileFolder()
    {
        bool opened = SimHubInstallerService.OpenShakeItProfileFolder(Config.SimHub.SimHubInstallPath);
        string msg = opened
            ? $"Opened ShakeIt profile folder ({SimHubInstallerService.ShakeItProfileFileName}). In SimHub → ShakeIt Bass Shakers → Profiles manager, select or import MotionForge."
            : "Could not locate MotionForge.siprofile yet — click '1-Click Sync & Install to SimHub' first.";
        SimHubSyncMessage = msg;
        SaveBanner = msg;
        RefreshSimHubHealthCheck();
    }

    private static bool TryParseUIntHex(string? text, out uint value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        string clean = text.Trim();
        if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(clean[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return uint.TryParse(clean, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
