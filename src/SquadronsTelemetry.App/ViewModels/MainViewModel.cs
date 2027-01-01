using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Input;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Impact;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Protocol;
using SquadronsTelemetry.Core.Sources;
using SquadronsTelemetry.Windows.Audio;
using SquadronsTelemetry.Windows.Impact;
using SquadronsTelemetry.Windows.Input;
using SquadronsTelemetry.Windows.Memory;
using SquadronsTelemetry.Windows.SimHub;

namespace SquadronsTelemetry.App.ViewModels;

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute == null ? null : _ => canExecute())
    {
    }

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed record EnumDisplayOption<T>(T Value, string DisplayName, string Description = "") where T : struct, Enum;

public sealed partial class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly string _configPath;
    private readonly TelemetryEngine _engine;
    private readonly SquadronsMemorySource _memorySource;
    private readonly FlightModelTelemetrySource _flightModelSource;
    private readonly SimulatorTelemetrySource _simSource;
    private readonly MameTcpBridgeSource _mameSource;
    private readonly MameHybridRacingSource _mameHybridSource;
    private readonly ExternalHookUdpSource _externalUdpSource;
    private readonly WindowsInputReader _inputReader;
    private readonly DirectInputFfbService _stickFfbService;
    private readonly WasapiAudioImpactMonitor _audioImpactMonitor;
    private readonly ScreenImpactCaptureService _screenImpactCapture;
    private readonly VoiceCuePlayer _voiceCuePlayer;
    private readonly MatrixMemoryScanner _scanner = new();
    private readonly string _ownProcessName;

    private CancellationTokenSource? _scanCts;
    private List<MatrixCandidate> _rawCandidates = new();
    private readonly ObservableCollection<GameProfile> _gameProfiles = new();
    private GameProfile _selectedGameProfile;
    private GameConnectionOption _selectedConnectionOption;
    private bool _isTestRigMode;
    private int _selectedTabIndex;
    private DateTime? _lastSimHubSyncUtc;
    private DateTime _lastHealthCheckUtc = DateTime.MinValue;
    private DateTime _lastGameDetectUtc = DateTime.MinValue;
    private string? _lastAutoDetectedGameId;
    private string? _lastAutoSelectedMameProfileId;
    private SimHubHealthReport _simHubHealth;
    private MameConfigurationReport _mameHealth;
    private bool _suppressHotasAutosave;
    private bool _suppressTuningAutosave;
    private bool _autosaveDirty;
    private DateTime _autosaveDeadlineUtc = DateTime.MaxValue;
    private string _perShipAutosaveStatus = "Per-Game Auto-Save: Active";
    private string _tuningAutosaveStatus = "Per-Game Tuning Auto-Save: Active";
    private string _activeTuningProfileKey = string.Empty;
    private string _activeMameRomFamily = string.Empty;
    private GameGenre _prevEffectiveGenre = GameGenre.SpaceFlight;

    // 10 Hz cached foreground window monitor (NEVER invoked from the 100 Hz telemetry loop)
    private DateTime _lastFocusPollUtc = DateTime.MinValue;
    private bool _cachedGameFocused;
    private ForegroundWindowInfo _cachedForegroundInfo;
    private bool _isCapturingGameWindow;
    private DateTime _windowCaptureDeadlineUtc = DateTime.MinValue;
    private bool _prevEmergencyParked;
    private bool _prevManualMotionActive;
    private string _emergencyStopHotkeyLabel = "F12";
    private sealed record FocusTargetSnapshot(string[] ProcessNames, string[] WindowKeywords, string CustomOverride);
    private sealed record MotionToggleSnapshot(int KeyVk, int Button, int JoyIndex, string DeviceId, string DeviceName, bool RequiresFocus);
    private volatile NormalizedScreenRect? _cachedActiveShieldRegion;
    private volatile FocusTargetSnapshot _focusTargets = new(Array.Empty<string>(), Array.Empty<string>(), string.Empty);
    private volatile MotionToggleSnapshot _motionToggleSnapshot = new(MotionTuningSettings.DefaultMotionToggleKeyVk, 0, -1, string.Empty, string.Empty, true);

    private int _gameDetectInFlight;
    private DateTime _shiftCueHoldUntilUtc = DateTime.MinValue;
    private string _prevLiveGear = string.Empty;

    private enum ActionBindSlot { None = 0, PrimaryFire = 1, Boost = 2, Drift = 3, AuxFire = 4, ThrottleAxis = 5, MotionToggle = 6, BrakeAxis = 7 }
    private ActionBindSlot _listeningBindSlot = ActionBindSlot.None;
    private DateTime _bindListenExpiresUtc = DateTime.MinValue;
    private WindowsInputReader.ButtonCaptureBaseline? _bindBaseline;

    public MainViewModel()
    {
        try
        {
            _ownProcessName = Path.GetFileNameWithoutExtension(Environment.ProcessPath)
                ?? Process.GetCurrentProcess().ProcessName;
        }
        catch
        {
            _ownProcessName = "MotionForge";
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _configPath = Path.Combine(localAppData, "MotionForge", "config.json");

        // Seamlessly migrate existing settings & per-ship joystick profiles from earlier SquadronsSimHubBridge versions
        string legacyConfigPath = Path.Combine(localAppData, "SquadronsSimHubBridge", "config.json");
        if (!File.Exists(_configPath) && File.Exists(legacyConfigPath))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
                File.Copy(legacyConfigPath, _configPath, overwrite: false);
            }
            catch
            {
                // Ignore migration copy errors and fall back to fresh defaults
            }
        }

        Config = AppConfig.Load(_configPath);
        // Always start in Safe Standby (platform flat) on every launch
        Config.SimHub.OutputEnabled = false;

        // Always resolve the CURRENT app version's bundled .simdef so upgrading to a new folder never re-syncs an old v1.x .simdef!
        Config.SimHub.DefinitionFilePath = SimHubInstallerService.ResolveCurrentBundledSimDefPath(Config.SimHub.DefinitionFilePath);
        LoadSignaturesFromSimDef();

        // Populate selectable game catalog: all built-in games (incl. dedicated MAME game profiles) + persisted custom MAME games
        foreach (var builtIn in GameProfileCatalog.Profiles)
            _gameProfiles.Add(builtIn);
        foreach (var custom in Config.CustomMameGames)
        {
            if (custom == null || string.IsNullOrWhiteSpace(custom.RomFamily))
                continue;
            var profile = GameProfileCatalog.CreateDynamicMameGameProfile(custom.RomFamily, custom.DisplayName, custom.Genre);
            if (!_gameProfiles.Any(p => p.Id.Equals(profile.Id, StringComparison.OrdinalIgnoreCase)))
                _gameProfiles.Add(profile);
        }

        // Resolve saved game profile (defaults cleanly to Profiles[0] if unknown)
        _selectedGameProfile = GameProfileCatalog.GetById(Config.ActiveGameId, _gameProfiles);
        Config.ActiveGameId = _selectedGameProfile.Id;
        _activeTuningProfileKey = _selectedGameProfile.Id;
        if (AppConfig.IsMameGameId(_selectedGameProfile.Id) && Config.PerGameTuningProfiles.ContainsKey(_selectedGameProfile.Id))
        {
            // Restore saved per-game MAME profile tuning cleanly
            Config.SwitchGameTuningProfile(string.Empty, _selectedGameProfile.Id, saveOutgoing: false);
        }
        else if (!Config.PerGameTuningProfiles.ContainsKey(_selectedGameProfile.Id))
        {
            // First launch on a new profile: FFB defaults ON (Simagic Wheel & Pedals for racing, MOZA AB9 for flight)
            Config.StickFfb.Enabled = true;
            Config.StickFfb.PreferredDeviceName = _selectedGameProfile.Genre.IsGroundVehicle()
                ? StickFfbSettings.AutoDetectWheelLabel
                : StickFfbSettings.AutoDetectDeviceLabel;
            Config.StickFfb.EnablePedalHaptics = _selectedGameProfile.Genre.IsGroundVehicle();
            Config.Impact.Enabled = !_selectedGameProfile.Genre.IsGroundVehicle();
        }
        // Load saved per-game controller role assignments (MOZA AB9+VKB STECS for flight; Simagic Wheel+Pedals+Shifter for driving)
        Config.SwitchGameControllersProfile(string.Empty, _selectedGameProfile.Id, saveOutgoing: false);
        Config.ApplyGlobalTactileHardwareToTuning();
        _prevEffectiveGenre = _selectedGameProfile.Genre;
        _tuningAutosaveStatus = $"Per-Game Tuning Auto-Save: Active ({_selectedGameProfile.DisplayName})";

        TelemetrySourceMode initialGameMode = ResolveModeForGame(_selectedGameProfile);
        _selectedConnectionOption = _selectedGameProfile.GetOptionOrDefault(initialGameMode);
        _isTestRigMode = Config.ActiveSource == TelemetrySourceMode.TestSimulator;
        Config.ActiveSource = _isTestRigMode ? TelemetrySourceMode.TestSimulator : _selectedConnectionOption.Mode;

        // Prime lock-free focus, shield, and motion-toggle hotkey snapshots before starting background workers
        SyncActiveFocusAndShieldSnapshots();
        UpdateForegroundFocusCache(force: true);

        // HIGH-5 + MED-NEW-2 fix: synchronously check Win32 foreground focus for keyboard/mouse action fallback
        // so desktop typing & dual-monitor clicks never suffer 100 ms cache bleed into live rig/AB9 cues.
        _stickFfbService = new DirectInputFfbService();
        _stickFfbService.SetRacingMode(_selectedGameProfile.Genre.IsGroundVehicle());
        _inputReader = new WindowsInputReader(
            EvaluateGameFocusedSynchronously,
            () => Config.Controllers,
            () => ActiveEffectiveGenre,
            () => _stickFfbService.TryGetLatestWheelAxisX(out float wheelX, out string wheelName)
                ? (true, wheelX, wheelName)
                : (false, 0f, string.Empty),
            (pAx, rAx, yAx) => _stickFfbService.TryGetLatestFlightStickAxes(pAx, rAx, yAx, out float p, out float r, out float y, out string sName)
                ? (true, p, r, y, sName)
                : (false, 0f, 0f, 0f, string.Empty));
        _memorySource = new SquadronsMemorySource(() => Config.MemoryProfile, () => Config.Tuning, () => _selectedGameProfile);
        _flightModelSource = new FlightModelTelemetrySource(_inputReader, () => Config.Hotas, () => _selectedGameProfile);
        _simSource = new SimulatorTelemetrySource();
        _mameSource = new MameTcpBridgeSource(() => Config.Hooks, () => Config.Tuning, () => Config.Impact);
        _mameHybridSource = new MameHybridRacingSource(_inputReader, () => Config.Hotas, _mameSource, () => Config.Hooks, () => Config.Tuning, () => Config.Impact);
        _externalUdpSource = new ExternalHookUdpSource(() => Config.Hooks, () => _selectedGameProfile);

        // Restore saved controller profile or initialize genre-tailored defaults (Simagic vs MOZA AB9/VKB STECS)
        RefreshVehiclePresetsForProfile(_selectedGameProfile, preserveExistingIfValid: true);
        EnsureRequiredDefaultsPopulated(_selectedGameProfile);

        // Restore last Test Rig maneuver for this game, or default cleanly to its genre
        _simSource.ActiveManeuver = ResolveManeuverForGame(_selectedGameProfile);

        // HIGH-3 fix: attach modifier-agnostic hardware F12 E-STOP + per-game Manual Motion Toggle hotkey monitors
        _engine = new TelemetryEngine(
            Config,
            IsSelectedGameFocusedCached,
            _stickFfbService,
            GlobalHotkeyRegistration.IsPhysicalF12Pressed,
            IsMotionToggleHotkeyPressedCallback);
        _engine.RegisterSource(_memorySource);
        _engine.RegisterSource(_flightModelSource);
        _engine.RegisterSource(_simSource);
        _engine.RegisterSource(_mameSource);
        _engine.RegisterSource(_mameHybridSource);
        _engine.RegisterSource(_externalUdpSource);

        // Preload bundled 48 kHz sci-fi female voice cues ("Motion Activated" / "Motion Deactivated") in RAM
        _voiceCuePlayer = new VoiceCuePlayer();
        _voiceCuePlayer.Preload();
        _engine.ManualMotionToggled += OnEngineManualMotionToggled;

        // Hybrid Impact Detection capture services (WASAPI Audio Loopback + 25 Hz Screen Edge & Shield Bar)
        // HIGH-6 + NEW-MED-3 fix: always evaluate Win32 foreground focus synchronously on the 25 Hz capture worker
        // (zero 100 ms Alt+Tab lag, zero unfocused desktop capture pollution!).
        _audioImpactMonitor = new WasapiAudioImpactMonitor(_engine.ImpactDetector.Audio);
        _screenImpactCapture = new ScreenImpactCaptureService(
            _engine.ImpactDetector.Screen,
            shouldCapture: () =>
            {
                if (!Config.Impact.UsesScreen)
                    return false;
                bool gameFocused = EvaluateGameFocusedSynchronously();
                return !Config.Impact.RequireGameFocus || gameFocused;
            },
            getShieldRegion: GetActiveGameShieldRegion);

        // Navigation & Core Commands (4-Section Collapsible Sidebar Rail + Zero-Scroll Sub-Tabs)
        ToggleOutputCommand = new RelayCommand(ToggleOutput);
        EmergencyParkCommand = new RelayCommand(TriggerGlobalEmergencyStop);
        EngageEmergencyParkCommand = new RelayCommand(TriggerGlobalEmergencyStop);
        ResetEmergencyParkCommand = new RelayCommand(ResetEmergencyPark);
        ToggleTestRigModeCommand = new RelayCommand(() => IsTestRigMode = !IsTestRigMode);
        TogglePauseSyncCommand = new RelayCommand(TogglePauseSync);
        CaptureCurrentWindowCommand = new RelayCommand(ToggleCaptureCurrentWindow);
        ClearWindowOverrideCommand = new RelayCommand(ClearWindowOverride);
        BindMotionToggleHotkeyCommand = new RelayCommand(() => StartBindSlot("MotionToggle"));
        ResetMotionToggleHotkeyCommand = new RelayCommand(ResetMotionToggleHotkeyToDefault);
        ClearMotionToggleHotkeyCommand = new RelayCommand(() => ClearBindSlot("MotionToggle"));
        PreviewVoiceActivatedCommand = new RelayCommand(() => PreviewVoiceCue(true));
        PreviewVoiceDeactivatedCommand = new RelayCommand(() => PreviewVoiceCue(false));
        OpenLiveHudTabCommand = new RelayCommand(() => SelectedTabIndex = 0);
        OpenGameSetupTabCommand = new RelayCommand(() => { SelectedTabIndex = 1; SelectedGameSubTabIndex = 0; });
        OpenControllersTabCommand = new RelayCommand(() => { SelectedTabIndex = 1; SelectedGameSubTabIndex = 1; });
        OpenControlsReadinessTargetCommand = new RelayCommand(OpenControlsReadinessTarget);
        OpenTuningTabCommand = new RelayCommand(() => { SelectedTabIndex = 2; SelectedTuningSubTabIndex = 0; });
        OpenSimHubTabCommand = new RelayCommand(() => SelectedTabIndex = 3);
        InitializeNavigationAndMatrixCommands();

        // Tuning, Inline Tests, Profile Export/Import & Diagnostics Commands
        RestoreSafeDefaultsCommand = new RelayCommand(RestoreSafeDefaults);
        SaveConfigCommand = new RelayCommand(SaveConfig);
        ExportProfileCommand = new RelayCommand(ExportProfileToJsonFile);
        ImportProfileCommand = new RelayCommand(ImportProfileFromJsonFile);
        ExportDiagnosticTraceCommand = new RelayCommand(ExportDiagnosticTrace);
        ToggleHookMonitorFreezeCommand = new RelayCommand(ToggleHookMonitorFreeze);
        CopyHookRawPayloadCommand = new RelayCommand(CopyHookRawPayload);
        TestEngineSweepCommand = new RelayCommand(TriggerTestEngineSweep);
        TestGunBurstCommand = new RelayCommand(TriggerTestGunBurst);
        TestMissileLaunchCommand = new RelayCommand(TriggerTestMissileLaunch);
        TestAfterburnerBurstCommand = new RelayCommand(TriggerTestAfterburnerBurst);
        TestDriftSkidBurstCommand = new RelayCommand(TriggerTestDriftSkidBurst);
        TestHitImpactCommand = new RelayCommand(TestHitImpact);
        CancelTestBurstCommand = new RelayCommand(CancelInlineTestBurst);

        // Application Configuration & Diagnostic Log Commands (SimHub & MAME)
        SyncSimHubCommand = new RelayCommand(async () => await SyncSimHubAsync(), () => !IsBusy);
        RecheckSimHubCommand = new RelayCommand(RefreshSimHubHealthCheck);
        ReloadSimDefCommand = new RelayCommand(ReloadSimDef);
        OpenShakeItProfileFolderCommand = new RelayCommand(OpenShakeItProfileFolder);
        BrowseSimHubFolderCommand = new RelayCommand(BrowseSimHubFolder);
        BrowseMameFolderCommand = new RelayCommand(BrowseMameFolder);
        RecheckMameCommand = new RelayCommand(RefreshMameHealthCheck);
        OpenLogsFolderCommand = new RelayCommand(OpenLogsFolder);
        OpenLogFileCommand = new RelayCommand(OpenLogFile);

        // Memory, Hooks & Input Commands
        ForceReResolveCommand = new RelayCommand(() => _memorySource.ForceReResolve());
        AutoDetectShipCommand = new RelayCommand(async () => await AutoDetectOrCancelAsync());
        ScanMemoryCommand = new RelayCommand(async () => await ScanInitialAsync(), () => !IsScanning);
        FilterMemoryCommand = new RelayCommand(async () => await FilterMovingAsync(), () => !IsScanning && _rawCandidates.Count > 0);
        LockCandidateCommand = new RelayCommand(LockSelectedCandidate, () => SelectedCandidate != null);
        ClearDirectAddressCommand = new RelayCommand(ClearDirectAddress);
        RefreshDevicesCommand = new RelayCommand(RefreshInputDevices);
        RefreshFfbDevicesCommand = new RelayCommand(RefreshFfbDevices);
        TestStickGunFfbCommand = new RelayCommand(TestStickGunFfb);
        TestStickMissileFfbCommand = new RelayCommand(TestStickMissileFfb);
        PickShieldRegionCommand = new RelayCommand(PickShieldRegion);
        ClearShieldRegionCommand = new RelayCommand(ClearShieldRegion);
        StartBindBtnCommand = new RelayCommand(StartBindSlot);
        ClearBindBtnCommand = new RelayCommand(ClearBindSlot);
        StartBindThrottleCommand = new RelayCommand(StartBindThrottleAxis);
        ClearBindThrottleCommand = new RelayCommand(ClearBindThrottleAxis);
        StartBindBrakeCommand = new RelayCommand(StartBindBrakeAxis);
        ClearBindBrakeCommand = new RelayCommand(ClearBindBrakeAxis);
        CancelBindListenCommand = new RelayCommand(() => CancelBindListen("Binding canceled."));
        ResetCurrentShipHotasCommand = new RelayCommand(ResetCurrentShipHotas);
        ResetFlightAttitudeCommand = new RelayCommand(() => _flightModelSource.ResetFlightState());
        InstallMamePluginCommand = new RelayCommand(InstallMamePlugin);
        OpenHooksFolderCommand = new RelayCommand(OpenHooksFolder);

        _simHubHealth = SimHubInstallerService.InspectSimHubInstallation(Config.SimHub, _lastSimHubSyncUtc);
        PopulateHealthChecks(_simHubHealth);
        _mameHealth = MamePluginInstallerService.InspectMameInstallation(Config.Hooks.MameInstallPath);
        PopulateMameHealthChecks(_mameHealth);

        // 500 ms debounced auto-save whenever HOTAS, Controllers, Motion/ButtKicker Tuning, FFB, or Hybrid Impact settings change
        Config.Hotas.PropertyChanged += OnHotasPropertyChanged;
        Config.Controllers.PropertyChanged += OnControllersPropertyChanged;
        Config.Tuning.PropertyChanged += OnTuningPropertyChanged;
        Config.StickFfb.PropertyChanged += OnStickFfbPropertyChanged;
        Config.Impact.PropertyChanged += OnImpactPropertyChanged;

        SyncWindowsStartupStateOnLaunch();
        RefreshInputDevices();
        SyncFfbRoutingForActiveGenre(_selectedGameProfile.Genre.IsGroundVehicle(), syncFfbDeviceFromRole: false);
        _audioImpactMonitor.SyncEnabled(Config.Impact.UsesAudio);
        _engine.Start();
        SquadronsTelemetry.Core.Diagnostics.AppDiagnosticsLogger.Info("APP", $"MainViewModel initialized ({GetDiagnosticsSummary()})");
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AppConfig Config { get; }
    public TelemetryEngine Engine => _engine;

    public string AppVersionText { get; } = FormatAssemblyVersion();
    public string WindowTitleText => $"Motion Forge {AppVersionText} — FEEL EVERY GAME.";

    private static string FormatAssemblyVersion()
    {
        var asm = typeof(MainViewModel).Assembly;
        var infoAttr = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(asm);
        if (!string.IsNullOrWhiteSpace(infoAttr?.InformationalVersion))
        {
            string raw = infoAttr.InformationalVersion.Split('+')[0].Trim();
            return raw.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? raw : $"v{raw}";
        }

        var v = asm.GetName().Version;
        return v != null ? $"v{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "v2.25.0-alpha.7";
    }

    public void AttachWindowHandle(IntPtr hwnd)
    {
        _inputReader.SetWindowHandle(hwnd);
        _stickFfbService.SetWindowHandle(hwnd);
        RefreshInputDevices();
        RefreshFfbDevices();
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            int clamped = System.Math.Clamp(value, 0, 3);
            if (_selectedTabIndex != clamped)
            {
                if (IsListeningForBind)
                    CancelBindListen();
                _selectedTabIndex = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsNavDashboard));
                OnPropertyChanged(nameof(IsNavGameControllers));
                OnPropertyChanged(nameof(IsNavTuning));
                OnPropertyChanged(nameof(IsNavApps));
                if (clamped == 1 && _selectedGameSubTabIndex == 1)
                {
                    RefreshInputDevices();
                }
                else if (clamped == 3)
                {
                    RefreshSimHubHealthCheck();
                    RefreshMameHealthCheck();
                }
            }
        }
    }

    // ── Top-Level 3-Pill Readiness Bar (SimHub · Controls · Output Gate / Focus) ──
    public string SimHubPillState
    {
        get
        {
            if (_simHubHealth.IsFullyConfigured)
                return "Green";
            bool hasFailure = _simHubHealth.Checks.Any(c => c.Status == HealthCheckStatus.Fail);
            return hasFailure ? "Red" : "Amber";
        }
    }

    public string SimHubPillText => _simHubHealth.IsFullyConfigured
        ? "SimHub: Ready"
        : (_simHubHealth.Checks.Any(c => c.Status == HealthCheckStatus.Fail)
            ? "SimHub: Setup Needed"
            : "SimHub: Check Needed");

    private bool HasRealUsbControllerDetected =>
        DetectedDevices.Any(d =>
            !string.IsNullOrWhiteSpace(d) &&
            !d.Contains("No HOTAS", StringComparison.OrdinalIgnoreCase) &&
            !d.Contains("Keyboard", StringComparison.OrdinalIgnoreCase));

    private void OpenControlsReadinessTarget()
    {
        switch (_selectedConnectionOption.Mode)
        {
            case TelemetrySourceMode.MameTcpHook when !_mameSource.IsHookConnected:
            case TelemetrySourceMode.MameHybridRacing when !_mameSource.IsHookConnected:
                if (!_mameHealth.IsFullyConfigured)
                {
                    SelectedTabIndex = 3; // Apps & Settings -> 1-Click MAME setup
                }
                else
                {
                    SelectedTabIndex = 1;
                    SelectedGameSubTabIndex = 0; // Game, Hook & Gate
                }
                break;

            case TelemetrySourceMode.ExternalHookUdp when !_externalUdpSource.IsHookConnected:
            case TelemetrySourceMode.MemoryReader when !_memorySource.AttachedProcessId.HasValue:
                SelectedTabIndex = 1;
                SelectedGameSubTabIndex = 0; // Game, Hook & Gate
                break;

            default:
                SelectedTabIndex = 1;
                SelectedGameSubTabIndex = 1; // Controllers & Bindings
                break;
        }
    }

    public string ControlsPillState
    {
        get
        {
            if (IsTestRigMode)
                return "Green";

            return _selectedConnectionOption.Mode switch
            {
                TelemetrySourceMode.MameTcpHook => _mameSource.IsHookConnected ? "Green" : "Amber",
                TelemetrySourceMode.MameHybridRacing => _mameSource.IsHookConnected ? "Green" : "Amber",
                TelemetrySourceMode.ExternalHookUdp => _externalUdpSource.IsHookConnected ? "Green" : "Amber",
                TelemetrySourceMode.MemoryReader => _memorySource.AttachedProcessId.HasValue ? "Green" : "Amber",
                TelemetrySourceMode.ControllerPhysics => HasRealUsbControllerDetected ? "Green" : "Amber",
                _ => "Green"
            };
        }
    }

    public string ControlsPillText
    {
        get
        {
            if (IsTestRigMode)
                return "Controls: Test Rig";

            return _selectedConnectionOption.Mode switch
            {
                TelemetrySourceMode.MameTcpHook => _mameSource.IsHookConnected
                    ? $"Controls: MAME ({_mameSource.ActiveRomName} · {FormatGenreShortName(_mameSource.ActiveRomGenre)})"
                    : "Controls: MAME Waiting",
                TelemetrySourceMode.MameHybridRacing => _mameSource.IsHookConnected
                    ? $"Controls: Hybrid ({_mameSource.ActiveRomName} + Wheel/Pedals)"
                    : "Controls: Hybrid (MAME Waiting)",
                TelemetrySourceMode.ExternalHookUdp => _externalUdpSource.IsHookConnected
                    ? $"Controls: Hook ({_externalUdpSource.PacketRateHz:F0} Hz)"
                    : "Controls: Hook Waiting",
                TelemetrySourceMode.MemoryReader => _memorySource.AttachedProcessId.HasValue
                    ? "Controls: Memory Locked"
                    : "Controls: Memory Waiting",
                TelemetrySourceMode.ControllerPhysics => HasRealUsbControllerDetected
                    ? "Controls: USB Rig Ready"
                    : "Controls: Keyboard Fallback",
                _ => "Controls: Ready"
            };
        }
    }

    private bool IsWaitingForLiveSource =>
        OutputEnabled &&
        !IsEmergencyParked &&
        !_engine.IsInlineTestActive &&
        !_engine.PauseSyncActive &&
        !_liveFrame.IsOutputGatedPaused &&
        _engine.IsTransmittingWaitingForActive;

    public string OutputGatePillState
    {
        get
        {
            if (IsEmergencyParked)
                return "Red";
            if (!OutputEnabled)
                return "Amber";
            if (_engine.IsInlineTestActive)
                return "Green";
            if (_engine.PauseSyncActive || _liveFrame.IsOutputGatedPaused || IsWaitingForLiveSource)
                return "Amber";
            return "Green";
        }
    }

    public string OutputGatePillText
    {
        get
        {
            if (IsEmergencyParked)
                return "Gate: E-STOP";
            if (!OutputEnabled)
                return "Gate: Standby";
            if (_engine.IsInlineTestActive)
                return "Gate: Test Preview";
            if (_engine.PauseSyncActive)
                return "Gate: Paused (Manual)";
            if (_liveFrame.IsOutputGatedPaused)
            {
                string status = _liveFrame.OutputGateStatus ?? string.Empty;
                if (status.Contains("Menu Safe", StringComparison.OrdinalIgnoreCase))
                    return "Gate: Menu Safe (Hotkey)";
                if (!_cachedGameFocused || status.Contains("Not Focused", StringComparison.OrdinalIgnoreCase))
                    return "Gate: Paused (Unfocused)";
                if (status.Contains("Idle", StringComparison.OrdinalIgnoreCase))
                    return "Gate: Paused (Idle)";
                if (status.Contains("Pause Sync", StringComparison.OrdinalIgnoreCase))
                    return "Gate: Paused (Manual)";
                return "Gate: Paused (Menu)";
            }
            if (IsWaitingForLiveSource)
            {
                return _selectedConnectionOption.Mode switch
                {
                    TelemetrySourceMode.MameHybridRacing or TelemetrySourceMode.MameTcpHook =>
                        _mameSource.IsHookConnected ? "Gate: MAME Menu/Paused" : "Gate: Waiting for MAME",
                    TelemetrySourceMode.ExternalHookUdp => "Gate: Waiting for Hook",
                    TelemetrySourceMode.MemoryReader => "Gate: Waiting for Game",
                    _ => "Gate: Waiting for Source"
                };
            }
            if (IsManualHotkeyMode && _engine.ManualMotionActive)
                return "Gate: Active (Hotkey ON)";
            return _cachedGameFocused ? "Gate: Active (Focused)" : "Gate: Active";
        }
    }

    // ── Telemetry Output Gate & 10 Hz Cached Foreground Focus ─────────────────
    public IReadOnlyList<EnumDisplayOption<TelemetryOutputGateMode>> OutputGateModeOptions { get; } =
    [
        new(TelemetryOutputGateMode.AlwaysWhenStarted, "Always When Started", "Streams whenever START MOTION is active (best for desk testing)."),
        new(TelemetryOutputGateMode.OnlyWhenGameFocused, "Only When Game Focused", "Smoothly pauses to flat whenever the game window loses focus."),
        new(TelemetryOutputGateMode.GameFocusedAndPlaying, "Game Focused + Playing", "Pauses when unfocused, in game menus/paused, or after idle timeout."),
        new(TelemetryOutputGateMode.ManualHotkey, "Manual In-Game Hotkey (Menu Safe)", "Starts flat/paused in menus; press your configured key or HOTAS/wheel button in-game to activate or pause motion.")
    ];

    public bool IsIdleStandbyEnabled => Config.Tuning.OutputGateMode == TelemetryOutputGateMode.GameFocusedAndPlaying;
    public bool IsManualHotkeyMode => Config.Tuning.OutputGateMode == TelemetryOutputGateMode.ManualHotkey;
    public bool IsManualMotionActive => _engine.ManualMotionActive;

    public bool UseManualMotionHotkey
    {
        get => Config.Tuning.OutputGateMode == TelemetryOutputGateMode.ManualHotkey;
        set
        {
            TelemetryOutputGateMode target = value
                ? TelemetryOutputGateMode.ManualHotkey
                : TelemetryOutputGateMode.OnlyWhenGameFocused;
            if (Config.Tuning.OutputGateMode == target)
                return;

            Config.Tuning.OutputGateMode = target;
            _engine.SetManualMotionActive(false);
            FlushAutosaveNow();
            SaveBanner = value
                ? $"Manual In-Game Hotkey enabled for {_selectedGameProfile.DisplayName} — starts flat in menus; press {Config.Tuning.FormatMotionToggleHotkeyDisplay()} in-game to toggle motion."
                : $"Switched {_selectedGameProfile.DisplayName} back to automatic Focus Gate (Only When Game Focused).";
        }
    }

    public string ManualMotionStatusLevel
    {
        get
        {
            if (!IsManualHotkeyMode)
                return "Off";
            if (IsEmergencyParked)
                return "EStop";
            if (!OutputEnabled)
                return "Standby";
            return _engine.ManualMotionActive ? "Active" : "Paused";
        }
    }

    public string ManualMotionStatusBadgeText
    {
        get
        {
            if (!IsManualHotkeyMode)
            {
                return Config.Tuning.OutputGateMode switch
                {
                    TelemetryOutputGateMode.AlwaysWhenStarted => "ALWAYS ON (HOTKEY OFF)",
                    TelemetryOutputGateMode.GameFocusedAndPlaying => "AUTO FOCUS + IDLE GATE",
                    _ => "AUTO FOCUS GATE ACTIVE"
                };
            }
            if (IsEmergencyParked)
                return "E-STOP LATCHED";
            if (!OutputEnabled)
                return $"READY (STANDBY) — {Config.Tuning.FormatMotionToggleHotkeyDisplay()}";
            return _engine.ManualMotionActive
                ? $"MOTION ACTIVE — Press {Config.Tuning.FormatMotionToggleHotkeyDisplay()} to Pause"
                : $"PAUSED IN MENUS — Press {Config.Tuning.FormatMotionToggleHotkeyDisplay()} to Activate";
        }
    }

    public bool PauseSyncActive => IsManualHotkeyMode ? !_engine.ManualMotionActive : _engine.PauseSyncActive;
    public string PauseSyncButtonText => IsManualHotkeyMode
        ? (_engine.ManualMotionActive ? "PAUSE MOTION (HOTKEY ON)" : "ACTIVATE MOTION (MENU SAFE)")
        : (_engine.PauseSyncActive ? "RESUME SYNC (PAUSED)" : "PAUSE SYNC");
    public bool IsGameCurrentlyFocused => Volatile.Read(ref _cachedGameFocused);
    public bool IsCapturingGameWindow => _isCapturingGameWindow;
    public string CaptureWindowButtonText => _isCapturingGameWindow ? "Switch to Game... (Cancel)" : "Use Current Window";

    public string ForegroundWindowDisplayText
    {
        get
        {
            var fg = _cachedForegroundInfo;
            if (!fg.IsValid)
                return "Unknown window";

            string proc = string.IsNullOrWhiteSpace(fg.ProcessName) ? "unknown" : EnsureExeSuffix(fg.ProcessName);
            if (!string.IsNullOrWhiteSpace(fg.WindowTitle))
            {
                string shortTitle = fg.WindowTitle.Length > 42 ? fg.WindowTitle[..42] + "…" : fg.WindowTitle;
                return $"{proc} ({shortTitle})";
            }
            return proc;
        }
    }

    public string OutputGateStateLevel
    {
        get
        {
            if (IsEmergencyParked)
                return "EStop";
            if (!OutputEnabled)
                return "Standby";
            if (_engine.IsInlineTestActive)
                return "Active";
            if (_engine.PauseSyncActive || _liveFrame.IsOutputGatedPaused || IsWaitingForLiveSource)
                return "Paused";
            return "Active";
        }
    }

    public string OutputGateLiveReadout
    {
        get
        {
            string fgShort = _cachedForegroundInfo.IsValid && !string.IsNullOrWhiteSpace(_cachedForegroundInfo.ProcessName)
                ? EnsureExeSuffix(_cachedForegroundInfo.ProcessName)
                : (_cachedForegroundInfo.IsValid && !string.IsNullOrWhiteSpace(_cachedForegroundInfo.WindowTitle)
                    ? _cachedForegroundInfo.WindowTitle
                    : "None");

            if (IsEmergencyParked)
                return $"E-STOP PARKED — Foreground: {fgShort}";
            if (!OutputEnabled)
                return $"STANDBY — Foreground: {fgShort}";
            if (_engine.IsInlineTestActive)
                return $"TEST PREVIEW — {ActiveTestBurstText}";
            if (_engine.PauseSyncActive)
                return $"PAUSED (Manual Sync Pause) — Foreground: {fgShort}";
            if (_liveFrame.IsOutputGatedPaused)
                return $"PAUSED — Foreground: {fgShort} ({_liveFrame.OutputGateStatus})";
            if (IsWaitingForLiveSource)
            {
                string detail = !string.IsNullOrWhiteSpace(_liveFrame.StatusMessage)
                    ? _liveFrame.StatusMessage
                    : (_liveFrame.OutputGateStatus ?? "Waiting for Source");
                return $"ARMED (HOLDING FLAT) — {detail}";
            }

            return IsManualHotkeyMode
                ? $"ACTIVE (Manual Hotkey ON) — {fgShort}"
                : $"ACTIVE — {fgShort}";
        }
    }

    /// <summary>
    /// Lock-free cached focus check passed to TelemetryEngine (100 Hz loop NEVER calls Win32).
    /// </summary>
    private bool IsSelectedGameFocusedCached() => Volatile.Read(ref _cachedGameFocused);

    /// <summary>
    /// Refreshes thread-safe volatile snapshots of focus targets, active shield ROI, and manual motion hotkey
    /// on the UI thread so background capture/input workers never touch unsynchronized Dictionaries or mutable properties.
    /// </summary>
    private void SyncActiveFocusAndShieldSnapshots()
    {
        var profile = _selectedGameProfile;
        _focusTargets = new FocusTargetSnapshot(
            profile.ProcessNames ?? Array.Empty<string>(),
            profile.WindowTitleKeywords ?? Array.Empty<string>(),
            Config.Tuning.CustomGameWindowOverride ?? string.Empty);

        _motionToggleSnapshot = new MotionToggleSnapshot(
            Config.Tuning.MotionToggleKeyVk,
            Config.Tuning.MotionToggleButton,
            Config.Tuning.MotionToggleJoystickIndex,
            Config.Tuning.MotionToggleDeviceId ?? string.Empty,
            Config.Tuning.MotionToggleDeviceName ?? string.Empty,
            Config.Tuning.MotionHotkeyRequiresGameFocus);

        _cachedActiveShieldRegion = Config.Impact.PerGameShieldRegions.TryGetValue(profile.Id, out var rect) && rect.IsValid
            ? rect
            : null;
    }

    private bool IsMotionToggleHotkeyPressedCallback()
    {
        // Never toggle motion while the user is actively binding a key or button in the UI!
        if (_listeningBindSlot != ActionBindSlot.None)
            return false;

        var snap = _motionToggleSnapshot;
        return _inputReader.IsMotionToggleHotkeyDown(
            snap.KeyVk,
            snap.Button,
            snap.JoyIndex,
            snap.DeviceId,
            snap.DeviceName,
            snap.RequiresFocus);
    }

    /// <summary>
    /// Synchronous Win32 foreground focus check executed on ScreenImpactCaptureService's 25 Hz worker thread
    /// and WindowsInputReader's keyboard fallback (zero 100 ms Alt+Tab lag, atomic snapshot, immediately updates shared cache!).
    /// </summary>
    private bool EvaluateGameFocusedSynchronously()
    {
        var snap = _focusTargets;
        bool focused = GameWindowMonitor.IsGameWindowFocused(
            snap.ProcessNames,
            snap.WindowKeywords,
            snap.CustomOverride,
            out _);
        Volatile.Write(ref _cachedGameFocused, focused);
        return focused;
    }

    /// <summary>
    /// Called on UI thread from RefreshLiveUi() at 10 Hz (100 ms interval).
    /// </summary>
    private void UpdateForegroundFocusCache(bool force = false)
    {
        SyncActiveFocusAndShieldSnapshots();

        DateTime now = DateTime.UtcNow;
        if (!force && (now - _lastFocusPollUtc).TotalMilliseconds < 100.0)
            return;

        _lastFocusPollUtc = now;

        bool focused = GameWindowMonitor.IsGameWindowFocused(
            _selectedGameProfile.ProcessNames,
            _selectedGameProfile.WindowTitleKeywords,
            Config.Tuning.CustomGameWindowOverride,
            out ForegroundWindowInfo fgInfo);

        Volatile.Write(ref _cachedGameFocused, focused);
        _cachedForegroundInfo = fgInfo;

        if (_isCapturingGameWindow)
        {
            if (now >= _windowCaptureDeadlineUtc)
            {
                _isCapturingGameWindow = false;
                OnPropertyChanged(nameof(IsCapturingGameWindow));
                OnPropertyChanged(nameof(CaptureWindowButtonText));
                SaveBanner = "Window capture timed out — click 'Use Current Window' and focus your game.";
            }
            else if (fgInfo.IsValid && !IsOwnAppProcess(fgInfo.ProcessName))
            {
                string captured = !string.IsNullOrWhiteSpace(fgInfo.ProcessName)
                    ? EnsureExeSuffix(fgInfo.ProcessName)
                    : fgInfo.WindowTitle;

                if (!string.IsNullOrWhiteSpace(captured))
                {
                    _isCapturingGameWindow = false;
                    Config.Tuning.CustomGameWindowOverride = captured;
                    // Re-evaluate immediately with the new override
                    focused = GameWindowMonitor.IsGameWindowFocused(
                        _selectedGameProfile.ProcessNames,
                        _selectedGameProfile.WindowTitleKeywords,
                        Config.Tuning.CustomGameWindowOverride,
                        out _cachedForegroundInfo);
                    Volatile.Write(ref _cachedGameFocused, focused);
                    FlushAutosaveNow();
                    OnPropertyChanged(nameof(IsCapturingGameWindow));
                    OnPropertyChanged(nameof(CaptureWindowButtonText));
                    SaveBanner = $"Captured game window override: {captured}";
                }
            }
        }
    }

    private bool IsOwnAppProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        string clean = processName.Trim();
        if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            clean = clean[..^4];

        return clean.Equals(_ownProcessName, StringComparison.OrdinalIgnoreCase)
            || clean.Equals("MotionForge", StringComparison.OrdinalIgnoreCase)
            || clean.Equals("SquadronsTelemetry.App", StringComparison.OrdinalIgnoreCase)
            || clean.Equals("SquadronsSimHubBridge", StringComparison.OrdinalIgnoreCase);
    }

    private static string EnsureExeSuffix(string processName)
    {
        string trimmed = processName.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return trimmed;
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed : $"{trimmed}.exe";
    }

    private void TogglePauseSync()
    {
        if (IsManualHotkeyMode)
        {
            if (IsEmergencyParked)
            {
                SaveBanner = "SOFT E-STOP ACTIVE — Click 'CLEAR E-STOP (STANDBY)' first before activating motion.";
                return;
            }
            if (_engine.OutputState != TelemetryOutputState.Transmitting)
            {
                SaveBanner = "Click 'START MOTION' first — then use your hotkey or this button to activate motion in-game.";
                return;
            }
            _engine.ToggleManualMotion();
            _prevManualMotionActive = _engine.ManualMotionActive;
            OnPropertyChanged(nameof(IsManualMotionActive));
            OnPropertyChanged(nameof(ManualMotionStatusBadgeText));
            OnPropertyChanged(nameof(ManualMotionStatusLevel));
            OnPropertyChanged(nameof(PauseSyncActive));
            OnPropertyChanged(nameof(PauseSyncButtonText));
            OnPropertyChanged(nameof(OutputGateLiveReadout));
            OnPropertyChanged(nameof(OutputGateStateLevel));
            OnPropertyChanged(nameof(OutputGatePillState));
            OnPropertyChanged(nameof(OutputGatePillText));
            SaveBanner = _engine.ManualMotionActive
                ? $"In-game motion ACTIVATED (press {Config.Tuning.FormatMotionToggleHotkeyDisplay()} to pause for menus)."
                : $"In-game motion PAUSED (Menu Safe — platform smoothly leveled to flat; press {Config.Tuning.FormatMotionToggleHotkeyDisplay()} to resume).";
            return;
        }

        _engine.TogglePauseSync();
        OnPropertyChanged(nameof(PauseSyncActive));
        OnPropertyChanged(nameof(PauseSyncButtonText));
        OnPropertyChanged(nameof(OutputGateLiveReadout));
        OnPropertyChanged(nameof(OutputGateStateLevel));
        OnPropertyChanged(nameof(OutputGatePillState));
        OnPropertyChanged(nameof(OutputGatePillText));
        SaveBanner = _engine.PauseSyncActive
            ? "Sync PAUSED — platform smoothly leveled to flat until resumed"
            : "Sync RESUMED — live telemetry output active";
    }

    private void ToggleCaptureCurrentWindow()
    {
        if (_isCapturingGameWindow)
        {
            _isCapturingGameWindow = false;
            OnPropertyChanged(nameof(IsCapturingGameWindow));
            OnPropertyChanged(nameof(CaptureWindowButtonText));
            SaveBanner = "Window capture canceled.";
            return;
        }

        _isCapturingGameWindow = true;
        _windowCaptureDeadlineUtc = DateTime.UtcNow.AddSeconds(10.0);
        OnPropertyChanged(nameof(IsCapturingGameWindow));
        OnPropertyChanged(nameof(CaptureWindowButtonText));
        SaveBanner = "Alt-Tab / click your game window within 10 seconds to bind its process automatically...";
    }

    private void ClearWindowOverride()
    {
        _isCapturingGameWindow = false;
        Config.Tuning.CustomGameWindowOverride = string.Empty;
        UpdateForegroundFocusCache(force: true);
        FlushAutosaveNow();
        OnPropertyChanged(nameof(IsCapturingGameWindow));
        OnPropertyChanged(nameof(CaptureWindowButtonText));
        OnPropertyChanged(nameof(OutputGateLiveReadout));
        SaveBanner = "Cleared custom game window override (using built-in game process & title matching).";
    }

    // ── Commands ──────────────────────────────────────────────────────────────
    public RelayCommand ToggleOutputCommand { get; }
    public RelayCommand EmergencyParkCommand { get; }
    public RelayCommand EngageEmergencyParkCommand { get; }
    public RelayCommand ResetEmergencyParkCommand { get; }
    public RelayCommand ToggleTestRigModeCommand { get; }
    public RelayCommand TogglePauseSyncCommand { get; }
    public RelayCommand CaptureCurrentWindowCommand { get; }
    public RelayCommand ClearWindowOverrideCommand { get; }
    public RelayCommand BindMotionToggleHotkeyCommand { get; }
    public RelayCommand ResetMotionToggleHotkeyCommand { get; }
    public RelayCommand ClearMotionToggleHotkeyCommand { get; }
    public RelayCommand PreviewVoiceActivatedCommand { get; }
    public RelayCommand PreviewVoiceDeactivatedCommand { get; }
    public RelayCommand OpenLiveHudTabCommand { get; }
    public RelayCommand OpenGameSetupTabCommand { get; }
    public RelayCommand OpenControllersTabCommand { get; }
    public RelayCommand OpenControlsReadinessTargetCommand { get; }
    public RelayCommand OpenTuningTabCommand { get; }
    public RelayCommand OpenSimHubTabCommand { get; }
    public RelayCommand RestoreSafeDefaultsCommand { get; }
    public RelayCommand SaveConfigCommand { get; }
    public RelayCommand ExportProfileCommand { get; }
    public RelayCommand ImportProfileCommand { get; }
    public RelayCommand ExportDiagnosticTraceCommand { get; }
    public RelayCommand ToggleHookMonitorFreezeCommand { get; }
    public RelayCommand CopyHookRawPayloadCommand { get; }
    public RelayCommand TestEngineSweepCommand { get; }
    public RelayCommand TestGunBurstCommand { get; }
    public RelayCommand TestMissileLaunchCommand { get; }
    public RelayCommand TestAfterburnerBurstCommand { get; }
    public RelayCommand TestDriftSkidBurstCommand { get; }
    public RelayCommand TestHitImpactCommand { get; }
    public RelayCommand CancelTestBurstCommand { get; }
    public RelayCommand SyncSimHubCommand { get; }
    public RelayCommand RecheckSimHubCommand { get; }
    public RelayCommand ReloadSimDefCommand { get; }
    public RelayCommand OpenShakeItProfileFolderCommand { get; }
    public RelayCommand BrowseSimHubFolderCommand { get; }
    public RelayCommand BrowseMameFolderCommand { get; }
    public RelayCommand RecheckMameCommand { get; }
    public RelayCommand OpenLogsFolderCommand { get; }
    public RelayCommand OpenLogFileCommand { get; }
    public RelayCommand ForceReResolveCommand { get; }
    public RelayCommand AutoDetectShipCommand { get; }
    public RelayCommand ScanMemoryCommand { get; }
    public RelayCommand FilterMemoryCommand { get; }
    public RelayCommand LockCandidateCommand { get; }
    public RelayCommand ClearDirectAddressCommand { get; }
    public RelayCommand RefreshDevicesCommand { get; }
    public RelayCommand RefreshFfbDevicesCommand { get; }
    public RelayCommand TestStickGunFfbCommand { get; }
    public RelayCommand TestStickMissileFfbCommand { get; }
    public RelayCommand PickShieldRegionCommand { get; }
    public RelayCommand ClearShieldRegionCommand { get; }
    public RelayCommand StartBindBtnCommand { get; }
    public RelayCommand ClearBindBtnCommand { get; }
    public RelayCommand StartBindThrottleCommand { get; }
    public RelayCommand ClearBindThrottleCommand { get; }
    public RelayCommand StartBindBrakeCommand { get; }
    public RelayCommand ClearBindBrakeCommand { get; }
    public RelayCommand CancelBindListenCommand { get; }
    public RelayCommand ResetCurrentShipHotasCommand { get; }
    public RelayCommand ResetFlightAttitudeCommand { get; }
    public RelayCommand InstallMamePluginCommand { get; }
    public RelayCommand OpenHooksFolderCommand { get; }

    // ── Live Telemetry Snapshot Properties (Refreshed by UI Timer) ────────────
    private TelemetryFrame _liveRawFrame = new();
    private bool _isHookMonitorFrozen;
    private string _frozenRawPayload = string.Empty;
    private TelemetryFrame _liveFrame = new();
    private UdpSenderStats _udpStats = new();
    private FlightControlInput _liveInput = new();
    private StickFfbCommand _liveFfbCommand = StickFfbCommand.Zero;
    private ImpactTelemetryState _liveImpactState;

    public double PitchDeg => _liveFrame.PitchDegrees;
    public double RollDeg => _liveFrame.RollDegrees;
    public double YawDeg => _liveFrame.YawDegrees;
    public double PitchRate => _liveFrame.PitchRateDegPerSec;
    public double RollRate => _liveFrame.RollRateDegPerSec;
    public double YawRate => _liveFrame.YawRateDegPerSec;

    public double SurgeG => _liveFrame.SurgeG;
    public double SwayG => _liveFrame.SwayG;
    public double HeaveG => _liveFrame.HeaveG;
    public double SurgeMs2 => _liveFrame.LocalSurgeMs2;
    public double SwayMs2 => _liveFrame.LocalSwayMs2;
    public double HeaveMs2 => _liveFrame.LocalHeaveMs2;

    public double SpeedKmh => _liveFrame.SpeedKmh;
    public double ThrottlePct => _liveFrame.Throttle * 100.0;
    public double BoostOrSkidPct => IsRacingGenre ? _liveFrame.SkidIntensity * 100.0 : _liveFrame.BoostLevel * 100.0;
    public double EngineRpm => _liveFrame.EngineRpm;
    public double EngineRpmPct => _liveFrame.EngineMaxRpm > 0 ? (_liveFrame.EngineRpm / _liveFrame.EngineMaxRpm) * 100.0 : 0;
    public string GearText => _liveFrame.Gear;
    public string VehicleName => _liveFrame.VehicleName;
    public string SourceStatusText => _liveFrame.StatusMessage;

    public bool IsBoostActive => _liveFrame.BoostActive;
    public bool IsDriftOrSkidActive => _liveFrame.DriftActive || _liveFrame.SkidIntensity > 0.15f;
    public bool IsWeaponOrOffRoadActive => IsRacingGenre ? _liveFrame.OffRoadIntensity > 0.15f : _liveFrame.WeaponsFiring;
    public bool IsMissileOrAbsActive => IsRacingGenre
        ? (_liveFrame.ShiftKickImpulse > 0.05f || _liveRawFrame.ShiftKickImpulse > 0.05f || _liveFrame.AbsPulse || DateTime.UtcNow < _shiftCueHoldUntilUtc)
        : (_liveFrame.IsMissileLaunching || _liveFrame.MissileFired);
    public bool IsAbsPulseActive => _liveFrame.AbsPulse;

    public double ShakerFLPct => System.Math.Clamp(_liveFrame.SuspVelFL * 100.0, 0, 100);
    public double ShakerFRPct => System.Math.Clamp(_liveFrame.SuspVelFR * 100.0, 0, 100);
    public double ShakerRLPct => System.Math.Clamp(_liveFrame.SuspVelRL * 100.0, 0, 100);
    public double ShakerRRPct => System.Math.Clamp(_liveFrame.SuspVelRR * 100.0, 0, 100);
    public double ShakerMonoPeakPct => System.Math.Max(System.Math.Max(ShakerFLPct, ShakerFRPct), System.Math.Max(ShakerRLPct, ShakerRRPct));

    // Scale bipolar 6DOF meters to the user's active safety clamps so normal maneuvers fill the full track clearly
    public double ActiveMaxPitchDeg => Math.Max(5.0, Config.Tuning.MaxPitchAngleDeg);
    public double ActiveMaxRollDeg => Math.Max(5.0, Config.Tuning.MaxRollAngleDeg);
    public double ActiveMaxGForceClamp => Math.Max(0.5, Config.Tuning.MaxGForceClamp);

    public double PitchBar => ToCenterBar(_liveFrame.PitchDegrees, 90f);
    public double RollBar => ToCenterBar(_liveFrame.RollDegrees, 90f);
    public double YawRateBar => ToCenterBar(_liveFrame.YawRateDegPerSec, 150f);
    public double SurgeBar => ToCenterBar(_liveFrame.SurgeG, 3.0f);
    public double SwayBar => ToCenterBar(_liveFrame.SwayG, 3.0f);
    public double HeaveBar => ToCenterBar(_liveFrame.HeaveG, 3.0f);

    public Array FlightRumbleGateModes { get; } = Enum.GetValues(typeof(FlightRumbleGateMode));

    public double RawInputPitchSigned => Math.Clamp(_liveInput.Pitch, -1.0, 1.0);
    public double RawInputRollSigned => Math.Clamp(_liveInput.Roll, -1.0, 1.0);
    public double RawInputYawSigned => Math.Clamp(_liveInput.Yaw, -1.0, 1.0);
    public double RawInputPitchBar => ToCenterBar(_liveInput.Pitch, 1f);
    public double RawInputRollBar => ToCenterBar(_liveInput.Roll, 1f);
    public double RawInputYawBar => ToCenterBar(_liveInput.Yaw, 1f);
    public double RawInputThrottlePct => _liveInput.Throttle * 100.0;
    public double RawInputBrakePct => _liveInput.Brake * 100.0;
    public string RawInputDeviceName => _liveInput.ActiveDeviceName;
    public bool RawPrimaryFireHeld => _liveInput.PrimaryFireHeld;
    public bool RawBoostHeld => _liveInput.BoostHeld;
    public bool RawDriftHeld => _liveInput.DriftHeld;
    public bool RawAuxFireHeld => _liveInput.AuxFireHeld;
    public string RawPressedButtonsText => _liveInput.PressedButtonsText;

    public bool IsFlightRumbleActive => _liveFrame.IsFlightRumbleActive;

    // ── Live Per-Output Active Effect Flags (drives flashing green labels in Tab 3) ──
    private ActiveOutputEffects _prevOutputEffects;
    private ActiveOutputEffects _displayedOutputEffects;
    private readonly long[] _outputEffectHoldUntilTicks = new long[24];
    private ActiveStickFfbEffects _prevStickEffects;
    private string _buttKickerLiveMixText = "0% SILENT";
    private bool _isButtKickerAnyLive;

    private static readonly ActiveOutputEffects TransientVisualHoldMask =
        ActiveOutputEffects.MotionGunRecoil |
        ActiveOutputEffects.MotionMissileKick |
        ActiveOutputEffects.MotionBoostKick |
        ActiveOutputEffects.MotionHitImpact |
        ActiveOutputEffects.ButtKickerGunShaker |
        ActiveOutputEffects.ButtKickerMissileShaker |
        ActiveOutputEffects.ButtKickerBoostShaker |
        ActiveOutputEffects.ButtKickerOffRoadCrash |
        ActiveOutputEffects.ButtKickerHitImpact;

    // Section 1: Motion Rig
    public bool IsMotionEngineLive => (_displayedOutputEffects & ActiveOutputEffects.MotionEngineRumble) != 0;
    public bool IsMotionGunLive => (_displayedOutputEffects & ActiveOutputEffects.MotionGunRecoil) != 0;
    public bool IsMotionMissileLive => (_displayedOutputEffects & ActiveOutputEffects.MotionMissileKick) != 0;
    public bool IsMotionBoostLive => (_displayedOutputEffects & ActiveOutputEffects.MotionBoostKick) != 0;
    public bool IsMotionBoostSustainLive => (_displayedOutputEffects & ActiveOutputEffects.MotionBoostSustain) != 0;
    public bool IsMotionDriftSkidLive => (_displayedOutputEffects & ActiveOutputEffects.MotionDriftSkidBuffet) != 0;
    public bool IsMotionHitLive => (_displayedOutputEffects & ActiveOutputEffects.MotionHitImpact) != 0;

    // Section 2: Stick Force Feedback (MOZA AB9 / DirectInput FFB)
    public bool IsStickEngineLive => (_liveFfbCommand.ActiveEffects & ActiveStickFfbEffects.EngineHum) != 0;
    public bool IsStickGunLive => (_liveFfbCommand.ActiveEffects & ActiveStickFfbEffects.GunRecoil) != 0;
    public bool IsStickMissileLive => (_liveFfbCommand.ActiveEffects & ActiveStickFfbEffects.MissileKick) != 0;
    public bool IsStickBoostLive => (_liveFfbCommand.ActiveEffects & ActiveStickFfbEffects.BoostRoar) != 0;
    public bool IsStickBoostSustainLive => (_liveFfbCommand.ActiveEffects & ActiveStickFfbEffects.BoostSustain) != 0;
    public bool IsStickDriftSkidLive => (_liveFfbCommand.ActiveEffects & ActiveStickFfbEffects.DriftSkidBuffet) != 0;
    public bool IsStickHitLive => (_liveFfbCommand.ActiveEffects & ActiveStickFfbEffects.HitImpact) != 0;
    public bool IsStickGLoadLive => (_liveFfbCommand.ActiveEffects & ActiveStickFfbEffects.DynamicGLoad) != 0;

    // Section 3: ButtKicker / ShakeIt Haptics
    public bool IsBkEngineHumLive => (_displayedOutputEffects & ActiveOutputEffects.ButtKickerEngineHum) != 0;
    public bool IsBkGunLive => (_displayedOutputEffects & ActiveOutputEffects.ButtKickerGunShaker) != 0;
    public bool IsBkMissileLive => (_displayedOutputEffects & ActiveOutputEffects.ButtKickerMissileShaker) != 0;
    public bool IsBkBoostLive => (_displayedOutputEffects & ActiveOutputEffects.ButtKickerBoostShaker) != 0;
    public bool IsBkBoostSustainLive => (_displayedOutputEffects & ActiveOutputEffects.ButtKickerBoostSustain) != 0;
    public bool IsBkDriftSkidLive => (_displayedOutputEffects & ActiveOutputEffects.ButtKickerDriftSkid) != 0;
    public bool IsBkHitLive => (_displayedOutputEffects & ActiveOutputEffects.ButtKickerHitImpact) != 0;
    public bool IsBkEngineRpmLive => (_displayedOutputEffects & ActiveOutputEffects.ButtKickerEngineRpm) != 0;
    public bool IsBkRoadRumbleLive => (_displayedOutputEffects & ActiveOutputEffects.ButtKickerRoadRumble) != 0;
    public bool IsBkOffRoadCrashLive => (_displayedOutputEffects & ActiveOutputEffects.ButtKickerOffRoadCrash) != 0;
    public string ButtKickerLiveMixText => _buttKickerLiveMixText;
    public bool IsButtKickerAnyLive => _isButtKickerAnyLive;

    public string FlightRumbleStatusText
    {
        get
        {
            if (!Config.Tuning.EnableFlightAmbientRumble)
                return "DISABLED";
            if (!OutputEnabled)
                return "STANDBY (Click START MOTION first)";
            if (_liveFrame.IsFlightRumbleActive)
                return "ACTIVE — Jet-Turbine Rumble Running";
            if (_liveFrame.Throttle <= 0.02f)
                return "IDLE — Throttle at 0% (No Rumble)";
            return Config.Tuning.FlightRumbleGate switch
            {
                FlightRumbleGateMode.GameFocusedOnly => $"WAITING — Focus {_selectedGameProfile.DisplayName} window",
                FlightRumbleGateMode.GameFocusedAndActive => $"WAITING — Focus {_selectedGameProfile.DisplayName} & push throttle",
                _ => "STANDBY"
            };
        }
    }

    // UDP & Safety Status Properties
    public bool OutputEnabled => _engine.OutputState != TelemetryOutputState.Standby;
    public bool IsOutputTransmitting => _engine.OutputState == TelemetryOutputState.Transmitting;
    public bool IsOutputStopping => _engine.OutputState == TelemetryOutputState.StoppingToFlat;
    public bool CanToggleOutput => !IsEmergencyParked && !IsOutputStopping;
    public bool IsSoftStartRamping => _engine.IsSoftStartRamping;
    public double SoftStartProgressPct => _engine.ActiveSoftStartProgress * 100.0;

    public string OutputButtonText
    {
        get
        {
            if (IsEmergencyParked)
                return "LOCKED (E-STOP)";
            if (_engine.OutputState == TelemetryOutputState.StoppingToFlat)
                return "LEVELING RIG...";
            if (_engine.OutputState == TelemetryOutputState.Transmitting)
            {
                return _engine.IsSoftStartRamping
                    ? $"RAMPING IN ({_engine.ActiveSoftStartProgress * 100f:F0}%)..."
                    : "STOP MOTION";
            }
            return "START MOTION";
        }
    }

    public bool IsEmergencyParked => _engine.IsEmergencyParked;
    // Physical single-key F12 hardware polling is always active even if another app grabbed the Win32 hotkey slot
    public string EmergencyParkButtonText => IsEmergencyParked
        ? "E-STOP LATCHED"
        : "SOFT E-STOP [F12]";
    public bool IsSafetyLimiterEngaged => _liveFrame.SafetyLimiterEngaged;

    public string SafetyGuardStateLevel => IsEmergencyParked
        ? "EStop"
        : (_engine.OutputState == TelemetryOutputState.StoppingToFlat || IsSafetyLimiterEngaged
            ? "Warn"
            : "Ok");

    public string SafetyStatusText => IsEmergencyParked
        ? "PARKED (E-STOP)"
        : (_engine.OutputState == TelemetryOutputState.StoppingToFlat
            ? "LEVELING FLAT..."
            : (IsSafetyLimiterEngaged
                ? $"LIMITER ACTIVE ({_engine.SafetyInterventionCount:N0})"
                : $"GUARD OK ({_engine.SafetyInterventionCount:N0})"));
    public string UdpRateText => $"{_udpStats.PacketsPerSecond:F1} Hz";
    public string PacketsSentText => $"{_udpStats.PacketsSent:N0}";
    public string UdpEndpointText => _udpStats.Endpoint;

    private string _saveBanner = string.Empty;
    public string SaveBanner
    {
        get => _saveBanner;
        set
        {
            _saveBanner = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SaveBannerLevel));
        }
    }

    public string SaveBannerLevel
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_saveBanner))
                return "Info";
            if (_saveBanner.Contains("hotkey shared", StringComparison.OrdinalIgnoreCase) ||
                _saveBanner.Contains("claimed by another app", StringComparison.OrdinalIgnoreCase) ||
                _saveBanner.Contains("disabled", StringComparison.OrdinalIgnoreCase) ||
                _saveBanner.Contains("Click START MOTION", StringComparison.OrdinalIgnoreCase) ||
                _saveBanner.Contains("LEVELING", StringComparison.OrdinalIgnoreCase))
                return "Warn";
            if (_saveBanner.Contains("E-STOP", StringComparison.OrdinalIgnoreCase) ||
                _saveBanner.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                _saveBanner.Contains("error", StringComparison.OrdinalIgnoreCase))
                return "Danger";
            return "Ok";
        }
    }

    /// <summary>
    /// Called at ~30 Hz from MainWindow's DispatcherTimer to refresh UI bindings smoothly.
    /// </summary>
    public TelemetryFrame[] RefreshLiveUi()
    {
        // Refresh 10 Hz cached foreground window state on UI thread (keeps Win32 completely off the 100 Hz telemetry loop)
        UpdateForegroundFocusCache();

        var (raw, processed, stats) = _engine.GetSnapshot();
        if (!_isHookMonitorFrozen)
            _liveRawFrame = raw;
        _liveFrame = processed;
        _udpStats = stats;

        // Hold the HUD SHIFT cue keycap lit for 260 ms whenever a racing shift impulse or gear change occurs
        if (IsRacingGenre)
        {
            string currentGear = processed.Gear ?? string.Empty;
            bool gearChanged = processed.IsSessionRunning &&
                               !processed.IsSessionPaused &&
                               !string.IsNullOrWhiteSpace(_prevLiveGear) &&
                               !string.IsNullOrWhiteSpace(currentGear) &&
                               !string.Equals(currentGear, _prevLiveGear, StringComparison.Ordinal);
            if (processed.ShiftKickImpulse > 0.05f || raw.ShiftKickImpulse > 0.05f || gearChanged)
                _shiftCueHoldUntilUtc = DateTime.UtcNow.AddMilliseconds(260);
            _prevLiveGear = currentGear;
        }
        else
        {
            _prevLiveGear = string.Empty;
            _shiftCueHoldUntilUtc = DateTime.MinValue;
        }

        _liveInput = _selectedConnectionOption.Mode == TelemetrySourceMode.MameHybridRacing
            ? _mameHybridSource.LastInput
            : _flightModelSource.LastInput;
        _liveFfbCommand = _engine.LatestFfbCommand;
        _liveImpactState = _engine.LatestImpactState;

        // Auto-switch per-ROM MAME tuning profile whenever a new ROM family connects
        SyncActiveMameRomTuningIfChanged();

        _audioImpactMonitor.SyncEnabled(Config.Impact.UsesAudio);

        if (_autosaveDirty && DateTime.UtcNow >= _autosaveDeadlineUtc)
        {
            FlushAutosaveNow();
        }

        if (_listeningBindSlot != ActionBindSlot.None)
        {
            PollJoystickBindCapture();
        }

        GameGenre currentEffectiveGenre = ActiveEffectiveGenre;
        if (_prevEffectiveGenre != currentEffectiveGenre)
        {
            _prevEffectiveGenre = currentEffectiveGenre;
            SyncFfbRoutingForActiveGenre(currentEffectiveGenre.IsGroundVehicle(), syncFfbDeviceFromRole: false);
            NotifyContextAwarePanelsAndLabels();
        }

        // Periodically detect running games (every 2 seconds) on a background thread so Process.GetProcesses() NEVER stalls the UI thread!
        if (Config.AutoSwitchRunningGame &&
            (DateTime.UtcNow - _lastGameDetectUtc).TotalSeconds >= 2.0 &&
            Interlocked.CompareExchange(ref _gameDetectInFlight, 1, 0) == 0)
        {
            _lastGameDetectUtc = DateTime.UtcNow;
            _ = Task.Run(() =>
            {
                try
                {
                    string? runningGameId = GameWindowMonitor.DetectRunningGameId();
                    var app = System.Windows.Application.Current;
                    if (app != null && !app.Dispatcher.HasShutdownStarted)
                    {
                        app.Dispatcher.BeginInvoke(
                            System.Windows.Threading.DispatcherPriority.Background,
                            new Action(() => ApplyAutoDetectedRunningGame(runningGameId)));
                    }
                }
                catch (Exception ex)
                {
                    SquadronsTelemetry.Core.Diagnostics.AppDiagnosticsLogger.Warn("GAME", $"Background game detection failed: {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _gameDetectInFlight, 0);
                }
            });
        }

        // Periodically refresh SimHub config health (every 4 seconds) on a background thread so disk/process checks NEVER freeze clicks!
        if ((DateTime.UtcNow - _lastHealthCheckUtc).TotalSeconds >= 4.0)
            TriggerBackgroundSimHubHealthCheck();

        OnPropertyChanged(nameof(PitchDeg));
        OnPropertyChanged(nameof(RollDeg));
        OnPropertyChanged(nameof(YawDeg));
        OnPropertyChanged(nameof(PitchRate));
        OnPropertyChanged(nameof(RollRate));
        OnPropertyChanged(nameof(YawRate));
        OnPropertyChanged(nameof(SurgeG));
        OnPropertyChanged(nameof(SwayG));
        OnPropertyChanged(nameof(HeaveG));
        OnPropertyChanged(nameof(SurgeMs2));
        OnPropertyChanged(nameof(SwayMs2));
        OnPropertyChanged(nameof(HeaveMs2));
        OnPropertyChanged(nameof(SpeedKmh));
        OnPropertyChanged(nameof(ThrottlePct));
        OnPropertyChanged(nameof(BoostOrSkidPct));
        OnPropertyChanged(nameof(EngineRpm));
        OnPropertyChanged(nameof(EngineRpmPct));
        OnPropertyChanged(nameof(GearText));
        OnPropertyChanged(nameof(VehicleName));
        OnPropertyChanged(nameof(SourceStatusText));
        OnPropertyChanged(nameof(IsBoostActive));
        OnPropertyChanged(nameof(IsDriftOrSkidActive));
        OnPropertyChanged(nameof(IsWeaponOrOffRoadActive));
        OnPropertyChanged(nameof(IsMissileOrAbsActive));
        OnPropertyChanged(nameof(IsHitImpactActive));
        OnPropertyChanged(nameof(IsAbsPulseActive));
        OnPropertyChanged(nameof(ShakerFLPct));
        OnPropertyChanged(nameof(ShakerFRPct));
        OnPropertyChanged(nameof(ShakerRLPct));
        OnPropertyChanged(nameof(ShakerRRPct));
        OnPropertyChanged(nameof(ShakerMonoPeakPct));
        OnPropertyChanged(nameof(ActiveMaxPitchDeg));
        OnPropertyChanged(nameof(ActiveMaxRollDeg));
        OnPropertyChanged(nameof(ActiveMaxGForceClamp));
        OnPropertyChanged(nameof(PitchBar));
        OnPropertyChanged(nameof(RollBar));
        OnPropertyChanged(nameof(YawRateBar));
        OnPropertyChanged(nameof(SurgeBar));
        OnPropertyChanged(nameof(SwayBar));
        OnPropertyChanged(nameof(HeaveBar));
        OnPropertyChanged(nameof(RawInputPitchSigned));
        OnPropertyChanged(nameof(RawInputRollSigned));
        OnPropertyChanged(nameof(RawInputYawSigned));
        OnPropertyChanged(nameof(RawInputPitchBar));
        OnPropertyChanged(nameof(RawInputRollBar));
        OnPropertyChanged(nameof(RawInputYawBar));
        OnPropertyChanged(nameof(RawInputThrottlePct));
        OnPropertyChanged(nameof(RawInputBrakePct));
        OnPropertyChanged(nameof(RawInputDeviceName));
        OnPropertyChanged(nameof(RawPrimaryFireHeld));
        OnPropertyChanged(nameof(RawBoostHeld));
        OnPropertyChanged(nameof(RawDriftHeld));
        OnPropertyChanged(nameof(RawAuxFireHeld));
        OnPropertyChanged(nameof(RawPressedButtonsText));
        OnPropertyChanged(nameof(LiveShifterSlotText));
        OnPropertyChanged(nameof(IsFlightRumbleActive));
        OnPropertyChanged(nameof(FlightRumbleStatusText));
        OnPropertyChanged(nameof(IsStickFfbConnected));
        OnPropertyChanged(nameof(StickFfbStatusText));
        OnPropertyChanged(nameof(SecondaryPedalsFfbStatusText));
        OnPropertyChanged(nameof(IsSecondaryPedalsFfbConnected));
        OnPropertyChanged(nameof(StickFfbCueSummary));
        OnPropertyChanged(nameof(StickFfbIntensityPct));
        OnPropertyChanged(nameof(ImpactAudioPct));
        OnPropertyChanged(nameof(ImpactScreenFlashPct));
        OnPropertyChanged(nameof(ImpactShieldFillPct));
        OnPropertyChanged(nameof(IsImpactSelfFireSuppressed));
        OnPropertyChanged(nameof(ImpactAudioStatusText));
        OnPropertyChanged(nameof(ImpactScreenStatusText));
        OnPropertyChanged(nameof(ImpactLastHitReason));
        OnPropertyChanged(nameof(ImpactShieldRegionSummary));

        // Live Hook Diagnostics & Incoming Hook Receiver Monitor
        OnPropertyChanged(nameof(IsMameHookConnected));
        OnPropertyChanged(nameof(MameActiveRomName));
        OnPropertyChanged(nameof(MameActiveAdapterName));
        OnPropertyChanged(nameof(MameActiveGenreText));
        OnPropertyChanged(nameof(MameActiveVehicleName));
        OnPropertyChanged(nameof(MamePacketRateText));
        OnPropertyChanged(nameof(MameDetectedInputsSummary));
        OnPropertyChanged(nameof(MameHookStatusText));
        OnPropertyChanged(nameof(MameLatestRawJsonText));
        OnPropertyChanged(nameof(ActiveConnectionSummary));
        OnPropertyChanged(nameof(IsExternalHookConnected));
        OnPropertyChanged(nameof(ExternalHookLastGameName));
        OnPropertyChanged(nameof(ExternalHookLastVehicleName));
        OnPropertyChanged(nameof(ExternalHookPacketRateText));
        OnPropertyChanged(nameof(ExternalHookStatusText));
        OnPropertyChanged(nameof(ExternalHookLatestRawJsonText));

        if (!_isHookMonitorFrozen)
        {
            OnPropertyChanged(nameof(HookRxStateLevel));
            OnPropertyChanged(nameof(HookRxBadgeText));
            OnPropertyChanged(nameof(HookRxTransportSummary));
            OnPropertyChanged(nameof(RawPitchDeg));
            OnPropertyChanged(nameof(RawRollDeg));
            OnPropertyChanged(nameof(RawYawDeg));
            OnPropertyChanged(nameof(RawPitchRate));
            OnPropertyChanged(nameof(RawRollRate));
            OnPropertyChanged(nameof(RawYawRate));
            OnPropertyChanged(nameof(RawSurgeG));
            OnPropertyChanged(nameof(RawSwayG));
            OnPropertyChanged(nameof(RawHeaveG));
            OnPropertyChanged(nameof(RawSpeedKmh));
            OnPropertyChanged(nameof(RawThrottlePct));
            OnPropertyChanged(nameof(RawBrakePct));
            OnPropertyChanged(nameof(RawEngineRpm));
            OnPropertyChanged(nameof(RawGearText));
            OnPropertyChanged(nameof(RawSessionFlagsText));
            OnPropertyChanged(nameof(RawEventsSummaryText));
            OnPropertyChanged(nameof(HookRawPayloadText));
        }

        // Readiness Pills, Output Gate & Diagnostics
        OnPropertyChanged(nameof(SimHubPillState));
        OnPropertyChanged(nameof(SimHubPillText));
        OnPropertyChanged(nameof(ControlsPillState));
        OnPropertyChanged(nameof(ControlsPillText));
        OnPropertyChanged(nameof(OutputGatePillState));
        OnPropertyChanged(nameof(OutputGatePillText));
        OnPropertyChanged(nameof(IsGameCurrentlyFocused));
        OnPropertyChanged(nameof(ForegroundWindowDisplayText));
        OnPropertyChanged(nameof(OutputGateLiveReadout));
        OnPropertyChanged(nameof(OutputGateStateLevel));
        OnPropertyChanged(nameof(PauseSyncActive));
        OnPropertyChanged(nameof(PauseSyncButtonText));
        OnPropertyChanged(nameof(IsManualMotionActive));
        OnPropertyChanged(nameof(ManualMotionStatusBadgeText));
        OnPropertyChanged(nameof(ManualMotionStatusLevel));
        OnPropertyChanged(nameof(IsInlineTestActive));
        OnPropertyChanged(nameof(ActiveTestBurstText));
        OnPropertyChanged(nameof(DiagnosticTraceBufferText));

        OnPropertyChanged(nameof(UdpRateText));
        OnPropertyChanged(nameof(PacketsSentText));
        OnPropertyChanged(nameof(UdpEndpointText));
        OnPropertyChanged(nameof(MemoryAttachedInfo));
        OnPropertyChanged(nameof(IsSafetyLimiterEngaged));
        OnPropertyChanged(nameof(SafetyGuardStateLevel));
        OnPropertyChanged(nameof(SafetyStatusText));
        OnPropertyChanged(nameof(OutputEnabled));
        OnPropertyChanged(nameof(IsOutputTransmitting));
        OnPropertyChanged(nameof(IsOutputStopping));
        OnPropertyChanged(nameof(CanToggleOutput));
        OnPropertyChanged(nameof(IsSoftStartRamping));
        OnPropertyChanged(nameof(SoftStartProgressPct));
        OnPropertyChanged(nameof(OutputButtonText));

        bool currentManualActive = _engine.ManualMotionActive;
        if (currentManualActive != _prevManualMotionActive)
        {
            _prevManualMotionActive = currentManualActive;
            if (IsManualHotkeyMode && OutputEnabled && !_engine.IsEmergencyParked)
            {
                SaveBanner = currentManualActive
                    ? $"In-game motion ACTIVATED via {Config.Tuning.FormatMotionToggleHotkeyDisplay()} (smooth Soft-Start)."
                    : $"In-game motion PAUSED via {Config.Tuning.FormatMotionToggleHotkeyDisplay()} (Menu Safe — leveled flat).";
            }
        }

        OnPropertyChanged(nameof(DashboardVehicleLabel));
        OnPropertyChanged(nameof(IsHookMonitorAttentionState));
        UpdateHookMonitorAutoExpansion();

        bool currentEmergencyParked = _engine.IsEmergencyParked;
        if (currentEmergencyParked != _prevEmergencyParked)
        {
            _prevEmergencyParked = currentEmergencyParked;
            NotifyEmergencyParkUiState();
            if (currentEmergencyParked)
            {
                if (Config.VoiceAlertEmergencyStop)
                {
                    _engine.SuppressAudioImpactForVoiceCue(1.5f);
                    _voiceCuePlayer.PlayEmergencyStopCue(Config.Tuning.MotionHotkeyVoiceVolume);
                }
                SaveBanner = "SOFT E-STOP LATCHED [F12] — Click 'Reset E-Stop to Standby' in the hazard banner when safe.";
            }
        }

        var latchedEffects = _engine.ConsumeLatchedActiveEffects();
        var rawOutEffects = _liveFrame.ActiveEffects | latchedEffects;
        long nowTicks = Environment.TickCount64;
        long holdUntil = nowTicks + 320;
        uint displayedMask = (uint)rawOutEffects;
        for (int bit = 0; bit < _outputEffectHoldUntilTicks.Length; bit++)
        {
            uint bitMask = 1u << bit;
            if (((uint)TransientVisualHoldMask & bitMask) == 0)
                continue;
            if ((displayedMask & bitMask) != 0)
            {
                _outputEffectHoldUntilTicks[bit] = holdUntil;
            }
            else if (_outputEffectHoldUntilTicks[bit] > nowTicks)
            {
                displayedMask |= bitMask;
            }
        }

        var outEffects = (ActiveOutputEffects)displayedMask;
        _displayedOutputEffects = outEffects;
        var outDiff = outEffects ^ _prevOutputEffects;
        if (outDiff != ActiveOutputEffects.None)
        {
            _prevOutputEffects = outEffects;
            if ((outDiff & ActiveOutputEffects.MotionEngineRumble) != 0) OnPropertyChanged(nameof(IsMotionEngineLive));
            if ((outDiff & ActiveOutputEffects.MotionGunRecoil) != 0) OnPropertyChanged(nameof(IsMotionGunLive));
            if ((outDiff & ActiveOutputEffects.MotionMissileKick) != 0) OnPropertyChanged(nameof(IsMotionMissileLive));
            if ((outDiff & ActiveOutputEffects.MotionBoostKick) != 0) OnPropertyChanged(nameof(IsMotionBoostLive));
            if ((outDiff & ActiveOutputEffects.MotionBoostSustain) != 0) OnPropertyChanged(nameof(IsMotionBoostSustainLive));
            if ((outDiff & ActiveOutputEffects.MotionDriftSkidBuffet) != 0) OnPropertyChanged(nameof(IsMotionDriftSkidLive));
            if ((outDiff & ActiveOutputEffects.MotionHitImpact) != 0) OnPropertyChanged(nameof(IsMotionHitLive));

            if ((outDiff & ActiveOutputEffects.ButtKickerEngineHum) != 0) OnPropertyChanged(nameof(IsBkEngineHumLive));
            if ((outDiff & ActiveOutputEffects.ButtKickerGunShaker) != 0) OnPropertyChanged(nameof(IsBkGunLive));
            if ((outDiff & ActiveOutputEffects.ButtKickerMissileShaker) != 0) OnPropertyChanged(nameof(IsBkMissileLive));
            if ((outDiff & ActiveOutputEffects.ButtKickerBoostShaker) != 0) OnPropertyChanged(nameof(IsBkBoostLive));
            if ((outDiff & ActiveOutputEffects.ButtKickerBoostSustain) != 0) OnPropertyChanged(nameof(IsBkBoostSustainLive));
            if ((outDiff & ActiveOutputEffects.ButtKickerDriftSkid) != 0) OnPropertyChanged(nameof(IsBkDriftSkidLive));
            if ((outDiff & ActiveOutputEffects.ButtKickerHitImpact) != 0) OnPropertyChanged(nameof(IsBkHitLive));
            if ((outDiff & ActiveOutputEffects.ButtKickerEngineRpm) != 0) OnPropertyChanged(nameof(IsBkEngineRpmLive));
            if ((outDiff & ActiveOutputEffects.ButtKickerRoadRumble) != 0) OnPropertyChanged(nameof(IsBkRoadRumbleLive));
            if ((outDiff & ActiveOutputEffects.ButtKickerOffRoadCrash) != 0) OnPropertyChanged(nameof(IsBkOffRoadCrashLive));
        }

        // Update Section 3 live ButtKicker output summary badge (shows exact % + active channels or 0% SILENT)
        float bkPeak = System.Math.Max(
            System.Math.Max(_liveFrame.SuspVelFL, _liveFrame.SuspVelFR),
            System.Math.Max(_liveFrame.SuspVelRL, _liveFrame.SuspVelRR));
        int bkPct = (int)MathF.Round(System.Math.Clamp(bkPeak, 0f, 1f) * 100f);
        var bkTags = new List<string>(4);
        if ((outEffects & ActiveOutputEffects.ButtKickerEngineRpm) != 0) bkTags.Add("RPM");
        if ((outEffects & ActiveOutputEffects.ButtKickerRoadRumble) != 0) bkTags.Add("ROAD");
        if ((outEffects & ActiveOutputEffects.ButtKickerGunShaker) != 0) bkTags.Add(IsGroundVehicleGenre ? "SHIFT" : "GUN");
        if ((outEffects & ActiveOutputEffects.ButtKickerMissileShaker) != 0) bkTags.Add(IsGroundVehicleGenre ? "BRAKE" : "MISSILE");
        if ((outEffects & ActiveOutputEffects.ButtKickerBoostShaker) != 0) bkTags.Add(IsGroundVehicleGenre ? "TURBO" : "BOOST");
        if ((outEffects & ActiveOutputEffects.ButtKickerBoostSustain) != 0) bkTags.Add("SUSTAIN");
        if ((outEffects & ActiveOutputEffects.ButtKickerDriftSkid) != 0) bkTags.Add(IsGroundVehicleGenre ? "SKID" : "DRIFT");
        if ((outEffects & ActiveOutputEffects.ButtKickerOffRoadCrash) != 0) bkTags.Add("OFFRD/CRASH");
        if ((outEffects & ActiveOutputEffects.ButtKickerHitImpact) != 0) bkTags.Add("HIT");

        bool anyBkLive = bkTags.Count > 0 || bkPct > 0;
        string nextBkMix = anyBkLive
            ? (bkTags.Count > 0 ? $"LIVE {bkPct}% • {string.Join("+", bkTags)}" : $"LIVE {bkPct}%")
            : "0% SILENT";
        if (nextBkMix != _buttKickerLiveMixText)
        {
            _buttKickerLiveMixText = nextBkMix;
            OnPropertyChanged(nameof(ButtKickerLiveMixText));
        }
        if (anyBkLive != _isButtKickerAnyLive)
        {
            _isButtKickerAnyLive = anyBkLive;
            OnPropertyChanged(nameof(IsButtKickerAnyLive));
        }

        var stickEffects = _liveFfbCommand.ActiveEffects;
        var stickDiff = stickEffects ^ _prevStickEffects;
        if (stickDiff != ActiveStickFfbEffects.None)
        {
            _prevStickEffects = stickEffects;
            if ((stickDiff & ActiveStickFfbEffects.EngineHum) != 0) OnPropertyChanged(nameof(IsStickEngineLive));
            if ((stickDiff & ActiveStickFfbEffects.GunRecoil) != 0) OnPropertyChanged(nameof(IsStickGunLive));
            if ((stickDiff & ActiveStickFfbEffects.MissileKick) != 0) OnPropertyChanged(nameof(IsStickMissileLive));
            if ((stickDiff & ActiveStickFfbEffects.BoostRoar) != 0) OnPropertyChanged(nameof(IsStickBoostLive));
            if ((stickDiff & ActiveStickFfbEffects.BoostSustain) != 0) OnPropertyChanged(nameof(IsStickBoostSustainLive));
            if ((stickDiff & ActiveStickFfbEffects.DriftSkidBuffet) != 0) OnPropertyChanged(nameof(IsStickDriftSkidLive));
            if ((stickDiff & ActiveStickFfbEffects.HitImpact) != 0) OnPropertyChanged(nameof(IsStickHitLive));
            if ((stickDiff & ActiveStickFfbEffects.DynamicGLoad) != 0) OnPropertyChanged(nameof(IsStickGLoadLive));
        }

        return _engine.GetHistorySnapshot();
    }

    private void ToggleOutput()
    {
        if (_engine.OutputState == TelemetryOutputState.Transmitting)
        {
            _engine.BeginStopToFlat();
        }
        else if (_engine.OutputState == TelemetryOutputState.StoppingToFlat)
        {
            // Never abort an active park-to-flat sequence mid-leveling
            SaveBanner = "Rig is leveling to flat — wait for Standby before restarting.";
            return;
        }
        else
        {
            // ISO 13850: Start actuator must NEVER silently reset an active E-Stop
            if (_engine.IsEmergencyParked)
            {
                NotifyEmergencyParkUiState();
                SaveBanner = "SOFT E-STOP LATCHED — Click 'Reset E-Stop to Standby' in the hazard banner first.";
                return;
            }
            _engine.EngageOutput();
        }

        OnPropertyChanged(nameof(OutputEnabled));
        OnPropertyChanged(nameof(IsOutputTransmitting));
        OnPropertyChanged(nameof(IsOutputStopping));
        OnPropertyChanged(nameof(CanToggleOutput));
        OnPropertyChanged(nameof(IsSoftStartRamping));
        OnPropertyChanged(nameof(SoftStartProgressPct));
        OnPropertyChanged(nameof(OutputButtonText));
        OnPropertyChanged(nameof(SafetyGuardStateLevel));
        OnPropertyChanged(nameof(SafetyStatusText));
        OnPropertyChanged(nameof(OutputGatePillState));
        OnPropertyChanged(nameof(OutputGatePillText));
        OnPropertyChanged(nameof(OutputGateLiveReadout));
        OnPropertyChanged(nameof(OutputGateStateLevel));
        SaveConfig();
    }

    public void SetEmergencyStopHotkeyStatus(string label, bool registered, bool isFallback)
    {
        _emergencyStopHotkeyLabel = string.IsNullOrWhiteSpace(label) ? "F12" : label;
        OnPropertyChanged(nameof(EmergencyParkButtonText));
        if (isFallback || !registered)
        {
            SaveBanner = $"F12 hotkey shared — hardware F12 E-Stop + [{_emergencyStopHotkeyLabel}] active.";
        }
    }

    /// <summary>
    /// ISO 13850 latching Soft E-Stop handler (global hotkey, physical F12 polling, and UI E-STOP button).
    /// Strictly engages Soft E-Stop (never clears on frantic double-clicks; deliberate Reset banner click required).
    /// </summary>
    public void TriggerGlobalEmergencyStop()
    {
        bool wasAlreadyParked = _engine.IsEmergencyParked;
        _engine.TriggerEmergencyPark();
        _prevEmergencyParked = _engine.IsEmergencyParked;
        NotifyEmergencyParkUiState();
        if (!wasAlreadyParked && _engine.IsEmergencyParked && Config.VoiceAlertEmergencyStop)
        {
            _engine.SuppressAudioImpactForVoiceCue(1.5f);
            _voiceCuePlayer.PlayEmergencyStopCue(Config.Tuning.MotionHotkeyVoiceVolume);
        }
        SaveBanner = "SOFT E-STOP LATCHED [F12] — Click 'Reset E-Stop to Standby' in the hazard banner when safe.";
    }

    /// <summary>
    /// Deliberate ISO 13850 E-Stop reset button action (returns rig to safe Standby without starting motion).
    /// </summary>
    private void ResetEmergencyPark()
    {
        if (!_engine.IsEmergencyParked)
            return;

        _engine.ClearEmergencyPark();
        _prevEmergencyParked = _engine.IsEmergencyParked;
        NotifyEmergencyParkUiState();
        SaveBanner = "Soft E-Stop cleared — Motion Forge is in Safe Standby (Flat). Click START MOTION when ready.";
    }

    private void NotifyEmergencyParkUiState()
    {
        OnPropertyChanged(nameof(IsEmergencyParked));
        OnPropertyChanged(nameof(CanToggleOutput));
        OnPropertyChanged(nameof(OutputButtonText));
        OnPropertyChanged(nameof(EmergencyParkButtonText));
        OnPropertyChanged(nameof(SafetyGuardStateLevel));
        OnPropertyChanged(nameof(SafetyStatusText));
        OnPropertyChanged(nameof(OutputGatePillState));
        OnPropertyChanged(nameof(OutputGatePillText));
        OnPropertyChanged(nameof(OutputGateLiveReadout));
        OnPropertyChanged(nameof(OutputGateStateLevel));
    }

    private string GetActiveTuningProfileKey() =>
        string.IsNullOrWhiteSpace(_activeTuningProfileKey)
            ? _selectedGameProfile.Id
            : _activeTuningProfileKey;

    private string GetActiveTuningProfileDisplayName()
    {
        string key = GetActiveTuningProfileKey();
        if (AppConfig.TryParseMameRomProfileKey(key, out string romFamily))
        {
            if (_mameSource.IsHookConnected &&
                string.Equals(_mameSource.ActiveRomFamily, romFamily, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(_mameSource.ActiveVehicleName) &&
                !string.Equals(_mameSource.ActiveVehicleName, "None", StringComparison.OrdinalIgnoreCase))
            {
                return _mameSource.ActiveVehicleName;
            }
            return MameRomCatalog.Resolve(romFamily).DisplayName;
        }
        return _selectedGameProfile.DisplayName;
    }

    private void ApplyAutoDetectedRunningGame(string? runningGameId)
    {
        if (!Config.AutoSwitchRunningGame)
            return;

        if (runningGameId == null)
        {
            _lastAutoDetectedGameId = null;
            return;
        }

        if (!string.Equals(runningGameId, _lastAutoDetectedGameId, StringComparison.OrdinalIgnoreCase))
        {
            _lastAutoDetectedGameId = runningGameId;
            bool alreadyInMatchingMameProfile = AppConfig.IsMameGameId(runningGameId) && AppConfig.IsMameGameId(_selectedGameProfile.Id);
            if (!alreadyInMatchingMameProfile &&
                !string.Equals(_selectedGameProfile.Id, runningGameId, StringComparison.OrdinalIgnoreCase))
            {
                bool resolvedViaMameHook = AppConfig.IsMameGameId(runningGameId) && _mameSource.IsHookConnected;
                GameProfile targetProfile = resolvedViaMameHook
                    ? ResolveOrRegisterMameProfile(_mameSource.ActiveRomName, _mameSource.ActiveParentRom, _mameSource.ActiveGameName, _mameSource.ActiveRomGenre)
                    : GameProfileCatalog.GetById(runningGameId, _gameProfiles);

                if (resolvedViaMameHook)
                    _lastAutoSelectedMameProfileId = targetProfile.Id;

                SelectedGameProfile = targetProfile;
                NotifyAutoProfileSwitched(
                    _selectedGameProfile,
                    isMameDetection: resolvedViaMameHook,
                    mameRomName: resolvedViaMameHook ? _mameSource.ActiveRomName : null);
                SaveBanner = $"Auto-detected running game: {_selectedGameProfile.DisplayName} (motion safely stopped)";
            }
        }
    }

    private void SaveConfig()
    {
        string tuningKey = GetActiveTuningProfileKey();
        string tuningName = GetActiveTuningProfileDisplayName();
        Config.CaptureGlobalTactileHardwareFromTuning();
        Config.SaveActiveGameHotasProfile(_selectedGameProfile.Id);
        Config.SaveActiveControllersProfile(_selectedGameProfile.Id);
        Config.SaveActiveGameTuningProfile(tuningKey, tuningName);
        Config.Save(_configPath);
        PerShipAutosaveStatus = $"Saved for {_selectedGameProfile.DisplayName} at {DateTime.Now:HH:mm:ss}";
        TuningAutosaveStatus = AppConfig.TryParseMameRomProfileKey(tuningKey, out _)
            ? $"Per-ROM Tuning Active: {tuningName} ({tuningKey}) — Saved {DateTime.Now:HH:mm:ss}"
            : $"Saved tuning for {tuningName} at {DateTime.Now:HH:mm:ss}";
        SaveBanner = $"Saved at {DateTime.Now:HH:mm:ss}";
    }

    private void ScheduleDebouncedAutosave()
    {
        _autosaveDirty = true;
        _autosaveDeadlineUtc = DateTime.UtcNow.AddMilliseconds(500);
    }

    private void FlushAutosaveNow()
    {
        _autosaveDirty = false;
        _autosaveDeadlineUtc = DateTime.MaxValue;
        string tuningKey = GetActiveTuningProfileKey();
        string tuningName = GetActiveTuningProfileDisplayName();
        Config.CaptureGlobalTactileHardwareFromTuning();
        Config.SaveActiveGameHotasProfile(_selectedGameProfile.Id);
        Config.SaveActiveControllersProfile(_selectedGameProfile.Id);
        Config.SaveActiveGameTuningProfile(tuningKey, tuningName);
        Config.Save(_configPath);
        PerShipAutosaveStatus = $"Auto-saved for {_selectedGameProfile.DisplayName} at {DateTime.Now:HH:mm:ss}";
        TuningAutosaveStatus = AppConfig.TryParseMameRomProfileKey(tuningKey, out _)
            ? $"Per-ROM Tuning Active: {tuningName} ({tuningKey}) — Auto-saved {DateTime.Now:HH:mm:ss}"
            : $"Auto-saved tuning for {tuningName} at {DateTime.Now:HH:mm:ss}";
    }

    private static double ToCenterBar(float val, float maxAbs) =>
        System.Math.Clamp(50.0 + (val / maxAbs) * 50.0, 0.0, 100.0);

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void OnEngineManualMotionToggled(bool activated)
    {
        if (!Config.Tuning.MotionHotkeyVoiceEnabled)
            return;
        _voiceCuePlayer.PlayMotionStateCue(activated, Config.Tuning.MotionHotkeyVoiceVolume);
    }

    private void PreviewVoiceCue(bool activated)
    {
        _engine.SuppressAudioImpactForVoiceCue(2.2f);
        _voiceCuePlayer.PlayMotionStateCue(activated, Config.Tuning.MotionHotkeyVoiceVolume);
    }

    public void Dispose()
    {
        _engine.ManualMotionToggled -= OnEngineManualMotionToggled;
        Config.Hotas.PropertyChanged -= OnHotasPropertyChanged;
        Config.Controllers.PropertyChanged -= OnControllersPropertyChanged;
        Config.Tuning.PropertyChanged -= OnTuningPropertyChanged;
        Config.StickFfb.PropertyChanged -= OnStickFfbPropertyChanged;
        Config.Impact.PropertyChanged -= OnImpactPropertyChanged;
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _voiceCuePlayer.Dispose();
        _audioImpactMonitor.Dispose();
        _screenImpactCapture.Dispose();
        Config.CaptureGlobalTactileHardwareFromTuning();
        Config.SaveActiveGameHotasProfile(_selectedGameProfile.Id);
        Config.SaveActiveControllersProfile(_selectedGameProfile.Id);
        Config.SaveActiveGameTuningProfile(GetActiveTuningProfileKey(), GetActiveTuningProfileDisplayName());
        Config.Save(_configPath);
        _engine.Dispose();
        _inputReader.Dispose();
        SquadronsTelemetry.Core.Diagnostics.AppDiagnosticsLogger.Info("APP", "MainViewModel disposed cleanly.");
    }
}
