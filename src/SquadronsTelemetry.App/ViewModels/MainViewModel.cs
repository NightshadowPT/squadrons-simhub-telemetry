using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Impact;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Protocol;
using SquadronsTelemetry.Core.Sources;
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

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly string _configPath;
    private readonly TelemetryEngine _engine;
    private readonly SquadronsMemorySource _memorySource;
    private readonly FlightModelTelemetrySource _flightModelSource;
    private readonly SimulatorTelemetrySource _simSource;
    private readonly MameTcpBridgeSource _mameSource;
    private readonly ExternalHookUdpSource _externalUdpSource;
    private readonly WindowsInputReader _inputReader;
    private readonly DirectInputFfbService _stickFfbService;
    private readonly WasapiAudioImpactMonitor _audioImpactMonitor;
    private readonly ScreenImpactCaptureService _screenImpactCapture;
    private readonly MatrixMemoryScanner _scanner = new();

    private CancellationTokenSource? _scanCts;
    private List<MatrixCandidate> _rawCandidates = new();
    private GameProfile _selectedGameProfile;
    private GameConnectionOption _selectedConnectionOption;
    private bool _isTestRigMode;
    private int _selectedTabIndex;
    private DateTime? _lastSimHubSyncUtc;
    private DateTime _lastHealthCheckUtc = DateTime.MinValue;
    private DateTime _lastGameDetectUtc = DateTime.MinValue;
    private string? _lastAutoDetectedGameId;
    private SimHubHealthReport _simHubHealth;
    private bool _suppressHotasAutosave;
    private bool _autosaveDirty;
    private DateTime _autosaveDeadlineUtc = DateTime.MaxValue;
    private string _perShipAutosaveStatus = "Auto-Save Per Ship: Active";

    private enum ActionBindSlot { None = 0, PrimaryFire = 1, Boost = 2, Drift = 3, AuxFire = 4, ThrottleAxis = 5 }
    private ActionBindSlot _listeningBindSlot = ActionBindSlot.None;
    private DateTime _bindListenExpiresUtc = DateTime.MinValue;
    private WindowsInputReader.ButtonCaptureBaseline? _bindBaseline;

    public MainViewModel()
    {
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

        // Resolve saved game profile, restore its last ship & per-ship joystick profile
        _selectedGameProfile = GameProfileCatalog.GetById(Config.ActiveGameId);
        Config.ActiveGameId = _selectedGameProfile.Id;
        RefreshVehiclePresetsForProfile(_selectedGameProfile, preserveExistingIfValid: true);

        TelemetrySourceMode initialGameMode = ResolveModeForGame(_selectedGameProfile);
        _selectedConnectionOption = _selectedGameProfile.GetOptionOrDefault(initialGameMode);
        _isTestRigMode = Config.ActiveSource == TelemetrySourceMode.TestSimulator;
        Config.ActiveSource = _isTestRigMode ? TelemetrySourceMode.TestSimulator : _selectedConnectionOption.Mode;

        _inputReader = new WindowsInputReader();
        _stickFfbService = new DirectInputFfbService();
        _memorySource = new SquadronsMemorySource(() => Config.MemoryProfile, () => Config.Tuning, () => _selectedGameProfile);
        _flightModelSource = new FlightModelTelemetrySource(_inputReader, () => Config.Hotas, () => _selectedGameProfile);
        _simSource = new SimulatorTelemetrySource();
        _mameSource = new MameTcpBridgeSource(() => Config.Hooks);
        _externalUdpSource = new ExternalHookUdpSource(() => Config.Hooks, () => _selectedGameProfile);

        // Match default test maneuver to the loaded game genre
        if (_selectedGameProfile.Genre == GameGenre.ArcadeRacing)
            _simSource.ActiveManeuver = SimulatorManeuver.ArcadeCircuit;

        _engine = new TelemetryEngine(Config, IsSelectedGameFocusedCached, _stickFfbService);
        _engine.RegisterSource(_memorySource);
        _engine.RegisterSource(_flightModelSource);
        _engine.RegisterSource(_simSource);
        _engine.RegisterSource(_mameSource);
        _engine.RegisterSource(_externalUdpSource);

        // Hybrid Impact Detection capture services (WASAPI Audio Loopback + 25 Hz Screen Edge & Shield Bar)
        _audioImpactMonitor = new WasapiAudioImpactMonitor(_engine.ImpactDetector.Audio);
        _screenImpactCapture = new ScreenImpactCaptureService(
            _engine.ImpactDetector.Screen,
            shouldCapture: () => Config.Impact.UsesScreen && (!Config.Impact.RequireGameFocus || IsSelectedGameFocusedCached() || SelectedTabIndex == 2),
            getShieldRegion: GetActiveGameShieldRegion);

        // Commands
        ToggleOutputCommand = new RelayCommand(ToggleOutput);
        EmergencyParkCommand = new RelayCommand(ToggleEmergencyPark);
        ToggleTestRigModeCommand = new RelayCommand(() => IsTestRigMode = !IsTestRigMode);
        OpenSimHubTabCommand = new RelayCommand(() => SelectedTabIndex = 3);
        OpenGameSetupTabCommand = new RelayCommand(() => SelectedTabIndex = 1);
        RestoreSafeDefaultsCommand = new RelayCommand(RestoreSafeDefaults);
        SaveConfigCommand = new RelayCommand(SaveConfig);
        SyncSimHubCommand = new RelayCommand(async () => await SyncSimHubAsync(), () => !IsBusy);
        RecheckSimHubCommand = new RelayCommand(RefreshSimHubHealthCheck);
        ReloadSimDefCommand = new RelayCommand(ReloadSimDef);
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
        TestHitImpactCommand = new RelayCommand(TestHitImpact);
        StartBindBtnCommand = new RelayCommand(StartBindSlot);
        ClearBindBtnCommand = new RelayCommand(ClearBindSlot);
        StartBindThrottleCommand = new RelayCommand(StartBindThrottleAxis);
        ClearBindThrottleCommand = new RelayCommand(ClearBindThrottleAxis);
        CancelBindListenCommand = new RelayCommand(() => CancelBindListen("Binding canceled."));
        ResetCurrentShipHotasCommand = new RelayCommand(ResetCurrentShipHotas);
        ResetFlightAttitudeCommand = new RelayCommand(() => _flightModelSource.ResetFlightState());
        InstallMamePluginCommand = new RelayCommand(InstallMamePlugin);
        OpenHooksFolderCommand = new RelayCommand(OpenHooksFolder);

        _simHubHealth = SimHubInstallerService.InspectSimHubInstallation(Config.SimHub, _lastSimHubSyncUtc);
        PopulateHealthChecks(_simHubHealth);

        // Auto-save whenever any per-ship joystick, MOZA AB9 FFB, or Hybrid Impact setting changes!
        Config.Hotas.PropertyChanged += OnHotasPropertyChanged;
        Config.StickFfb.PropertyChanged += OnStickFfbPropertyChanged;
        Config.Impact.PropertyChanged += OnImpactPropertyChanged;

        RefreshInputDevices();
        RefreshFfbDevices();
        _audioImpactMonitor.SyncEnabled(Config.Impact.UsesAudio);
        _engine.Start();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AppConfig Config { get; }
    public TelemetryEngine Engine => _engine;

    public string AppVersionText { get; } = FormatAssemblyVersion();
    public string WindowTitleText => $"Motion Forge {AppVersionText} — Peripherals to Motion Translation Engine";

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
        return v != null ? $"v{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "v2.16.0-alpha.1";
    }

    public void AttachWindowHandle(IntPtr hwnd)
    {
        _inputReader.SetWindowHandle(hwnd);
        _stickFfbService.SetWindowHandle(hwnd);
        RefreshInputDevices();
        RefreshFfbDevices();
    }

    public string PerShipAutosaveStatus
    {
        get => _perShipAutosaveStatus;
        private set { _perShipAutosaveStatus = value; OnPropertyChanged(); }
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (_selectedTabIndex != value)
            {
                if (IsListeningForBind)
                    CancelBindListen();
                _selectedTabIndex = value;
                OnPropertyChanged();
                if (value == 3)
                    RefreshSimHubHealthCheck();
            }
        }
    }

    // ── Game Selection (1:1 Tied to Game's Valid Hook) ───────────────────────
    public IReadOnlyList<GameProfile> GameProfiles => GameProfileCatalog.Profiles;

    public GameProfile SelectedGameProfile
    {
        get => _selectedGameProfile;
        set
        {
            if (value == null || _selectedGameProfile.Id == value.Id)
                return;

            // Save outgoing game's active ship joystick profile before switching games
            Config.SaveActiveShipHotasProfile(_selectedGameProfile.Id);

            _selectedGameProfile = value;
            Config.ActiveGameId = value.Id;

            // Update vehicle presets & restore last-flown ship + per-ship joystick profile for this game
            RefreshVehiclePresetsForProfile(value, preserveExistingIfValid: false);

            // Populate memory profile defaults for this game
            Config.MemoryProfile.Name = value.DisplayName;
            Config.MemoryProfile.ProcessName = value.ProcessNames.FirstOrDefault() ?? "starwarssquadrons";
            Config.MemoryProfile.BaseOffsetHex = value.DefaultBaseOffsetHex;
            Config.MemoryProfile.PointerOffsetsHex = value.DefaultPointerOffsetsHex;
            Config.MemoryProfile.SwapFrostbiteXZAxes = value.SwapXZAxes;
            Config.MemoryProfile.MatrixLayout = TransformMatrixLayout.Auto;
            Config.MemoryProfile.DirectMatrixAddressHex = string.Empty;
            _memorySource.ForceReResolve();

            // Apply genre-appropriate safety limits (e.g., disable 360° roll folding for arcade cars)
            Config.Tuning.UseSpaceRollFolding = value.UseSpaceRollFolding;
            Config.Tuning.MaxPitchAngleDeg = value.DefaultMaxPitchDeg;
            Config.Tuning.MaxRollAngleDeg = value.DefaultMaxRollDeg;
            Config.Tuning.MaxGForceClamp = value.DefaultMaxGClamp;

            // 1:1 tie: automatically activate this game's primary/saved hook!
            TelemetrySourceMode gameMode = ResolveModeForGame(value);
            _selectedConnectionOption = value.GetOptionOrDefault(gameMode);

            if (!_isTestRigMode)
                _engine.SetActiveSource(_selectedConnectionOption.Mode);

            // Keep Test Rig maneuver aligned to the new game's genre (smooth cosine crossfade)
            if (value.Genre == GameGenre.ArcadeRacing &&
                ActiveManeuver is not (SimulatorManeuver.ArcadeCircuit or SimulatorManeuver.HighSpeedSkid or SimulatorManeuver.OffRoadRumble or SimulatorManeuver.ManualSliders))
            {
                ActiveManeuver = SimulatorManeuver.ArcadeCircuit;
            }
            else if (value.Genre != GameGenre.ArcadeRacing &&
                     ActiveManeuver is (SimulatorManeuver.ArcadeCircuit or SimulatorManeuver.HighSpeedSkid or SimulatorManeuver.OffRoadRumble))
            {
                ActiveManeuver = SimulatorManeuver.DogfightOrbit;
            }

            _flightModelSource.ResetFlightState();
            _engine.ImpactDetector.Screen.ResetShieldTracker();
            FlushAutosaveNow();

            OnPropertyChanged();
            OnPropertyChanged(nameof(GameConnectionOptions));
            OnPropertyChanged(nameof(SelectedConnectionOption));
            OnPropertyChanged(nameof(ImpactShieldRegionSummary));
            NotifyContextAwarePanelsAndLabels();
            OnPropertyChanged(nameof(Config));
            SaveBanner = $"Active Game: {value.DisplayName} → {_selectedConnectionOption.DisplayName}";
        }
    }

    public IReadOnlyList<GameConnectionOption> GameConnectionOptions => _selectedGameProfile.ConnectionOptions;

    public GameConnectionOption SelectedConnectionOption
    {
        get => _selectedConnectionOption;
        set
        {
            if (value == null || _selectedConnectionOption.Mode == value.Mode)
                return;

            _selectedConnectionOption = value;
            Config.PerGameConnectionModes[_selectedGameProfile.Id] = value.Mode;

            // Picking a hook method applies it directly (exiting Test Rig Mode if active)
            if (_isTestRigMode)
            {
                _isTestRigMode = false;
                OnPropertyChanged(nameof(IsTestRigMode));
                OnPropertyChanged(nameof(TestRigButtonText));
                OnPropertyChanged(nameof(IsManualSimMode));
            }

            _engine.SetActiveSource(value.Mode);
            OnPropertyChanged();
            NotifyContextAwarePanelsAndLabels();
            SaveBanner = $"Connection method: {value.DisplayName}";
        }
    }

    // ── Dedicated Top-Bar Test Rig Mode Toggle ────────────────────────────────
    public bool IsTestRigMode
    {
        get => _isTestRigMode;
        set
        {
            if (_isTestRigMode == value)
                return;

            _isTestRigMode = value;
            if (_isTestRigMode)
            {
                if (_selectedGameProfile.Genre == GameGenre.ArcadeRacing &&
                    ActiveManeuver is not (SimulatorManeuver.ArcadeCircuit or SimulatorManeuver.HighSpeedSkid or SimulatorManeuver.OffRoadRumble or SimulatorManeuver.ManualSliders))
                {
                    _simSource.ActiveManeuver = SimulatorManeuver.ArcadeCircuit;
                    OnPropertyChanged(nameof(ActiveManeuver));
                }
                _simSource.ResetToFlat();
                _engine.SetActiveSource(TelemetrySourceMode.TestSimulator);
                SaveBanner = "Test Rig Mode ON — safely testing motion maneuvers from flat";
            }
            else
            {
                _engine.SetActiveSource(_selectedConnectionOption.Mode);
                SaveBanner = $"Test Rig Mode OFF — connected to {_selectedConnectionOption.DisplayName}";
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(TestRigButtonText));
            OnPropertyChanged(nameof(ActiveConnectionSummary));
            OnPropertyChanged(nameof(IsManualSimMode));
        }
    }

    public string TestRigButtonText => IsTestRigMode ? "TEST RIG: ON" : "TEST RIG MODE";
    public bool IsManualSimMode => IsTestRigMode && ActiveManeuver == SimulatorManeuver.ManualSliders;

    public string ActiveConnectionSummary => IsTestRigMode
        ? $"TEST RIG MODE ({ActiveManeuver}) — click 'TEST RIG: ON' to return to {_selectedGameProfile.DisplayName}"
        : $"{_selectedGameProfile.GenreDisplayName}  •  {_selectedConnectionOption.DisplayName}";

    // ── Context-Aware Tab 2 Panel Visibility (ONLY show active game's hook!) ─
    public bool ShowMameHookPanel =>
        _selectedGameProfile.Id == "mame_arcade_racing" &&
        _selectedConnectionOption.Mode == TelemetrySourceMode.MameTcpHook;

    public bool ShowAceCombatHookPanel =>
        (_selectedGameProfile.Id == "ace_combat_7" || _selectedGameProfile.Id == "ace_combat_8") &&
        _selectedConnectionOption.Mode == TelemetrySourceMode.ExternalHookUdp;

    public bool ShowWingCommanderSagaPanel =>
        _selectedGameProfile.Id == "wing_commander" &&
        _selectedConnectionOption.Mode == TelemetrySourceMode.ExternalHookUdp;

    public bool ShowMemoryReaderPanel =>
        _selectedConnectionOption.Mode == TelemetrySourceMode.MemoryReader;

    public bool ShowControllerPhysicsPanel =>
        _selectedConnectionOption.Mode == TelemetrySourceMode.ControllerPhysics;

    public bool ShowFlightAxes => _selectedGameProfile.Genre != GameGenre.ArcadeRacing;
    public bool ShowBrakeAxis => _selectedGameProfile.Genre != GameGenre.SpaceFlight;

    public string AceCombatHookHeader => _selectedGameProfile.Id == "ace_combat_8"
        ? "ACE COMBAT 8: WINGS OF THEVE — UE5 DIRECT TELEMETRY HOOK"
        : "ACE COMBAT 7: SKIES UNKNOWN — UE4SS DIRECT TELEMETRY HOOK";

    public string AceCombatHookSteps => _selectedGameProfile.Id == "ace_combat_8"
        ? "1. Install UE4SS (UE5 build) into <Steam>\\steamapps\\common\\ACE COMBAT 8\\Game\\Binaries\\Win64\\\n" +
          "2. Click 'Open Hooks Folder' below, copy hooks\\unreal\\ac8_telemetry_hook.lua into ue4ss\\Mods\\SimHubTelemetry\\Scripts\\main.lua\n" +
          "3. Create an empty enabled.txt file inside ue4ss\\Mods\\SimHubTelemetry\\ and launch Ace Combat 8 (single-player)."
        : "1. Install UE4SS into <Steam>\\steamapps\\common\\ACE COMBAT 7\\Game\\Binaries\\Win64\\\n" +
          "2. Click 'Open Hooks Folder' below, copy hooks\\unreal\\ac7_telemetry_hook.lua into ue4ss\\Mods\\SimHubTelemetry\\Scripts\\main.lua\n" +
          "3. Create an empty enabled.txt file inside ue4ss\\Mods\\SimHubTelemetry\\ and launch Ace Combat 7.";

    // ── Vehicle Presets & Controller Axis Labels ──────────────────────────────
    public ObservableCollection<string> VehiclePresetNames { get; } = new();

    public string SelectedVehiclePresetName
    {
        get => Config.Hotas.ShipPresetName;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || Config.Hotas.ShipPresetName == value)
                return;

            _suppressHotasAutosave = true;
            bool restored;
            try
            {
                restored = Config.SwitchShipHotasProfile(
                    _selectedGameProfile.Id,
                    value,
                    saveOutgoing: true,
                    defaultInvertPitch: _selectedGameProfile.DefaultInvertPitch,
                    defaultInvertRoll: _selectedGameProfile.DefaultInvertRoll);
            }
            finally
            {
                _suppressHotasAutosave = false;
            }

            FlushAutosaveNow();
            PerShipAutosaveStatus = restored
                ? $"Loaded saved joystick profile for {value}"
                : $"Auto-saving joystick profile for {value}";
            SaveBanner = PerShipAutosaveStatus;
            if (IsListeningForBind)
                CancelBindListen();
            OnPropertyChanged();
            OnPropertyChanged(nameof(Config));
            NotifyActionBindingDisplayProperties();
        }
    }

    public Array SimulatorManeuvers { get; } = Enum.GetValues(typeof(SimulatorManeuver));
    public Array MatrixLayouts { get; } = Enum.GetValues(typeof(TransformMatrixLayout));
    public string[] AxisSlotNames { get; } = ["Axis 0 (X)", "Axis 1 (Y)", "Axis 2 (Z / Throttle)", "Axis 3 (Rz / Twist)", "Axis 4 (U / Brake)", "Axis 5 (V)"];

    public ObservableCollection<string> DetectedDevices { get; } = new();
    public ObservableCollection<string> DetectedFfbDevices { get; } = new();
    public ObservableCollection<MatrixCandidate> ScannerCandidates { get; } = new();
    public ObservableCollection<SimHubHealthCheckItem> SimHubHealthChecks { get; } = new();

    private StickFfbCommand _liveFfbCommand = StickFfbCommand.Zero;
    private ImpactTelemetryState _liveImpactState;
    public bool IsStickFfbConnected => _stickFfbService.IsConnected;
    public string StickFfbStatusText => _stickFfbService.StatusText;
    public string StickFfbCueSummary => string.IsNullOrWhiteSpace(_liveFfbCommand.ActiveCueSummary) ? "IDLE" : _liveFfbCommand.ActiveCueSummary;
    public double StickFfbIntensityPct => System.Math.Clamp(_liveFfbCommand.VisualIntensity * 100.0, 0.0, 100.0);

    public Array ImpactDetectionModes { get; } = Enum.GetValues(typeof(ImpactDetectionMode));
    public bool IsHitImpactActive => _liveFrame.HitImpactIntensity > 0.08f || _liveImpactState.HitEnvelope01 > 0.08f;
    public double ImpactAudioPct => _liveImpactState.AudioTransientPct;
    public double ImpactScreenFlashPct => _liveImpactState.ScreenFlashPct;
    public double ImpactShieldFillPct => _liveImpactState.HasShieldBar ? _liveImpactState.ShieldFillPct : 0.0;
    public bool IsImpactSelfFireSuppressed => _liveImpactState.IsSelfFireSuppressed;
    public string ImpactAudioStatusText => _audioImpactMonitor.StatusText;
    public string ImpactScreenStatusText => _screenImpactCapture.StatusText;
    public string ImpactLastHitReason => string.IsNullOrWhiteSpace(_liveImpactState.LastHitReason)
        ? "Monitoring — no impacts yet"
        : _liveImpactState.LastHitReason;
    public string ImpactShieldRegionSummary => GetActiveGameShieldRegion() is { IsValid: true } r
        ? $"Locked ({r.Left * 100f:F0}%, {r.Top * 100f:F0}% — {r.Width * 100f:F0}%×{r.Height * 100f:F0}%)  |  Fill: {(_liveImpactState.HasShieldBar ? $"{_liveImpactState.ShieldFillPct:F0}%" : "Waiting...")}"
        : "Not Set (Using Automatic 4-Edge Damage Flash)";

    private string _globalHotkeyLabel = "F9";
    public string GlobalHotkeyLabel => _globalHotkeyLabel;
    public string AutoDetectButtonText => IsScanning
        ? "CANCEL AUTO-DETECT"
        : $"AUTO-DETECT SHIP (HANDS-FREE) [{_globalHotkeyLabel}]";

    public void SetGlobalHotkeyLabel(string label)
    {
        _globalHotkeyLabel = string.IsNullOrWhiteSpace(label) ? "F9" : label;
        OnPropertyChanged(nameof(GlobalHotkeyLabel));
        OnPropertyChanged(nameof(AutoDetectButtonText));
    }

    public void TriggerGlobalAutoDetect()
    {
        if (IsScanning)
            return;

        // If the selected game supports Direct Memory Reader (e.g., Rebel Galaxy Outlaw / Squadrons), switch to it automatically!
        var memOpt = _selectedGameProfile.ConnectionOptions.FirstOrDefault(o => o.Mode == TelemetrySourceMode.MemoryReader);
        if (memOpt != null)
            SelectedConnectionOption = memOpt;

        _ = AutoDetectShipAsync();
    }

    // ── Commands ──────────────────────────────────────────────────────────────
    public RelayCommand ToggleOutputCommand { get; }
    public RelayCommand EmergencyParkCommand { get; }
    public RelayCommand ToggleTestRigModeCommand { get; }
    public RelayCommand OpenSimHubTabCommand { get; }
    public RelayCommand OpenGameSetupTabCommand { get; }
    public RelayCommand RestoreSafeDefaultsCommand { get; }
    public RelayCommand SaveConfigCommand { get; }
    public RelayCommand SyncSimHubCommand { get; }
    public RelayCommand RecheckSimHubCommand { get; }
    public RelayCommand ReloadSimDefCommand { get; }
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
    public RelayCommand TestHitImpactCommand { get; }
    public RelayCommand StartBindBtnCommand { get; }
    public RelayCommand ClearBindBtnCommand { get; }
    public RelayCommand StartBindThrottleCommand { get; }
    public RelayCommand ClearBindThrottleCommand { get; }
    public RelayCommand CancelBindListenCommand { get; }
    public RelayCommand ResetCurrentShipHotasCommand { get; }
    public RelayCommand ResetFlightAttitudeCommand { get; }
    public RelayCommand InstallMamePluginCommand { get; }
    public RelayCommand OpenHooksFolderCommand { get; }

    // ── 1-Click Listen-to-Bind Action Button & Throttle Axis State ───────────
    public bool IsListeningForBind => _listeningBindSlot != ActionBindSlot.None;
    public bool IsListeningBtn1 => _listeningBindSlot == ActionBindSlot.PrimaryFire;
    public bool IsListeningBtn2 => _listeningBindSlot == ActionBindSlot.Boost;
    public bool IsListeningBtn3 => _listeningBindSlot == ActionBindSlot.Drift;
    public bool IsListeningBtn4 => _listeningBindSlot == ActionBindSlot.AuxFire;
    public bool IsListeningThrottle => _listeningBindSlot == ActionBindSlot.ThrottleAxis;

    public string ThrottleBindButtonText => IsListeningThrottle
        ? "MOVE THROTTLE..."
        : HotasBindingSettings.FormatThrottleBindingDisplay(Config.Hotas.ThrottleDeviceName, Config.Hotas.ThrottleDirectInputAxisIndex);

    public string Btn1BindingDisplay => IsListeningBtn1
        ? "PRESS BTN / KEY..."
        : HotasBindingSettings.FormatBindingDisplay(Config.Hotas.PrimaryFireButton, Config.Hotas.PrimaryFireKeyVk, Config.Hotas.PrimaryFireJoystickIndex, Config.Hotas.JoystickIndex, Config.Hotas.PrimaryFireDeviceName);
    public string Btn2BindingDisplay => IsListeningBtn2
        ? "PRESS BTN / KEY..."
        : HotasBindingSettings.FormatBindingDisplay(Config.Hotas.BoostButton, Config.Hotas.BoostKeyVk, Config.Hotas.BoostJoystickIndex, Config.Hotas.JoystickIndex, Config.Hotas.BoostDeviceName);
    public string Btn3BindingDisplay => IsListeningBtn3
        ? "PRESS BTN / KEY..."
        : HotasBindingSettings.FormatBindingDisplay(Config.Hotas.DriftButton, Config.Hotas.DriftKeyVk, Config.Hotas.DriftJoystickIndex, Config.Hotas.JoystickIndex, Config.Hotas.DriftDeviceName);
    public string Btn4BindingDisplay => IsListeningBtn4
        ? "PRESS BTN / KEY..."
        : HotasBindingSettings.FormatBindingDisplay(Config.Hotas.AuxFireButton, Config.Hotas.AuxFireKeyVk, Config.Hotas.AuxFireJoystickIndex, Config.Hotas.JoystickIndex, Config.Hotas.AuxFireDeviceName);

    public string BindListenHintText => IsListeningThrottle
        ? "Listening for Throttle Axis — slide your VKB STECS / USB throttle lever forward or back (Esc cancels)..."
        : (IsListeningForBind
            ? $"Listening for {GetBindSlotDisplayName(_listeningBindSlot)} — press ANY button/hat on ANY USB stick/throttle (AB9, VKB STECS, etc.) or keyboard key (Esc cancels)..."
            : "Click any action button below (or Detect Throttle above), then press a button/lever on ANY USB controller (AB9, VKB STECS, etc.) or keyboard key (auto-saves per ship).");

    // ── Genre-Aware Dynamic Labels ────────────────────────────────────────────
    public bool IsRacingGenre => _liveFrame.Genre == GameGenre.ArcadeRacing || _selectedGameProfile.Genre == GameGenre.ArcadeRacing;
    public string BoostOrNitroLabel => IsRacingGenre ? "NITRO / TURBO" : (_selectedGameProfile.Genre == GameGenre.CombatJet ? "AFTERBURNER" : "BOOST");
    public string DriftOrSkidLabel => IsRacingGenre ? "TIRE SKID" : "DRIFT";
    public string WeaponOrOffRoadLabel => IsRacingGenre ? "OFF-ROAD" : "GUNS";
    public string MissileOrShiftLabel => IsRacingGenre ? "ABS / SLIP" : "MISSILES";
    public string BoostBarLabel => IsRacingGenre ? "SKID / SLIP" : "BOOST CAP";
    public string VehiclePresetLabel => IsRacingGenre
        ? "Car / Bike Preset (sends VehicleId to SimHub):"
        : (_selectedGameProfile.Genre == GameGenre.CombatJet ? "Fighter Jet Preset (sends VehicleId to SimHub):" : "Starfighter Preset (sends VehicleId to SimHub):");

    public string RollOrSteerAxisLabel => IsRacingGenre ? "Steering Wheel Axis Slot" : "Roll Axis Slot";
    public string RollOrSteerInvertLabel => IsRacingGenre ? "Invert Steering" : "Invert Roll";
    public string ThrottleOrGasAxisLabel => IsRacingGenre ? "Gas Pedal Axis Slot" : "Throttle Axis Slot";
    public string ThrottleOrGasInvertLabel => IsRacingGenre ? "Invert Gas Pedal" : "Invert Throttle";
    public string BrakeOrAirbrakeLabel => IsRacingGenre ? "Brake Pedal Axis Slot" : "Airbrake Axis Slot";
    public string Btn1Label => IsRacingGenre ? "Shift Up Btn" : "Primary Fire Btn";
    public string Btn2Label => IsRacingGenre ? "Nitro / Turbo Btn" : "Boost / AB Btn";
    public string Btn3Label => IsRacingGenre ? "High Gear / Skid" : "Drift Btn";
    public string Btn4Label => IsRacingGenre ? "Shift Down Btn" : "Missiles / Fire 2";

    public string ShakerFLLabel => IsRacingGenre ? "FL ROAD / SKID (SUSP FL)" : "FL CANNON / MISSILE (SUSP FL)";
    public string ShakerFRLabel => IsRacingGenre ? "FR ROAD / SKID (SUSP FR)" : "FR CANNON / MISSILE (SUSP FR)";
    public string ShakerRLLabel => IsRacingGenre ? "RL BUTTKICKER (SUSP RL)" : "RL THRUSTER / HUM (SUSP RL)";
    public string ShakerRRLabel => IsRacingGenre ? "RR BUTTKICKER (SUSP RR)" : "RR THRUSTER / HUM (SUSP RR)";

    // ── Simulator Controls ────────────────────────────────────────────────────
    public SimulatorManeuver ActiveManeuver
    {
        get => _simSource.ActiveManeuver;
        set
        {
            if (_simSource.ActiveManeuver != value)
            {
                _simSource.ActiveManeuver = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsManualSimMode));
                OnPropertyChanged(nameof(ActiveConnectionSummary));
            }
        }
    }

    public double ManualPitch { get => _simSource.ManualPitchDeg; set { _simSource.ManualPitchDeg = (float)value; OnPropertyChanged(); } }
    public double ManualRoll { get => _simSource.ManualRollDeg; set { _simSource.ManualRollDeg = (float)value; OnPropertyChanged(); } }
    public double ManualYaw { get => _simSource.ManualYawDeg; set { _simSource.ManualYawDeg = (float)value; OnPropertyChanged(); } }
    public double ManualSurgeG { get => _simSource.ManualSurgeG; set { _simSource.ManualSurgeG = (float)value; OnPropertyChanged(); } }
    public double ManualSwayG { get => _simSource.ManualSwayG; set { _simSource.ManualSwayG = (float)value; OnPropertyChanged(); } }
    public double ManualHeaveG { get => _simSource.ManualHeaveG; set { _simSource.ManualHeaveG = (float)value; OnPropertyChanged(); } }
    public double ManualThrottle { get => _simSource.ManualThrottle; set { _simSource.ManualThrottle = (float)value; OnPropertyChanged(); } }
    public bool ManualBoost { get => _simSource.ManualBoost; set { _simSource.ManualBoost = value; OnPropertyChanged(); } }
    public bool ManualWeapons { get => _simSource.ManualWeapons; set { _simSource.ManualWeapons = value; OnPropertyChanged(); } }

    // ── Live Telemetry Snapshot Properties (Refreshed by UI Timer) ────────────
    private TelemetryFrame _liveFrame = new();
    private UdpSenderStats _udpStats = new();
    private FlightControlInput _liveInput = new();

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
    public bool IsMissileOrAbsActive => IsRacingGenre ? _liveFrame.AbsPulse : (_liveFrame.IsMissileLaunching || _liveFrame.MissileFired);
    public bool IsAbsPulseActive => _liveFrame.AbsPulse;

    public double ShakerFLPct => System.Math.Clamp(_liveFrame.SuspVelFL * 100.0, 0, 100);
    public double ShakerFRPct => System.Math.Clamp(_liveFrame.SuspVelFR * 100.0, 0, 100);
    public double ShakerRLPct => System.Math.Clamp(_liveFrame.SuspVelRL * 100.0, 0, 100);
    public double ShakerRRPct => System.Math.Clamp(_liveFrame.SuspVelRR * 100.0, 0, 100);

    public double PitchBar => ToCenterBar(_liveFrame.PitchDegrees, 90f);
    public double RollBar => ToCenterBar(_liveFrame.RollDegrees, 90f);
    public double YawRateBar => ToCenterBar(_liveFrame.YawRateDegPerSec, 150f);
    public double SurgeBar => ToCenterBar(_liveFrame.SurgeG, 3.0f);
    public double SwayBar => ToCenterBar(_liveFrame.SwayG, 3.0f);
    public double HeaveBar => ToCenterBar(_liveFrame.HeaveG, 3.0f);

    public Array FlightRumbleGateModes { get; } = Enum.GetValues(typeof(FlightRumbleGateMode));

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
    private ActiveStickFfbEffects _prevStickEffects;

    // Section 1: Motion Rig
    public bool IsMotionEngineLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.MotionEngineRumble) != 0;
    public bool IsMotionGunLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.MotionGunRecoil) != 0;
    public bool IsMotionMissileLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.MotionMissileKick) != 0;
    public bool IsMotionBoostLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.MotionBoostKick) != 0;
    public bool IsMotionBoostSustainLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.MotionBoostSustain) != 0;
    public bool IsMotionDriftSkidLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.MotionDriftSkidBuffet) != 0;
    public bool IsMotionHitLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.MotionHitImpact) != 0;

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
    public bool IsBkEngineHumLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.ButtKickerEngineHum) != 0;
    public bool IsBkGunLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.ButtKickerGunShaker) != 0;
    public bool IsBkMissileLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.ButtKickerMissileShaker) != 0;
    public bool IsBkBoostLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.ButtKickerBoostShaker) != 0;
    public bool IsBkBoostSustainLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.ButtKickerBoostSustain) != 0;
    public bool IsBkDriftSkidLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.ButtKickerDriftSkid) != 0;
    public bool IsBkHitLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.ButtKickerHitImpact) != 0;
    public bool IsBkEngineRpmLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.ButtKickerEngineRpm) != 0;
    public bool IsBkRoadRumbleLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.ButtKickerRoadRumble) != 0;
    public bool IsBkOffRoadCrashLive => (_liveFrame.ActiveEffects & ActiveOutputEffects.ButtKickerOffRoadCrash) != 0;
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

    private DateTime _lastFocusCheckUtc = DateTime.MinValue;
    private bool _cachedGameFocused;

    private bool IsSelectedGameFocusedCached()
    {
        DateTime now = DateTime.UtcNow;
        if ((now - _lastFocusCheckUtc).TotalMilliseconds >= 250)
        {
            _lastFocusCheckUtc = now;
            _cachedGameFocused = GameWindowMonitor.IsAnyGameProcessFocused(_selectedGameProfile.ProcessNames);
        }
        return _cachedGameFocused;
    }

    // Hook Live Statuses
    public string MameHookStatusText => _mameSource.IsMameConnected
        ? $"CONNECTED — ROM: {_mameSource.ActiveRomName} (TCP :{Config.Hooks.MameTcpPort})"
        : $"Waiting for MAME on TCP 127.0.0.1:{Config.Hooks.MameTcpPort} — launch with: mame.exe -plugin simhub_bridge outrun";

    public string ExternalHookStatusText => _externalUdpSource.IsHookConnected
        ? $"CONNECTED — Receiving Live Telemetry on UDP :{Config.Hooks.ExternalUdpPort}"
        : $"Listening on UDP 127.0.0.1:{Config.Hooks.ExternalUdpPort} — waiting for {_selectedGameProfile.DisplayName} hook";

    // UDP & SimHub Health Properties
    public bool OutputEnabled => _engine.OutputState != TelemetryOutputState.Standby;
    public bool IsOutputTransmitting => _engine.OutputState == TelemetryOutputState.Transmitting;
    public bool IsOutputStopping => _engine.OutputState == TelemetryOutputState.StoppingToFlat;

    public string OutputButtonText => _engine.OutputState switch
    {
        TelemetryOutputState.Transmitting => "STOP MOTION",
        TelemetryOutputState.StoppingToFlat => "LEVELING RIG...",
        _ => "START MOTION"
    };
    public bool IsEmergencyParked => _engine.IsEmergencyParked;
    public string EmergencyParkButtonText => IsEmergencyParked ? "CLEAR PARK (SOFT RESUME)" : "SOFT E-STOP [F12]";
    public bool IsSafetyLimiterEngaged => _liveFrame.SafetyLimiterEngaged;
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

    public bool IsSimHubReady => _simHubHealth.IsFullyConfigured;
    public bool ShowSimHubAttentionBanner => !_simHubHealth.IsFullyConfigured;
    public string SimHubHealthBadgeText => _simHubHealth.SummaryTitle;
    public string SimHubHealthSummaryDetail => _simHubHealth.SummaryDetail;
    public string SimHubExpectedNameText => _simHubHealth.ExpectedSimHubName;
    public string SimHubInstalledNameText => _simHubHealth.InstalledSimHubName;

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

    // Memory Diagnostics & Scanner
    public string MemoryAttachedInfo => _memorySource.AttachedProcessId is int pid
        ? $"PID {pid} | Matrix: 0x{_memorySource.CurrentMatrixAddress.ToInt64():X12}"
        : "Not Attached";

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set { _isBusy = value; OnPropertyChanged(); SyncSimHubCommand.RaiseCanExecuteChanged(); }
    }

    private bool _isScanning;
    public bool IsScanning
    {
        get => _isScanning;
        set
        {
            _isScanning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoDetectButtonText));
            ScanMemoryCommand.RaiseCanExecuteChanged();
            FilterMemoryCommand.RaiseCanExecuteChanged();
        }
    }

    private double _scanProgress;
    public double ScanProgress { get => _scanProgress; set { _scanProgress = value; OnPropertyChanged(); } }

    private string _scannerStatus = "Launch your game into space flight, then press F9 in-game (or click Auto-Detect Ship and switch to the game) and pitch/roll for ~6s!";
    public string ScannerStatus { get => _scannerStatus; set { _scannerStatus = value; OnPropertyChanged(); } }

    private MatrixCandidate? _selectedCandidate;
    public MatrixCandidate? SelectedCandidate
    {
        get => _selectedCandidate;
        set { _selectedCandidate = value; OnPropertyChanged(); LockCandidateCommand.RaiseCanExecuteChanged(); }
    }

    private string _mameInstallMessage = "Point to your MAME folder (containing mame.exe) and click '1-Click Install MAME Plugin'.";
    public string MameInstallMessage { get => _mameInstallMessage; set { _mameInstallMessage = value; OnPropertyChanged(); } }

    private string _simHubSyncMessage = "Click '1-Click Sync & Install to SimHub' to verify signatures and install/update your SimHub External Sim definition.";
    public string SimHubSyncMessage { get => _simHubSyncMessage; set { _simHubSyncMessage = value; OnPropertyChanged(); } }

    private string _saveBanner = string.Empty;
    public string SaveBanner { get => _saveBanner; set { _saveBanner = value; OnPropertyChanged(); } }

    /// <summary>
    /// Called at ~30-60 Hz from MainWindow's DispatcherTimer to refresh UI bindings smoothly.
    /// </summary>
    public TelemetryFrame[] RefreshLiveUi()
    {
        bool prevRacing = IsRacingGenre;
        var (_, processed, stats) = _engine.GetSnapshot();
        _liveFrame = processed;
        _udpStats = stats;
        _liveInput = _flightModelSource.LastInput;
        _liveFfbCommand = _engine.LatestFfbCommand;
        _liveImpactState = _engine.LatestImpactState;

        _audioImpactMonitor.SyncEnabled(Config.Impact.UsesAudio);

        if (_autosaveDirty && DateTime.UtcNow >= _autosaveDeadlineUtc)
        {
            FlushAutosaveNow();
        }

        if (_listeningBindSlot != ActionBindSlot.None)
        {
            PollJoystickBindCapture();
        }

        if (prevRacing != IsRacingGenre)
            NotifyContextAwarePanelsAndLabels();

        // Periodically detect running games (every 2 seconds) and auto-switch profile when a supported game launches
        if (Config.AutoSwitchRunningGame && (DateTime.UtcNow - _lastGameDetectUtc).TotalSeconds >= 2.0)
        {
            _lastGameDetectUtc = DateTime.UtcNow;
            string? runningGameId = GameWindowMonitor.DetectRunningGameId();
            if (runningGameId == null)
            {
                _lastAutoDetectedGameId = null;
            }
            else if (!string.Equals(runningGameId, _lastAutoDetectedGameId, StringComparison.OrdinalIgnoreCase))
            {
                _lastAutoDetectedGameId = runningGameId;
                if (!string.Equals(_selectedGameProfile.Id, runningGameId, StringComparison.OrdinalIgnoreCase))
                {
                    SelectedGameProfile = GameProfileCatalog.GetById(runningGameId);
                    SaveBanner = $"Auto-detected running game: {_selectedGameProfile.DisplayName}";
                }
            }
        }

        // Periodically refresh SimHub config health (every 4 seconds) so restarting SimHub auto-clears the warning!
        if ((DateTime.UtcNow - _lastHealthCheckUtc).TotalSeconds >= 4.0)
            RefreshSimHubHealthCheck();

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
        OnPropertyChanged(nameof(PitchBar));
        OnPropertyChanged(nameof(RollBar));
        OnPropertyChanged(nameof(YawRateBar));
        OnPropertyChanged(nameof(SurgeBar));
        OnPropertyChanged(nameof(SwayBar));
        OnPropertyChanged(nameof(HeaveBar));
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
        OnPropertyChanged(nameof(IsFlightRumbleActive));
        OnPropertyChanged(nameof(FlightRumbleStatusText));
        OnPropertyChanged(nameof(IsStickFfbConnected));
        OnPropertyChanged(nameof(StickFfbStatusText));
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
        OnPropertyChanged(nameof(MameHookStatusText));
        OnPropertyChanged(nameof(ExternalHookStatusText));
        OnPropertyChanged(nameof(UdpRateText));
        OnPropertyChanged(nameof(PacketsSentText));
        OnPropertyChanged(nameof(UdpEndpointText));
        OnPropertyChanged(nameof(MemoryAttachedInfo));
        OnPropertyChanged(nameof(IsSafetyLimiterEngaged));
        OnPropertyChanged(nameof(SafetyStatusText));
        OnPropertyChanged(nameof(OutputEnabled));
        OnPropertyChanged(nameof(IsOutputTransmitting));
        OnPropertyChanged(nameof(IsOutputStopping));
        OnPropertyChanged(nameof(OutputButtonText));

        var outEffects = _liveFrame.ActiveEffects;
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

    private TelemetrySourceMode ResolveModeForGame(GameProfile profile)
    {
        if (Config.PerGameConnectionModes.TryGetValue(profile.Id, out var saved) &&
            profile.ConnectionOptions.Any(o => o.Mode == saved))
        {
            return saved;
        }
        return profile.RecommendedSource;
    }

    private void RefreshVehiclePresetsForProfile(GameProfile profile, bool preserveExistingIfValid)
    {
        VehiclePresetNames.Clear();
        foreach (var v in profile.Vehicles)
            VehiclePresetNames.Add(v.Name);

        string? chosenShip = null;
        if (preserveExistingIfValid &&
            VehiclePresetNames.Any(n => n.Equals(Config.Hotas.ShipPresetName, StringComparison.OrdinalIgnoreCase)))
        {
            chosenShip = VehiclePresetNames.First(n => n.Equals(Config.Hotas.ShipPresetName, StringComparison.OrdinalIgnoreCase));
        }
        else if (Config.PerGameLastShipPreset.TryGetValue(profile.Id, out string? lastShip) &&
                 VehiclePresetNames.Any(n => n.Equals(lastShip, StringComparison.OrdinalIgnoreCase)))
        {
            chosenShip = VehiclePresetNames.First(n => n.Equals(lastShip, StringComparison.OrdinalIgnoreCase));
        }
        else if (profile.Vehicles.Count > 0)
        {
            chosenShip = profile.Vehicles[0].Name;
        }

        if (!string.IsNullOrWhiteSpace(chosenShip))
        {
            _suppressHotasAutosave = true;
            bool restored;
            try
            {
                restored = Config.SwitchShipHotasProfile(
                    profile.Id,
                    chosenShip,
                    saveOutgoing: false,
                    defaultInvertPitch: profile.DefaultInvertPitch,
                    defaultInvertRoll: profile.DefaultInvertRoll);
            }
            finally
            {
                _suppressHotasAutosave = false;
            }
            PerShipAutosaveStatus = restored
                ? $"Auto-Save ON — Loaded profile for {chosenShip}"
                : $"Auto-Save ON — Active ship: {chosenShip}";
        }

        OnPropertyChanged(nameof(SelectedVehiclePresetName));
        NotifyActionBindingDisplayProperties();
    }

    private void NotifyContextAwarePanelsAndLabels()
    {
        OnPropertyChanged(nameof(ActiveConnectionSummary));
        OnPropertyChanged(nameof(ShowMameHookPanel));
        OnPropertyChanged(nameof(ShowAceCombatHookPanel));
        OnPropertyChanged(nameof(ShowWingCommanderSagaPanel));
        OnPropertyChanged(nameof(ShowMemoryReaderPanel));
        OnPropertyChanged(nameof(ShowControllerPhysicsPanel));
        OnPropertyChanged(nameof(ShowFlightAxes));
        OnPropertyChanged(nameof(ShowBrakeAxis));
        OnPropertyChanged(nameof(AceCombatHookHeader));
        OnPropertyChanged(nameof(AceCombatHookSteps));
        OnPropertyChanged(nameof(IsRacingGenre));
        OnPropertyChanged(nameof(BoostOrNitroLabel));
        OnPropertyChanged(nameof(DriftOrSkidLabel));
        OnPropertyChanged(nameof(WeaponOrOffRoadLabel));
        OnPropertyChanged(nameof(MissileOrShiftLabel));
        OnPropertyChanged(nameof(BoostBarLabel));
        OnPropertyChanged(nameof(VehiclePresetLabel));
        OnPropertyChanged(nameof(RollOrSteerAxisLabel));
        OnPropertyChanged(nameof(RollOrSteerInvertLabel));
        OnPropertyChanged(nameof(ThrottleOrGasAxisLabel));
        OnPropertyChanged(nameof(ThrottleOrGasInvertLabel));
        OnPropertyChanged(nameof(BrakeOrAirbrakeLabel));
        OnPropertyChanged(nameof(Btn1Label));
        OnPropertyChanged(nameof(Btn2Label));
        OnPropertyChanged(nameof(Btn3Label));
        OnPropertyChanged(nameof(Btn4Label));
        OnPropertyChanged(nameof(ShakerFLLabel));
        OnPropertyChanged(nameof(ShakerFRLabel));
        OnPropertyChanged(nameof(ShakerRLLabel));
        OnPropertyChanged(nameof(ShakerRRLabel));
    }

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
    }

    private void PopulateHealthChecks(SimHubHealthReport report)
    {
        SimHubHealthChecks.Clear();
        foreach (var item in report.Checks)
            SimHubHealthChecks.Add(item);
    }

    private void InstallMamePlugin()
    {
        var result = MamePluginInstallerService.InstallMamePlugin(Config.Hooks.MameInstallPath);
        MameInstallMessage = result.Message;
        if (result.Success)
        {
            Config.Save(_configPath);
            SaveBanner = "MAME simhub_bridge Lua plugin installed!";
        }
    }

    private void OpenHooksFolder()
    {
        MamePluginInstallerService.OpenHooksFolderInExplorer();
    }

    private void ToggleOutput()
    {
        if (_engine.OutputState == TelemetryOutputState.Transmitting)
        {
            _engine.BeginStopToFlat();
        }
        else
        {
            _engine.EngageOutput();
        }

        OnPropertyChanged(nameof(OutputEnabled));
        OnPropertyChanged(nameof(IsOutputTransmitting));
        OnPropertyChanged(nameof(IsOutputStopping));
        OnPropertyChanged(nameof(OutputButtonText));
        OnPropertyChanged(nameof(SafetyStatusText));
        SaveConfig();
    }

    private void ToggleEmergencyPark()
    {
        if (_engine.IsEmergencyParked)
            _engine.ClearEmergencyPark();
        else
            _engine.TriggerEmergencyPark();

        OnPropertyChanged(nameof(IsEmergencyParked));
        OnPropertyChanged(nameof(EmergencyParkButtonText));
        OnPropertyChanged(nameof(SafetyStatusText));
    }

    private void RestoreSafeDefaults()
    {
        var safe = new MotionTuningSettings();
        Config.Tuning.MasterGain = safe.MasterGain;
        Config.Tuning.PitchGain = safe.PitchGain;
        Config.Tuning.RollGain = safe.RollGain;
        Config.Tuning.YawGain = safe.YawGain;
        Config.Tuning.SurgeGain = safe.SurgeGain;
        Config.Tuning.SwayGain = safe.SwayGain;
        Config.Tuning.HeaveGain = safe.HeaveGain;
        Config.Tuning.SmoothingHz = safe.SmoothingHz;
        Config.Tuning.AngleWashoutHz = safe.AngleWashoutHz;
        Config.Tuning.UseSpaceRollFolding = _selectedGameProfile.UseSpaceRollFolding;
        Config.Tuning.MaxPitchAngleDeg = _selectedGameProfile.DefaultMaxPitchDeg;
        Config.Tuning.MaxRollAngleDeg = _selectedGameProfile.DefaultMaxRollDeg;
        Config.Tuning.MaxAngularRateDegPerSec = safe.MaxAngularRateDegPerSec;
        Config.Tuning.MaxAngleSlewDegPerSec = safe.MaxAngleSlewDegPerSec;
        Config.Tuning.MaxGForceClamp = _selectedGameProfile.DefaultMaxGClamp;
        Config.Tuning.MaxAccelSlewGPerSec = safe.MaxAccelSlewGPerSec;
        Config.Tuning.SoftStartSeconds = safe.SoftStartSeconds;
        Config.Tuning.PositionSpikeThresholdMeters = safe.PositionSpikeThresholdMeters;
        Config.Tuning.HapticsStrength = safe.HapticsStrength;
        Config.Tuning.EngineRpmIntensity = safe.EngineRpmIntensity;
        Config.Tuning.WeaponShakerIntensity = safe.WeaponShakerIntensity;
        Config.Tuning.MissileShakerIntensity = safe.MissileShakerIntensity;
        Config.Tuning.BoostShakerIntensity = safe.BoostShakerIntensity;
        Config.Tuning.BoostSustainShakerIntensity = safe.BoostSustainShakerIntensity;
        Config.Tuning.DriftBuffetShakerIntensity = safe.DriftBuffetShakerIntensity;
        Config.Tuning.OffRoadAndCrashShakerIntensity = safe.OffRoadAndCrashShakerIntensity;
        Config.Tuning.EnableSpeedRoadRumble = safe.EnableSpeedRoadRumble;
        Config.Tuning.RoadRumbleStrength = safe.RoadRumbleStrength;
        Config.Tuning.SkidMotionStrength = safe.SkidMotionStrength;
        Config.Tuning.EnableFlightAmbientRumble = safe.EnableFlightAmbientRumble;
        Config.Tuning.FlightRumbleGate = safe.FlightRumbleGate;
        Config.Tuning.FlightRumbleButtKickerStrength = safe.FlightRumbleButtKickerStrength;
        Config.Tuning.FlightRumbleMotionStrength = safe.FlightRumbleMotionStrength;
        Config.Tuning.EngineRpmMotionStrength = safe.EngineRpmMotionStrength;
        Config.Tuning.WeaponRecoilMotionStrength = safe.WeaponRecoilMotionStrength;
        Config.Tuning.MissileLaunchStrength = safe.MissileLaunchStrength;
        Config.Tuning.BoostMotionStrength = safe.BoostMotionStrength;
        Config.Tuning.BoostSustainMotionStrength = safe.BoostSustainMotionStrength;
        Config.Hotas.ShipInertia = new HotasBindingSettings().ShipInertia;
        var safeFfb = new StickFfbSettings();
        Config.StickFfb.MasterGain = safeFfb.MasterGain;
        Config.StickFfb.GunRecoilGain = safeFfb.GunRecoilGain;
        Config.StickFfb.MissileKickGain = safeFfb.MissileKickGain;
        Config.StickFfb.BoostRumbleGain = safeFfb.BoostRumbleGain;
        Config.StickFfb.BoostSustainGain = safeFfb.BoostSustainGain;
        Config.StickFfb.EngineAndBuffetGain = safeFfb.EngineAndBuffetGain;
        Config.StickFfb.BuffetGain = safeFfb.BuffetGain;
        Config.StickFfb.DynamicGLoadGain = safeFfb.DynamicGLoadGain;
        var safeImpact = new ImpactDetectionSettings();
        Config.Impact.MotionHitStrength = safeImpact.MotionHitStrength;
        Config.Impact.ButtKickerHitStrength = safeImpact.ButtKickerHitStrength;
        Config.Impact.StickFfbHitStrength = safeImpact.StickFfbHitStrength;
        OnPropertyChanged(nameof(Config));
        SaveConfig();
        SaveBanner = $"Conservative safe defaults restored for {_selectedGameProfile.DisplayName}";
    }

    private void SaveConfig()
    {
        Config.SaveActiveShipHotasProfile(_selectedGameProfile.Id);
        Config.Save(_configPath);
        PerShipAutosaveStatus = $"Saved for {Config.Hotas.ShipPresetName} at {DateTime.Now:HH:mm:ss}";
        SaveBanner = $"Saved at {DateTime.Now:HH:mm:ss}";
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
        SimHubSyncMessage = "Syncing current .simdef against SimHub.Plugins.dll and installing to SimHub...";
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

    private async Task AutoDetectOrCancelAsync()
    {
        if (IsScanning)
        {
            _scanCts?.Cancel();
            ScannerStatus = "Auto-Detect canceled.";
            return;
        }

        await AutoDetectShipAsync();
    }

    private async Task AutoDetectShipAsync()
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        IsScanning = true;
        ScanProgress = 0;

        try
        {
            var progress = new Progress<(double ProgressPct, string Status)>(p =>
            {
                ScanProgress = p.ProgressPct;
                ScannerStatus = p.Status;
            });

            var result = await _scanner.AutoDetectPlayerShipAsync(
                Config.MemoryProfile.ProcessName,
                _selectedGameProfile.ProcessNames,
                Config.MemoryProfile.SwapFrostbiteXZAxes,
                Config.MemoryProfile.MatrixLayout,
                () => _inputReader.ReadInput(Config.Hotas),
                Config.MemoryProfile.PlayAutoDetectChime,
                progress,
                _scanCts.Token);

            _rawCandidates = result.RankedCandidates;
            ScannerCandidates.Clear();
            foreach (var c in result.RankedCandidates)
                ScannerCandidates.Add(c);

            ScannerStatus = result.Status;

            if (result.Success && result.BestCandidate != null)
            {
                SelectedCandidate = result.BestCandidate;
                Config.MemoryProfile.DirectMatrixAddressHex = result.BestCandidate.AddressHex;
                Config.MemoryProfile.MatrixLayout = result.BestCandidate.Layout;
                OnPropertyChanged(nameof(Config));

                var memOpt = _selectedGameProfile.ConnectionOptions.FirstOrDefault(o => o.Mode == TelemetrySourceMode.MemoryReader);
                if (memOpt != null)
                    SelectedConnectionOption = memOpt;

                _memorySource.ForceReResolve();
                SaveConfig();
                SaveBanner = $"Auto-Locked {result.BestCandidate.AddressHex} [{result.BestCandidate.LayoutTag}]";
            }
        }
        catch (OperationCanceledException)
        {
            ScannerStatus = "Auto-Detect canceled.";
        }
        catch (Exception ex)
        {
            ScannerStatus = $"Auto-Detect error: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
            FilterMemoryCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task ScanInitialAsync()
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        IsScanning = true;
        ScanProgress = 0;
        ScannerStatus = $"Sweeping {Config.MemoryProfile.ProcessName} writable heap (Row4x4 + Ogre3D Col4x4)...";

        try
        {
            var progress = new Progress<double>(p => ScanProgress = p * 100.0);
            var (candidates, status) = await _scanner.ScanInitialAsync(
                Config.MemoryProfile.ProcessName,
                _selectedGameProfile.ProcessNames,
                Config.MemoryProfile.SwapFrostbiteXZAxes,
                Config.MemoryProfile.MatrixLayout,
                progress,
                _scanCts.Token);

            _rawCandidates = candidates;
            ScannerCandidates.Clear();
            foreach (var c in candidates.Take(150))
                ScannerCandidates.Add(c);

            ScannerStatus = status;
        }
        catch (OperationCanceledException)
        {
            ScannerStatus = "Scan canceled.";
        }
        catch (Exception ex)
        {
            ScannerStatus = $"Scan error: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
            FilterMemoryCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task FilterMovingAsync()
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        IsScanning = true;
        ScannerStatus = "Filtering candidates that moved or rotated smoothly with your ship...";

        try
        {
            var (filtered, status) = await _scanner.FilterMovingAsync(
                Config.MemoryProfile.ProcessName,
                _selectedGameProfile.ProcessNames,
                _rawCandidates,
                Config.MemoryProfile.SwapFrostbiteXZAxes,
                ct: _scanCts.Token);

            _rawCandidates = filtered;
            ScannerCandidates.Clear();
            foreach (var c in filtered.Take(150))
                ScannerCandidates.Add(c);

            ScannerStatus = status;
        }
        catch (OperationCanceledException)
        {
            ScannerStatus = "Filter canceled.";
        }
        catch (Exception ex)
        {
            ScannerStatus = $"Filter error: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
            FilterMemoryCommand.RaiseCanExecuteChanged();
        }
    }

    private void LockSelectedCandidate()
    {
        if (SelectedCandidate == null)
            return;

        Config.MemoryProfile.DirectMatrixAddressHex = SelectedCandidate.AddressHex;
        Config.MemoryProfile.MatrixLayout = SelectedCandidate.Layout;
        OnPropertyChanged(nameof(Config));
        var memOpt = _selectedGameProfile.ConnectionOptions.FirstOrDefault(o => o.Mode == TelemetrySourceMode.MemoryReader);
        if (memOpt != null)
            SelectedConnectionOption = memOpt;
        _memorySource.ForceReResolve();
        ScannerStatus = $"Locked live telemetry to {SelectedCandidate.AddressHex} [{SelectedCandidate.LayoutTag}]!";
        SaveConfig();
    }

    private void ClearDirectAddress()
    {
        Config.MemoryProfile.DirectMatrixAddressHex = string.Empty;
        OnPropertyChanged(nameof(Config));
        _memorySource.ForceReResolve();
        ScannerStatus = "Cleared direct override; using static pointer chain.";
        SaveConfig();
    }

    private void OnHotasPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        NotifyActionBindingDisplayProperties();
        if (_suppressHotasAutosave)
            return;

        Config.SaveActiveShipHotasProfile(_selectedGameProfile.Id);
        ScheduleDebouncedAutosave();
    }

    private void StartBindThrottleAxis()
    {
        if (_listeningBindSlot == ActionBindSlot.ThrottleAxis)
        {
            CancelBindListen("Throttle axis detection canceled.");
            return;
        }

        _inputReader.EndInputCapture();
        _bindBaseline = null;
        _inputReader.BeginThrottleAxisCapture();
        _listeningBindSlot = ActionBindSlot.ThrottleAxis;
        _bindListenExpiresUtc = DateTime.UtcNow.AddSeconds(10.0);
        NotifyActionBindingDisplayProperties();
        SaveBanner = BindListenHintText;
    }

    private void ClearBindThrottleAxis()
    {
        if (_listeningBindSlot == ActionBindSlot.ThrottleAxis)
        {
            _listeningBindSlot = ActionBindSlot.None;
            _inputReader.EndThrottleAxisCapture();
        }

        _suppressHotasAutosave = true;
        try
        {
            Config.Hotas.ThrottleDeviceId = string.Empty;
            Config.Hotas.ThrottleDeviceName = string.Empty;
            Config.Hotas.ThrottleDirectInputAxisIndex = -1;
        }
        finally
        {
            _suppressHotasAutosave = false;
        }

        FlushAutosaveNow();
        NotifyActionBindingDisplayProperties();
        SaveBanner = $"Reset throttle axis to primary stick (saved for {Config.Hotas.ShipPresetName})";
    }

    private void StartBindSlot(object? parameter)
    {
        ActionBindSlot slot = ParseBindSlot(parameter);
        if (slot == ActionBindSlot.None)
            return;

        // Clicking an already-listening button toggles listening off cleanly
        if (_listeningBindSlot == slot)
        {
            CancelBindListen("Button binding canceled.");
            return;
        }

        _inputReader.EndThrottleAxisCapture();
        _bindBaseline = _inputReader.CaptureAllInputBaselines();
        _listeningBindSlot = slot;
        _bindListenExpiresUtc = DateTime.UtcNow.AddSeconds(10.0);
        NotifyActionBindingDisplayProperties();
        SaveBanner = BindListenHintText;
    }

    private void ClearBindSlot(object? parameter)
    {
        ActionBindSlot slot = ParseBindSlot(parameter);
        if (slot == ActionBindSlot.None)
            return;

        if (_listeningBindSlot == slot)
        {
            _listeningBindSlot = ActionBindSlot.None;
            _bindBaseline = null;
            _inputReader.EndInputCapture();
        }

        ApplyClearBind(slot);
        FlushAutosaveNow();
        NotifyActionBindingDisplayProperties();
        SaveBanner = $"Cleared {GetBindSlotDisplayName(slot)} binding (saved for {Config.Hotas.ShipPresetName})";
    }

    private void CancelBindListen(string? bannerMessage = null)
    {
        if (_listeningBindSlot == ActionBindSlot.None)
            return;

        _listeningBindSlot = ActionBindSlot.None;
        _bindBaseline = null;
        _inputReader.EndInputCapture();
        _inputReader.EndThrottleAxisCapture();
        NotifyActionBindingDisplayProperties();
        if (!string.IsNullOrWhiteSpace(bannerMessage))
            SaveBanner = bannerMessage;
    }

    /// <summary>
    /// Handles keyboard presses captured from MainWindow.PreviewKeyDown while listen-to-bind is active.
    /// Returns true if the key was consumed so WPF buttons/controls do not double-trigger.
    /// </summary>
    public bool HandleBindKeyDown(int virtualKey)
    {
        if (_listeningBindSlot == ActionBindSlot.None || virtualKey <= 0)
            return false;

        // Always keep F12 reserved for Soft E-Stop safety!
        if (virtualKey == 0x7B)
        {
            CancelBindListen();
            return false;
        }

        if (virtualKey == 0x1B) // Esc cancels
        {
            CancelBindListen("Binding canceled.");
            return true;
        }

        // Throttle axis capture only binds analog USB axes, not keyboard keys
        if (_listeningBindSlot == ActionBindSlot.ThrottleAxis)
            return true;

        ActionBindSlot slot = _listeningBindSlot;
        _listeningBindSlot = ActionBindSlot.None;
        _bindBaseline = null;
        _inputReader.EndInputCapture();

        if (virtualKey == 0x2E || virtualKey == 0x08) // Del / Backspace clears
        {
            ApplyClearBind(slot);
            FlushAutosaveNow();
            NotifyActionBindingDisplayProperties();
            SaveBanner = $"Cleared {GetBindSlotDisplayName(slot)} binding (saved for {Config.Hotas.ShipPresetName})";
            return true;
        }

        ApplyKeyBind(slot, virtualKey);
        FlushAutosaveNow();
        NotifyActionBindingDisplayProperties();
        string keyName = HotasBindingSettings.FormatVirtualKeyName(virtualKey);
        SaveBanner = $"Bound {GetBindSlotDisplayName(slot)} → Key: {keyName} (saved for {Config.Hotas.ShipPresetName})";
        return true;
    }

    private void PollJoystickBindCapture()
    {
        if (_listeningBindSlot == ActionBindSlot.None)
            return;

        if (DateTime.UtcNow >= _bindListenExpiresUtc)
        {
            CancelBindListen("Listen timed out — click again to bind.");
            return;
        }

        if (_listeningBindSlot == ActionBindSlot.ThrottleAxis)
        {
            var movedAxis = _inputReader.PollCapturedThrottleAxis();
            if (movedAxis is not { } ax)
                return;

            _listeningBindSlot = ActionBindSlot.None;
            _inputReader.EndThrottleAxisCapture();

            _suppressHotasAutosave = true;
            try
            {
                Config.Hotas.ThrottleDeviceId = ax.DeviceGuid;
                Config.Hotas.ThrottleDeviceName = ax.DeviceName;
                Config.Hotas.ThrottleDirectInputAxisIndex = ax.AxisIndex;
                if (ax.AxisIndex >= 0 && ax.AxisIndex < AxisSlotNames.Length)
                    Config.Hotas.ThrottleAxis = ax.AxisIndex;
            }
            finally
            {
                _suppressHotasAutosave = false;
            }

            FlushAutosaveNow();
            NotifyActionBindingDisplayProperties();
            string label = HotasBindingSettings.FormatThrottleBindingDisplay(ax.DeviceName, ax.AxisIndex);
            SaveBanner = $"Bound Throttle Axis → {label} (saved for {Config.Hotas.ShipPresetName})";
            return;
        }

        if (_bindBaseline == null)
            return;

        var pressed = _inputReader.DetectNewlyPressedControllerButton(_bindBaseline, Config.Hotas.JoystickIndex);
        if (pressed is not { } hit)
            return;

        ActionBindSlot slot = _listeningBindSlot;
        _listeningBindSlot = ActionBindSlot.None;
        _bindBaseline = null;
        _inputReader.EndInputCapture();

        if (hit.VirtualKey > 0)
        {
            ApplyKeyBind(slot, hit.VirtualKey);
            FlushAutosaveNow();
            NotifyActionBindingDisplayProperties();
            string keyName = HotasBindingSettings.FormatVirtualKeyName(hit.VirtualKey);
            SaveBanner = $"Bound {GetBindSlotDisplayName(slot)} → Key: {keyName} (saved for {Config.Hotas.ShipPresetName})";
            return;
        }

        int joyIndexOverride = hit.WinMmJoystickIndex >= 0 && hit.WinMmJoystickIndex != Config.Hotas.JoystickIndex
            ? hit.WinMmJoystickIndex
            : -1;

        ApplyJoystickBind(slot, hit.ButtonNumber, joyIndexOverride, hit.DeviceGuid, hit.DeviceName);
        FlushAutosaveNow();
        NotifyActionBindingDisplayProperties();

        string display = HotasBindingSettings.FormatBindingDisplay(
            hit.ButtonNumber, 0, joyIndexOverride, Config.Hotas.JoystickIndex, hit.DeviceName);
        SaveBanner = $"Bound {GetBindSlotDisplayName(slot)} → {display} (saved for {Config.Hotas.ShipPresetName})";
    }

    private void ApplyJoystickBind(ActionBindSlot slot, int buttonNumber, int joyIndexOverride, string deviceId, string deviceName)
    {
        _suppressHotasAutosave = true;
        try
        {
            switch (slot)
            {
                case ActionBindSlot.PrimaryFire:
                    Config.Hotas.PrimaryFireButton = buttonNumber;
                    Config.Hotas.PrimaryFireJoystickIndex = joyIndexOverride;
                    Config.Hotas.PrimaryFireDeviceId = deviceId;
                    Config.Hotas.PrimaryFireDeviceName = deviceName;
                    break;
                case ActionBindSlot.Boost:
                    Config.Hotas.BoostButton = buttonNumber;
                    Config.Hotas.BoostJoystickIndex = joyIndexOverride;
                    Config.Hotas.BoostDeviceId = deviceId;
                    Config.Hotas.BoostDeviceName = deviceName;
                    break;
                case ActionBindSlot.Drift:
                    Config.Hotas.DriftButton = buttonNumber;
                    Config.Hotas.DriftJoystickIndex = joyIndexOverride;
                    Config.Hotas.DriftDeviceId = deviceId;
                    Config.Hotas.DriftDeviceName = deviceName;
                    break;
                case ActionBindSlot.AuxFire:
                    Config.Hotas.AuxFireButton = buttonNumber;
                    Config.Hotas.AuxFireJoystickIndex = joyIndexOverride;
                    Config.Hotas.AuxFireDeviceId = deviceId;
                    Config.Hotas.AuxFireDeviceName = deviceName;
                    break;
            }
        }
        finally
        {
            _suppressHotasAutosave = false;
        }
    }

    private void ApplyKeyBind(ActionBindSlot slot, int virtualKey)
    {
        _suppressHotasAutosave = true;
        try
        {
            switch (slot)
            {
                case ActionBindSlot.PrimaryFire:
                    Config.Hotas.PrimaryFireButton = 0;
                    Config.Hotas.PrimaryFireJoystickIndex = -1;
                    Config.Hotas.PrimaryFireDeviceId = string.Empty;
                    Config.Hotas.PrimaryFireDeviceName = string.Empty;
                    Config.Hotas.PrimaryFireKeyVk = virtualKey;
                    break;
                case ActionBindSlot.Boost:
                    Config.Hotas.BoostButton = 0;
                    Config.Hotas.BoostJoystickIndex = -1;
                    Config.Hotas.BoostDeviceId = string.Empty;
                    Config.Hotas.BoostDeviceName = string.Empty;
                    Config.Hotas.BoostKeyVk = virtualKey;
                    break;
                case ActionBindSlot.Drift:
                    Config.Hotas.DriftButton = 0;
                    Config.Hotas.DriftJoystickIndex = -1;
                    Config.Hotas.DriftDeviceId = string.Empty;
                    Config.Hotas.DriftDeviceName = string.Empty;
                    Config.Hotas.DriftKeyVk = virtualKey;
                    break;
                case ActionBindSlot.AuxFire:
                    Config.Hotas.AuxFireButton = 0;
                    Config.Hotas.AuxFireJoystickIndex = -1;
                    Config.Hotas.AuxFireDeviceId = string.Empty;
                    Config.Hotas.AuxFireDeviceName = string.Empty;
                    Config.Hotas.AuxFireKeyVk = virtualKey;
                    break;
            }
        }
        finally
        {
            _suppressHotasAutosave = false;
        }
    }

    private void ApplyClearBind(ActionBindSlot slot)
    {
        _suppressHotasAutosave = true;
        try
        {
            switch (slot)
            {
                case ActionBindSlot.PrimaryFire:
                    Config.Hotas.PrimaryFireButton = 0;
                    Config.Hotas.PrimaryFireJoystickIndex = -1;
                    Config.Hotas.PrimaryFireDeviceId = string.Empty;
                    Config.Hotas.PrimaryFireDeviceName = string.Empty;
                    Config.Hotas.PrimaryFireKeyVk = 0;
                    break;
                case ActionBindSlot.Boost:
                    Config.Hotas.BoostButton = 0;
                    Config.Hotas.BoostJoystickIndex = -1;
                    Config.Hotas.BoostDeviceId = string.Empty;
                    Config.Hotas.BoostDeviceName = string.Empty;
                    Config.Hotas.BoostKeyVk = 0;
                    break;
                case ActionBindSlot.Drift:
                    Config.Hotas.DriftButton = 0;
                    Config.Hotas.DriftJoystickIndex = -1;
                    Config.Hotas.DriftDeviceId = string.Empty;
                    Config.Hotas.DriftDeviceName = string.Empty;
                    Config.Hotas.DriftKeyVk = 0;
                    break;
                case ActionBindSlot.AuxFire:
                    Config.Hotas.AuxFireButton = 0;
                    Config.Hotas.AuxFireJoystickIndex = -1;
                    Config.Hotas.AuxFireDeviceId = string.Empty;
                    Config.Hotas.AuxFireDeviceName = string.Empty;
                    Config.Hotas.AuxFireKeyVk = 0;
                    break;
            }
        }
        finally
        {
            _suppressHotasAutosave = false;
        }
    }

    private static ActionBindSlot ParseBindSlot(object? parameter) => parameter?.ToString() switch
    {
        "1" => ActionBindSlot.PrimaryFire,
        "2" => ActionBindSlot.Boost,
        "3" => ActionBindSlot.Drift,
        "4" => ActionBindSlot.AuxFire,
        _ => ActionBindSlot.None
    };

    private string GetBindSlotDisplayName(ActionBindSlot slot) => slot switch
    {
        ActionBindSlot.PrimaryFire => Btn1Label,
        ActionBindSlot.Boost => Btn2Label,
        ActionBindSlot.Drift => Btn3Label,
        ActionBindSlot.AuxFire => Btn4Label,
        _ => "Action"
    };

    private void NotifyActionBindingDisplayProperties()
    {
        OnPropertyChanged(nameof(IsListeningForBind));
        OnPropertyChanged(nameof(IsListeningBtn1));
        OnPropertyChanged(nameof(IsListeningBtn2));
        OnPropertyChanged(nameof(IsListeningBtn3));
        OnPropertyChanged(nameof(IsListeningBtn4));
        OnPropertyChanged(nameof(IsListeningThrottle));
        OnPropertyChanged(nameof(ThrottleBindButtonText));
        OnPropertyChanged(nameof(Btn1BindingDisplay));
        OnPropertyChanged(nameof(Btn2BindingDisplay));
        OnPropertyChanged(nameof(Btn3BindingDisplay));
        OnPropertyChanged(nameof(Btn4BindingDisplay));
        OnPropertyChanged(nameof(BindListenHintText));
    }

    private void OnStickFfbPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Config.StickFfb.Enabled)
            _stickFfbService.StopAll();
        ScheduleDebouncedAutosave();
    }

    private void OnImpactPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        _audioImpactMonitor.SyncEnabled(Config.Impact.UsesAudio);
        ScheduleDebouncedAutosave();
    }

    private NormalizedScreenRect? GetActiveGameShieldRegion()
    {
        return Config.Impact.PerGameShieldRegions.TryGetValue(_selectedGameProfile.Id, out var rect) && rect.IsValid
            ? rect
            : null;
    }

    private void PickShieldRegion()
    {
        var mainWin = Application.Current?.MainWindow;
        var prevState = mainWin?.WindowState ?? WindowState.Normal;
        try
        {
            if (mainWin != null)
                mainWin.WindowState = WindowState.Minimized;

            var picker = new RegionPickerWindow();
            bool? ok = picker.ShowDialog();
            if (ok == true && picker.SelectedRegion is { IsValid: true } rect)
            {
                Config.Impact.PerGameShieldRegions[_selectedGameProfile.Id] = rect;
                _engine.ImpactDetector.Screen.ResetShieldTracker();
                FlushAutosaveNow();
                OnPropertyChanged(nameof(ImpactShieldRegionSummary));
                SaveBanner = $"Saved Shield / Hull Bar region for {_selectedGameProfile.DisplayName}";
            }
        }
        finally
        {
            if (mainWin != null)
            {
                mainWin.WindowState = prevState == WindowState.Minimized ? WindowState.Normal : prevState;
                mainWin.Activate();
            }
        }
    }

    private void ClearShieldRegion()
    {
        Config.Impact.PerGameShieldRegions.Remove(_selectedGameProfile.Id);
        _engine.ImpactDetector.Screen.ResetShieldTracker();
        FlushAutosaveNow();
        OnPropertyChanged(nameof(ImpactShieldRegionSummary));
        SaveBanner = $"Cleared Shield Bar region for {_selectedGameProfile.DisplayName} (using 4-Edge Damage Flash)";
    }

    private void TestHitImpact()
    {
        if (!Config.Impact.Enabled)
            Config.Impact.Enabled = true;
        if (_engine.IsEmergencyParked)
            _engine.ClearEmergencyPark();

        _engine.TriggerTestHitImpact();
        SaveBanner = "Testing Hybrid Hit Impact (Motion Rig + ButtKicker + MOZA AB9)!";
    }

    private void ScheduleDebouncedAutosave()
    {
        _autosaveDirty = true;
        _autosaveDeadlineUtc = DateTime.UtcNow.AddMilliseconds(400);
    }

    private void FlushAutosaveNow()
    {
        _autosaveDirty = false;
        _autosaveDeadlineUtc = DateTime.MaxValue;
        Config.SaveActiveShipHotasProfile(_selectedGameProfile.Id);
        Config.Save(_configPath);
        PerShipAutosaveStatus = $"Auto-saved for {Config.Hotas.ShipPresetName} at {DateTime.Now:HH:mm:ss}";
    }

    private void ResetCurrentShipHotas()
    {
        var defaults = new HotasBindingSettings();
        _suppressHotasAutosave = true;
        try
        {
            // Reset flight feel curves & game-default inversions for this ship while preserving hardware axes & buttons
            Config.Hotas.UseDirectStickCueing = defaults.UseDirectStickCueing;
            Config.Hotas.StickResponsiveness = defaults.StickResponsiveness;
            Config.Hotas.ShipInertia = defaults.ShipInertia;
            Config.Hotas.Deadzone = defaults.Deadzone;
            Config.Hotas.InvertPitchAxis = _selectedGameProfile.DefaultInvertPitch;
            Config.Hotas.InvertRollAxis = _selectedGameProfile.DefaultInvertRoll;
        }
        finally
        {
            _suppressHotasAutosave = false;
        }

        FlushAutosaveNow();
        SaveBanner = $"Reset stick feel defaults for {Config.Hotas.ShipPresetName} (hardware axes/buttons preserved)";
    }

    private void RefreshInputDevices()
    {
        DetectedDevices.Clear();
        foreach (string dev in _inputReader.EnumerateDevices())
            DetectedDevices.Add(dev);
    }

    private void RefreshFfbDevices()
    {
        string current = string.IsNullOrWhiteSpace(Config.StickFfb.PreferredDeviceName)
            ? StickFfbSettings.AutoDetectDeviceLabel
            : Config.StickFfb.PreferredDeviceName;

        DetectedFfbDevices.Clear();
        foreach (string dev in _stickFfbService.EnumerateFfbDevices())
            DetectedFfbDevices.Add(dev);

        if (!DetectedFfbDevices.Contains(current, StringComparer.OrdinalIgnoreCase))
            DetectedFfbDevices.Add(current);

        OnPropertyChanged(nameof(IsStickFfbConnected));
        OnPropertyChanged(nameof(StickFfbStatusText));
    }

    private void TestStickGunFfb()
    {
        if (!Config.StickFfb.Enabled)
            Config.StickFfb.Enabled = true;
        if (_engine.IsEmergencyParked)
            _engine.ClearEmergencyPark();

        _engine.TriggerTestStickGunBurst();
        SaveBanner = "Testing MOZA AB9 / Stick FFB — Machine Gun Recoil Burst!";
    }

    private void TestStickMissileFfb()
    {
        if (!Config.StickFfb.Enabled)
            Config.StickFfb.Enabled = true;
        if (_engine.IsEmergencyParked)
            _engine.ClearEmergencyPark();

        _engine.TriggerTestStickMissileKick();
        SaveBanner = "Testing MOZA AB9 / Stick FFB — Missile Ejection & Rocket Whoosh!";
    }

    private static double ToCenterBar(float val, float maxAbs) =>
        System.Math.Clamp(50.0 + (val / maxAbs) * 50.0, 0.0, 100.0);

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

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        Config.Hotas.PropertyChanged -= OnHotasPropertyChanged;
        Config.StickFfb.PropertyChanged -= OnStickFfbPropertyChanged;
        Config.Impact.PropertyChanged -= OnImpactPropertyChanged;
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _audioImpactMonitor.Dispose();
        _screenImpactCapture.Dispose();
        Config.SaveActiveShipHotasProfile(_selectedGameProfile.Id);
        Config.Save(_configPath);
        _engine.Dispose();
        _inputReader.Dispose();
    }
}
