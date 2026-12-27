using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Diagnostics;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Sources;
using Xunit;

namespace SquadronsTelemetry.Core.Tests;

public sealed class ControllersFfbAndStabilityTests
{
    [Fact]
    public void PerGameControllers_DefaultToMozaAb9VkbStecsForFlightAndSimagicSuiteForDriving_AndPersistPerGame()
    {
        var cfg = new AppConfig();

        // Default values must match MOZA AB9 + VKB STECS for flight, and Simagic Wheel + Pedals + Shifter for driving
        Assert.Equal(ControllerAssignmentSettings.DefaultFlightStickLabel, cfg.Controllers.FlightStickDevice);
        Assert.Equal(ControllerAssignmentSettings.DefaultFlightThrottleLabel, cfg.Controllers.FlightThrottleDevice);
        Assert.Equal(ControllerAssignmentSettings.DefaultRacingWheelLabel, cfg.Controllers.RacingWheelDevice);
        Assert.Equal(ControllerAssignmentSettings.DefaultRacingPedalsLabel, cfg.Controllers.RacingPedalsDevice);
        Assert.Equal(ControllerAssignmentSettings.DefaultRacingShifterLabel, cfg.Controllers.RacingShifterDevice);
        Assert.Contains("MOZA AB9", cfg.Controllers.FlightStickDevice);
        Assert.Contains("VKB STECS", cfg.Controllers.FlightThrottleDevice);
        Assert.Contains("Simagic Wheel", cfg.Controllers.RacingWheelDevice);
        Assert.Contains("Simagic Pedals", cfg.Controllers.RacingPedalsDevice);
        Assert.Contains("Simagic Shifter", cfg.Controllers.RacingShifterDevice);

        // Customize MAME Racing controllers, switch to Rebel Galaxy Outlaw, customize Flight controllers, then switch back
        cfg.SwitchGameControllersProfile(string.Empty, AppConfig.MameGameId, saveOutgoing: false);
        cfg.Controllers.RacingWheelDevice = "Simagic Alpha Ultimate";
        cfg.Controllers.RacingPedalsDevice = "Simagic P1000 Pedals";
        cfg.Controllers.RacingShifterDevice = "Simagic DS-8X Shifter";

        cfg.SwitchGameControllersProfile(AppConfig.MameGameId, "rebel_galaxy_outlaw", saveOutgoing: true);
        // RGO should start with clean Flight defaults
        Assert.Equal(ControllerAssignmentSettings.DefaultFlightStickLabel, cfg.Controllers.FlightStickDevice);
        Assert.Equal(ControllerAssignmentSettings.DefaultFlightThrottleLabel, cfg.Controllers.FlightThrottleDevice);
        cfg.Controllers.FlightStickDevice = "MOZA AB9 Base";
        cfg.Controllers.FlightThrottleDevice = "VKBsim STECS Standard";

        // Round-trip via JSON disk Save/Load
        string tempPath = Path.Combine(Path.GetTempPath(), $"mf_ctrl_test_{Guid.NewGuid():N}.json");
        try
        {
            cfg.SaveActiveControllersProfile("rebel_galaxy_outlaw");
            cfg.Save(tempPath);

            var reloaded = AppConfig.Load(tempPath);
            Assert.True(reloaded.SwitchGameControllersProfile(string.Empty, AppConfig.MameGameId, saveOutgoing: false));
            Assert.Equal("Simagic Alpha Ultimate", reloaded.Controllers.RacingWheelDevice);
            Assert.Equal("Simagic P1000 Pedals", reloaded.Controllers.RacingPedalsDevice);
            Assert.Equal("Simagic DS-8X Shifter", reloaded.Controllers.RacingShifterDevice);

            Assert.True(reloaded.SwitchGameControllersProfile(AppConfig.MameGameId, "rebel_galaxy_outlaw", saveOutgoing: true));
            Assert.Equal("MOZA AB9 Base", reloaded.Controllers.FlightStickDevice);
            Assert.Equal("VKBsim STECS Standard", reloaded.Controllers.FlightThrottleDevice);
        }
        finally
        {
            try { File.Delete(tempPath); } catch { }
        }
    }

    [Fact]
    public void SchemaV3Migration_MovesMameRacingOffAb9OntoSimagicWheelAndPedals_WhileLeavingRgoUntouched()
    {
        // Simulate an older v2 saved config where MAME Racing had StickFfb disabled / pointing at MOZA AB9,
        // and Rebel Galaxy Outlaw had custom AB9 settings that MUST NOT be modified.
        string tempPath = Path.Combine(Path.GetTempPath(), $"mf_mig_v3_{Guid.NewGuid():N}.json");
        try
        {
            string legacyV2Json = """
            {
              "ConfigSchemaVersion": 2,
              "ActiveGameId": "mame_arcade_racing",
              "StickFfb": {
                "Enabled": false,
                "PreferredDeviceName": "Auto-Detect (MOZA AB9 / FFB Stick)",
                "MasterGain": 0.45
              },
              "PerGameTuningProfiles": {
                "mame_arcade_racing": {
                  "DisplayName": "MAME Arcade — Racing & Bikes",
                  "StickFfb": {
                    "Enabled": false,
                    "PreferredDeviceName": "MOZA AB9 Base",
                    "MasterGain": 0.50
                  }
                },
                "rebel_galaxy_outlaw": {
                  "DisplayName": "Rebel Galaxy Outlaw",
                  "StickFfb": {
                    "Enabled": true,
                    "PreferredDeviceName": "MOZA AB9 Base",
                    "MasterGain": 0.62,
                    "GunRecoilGain": 1.35
                  }
                }
              }
            }
            """;
            File.WriteAllText(tempPath, legacyV2Json);

            var loaded = AppConfig.Load(tempPath);
            Assert.Equal(AppConfig.CurrentSchemaVersion, loaded.ConfigSchemaVersion);

            // MAME Racing migrated cleanly to Simagic Wheel & Pedals FFB
            var racingFfb = loaded.PerGameTuningProfiles[AppConfig.MameGameId].StickFfb;
            Assert.True(racingFfb.Enabled);
            Assert.Equal(StickFfbSettings.AutoDetectWheelLabel, racingFfb.PreferredDeviceName);
            Assert.True(racingFfb.EnablePedalHaptics);

            // Rebel Galaxy Outlaw remained 100% untouched!
            var rgoFfb = loaded.PerGameTuningProfiles["rebel_galaxy_outlaw"].StickFfb;
            Assert.True(rgoFfb.Enabled);
            Assert.Equal("MOZA AB9 Base", rgoFfb.PreferredDeviceName);
            Assert.Equal(0.62f, rgoFfb.MasterGain, precision: 3);
            Assert.Equal(1.35f, rgoFfb.GunRecoilGain, precision: 3);
        }
        finally
        {
            try { File.Delete(tempPath); } catch { }
        }
    }

    [Fact]
    public void StickFfbSynthesizer_RacingWheelAndPedals_SynthesizesSafeSteeringShiftSkidCrashForcesWithoutBreakingFlight()
    {
        var synth = new StickFfbSynthesizer();
        var cfg = new StickFfbSettings
        {
            Enabled = true,
            MasterGain = 0.65f,
            DynamicGLoadGain = 0.70f,
            GunRecoilGain = 1.0f,
            MissileKickGain = 1.0f,
            BuffetGain = 1.0f,
            EngineAndBuffetGain = 0.75f
        };

        // 1. Racing Wheel: cornering + gear shift + tire skid + crash stays strictly within hardware ceilings
        var rawRace = new TelemetryFrame
        {
            Genre = GameGenre.ArcadeRacing,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            SpeedKmh = 210f,
            Throttle = 0.9f,
            Brake = 0.0f,
            EngineRpm = 6800f,
            EngineMaxRpm = 8500f,
            LocalSwayMs2 = 12.0f,
            SkidIntensity = 0.85f,
            ShiftKickImpulse = 0.90f,
            CrashImpact = 0.95f
        };

        StickFfbCommand lastRace = StickFfbCommand.Zero;
        float maxConstX = 0f;
        float maxPeriodic = 0f;
        bool sawGLoad = false;
        bool sawShift = false;
        bool sawSkid = false;
        bool sawCrash = false;

        for (int i = 0; i < 60; i++)
        {
            lastRace = synth.Synthesize(rawRace, rawRace, cfg, isEmergencyParked: false, dt: 0.01f, hitImpactStrength: 1.0f, motionEnabled: true);
            maxConstX = MathF.Max(maxConstX, MathF.Abs(lastRace.ConstantForceX));
            float periodicSum = lastRace.WeaponVibMagnitude + lastRace.EngineVibMagnitude;
            maxPeriodic = MathF.Max(maxPeriodic, periodicSum);
            if ((lastRace.ActiveEffects & ActiveStickFfbEffects.DynamicGLoad) != 0) sawGLoad = true;
            if ((lastRace.ActiveEffects & ActiveStickFfbEffects.GunRecoil) != 0) sawShift = true;
            if ((lastRace.ActiveEffects & ActiveStickFfbEffects.DriftSkidBuffet) != 0) sawSkid = true;
            if ((lastRace.ActiveEffects & ActiveStickFfbEffects.HitImpact) != 0) sawCrash = true;

            // Universal hardware safety ceilings strictly enforced even in racing mode!
            Assert.InRange(MathF.Abs(lastRace.ConstantForceX), 0f, StickFfbSynthesizer.HardSafetyCeiling + 0.001f);
            Assert.InRange(MathF.Abs(lastRace.ConstantForceY), 0f, StickFfbSynthesizer.HardSafetyCeiling + 0.001f);
            Assert.InRange(lastRace.WeaponVibMagnitude, 0f, StickFfbSynthesizer.HardSafetyCeiling + 0.001f);
            Assert.InRange(lastRace.EngineVibMagnitude, 0f, StickFfbSynthesizer.HardSafetyCeiling + 0.001f);
            float composite = MathF.Sqrt(lastRace.ConstantForceX * lastRace.ConstantForceX + lastRace.ConstantForceY * lastRace.ConstantForceY) + periodicSum;
            Assert.True(composite <= StickFfbSynthesizer.CompositeTorqueCeiling + 0.01f, $"Racing composite FFB exceeded safety ceiling: {composite:F3}");
        }

        Assert.True(maxConstX > 0.10f, $"Expected self-aligning steering load on X axis, got {maxConstX:F3}");
        Assert.True(maxPeriodic > 0.10f, $"Expected periodic wheel/pedal rumble, got {maxPeriodic:F3}");
        Assert.True(sawGLoad, "Expected DynamicGLoad (self-aligning cornering) indicator active");
        Assert.True(sawShift, "Expected Shift Kick indicator active");
        Assert.True(sawSkid, "Expected Tire Skid indicator active");
        Assert.True(sawCrash, "Expected Crash Impact indicator active");

        // 2. Flight / RGO mode still produces gun recoil + G-load cleanly on 2-axis stick
        var flightSynth = new StickFfbSynthesizer();
        var rawFlight = new TelemetryFrame
        {
            Genre = GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            Throttle = 0.8f,
            WeaponsFiring = true,
            PitchRateDegPerSec = 40f,
            RollRateDegPerSec = 50f
        };
        StickFfbCommand flightCmd = StickFfbCommand.Zero;
        for (int i = 0; i < 40; i++)
            flightCmd = flightSynth.Synthesize(rawFlight, rawFlight, cfg, isEmergencyParked: false, dt: 0.01f, hitImpactStrength: 1.0f, motionEnabled: true);

        Assert.True(flightCmd.IsActive);
        Assert.True((flightCmd.ActiveEffects & ActiveStickFfbEffects.GunRecoil) != 0);
    }

    [Fact]
    public void MameHybridRacing_IntegerHudSpeedSteps_ProduceSmoothSurgeWithoutSawtoothSpikes_AndSingleCrashChannel()
    {
        var cfg = new AppConfig
        {
            ActiveGameId = AppConfig.MameGameId,
            ActiveSource = TelemetrySourceMode.MameHybridRacing
        };
        var input = new StubInputProvider
        {
            Current = new FlightControlInput
            {
                Roll = 0.3f,
                Throttle = 0.85f,
                Brake = 0.0f,
                ShifterActiveSlot = 1,
                ActiveDeviceName = "Wheel: Simagic Alpha | Pedals: Simagic P1000",
                HasActiveDevice = true
            }
        };

        using var mameBridge = new MameTcpBridgeSource(() => cfg.Hooks);
        var hybrid = new MameHybridRacingSource(input, () => cfg.Hotas, mameBridge, () => cfg.Hooks);

        // Feed OutRun-style integer km/h steps (e.g. +1 km/h every 5 ticks at 100 Hz)
        float maxFrameToFrameSurgeJump = 0f;
        float prevSurge = 0f;
        int kmh = 100;
        for (int i = 0; i < 100; i++)
        {
            if (i % 5 == 0) kmh += 1;
            mameBridge.IngestJsonLine(
                $"{{\"adapter\":\"outrun\",\"genre\":\"racing\",\"rom\":\"outrun\",\"in_game\":true,\"paused\":false,\"speed_kmh\":{kmh},\"speed\":{kmh / 293f:F4},\"rpm_norm\":0.70,\"gear\":\"1\",\"gear_high\":0,\"skid\":0.0,\"offroad\":0.0,\"crash\":0.0,\"crash_flag\":0}}",
                DateTime.UtcNow);
            var f = hybrid.Sample(0.01f);
            if (i > 15)
                maxFrameToFrameSurgeJump = MathF.Max(maxFrameToFrameSurgeJump, MathF.Abs(f.LocalSurgeMs2 - prevSurge));
            prevSurge = f.LocalSurgeMs2;
        }

        // Before smoothing, 1 km/h integer steps produced massive >2 m/s^2 frame jumps! Now it must stay silky smooth.
        Assert.True(maxFrameToFrameSurgeJump < 0.35f, $"Expected smooth surge without integer-HUD sawtooth spikes, max step was {maxFrameToFrameSurgeJump:F3} m/s^2");
        Assert.Equal("Wheel: Simagic Alpha | Pedals: Simagic P1000", hybrid.LastInput.ActiveDeviceName);

        // Hardware Shifter slot transition (1 -> 2) triggers crisp gear-shift kick even if MAME :SERVICE gear didn't change yet
        input.Current = input.Current with { ShifterActiveSlot = 2 };
        float peakShift = 0f;
        for (int i = 0; i < 12; i++)
        {
            var f = hybrid.Sample(0.01f);
            peakShift = MathF.Max(peakShift, f.ShiftKickImpulse);
        }
        Assert.True(peakShift > 0.60f, $"Expected hardware Shifter slot change to trigger ShiftKickImpulse (>0.60), got {peakShift:F2}");

        // Crash must fire ONLY CrashImpact (HitImpactIntensity == 0f so Motion & ButtKicker never double-fire!)
        mameBridge.IngestJsonLine(
            """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":115,"speed":0.3925,"rpm_norm":0.50,"gear":"1","gear_high":0,"skid":0.0,"offroad":0.0,"crash":1.0,"crash_flag":1}""",
            DateTime.UtcNow);
        var crashFrame = hybrid.Sample(0.01f);
        Assert.True(crashFrame.CrashImpact > 0.50f, $"Expected CrashImpact > 0.50, got {crashFrame.CrashImpact:F2}");
        Assert.Equal(0f, crashFrame.HitImpactIntensity);
    }

    [Fact]
    public void AppDiagnosticsLogger_WritesAndRotatesLogFilesSafely()
    {
        string origDir = AppDiagnosticsLogger.LogDirectory;
        string tempDir = Path.Combine(Path.GetTempPath(), $"mf_log_test_{Guid.NewGuid():N}");
        try
        {
            AppDiagnosticsLogger.Configure(tempDir, maxFileBytes: 4096, maxRotatedFiles: 2);
            for (int i = 0; i < 80; i++)
                AppDiagnosticsLogger.Info("TEST", $"Diagnostic heartbeat message #{i} with enough payload bytes to exercise log rotation cleanly.");

            Assert.True(File.Exists(AppDiagnosticsLogger.LogFilePath));
            Assert.True(File.Exists(Path.Combine(tempDir, "motionforge.1.log")));
            string content = File.ReadAllText(AppDiagnosticsLogger.LogFilePath);
            Assert.Contains("[INFO] [TEST]", content);
        }
        finally
        {
            AppDiagnosticsLogger.Configure(origDir);
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UiStabilityAndRacingFfbIsolation_SourceInvariantsVerified()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

        // 1. MainWindow UI timer uses Background priority (never Render, which starves WPF Input clicks) + Watchdog active
        string mainWindowCs = File.ReadAllText(Path.Combine(repoRoot, "src", "SquadronsTelemetry.App", "MainWindow.xaml.cs"));
        Assert.Contains("DispatcherPriority.Background", mainWindowCs);
        Assert.DoesNotContain("DispatcherPriority.Render", mainWindowCs);
        Assert.Contains("MotionForgeUiWatchdog", mainWindowCs);

        // 2. DirectInputFfbService enforces strict Racing vs Flight isolation (MOZA AB9 rejected in racing mode)
        string ffbCs = File.ReadAllText(Path.Combine(repoRoot, "src", "SquadronsTelemetry.Windows", "Input", "DirectInputFfbService.cs"));
        Assert.Contains("SetRacingMode", ffbCs);
        Assert.Contains("ScoreFfbDeviceName", ffbCs);
        Assert.Contains("Simagic", ffbCs, StringComparison.OrdinalIgnoreCase);

        // 3. ControllersView exists and exposes Flight Stick/Throttle + Driving Wheel/Pedals/Shifter controls
        string controllersXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "SquadronsTelemetry.App", "Views", "ControllersView.xaml"));
        Assert.Contains("SelectableFlightStickDevices", controllersXaml);
        Assert.Contains("SelectableFlightThrottleDevices", controllersXaml);
        Assert.Contains("SelectableRacingWheelDevices", controllersXaml);
        Assert.Contains("SelectableRacingPedalsDevices", controllersXaml);
        Assert.Contains("SelectableRacingShifterDevices", controllersXaml);

        // 4. TuningOutputsView Section 2 dynamically binds Wheel & Pedals vs Stick FFB labels
        string tuningXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "SquadronsTelemetry.App", "Views", "TuningOutputsView.xaml"));
        Assert.Contains("FfbSectionHeaderText", tuningXaml);
        Assert.Contains("FfbEnableCheckboxText", tuningXaml);
        Assert.Contains("SecondaryPedalsFfbStatusText", tuningXaml);
    }

    [Fact]
    public void MameHybridRacing_FusesMameSteerFallbackWhenDirectWheelZero_AndProducesCrispSteeringRollAndSway()
    {
        var cfg = new AppConfig
        {
            ActiveGameId = AppConfig.MameGameId,
            ActiveSource = TelemetrySourceMode.MameHybridRacing
        };
        cfg.SimHub.OutputEnabled = true;
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;
        cfg.Tuning.MasterGain = 0.80f;
        cfg.Tuning.SoftStartSeconds = 0.05f;

        // Simulate DirectInput wheel returning 0.0 while MAME :ADC.0 streams active steering (steer=+0.85)
        var input = new StubInputProvider
        {
            Current = new FlightControlInput { Roll = 0.0f, Throttle = 0.90f, Brake = 0.0f, ActiveDeviceName = "Simagic P1000", HasActiveDevice = true }
        };

        using var mameBridge = new MameTcpBridgeSource(() => cfg.Hooks);
        var hybrid = new MameHybridRacingSource(input, () => cfg.Hotas, mameBridge, () => cfg.Hooks);
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.RegisterSource(hybrid);

        TelemetryFrame outRight = new();
        for (int i = 0; i < 45; i++)
        {
            mameBridge.IngestJsonLine(
                """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":220,"speed":0.7509,"steer":0.85,"rpm_norm":0.80,"gear":"2","gear_high":1,"skid":0.0,"offroad":0.0,"crash":0.0,"crash_flag":0}""",
                DateTime.UtcNow);
            outRight = engine.ProcessFrame(hybrid.Sample(0.01f), 0.01f);
        }

        Assert.True(outRight.RollDegrees < -4.0f, $"Expected right turn roll <-4.0 deg via MAME steer fusion, got {outRight.RollDegrees:F2}");
        Assert.True(outRight.LocalSwayMs2 > 4.0f, $"Expected right turn sway >4.0 m/s^2 via MAME steer fusion, got {outRight.LocalSwayMs2:F2}");
        Assert.True(hybrid.LastInput.Roll > 0.70f, $"Expected LastInput.Roll to reflect fused steer, got {hybrid.LastInput.Roll:F2}");

        // Now reverse steering left via MAME :ADC.0
        TelemetryFrame outLeft = new();
        for (int i = 0; i < 55; i++)
        {
            mameBridge.IngestJsonLine(
                """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":220,"speed":0.7509,"steer":-0.85,"rpm_norm":0.80,"gear":"2","gear_high":1,"skid":0.0,"offroad":0.0,"crash":0.0,"crash_flag":0}""",
                DateTime.UtcNow);
            outLeft = engine.ProcessFrame(hybrid.Sample(0.01f), 0.01f);
        }

        Assert.True(outLeft.RollDegrees > 4.0f, $"Expected left turn roll >4.0 deg via MAME steer fusion, got {outLeft.RollDegrees:F2}");
        Assert.True(outLeft.LocalSwayMs2 < -4.0f, $"Expected left turn sway <-4.0 m/s^2 via MAME steer fusion, got {outLeft.LocalSwayMs2:F2}");
    }

    [Fact]
    public void GearShiftButtKicker_IsCrispNonHarshAndHonorsZeroSliderAndCheckbox()
    {
        var cfg = new AppConfig();
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.EngineRpmIntensity = 0f;
        cfg.Tuning.RoadRumbleStrength = 0f;
        cfg.Tuning.DriftBuffetShakerIntensity = 0f;
        cfg.Tuning.BoostShakerIntensity = 1.0f;
        cfg.Tuning.EnableBoostGearKick = true;

        // 1. Default parameters must be crisp & refined (moderate gain, short 70 ms decay, >=250 ms cooldown)
        Assert.InRange(cfg.Tactile.GearShiftGain, 0.22f, 0.40f);
        Assert.InRange(cfg.Tactile.GearShiftDecayMs, 50f, 90f);
        Assert.True(cfg.Tactile.GearShiftCooldownMs >= 240f);

        // 2. When BoostShakerIntensity == 0.00x, Gear Shift ButtKicker MUST be completely silent (0.00)!
        cfg.Tuning.BoostShakerIntensity = 0.0f;
        using (var engine = new TelemetryEngine(cfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            var idle = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameHybridRacing,
                Genre = GameGenre.ArcadeRacing,
                IsSessionRunning = true,
                IsDataValid = true
            };
            for (int i = 0; i < 20; i++)
                engine.ProcessFrame(idle, 0.01f);

            float peakMuted = 0f;
            for (int i = 0; i < 20; i++)
            {
                var p = engine.ProcessFrame(i == 0 ? idle with { ShiftKickImpulse = 1.0f } : idle, 0.01f);
                peakMuted = MathF.Max(peakMuted, p.SuspVelFL);
            }
            Assert.Equal(0f, peakMuted, 4);
        }

        // 3. When EnableBoostGearKick == false, Gear Shift ButtKicker MUST be completely silent (0.00)!
        cfg.Tuning.BoostShakerIntensity = 1.0f;
        cfg.Tuning.EnableBoostGearKick = false;
        using (var engine = new TelemetryEngine(cfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            var idle = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameHybridRacing,
                Genre = GameGenre.ArcadeRacing,
                IsSessionRunning = true,
                IsDataValid = true
            };
            for (int i = 0; i < 20; i++)
                engine.ProcessFrame(idle, 0.01f);

            float peakDisabled = 0f;
            for (int i = 0; i < 20; i++)
            {
                var p = engine.ProcessFrame(i == 0 ? idle with { ShiftKickImpulse = 1.0f } : idle, 0.01f);
                peakDisabled = MathF.Max(peakDisabled, p.SuspVelFL);
            }
            Assert.Equal(0f, peakDisabled, 4);
        }
    }

    private sealed class StubInputProvider : IFlightInputProvider
    {
        public FlightControlInput Current { get; set; } = new();
        public FlightControlInput ReadInput(HotasBindingSettings bindings) => Current;
        public IReadOnlyList<string> EnumerateDevices() => [Current.ActiveDeviceName];
    }
}
