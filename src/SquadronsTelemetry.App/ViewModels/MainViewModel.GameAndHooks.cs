using System.Collections.ObjectModel;
using System.ComponentModel;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Sources;
using SquadronsTelemetry.Windows.Memory;
using SquadronsTelemetry.Windows.SimHub;

namespace SquadronsTelemetry.App.ViewModels;

public sealed partial class MainViewModel
{
    public string PerShipAutosaveStatus
    {
        get => _perShipAutosaveStatus;
        private set { _perShipAutosaveStatus = value; OnPropertyChanged(); }
    }

    // ── Game Selection (1:1 Tied to Game's Valid Hook + Per-Game / Per-MAME-Game Tuning Switch) ─
    public ObservableCollection<GameProfile> GameProfiles => _gameProfiles;

    public bool AutoSwitchRunningGame
    {
        get => Config.AutoSwitchRunningGame;
        set
        {
            if (Config.AutoSwitchRunningGame == value)
                return;
            Config.AutoSwitchRunningGame = value;
            OnPropertyChanged();
            ScheduleDebouncedAutosave();
        }
    }

    public GameProfile SelectedGameProfile
    {
        get => _selectedGameProfile;
        set
        {
            if (value == null || _selectedGameProfile.Id == value.Id)
                return;

            // Safety: ALWAYS stop motion cleanly (smooth park-to-flat -> Safe Standby) whenever the active game changes!
            bool stoppedMotionOnSwitch = false;
            if (_engine.OutputState == TelemetryOutputState.Transmitting)
            {
                _engine.BeginStopToFlat();
                stoppedMotionOnSwitch = true;
                OnPropertyChanged(nameof(OutputEnabled));
                OnPropertyChanged(nameof(IsOutputTransmitting));
                OnPropertyChanged(nameof(IsOutputStopping));
                OnPropertyChanged(nameof(OutputButtonText));
                OnPropertyChanged(nameof(SafetyStatusText));
                OnPropertyChanged(nameof(OutputGatePillState));
                OnPropertyChanged(nameof(OutputGatePillText));
                OnPropertyChanged(nameof(OutputGateLiveReadout));
                OnPropertyChanged(nameof(OutputGateStateLevel));
            }
            if (_isTestRigMode)
            {
                _isTestRigMode = false;
                OnPropertyChanged(nameof(IsTestRigMode));
                OnPropertyChanged(nameof(TestRigButtonText));
                OnPropertyChanged(nameof(IsManualSimMode));
            }

            string outgoingGameId = _selectedGameProfile.Id;
            string outgoingTuningKey = GetActiveTuningProfileKey();

            // Save outgoing game's active controller & role assignments before switching games
            Config.SaveActiveGameHotasProfile(outgoingGameId);

            _suppressControllersAutosave = true;
            try
            {
                Config.SwitchGameControllersProfile(outgoingGameId, value.Id, saveOutgoing: true);
            }
            finally
            {
                _suppressControllersAutosave = false;
            }

            // Switch per-game (or outgoing per-ROM MAME) Motion, FFB, and Impact tuning cleanly
            bool restoredTuning;
            _suppressTuningAutosave = true;
            try
            {
                restoredTuning = Config.SwitchGameTuningProfile(outgoingTuningKey, value.Id, saveOutgoing: true);
                if (!restoredTuning)
                {
                    // Apply genre-appropriate safety & hardware defaults for first-time visit to this game
                    // (Racing -> Simagic Wheel & Pedals FFB; Flight -> MOZA AB9 Stick FFB)
                    Config.Tuning.UseSpaceRollFolding = value.UseSpaceRollFolding;
                    Config.Tuning.MaxPitchAngleDeg = value.DefaultMaxPitchDeg;
                    Config.Tuning.MaxRollAngleDeg = value.DefaultMaxRollDeg;
                    Config.Tuning.MaxGForceClamp = value.DefaultMaxGClamp;
                    Config.StickFfb.Enabled = true;
                    Config.StickFfb.PreferredDeviceName = value.Genre.IsGroundVehicle()
                        ? StickFfbSettings.AutoDetectWheelLabel
                        : StickFfbSettings.AutoDetectDeviceLabel;
                    Config.StickFfb.EnablePedalHaptics = value.Genre.IsGroundVehicle();
                    // Ground-vehicle / MAME racing profiles already have native crash telemetry; keep space-combat
                    // audio/screen-flash Hit Detection OFF by default so bright arcade road curbs/synth music never cause phantom ButtKicker bumps.
                    Config.Impact.Enabled = !value.Genre.IsGroundVehicle();
                }
                // Always preserve global physical ButtKicker hardware layout & ShakeIt channel routing across games
                Config.ApplyGlobalTactileHardwareToTuning();
            }
            finally
            {
                _suppressTuningAutosave = false;
            }

            _selectedGameProfile = value;
            Config.ActiveGameId = value.Id;
            RecordRecentGame(value.Id);
            _activeTuningProfileKey = value.Id;
            _activeMameRomFamily = string.Empty;
            _hookMonitorUserPinned = false;
            _engine.SetManualMotionActive(false);
            SyncActiveFocusAndShieldSnapshots();
            OnPropertyChanged(nameof(UseManualMotionHotkey));
            OnPropertyChanged(nameof(IsManualHotkeyMode));
            OnPropertyChanged(nameof(IsManualMotionActive));
            OnPropertyChanged(nameof(ShowWindowOverrideRow));
            OnPropertyChanged(nameof(MotionToggleBindButtonText));
            OnPropertyChanged(nameof(ManualMotionStatusBadgeText));
            OnPropertyChanged(nameof(ManualMotionStatusLevel));

            // Restore last saved controller profile or initialize tailored Simagic / MOZA AB9+VKB STECS defaults
            RefreshVehiclePresetsForProfile(value, preserveExistingIfValid: false);
            EnsureRequiredDefaultsPopulated(value);
            PopulateControllerRoleDropdowns();
            SyncFfbRoutingForActiveGenre(value.Genre.IsGroundVehicle(), syncFfbDeviceFromRole: false);
            SyncWinMmJoystickIndexFromSelectedRole();

            // Populate memory profile defaults for this game
            Config.MemoryProfile.Name = value.DisplayName;
            Config.MemoryProfile.ProcessName = value.ProcessNames.FirstOrDefault() ?? "starwarssquadrons";
            Config.MemoryProfile.BaseOffsetHex = value.DefaultBaseOffsetHex;
            Config.MemoryProfile.PointerOffsetsHex = value.DefaultPointerOffsetsHex;
            Config.MemoryProfile.SwapFrostbiteXZAxes = value.SwapXZAxes;
            Config.MemoryProfile.MatrixLayout = TransformMatrixLayout.Auto;
            Config.MemoryProfile.DirectMatrixAddressHex = string.Empty;
            _memorySource.ForceReResolve();

            // 1:1 tie: restore last connection option for this game or default to RecommendedSource
            TelemetrySourceMode gameMode = ResolveModeForGame(value);
            _selectedConnectionOption = value.GetOptionOrDefault(gameMode);

            if (!_isTestRigMode)
                _engine.SetActiveSource(_selectedConnectionOption.Mode);

            // Restore last Test Rig maneuver for this game, or default cleanly to its genre
            ActiveManeuver = ResolveManeuverForGame(value);

            _flightModelSource.ResetFlightState();
            _engine.ImpactDetector.Screen.ResetShieldTracker();
            _audioImpactMonitor.SyncEnabled(Config.Impact.UsesAudio);
            UpdateForegroundFocusCache(force: true);
            FlushAutosaveNow();

            TuningAutosaveStatus = restoredTuning
                ? $"Loaded saved tuning profile for {value.DisplayName}"
                : $"Per-Game Tuning Auto-Save: Active ({value.DisplayName})";

            // If switching to a MAME profile while a ROM is already connected over TCP, immediately load that ROM's per-ROM profile
            SyncActiveMameRomTuningIfChanged();
            RebuildFilteredGamePickerItems();
            UpdateHookMonitorAutoExpansion();
            SquadronsTelemetry.Core.Diagnostics.AppDiagnosticsLogger.Info("GAME", $"Switched active game: {outgoingGameId} -> {value.Id} ({_selectedConnectionOption.Mode}, stoppedMotion={stoppedMotionOnSwitch})");

            OnPropertyChanged();
            OnPropertyChanged(nameof(GameConnectionOptions));
            OnPropertyChanged(nameof(SelectedConnectionOption));
            OnPropertyChanged(nameof(ImpactShieldRegionSummary));
            OnPropertyChanged(nameof(IsIdleStandbyEnabled));
            OnPropertyChanged(nameof(IsSingleUnderSeatLayout));
            OnPropertyChanged(nameof(ButtKickerLayoutHintText));
            OnPropertyChanged(nameof(OutputGateLiveReadout));
            OnPropertyChanged(nameof(ControlsPillState));
            OnPropertyChanged(nameof(ControlsPillText));
            OnPropertyChanged(nameof(DashboardVehicleLabel));
            OnPropertyChanged(nameof(ShowShieldBarPicker));
            OnPropertyChanged(nameof(AudioThresholdMarkerPct));
            OnPropertyChanged(nameof(ScreenFlashThresholdMarkerPct));
            OnPropertyChanged(nameof(ShieldDropThresholdMarkerPct));
            NotifyAllEffectMuteProperties();
            NotifyContextAwarePanelsAndLabels();
            OnPropertyChanged(nameof(Config));
            SaveBanner = stoppedMotionOnSwitch
                ? $"Switched to {value.DisplayName} — Motion safely stopped to flat"
                : $"Active Game: {value.DisplayName} → {_selectedConnectionOption.DisplayName}";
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

            var previousMode = _selectedConnectionOption.Mode;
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

            // When leaving a MAME bridge source while on a per-ROM profile, cleanly save it and restore the active MAME profile
            if (AppConfig.IsMameGameId(_selectedGameProfile.Id) &&
                UsesMameBridge(previousMode) &&
                !UsesMameBridge(value.Mode) &&
                AppConfig.TryParseMameRomProfileKey(_activeTuningProfileKey, out _))
            {
                _suppressTuningAutosave = true;
                try
                {
                    Config.SwitchGameTuningProfile(_activeTuningProfileKey, _selectedGameProfile.Id, saveOutgoing: true);
                }
                finally
                {
                    _suppressTuningAutosave = false;
                }
                _activeTuningProfileKey = _selectedGameProfile.Id;
                _activeMameRomFamily = string.Empty;
                FlushAutosaveNow();
                OnPropertyChanged(nameof(Config));
            }

            _engine.SetActiveSource(value.Mode);

            if (AppConfig.IsMameGameId(_selectedGameProfile.Id) &&
                UsesMameBridge(value.Mode))
            {
                SyncActiveMameRomTuningIfChanged();
            }

            ScheduleDebouncedAutosave();

            OnPropertyChanged();
            OnPropertyChanged(nameof(ControlsPillState));
            OnPropertyChanged(nameof(ControlsPillText));
            OnPropertyChanged(nameof(UseManualMotionHotkey));
            OnPropertyChanged(nameof(IsManualHotkeyMode));
            OnPropertyChanged(nameof(IsManualMotionActive));
            OnPropertyChanged(nameof(MotionToggleBindButtonText));
            OnPropertyChanged(nameof(ManualMotionStatusBadgeText));
            OnPropertyChanged(nameof(ManualMotionStatusLevel));
            OnPropertyChanged(nameof(PauseSyncActive));
            OnPropertyChanged(nameof(PauseSyncButtonText));
            NotifyContextAwarePanelsAndLabels();
            SaveBanner = $"Connection method: {value.DisplayName}";
        }
    }

    private static bool UsesMameBridge(TelemetrySourceMode mode) =>
        mode is TelemetrySourceMode.MameTcpHook or TelemetrySourceMode.MameHybridRacing;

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
                if (ActiveEffectiveGenre.IsGroundVehicle() &&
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
            OnPropertyChanged(nameof(ControlsPillState));
            OnPropertyChanged(nameof(ControlsPillText));
        }
    }

    public string TestRigButtonText => IsTestRigMode ? "TEST RIG: ON" : "TEST RIG MODE";
    public bool IsManualSimMode => IsTestRigMode && ActiveManeuver == SimulatorManeuver.ManualSliders;

    public string ActiveConnectionSummary => IsTestRigMode
        ? $"TEST RIG MODE ({ActiveManeuver}) — click 'TEST RIG: ON' in Tab 4 to return to {_selectedGameProfile.DisplayName}"
        : (AppConfig.IsMameGameId(_selectedGameProfile.Id) &&
           UsesMameBridge(_selectedConnectionOption.Mode) &&
           _mameSource.IsHookConnected
            ? (_selectedConnectionOption.Mode == TelemetrySourceMode.MameHybridRacing
                ? $"{ActiveEffectiveGenre.ToDisplayName()}  •  HYBRID: Wheel/Pedals + MAME {_mameSource.ActiveRomName} ({_mameSource.ActiveAdapterName})"
                : $"{ActiveEffectiveGenre.ToDisplayName()}  •  MAME: {_mameSource.ActiveRomName} ({_mameSource.ActiveAdapterName})")
            : $"{ActiveEffectiveGenre.ToDisplayName()}  •  {_selectedConnectionOption.DisplayName}");

    // ── Dynamic Genre Resolution (Live Multi-Genre MAME + Selected Game Profile) ──
    public GameGenre ActiveEffectiveGenre =>
        AppConfig.IsMameGameId(_selectedGameProfile.Id) &&
        UsesMameBridge(_selectedConnectionOption.Mode) &&
        _mameSource.IsHookConnected
            ? _mameSource.ActiveRomGenre
            : _selectedGameProfile.Genre;

    public string ActiveEffectiveGenreDisplayName => ActiveEffectiveGenre.ToDisplayName();
    public bool IsGroundVehicleGenre => ActiveEffectiveGenre.IsGroundVehicle();
    public bool IsMotorcycleGenre => ActiveEffectiveGenre == GameGenre.ArcadeMotorcycle;

    // ── Context-Aware Tab 2 Panel Visibility (ONLY show active game's hook!) ─
    public bool ShowMameHookPanel =>
        AppConfig.IsMameGameId(_selectedGameProfile.Id) &&
        UsesMameBridge(_selectedConnectionOption.Mode);

    public bool ShowAceCombatHookPanel =>
        (_selectedGameProfile.Id == "ace_combat_7" || _selectedGameProfile.Id == "ace_combat_8") &&
        _selectedConnectionOption.Mode == TelemetrySourceMode.ExternalHookUdp;

    public bool ShowWingCommanderSagaPanel =>
        _selectedGameProfile.Id == "wing_commander" &&
        _selectedConnectionOption.Mode == TelemetrySourceMode.ExternalHookUdp;

    public bool ShowMemoryReaderPanel =>
        _selectedConnectionOption.Mode == TelemetrySourceMode.MemoryReader;

    public bool ShowControllerPhysicsPanel =>
        _selectedConnectionOption.Mode is TelemetrySourceMode.ControllerPhysics or TelemetrySourceMode.MameHybridRacing;

    public bool ShowFlightAxes => !ActiveEffectiveGenre.IsGroundVehicle();
    public bool ShowBrakeAxis => ActiveEffectiveGenre != GameGenre.SpaceFlight;

    public string AceCombatHookHeader => _selectedGameProfile.Id == "ace_combat_8"
        ? "ACE COMBAT 8: WINGS OF THEVE — UE5 DIRECT TELEMETRY HOOK (EXPERIMENTAL)"
        : "ACE COMBAT 7: SKIES UNKNOWN — UE4SS DIRECT TELEMETRY HOOK";

    public string AceCombatHookSteps => _selectedGameProfile.Id == "ace_combat_8"
        ? "1. Install UE4SS (UE5 build) + LuaSocket into <Steam>\\steamapps\\common\\ACE COMBAT 8\\Game\\Binaries\\Win64\\\n" +
          "2. Click 'Open Hooks Folder' below, copy hooks\\unreal\\ac8_telemetry_hook.lua into ue4ss\\Mods\\SimHubTelemetry\\Scripts\\main.lua\n" +
          "3. Create an empty enabled.txt file inside ue4ss\\Mods\\SimHubTelemetry\\ and launch Ace Combat 8 (single-player)."
        : "1. Install UE4SS + LuaSocket into <Steam>\\steamapps\\common\\ACE COMBAT 7\\Game\\Binaries\\Win64\\\n" +
          "2. Click 'Open Hooks Folder' below, copy hooks\\unreal\\ac7_telemetry_hook.lua into ue4ss\\Mods\\SimHubTelemetry\\Scripts\\main.lua\n" +
          "3. Create an empty enabled.txt file inside ue4ss\\Mods\\SimHubTelemetry\\ and launch Ace Combat 7.";

    // ── Live Hook Diagnostics (MAME TCP & External Hook UDP) ─────────────────
    public bool IsMameHookConnected => _mameSource.IsHookConnected;

    public string MameActiveRomName => _mameSource.IsHookConnected && !string.IsNullOrWhiteSpace(_mameSource.ActiveRomName)
        ? _mameSource.ActiveRomName
        : "None";

    public string MameActiveAdapterName => _mameSource.IsHookConnected
        ? _mameSource.ActiveAdapterName
        : "None";

    public string MameActiveGenreText => _mameSource.IsHookConnected
        ? FormatGenreFriendlyName(_mameSource.ActiveRomGenre)
        : "None";

    public string MameActiveVehicleName => _mameSource.IsHookConnected
        ? _mameSource.ActiveVehicleName
        : "None";

    public string MamePacketRateText => $"{_mameSource.PacketRateHz:F1} Hz";
    public string MameDetectedInputsSummary => string.IsNullOrWhiteSpace(_mameSource.DetectedInputsSummary) ? "None" : _mameSource.DetectedInputsSummary;

    public string MameBundledAdapterCountText
    {
        get
        {
            int count = MamePluginInstallerService.CountBundledAdapters();
            return count > 0
                ? $"{count} Bundled games/*.lua Adapter{(count == 1 ? "" : "s")} + Universal Fallback"
                : "Modular games/*.lua Adapters + Universal Fallback";
        }
    }

    public string MameHookStatusText
    {
        get
        {
            int livePort = _mameSource.ConnectedPort > 0 ? _mameSource.ConnectedPort : Config.Hooks.MameTcpPort;
            return _mameSource.IsHookConnected
                ? $"CONNECTED — ROM: {MameActiveRomName} ({MameActiveAdapterName} · {MameActiveGenreText}) — {MamePacketRateText} on TCP :{livePort}"
                : $"Waiting for MAME (scanning TCP :{Config.Hooks.MameTcpPort + 1}–{Config.Hooks.MameTcpPort + 4} & legacy :{Config.Hooks.MameTcpPort}) — launch with: mame.exe -plugin simhub_bridge <rom>";
        }
    }

    public bool IsExternalHookConnected => _externalUdpSource.IsHookConnected;
    public string ExternalHookLastGameName => string.IsNullOrWhiteSpace(_externalUdpSource.LastGameName) ? "None" : _externalUdpSource.LastGameName;
    public string ExternalHookLastVehicleName => string.IsNullOrWhiteSpace(_externalUdpSource.LastVehicleName) ? "None" : _externalUdpSource.LastVehicleName;
    public string ExternalHookPacketRateText => $"{_externalUdpSource.PacketRateHz:F1} Hz";

    public string ExternalHookStatusText => _externalUdpSource.IsHookConnected
        ? $"CONNECTED — {ExternalHookLastGameName} / {ExternalHookLastVehicleName} ({ExternalHookPacketRateText} on UDP :{Config.Hooks.ExternalUdpPort})"
        : $"Listening on UDP 127.0.0.1:{Config.Hooks.ExternalUdpPort} — waiting for {_selectedGameProfile.DisplayName} hook";

    private static string FormatGenreFriendlyName(GameGenre genre) => genre switch
    {
        GameGenre.ArcadeRacing => "Arcade Racing",
        GameGenre.ArcadeMotorcycle => "Arcade Motorcycle",
        GameGenre.CombatJet => "Combat Jet / Flight",
        GameGenre.SpaceFlight => "Space Flight",
        _ => genre.ToDisplayName()
    };

    private static string FormatGenreShortName(GameGenre genre) => genre switch
    {
        GameGenre.ArcadeRacing => "Arcade Racing",
        GameGenre.ArcadeMotorcycle => "Motorcycle",
        GameGenre.CombatJet => "Combat Jet",
        GameGenre.SpaceFlight => "Space Flight",
        _ => genre.ToDisplayName()
    };

    private GameProfile ResolveOrRegisterMameProfile(
        string? romName,
        string? parentRom,
        string? gameName,
        GameGenre genre)
    {
        var resolved = GameProfileCatalog.ResolveMameGameProfile(
            romName,
            parentRom,
            gameName,
            genre,
            _gameProfiles);

        var existing = _gameProfiles.FirstOrDefault(p => p.Id.Equals(resolved.Id, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
            return existing;

        // Register brand-new unlisted MAME game in dropdown & persist so it remains selectable across restarts
        _gameProfiles.Add(resolved);
        if (!Config.CustomMameGames.Any(c => c != null && c.Id.Equals(resolved.Id, StringComparison.OrdinalIgnoreCase)))
        {
            Config.CustomMameGames.Add(new CustomMameGameEntry
            {
                Id = resolved.Id,
                RomFamily = resolved.MameRomFamily,
                DisplayName = GameProfileCatalog.CleanMameGameTitle(gameName, resolved.MameRomFamily),
                Genre = resolved.Genre
            });
            ScheduleDebouncedAutosave();
        }

        return resolved;
    }

    private void SyncActiveMameRomTuningIfChanged()
    {
        if (!_mameSource.IsHookConnected)
        {
            _lastAutoSelectedMameProfileId = null;
            return;
        }

        if (!AppConfig.IsMameGameId(_selectedGameProfile.Id) ||
            !UsesMameBridge(_selectedConnectionOption.Mode))
        {
            return;
        }

        string activeRom = _mameSource.ActiveRomName;
        if (string.IsNullOrWhiteSpace(activeRom) ||
            activeRom.StartsWith("Waiting", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        GameProfile targetProfile = ResolveOrRegisterMameProfile(
            activeRom,
            _mameSource.ActiveParentRom,
            _mameSource.ActiveGameName,
            _mameSource.ActiveRomGenre);

        // Auto-select this MAME game's own dedicated first-class profile whenever a new ROM connects or changes.
        // Using _lastAutoSelectedMameProfileId avoids fighting the user if they manually choose a different profile while the same ROM stays open.
        if (!string.Equals(targetProfile.Id, _lastAutoSelectedMameProfileId, StringComparison.OrdinalIgnoreCase))
        {
            _lastAutoSelectedMameProfileId = targetProfile.Id;
            bool shouldAutoSelect = Config.AutoSwitchRunningGame || AppConfig.IsGenericMameGameId(_selectedGameProfile.Id);
            if (shouldAutoSelect &&
                !string.Equals(_selectedGameProfile.Id, targetProfile.Id, StringComparison.OrdinalIgnoreCase))
            {
                SelectedGameProfile = targetProfile;
                NotifyAutoProfileSwitched(
                    _selectedGameProfile,
                    isMameDetection: true,
                    mameRomName: activeRom);
                string reportedTitle = !string.IsNullOrWhiteSpace(_mameSource.ActiveGameName)
                    ? _mameSource.ActiveGameName
                    : targetProfile.DisplayName;
                SaveBanner = $"MAME Auto-Selected Profile: {targetProfile.DisplayName} (ROM: {activeRom} — {reportedTitle})";
                return;
            }
        }

        string newRomFamily = _mameSource.ActiveRomFamily;
        if (!string.IsNullOrWhiteSpace(newRomFamily) &&
            !string.Equals(newRomFamily, _activeMameRomFamily, StringComparison.OrdinalIgnoreCase))
        {
            _activeMameRomFamily = newRomFamily;
            TuningAutosaveStatus = $"Per-Game Tuning Active: {_selectedGameProfile.DisplayName} (ROM: {activeRom})";
            OnPropertyChanged(nameof(ActiveConnectionSummary));
            OnPropertyChanged(nameof(MameActiveRomName));
            OnPropertyChanged(nameof(MameActiveVehicleName));
        }
    }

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
    public ObservableCollection<MatrixCandidate> ScannerCandidates { get; } = new();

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

    // ── 1-Click Listen-to-Bind Action Button & Throttle Axis State ───────────
    public bool IsListeningForBind => _listeningBindSlot != ActionBindSlot.None;
    public bool IsListeningBtn1 => _listeningBindSlot == ActionBindSlot.PrimaryFire;
    public bool IsListeningBtn2 => _listeningBindSlot == ActionBindSlot.Boost;
    public bool IsListeningBtn3 => _listeningBindSlot == ActionBindSlot.Drift;
    public bool IsListeningBtn4 => _listeningBindSlot == ActionBindSlot.AuxFire;
    public bool IsListeningThrottle => _listeningBindSlot == ActionBindSlot.ThrottleAxis;
    public bool IsListeningBrake => _listeningBindSlot == ActionBindSlot.BrakeAxis;
    public bool IsListeningMotionToggle => _listeningBindSlot == ActionBindSlot.MotionToggle;

    public string MotionToggleBindButtonText => IsListeningMotionToggle
        ? "PRESS KEY / HOTAS BTN..."
        : Config.Tuning.FormatMotionToggleHotkeyDisplay();

    public string MotionToggleHintText => IsListeningMotionToggle
        ? "Listening — press ANY keyboard key (except F12) or ANY button/hat on your HOTAS, throttle, wheel, or gamepad (Esc cancels, Del clears)..."
        : "Click the hotkey button to bind any keyboard key or USB HOTAS/wheel button. Starts flat in menus; press once in-game to enable motion, press again to pause for menus. (F12 stays reserved for Soft E-STOP.)";

    public string ThrottleBindButtonText => IsListeningThrottle
        ? "MOVE THROTTLE..."
        : HotasBindingSettings.FormatThrottleBindingDisplay(Config.Hotas.ThrottleDeviceName, Config.Hotas.ThrottleDirectInputAxisIndex);

    public string GasPedalBindButtonText => IsListeningThrottle
        ? "PRESS GAS PEDAL..."
        : (Config.Hotas.ThrottleDirectInputAxisIndex >= 0
            ? HotasBindingSettings.FormatThrottleBindingDisplay(Config.Hotas.ThrottleDeviceName, Config.Hotas.ThrottleDirectInputAxisIndex)
            : "Auto (Detect Gas Pedal)");

    public string BrakePedalBindButtonText => IsListeningBrake
        ? "PRESS BRAKE PEDAL..."
        : HotasBindingSettings.FormatBrakeBindingDisplay(Config.Hotas.BrakeDeviceName, Config.Hotas.BrakeDirectInputAxisIndex);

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
        ? (IsGroundVehicleGenre
            ? "Listening for Gas Pedal Axis — press your Gas pedal down firmly (Esc cancels)..."
            : "Listening for Throttle Axis — slide your VKB STECS / USB throttle lever forward or back (Esc cancels)...")
        : (IsListeningBrake
            ? "Listening for Brake Pedal Axis — press your Brake pedal down firmly (Esc cancels)..."
            : (IsListeningForBind
                ? $"Listening for {GetBindSlotDisplayName(_listeningBindSlot)} — press ANY button/hat on ANY USB controller (AB9, VKB STECS, Simagic, etc.) or keyboard key (Esc cancels)..."
                : "Click any action button below (or Detect Throttle/Pedal), then press a button/lever/pedal on ANY USB controller or keyboard key (auto-saves per game)."));

    // ── Genre-Aware Dynamic Labels (reacts live to ActiveEffectiveGenre across all 4 genres) ──
    public bool IsRacingGenre => ActiveEffectiveGenre.IsGroundVehicle();

    public string BoostOrNitroLabel => ActiveEffectiveGenre switch
    {
        GameGenre.ArcadeRacing => "TURBO",
        GameGenre.ArcadeMotorcycle => "TURBO",
        GameGenre.CombatJet => "AFTERBURN",
        _ => "BOOST"
    };

    public string DriftOrSkidLabel => ActiveEffectiveGenre switch
    {
        GameGenre.ArcadeRacing => "SKID",
        GameGenre.ArcadeMotorcycle => "LEAN",
        GameGenre.CombatJet => "HIGH-G",
        _ => "DRIFT"
    };

    public string WeaponOrOffRoadLabel => ActiveEffectiveGenre.IsGroundVehicle() ? "OFF-ROAD" : "GUNS";

    public string MissileOrShiftLabel => ActiveEffectiveGenre switch
    {
        GameGenre.ArcadeRacing => "SHIFT",
        GameGenre.ArcadeMotorcycle => "SHIFT",
        _ => "MISSILE"
    };

    public string BoostBarLabel => ActiveEffectiveGenre switch
    {
        GameGenre.ArcadeRacing => "SKID / SLIP",
        GameGenre.ArcadeMotorcycle => "LEAN / SLIP",
        GameGenre.CombatJet => "AFTERBURNER",
        _ => "BOOST CAP"
    };

    public string VehiclePresetLabel => ActiveEffectiveGenre switch
    {
        GameGenre.ArcadeRacing => "Car / Cabinet Preset (sends VehicleId to SimHub):",
        GameGenre.ArcadeMotorcycle => "Motorcycle Preset (sends VehicleId to SimHub):",
        GameGenre.CombatJet => "Fighter Jet Preset (sends VehicleId to SimHub):",
        _ => "Starfighter Preset (sends VehicleId to SimHub):"
    };

    public string RollOrSteerAxisLabel => IsMotorcycleGenre
        ? "Handlebar / Lean Axis Slot"
        : (IsRacingGenre ? "Steering Wheel Axis Slot" : "Roll Axis Slot");
    public string RollOrSteerInvertLabel => IsMotorcycleGenre
        ? "Invert Lean / Steering"
        : (IsRacingGenre ? "Invert Steering" : "Invert Roll");
    public string ThrottleOrGasAxisLabel => IsRacingGenre ? "Gas / Throttle Axis Slot" : "Throttle Axis Slot";
    public string ThrottleOrGasInvertLabel => IsRacingGenre ? "Invert Gas / Throttle" : "Invert Throttle";
    public string BrakeOrAirbrakeLabel => IsRacingGenre ? "Brake Pedal Axis Slot" : "Airbrake Axis Slot";
    public string Btn1Label => IsRacingGenre ? "Shift Up Btn" : "Primary Fire Btn";
    public string Btn2Label => IsRacingGenre ? "Turbo / Nitro Btn" : "Boost / AB Btn";
    public string Btn3Label => IsMotorcycleGenre ? "Lean / Skid Btn" : (IsRacingGenre ? "High Gear / Skid" : "Drift Btn");
    public string Btn4Label => IsRacingGenre ? "Shift Down Btn" : "Missiles / Fire 2";

    public string ShakerFLLabel => IsRacingGenre ? "FL ROAD / SKID (SUSP FL)" : "FL CANNON / MISSILE (SUSP FL)";
    public string ShakerFRLabel => IsRacingGenre ? "FR ROAD / SKID (SUSP FR)" : "FR CANNON / MISSILE (SUSP FR)";
    public string ShakerRLLabel => IsRacingGenre ? "RL BUTTKICKER (SUSP RL)" : "RL THRUSTER / HUM (SUSP RL)";
    public string ShakerRRLabel => IsRacingGenre ? "RR BUTTKICKER (SUSP RR)" : "RR THRUSTER / HUM (SUSP RR)";

    // Tab 3 Dynamic Effect Slider Labels (automatically switches between Flight/Space and Racing/Bike cues)
    public string EffectEngineRpmLabel => "Engine RPM Vibration";
    public string EffectPrimaryWeaponLabel => IsGroundVehicleGenre
        ? "Gear Shift / ABS Pulse"
        : "Primary Gun Recoil (Fire 1)";
    public string EffectMissileLabel => IsGroundVehicleGenre
        ? "Hard Brake / Curb Kick"
        : "Missile Launch (Fire 2)";
    public string EffectBoostKickLabel => ActiveEffectiveGenre switch
    {
        GameGenre.ArcadeRacing => "Turbo / Nitro Kick",
        GameGenre.ArcadeMotorcycle => "Turbo / Bike Boost Kick",
        GameGenre.CombatJet => "Afterburner Kick",
        _ => "Boost / Afterburner Kick"
    };
    public string EffectBoostSustainLabel => IsGroundVehicleGenre
        ? "Turbo / Nitro Sustain"
        : "Afterburner Sustain Vibration";
    public string EffectDriftSkidMotionLabel => ActiveEffectiveGenre switch
    {
        GameGenre.ArcadeRacing => "Car Skid Motion",
        GameGenre.ArcadeMotorcycle => "Bike Lean / Skid Motion",
        _ => "Drift / High-G Buffet"
    };
    public string EffectDriftSkidHapticsLabel => ActiveEffectiveGenre switch
    {
        GameGenre.ArcadeRacing => "Tire Skid / Drift Buffet",
        GameGenre.ArcadeMotorcycle => "Bike Lean / Skid Buffet",
        _ => "Drift / High-G Buffet"
    };
    public string EffectHitImpactLabel => IsGroundVehicleGenre
        ? "Crash / Collision Impact"
        : "Incoming Hit Impact";
    public string EffectRoadHapticsHeader => ActiveEffectiveGenre switch
    {
        GameGenre.ArcadeMotorcycle => "MOTORCYCLE & ROAD HAPTICS",
        GameGenre.ArcadeRacing => "RACING & ROAD HAPTICS",
        _ => "GROUND / RUNWAY HAPTICS"
    };
    public string EffectRoadRumbleLabel => IsGroundVehicleGenre
        ? "Road Rumble (Speed / Surface)"
        : "Speed / Road Texture Rumble";

    // ── Simulator Controls ────────────────────────────────────────────────────
    public SimulatorManeuver ActiveManeuver
    {
        get => _simSource.ActiveManeuver;
        set
        {
            if (_simSource.ActiveManeuver != value)
            {
                _simSource.ActiveManeuver = value;
                if (_selectedGameProfile != null)
                {
                    Config.PerGameLastManeuver[_selectedGameProfile.Id] = value;
                    ScheduleDebouncedAutosave();
                }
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

    // ── Memory Diagnostics & Scanner ──────────────────────────────────────────
    public string MemoryAttachedInfo => _memorySource.AttachedProcessId is int pid
        ? $"PID {pid} | Matrix: 0x{_memorySource.CurrentMatrixAddress.ToInt64():X12}"
        : "Not Attached";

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

    private string _mameInstallMessage = "Point to your MAME folder (containing mame.exe) and click '1-Click Configure MAME'.";
    public string MameInstallMessage { get => _mameInstallMessage; set { _mameInstallMessage = value; OnPropertyChanged(); } }

    private TelemetrySourceMode ResolveModeForGame(GameProfile profile)
    {
        if (Config.PerGameConnectionModes.TryGetValue(profile.Id, out var saved) &&
            profile.ConnectionOptions.Any(o => o.Mode == saved))
        {
            return saved;
        }
        return profile.RecommendedSource;
    }

    private SimulatorManeuver ResolveManeuverForGame(GameProfile profile)
    {
        if (Config.PerGameLastManeuver.TryGetValue(profile.Id, out var saved) &&
            Enum.IsDefined(saved))
        {
            return saved;
        }
        return profile.Genre.IsGroundVehicle()
            ? SimulatorManeuver.ArcadeCircuit
            : SimulatorManeuver.DogfightOrbit;
    }

    /// <summary>
    /// Guarantees every required selection (Output Gate, Impact Mode, Stick FFB device, WinMM axis slots)
    /// always has a valid default whenever no prior saved selection exists, while keeping saved selections intact.
    /// </summary>
    private void EnsureRequiredDefaultsPopulated(GameProfile profile)
    {
        if (!Enum.IsDefined(Config.Tuning.OutputGateMode))
            Config.Tuning.OutputGateMode = TelemetryOutputGateMode.OnlyWhenGameFocused;
        if (!Enum.IsDefined(Config.Impact.Mode))
            Config.Impact.Mode = ImpactDetectionMode.HybridConfirmed;
        if (string.IsNullOrWhiteSpace(Config.StickFfb.PreferredDeviceName))
            Config.StickFfb.PreferredDeviceName = StickFfbSettings.AutoDetectDeviceLabel;

        // Clamp WinMM axis slots to valid 0..5 ComboBox indices so no axis selector is ever blank
        Config.Hotas.PitchAxis = System.Math.Clamp(Config.Hotas.PitchAxis, 0, 5);
        Config.Hotas.RollAxis = System.Math.Clamp(Config.Hotas.RollAxis, 0, 5);
        Config.Hotas.YawAxis = System.Math.Clamp(Config.Hotas.YawAxis, 0, 5);
        Config.Hotas.ThrottleAxis = System.Math.Clamp(Config.Hotas.ThrottleAxis, 0, 5);
        Config.Hotas.BrakeAxis = System.Math.Clamp(Config.Hotas.BrakeAxis, 0, 5);

        if (!Config.PerGameConnectionModes.ContainsKey(profile.Id))
            Config.PerGameConnectionModes[profile.Id] = profile.RecommendedSource;
    }

    private void RefreshVehiclePresetsForProfile(GameProfile profile, bool preserveExistingIfValid)
    {
        VehiclePresetNames.Clear();
        foreach (var v in profile.Vehicles)
            VehiclePresetNames.Add(v.Name);

        int preferredJoyIdx = _inputReader.FindPreferredWinMmJoystickIndex(profile.Genre.IsGroundVehicle());
        _suppressHotasAutosave = true;
        bool restored;
        try
        {
            restored = Config.SwitchGameHotasProfile(
                outgoingGameId: string.Empty,
                targetGameId: profile.Id,
                saveOutgoing: false,
                defaultInvertPitch: profile.DefaultInvertPitch,
                defaultInvertRoll: profile.DefaultInvertRoll,
                genreDefaults: profile.Genre,
                preferredJoystickIndex: preferredJoyIdx);
        }
        finally
        {
            _suppressHotasAutosave = false;
        }

        PerShipAutosaveStatus = restored
            ? $"Auto-Save ON — Loaded profile for {profile.DisplayName}"
            : $"Auto-Save ON — Active game: {profile.DisplayName}";

        OnPropertyChanged(nameof(SelectedVehiclePresetName));
        NotifyActionBindingDisplayProperties();
    }

    private void NotifyContextAwarePanelsAndLabels()
    {
        _prevEffectiveGenre = ActiveEffectiveGenre;
        OnPropertyChanged(nameof(ActiveConnectionSummary));
        OnPropertyChanged(nameof(ActiveEffectiveGenre));
        OnPropertyChanged(nameof(ActiveEffectiveGenreDisplayName));
        OnPropertyChanged(nameof(IsGroundVehicleGenre));
        OnPropertyChanged(nameof(IsMotorcycleGenre));
        OnPropertyChanged(nameof(IsRacingGenre));
        OnPropertyChanged(nameof(ShowMameHookPanel));
        OnPropertyChanged(nameof(ShowAceCombatHookPanel));
        OnPropertyChanged(nameof(ShowWingCommanderSagaPanel));
        OnPropertyChanged(nameof(ShowShieldBarPicker));
        OnPropertyChanged(nameof(DashboardVehicleLabel));
        OnPropertyChanged(nameof(TestBtnPrimaryLabel));
        OnPropertyChanged(nameof(TestBtnSecondaryLabel));
        OnPropertyChanged(nameof(TestBtnBoostLabel));
        OnPropertyChanged(nameof(TestBtnDriftLabel));
        OnPropertyChanged(nameof(TestBtnHitLabel));
        UpdateHookMonitorAutoExpansion();
        OnPropertyChanged(nameof(ShowMemoryReaderPanel));
        OnPropertyChanged(nameof(ShowControllerPhysicsPanel));
        OnPropertyChanged(nameof(ShowFlightAxes));
        OnPropertyChanged(nameof(ShowBrakeAxis));
        OnPropertyChanged(nameof(AceCombatHookHeader));
        OnPropertyChanged(nameof(AceCombatHookSteps));
        OnPropertyChanged(nameof(MameBundledAdapterCountText));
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
        OnPropertyChanged(nameof(EffectEngineRpmLabel));
        OnPropertyChanged(nameof(EffectPrimaryWeaponLabel));
        OnPropertyChanged(nameof(EffectMissileLabel));
        OnPropertyChanged(nameof(EffectBoostKickLabel));
        OnPropertyChanged(nameof(EffectBoostSustainLabel));
        OnPropertyChanged(nameof(EffectDriftSkidMotionLabel));
        OnPropertyChanged(nameof(EffectDriftSkidHapticsLabel));
        OnPropertyChanged(nameof(EffectHitImpactLabel));
        OnPropertyChanged(nameof(EffectRoadHapticsHeader));
        OnPropertyChanged(nameof(EffectRoadRumbleLabel));
        NotifyDynamicFfbUiLabels();
        NotifyResolvedControllerStatus();
    }

    private void InstallMamePlugin()
    {
        var result = MamePluginInstallerService.InstallMamePlugin(Config.Hooks.MameInstallPath);
        MameInstallMessage = result.Message;
        OnPropertyChanged(nameof(MameBundledAdapterCountText));
        if (result.Success)
        {
            Config.Save(_configPath);
            SaveBanner = "MAME configured — simhub_bridge Lua plugin, game adapters & plugin.ini updated!";
        }
        RefreshMameHealthCheck();
    }

    private void OpenHooksFolder()
    {
        MamePluginInstallerService.OpenHooksFolderInExplorer();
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

        Config.SaveActiveGameHotasProfile(_selectedGameProfile.Id);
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

    private void StartBindBrakeAxis()
    {
        if (_listeningBindSlot == ActionBindSlot.BrakeAxis)
        {
            CancelBindListen("Brake pedal axis detection canceled.");
            return;
        }

        _inputReader.EndInputCapture();
        _bindBaseline = null;
        _inputReader.BeginThrottleAxisCapture();
        _listeningBindSlot = ActionBindSlot.BrakeAxis;
        _bindListenExpiresUtc = DateTime.UtcNow.AddSeconds(10.0);
        NotifyActionBindingDisplayProperties();
        SaveBanner = BindListenHintText;
    }

    private void ClearBindBrakeAxis()
    {
        if (_listeningBindSlot == ActionBindSlot.BrakeAxis)
        {
            _listeningBindSlot = ActionBindSlot.None;
            _inputReader.EndThrottleAxisCapture();
        }

        _suppressHotasAutosave = true;
        try
        {
            Config.Hotas.BrakeDeviceId = string.Empty;
            Config.Hotas.BrakeDeviceName = string.Empty;
            Config.Hotas.BrakeDirectInputAxisIndex = -1;
        }
        finally
        {
            _suppressHotasAutosave = false;
        }

        FlushAutosaveNow();
        NotifyActionBindingDisplayProperties();
        SaveBanner = $"Reset brake pedal axis to Auto (saved for {_selectedGameProfile.DisplayName})";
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
        string clearScope = slot == ActionBindSlot.MotionToggle ? _selectedGameProfile.DisplayName : Config.Hotas.ShipPresetName;
        SaveBanner = $"Cleared {GetBindSlotDisplayName(slot)} binding (saved for {clearScope})";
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
            CancelBindListen("F12 is reserved for Soft E-STOP and cannot be bound.");
            return false;
        }

        if (virtualKey == 0x1B) // Esc cancels
        {
            CancelBindListen("Binding canceled.");
            return true;
        }

        // Throttle & Brake axis capture only binds analog USB axes, not keyboard keys
        if (_listeningBindSlot is ActionBindSlot.ThrottleAxis or ActionBindSlot.BrakeAxis)
            return true;

        ActionBindSlot slot = _listeningBindSlot;
        _listeningBindSlot = ActionBindSlot.None;
        _bindBaseline = null;
        _inputReader.EndInputCapture();

        string keyScope = slot == ActionBindSlot.MotionToggle ? _selectedGameProfile.DisplayName : Config.Hotas.ShipPresetName;
        if (virtualKey == 0x2E || virtualKey == 0x08) // Del / Backspace clears
        {
            ApplyClearBind(slot);
            FlushAutosaveNow();
            NotifyActionBindingDisplayProperties();
            SaveBanner = $"Cleared {GetBindSlotDisplayName(slot)} binding (saved for {keyScope})";
            return true;
        }

        ApplyKeyBind(slot, virtualKey);
        FlushAutosaveNow();
        NotifyActionBindingDisplayProperties();
        string keyName = HotasBindingSettings.FormatVirtualKeyName(virtualKey);
        SaveBanner = $"Bound {GetBindSlotDisplayName(slot)} → Key: {keyName} (saved for {keyScope})";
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

        if (_listeningBindSlot is ActionBindSlot.ThrottleAxis or ActionBindSlot.BrakeAxis)
        {
            var movedAxis = _inputReader.PollCapturedThrottleAxis();
            if (movedAxis is not { } ax)
                return;

            bool isBrake = _listeningBindSlot == ActionBindSlot.BrakeAxis;
            _listeningBindSlot = ActionBindSlot.None;
            _inputReader.EndThrottleAxisCapture();

            _suppressHotasAutosave = true;
            try
            {
                if (isBrake)
                {
                    Config.Hotas.BrakeDeviceId = ax.DeviceGuid;
                    Config.Hotas.BrakeDeviceName = ax.DeviceName;
                    Config.Hotas.BrakeDirectInputAxisIndex = ax.AxisIndex;
                    if (ax.AxisIndex >= 0 && ax.AxisIndex < AxisSlotNames.Length)
                        Config.Hotas.BrakeAxis = ax.AxisIndex;
                }
                else
                {
                    Config.Hotas.ThrottleDeviceId = ax.DeviceGuid;
                    Config.Hotas.ThrottleDeviceName = ax.DeviceName;
                    Config.Hotas.ThrottleDirectInputAxisIndex = ax.AxisIndex;
                    if (ax.AxisIndex >= 0 && ax.AxisIndex < AxisSlotNames.Length)
                        Config.Hotas.ThrottleAxis = ax.AxisIndex;
                }
            }
            finally
            {
                _suppressHotasAutosave = false;
            }

            FlushAutosaveNow();
            NotifyActionBindingDisplayProperties();
            if (isBrake)
            {
                string brakeLabel = HotasBindingSettings.FormatBrakeBindingDisplay(ax.DeviceName, ax.AxisIndex);
                SaveBanner = $"Bound Brake Pedal Axis → {brakeLabel} (saved for {_selectedGameProfile.DisplayName})";
            }
            else
            {
                string label = HotasBindingSettings.FormatThrottleBindingDisplay(ax.DeviceName, ax.AxisIndex);
                SaveBanner = IsGroundVehicleGenre
                    ? $"Bound Gas Pedal Axis → {label} (saved for {_selectedGameProfile.DisplayName})"
                    : $"Bound Throttle Axis → {label} (saved for {Config.Hotas.ShipPresetName})";
            }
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

        string hitScope = slot == ActionBindSlot.MotionToggle ? _selectedGameProfile.DisplayName : Config.Hotas.ShipPresetName;
        if (hit.VirtualKey > 0)
        {
            if (hit.VirtualKey == 0x7B)
            {
                NotifyActionBindingDisplayProperties();
                SaveBanner = "F12 is reserved for Soft E-STOP and cannot be bound.";
                return;
            }

            ApplyKeyBind(slot, hit.VirtualKey);
            FlushAutosaveNow();
            NotifyActionBindingDisplayProperties();
            string keyName = HotasBindingSettings.FormatVirtualKeyName(hit.VirtualKey);
            SaveBanner = $"Bound {GetBindSlotDisplayName(slot)} → Key: {keyName} (saved for {hitScope})";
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
        SaveBanner = $"Bound {GetBindSlotDisplayName(slot)} → {display} (saved for {hitScope})";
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
                case ActionBindSlot.MotionToggle:
                    Config.Tuning.MotionToggleKeyVk = 0;
                    Config.Tuning.MotionToggleButton = buttonNumber;
                    Config.Tuning.MotionToggleJoystickIndex = joyIndexOverride;
                    Config.Tuning.MotionToggleDeviceId = deviceId;
                    Config.Tuning.MotionToggleDeviceName = deviceName;
                    SyncActiveFocusAndShieldSnapshots();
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
                case ActionBindSlot.MotionToggle:
                    // F12 is strictly reserved for Soft E-STOP
                    if (virtualKey == 0x7B)
                        return;
                    Config.Tuning.MotionToggleButton = 0;
                    Config.Tuning.MotionToggleJoystickIndex = -1;
                    Config.Tuning.MotionToggleDeviceId = string.Empty;
                    Config.Tuning.MotionToggleDeviceName = string.Empty;
                    Config.Tuning.MotionToggleKeyVk = virtualKey;
                    SyncActiveFocusAndShieldSnapshots();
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
                case ActionBindSlot.MotionToggle:
                    Config.Tuning.MotionToggleButton = 0;
                    Config.Tuning.MotionToggleJoystickIndex = -1;
                    Config.Tuning.MotionToggleDeviceId = string.Empty;
                    Config.Tuning.MotionToggleDeviceName = string.Empty;
                    Config.Tuning.MotionToggleKeyVk = 0;
                    _engine.SetManualMotionActive(false);
                    SyncActiveFocusAndShieldSnapshots();
                    break;
            }
        }
        finally
        {
            _suppressHotasAutosave = false;
        }
    }

    private void ResetMotionToggleHotkeyToDefault()
    {
        CancelBindListen();
        Config.Tuning.MotionToggleButton = 0;
        Config.Tuning.MotionToggleJoystickIndex = -1;
        Config.Tuning.MotionToggleDeviceId = string.Empty;
        Config.Tuning.MotionToggleDeviceName = string.Empty;
        Config.Tuning.MotionToggleKeyVk = MotionTuningSettings.DefaultMotionToggleKeyVk;
        SyncActiveFocusAndShieldSnapshots();
        FlushAutosaveNow();
        NotifyActionBindingDisplayProperties();
        SaveBanner = $"Reset Motion Toggle Hotkey to Key: F10 (saved for {_selectedGameProfile.DisplayName}).";
    }

    private static ActionBindSlot ParseBindSlot(object? parameter) => parameter?.ToString() switch
    {
        "1" => ActionBindSlot.PrimaryFire,
        "2" => ActionBindSlot.Boost,
        "3" => ActionBindSlot.Drift,
        "4" => ActionBindSlot.AuxFire,
        "MotionToggle" => ActionBindSlot.MotionToggle,
        _ => ActionBindSlot.None
    };

    private string GetBindSlotDisplayName(ActionBindSlot slot) => slot switch
    {
        ActionBindSlot.PrimaryFire => Btn1Label,
        ActionBindSlot.Boost => Btn2Label,
        ActionBindSlot.Drift => Btn3Label,
        ActionBindSlot.AuxFire => Btn4Label,
        ActionBindSlot.MotionToggle => "In-Game Motion Toggle Hotkey",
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
        OnPropertyChanged(nameof(IsListeningBrake));
        OnPropertyChanged(nameof(IsListeningMotionToggle));
        OnPropertyChanged(nameof(ThrottleBindButtonText));
        OnPropertyChanged(nameof(GasPedalBindButtonText));
        OnPropertyChanged(nameof(BrakePedalBindButtonText));
        OnPropertyChanged(nameof(Btn1BindingDisplay));
        OnPropertyChanged(nameof(Btn2BindingDisplay));
        OnPropertyChanged(nameof(Btn3BindingDisplay));
        OnPropertyChanged(nameof(Btn4BindingDisplay));
        OnPropertyChanged(nameof(MotionToggleBindButtonText));
        OnPropertyChanged(nameof(MotionToggleHintText));
        OnPropertyChanged(nameof(ManualMotionStatusBadgeText));
        OnPropertyChanged(nameof(ManualMotionStatusLevel));
        OnPropertyChanged(nameof(BindListenHintText));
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
        SaveBanner = $"Reset stick feel defaults for {_selectedGameProfile.DisplayName} (hardware axes/buttons preserved)";
    }

    private void RefreshInputDevices()
    {
        DetectedDevices.Clear();
        foreach (string dev in _inputReader.EnumerateDevices())
            DetectedDevices.Add(dev);
        PopulateControllerRoleDropdowns();
        SyncWinMmJoystickIndexFromSelectedRole();
        OnPropertyChanged(nameof(ControlsPillState));
        OnPropertyChanged(nameof(ControlsPillText));
    }
}
