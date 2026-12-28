using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using Microsoft.Win32;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Protocol;
using SquadronsTelemetry.Windows.SimHub;
using SquadronsTelemetry.Windows.SystemIntegration;

namespace SquadronsTelemetry.App.ViewModels;

public sealed record StartupWindowModeOption(AppStartupWindowMode Value, string DisplayName);

public sealed partial class MainViewModel
{
    public ObservableCollection<SimHubHealthCheckItem> SimHubHealthChecks { get; } = new();
    public ObservableCollection<SimHubHealthCheckItem> MameHealthChecks { get; } = new();

    // ── Windows Boot Startup & Launch Mode (Normal vs Minimized to System Tray) ──
    public IReadOnlyList<StartupWindowModeOption> StartupWindowModeOptions { get; } =
    [
        new(AppStartupWindowMode.Normal, "Open Window Normally"),
        new(AppStartupWindowMode.Minimized, "Start Minimized to System Tray")
    ];

    private string _windowsStartupStatusText = "Disabled — Manual launch only";
    public string WindowsStartupStatusText
    {
        get => _windowsStartupStatusText;
        private set { _windowsStartupStatusText = value; OnPropertyChanged(); }
    }

    public bool StartWithWindows
    {
        get => Config.StartWithWindows;
        set
        {
            if (Config.StartWithWindows == value)
                return;

            bool startMin = Config.StartupWindowMode == AppStartupWindowMode.Minimized;
            if (WindowsStartupService.TrySetEnabled(value, startMin, out string msg))
            {
                Config.StartWithWindows = value;
                WindowsStartupStatusText = msg;
                SaveBanner = $"Windows Startup: {msg}";
                OnPropertyChanged();
                ScheduleDebouncedAutosave();
            }
            else
            {
                WindowsStartupStatusText = msg;
                SaveBanner = msg;
                OnPropertyChanged();
            }
        }
    }

    public AppStartupWindowMode StartupWindowMode
    {
        get => Config.StartupWindowMode;
        set
        {
            if (Config.StartupWindowMode == value)
                return;

            Config.StartupWindowMode = value;
            bool startMin = value == AppStartupWindowMode.Minimized;
            if (Config.StartWithWindows)
            {
                if (WindowsStartupService.TrySetEnabled(true, startMin, out string msg))
                    WindowsStartupStatusText = msg;
                else
                    WindowsStartupStatusText = msg;
            }
            else
            {
                WindowsStartupStatusText = startMin
                    ? "Disabled on boot — Launches minimized to System Tray when opened manually"
                    : "Disabled on boot — Opens normally when launched";
            }

            SaveBanner = startMin
                ? "Launch mode set to Minimized to System Tray (splash screen plays, then tucks into tray)."
                : "Launch mode set to Open Window Normally.";
            OnPropertyChanged();
            ScheduleDebouncedAutosave();
        }
    }

    private void SyncWindowsStartupStateOnLaunch()
    {
        bool startMin = Config.StartupWindowMode == AppStartupWindowMode.Minimized;
        if (Config.StartWithWindows)
        {
            // Keep Windows Run registry path pointed at this current MotionForge.exe folder & launch mode
            if (WindowsStartupService.TrySetEnabled(true, startMin, out string msg))
                _windowsStartupStatusText = msg;
            else
                _windowsStartupStatusText = msg;
        }
        else if (WindowsStartupService.IsRegistered(out bool regMin, out _))
        {
            // Registry already has a MotionForge entry (e.g. from prior session) — reflect it honestly
            Config.StartWithWindows = true;
            if (regMin)
                Config.StartupWindowMode = AppStartupWindowMode.Minimized;
            _windowsStartupStatusText = Config.StartupWindowMode == AppStartupWindowMode.Minimized
                ? "Enabled — Motion Forge will start minimized to the System Tray on Windows boot."
                : "Enabled — Motion Forge will open normally on Windows boot.";
        }
        else
        {
            _windowsStartupStatusText = startMin
                ? "Disabled on boot — Launches minimized to System Tray when opened manually"
                : "Disabled on boot — Opens normally when launched";
        }
    }

    public bool IsSimHubReady => _simHubHealth.IsFullyConfigured;
    public bool ShowSimHubAttentionBanner => !_simHubHealth.IsFullyConfigured;
    public string SimHubHealthBadgeText => _simHubHealth.SummaryTitle;
    public string SimHubHealthSummaryDetail => _simHubHealth.SummaryDetail;
    public string SimHubExpectedNameText => _simHubHealth.ExpectedSimHubName;
    public string SimHubInstalledNameText => _simHubHealth.InstalledSimHubName;
    public string ShakeItProfileFileNameText => SimHubInstallerService.ShakeItProfileFileName;

    public bool IsMameConfigured => _mameHealth.IsFullyConfigured;
    public string MameHealthBadgeText => _mameHealth.SummaryTitle;
    public string MameHealthSummaryDetail => _mameHealth.SummaryDetail;
    public string MameInstalledVersionText => string.IsNullOrWhiteSpace(_mameHealth.InstalledPluginVersion)
        ? "Not installed"
        : (_mameHealth.InstalledPluginVersion.Equals("Not installed", StringComparison.OrdinalIgnoreCase)
            ? "Not installed"
            : $"v{_mameHealth.InstalledPluginVersion} ({_mameHealth.InstalledAdapterCount} adapters)");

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

    private int _simHubHealthCheckInFlight;

    private void RefreshSimHubHealthCheck()
    {
        _lastHealthCheckUtc = DateTime.UtcNow;
        var report = SimHubInstallerService.InspectSimHubInstallation(Config.SimHub, _lastSimHubSyncUtc);
        ApplySimHubHealthReport(report);
    }

    private void TriggerBackgroundSimHubHealthCheck()
    {
        if (Interlocked.CompareExchange(ref _simHubHealthCheckInFlight, 1, 0) != 0)
            return;

        _lastHealthCheckUtc = DateTime.UtcNow;
        var simHubSnapshot = new SquadronsTelemetry.Core.Models.SimHubOutputSettings
        {
            Host = Config.SimHub.Host,
            Port = Config.SimHub.Port,
            TargetHz = Config.SimHub.TargetHz,
            OutputEnabled = Config.SimHub.OutputEnabled,
            GameSignature = Config.SimHub.GameSignature,
            TelemetrySignature = Config.SimHub.TelemetrySignature,
            LayoutMajorVersion = Config.SimHub.LayoutMajorVersion,
            LayoutMinorVersion = Config.SimHub.LayoutMinorVersion,
            SimHubInstallPath = Config.SimHub.SimHubInstallPath,
            DefinitionFilePath = Config.SimHub.DefinitionFilePath
        };
        var lastSync = _lastSimHubSyncUtc;
        _ = Task.Run(() =>
        {
            try
            {
                var report = SimHubInstallerService.InspectSimHubInstallation(simHubSnapshot, lastSync);
                var app = System.Windows.Application.Current;
                if (app != null && !app.Dispatcher.HasShutdownStarted)
                {
                    app.Dispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background,
                        new Action(() => ApplySimHubHealthReport(report)));
                }
            }
            catch (Exception ex)
            {
                SquadronsTelemetry.Core.Diagnostics.AppDiagnosticsLogger.Warn("SIMHUB", $"Background SimHub health check failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _simHubHealthCheckInFlight, 0);
            }
        });
    }

    private void ApplySimHubHealthReport(SimHubHealthReport report)
    {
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

    private void RefreshMameHealthCheck()
    {
        var report = MamePluginInstallerService.InspectMameInstallation(Config.Hooks.MameInstallPath);
        _mameHealth = report;
        PopulateMameHealthChecks(report);

        OnPropertyChanged(nameof(IsMameConfigured));
        OnPropertyChanged(nameof(MameHealthBadgeText));
        OnPropertyChanged(nameof(MameHealthSummaryDetail));
        OnPropertyChanged(nameof(MameInstalledVersionText));
        OnPropertyChanged(nameof(MameBundledAdapterCountText));
    }

    private void PopulateHealthChecks(SimHubHealthReport report)
    {
        SimHubHealthChecks.Clear();
        foreach (var item in report.Checks)
            SimHubHealthChecks.Add(item);
    }

    private void PopulateMameHealthChecks(MameConfigurationReport report)
    {
        MameHealthChecks.Clear();
        foreach (var item in report.Checks)
            MameHealthChecks.Add(item);
    }

    private void BrowseSimHubFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select SimHub Installation Folder (contains SimHub.Plugins.dll)"
        };
        if (!string.IsNullOrWhiteSpace(Config.SimHub.SimHubInstallPath) && Directory.Exists(Config.SimHub.SimHubInstallPath))
            dlg.InitialDirectory = Config.SimHub.SimHubInstallPath;

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            Config.SimHub.SimHubInstallPath = dlg.FolderName;
            Config.Save(_configPath);
            OnPropertyChanged(nameof(Config));
            RefreshSimHubHealthCheck();
            SaveBanner = $"SimHub folder set to: {dlg.FolderName}";
        }
    }

    private void BrowseMameFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select MAME Installation Directory (contains mame.exe)"
        };
        if (!string.IsNullOrWhiteSpace(Config.Hooks.MameInstallPath) && Directory.Exists(Config.Hooks.MameInstallPath))
            dlg.InitialDirectory = Config.Hooks.MameInstallPath;

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            Config.Hooks.MameInstallPath = dlg.FolderName;
            Config.Save(_configPath);
            OnPropertyChanged(nameof(Config));
            RefreshMameHealthCheck();
            MameInstallMessage = $"MAME folder set to: {dlg.FolderName} — click '1-Click Configure MAME' to install Lua scripts & enable simhub_bridge.";
            SaveBanner = $"MAME folder set to: {dlg.FolderName}";
        }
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
