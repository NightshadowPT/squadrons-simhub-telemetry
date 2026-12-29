using System.Collections.ObjectModel;
using System.Windows;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Windows.SystemIntegration;

namespace SquadronsTelemetry.App.ViewModels;

public sealed class GamePickerItem
{
    public bool IsGroupHeader { get; init; }
    public string GroupTitle { get; init; } = string.Empty;
    public GameProfile? Profile { get; init; }
    public string DisplayName => Profile?.DisplayName ?? GroupTitle;
    public string GenreBadge => Profile == null ? string.Empty : Profile.Genre switch
    {
        GameGenre.ArcadeRacing => "RACING",
        GameGenre.ArcadeMotorcycle => "BIKE",
        GameGenre.CombatJet => "JET",
        _ => "SPACE"
    };
    public bool IsFavorite { get; init; }
    public bool IsSelected { get; init; }
    public bool IsCustomMame { get; init; }
}

public sealed partial class MainViewModel
{
    // ── 4-Section Collapsible Sidebar Rail & Sub-Tab State ───────────────────
    private int _selectedGameSubTabIndex;
    private int _selectedTuningSubTabIndex;
    private bool _isGamePickerOpen;
    private string _gameSearchQuery = string.Empty;
    private bool _isHookMonitorExpanded;
    private bool _hookMonitorUserPinned;
    private readonly Dictionary<string, float> _unmutedEffectGainCache = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<GamePickerItem> FilteredGamePickerItems { get; } = new();

    public bool IsSidebarCollapsed
    {
        get => Config.IsSidebarCollapsed;
        set
        {
            if (Config.IsSidebarCollapsed == value)
                return;
            Config.IsSidebarCollapsed = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SidebarWidth));
            OnPropertyChanged(nameof(SidebarToggleTooltip));
            ScheduleDebouncedAutosave();
        }
    }

    public double SidebarWidth => IsSidebarCollapsed ? 62.0 : 214.0;
    public string SidebarToggleTooltip => IsSidebarCollapsed ? "Expand Navigation Rail" : "Collapse Navigation Rail";

    public bool IsNavDashboard => SelectedTabIndex == 0;
    public bool IsNavGameControllers => SelectedTabIndex == 1;
    public bool IsNavTuning => SelectedTabIndex == 2;
    public bool IsNavApps => SelectedTabIndex == 3;

    public int SelectedGameSubTabIndex
    {
        get => _selectedGameSubTabIndex;
        set
        {
            int clamped = System.Math.Clamp(value, 0, 1);
            if (_selectedGameSubTabIndex == clamped)
                return;
            if (IsListeningForBind)
                CancelBindListen();
            _selectedGameSubTabIndex = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsGameSubTabHookGate));
            OnPropertyChanged(nameof(IsGameSubTabControllers));
            if (clamped == 1)
                RefreshInputDevices();
        }
    }

    public bool IsGameSubTabHookGate => _selectedGameSubTabIndex == 0;
    public bool IsGameSubTabControllers => _selectedGameSubTabIndex == 1;

    public int SelectedTuningSubTabIndex
    {
        get => _selectedTuningSubTabIndex;
        set
        {
            int clamped = System.Math.Clamp(value, 0, 2);
            if (_selectedTuningSubTabIndex == clamped)
                return;
            _selectedTuningSubTabIndex = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsTuningSubTabMatrix));
            OnPropertyChanged(nameof(IsTuningSubTabAxisSafety));
            OnPropertyChanged(nameof(IsTuningSubTabSensors));
        }
    }

    public bool IsTuningSubTabMatrix => _selectedTuningSubTabIndex == 0;
    public bool IsTuningSubTabAxisSafety => _selectedTuningSubTabIndex == 1;
    public bool IsTuningSubTabSensors => _selectedTuningSubTabIndex == 2;

    public RelayCommand ToggleSidebarCommand { get; private set; } = null!;
    public RelayCommand SelectSectionCommand { get; private set; } = null!;
    public RelayCommand SelectGameSubTabCommand { get; private set; } = null!;
    public RelayCommand SelectTuningSubTabCommand { get; private set; } = null!;
    public RelayCommand OpenAxisSafetySubTabCommand { get; private set; } = null!;
    public RelayCommand OpenDashboardHookMonitorCommand { get; private set; } = null!;
    public RelayCommand ToggleHookMonitorExpandedCommand { get; private set; } = null!;

    // ── Grouped & Searchable Game Picker ─────────────────────────────────────
    public bool IsGamePickerOpen
    {
        get => _isGamePickerOpen;
        set
        {
            if (_isGamePickerOpen == value)
                return;
            _isGamePickerOpen = value;
            if (value)
                RebuildFilteredGamePickerItems();
            OnPropertyChanged();
        }
    }

    public string GameSearchQuery
    {
        get => _gameSearchQuery;
        set
        {
            string next = value ?? string.Empty;
            if (_gameSearchQuery == next)
                return;
            _gameSearchQuery = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasGameSearchQuery));
            RebuildFilteredGamePickerItems();
        }
    }

    public bool HasGameSearchQuery => !string.IsNullOrWhiteSpace(_gameSearchQuery);

    public RelayCommand ToggleGamePickerCommand { get; private set; } = null!;
    public RelayCommand ClearGameSearchCommand { get; private set; } = null!;
    public RelayCommand SelectGameProfileCommand { get; private set; } = null!;
    public RelayCommand ToggleFavoriteGameCommand { get; private set; } = null!;
    public RelayCommand RemoveCustomMameGameCommand { get; private set; } = null!;

    // ── State-Aware Expandable Hook Monitor & Clean Dashboard Label ──────────
    public bool IsHookMonitorExpanded
    {
        get => _isHookMonitorExpanded;
        set
        {
            if (_isHookMonitorExpanded == value)
                return;
            _isHookMonitorExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HookMonitorToggleLabel));
        }
    }

    public string HookMonitorToggleLabel => _isHookMonitorExpanded ? "Collapse Raw" : "Inspect Raw";

    public bool IsHookMonitorAttentionState =>
        !IsTestRigMode &&
        _selectedConnectionOption.Mode is TelemetrySourceMode.MameTcpHook or TelemetrySourceMode.MameHybridRacing or TelemetrySourceMode.ExternalHookUdp or TelemetrySourceMode.MemoryReader &&
        HookRxStateLevel != "Receiving";

    public string DashboardVehicleLabel
    {
        get
        {
            if (IsTestRigMode)
                return $"Test Rig ({ActiveManeuver})";
            if (_mameSource.IsHookConnected && !string.IsNullOrWhiteSpace(_mameSource.ActiveVehicleName) && _mameSource.ActiveVehicleName != "None")
                return _mameSource.ActiveVehicleName;
            if (_externalUdpSource.IsHookConnected && !string.IsNullOrWhiteSpace(_externalUdpSource.LastVehicleName) && _externalUdpSource.LastVehicleName != "None")
                return _externalUdpSource.LastVehicleName;
            return _selectedGameProfile.DisplayName;
        }
    }

    // ── Progressive Disclosure Output Gate Flags (Section 2A) ────────────────
    public bool ShowWindowOverrideRow =>
        Config.Tuning.OutputGateMode != TelemetryOutputGateMode.AlwaysWhenStarted;

    // ── Device-Isolated Test Bench Toggles & Genre-Aware Labels (Section 3A) ─
    public bool TestTargetMotion
    {
        get => (_engine.TestTargetMask & TelemetryEngine.InlineTestTargetMask.Motion) != 0;
        set
        {
            var mask = _engine.TestTargetMask;
            mask = value ? (mask | TelemetryEngine.InlineTestTargetMask.Motion) : (mask & ~TelemetryEngine.InlineTestTargetMask.Motion);
            _engine.TestTargetMask = mask;
            OnPropertyChanged();
        }
    }

    public bool TestTargetFfb
    {
        get => (_engine.TestTargetMask & TelemetryEngine.InlineTestTargetMask.Ffb) != 0;
        set
        {
            var mask = _engine.TestTargetMask;
            mask = value ? (mask | TelemetryEngine.InlineTestTargetMask.Ffb) : (mask & ~TelemetryEngine.InlineTestTargetMask.Ffb);
            _engine.TestTargetMask = mask;
            OnPropertyChanged();
        }
    }

    public bool TestTargetButtKicker
    {
        get => (_engine.TestTargetMask & TelemetryEngine.InlineTestTargetMask.ButtKicker) != 0;
        set
        {
            var mask = _engine.TestTargetMask;
            mask = value ? (mask | TelemetryEngine.InlineTestTargetMask.ButtKicker) : (mask & ~TelemetryEngine.InlineTestTargetMask.ButtKicker);
            _engine.TestTargetMask = mask;
            OnPropertyChanged();
        }
    }

    public string TestBtnEngineLabel => "Engine Sweep";
    public string TestBtnPrimaryLabel => IsGroundVehicleGenre ? "Gear Shift" : "Gun Burst";
    public string TestBtnSecondaryLabel => IsGroundVehicleGenre ? "Curb / Brake" : "Missile";
    public string TestBtnBoostLabel => IsGroundVehicleGenre ? "Turbo Kick" : "Afterburner";
    public string TestBtnDriftLabel => IsGroundVehicleGenre ? "Tire Skid" : "Drift / High-G";
    public string TestBtnHitLabel => IsGroundVehicleGenre ? "Crash / Hit" : "Hit Impact";

    public string ActiveSafetyLimitsSummaryText =>
        $"Pitch ±{Config.Tuning.MaxPitchAngleDeg:F0}°  ·  Roll ±{Config.Tuning.MaxRollAngleDeg:F0}°  ·  ±{Config.Tuning.MaxGForceClamp:F1} G  ·  {Config.Tuning.SmoothingHz:F0} Hz LPF";

    public bool ShowShieldBarPicker => !IsGroundVehicleGenre;

    // Threshold markers (0..100%) synced with the 3 Hit Detector sensitivity sliders
    public double AudioThresholdMarkerPct => System.Math.Clamp((1.0 - Config.Impact.AudioSensitivity) * 85.0 + 10.0, 8.0, 94.0);
    public double ScreenFlashThresholdMarkerPct => System.Math.Clamp((1.0 - Config.Impact.ScreenFlashSensitivity) * 85.0 + 10.0, 8.0, 94.0);
    public double ShieldDropThresholdMarkerPct => System.Math.Clamp(Config.Impact.ShieldDropThresholdPct * 4.5, 6.0, 94.0);

    // ── 1-Click Per-Cell Effect Matrix Mute Toggles (Preserves Saved Gain!) ──
    public RelayCommand ToggleMuteEffectCommand { get; private set; } = null!;

    public bool IsMotionEngineMuted => Config.Tuning.EngineRpmMotionStrength <= 0.005f;
    public bool IsMotionGunMuted => Config.Tuning.WeaponRecoilMotionStrength <= 0.005f;
    public bool IsMotionMissileMuted => Config.Tuning.MissileLaunchStrength <= 0.005f;
    public bool IsMotionBoostMuted => Config.Tuning.BoostMotionStrength <= 0.005f;
    public bool IsMotionBoostSustainMuted => Config.Tuning.BoostSustainMotionStrength <= 0.005f;
    public bool IsMotionDriftMuted => Config.Tuning.SkidMotionStrength <= 0.005f;
    public bool IsMotionHitMuted => Config.Impact.MotionHitStrength <= 0.005f;

    public bool IsFfbEngineMuted => Config.StickFfb.EngineAndBuffetGain <= 0.005f;
    public bool IsFfbGunMuted => Config.StickFfb.GunRecoilGain <= 0.005f;
    public bool IsFfbMissileMuted => Config.StickFfb.MissileKickGain <= 0.005f;
    public bool IsFfbBoostMuted => Config.StickFfb.BoostRumbleGain <= 0.005f;
    public bool IsFfbBoostSustainMuted => Config.StickFfb.BoostSustainGain <= 0.005f;
    public bool IsFfbDriftMuted => Config.StickFfb.BuffetGain <= 0.005f;
    public bool IsFfbHitMuted => Config.Impact.StickFfbHitStrength <= 0.005f;

    public bool IsBkEngineMuted => Config.Tuning.EngineRpmIntensity <= 0.005f;
    public bool IsBkGunMuted => Config.Tuning.WeaponShakerIntensity <= 0.005f;
    public bool IsBkMissileMuted => Config.Tuning.MissileShakerIntensity <= 0.005f;
    public bool IsBkBoostMuted => Config.Tuning.BoostShakerIntensity <= 0.005f;
    public bool IsBkBoostSustainMuted => Config.Tuning.BoostSustainShakerIntensity <= 0.005f;
    public bool IsBkDriftMuted => Config.Tuning.DriftBuffetShakerIntensity <= 0.005f;
    public bool IsBkHitMuted => Config.Impact.ButtKickerHitStrength <= 0.005f;

    // ── Global Tray, VR Voice Alerts & Diagnostics (Section 4 Apps & Settings) ─
    public bool MinimizeToSystemTray
    {
        get => Config.MinimizeToSystemTray;
        set
        {
            if (Config.MinimizeToSystemTray == value)
                return;
            Config.MinimizeToSystemTray = value;
            OnPropertyChanged();
            ScheduleDebouncedAutosave();
        }
    }

    public bool VoiceAlertGameSwitched
    {
        get => Config.VoiceAlertGameSwitched;
        set
        {
            if (Config.VoiceAlertGameSwitched == value)
                return;
            Config.VoiceAlertGameSwitched = value;
            OnPropertyChanged();
            ScheduleDebouncedAutosave();
        }
    }

    public bool VoiceAlertEmergencyStop
    {
        get => Config.VoiceAlertEmergencyStop;
        set
        {
            if (Config.VoiceAlertEmergencyStop == value)
                return;
            Config.VoiceAlertEmergencyStop = value;
            OnPropertyChanged();
            ScheduleDebouncedAutosave();
        }
    }

    public bool ShowProfileSwitchPopup
    {
        get => Config.ShowProfileSwitchPopup;
        set
        {
            if (Config.ShowProfileSwitchPopup == value)
                return;
            Config.ShowProfileSwitchPopup = value;
            OnPropertyChanged();
            ScheduleDebouncedAutosave();
        }
    }

    public event Action<AutoProfileSwitchNotification>? AutoProfileSwitched;

    public RelayCommand TestVoiceEStopCommand { get; private set; } = null!;
    public RelayCommand TestVoiceGameSwitchCommand { get; private set; } = null!;
    public RelayCommand TestProfileSwitchPopupCommand { get; private set; } = null!;
    public RelayCommand CopyDiagnosticsSummaryCommand { get; private set; } = null!;

    public TrayIconVisualState CurrentTrayVisualState
    {
        get
        {
            if (IsEmergencyParked)
                return TrayIconVisualState.EmergencyStop;
            if (IsOutputTransmitting)
                return (_engine.PauseSyncActive || _liveFrame.IsOutputGatedPaused)
                    ? TrayIconVisualState.Attention
                    : TrayIconVisualState.Live;
            if (!_simHubHealth.IsFullyConfigured || IsHookMonitorAttentionState)
                return TrayIconVisualState.Attention;
            return TrayIconVisualState.Standby;
        }
    }

    public string CurrentTrayTooltip
    {
        get
        {
            string state = CurrentTrayVisualState switch
            {
                TrayIconVisualState.EmergencyStop => "SOFT E-STOP LATCHED",
                TrayIconVisualState.Live => $"LIVE ({_selectedGameProfile.DisplayName})",
                TrayIconVisualState.Attention => IsOutputTransmitting ? $"PAUSED ({_selectedGameProfile.DisplayName})" : "Attention Needed",
                _ => $"Standby ({_selectedGameProfile.DisplayName})"
            };
            return $"Motion Forge {AppVersionText} — {state}";
        }
    }

    // ── Initialization Helper (called from MainViewModel constructor) ────────
    private void InitializeNavigationAndMatrixCommands()
    {
        ToggleSidebarCommand = new RelayCommand(() => IsSidebarCollapsed = !IsSidebarCollapsed);
        SelectSectionCommand = new RelayCommand(p =>
        {
            if (p != null && int.TryParse(p.ToString(), out int idx))
                SelectedTabIndex = System.Math.Clamp(idx, 0, 3);
        });
        SelectGameSubTabCommand = new RelayCommand(p =>
        {
            if (p != null && int.TryParse(p.ToString(), out int idx))
                SelectedGameSubTabIndex = idx;
        });
        SelectTuningSubTabCommand = new RelayCommand(p =>
        {
            if (p != null && int.TryParse(p.ToString(), out int idx))
                SelectedTuningSubTabIndex = idx;
        });
        OpenAxisSafetySubTabCommand = new RelayCommand(() =>
        {
            SelectedTabIndex = 2;
            SelectedTuningSubTabIndex = 1;
        });
        OpenDashboardHookMonitorCommand = new RelayCommand(() =>
        {
            _hookMonitorUserPinned = true;
            IsHookMonitorExpanded = true;
            SelectedTabIndex = 0;
        });
        ToggleHookMonitorExpandedCommand = new RelayCommand(() =>
        {
            _hookMonitorUserPinned = true;
            IsHookMonitorExpanded = !IsHookMonitorExpanded;
        });

        ToggleGamePickerCommand = new RelayCommand(() => IsGamePickerOpen = !IsGamePickerOpen);
        ClearGameSearchCommand = new RelayCommand(() => GameSearchQuery = string.Empty);
        SelectGameProfileCommand = new RelayCommand(p =>
        {
            if (p is GameProfile prof)
            {
                SelectedGameProfile = prof;
                IsGamePickerOpen = false;
                GameSearchQuery = string.Empty;
            }
            else if (p is GamePickerItem item && item.Profile != null)
            {
                SelectedGameProfile = item.Profile;
                IsGamePickerOpen = false;
                GameSearchQuery = string.Empty;
            }
        });
        ToggleFavoriteGameCommand = new RelayCommand(ToggleFavoriteGame);
        RemoveCustomMameGameCommand = new RelayCommand(RemoveCustomMameGame);

        ToggleMuteEffectCommand = new RelayCommand(ToggleMuteEffectCell);
        TestVoiceEStopCommand = new RelayCommand(() =>
        {
            _engine.SuppressAudioImpactForVoiceCue(1.5f);
            _voiceCuePlayer.PlayEmergencyStopCue(Config.Tuning.MotionHotkeyVoiceVolume);
        });
        TestVoiceGameSwitchCommand = new RelayCommand(() =>
        {
            _engine.SuppressAudioImpactForVoiceCue(1.5f);
            _voiceCuePlayer.PlayGameSwitchedCue(Config.Tuning.MotionHotkeyVoiceVolume);
        });
        TestProfileSwitchPopupCommand = new RelayCommand(() =>
        {
            bool isMame = AppConfig.IsMameGameId(_selectedGameProfile.Id);
            string? rom = isMame && _mameSource.IsHookConnected ? _mameSource.ActiveRomName : null;
            AutoProfileSwitched?.Invoke(new AutoProfileSwitchNotification(
                ProfileId: _selectedGameProfile.Id,
                ProfileName: _selectedGameProfile.DisplayName,
                SourceSummary: _selectedConnectionOption.DisplayName,
                IsMameDetection: isMame,
                MameRomName: rom,
                IsPreview: true));
        });
        CopyDiagnosticsSummaryCommand = new RelayCommand(CopyDiagnosticsSummaryToClipboard);

        RebuildFilteredGamePickerItems();
        UpdateHookMonitorAutoExpansion();
    }

    private void NotifyAutoProfileSwitched(GameProfile switchedProfile, bool isMameDetection, string? mameRomName = null)
    {
        if (Config.VoiceAlertGameSwitched)
        {
            _engine.SuppressAudioImpactForVoiceCue(1.2f);
            _voiceCuePlayer.PlayGameSwitchedCue(Config.Tuning.MotionHotkeyVoiceVolume);
        }

        if (Config.ShowProfileSwitchPopup)
        {
            AutoProfileSwitched?.Invoke(new AutoProfileSwitchNotification(
                ProfileId: switchedProfile.Id,
                ProfileName: switchedProfile.DisplayName,
                SourceSummary: _selectedConnectionOption.DisplayName,
                IsMameDetection: isMameDetection,
                MameRomName: mameRomName,
                IsPreview: false));
        }
    }

    private void RecordRecentGame(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId))
            return;
        Config.RecentGameIds.RemoveAll(id => string.Equals(id, gameId, StringComparison.OrdinalIgnoreCase));
        Config.RecentGameIds.Insert(0, gameId);
        if (Config.RecentGameIds.Count > 5)
            Config.RecentGameIds.RemoveRange(5, Config.RecentGameIds.Count - 5);
    }

    private void ToggleFavoriteGame(object? param)
    {
        string? gameId = param switch
        {
            string s => s,
            GameProfile p => p.Id,
            GamePickerItem i => i.Profile?.Id,
            _ => null
        };
        if (string.IsNullOrWhiteSpace(gameId))
            return;

        int existing = Config.FavoriteGameIds.FindIndex(id => string.Equals(id, gameId, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
            Config.FavoriteGameIds.RemoveAt(existing);
        else
            Config.FavoriteGameIds.Add(gameId);

        RebuildFilteredGamePickerItems();
        ScheduleDebouncedAutosave();
    }

    private void RemoveCustomMameGame(object? param)
    {
        string? gameId = param switch
        {
            string s => s,
            GameProfile p => p.Id,
            GamePickerItem i => i.Profile?.Id,
            _ => null
        };
        if (string.IsNullOrWhiteSpace(gameId))
            return;

        bool isCustom = Config.CustomMameGames.Any(c => c != null && string.Equals(c.Id, gameId, StringComparison.OrdinalIgnoreCase));
        if (!isCustom)
            return;

        Config.CustomMameGames.RemoveAll(c => c != null && string.Equals(c.Id, gameId, StringComparison.OrdinalIgnoreCase));
        Config.FavoriteGameIds.RemoveAll(id => string.Equals(id, gameId, StringComparison.OrdinalIgnoreCase));
        Config.RecentGameIds.RemoveAll(id => string.Equals(id, gameId, StringComparison.OrdinalIgnoreCase));

        var toRemove = _gameProfiles.FirstOrDefault(p => string.Equals(p.Id, gameId, StringComparison.OrdinalIgnoreCase));
        if (toRemove != null)
        {
            if (string.Equals(_selectedGameProfile.Id, gameId, StringComparison.OrdinalIgnoreCase))
                SelectedGameProfile = _gameProfiles[0];
            _gameProfiles.Remove(toRemove);
        }

        RebuildFilteredGamePickerItems();
        FlushAutosaveNow();
        SaveBanner = $"Removed dynamic MAME profile '{gameId}'.";
    }

    private void RebuildFilteredGamePickerItems()
    {
        FilteredGamePickerItems.Clear();
        string q = _gameSearchQuery.Trim();
        bool searching = !string.IsNullOrEmpty(q);

        var favSet = new HashSet<string>(Config.FavoriteGameIds, StringComparer.OrdinalIgnoreCase);
        var customSet = new HashSet<string>(Config.CustomMameGames.Where(c => c != null).Select(c => c.Id), StringComparer.OrdinalIgnoreCase);

        bool Matches(GameProfile p) =>
            !searching ||
            p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            p.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            p.MameRomFamily.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            p.Genre.ToDisplayName().Contains(q, StringComparison.OrdinalIgnoreCase);

        GamePickerItem MakeItem(GameProfile p) => new()
        {
            IsGroupHeader = false,
            Profile = p,
            IsFavorite = favSet.Contains(p.Id),
            IsSelected = string.Equals(p.Id, _selectedGameProfile.Id, StringComparison.OrdinalIgnoreCase),
            IsCustomMame = customSet.Contains(p.Id)
        };

        void AddGroup(string title, IEnumerable<GameProfile> items)
        {
            var list = items.Where(Matches).ToList();
            if (list.Count == 0)
                return;
            FilteredGamePickerItems.Add(new GamePickerItem { IsGroupHeader = true, GroupTitle = title });
            foreach (var p in list)
                FilteredGamePickerItems.Add(MakeItem(p));
        }

        // 1. Favorites
        var favorites = _gameProfiles.Where(p => favSet.Contains(p.Id)).ToList();
        AddGroup("★ FAVORITES", favorites);

        // 2. Recently played (when not searching)
        if (!searching)
        {
            var recents = Config.RecentGameIds
                .Where(id => !favSet.Contains(id))
                .Select(id => _gameProfiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)))
                .Where(p => p != null)
                .Cast<GameProfile>()
                .Take(3)
                .ToList();
            AddGroup("RECENTLY PLAYED", recents);
        }

        // 3. Space & Combat Flight (non-MAME)
        AddGroup("SPACE & COMBAT FLIGHT", _gameProfiles.Where(p => !AppConfig.IsMameGameId(p.Id)));

        // 4. MAME Racing & Bikes
        AddGroup("MAME RACING & BIKES", _gameProfiles.Where(p => AppConfig.IsMameGameId(p.Id) && p.Genre.IsGroundVehicle()));

        // 5. MAME Arcade Flight & Space
        AddGroup("MAME ARCADE FLIGHT & SPACE", _gameProfiles.Where(p => AppConfig.IsMameGameId(p.Id) && !p.Genre.IsGroundVehicle()));
    }

    private void UpdateHookMonitorAutoExpansion()
    {
        if (_hookMonitorUserPinned)
            return;

        bool shouldExpand = IsHookMonitorAttentionState;
        if (_isHookMonitorExpanded != shouldExpand)
        {
            _isHookMonitorExpanded = shouldExpand;
            OnPropertyChanged(nameof(IsHookMonitorExpanded));
            OnPropertyChanged(nameof(HookMonitorToggleLabel));
        }
    }

    private void ToggleMuteEffectCell(object? param)
    {
        string key = param?.ToString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(key))
            return;

        void ToggleValue(Func<float> getter, Action<float> setter, float defaultFallback)
        {
            float current = getter();
            if (current > 0.005f)
            {
                _unmutedEffectGainCache[key] = current;
                setter(0f);
            }
            else
            {
                float restore = _unmutedEffectGainCache.TryGetValue(key, out float cached) && cached > 0.005f
                    ? cached
                    : defaultFallback;
                setter(restore);
            }
        }

        switch (key)
        {
            case "MotionEngine": ToggleValue(() => Config.Tuning.EngineRpmMotionStrength, v => Config.Tuning.EngineRpmMotionStrength = v, 0.45f); break;
            case "MotionGun": ToggleValue(() => Config.Tuning.WeaponRecoilMotionStrength, v => Config.Tuning.WeaponRecoilMotionStrength = v, 0.60f); break;
            case "MotionMissile": ToggleValue(() => Config.Tuning.MissileLaunchStrength, v => Config.Tuning.MissileLaunchStrength = v, 1.00f); break;
            case "MotionBoost": ToggleValue(() => Config.Tuning.BoostMotionStrength, v => Config.Tuning.BoostMotionStrength = v, 0.60f); break;
            case "MotionBoostSustain": ToggleValue(() => Config.Tuning.BoostSustainMotionStrength, v => Config.Tuning.BoostSustainMotionStrength = v, 0.60f); break;
            case "MotionDrift": ToggleValue(() => Config.Tuning.SkidMotionStrength, v => Config.Tuning.SkidMotionStrength = v, 1.00f); break;
            case "MotionHit": ToggleValue(() => Config.Impact.MotionHitStrength, v => Config.Impact.MotionHitStrength = v, 0.75f); break;

            case "FfbEngine": ToggleValue(() => Config.StickFfb.EngineAndBuffetGain, v => Config.StickFfb.EngineAndBuffetGain = v, 0.50f); break;
            case "FfbGun": ToggleValue(() => Config.StickFfb.GunRecoilGain, v => Config.StickFfb.GunRecoilGain = v, 1.00f); break;
            case "FfbMissile": ToggleValue(() => Config.StickFfb.MissileKickGain, v => Config.StickFfb.MissileKickGain = v, 1.00f); break;
            case "FfbBoost": ToggleValue(() => Config.StickFfb.BoostRumbleGain, v => Config.StickFfb.BoostRumbleGain = v, 0.80f); break;
            case "FfbBoostSustain": ToggleValue(() => Config.StickFfb.BoostSustainGain, v => Config.StickFfb.BoostSustainGain = v, 0.55f); break;
            case "FfbDrift": ToggleValue(() => Config.StickFfb.BuffetGain, v => Config.StickFfb.BuffetGain = v, 0.50f); break;
            case "FfbHit": ToggleValue(() => Config.Impact.StickFfbHitStrength, v => Config.Impact.StickFfbHitStrength = v, 1.00f); break;

            case "BkEngine": ToggleValue(() => Config.Tuning.EngineRpmIntensity, v => Config.Tuning.EngineRpmIntensity = v, 1.00f); break;
            case "BkGun": ToggleValue(() => Config.Tuning.WeaponShakerIntensity, v => Config.Tuning.WeaponShakerIntensity = v, 1.00f); break;
            case "BkMissile": ToggleValue(() => Config.Tuning.MissileShakerIntensity, v => Config.Tuning.MissileShakerIntensity = v, 1.00f); break;
            case "BkBoost": ToggleValue(() => Config.Tuning.BoostShakerIntensity, v => Config.Tuning.BoostShakerIntensity = v, 1.00f); break;
            case "BkBoostSustain": ToggleValue(() => Config.Tuning.BoostSustainShakerIntensity, v => Config.Tuning.BoostSustainShakerIntensity = v, 0.80f); break;
            case "BkDrift": ToggleValue(() => Config.Tuning.DriftBuffetShakerIntensity, v => Config.Tuning.DriftBuffetShakerIntensity = v, 1.00f); break;
            case "BkHit": ToggleValue(() => Config.Impact.ButtKickerHitStrength, v => Config.Impact.ButtKickerHitStrength = v, 1.00f); break;
        }

        NotifyAllEffectMuteProperties();
    }

    private void NotifyAllEffectMuteProperties()
    {
        OnPropertyChanged(nameof(IsMotionEngineMuted));
        OnPropertyChanged(nameof(IsMotionGunMuted));
        OnPropertyChanged(nameof(IsMotionMissileMuted));
        OnPropertyChanged(nameof(IsMotionBoostMuted));
        OnPropertyChanged(nameof(IsMotionBoostSustainMuted));
        OnPropertyChanged(nameof(IsMotionDriftMuted));
        OnPropertyChanged(nameof(IsMotionHitMuted));

        OnPropertyChanged(nameof(IsFfbEngineMuted));
        OnPropertyChanged(nameof(IsFfbGunMuted));
        OnPropertyChanged(nameof(IsFfbMissileMuted));
        OnPropertyChanged(nameof(IsFfbBoostMuted));
        OnPropertyChanged(nameof(IsFfbBoostSustainMuted));
        OnPropertyChanged(nameof(IsFfbDriftMuted));
        OnPropertyChanged(nameof(IsFfbHitMuted));

        OnPropertyChanged(nameof(IsBkEngineMuted));
        OnPropertyChanged(nameof(IsBkGunMuted));
        OnPropertyChanged(nameof(IsBkMissileMuted));
        OnPropertyChanged(nameof(IsBkBoostMuted));
        OnPropertyChanged(nameof(IsBkBoostSustainMuted));
        OnPropertyChanged(nameof(IsBkDriftMuted));
        OnPropertyChanged(nameof(IsBkHitMuted));

        OnPropertyChanged(nameof(ActiveSafetyLimitsSummaryText));
    }

    private void CopyDiagnosticsSummaryToClipboard()
    {
        try
        {
            string summary = $"Motion Forge {AppVersionText} | {GetDiagnosticsSummary()} | Log={DiagnosticLogPathText}";
            Clipboard.SetText(summary);
            SaveBanner = "Copied diagnostics summary to clipboard.";
        }
        catch (Exception ex)
        {
            SaveBanner = $"Could not copy diagnostics: {ex.Message}";
        }
    }
}
