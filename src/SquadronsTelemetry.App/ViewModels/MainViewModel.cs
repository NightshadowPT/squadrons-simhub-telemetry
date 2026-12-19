using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Protocol;
using SquadronsTelemetry.Core.Sources;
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
    private readonly WindowsInputReader _inputReader;
    private readonly MatrixMemoryScanner _scanner = new();

    private CancellationTokenSource? _scanCts;
    private List<MatrixCandidate> _rawCandidates = new();

    public MainViewModel()
    {
        _configPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SquadronsSimHubBridge",
            "config.json");

        Config = AppConfig.Load(_configPath);
        // Always start in Safe Standby (platform flat) on every launch
        Config.SimHub.OutputEnabled = false;

        // Auto-resolve .simdef path and load signatures if already synced
        if (string.IsNullOrWhiteSpace(Config.SimHub.DefinitionFilePath) || !File.Exists(Config.SimHub.DefinitionFilePath))
            Config.SimHub.DefinitionFilePath = SimHubInstallerService.FindDefaultSimDefPath();

        LoadSignaturesFromSimDef();

        _inputReader = new WindowsInputReader();
        _memorySource = new SquadronsMemorySource(() => Config.MemoryProfile, () => Config.Tuning);
        _flightModelSource = new FlightModelTelemetrySource(_inputReader, () => Config.Hotas);
        _simSource = new SimulatorTelemetrySource();

        _engine = new TelemetryEngine(Config);
        _engine.RegisterSource(_memorySource);
        _engine.RegisterSource(_flightModelSource);
        _engine.RegisterSource(_simSource);

        // Commands
        ToggleOutputCommand = new RelayCommand(ToggleOutput);
        EmergencyParkCommand = new RelayCommand(ToggleEmergencyPark);
        RestoreSafeDefaultsCommand = new RelayCommand(RestoreSafeDefaults);
        SaveConfigCommand = new RelayCommand(SaveConfig);
        SyncSimHubCommand = new RelayCommand(async () => await SyncSimHubAsync(), () => !IsBusy);
        ReloadSimDefCommand = new RelayCommand(ReloadSimDef);
        ForceReResolveCommand = new RelayCommand(() => _memorySource.ForceReResolve());
        ScanMemoryCommand = new RelayCommand(async () => await ScanInitialAsync(), () => !IsScanning);
        FilterMemoryCommand = new RelayCommand(async () => await FilterMovingAsync(), () => !IsScanning && _rawCandidates.Count > 0);
        LockCandidateCommand = new RelayCommand(LockSelectedCandidate, () => SelectedCandidate != null);
        ClearDirectAddressCommand = new RelayCommand(ClearDirectAddress);
        RefreshDevicesCommand = new RelayCommand(RefreshInputDevices);
        ResetFlightAttitudeCommand = new RelayCommand(() => _flightModelSource.ResetFlightState());

        RefreshInputDevices();
        _engine.Start();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AppConfig Config { get; }
    public TelemetryEngine Engine => _engine;

    public Array SourceModes { get; } = new[]
    {
        TelemetrySourceMode.TestSimulator,
        TelemetrySourceMode.HotasFlightModel,
        TelemetrySourceMode.MemoryReader
    };

    public Array SimulatorManeuvers { get; } = Enum.GetValues(typeof(SimulatorManeuver));
    public IReadOnlyList<string> ShipPresetNames { get; } = FlightModelTelemetrySource.ShipPresets.Select(s => s.Name).ToList();
    public string[] AxisSlotNames { get; } = ["Axis 0 (X)", "Axis 1 (Y)", "Axis 2 (Z / Throttle)", "Axis 3 (Rz / Twist)", "Axis 4 (U)", "Axis 5 (V)"];

    public ObservableCollection<string> DetectedDevices { get; } = new();
    public ObservableCollection<MatrixCandidate> ScannerCandidates { get; } = new();

    public RelayCommand ToggleOutputCommand { get; }
    public RelayCommand EmergencyParkCommand { get; }
    public RelayCommand RestoreSafeDefaultsCommand { get; }
    public RelayCommand SaveConfigCommand { get; }
    public RelayCommand SyncSimHubCommand { get; }
    public RelayCommand ReloadSimDefCommand { get; }
    public RelayCommand ForceReResolveCommand { get; }
    public RelayCommand ScanMemoryCommand { get; }
    public RelayCommand FilterMemoryCommand { get; }
    public RelayCommand LockCandidateCommand { get; }
    public RelayCommand ClearDirectAddressCommand { get; }
    public RelayCommand RefreshDevicesCommand { get; }
    public RelayCommand ResetFlightAttitudeCommand { get; }

    // ── Active Source & Simulator Controls ────────────────────────────────────
    public TelemetrySourceMode ActiveSource
    {
        get => Config.ActiveSource;
        set
        {
            if (Config.ActiveSource != value)
            {
                _engine.SetActiveSource(value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsSimulatorMode));
                OnPropertyChanged(nameof(IsManualSimMode));
            }
        }
    }

    public bool IsSimulatorMode => ActiveSource == TelemetrySourceMode.TestSimulator;
    public bool IsManualSimMode => IsSimulatorMode && ActiveManeuver == SimulatorManeuver.ManualSliders;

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
    public double BoostPct => _liveFrame.BoostLevel * 100.0;
    public double EngineRpm => _liveFrame.EngineRpm;
    public double EngineRpmPct => _liveFrame.EngineMaxRpm > 0 ? (_liveFrame.EngineRpm / _liveFrame.EngineMaxRpm) * 100.0 : 0;
    public string GearText => _liveFrame.Gear;
    public string VehicleName => _liveFrame.VehicleName;
    public string SourceStatusText => _liveFrame.StatusMessage;

    public bool IsBoostActive => _liveFrame.BoostActive;
    public bool IsDriftActive => _liveFrame.DriftActive;
    public bool IsWeaponsFiring => _liveFrame.WeaponsFiring;
    public bool IsAbsPulseActive => _liveFrame.AbsPulse;

    public double ShakerFLPct => System.Math.Clamp(_liveFrame.SuspVelFL * 100.0, 0, 100);
    public double ShakerFRPct => System.Math.Clamp(_liveFrame.SuspVelFR * 100.0, 0, 100);
    public double ShakerRLPct => System.Math.Clamp(_liveFrame.SuspVelRL * 100.0, 0, 100);
    public double ShakerRRPct => System.Math.Clamp(_liveFrame.SuspVelRR * 100.0, 0, 100);

    // Normalized 0..100 progress helpers for bidirectional HUD bars (50 = zero)
    public double PitchBar => ToCenterBar(_liveFrame.PitchDegrees, 90f);
    public double RollBar => ToCenterBar(_liveFrame.RollDegrees, 90f);
    public double YawRateBar => ToCenterBar(_liveFrame.YawRateDegPerSec, 150f);
    public double SurgeBar => ToCenterBar(_liveFrame.SurgeG, 3.0f);
    public double SwayBar => ToCenterBar(_liveFrame.SwayG, 3.0f);
    public double HeaveBar => ToCenterBar(_liveFrame.HeaveG, 3.0f);

    // Live HOTAS raw bars
    public double RawInputPitchBar => ToCenterBar(_liveInput.Pitch, 1f);
    public double RawInputRollBar => ToCenterBar(_liveInput.Roll, 1f);
    public double RawInputYawBar => ToCenterBar(_liveInput.Yaw, 1f);
    public double RawInputThrottlePct => _liveInput.Throttle * 100.0;
    public string RawInputDeviceName => _liveInput.ActiveDeviceName;

    // UDP & SimHub Stats
    public bool OutputEnabled => _engine.OutputState != TelemetryOutputState.Standby;

    public string OutputButtonText => _engine.OutputState switch
    {
        TelemetryOutputState.Transmitting => "STOP & LEVEL PLATFORM",
        TelemetryOutputState.StoppingToFlat => "PARKING TO FLAT...",
        _ => "SAFE STANDBY (ENGAGE UDP)"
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
    public bool HasValidSimHubSignatures => Config.SimHub.GameSignature != 0 && Config.SimHub.TelemetrySignature != 0;
    public string SignatureStatusText => HasValidSimHubSignatures
        ? $"SIMHUB SYNCED (0x{Config.SimHub.GameSignature:X8})"
        : "SIMHUB SYNC REQUIRED";

    public string GameSignatureHex
    {
        get => $"0x{Config.SimHub.GameSignature:X8}";
        set
        {
            if (TryParseUIntHex(value, out uint parsed))
            {
                Config.SimHub.GameSignature = parsed;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasValidSimHubSignatures));
                OnPropertyChanged(nameof(SignatureStatusText));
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
                OnPropertyChanged(nameof(HasValidSimHubSignatures));
                OnPropertyChanged(nameof(SignatureStatusText));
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
            ScanMemoryCommand.RaiseCanExecuteChanged();
            FilterMemoryCommand.RaiseCanExecuteChanged();
        }
    }

    private double _scanProgress;
    public double ScanProgress { get => _scanProgress; set { _scanProgress = value; OnPropertyChanged(); } }

    private string _scannerStatus = "Enter a flight mission (offline), then click '1. Scan Orthonormal Matrices'.";
    public string ScannerStatus { get => _scannerStatus; set { _scannerStatus = value; OnPropertyChanged(); } }

    private MatrixCandidate? _selectedCandidate;
    public MatrixCandidate? SelectedCandidate
    {
        get => _selectedCandidate;
        set { _selectedCandidate = value; OnPropertyChanged(); LockCandidateCommand.RaiseCanExecuteChanged(); }
    }

    private string _simHubSyncMessage = "Click '1-Click Sync & Install to SimHub' to compute exact signatures from your installed SimHub.Plugins.dll and register the game.";
    public string SimHubSyncMessage { get => _simHubSyncMessage; set { _simHubSyncMessage = value; OnPropertyChanged(); } }

    private string _saveBanner = string.Empty;
    public string SaveBanner { get => _saveBanner; set { _saveBanner = value; OnPropertyChanged(); } }

    /// <summary>
    /// Called at ~30-60 Hz from MainWindow's DispatcherTimer to refresh UI bindings smoothly.
    /// </summary>
    public TelemetryFrame[] RefreshLiveUi()
    {
        var (_, processed, stats) = _engine.GetSnapshot();
        _liveFrame = processed;
        _udpStats = stats;
        _liveInput = _flightModelSource.LastInput;

        // Notify live telemetry properties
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
        OnPropertyChanged(nameof(BoostPct));
        OnPropertyChanged(nameof(EngineRpm));
        OnPropertyChanged(nameof(EngineRpmPct));
        OnPropertyChanged(nameof(GearText));
        OnPropertyChanged(nameof(VehicleName));
        OnPropertyChanged(nameof(SourceStatusText));
        OnPropertyChanged(nameof(IsBoostActive));
        OnPropertyChanged(nameof(IsDriftActive));
        OnPropertyChanged(nameof(IsWeaponsFiring));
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
        OnPropertyChanged(nameof(RawInputDeviceName));
        OnPropertyChanged(nameof(UdpRateText));
        OnPropertyChanged(nameof(PacketsSentText));
        OnPropertyChanged(nameof(UdpEndpointText));
        OnPropertyChanged(nameof(MemoryAttachedInfo));
        OnPropertyChanged(nameof(IsSafetyLimiterEngaged));
        OnPropertyChanged(nameof(SafetyStatusText));
        OnPropertyChanged(nameof(OutputEnabled));
        OnPropertyChanged(nameof(OutputButtonText));

        return _engine.GetHistorySnapshot();
    }

    private void ToggleOutput()
    {
        if (_engine.OutputState == TelemetryOutputState.Transmitting)
        {
            _engine.BeginStopToFlat();
        }
        else if (_engine.OutputState == TelemetryOutputState.Standby)
        {
            _engine.EngageOutput();
        }
        else
        {
            // If user clicks again while StoppingToFlat, re-engage smoothly
            _engine.EngageOutput();
        }

        OnPropertyChanged(nameof(OutputEnabled));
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
        Config.Tuning.UseSpaceRollFolding = safe.UseSpaceRollFolding;
        Config.Tuning.MaxPitchAngleDeg = safe.MaxPitchAngleDeg;
        Config.Tuning.MaxRollAngleDeg = safe.MaxRollAngleDeg;
        Config.Tuning.MaxAngularRateDegPerSec = safe.MaxAngularRateDegPerSec;
        Config.Tuning.MaxAngleSlewDegPerSec = safe.MaxAngleSlewDegPerSec;
        Config.Tuning.MaxGForceClamp = safe.MaxGForceClamp;
        Config.Tuning.MaxAccelSlewGPerSec = safe.MaxAccelSlewGPerSec;
        Config.Tuning.SoftStartSeconds = safe.SoftStartSeconds;
        Config.Tuning.PositionSpikeThresholdMeters = safe.PositionSpikeThresholdMeters;
        Config.Tuning.HapticsStrength = safe.HapticsStrength;
        OnPropertyChanged(nameof(Config));
        SaveConfig();
        SaveBanner = "Conservative safe defaults restored";
    }

    private void SaveConfig()
    {
        Config.Save(_configPath);
        SaveBanner = $"Saved at {DateTime.Now:HH:mm:ss}";
    }

    private void LoadSignaturesFromSimDef()
    {
        var info = SimHubDefReader.TryRead(Config.SimHub.DefinitionFilePath);
        if (info != null && info.HasValidSignatures)
        {
            Config.SimHub.GameSignature = info.GameSignature;
            Config.SimHub.TelemetrySignature = info.TelemetrySignature;
            Config.SimHub.LayoutMajorVersion = info.LayoutMajorVersion;
            Config.SimHub.LayoutMinorVersion = info.LayoutMinorVersion;
        }
    }

    private void ReloadSimDef()
    {
        LoadSignaturesFromSimDef();
        OnPropertyChanged(nameof(GameSignatureHex));
        OnPropertyChanged(nameof(TelemetrySignatureHex));
        OnPropertyChanged(nameof(HasValidSimHubSignatures));
        OnPropertyChanged(nameof(SignatureStatusText));
        SimHubSyncMessage = HasValidSimHubSignatures
            ? $"Reloaded signatures from {Config.SimHub.DefinitionFilePath}."
            : "Loaded .simdef, but GameSignature/TelemetrySignature are 0. Run '1-Click Sync & Install to SimHub'.";
    }

    private async Task SyncSimHubAsync()
    {
        IsBusy = true;
        SimHubSyncMessage = "Running Sync-SimHubDefinition.ps1 against SimHub.Plugins.dll...";
        try
        {
            var result = await SimHubInstallerService.SyncAndInstallAsync(Config.SimHub);
            SimHubSyncMessage = result.Message;
            OnPropertyChanged(nameof(GameSignatureHex));
            OnPropertyChanged(nameof(TelemetrySignatureHex));
            OnPropertyChanged(nameof(HasValidSimHubSignatures));
            OnPropertyChanged(nameof(SignatureStatusText));
            if (result.Success)
                Config.Save(_configPath);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ScanInitialAsync()
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        IsScanning = true;
        ScanProgress = 0;
        ScannerStatus = "Scanning starwarssquadrons.exe heap for 4x4 orthonormal transform matrices...";

        try
        {
            var progress = new Progress<double>(p => ScanProgress = p * 100.0);
            var (candidates, status) = await _scanner.ScanInitialAsync(
                Config.MemoryProfile.ProcessName,
                Config.MemoryProfile.SwapFrostbiteXZAxes,
                progress,
                _scanCts.Token);

            _rawCandidates = candidates;
            ScannerCandidates.Clear();
            foreach (var c in candidates.Take(150))
                ScannerCandidates.Add(c);

            ScannerStatus = status;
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
        ScannerStatus = "Filtering candidates that moved smoothly with your ship...";

        try
        {
            var (filtered, status) = await _scanner.FilterMovingAsync(
                Config.MemoryProfile.ProcessName,
                _rawCandidates,
                Config.MemoryProfile.SwapFrostbiteXZAxes,
                ct: _scanCts.Token);

            _rawCandidates = filtered;
            ScannerCandidates.Clear();
            foreach (var c in filtered.Take(150))
                ScannerCandidates.Add(c);

            ScannerStatus = status;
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
        OnPropertyChanged(nameof(Config));
        ActiveSource = TelemetrySourceMode.MemoryReader;
        _memorySource.ForceReResolve();
        ScannerStatus = $"Locked live telemetry to {SelectedCandidate.AddressHex}!";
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

    private void RefreshInputDevices()
    {
        DetectedDevices.Clear();
        foreach (string dev in _inputReader.EnumerateDevices())
            DetectedDevices.Add(dev);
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
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        Config.Save(_configPath);
        _engine.Dispose();
    }
}
