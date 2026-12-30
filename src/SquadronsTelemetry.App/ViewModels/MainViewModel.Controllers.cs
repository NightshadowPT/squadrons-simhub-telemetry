using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using SquadronsTelemetry.Core.Diagnostics;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Windows.Input;

namespace SquadronsTelemetry.App.ViewModels;

public sealed partial class MainViewModel
{
    private bool _suppressControllersAutosave;

    // ── Per-Role Controller Selection Collections (Tab 3: Controllers) ────────
    public ObservableCollection<string> SelectableFlightStickDevices { get; } = new();
    public ObservableCollection<string> SelectableFlightThrottleDevices { get; } = new();
    public ObservableCollection<string> SelectableRacingWheelDevices { get; } = new();
    public ObservableCollection<string> SelectableRacingPedalsDevices { get; } = new();
    public ObservableCollection<string> SelectableRacingShifterDevices { get; } = new();

    // ── Live Resolved Hardware Status Labels & Semantic Flags ─────────────────
    public bool IsFlightStickResolved =>
        _inputReader.ResolveControllerName(Config.Controllers.FlightStickDevice, DirectInputButtonHub.ControllerHardwareRole.FlightStick) != null;

    public bool IsFlightThrottleResolved =>
        _inputReader.ResolveControllerName(Config.Controllers.FlightThrottleDevice, DirectInputButtonHub.ControllerHardwareRole.FlightThrottle) != null;

    public bool IsRacingWheelResolved =>
        _inputReader.ResolveControllerName(Config.Controllers.RacingWheelDevice, DirectInputButtonHub.ControllerHardwareRole.RacingWheel) != null;

    public bool IsRacingPedalsResolved =>
        _inputReader.ResolveControllerName(Config.Controllers.RacingPedalsDevice, DirectInputButtonHub.ControllerHardwareRole.RacingPedals) != null;

    public bool IsRacingShifterResolved =>
        _inputReader.ResolveControllerName(Config.Controllers.RacingShifterDevice, DirectInputButtonHub.ControllerHardwareRole.RacingShifter) != null;

    public string ResolvedFlightStickText =>
        _inputReader.ResolveControllerName(Config.Controllers.FlightStickDevice, DirectInputButtonHub.ControllerHardwareRole.FlightStick)
        ?? (ControllerAssignmentSettings.IsDisabledSelection(Config.Controllers.FlightStickDevice) ? "Disabled" : "Not detected (Connect USB controller)");

    public string ResolvedFlightThrottleText =>
        _inputReader.ResolveControllerName(Config.Controllers.FlightThrottleDevice, DirectInputButtonHub.ControllerHardwareRole.FlightThrottle)
        ?? (ControllerAssignmentSettings.IsDisabledSelection(Config.Controllers.FlightThrottleDevice) ? "Disabled" : "Not detected (Connect USB controller)");

    public string ResolvedRacingWheelText =>
        _inputReader.ResolveControllerName(Config.Controllers.RacingWheelDevice, DirectInputButtonHub.ControllerHardwareRole.RacingWheel)
        ?? (ControllerAssignmentSettings.IsDisabledSelection(Config.Controllers.RacingWheelDevice) ? "Disabled" : "Not detected (Connect USB controller)");

    public string ResolvedRacingPedalsText =>
        _inputReader.ResolveControllerName(Config.Controllers.RacingPedalsDevice, DirectInputButtonHub.ControllerHardwareRole.RacingPedals)
        ?? (ControllerAssignmentSettings.IsDisabledSelection(Config.Controllers.RacingPedalsDevice) ? "Disabled" : "Not detected (Connect USB controller)");

    public string ResolvedRacingShifterText =>
        _inputReader.ResolveControllerName(Config.Controllers.RacingShifterDevice, DirectInputButtonHub.ControllerHardwareRole.RacingShifter)
        ?? (ControllerAssignmentSettings.IsDisabledSelection(Config.Controllers.RacingShifterDevice) ? "Disabled" : "Not detected (Connect USB controller)");

    public string LiveShifterSlotText => _liveInput.ShifterActiveSlot > 0
        ? $"Active Shifter Slot: Gear / Input #{_liveInput.ShifterActiveSlot}"
        : "Active Shifter Slot: Neutral / Waiting for shift";

    public string SecondaryPedalsFfbStatusText => _stickFfbService.SecondaryPedalsStatusText;
    public bool IsSecondaryPedalsFfbConnected => _stickFfbService.IsSecondaryPedalsConnected;

    // ── Dynamic Section 2 Force Feedback UI Labels (Wheel & Pedals vs Stick) ──
    public string FfbSectionHeaderText => IsGroundVehicleGenre
        ? "2. WHEEL & PEDALS FORCE FEEDBACK"
        : "2. STICK FORCE FEEDBACK";

    public string FfbEnableCheckboxText => IsGroundVehicleGenre
        ? "Enable Wheel & Pedals FFB (Simagic Wheel & Pedals — keeps SimPro spring)"
        : "Enable Stick FFB (MOZA AB9 / AB6 — keeps MOZA spring)";

    public string FfbDeviceSelectorLabel => IsGroundVehicleGenre
        ? "Wheel FFB:"
        : "FFB Base:";

    public string FfbMasterGainLabel => IsGroundVehicleGenre
        ? $"Master Wheel FFB Strength: {Config.StickFfb.MasterGain:P0} (Safe 70% Cap)"
        : $"Master Stick FFB Strength: {Config.StickFfb.MasterGain:P0} (Safe 9 Nm Cap)";

    public string FfbEffectsSubheaderText => IsGroundVehicleGenre
        ? "EFFECTS (0.00x = OFF ON WHEEL & PEDALS)"
        : "EFFECTS (0.00x = OFF ON STICK)";

    public string FfbSpecificForceHeaderText => IsGroundVehicleGenre
        ? "WHEEL-SPECIFIC FORCE"
        : "STICK-SPECIFIC FORCE";

    public string FfbDynamicLoadLabel => IsGroundVehicleGenre
        ? $"Self-Aligning Cornering Load: {Config.StickFfb.DynamicGLoadGain:F2}x"
        : $"Dynamic G-Load Stick Weight: {Config.StickFfb.DynamicGLoadGain:F2}x";

    public string FfbInvertDirectionLabel => IsGroundVehicleGenre
        ? "Invert Steering Force Direction"
        : "Invert Pitch Recoil Direction";

    public string FfbTestBtn1Text => IsGroundVehicleGenre
        ? "Test Shift Kick"
        : "Test Gun Burst";

    public string FfbTestBtn2Text => IsGroundVehicleGenre
        ? "Test Curb / Crash Jolt"
        : "Test Missile Kick";

    public string FfbHardwareTipText => IsGroundVehicleGenre
        ? "SimPro Manager Tip: Keep DirectInput / Game FFB enabled in SimPro Manager and dial wheel strength here. Flight sticks (MOZA AB9) are strictly isolated and never energized in Racing mode. Simagic P-HPR pedal motors can also be driven via SimHub ShakeIt Motors."
        : "MOZA Cockpit Tip: Keep DirectInput / Composite Game FFB enabled in MOZA Cockpit (100%) and dial force here. Stick FFB only fires while Motion is enabled (except Test clicks).";

    // ── Diagnostic Log Path & Open Actions (Tab 5) ────────────────────────────
    public string DiagnosticLogPathText => AppDiagnosticsLogger.LogFilePath;

    public string GetDiagnosticsSummary() =>
        $"Game={_selectedGameProfile.Id} Source={_selectedConnectionOption.Mode} Tab={_selectedTabIndex} " +
        $"Output={_engine.OutputState} TestRig={_isTestRigMode} EStop={_engine.IsEmergencyParked} " +
        $"MameConn={_mameSource.IsHookConnected} FfbConn={_stickFfbService.IsConnected} AudioCap={_audioImpactMonitor.IsCapturing}";

    private void PopulateControllerRoleDropdowns()
    {
        var names = _inputReader.EnumerateSelectableControllerNames();

        _suppressControllersAutosave = true;
        try
        {
            string stick = string.IsNullOrWhiteSpace(Config.Controllers.FlightStickDevice)
                ? ControllerAssignmentSettings.DefaultFlightStickLabel
                : Config.Controllers.FlightStickDevice;
            string throttle = string.IsNullOrWhiteSpace(Config.Controllers.FlightThrottleDevice)
                ? ControllerAssignmentSettings.DefaultFlightThrottleLabel
                : Config.Controllers.FlightThrottleDevice;
            string wheel = string.IsNullOrWhiteSpace(Config.Controllers.RacingWheelDevice)
                ? ControllerAssignmentSettings.DefaultRacingWheelLabel
                : Config.Controllers.RacingWheelDevice;
            string pedals = string.IsNullOrWhiteSpace(Config.Controllers.RacingPedalsDevice)
                ? ControllerAssignmentSettings.DefaultRacingPedalsLabel
                : Config.Controllers.RacingPedalsDevice;
            string shifter = string.IsNullOrWhiteSpace(Config.Controllers.RacingShifterDevice)
                ? ControllerAssignmentSettings.DefaultRacingShifterLabel
                : Config.Controllers.RacingShifterDevice;

            PopulateRoleCollection(SelectableFlightStickDevices, ControllerAssignmentSettings.DefaultFlightStickLabel, stick, names);
            PopulateRoleCollection(SelectableFlightThrottleDevices, ControllerAssignmentSettings.DefaultFlightThrottleLabel, throttle, names);
            PopulateRoleCollection(SelectableRacingWheelDevices, ControllerAssignmentSettings.DefaultRacingWheelLabel, wheel, names);
            PopulateRoleCollection(SelectableRacingPedalsDevices, ControllerAssignmentSettings.DefaultRacingPedalsLabel, pedals, names);
            PopulateRoleCollection(SelectableRacingShifterDevices, ControllerAssignmentSettings.DefaultRacingShifterLabel, shifter, names);

            // Re-assert bound values so WPF ComboBox never displays blank after collection updates
            Config.Controllers.FlightStickDevice = stick;
            Config.Controllers.FlightThrottleDevice = throttle;
            Config.Controllers.RacingWheelDevice = wheel;
            Config.Controllers.RacingPedalsDevice = pedals;
            Config.Controllers.RacingShifterDevice = shifter;
        }
        finally
        {
            _suppressControllersAutosave = false;
        }

        NotifyResolvedControllerStatus();
    }

    private static void PopulateRoleCollection(
        ObservableCollection<string> target,
        string autoLabel,
        string currentSelection,
        IReadOnlyList<string> detectedNames)
    {
        var desired = new List<string> { autoLabel, ControllerAssignmentSettings.NoneLabel };
        foreach (string name in detectedNames)
        {
            if (!string.IsNullOrWhiteSpace(name) &&
                !desired.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                desired.Add(name);
            }
        }

        if (!string.IsNullOrWhiteSpace(currentSelection) &&
            !desired.Contains(currentSelection, StringComparer.OrdinalIgnoreCase))
        {
            desired.Add(currentSelection);
        }

        // Sync in-place without calling Clear() so WPF ComboBox SelectedItem is NEVER wiped to null
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(target[i], StringComparer.OrdinalIgnoreCase))
                target.RemoveAt(i);
        }
        for (int i = 0; i < desired.Count; i++)
        {
            string item = desired[i];
            int existingIdx = -1;
            for (int j = 0; j < target.Count; j++)
            {
                if (string.Equals(target[j], item, StringComparison.OrdinalIgnoreCase))
                {
                    existingIdx = j;
                    break;
                }
            }
            if (existingIdx < 0)
                target.Insert(Math.Min(i, target.Count), item);
            else if (existingIdx != i && i < target.Count)
                target.Move(existingIdx, i);
        }
    }

    private void NotifyResolvedControllerStatus()
    {
        OnPropertyChanged(nameof(IsFlightStickResolved));
        OnPropertyChanged(nameof(IsFlightThrottleResolved));
        OnPropertyChanged(nameof(IsRacingWheelResolved));
        OnPropertyChanged(nameof(IsRacingPedalsResolved));
        OnPropertyChanged(nameof(IsRacingShifterResolved));
        OnPropertyChanged(nameof(ResolvedFlightStickText));
        OnPropertyChanged(nameof(ResolvedFlightThrottleText));
        OnPropertyChanged(nameof(ResolvedRacingWheelText));
        OnPropertyChanged(nameof(ResolvedRacingPedalsText));
        OnPropertyChanged(nameof(ResolvedRacingShifterText));
        OnPropertyChanged(nameof(LiveShifterSlotText));
        OnPropertyChanged(nameof(SecondaryPedalsFfbStatusText));
        OnPropertyChanged(nameof(IsSecondaryPedalsFfbConnected));
    }

    private void NotifyDynamicFfbUiLabels()
    {
        OnPropertyChanged(nameof(FfbSectionHeaderText));
        OnPropertyChanged(nameof(FfbEnableCheckboxText));
        OnPropertyChanged(nameof(FfbDeviceSelectorLabel));
        OnPropertyChanged(nameof(FfbMasterGainLabel));
        OnPropertyChanged(nameof(FfbEffectsSubheaderText));
        OnPropertyChanged(nameof(FfbSpecificForceHeaderText));
        OnPropertyChanged(nameof(FfbDynamicLoadLabel));
        OnPropertyChanged(nameof(FfbInvertDirectionLabel));
        OnPropertyChanged(nameof(FfbTestBtn1Text));
        OnPropertyChanged(nameof(FfbTestBtn2Text));
        OnPropertyChanged(nameof(FfbHardwareTipText));
        OnPropertyChanged(nameof(SecondaryPedalsFfbStatusText));
        OnPropertyChanged(nameof(IsSecondaryPedalsFfbConnected));
    }

    private void OnControllersPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressControllersAutosave)
            return;

        SyncFfbRoutingForActiveGenre(ActiveEffectiveGenre.IsGroundVehicle(), syncFfbDeviceFromRole: true);
        SyncWinMmJoystickIndexFromSelectedRole();
        Config.SaveActiveControllersProfile(_selectedGameProfile.Id);
        NotifyResolvedControllerStatus();
        ScheduleDebouncedAutosave();
        AppDiagnosticsLogger.Info("CONTROLLERS", $"Controller assignment changed ({e.PropertyName}) for {_selectedGameProfile.Id}");
    }

    private void SyncWinMmJoystickIndexFromSelectedRole()
    {
        bool isRacing = ActiveEffectiveGenre.IsGroundVehicle();
        string primaryRoleDevice = isRacing
            ? Config.Controllers.RacingWheelDevice
            : Config.Controllers.FlightStickDevice;

        if (ControllerAssignmentSettings.IsDisabledSelection(primaryRoleDevice))
            return;

        string? resolvedName = ControllerAssignmentSettings.IsAutoSelection(primaryRoleDevice)
            ? _inputReader.ResolveControllerName(
                primaryRoleDevice,
                isRacing
                    ? DirectInputButtonHub.ControllerHardwareRole.RacingWheel
                    : DirectInputButtonHub.ControllerHardwareRole.FlightStick)
            : primaryRoleDevice;

        int winMmIndex = !string.IsNullOrWhiteSpace(resolvedName)
            ? _inputReader.FindWinMmIndexForDeviceName(resolvedName)
            : _inputReader.FindPreferredWinMmJoystickIndex(isRacing);

        if (winMmIndex >= 0 && Config.Hotas.JoystickIndex != winMmIndex)
        {
            _suppressHotasAutosave = true;
            try
            {
                Config.Hotas.JoystickIndex = winMmIndex;
            }
            finally
            {
                _suppressHotasAutosave = false;
            }
        }
    }

    private void SyncFfbRoutingForActiveGenre(bool isRacing, bool syncFfbDeviceFromRole = false)
    {
        _stickFfbService.SetRacingMode(isRacing);

        if (syncFfbDeviceFromRole)
        {
            _suppressTuningAutosave = true;
            try
            {
                if (isRacing)
                {
                    Config.StickFfb.PreferredDeviceName = ControllerAssignmentSettings.IsAutoSelection(Config.Controllers.RacingWheelDevice)
                        ? StickFfbSettings.AutoDetectWheelLabel
                        : (ControllerAssignmentSettings.IsDisabledSelection(Config.Controllers.RacingWheelDevice)
                            ? StickFfbSettings.AutoDetectWheelLabel
                            : Config.Controllers.RacingWheelDevice);

                    Config.StickFfb.SecondaryPedalsDeviceName = ControllerAssignmentSettings.IsAutoSelection(Config.Controllers.RacingPedalsDevice)
                        ? StickFfbSettings.AutoDetectPedalsLabel
                        : Config.Controllers.RacingPedalsDevice;
                }
                else
                {
                    Config.StickFfb.PreferredDeviceName = ControllerAssignmentSettings.IsAutoSelection(Config.Controllers.FlightStickDevice)
                        ? StickFfbSettings.AutoDetectDeviceLabel
                        : (ControllerAssignmentSettings.IsDisabledSelection(Config.Controllers.FlightStickDevice)
                            ? StickFfbSettings.AutoDetectDeviceLabel
                            : Config.Controllers.FlightStickDevice);
                }
            }
            finally
            {
                _suppressTuningAutosave = false;
            }
        }
        else if (isRacing)
        {
            // Ensure a racing profile never accidentally carries the Flight auto-detect label or a flight stick FFB device name
            string pref = Config.StickFfb.PreferredDeviceName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(pref) ||
                string.Equals(pref, StickFfbSettings.AutoDetectDeviceLabel, StringComparison.OrdinalIgnoreCase) ||
                pref.Contains("MOZA", StringComparison.OrdinalIgnoreCase) ||
                pref.Contains("AB9", StringComparison.OrdinalIgnoreCase) ||
                pref.Contains("AB6", StringComparison.OrdinalIgnoreCase))
            {
                _suppressTuningAutosave = true;
                try
                {
                    Config.StickFfb.PreferredDeviceName = ControllerAssignmentSettings.IsAutoSelection(Config.Controllers.RacingWheelDevice)
                        ? StickFfbSettings.AutoDetectWheelLabel
                        : Config.Controllers.RacingWheelDevice;
                }
                finally
                {
                    _suppressTuningAutosave = false;
                }
            }
        }

        RefreshFfbDevices();
        NotifyDynamicFfbUiLabels();
    }

    private void OpenLogsFolder()
    {
        try
        {
            Directory.CreateDirectory(AppDiagnosticsLogger.LogDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = AppDiagnosticsLogger.LogDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("LOGS", "Failed to open logs folder", ex);
            SaveBanner = $"Could not open logs folder: {ex.Message}";
        }
    }

    private void OpenLogFile()
    {
        try
        {
            string logFile = AppDiagnosticsLogger.LogFilePath;
            if (!File.Exists(logFile))
                AppDiagnosticsLogger.Info("LOGS", "Log file opened from UI.");
            Process.Start(new ProcessStartInfo
            {
                FileName = logFile,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Error("LOGS", "Failed to open log file", ex);
            SaveBanner = $"Could not open log file: {ex.Message}";
        }
    }
}
