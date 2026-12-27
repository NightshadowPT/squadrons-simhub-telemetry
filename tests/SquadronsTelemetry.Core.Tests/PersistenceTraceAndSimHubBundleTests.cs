using System.Text.Json;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Protocol;
using Xunit;

namespace SquadronsTelemetry.Core.Tests;

/// <summary>
/// Gate 2 Quality Control — Category 5:
/// Per-game tuning profile persistence &amp; JSON Export/Import round-trip,
/// 10-second Diagnostic Trace ring buffer &amp; JSON/CSV export,
/// and SimHub bundle integrity (MotionForge.siprofile + StarWarsSquadrons.simdef == 568 bytes).
/// </summary>
public sealed class PersistenceTraceAndSimHubBundleTests
{
    [Fact]
    public void PerGameTuningProfiles_SaveSwitchAndDiskRoundTrip_PreservesIndependentGameSettings()
    {
        string tempConfigPath = Path.Combine(Path.GetTempPath(), $"mf_per_game_tuning_{Guid.NewGuid():N}.json");
        try
        {
            var cfg = new AppConfig { ActiveGameId = "rebel_galaxy_outlaw" };

            // Customize Rebel Galaxy Outlaw tuning, Stick FFB, and Impact settings
            cfg.Tuning.MasterGain = 0.65f;
            cfg.Tuning.ButtKickerLayout = ButtKickerLayoutMode.SingleUnderSeat;
            cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.GameFocusedAndPlaying;
            cfg.Tuning.IdleStandbySeconds = 22.0f;
            cfg.Tuning.CustomGameWindowOverride = "RebelGalaxy";
            cfg.Tuning.EngineRpmMotionStrength = 0.72f;
            cfg.Tuning.WeaponShakerIntensity = 1.35f;
            cfg.Tuning.BoostSustainShakerIntensity = 0.95f;
            cfg.StickFfb.MasterGain = 0.55f;
            cfg.StickFfb.GunRecoilGain = 1.40f;
            cfg.StickFfb.BoostSustainGain = 0.85f;
            cfg.Impact.Mode = ImpactDetectionMode.HybridEither;
            cfg.Impact.MotionHitStrength = 0.90f;
            cfg.Impact.ButtKickerHitStrength = 1.25f;
            cfg.Impact.StickFfbHitStrength = 1.15f;

            cfg.SaveActiveGameTuningProfile("rebel_galaxy_outlaw", "RGO Dogfight");
            Assert.True(cfg.PerGameTuningProfiles.ContainsKey("rebel_galaxy_outlaw"));
            Assert.Equal("RGO Dogfight", cfg.PerGameTuningProfiles["rebel_galaxy_outlaw"].ProfileName);

            // Switch to MAME Arcade Racing (no prior profile -> returns false) and customize independently
            bool mameRestored = cfg.SwitchGameTuningProfile("rebel_galaxy_outlaw", "mame_arcade_racing", saveOutgoing: true);
            Assert.False(mameRestored);

            cfg.Tuning.MasterGain = 0.82f;
            cfg.Tuning.ButtKickerLayout = ButtKickerLayoutMode.MultiCorner;
            cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.OnlyWhenGameFocused;
            cfg.Tuning.IdleStandbySeconds = 10.0f;
            cfg.Tuning.RoadRumbleStrength = 1.65f;
            cfg.Tuning.SkidMotionStrength = 1.45f;
            cfg.StickFfb.MasterGain = 0.30f;
            cfg.StickFfb.BuffetGain = 1.50f;
            cfg.Impact.Mode = ImpactDetectionMode.AudioOnly;
            cfg.Impact.ButtKickerHitStrength = 0.60f;
            cfg.SaveActiveGameTuningProfile("mame_arcade_racing", "OutRun Cabinet");

            cfg.Save(tempConfigPath);

            // Reload from disk and verify switching restores both games accurately and fires INPC
            var reloaded = AppConfig.Load(tempConfigPath);
            var changedProps = new List<string>();
            reloaded.Tuning.PropertyChanged += (_, e) => { if (e.PropertyName != null) changedProps.Add(e.PropertyName); };

            bool restoredRgo = reloaded.SwitchGameTuningProfile("mame_arcade_racing", "rebel_galaxy_outlaw", saveOutgoing: false);
            Assert.True(restoredRgo);
            Assert.Equal(0.65f, reloaded.Tuning.MasterGain, 3);
            Assert.Equal(ButtKickerLayoutMode.SingleUnderSeat, reloaded.Tuning.ButtKickerLayout);
            Assert.Equal(TelemetryOutputGateMode.GameFocusedAndPlaying, reloaded.Tuning.OutputGateMode);
            Assert.Equal(22.0f, reloaded.Tuning.IdleStandbySeconds, 2);
            Assert.Equal("RebelGalaxy", reloaded.Tuning.CustomGameWindowOverride);
            Assert.Equal(0.72f, reloaded.Tuning.EngineRpmMotionStrength, 3);
            Assert.Equal(1.35f, reloaded.Tuning.WeaponShakerIntensity, 3);
            Assert.Equal(0.95f, reloaded.Tuning.BoostSustainShakerIntensity, 3);
            Assert.Equal(0.55f, reloaded.StickFfb.MasterGain, 3);
            Assert.Equal(1.40f, reloaded.StickFfb.GunRecoilGain, 3);
            Assert.Equal(0.85f, reloaded.StickFfb.BoostSustainGain, 3);
            Assert.Equal(ImpactDetectionMode.HybridEither, reloaded.Impact.Mode);
            Assert.Equal(1.25f, reloaded.Impact.ButtKickerHitStrength, 3);
            Assert.Contains(nameof(MotionTuningSettings.MasterGain), changedProps);
            Assert.Contains(nameof(MotionTuningSettings.ButtKickerLayout), changedProps);
            Assert.Contains(nameof(MotionTuningSettings.OutputGateMode), changedProps);

            bool restoredMame = reloaded.SwitchGameTuningProfile("rebel_galaxy_outlaw", "mame_arcade_racing", saveOutgoing: true);
            Assert.True(restoredMame);
            Assert.Equal(0.82f, reloaded.Tuning.MasterGain, 3);
            Assert.Equal(ButtKickerLayoutMode.MultiCorner, reloaded.Tuning.ButtKickerLayout);
            Assert.Equal(TelemetryOutputGateMode.OnlyWhenGameFocused, reloaded.Tuning.OutputGateMode);
            Assert.Equal(1.65f, reloaded.Tuning.RoadRumbleStrength, 3);
            Assert.Equal(1.45f, reloaded.Tuning.SkidMotionStrength, 3);
            Assert.Equal(0.30f, reloaded.StickFfb.MasterGain, 3);
            Assert.Equal(1.50f, reloaded.StickFfb.BuffetGain, 3);
            Assert.Equal(ImpactDetectionMode.AudioOnly, reloaded.Impact.Mode);
        }
        finally
        {
            if (File.Exists(tempConfigPath))
                File.Delete(tempConfigPath);
        }
    }

    [Fact]
    public void ProfileJsonExportImport_RoundTrip_PreservesAllSectionsAndRejectsInvalidJson()
    {
        var sourceCfg = new AppConfig { ActiveGameId = "ace_combat_7" };
        sourceCfg.Tuning.MasterGain = 0.78f;
        sourceCfg.Tuning.MaxGForceClamp = 2.6f;
        sourceCfg.Tuning.ButtKickerLayout = ButtKickerLayoutMode.SingleUnderSeat;
        sourceCfg.Tuning.OutputGateMode = TelemetryOutputGateMode.GameFocusedAndPlaying;
        sourceCfg.Tuning.BoostShakerIntensity = 1.45f;
        sourceCfg.Tuning.BoostSustainShakerIntensity = 1.10f;
        sourceCfg.StickFfb.MasterGain = 0.62f;
        sourceCfg.StickFfb.MissileKickGain = 1.55f;
        sourceCfg.Impact.AudioSensitivity = 0.72f;
        sourceCfg.Impact.MotionHitStrength = 1.10f;
        sourceCfg.Impact.PerGameShieldRegions["ace_combat_7"] = new NormalizedScreenRect(0.1f, 0.8f, 0.25f, 0.04f);

        string exportedJson = sourceCfg.ExportProfileJson("ace_combat_7");
        Assert.False(string.IsNullOrWhiteSpace(exportedJson));

        using (var doc = JsonDocument.Parse(exportedJson))
        {
            Assert.Equal("ace_combat_7", doc.RootElement.GetProperty("GameId").GetString());
        }

        // Import into a brand new AppConfig with targetGameIdOverride
        var targetCfg = new AppConfig { ActiveGameId = "ace_combat_8" };
        var imported = targetCfg.ImportProfileJson(exportedJson, targetGameIdOverride: "ace_combat_8", applyImmediately: true);

        Assert.NotNull(imported);
        Assert.Equal("ace_combat_8", imported!.GameId);
        Assert.True(targetCfg.PerGameTuningProfiles.ContainsKey("ace_combat_8"));
        Assert.Equal(0.78f, targetCfg.Tuning.MasterGain, 3);
        Assert.Equal(2.6f, targetCfg.Tuning.MaxGForceClamp, 3);
        Assert.Equal(TelemetryOutputGateMode.GameFocusedAndPlaying, targetCfg.Tuning.OutputGateMode);
        Assert.Equal(1.45f, targetCfg.Tuning.BoostShakerIntensity, 3);
        Assert.Equal(1.10f, targetCfg.Tuning.BoostSustainShakerIntensity, 3);
        Assert.Equal(0.62f, targetCfg.StickFfb.MasterGain, 3);
        Assert.Equal(1.55f, targetCfg.StickFfb.MissileKickGain, 3);
        Assert.Equal(0.72f, targetCfg.Impact.AudioSensitivity, 3);
        Assert.Equal(1.10f, targetCfg.Impact.MotionHitStrength, 3);
        Assert.True(targetCfg.Impact.PerGameShieldRegions.ContainsKey("ace_combat_7"));

        // Invalid / empty JSON returns null cleanly without clobbering live config
        Assert.Null(targetCfg.ImportProfileJson(""));
        Assert.Null(targetCfg.ImportProfileJson("   "));
        Assert.Null(targetCfg.ImportProfileJson("{not-valid-json"));
        Assert.Equal(0.78f, targetCfg.Tuning.MasterGain, 3);
    }

    [Fact]
    public void DiagnosticTraceRingBuffer_CapsAt10Seconds_AndExportsValidJsonAndCsvFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"mf_trace_test_{Guid.NewGuid():N}");
        try
        {
            var cfg = new AppConfig { ActiveGameId = "rebel_galaxy_outlaw" };
            cfg.Tuning.MasterGain = 0.60f;
            cfg.Tuning.SoftStartSeconds = 0.05f;
            cfg.Tuning.HapticsStrength = 0.80f;

            using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
            engine.EngageOutput();

            Assert.Equal(1000, TelemetryEngine.DiagnosticTraceCapacity);

            // Feed 1,150 frames (11.5 seconds @ 100 Hz) -> ring buffer must retain exact newest 1,000 frames
            DateTime baseTime = new(2026, 12, 21, 7, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < 1150; i++)
            {
                var raw = new TelemetryFrame
                {
                    TimestampUtc = baseTime.AddMilliseconds(i * 10),
                    SourceMode = TelemetrySourceMode.ControllerPhysics,
                    Genre = GameGenre.SpaceFlight,
                    DirectStickAngles = true,
                    IsSessionRunning = true,
                    IsDataValid = true,
                    Throttle = 0.25f + 0.50f * (i / 1150f),
                    EngineRpm = 3500f + i * 3f,
                    EngineMaxRpm = 10000f,
                    WeaponsFiring = (i % 50) < 10
                };
                engine.ProcessFrame(raw, 0.01f);
            }

            Assert.Equal(1000, engine.DiagnosticTraceCount);
            var snapshot = engine.GetDiagnosticTraceSnapshot();
            Assert.Equal(1000, snapshot.Length);
            // Oldest 150 frames evicted -> first entry in ring buffer should be frame #150
            Assert.Equal(baseTime.AddMilliseconds(150 * 10), snapshot[0].TimestampUtc);
            Assert.Equal(baseTime.AddMilliseconds(1149 * 10), snapshot[^1].TimestampUtc);
            Assert.True(snapshot[^1].PacketSuspVelFL >= 0f);

            string jsonPath = engine.ExportDiagnosticTrace(tempDir);
            string csvPath = Path.ChangeExtension(jsonPath, ".csv");

            Assert.True(File.Exists(jsonPath), $"Expected JSON trace file at {jsonPath}");
            Assert.True(File.Exists(csvPath), $"Expected CSV trace file at {csvPath}");
            Assert.True(new FileInfo(jsonPath).Length > 1000);
            Assert.True(new FileInfo(csvPath).Length > 1000);

            // Validate exported JSON structure & fields
            using (var doc = JsonDocument.Parse(File.ReadAllText(jsonPath)))
            {
                var root = doc.RootElement;
                Assert.Equal("rebel_galaxy_outlaw", root.GetProperty("ActiveGameId").GetString());
                Assert.Equal(1000, root.GetProperty("FrameCount").GetInt32());
                var frames = root.GetProperty("Frames");
                Assert.Equal(JsonValueKind.Array, frames.ValueKind);
                Assert.Equal(1000, frames.GetArrayLength());

                var lastFrame = frames[999];
                Assert.True(lastFrame.TryGetProperty("OutputGateStatus", out _));
                Assert.True(lastFrame.TryGetProperty("SuspVelFL", out _));
                Assert.True(lastFrame.TryGetProperty("PacketSuspVelFL", out _));
                Assert.True(lastFrame.TryGetProperty("PacketEngineRpm", out _));
                Assert.True(lastFrame.TryGetProperty("PacketIsSessionRunning", out _));
            }

            // Validate exported CSV header + exact 1,000 data rows with consistent column count
            string[] csvLines = File.ReadAllLines(csvPath);
            Assert.Equal(1001, csvLines.Length);
            string header = csvLines[0];
            Assert.Contains("TimestampUtc", header);
            Assert.Contains("OutputGateStatus", header);
            Assert.Contains("SuspVelFL", header);
            Assert.Contains("PacketSuspVelFL", header);
            Assert.Contains("PacketEngineRpm", header);
            Assert.Contains("ActiveEffects", header);

            int expectedCols = CountCsvColumns(header);
            Assert.Equal(expectedCols, CountCsvColumns(csvLines[1]));
            Assert.Equal(expectedCols, CountCsvColumns(csvLines[500]));
            Assert.Equal(expectedCols, CountCsvColumns(csvLines[1000]));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SimHubBundle_MotionForgeSiProfile_ExistsValidJson_AndEnablesDisablesRequiredContainers()
    {
        string copiedPath = Path.Combine(AppContext.BaseDirectory, "MotionForge.siprofile");
        Assert.True(File.Exists(copiedPath), $"Missing bundled ShakeIt profile: {copiedPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(copiedPath));
        var root = doc.RootElement;

        Assert.False(root.GetProperty("IncludeOutputSettingsInProfile").GetBoolean());
        Assert.Equal(1, root.GetProperty("OutputMode").GetInt32());

        var containers = root.GetProperty("EffectsContainers");
        Assert.Equal(JsonValueKind.Array, containers.ValueKind);
        Assert.True(containers.GetArrayLength() >= 5);

        var byType = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var c in containers.EnumerateArray())
        {
            string? type = c.GetProperty("ContainerType").GetString();
            if (!string.IsNullOrEmpty(type))
                byType[type] = c;
        }

        // Required ENABLED containers for Motion Forge linear single-ButtKicker bus (zero multi-oscillator overlap)
        foreach (string requiredEnabled in new[] { "WheelsVibrationContainer", "WheelsImpactContainer" })
        {
            Assert.True(byType.TryGetValue(requiredEnabled, out var el), $"Missing container '{requiredEnabled}' in MotionForge.siprofile.");
            Assert.True(el.GetProperty("IsEnabled").GetBoolean(), $"Container '{requiredEnabled}' must be enabled.");
            Assert.False(el.GetProperty("IsMuted").GetBoolean(), $"Container '{requiredEnabled}' must not be muted.");
            Assert.True(el.GetProperty("Gain").GetDouble() > 0.0, $"Container '{requiredEnabled}' must have positive Gain.");
        }

        // WheelsImpactContainer must enforce a threshold >= 30% so gentle gear shifts / road rumble are never doubled
        Assert.True(
            byType["WheelsImpactContainer"].GetProperty("Filter").GetProperty("Threshold").GetInt32() >= 30,
            "WheelsImpactContainer Threshold must be >= 30 to avoid doubling gentle Gear Shifts or Road/Engine rumble.");

        // Required DISABLED containers (prevent raw square Gear Shift PulseFilter overlap, uncontrolled WheelsLock, RPM dips, and hidden speed rumble)
        foreach (string requiredDisabled in new[] { "GearEffectContainer", "WheelsLockContainer", "CustomEffectContainer", "RPMContainer", "SpeedContainer", "RoadTextureContainer" })
        {
            Assert.True(byType.TryGetValue(requiredDisabled, out var el), $"Missing container '{requiredDisabled}' in MotionForge.siprofile.");
            Assert.False(el.GetProperty("IsEnabled").GetBoolean(), $"Container '{requiredDisabled}' MUST have IsEnabled == false.");
            Assert.True(el.GetProperty("IsMuted").GetBoolean(), $"Container '{requiredDisabled}' must be muted.");
            Assert.Equal(0.0, el.GetProperty("Gain").GetDouble(), 4);
        }
    }

    [Fact]
    public unsafe void SimHubBundle_PacketExpectedByteLength568_MatchesShippedStarWarsSquadronsSimDef()
    {
        string simdefPath = Path.Combine(AppContext.BaseDirectory, "StarWarsSquadrons.simdef");
        Assert.True(File.Exists(simdefPath), $"Missing shipped simdef: {simdefPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(simdefPath));
        var def = doc.RootElement.GetProperty("TelemetryDefinition");
        Assert.Equal(1, def.GetProperty("LayoutMajorVersion").GetInt32());
        Assert.Equal(0, def.GetProperty("LayoutMinorVersion").GetInt32());
        Assert.Equal(1, def.GetProperty("ProtocolVersion").GetInt32());

        // SimHub External Sim Integration v1 fixed binary header = 55 bytes
        const int headerBytes = 55;
        int payloadBytes = 0;
        int fieldCount = 0;

        foreach (var field in def.GetProperty("Fields").EnumerateArray())
        {
            fieldCount++;
            string typeName = field.GetProperty("TypeName").GetString() ?? string.Empty;
            if (typeName == "StandardField")
            {
                string fieldType = field.GetProperty("FieldType").GetString() ?? string.Empty;
                payloadBytes += fieldType switch
                {
                    "VehiclePositionNorth" or "VehiclePositionEast" or "VehiclePositionUp" => 8,
                    "VehicleName" => 256,
                    "VehicleId" => 128,
                    "Gear" => 8,
                    "MaxGears" => 4,
                    "AbsActive" => 1,
                    "YawDegrees" or "PitchDegrees" or "RollDegrees" or
                    "YawRateDegreesPerSecond" or "PitchRateDegreesPerSecond" or "RollRateDegreesPerSecond" or
                    "LocalSurgeMs2" or "LocalSwayMs2" or "LocalHeaveMs2" or
                    "LocalVelocityForwardMps" or "LocalVelocityLateralMps" or "LocalVelocityUpMps" or
                    "SpeedKmh" or "GroundSpeedKmh" or
                    "EngineRpm" or "EngineMaxRpm" or "Throttle" or
                    "SuspensionVelocityFrontLeftMps" or "SuspensionVelocityFrontRightMps" or
                    "SuspensionVelocityRearLeftMps" or "SuspensionVelocityRearRightMps" => 4,
                    _ => throw new InvalidOperationException($"Unrecognized SimHub StandardField '{fieldType}' in StarWarsSquadrons.simdef.")
                };
            }
            else if (typeName == "CustomTelemetryField")
            {
                int binaryType = field.GetProperty("BinaryType").GetInt32();
                payloadBytes += binaryType switch
                {
                    2 => 1, // Byte
                    8 => 4, // Single (float32)
                    _ => throw new InvalidOperationException($"Unrecognized CustomTelemetryField BinaryType {binaryType}.")
                };
            }
            else
            {
                throw new InvalidOperationException($"Unexpected field TypeName '{typeName}' in StarWarsSquadrons.simdef.");
            }
        }

        int totalSimDefBytes = headerBytes + payloadBytes;
        Assert.Equal(34, fieldCount);
        Assert.Equal(568, totalSimDefBytes);
        Assert.Equal(SimHubTelemetryPacket.ExpectedByteLength, totalSimDefBytes);
        Assert.Equal(sizeof(SimHubTelemetryPacket), totalSimDefBytes);
    }

    [Fact]
    public void SimHubOutputSettings_ImplementsInotifyPropertyChanged_ForAllProperties()
    {
        var settings = new SimHubOutputSettings();
        Assert.IsAssignableFrom<System.ComponentModel.INotifyPropertyChanged>(settings);

        var raised = new List<string>();
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != null)
                raised.Add(e.PropertyName);
        };

        settings.Host = "127.0.0.2";
        settings.Port = 20781;
        settings.TargetHz = 120;
        settings.OutputEnabled = true;
        settings.GameSignature = 0x11223344u;
        settings.TelemetrySignature = 0x55667788u;
        settings.LayoutMajorVersion = 2;
        settings.LayoutMinorVersion = 1;
        settings.SimHubInstallPath = @"D:\SimHub";
        settings.DefinitionFilePath = @"D:\SimHub\ExternalSims\Definitions\StarWarsSquadrons\StarWarsSquadrons.simdef";

        Assert.Contains(nameof(SimHubOutputSettings.Host), raised);
        Assert.Contains(nameof(SimHubOutputSettings.Port), raised);
        Assert.Contains(nameof(SimHubOutputSettings.TargetHz), raised);
        Assert.Contains(nameof(SimHubOutputSettings.OutputEnabled), raised);
        Assert.Contains(nameof(SimHubOutputSettings.GameSignature), raised);
        Assert.Contains(nameof(SimHubOutputSettings.TelemetrySignature), raised);
        Assert.Contains(nameof(SimHubOutputSettings.LayoutMajorVersion), raised);
        Assert.Contains(nameof(SimHubOutputSettings.LayoutMinorVersion), raised);
        Assert.Contains(nameof(SimHubOutputSettings.SimHubInstallPath), raised);
        Assert.Contains(nameof(SimHubOutputSettings.DefinitionFilePath), raised);
        Assert.Equal(10, raised.Count);

        // Assigning the same value must not fire duplicate PropertyChanged notifications
        settings.Port = 20781;
        Assert.Equal(10, raised.Count);
    }

    private static int CountCsvColumns(string line)
    {
        int count = 1;
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
                inQuotes = !inQuotes;
            else if (c == ',' && !inQuotes)
                count++;
        }
        return count;
    }
}
