using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Impact;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.App.ViewModels;

public sealed partial class MainViewModel
{
    public ObservableCollection<string> DetectedFfbDevices { get; } = new();

    public string TuningAutosaveStatus
    {
        get => _tuningAutosaveStatus;
        private set { _tuningAutosaveStatus = value; OnPropertyChanged(); }
    }

    // ── ButtKicker Hardware Layout Options ───────────────────────────────────
    public IReadOnlyList<EnumDisplayOption<ButtKickerLayoutMode>> ButtKickerLayoutOptions { get; } =
    [
        new(ButtKickerLayoutMode.SingleUnderSeat, "Single Under-Seat ButtKicker (Default)", "Symmetric mono mix with transient-priority soft-ducking & anti-clipping headroom limiter."),
        new(ButtKickerLayoutMode.MultiCorner, "Multi-Shaker Front/Rear / 4-Corner", "Directional FL/FR/RL/RR routing for dual or 4-corner bass shakers.")
    ];

    public bool IsSingleUnderSeatLayout => Config.Tuning.ButtKickerLayout == ButtKickerLayoutMode.SingleUnderSeat;

    public string ButtKickerLayoutHintText => IsSingleUnderSeatLayout
        ? "Mono symmetric routing (FL=FR=RL=RR) with smooth 40% transient-priority ducking & soft-knee headroom limiter for clean punch on one under-seat ButtKicker."
        : "Directional 4-corner routing (wing cannons FL/FR, thrusters RL/RR, asymmetric cornering tire scrub).";

    // ── Inline Per-Effect Test Bursts & Diagnostic Trace ─────────────────────
    public bool IsInlineTestActive => _engine.IsInlineTestActive;

    public string ActiveTestBurstText => _engine.ActiveTestBurst switch
    {
        InlineTestBurstKind.EngineSweep => "Engine Sweep",
        InlineTestBurstKind.GunBurst => "Gun Burst",
        InlineTestBurstKind.MissileLaunch => "Missile Launch",
        InlineTestBurstKind.AfterburnerBurst => "Afterburner",
        InlineTestBurstKind.DriftSkidBurst => "Drift / Skid",
        InlineTestBurstKind.HitImpact => "Hit Impact",
        _ => "Idle"
    };

    public string DiagnosticTraceBufferText => $"{_engine.DiagnosticTraceCount} / {TelemetryEngine.DiagnosticTraceCapacity} frames";

    // ── Stick FFB & Hybrid Impact Properties ─────────────────────────────────
    public bool IsStickFfbConnected => _stickFfbService.IsConnected;
    public string StickFfbStatusText => _stickFfbService.StatusText;
    public string StickFfbCueSummary => string.IsNullOrWhiteSpace(_liveFfbCommand.ActiveCueSummary) ? "IDLE" : _liveFfbCommand.ActiveCueSummary;
    public double StickFfbIntensityPct => System.Math.Clamp(_liveFfbCommand.VisualIntensity * 100.0, 0.0, 100.0);

    public Array ImpactDetectionModes { get; } = Enum.GetValues(typeof(ImpactDetectionMode));

    public IReadOnlyList<EnumDisplayOption<ImpactDetectionMode>> ImpactDetectionModeOptions { get; } =
    [
        new(ImpactDetectionMode.HybridConfirmed, "Hybrid Confirmed (Audio + Screen)", "Requires audio + screen confirmation or shield drop (zero music false hits)."),
        new(ImpactDetectionMode.HybridEither, "Either Sensor (Maximum Sensitivity)", "Triggers on either gated audio transient or screen damage flash."),
        new(ImpactDetectionMode.AudioOnly, "Audio Transient Only (VR & MAME)", "WASAPI loopback transient detection with self-fire ducking."),
        new(ImpactDetectionMode.ScreenOnly, "Screen Flash / Shield Bar Only", "100% immune to music and voice comms.")
    ];

    public bool IsHitImpactActive => _liveFrame.HitImpactIntensity > 0.08f || _liveFrame.CrashImpact > 0.08f || _liveImpactState.HitEnvelope01 > 0.08f;
    public double ImpactAudioPct => _liveImpactState.AudioTransientPct;
    public double ImpactScreenFlashPct => _liveImpactState.ScreenFlashPct;
    public double ImpactShieldFillPct => _liveImpactState.HasShieldBar ? _liveImpactState.ShieldFillPct : 0.0;
    public bool IsImpactSelfFireSuppressed => _liveImpactState.IsSelfFireSuppressed;
    public string ImpactAudioStatusText => FormatFriendlyAudioStatus(_audioImpactMonitor.StatusText);

    private static string FormatFriendlyAudioStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "Standby";
        if (raw.Contains("0x80070490", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("Element not found", StringComparison.OrdinalIgnoreCase))
        {
            return "No active Windows audio playback device detected";
        }
        return raw;
    }

    public string ImpactScreenStatusText => _screenImpactCapture.StatusText;
    public string ImpactLastHitReason => string.IsNullOrWhiteSpace(_liveImpactState.LastHitReason)
        ? "Monitoring — no impacts yet"
        : _liveImpactState.LastHitReason;
    public string ImpactShieldRegionSummary => GetActiveGameShieldRegion() is { IsValid: true } r
        ? $"Locked ({r.Left * 100f:F0}%, {r.Top * 100f:F0}% — {r.Width * 100f:F0}%×{r.Height * 100f:F0}%)  |  Fill: {(_liveImpactState.HasShieldBar ? $"{_liveImpactState.ShieldFillPct:F0}%" : "Waiting...")}"
        : "Not Set (Using Automatic 4-Edge Damage Flash)";

    // ── Debounced 500 ms Per-Game Tuning Auto-Save Handlers ──────────────────
    private void OnTuningPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is
            nameof(MotionTuningSettings.OutputGateMode) or
            nameof(MotionTuningSettings.CustomGameWindowOverride) or
            nameof(MotionTuningSettings.MotionToggleKeyVk) or
            nameof(MotionTuningSettings.MotionToggleButton) or
            nameof(MotionTuningSettings.MotionToggleJoystickIndex) or
            nameof(MotionTuningSettings.MotionToggleDeviceId) or
            nameof(MotionTuningSettings.MotionToggleDeviceName) or
            nameof(MotionTuningSettings.MotionHotkeyRequiresGameFocus) or null)
        {
            if (Config.Tuning.OutputGateMode != TelemetryOutputGateMode.ManualHotkey)
                _engine.SetManualMotionActive(false);

            UpdateForegroundFocusCache(force: true);
            OnPropertyChanged(nameof(IsIdleStandbyEnabled));
            OnPropertyChanged(nameof(UseManualMotionHotkey));
            OnPropertyChanged(nameof(IsManualHotkeyMode));
            OnPropertyChanged(nameof(IsManualMotionActive));
            OnPropertyChanged(nameof(MotionToggleBindButtonText));
            OnPropertyChanged(nameof(ManualMotionStatusBadgeText));
            OnPropertyChanged(nameof(ManualMotionStatusLevel));
            OnPropertyChanged(nameof(PauseSyncActive));
            OnPropertyChanged(nameof(PauseSyncButtonText));
            OnPropertyChanged(nameof(OutputGateLiveReadout));
            OnPropertyChanged(nameof(OutputGateStateLevel));
            OnPropertyChanged(nameof(OutputGatePillState));
            OnPropertyChanged(nameof(OutputGatePillText));
            OnPropertyChanged(nameof(ShowWindowOverrideRow));
        }

        if (e.PropertyName is
            nameof(MotionTuningSettings.ButtKickerLayout) or
            nameof(MotionTuningSettings.EnableEngineRpmVibration) or
            nameof(MotionTuningSettings.EnableBoostGearKick) or
            nameof(MotionTuningSettings.EnableWeaponAbsHaptics) or
            nameof(MotionTuningSettings.EnableSuspensionHaptics) or
            nameof(MotionTuningSettings.EnableSpeedRoadRumble) or null)
        {
            if (!_suppressTuningAutosave)
                Config.CaptureGlobalTactileHardwareFromTuning();
            OnPropertyChanged(nameof(IsSingleUnderSeatLayout));
            OnPropertyChanged(nameof(ButtKickerLayoutHintText));
        }

        NotifyAllEffectMuteProperties();

        if (_suppressTuningAutosave)
            return;

        ScheduleDebouncedAutosave();
    }

    private void OnStickFfbPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Config.StickFfb.Enabled)
            _stickFfbService.StopAll();

        if (e.PropertyName is nameof(StickFfbSettings.MasterGain) or null)
            OnPropertyChanged(nameof(FfbMasterGainLabel));
        if (e.PropertyName is nameof(StickFfbSettings.DynamicGLoadGain) or null)
            OnPropertyChanged(nameof(FfbDynamicLoadLabel));

        NotifyAllEffectMuteProperties();

        if (_suppressTuningAutosave)
            return;

        ScheduleDebouncedAutosave();
    }

    private void OnImpactPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        _audioImpactMonitor.SyncEnabled(Config.Impact.UsesAudio);
        OnPropertyChanged(nameof(AudioThresholdMarkerPct));
        OnPropertyChanged(nameof(ScreenFlashThresholdMarkerPct));
        OnPropertyChanged(nameof(ShieldDropThresholdMarkerPct));
        NotifyAllEffectMuteProperties();

        if (_suppressTuningAutosave)
            return;

        ScheduleDebouncedAutosave();
    }

    // ── Inline Per-Effect Test Burst Triggers ────────────────────────────────
    private void TriggerTestEngineSweep()
    {
        if (!EnsureNotEmergencyParkedForTest() || !EnsureTestTargetSelected()) return;
        _engine.TriggerTestEngineSweep();
        NotifyInlineTestBanner("Engine Sweep (2.0s)");
    }

    private void TriggerTestGunBurst()
    {
        if (!EnsureNotEmergencyParkedForTest() || !EnsureTestTargetSelected()) return;
        _engine.TriggerTestGunBurst();
        NotifyInlineTestBanner(IsGroundVehicleGenre ? "Gear Shift Kick (1.5s)" : "Gun Burst (1.5s)");
    }

    private void TriggerTestMissileLaunch()
    {
        if (!EnsureNotEmergencyParkedForTest() || !EnsureTestTargetSelected()) return;
        _engine.TriggerTestMissileLaunch();
        NotifyInlineTestBanner(IsGroundVehicleGenre ? "Curb / Brake Bump (1.4s)" : "Missile Launch (1.4s)");
    }

    private void TriggerTestAfterburnerBurst()
    {
        if (!EnsureNotEmergencyParkedForTest() || !EnsureTestTargetSelected()) return;
        _engine.TriggerTestAfterburnerBurst();
        NotifyInlineTestBanner(IsGroundVehicleGenre ? "Turbo Kick (1.8s)" : "Afterburner Burst (1.8s)");
    }

    private void TriggerTestDriftSkidBurst()
    {
        if (!EnsureNotEmergencyParkedForTest() || !EnsureTestTargetSelected()) return;
        _engine.TriggerTestDriftSkidBurst();
        NotifyInlineTestBanner(IsGroundVehicleGenre ? "Tire Skid Buffet (1.6s)" : "Drift / High-G Buffet (1.6s)");
    }

    private void TestHitImpact()
    {
        if (!EnsureNotEmergencyParkedForTest() || !EnsureTestTargetSelected()) return;
        if (!Config.Impact.Enabled)
        {
            SaveBanner = "Incoming Hit Detection is disabled — enable it in Hit Detector Sensors before testing Hit Impact.";
            return;
        }
        _engine.TriggerTestHitImpact();
        NotifyInlineTestBanner(IsGroundVehicleGenre ? "Crash / Hit Impact (1.2s)" : "Hit Impact (1.2s)");
    }

    private bool EnsureTestTargetSelected()
    {
        if (_engine.TestTargetMask == TelemetryEngine.InlineTestTargetMask.None)
        {
            SaveBanner = "Select at least one test target ([Motion], [FFB], or [ButtKicker]) before running effect tests.";
            return false;
        }
        return true;
    }

    private void CancelInlineTestBurst()
    {
        _engine.CancelTestBurst();
        OnPropertyChanged(nameof(IsInlineTestActive));
        OnPropertyChanged(nameof(ActiveTestBurstText));
        SaveBanner = "Inline effect test stopped.";
    }

    /// <summary>
    /// Enforces ISO 13850 deliberate E-Stop reset and StoppingToFlat interlock: clicking a Test button
    /// NEVER silently clears Soft E-Stop or fires actuators while the rig is leveling to flat.
    /// </summary>
    private bool EnsureNotEmergencyParkedForTest()
    {
        if (_engine.IsEmergencyParked)
        {
            SaveBanner = "SOFT E-STOP ACTIVE — Click 'Reset E-Stop to Standby' before running effect tests.";
            return false;
        }
        if (_engine.OutputState == TelemetryOutputState.StoppingToFlat)
        {
            SaveBanner = "LEVELING RIG — Wait until Standby finishes before running effect tests.";
            return false;
        }
        return true;
    }

    private void NotifyInlineTestBanner(string label)
    {
        OnPropertyChanged(nameof(IsInlineTestActive));
        OnPropertyChanged(nameof(ActiveTestBurstText));
        var targets = new List<string>(3);
        if (TestTargetMotion) targets.Add("Motion");
        if (TestTargetFfb) targets.Add("FFB");
        if (TestTargetButtKicker) targets.Add("ButtKicker");
        string targetList = string.Join(" + ", targets);
        SaveBanner = OutputEnabled
            ? $"Testing {label} on {targetList}..."
            : $"Standby — click START MOTION in top bar to preview {label} on {targetList}";
    }

    // ── Profile Export (.json), Import (.json) & 10s Diagnostic Trace ────────
    private void ExportProfileToJsonFile()
    {
        try
        {
            string tuningKey = GetActiveTuningProfileKey();
            string tuningName = GetActiveTuningProfileDisplayName();
            string safeFileKey = string.IsNullOrWhiteSpace(tuningKey)
                ? "profile"
                : tuningKey.Replace("::", "-", StringComparison.Ordinal);
            var dlg = new SaveFileDialog
            {
                Title = $"Export Tuning Profile — {tuningName}",
                Filter = "Motion Forge Profile (*.json)|*.json|All files (*.*)|*.*",
                DefaultExt = ".json",
                FileName = $"MotionForge-{safeFileKey}.json"
            };

            if (dlg.ShowDialog() != true)
                return;

            Config.SaveActiveGameTuningProfile(tuningKey, tuningName);
            string json = Config.ExportProfileJson(tuningKey);
            File.WriteAllText(dlg.FileName, json);
            SaveBanner = $"Exported profile to {Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            SaveBanner = $"Profile export failed: {ex.Message}";
        }
    }

    private void ImportProfileFromJsonFile()
    {
        try
        {
            string tuningKey = GetActiveTuningProfileKey();
            string tuningName = GetActiveTuningProfileDisplayName();
            var dlg = new OpenFileDialog
            {
                Title = $"Import Tuning Profile into {tuningName}",
                Filter = "Motion Forge Profile (*.json)|*.json|All files (*.*)|*.*",
                DefaultExt = ".json"
            };

            if (dlg.ShowDialog() != true)
                return;

            string json = File.ReadAllText(dlg.FileName);
            PerGameTuningProfile? imported;
            _suppressTuningAutosave = true;
            try
            {
                imported = Config.ImportProfileJson(json, tuningKey, applyImmediately: true);
            }
            finally
            {
                _suppressTuningAutosave = false;
            }

            if (imported == null)
            {
                SaveBanner = "Profile import failed: invalid or unreadable Motion Forge JSON file.";
                return;
            }

            _audioImpactMonitor.SyncEnabled(Config.Impact.UsesAudio);
            UpdateForegroundFocusCache(force: true);
            FlushAutosaveNow();

            OnPropertyChanged(nameof(Config));
            OnPropertyChanged(nameof(ImpactShieldRegionSummary));
            OnPropertyChanged(nameof(IsIdleStandbyEnabled));
            OnPropertyChanged(nameof(IsSingleUnderSeatLayout));
            OnPropertyChanged(nameof(ButtKickerLayoutHintText));
            OnPropertyChanged(nameof(OutputGateLiveReadout));
            SaveBanner = $"Imported tuning profile '{Path.GetFileName(dlg.FileName)}' into {tuningName}";
        }
        catch (Exception ex)
        {
            SaveBanner = $"Profile import failed: {ex.Message}";
        }
    }

    private void ExportDiagnosticTrace()
    {
        try
        {
            string tracesDir = Path.Combine(Path.GetDirectoryName(_configPath)!, "Traces");
            Directory.CreateDirectory(tracesDir);
            int sampleCount = _engine.DiagnosticTraceCount;
            string jsonPath = _engine.ExportDiagnosticTrace(tracesDir);

            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{jsonPath}\"")
                {
                    UseShellExecute = true
                });
            }
            catch
            {
                try
                {
                    Process.Start(new ProcessStartInfo(tracesDir) { UseShellExecute = true });
                }
                catch
                {
                    // Non-Windows or restricted shell fallback
                }
            }

            SaveBanner = $"Exported 10s diagnostic trace ({sampleCount} frames) → {Path.GetFileName(jsonPath)} + .csv";
        }
        catch (Exception ex)
        {
            SaveBanner = $"Diagnostic trace export failed: {ex.Message}";
        }
    }

    private void RestoreSafeDefaults()
    {
        string profileName = GetActiveTuningProfileDisplayName();
        var confirm = MessageBox.Show(
            $"Restore conservative safe defaults for \"{profileName}\"?\n\n" +
            "Only this game's Motion, FFB, ButtKicker, and Impact sliders will be reset (other games are unaffected).",
            "Motion Forge — Restore Safe Defaults",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes)
            return;

        _suppressTuningAutosave = true;
        try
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
            if (AppConfig.TryParseMameRomProfileKey(GetActiveTuningProfileKey(), out _) ||
                ActiveEffectiveGenre != _selectedGameProfile.Genre)
            {
                AppConfig.ApplyGenreSafetyDefaults(Config.Tuning, ActiveEffectiveGenre);
            }
            else
            {
                Config.Tuning.UseSpaceRollFolding = _selectedGameProfile.UseSpaceRollFolding;
                Config.Tuning.MaxPitchAngleDeg = _selectedGameProfile.DefaultMaxPitchDeg;
                Config.Tuning.MaxRollAngleDeg = _selectedGameProfile.DefaultMaxRollDeg;
                Config.Tuning.MaxGForceClamp = _selectedGameProfile.DefaultMaxGClamp;
            }
            Config.Tuning.MaxAngularRateDegPerSec = safe.MaxAngularRateDegPerSec;
            Config.Tuning.MaxAngleSlewDegPerSec = safe.MaxAngleSlewDegPerSec;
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
            // Global physical ButtKicker hardware layout & ShakeIt channel routing are never wiped by per-game reset
            Config.ApplyGlobalTactileHardwareToTuning();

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
        }
        finally
        {
            _suppressTuningAutosave = false;
        }

        NotifyAllEffectMuteProperties();
        OnPropertyChanged(nameof(IsSingleUnderSeatLayout));
        OnPropertyChanged(nameof(ButtKickerLayoutHintText));
        OnPropertyChanged(nameof(Config));
        SaveConfig();
        SaveBanner = $"Conservative safe defaults restored for {GetActiveTuningProfileDisplayName()}";
    }

    private NormalizedScreenRect? GetActiveGameShieldRegion() => _cachedActiveShieldRegion;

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
                SyncActiveFocusAndShieldSnapshots();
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
        SyncActiveFocusAndShieldSnapshots();
        _engine.ImpactDetector.Screen.ResetShieldTracker();
        FlushAutosaveNow();
        OnPropertyChanged(nameof(ImpactShieldRegionSummary));
        SaveBanner = $"Cleared Shield Bar region for {_selectedGameProfile.DisplayName} (using 4-Edge Damage Flash)";
    }

    private void RefreshFfbDevices()
    {
        bool isRacing = ActiveEffectiveGenre.IsGroundVehicle();
        string defaultLabel = isRacing
            ? StickFfbSettings.AutoDetectWheelLabel
            : StickFfbSettings.AutoDetectDeviceLabel;

        if (string.IsNullOrWhiteSpace(Config.StickFfb.PreferredDeviceName))
            Config.StickFfb.PreferredDeviceName = defaultLabel;

        string current = Config.StickFfb.PreferredDeviceName;

        var desired = new List<string>();
        foreach (string dev in _stickFfbService.EnumerateFfbDevices(isRacing))
        {
            if (!string.IsNullOrWhiteSpace(dev) &&
                !desired.Contains(dev, StringComparer.OrdinalIgnoreCase))
            {
                desired.Add(dev);
            }
        }

        if (!desired.Contains(current, StringComparer.OrdinalIgnoreCase))
            desired.Add(current);

        // Sync in-place without Clear() so WPF ComboBox SelectedItem is NEVER wiped to null
        for (int i = DetectedFfbDevices.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(DetectedFfbDevices[i], StringComparer.OrdinalIgnoreCase))
                DetectedFfbDevices.RemoveAt(i);
        }
        for (int i = 0; i < desired.Count; i++)
        {
            string item = desired[i];
            int existingIdx = -1;
            for (int j = 0; j < DetectedFfbDevices.Count; j++)
            {
                if (string.Equals(DetectedFfbDevices[j], item, StringComparison.OrdinalIgnoreCase))
                {
                    existingIdx = j;
                    break;
                }
            }
            if (existingIdx < 0)
                DetectedFfbDevices.Insert(Math.Min(i, DetectedFfbDevices.Count), item);
            else if (existingIdx != i && i < DetectedFfbDevices.Count)
                DetectedFfbDevices.Move(existingIdx, i);
        }

        Config.StickFfb.PreferredDeviceName = current;
        OnPropertyChanged(nameof(IsStickFfbConnected));
        OnPropertyChanged(nameof(StickFfbStatusText));
        OnPropertyChanged(nameof(SecondaryPedalsFfbStatusText));
        OnPropertyChanged(nameof(IsSecondaryPedalsFfbConnected));
    }

    private void TestStickGunFfb()
    {
        if (!EnsureNotEmergencyParkedForTest()) return;
        if (!Config.StickFfb.Enabled)
        {
            SaveBanner = "Force Feedback is disabled — enable Force Feedback above before running FFB tests.";
            return;
        }
        _stickFfbService.SetRacingMode(ActiveEffectiveGenre.IsGroundVehicle());
        _engine.TriggerTestStickGunBurst();
        SaveBanner = ActiveEffectiveGenre.IsGroundVehicle()
            ? "Testing Simagic Wheel & Pedals FFB — Gear Shift Kick!"
            : "Testing MOZA AB9 / Stick FFB — Machine Gun Recoil Burst!";
    }

    private void TestStickMissileFfb()
    {
        if (!EnsureNotEmergencyParkedForTest()) return;
        if (!Config.StickFfb.Enabled)
        {
            SaveBanner = "Force Feedback is disabled — enable Force Feedback above before running FFB tests.";
            return;
        }
        _stickFfbService.SetRacingMode(ActiveEffectiveGenre.IsGroundVehicle());
        _engine.TriggerTestStickMissileKick();
        SaveBanner = ActiveEffectiveGenre.IsGroundVehicle()
            ? "Testing Simagic Wheel & Pedals FFB — Curb / Hard Brake & Crash Jolt!"
            : "Testing MOZA AB9 / Stick FFB — Missile Ejection & Rocket Whoosh!";
    }

    // ── Live Incoming Hook Receiver Monitor (Pre-Filter Raw Telemetry) ───────
    public bool IsHookMonitorFrozen => _isHookMonitorFrozen;
    public string HookMonitorFreezeButtonText => _isHookMonitorFrozen ? "Frozen (Resume)" : "Live (Freeze)";

    public string HookRxStateLevel
    {
        get
        {
            if (!_liveRawFrame.IsDataValid)
                return "Waiting";
            if (_liveRawFrame.IsSessionPaused || !_liveRawFrame.IsSessionRunning)
                return "Paused";
            return "Receiving";
        }
    }

    public string HookRxBadgeText => HookRxStateLevel switch
    {
        "Receiving" => "RECEIVING",
        "Paused" => "PAUSED / MENU",
        _ => "WAITING"
    };

    public string HookRxTransportSummary
    {
        get
        {
            return _liveRawFrame.SourceMode switch
            {
                TelemetrySourceMode.MameTcpHook => _mameSource.IsHookConnected
                    ? $"MAME TCP :{(_mameSource.ConnectedPort > 0 ? _mameSource.ConnectedPort : Config.Hooks.MameTcpPort)}  •  ROM: {_mameSource.ActiveRomName} ({_mameSource.ActiveAdapterName} · {FormatGenreShortName(_mameSource.ActiveRomGenre)})  •  {_mameSource.PacketRateHz:F1} Hz  •  {_mameSource.PacketsReceived:N0} pkts  •  Inputs: {_mameSource.DetectedInputsSummary}" +
                      (_mameSource.ParseErrorCount > 0 ? $"  •  Err: {_mameSource.ParseErrorCount}" : string.Empty)
                    : $"MAME TCP scanning :{Config.Hooks.MameTcpPort + 1}–{Config.Hooks.MameTcpPort + 4} & :{Config.Hooks.MameTcpPort}  •  Waiting for MAME plugin  •  {_mameSource.PacketsReceived:N0} pkts",
                TelemetrySourceMode.MameHybridRacing => _mameSource.IsHookConnected
                    ? $"MAME HYBRID (Wheel/Pedals: {RawInputDeviceName} + MAME TCP :{(_mameSource.ConnectedPort > 0 ? _mameSource.ConnectedPort : Config.Hooks.MameTcpPort)})  •  ROM: {_mameSource.ActiveRomName}  •  {_mameSource.PacketRateHz:F1} Hz  •  Inputs: {_mameSource.DetectedInputsSummary}"
                    : $"MAME HYBRID (Wheel/Pedals: {RawInputDeviceName})  •  Waiting for MAME TCP :{Config.Hooks.MameTcpPort + 1}–{Config.Hooks.MameTcpPort + 4}",
                TelemetrySourceMode.ExternalHookUdp => _externalUdpSource.IsHookConnected
                    ? $"External UDP :{Config.Hooks.ExternalUdpPort}  •  {_externalUdpSource.LastGameName} ({_externalUdpSource.LastVehicleName})  •  {_externalUdpSource.PacketRateHz:F1} Hz  •  {_externalUdpSource.PacketsReceived:N0} pkts" +
                      (_externalUdpSource.ParseErrorCount > 0 ? $"  •  Err: {_externalUdpSource.ParseErrorCount}" : string.Empty)
                    : $"External UDP 127.0.0.1:{Config.Hooks.ExternalUdpPort}  •  Waiting for game hook  •  {_externalUdpSource.PacketsReceived:N0} pkts",
                TelemetrySourceMode.MemoryReader => $"Direct Memory Reader  •  {(_liveRawFrame.IsDataValid ? "Locked" : "Searching")}  •  {MemoryAttachedInfo}",
                TelemetrySourceMode.ControllerPhysics => $"Controller Physics  •  {RawInputDeviceName}  •  {_selectedGameProfile.DisplayName}",
                TelemetrySourceMode.TestSimulator => $"Test Rig Simulator  •  Maneuver: {ActiveManeuver}",
                _ => _liveRawFrame.SourceMode.ToString()
            };
        }
    }

    public double RawPitchDeg => _liveRawFrame.PitchDegrees;
    public double RawRollDeg => _liveRawFrame.RollDegrees;
    public double RawYawDeg => _liveRawFrame.YawDegrees;
    public double RawPitchRate => _liveRawFrame.PitchRateDegPerSec;
    public double RawRollRate => _liveRawFrame.RollRateDegPerSec;
    public double RawYawRate => _liveRawFrame.YawRateDegPerSec;
    public double RawSurgeG => _liveRawFrame.LocalSurgeMs2 / 9.80665;
    public double RawSwayG => _liveRawFrame.LocalSwayMs2 / 9.80665;
    public double RawHeaveG => _liveRawFrame.LocalHeaveMs2 / 9.80665;
    public double RawSpeedKmh => _liveRawFrame.SpeedKmh;
    public double RawThrottlePct => _liveRawFrame.Throttle * 100.0;
    public double RawBrakePct => _liveRawFrame.Brake * 100.0;
    public double RawEngineRpm => _liveRawFrame.EngineRpm;
    public string RawGearText => string.IsNullOrWhiteSpace(_liveRawFrame.Gear) ? "1" : _liveRawFrame.Gear;

    public string RawSessionFlagsText =>
        $"Valid: {(_liveRawFrame.IsDataValid ? "YES" : "NO")}  •  Running: {(_liveRawFrame.IsSessionRunning ? "YES" : "NO")}  •  Paused: {(_liveRawFrame.IsSessionPaused ? "YES" : "NO")}  •  Vehicle: {_liveRawFrame.VehicleName}";

    public string RawEventsSummaryText
    {
        get
        {
            var flags = new List<string>(6);
            if (_liveRawFrame.BoostActive) flags.Add("BOOST");
            if (_liveRawFrame.SkidIntensity > 0.05f) flags.Add($"SKID {_liveRawFrame.SkidIntensity * 100f:F0}%");
            else if (_liveRawFrame.DriftActive) flags.Add("DRIFT");
            if (_liveRawFrame.OffRoadIntensity > 0.05f) flags.Add($"OFF-ROAD {_liveRawFrame.OffRoadIntensity * 100f:F0}%");
            if (_liveRawFrame.CrashImpact > 0.05f) flags.Add($"CRASH {_liveRawFrame.CrashImpact * 100f:F0}%");
            if (_liveRawFrame.WeaponsFiring) flags.Add("GUNS");
            if (_liveRawFrame.MissileFired) flags.Add("MISSILE");
            if (_liveRawFrame.HitImpactIntensity > 0.05f) flags.Add($"HIT {_liveRawFrame.HitImpactIntensity * 100f:F0}%");
            return flags.Count > 0 ? string.Join(" · ", flags) : "None";
        }
    }

    public string HookRawPayloadText
    {
        get
        {
            if (_isHookMonitorFrozen)
                return _frozenRawPayload;

            return BuildCurrentHookRawPayloadText();
        }
    }

    public string MameLatestRawJsonText => string.IsNullOrWhiteSpace(_mameSource.LastRawPayload)
        ? $"Waiting for JSON lines on TCP 127.0.0.1:{Config.Hooks.MameTcpPort}..."
        : _mameSource.LastRawPayload;

    public string ExternalHookLatestRawJsonText => string.IsNullOrWhiteSpace(_externalUdpSource.LastRawPayload)
        ? $"Waiting for JSON packets on UDP 127.0.0.1:{Config.Hooks.ExternalUdpPort}..."
        : _externalUdpSource.LastRawPayload;

    private string BuildCurrentHookRawPayloadText()
    {
        switch (_liveRawFrame.SourceMode)
        {
            case TelemetrySourceMode.MameTcpHook:
                return MameLatestRawJsonText;

            case TelemetrySourceMode.MameHybridRacing:
                return $"[Wheel/Pedals: {RawInputDeviceName}] Steer={_liveInput.Roll:+0.00;-0.00;0.00} Gas={_liveInput.Throttle * 100f:F0}% Brake={_liveInput.Brake * 100f:F0}%\n" +
                       $"[MAME JSON] {MameLatestRawJsonText}";

            case TelemetrySourceMode.ExternalHookUdp:
                return ExternalHookLatestRawJsonText;

            case TelemetrySourceMode.MemoryReader:
                return $"[Memory] Valid={_liveRawFrame.IsDataValid} Running={_liveRawFrame.IsSessionRunning} | " +
                       $"Pitch={_liveRawFrame.PitchDegrees:+0.0;-0.0;0.0}° Roll={_liveRawFrame.RollDegrees:+0.0;-0.0;0.0}° Yaw={_liveRawFrame.YawDegrees:000.0}° | " +
                       $"G=({_liveRawFrame.LocalSurgeMs2 / 9.80665f:+0.00;-0.00;0.00}, {_liveRawFrame.LocalSwayMs2 / 9.80665f:+0.00;-0.00;0.00}, {_liveRawFrame.LocalHeaveMs2 / 9.80665f:+0.00;-0.00;0.00}) | " +
                       $"Speed={_liveRawFrame.SpeedKmh:F1} km/h | {_liveRawFrame.StatusMessage}";

            case TelemetrySourceMode.ControllerPhysics:
                return $"[Controls: {RawInputDeviceName}] Pitch={_liveInput.Pitch:+0.00;-0.00;0.00} Roll={_liveInput.Roll:+0.00;-0.00;0.00} Yaw={_liveInput.Yaw:+0.00;-0.00;0.00} " +
                       $"Thr={_liveInput.Throttle * 100f:F0}% Brk={_liveInput.Brake * 100f:F0}% | " +
                       $"Fire={(_liveInput.PrimaryFireHeld ? 1 : 0)} Aux={(_liveInput.AuxFireHeld ? 1 : 0)} Boost={(_liveInput.BoostHeld ? 1 : 0)} Drift={(_liveInput.DriftHeld ? 1 : 0)} | " +
                       $"Btns: {RawPressedButtonsText}";

            default:
                return $"[{_liveRawFrame.SourceMode}] Pitch={_liveRawFrame.PitchDegrees:+0.0;-0.0;0.0}° Roll={_liveRawFrame.RollDegrees:+0.0;-0.0;0.0}° Yaw={_liveRawFrame.YawDegrees:000.0}° | " +
                       $"G=({_liveRawFrame.LocalSurgeMs2 / 9.80665f:+0.00;-0.00;0.00}, {_liveRawFrame.LocalSwayMs2 / 9.80665f:+0.00;-0.00;0.00}, {_liveRawFrame.LocalHeaveMs2 / 9.80665f:+0.00;-0.00;0.00}) | " +
                       $"Speed={_liveRawFrame.SpeedKmh:F1} km/h | {_liveRawFrame.StatusMessage}";
        }
    }

    private void ToggleHookMonitorFreeze()
    {
        if (!_isHookMonitorFrozen)
        {
            _frozenRawPayload = BuildCurrentHookRawPayloadText();
            _isHookMonitorFrozen = true;
            SaveBanner = "Hook monitor frozen — inspect or copy raw incoming telemetry.";
        }
        else
        {
            _isHookMonitorFrozen = false;
            SaveBanner = "Hook monitor resumed live updates.";
        }

        OnPropertyChanged(nameof(IsHookMonitorFrozen));
        OnPropertyChanged(nameof(HookMonitorFreezeButtonText));
        OnPropertyChanged(nameof(HookRawPayloadText));
    }

    private void CopyHookRawPayload()
    {
        try
        {
            string text = HookRawPayloadText;
            if (!string.IsNullOrEmpty(text))
            {
                Clipboard.SetText(text);
                SaveBanner = "Copied raw incoming hook payload to clipboard.";
            }
        }
        catch
        {
            SaveBanner = "Could not access clipboard — select and press Ctrl+C in the payload box.";
        }
    }
}
