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

        // 4. TuningOutputsView & ControllersView dynamically bind Wheel & Pedals vs Stick FFB labels
        Assert.Contains("SecondaryPedalsFfbStatusText", controllersXaml);
        Assert.Contains("DetectedFfbDevices", controllersXaml);
        string tuningXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "SquadronsTelemetry.App", "Views", "TuningOutputsView.xaml"));
        Assert.Contains("FfbSectionHeaderText", tuningXaml);
        Assert.Contains("FfbSpecificForceHeaderText", tuningXaml);
        Assert.Contains("FfbInvertDirectionLabel", tuningXaml);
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
    public void GearShiftButtKicker_IsCrisp55msWiredToGearShiftSliderAndHonorsZeroAndCheckbox()
    {
        var cfg = new AppConfig();
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.EngineRpmIntensity = 0f;
        cfg.Tuning.RoadRumbleStrength = 0f;
        cfg.Tuning.DriftBuffetShakerIntensity = 0f;
        cfg.Tuning.OffRoadAndCrashShakerIntensity = 0f;
        cfg.Tuning.BoostShakerIntensity = 0f; // Turbo slider at 0 MUST NOT silence Gear Shift!
        cfg.Tuning.WeaponShakerIntensity = 1.0f; // Slider #2 = "Gear Shift / ABS Pulse" in racing mode
        cfg.Tuning.EnableBoostGearKick = true;

        // 1. Default parameters must be crisp & refined (moderate gain, short 55 ms decay, >=260 ms cooldown)
        Assert.InRange(cfg.Tactile.GearShiftGain, 0.22f, 0.35f);
        Assert.InRange(cfg.Tactile.GearShiftDecayMs, 45f, 70f);
        Assert.True(cfg.Tactile.GearShiftCooldownMs >= 260f);

        // 2. Active shift fires via WeaponShakerIntensity ("Gear Shift / ABS Pulse"), lights ButtKickerGunShaker,
        //    is captured by ConsumeLatchedActiveEffects(), and decays cleanly within ~100 ms (proving 55 ms decay is honored, not clamped to 100 ms!).
        using (var engine = new TelemetryEngine(cfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            var idle = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameHybridRacing,
                Genre = GameGenre.ArcadeRacing,
                IsSessionRunning = true,
                IsDataValid = true,
                Gear = "1"
            };
            for (int i = 0; i < 20; i++)
                engine.ProcessFrame(idle, 0.01f);
            _ = engine.ConsumeLatchedActiveEffects();

            float[] samples = new float[15]; // 150 ms
            bool sawShiftFlag = false;
            string gearDuringShift = "1";
            for (int i = 0; i < samples.Length; i++)
            {
                var p = engine.ProcessFrame(i == 0 ? idle with { ShiftKickImpulse = 1.0f, Gear = "2" } : idle with { Gear = "2" }, 0.01f);
                samples[i] = p.SuspVelFL;
                if ((p.ActiveEffects & ActiveOutputEffects.ButtKickerGunShaker) != 0)
                    sawShiftFlag = true;
                if (i == 0)
                    gearDuringShift = p.Gear;
            }

            float peak = samples.Max();
            Assert.True(peak > 0.20f && peak <= 0.35f, $"Expected crisp non-harsh shift peak in (0.20, 0.35], got {peak:F3}.");
            Assert.True(samples[10] < peak * 0.15f, $"Expected 55 ms shift thump to settle by 100 ms (s10={samples[10]:F4}, peak={peak:F3}).");
            Assert.Equal(0f, samples[14], 4);
            Assert.True(sawShiftFlag, "Racing gear shift must light ButtKickerGunShaker (IsBkGunLive on 'Gear Shift / ABS Pulse').");
            Assert.True((engine.ConsumeLatchedActiveEffects() & ActiveOutputEffects.ButtKickerGunShaker) != 0,
                "ConsumeLatchedActiveEffects must retain brief 55 ms shift flags across UI poll frames.");
            Assert.Equal("2", gearDuringShift);
        }

        // 3. When WeaponShakerIntensity ("Gear Shift / ABS Pulse") == 0.00x, Gear Shift ButtKicker MUST be 100% silent AND hold Gear steady!
        cfg.Tuning.WeaponShakerIntensity = 0.0f;
        cfg.Tuning.BoostShakerIntensity = 1.0f;
        using (var engine = new TelemetryEngine(cfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            var idle = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameHybridRacing,
                Genre = GameGenre.ArcadeRacing,
                IsSessionRunning = true,
                IsDataValid = true,
                Gear = "1"
            };
            for (int i = 0; i < 20; i++)
                engine.ProcessFrame(idle, 0.01f);

            float peakMuted = 0f;
            for (int i = 0; i < 20; i++)
            {
                var p = engine.ProcessFrame(i == 0 ? idle with { ShiftKickImpulse = 1.0f, Gear = "2" } : idle with { Gear = "2" }, 0.01f);
                peakMuted = MathF.Max(peakMuted, p.SuspVelFL);
                Assert.Equal("1", p.Gear);
                Assert.False(p.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerGunShaker));
            }
            Assert.Equal(0f, peakMuted, 4);
        }

        // 4. When EnableBoostGearKick == false, Gear Shift ButtKicker MUST be completely silent (0.00) AND hold Gear steady!
        cfg.Tuning.WeaponShakerIntensity = 1.0f;
        cfg.Tuning.EnableBoostGearKick = false;
        using (var engine = new TelemetryEngine(cfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            var idle = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameHybridRacing,
                Genre = GameGenre.ArcadeRacing,
                IsSessionRunning = true,
                IsDataValid = true,
                Gear = "1"
            };
            for (int i = 0; i < 20; i++)
                engine.ProcessFrame(idle, 0.01f);

            float peakDisabled = 0f;
            for (int i = 0; i < 20; i++)
            {
                var p = engine.ProcessFrame(i == 0 ? idle with { ShiftKickImpulse = 1.0f, Gear = "2" } : idle with { Gear = "2" }, 0.01f);
                peakDisabled = MathF.Max(peakDisabled, p.SuspVelFL);
                Assert.Equal("1", p.Gear);
            }
            Assert.Equal(0f, peakDisabled, 4);
        }
    }

    [Fact]
    public void RacingButtKicker_RoadZeroCutsGroundSpeedKmh_AndAllSlidersZeroIsTotallySilent()
    {
        var cfg = new AppConfig();
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.EngineRpmIntensity = 0.65f;
        cfg.Tuning.RoadRumbleStrength = 0.0f; // User dragged "Road Rumble (Speed / Surface)" to 0.00x
        cfg.Tuning.WeaponShakerIntensity = 0.0f;
        cfg.Tuning.MissileShakerIntensity = 0.0f;
        cfg.Tuning.BoostShakerIntensity = 0.0f;
        cfg.Tuning.BoostSustainShakerIntensity = 0.0f;
        cfg.Tuning.DriftBuffetShakerIntensity = 0.0f;
        cfg.Tuning.OffRoadAndCrashShakerIntensity = 0.0f;
        cfg.Impact.ButtKickerHitStrength = 0.0f;

        var driving = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.MameHybridRacing,
            Genre = GameGenre.ArcadeRacing,
            IsSessionRunning = true,
            IsDataValid = true,
            SpeedKmh = 230f,
            Throttle = 0.85f,
            EngineRpm = 6800f,
            EngineMaxRpm = 8500f,
            Gear = "2",
            SkidIntensity = 0.60f,
            OffRoadIntensity = 0.50f,
            ShiftKickImpulse = 0.90f
        };

        // Phase A: Road Rumble = 0.00x while Engine RPM = 0.65x -> GroundSpeedKmh MUST be 0, Road indicator OFF, Engine RPM indicator ON!
        using (var engine = new TelemetryEngine(cfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            TelemetryFrame last = new();
            float peakEngineSusp = 0f;
            for (int i = 0; i < 45; i++)
            {
                last = engine.ProcessFrame(driving, 0.01f);
                if (i >= 25)
                    peakEngineSusp = MathF.Max(peakEngineSusp, last.SuspVelFL);
            }

            var pkt = SquadronsTelemetry.Core.Protocol.SimHubTelemetryPacket.FromFrame(last, cfg.SimHub, 1, 1, 1, 0.4, 0);
            Assert.Equal(0f, pkt.GroundSpeedKmh, 4);
            Assert.True(pkt.SpeedKmh > 200f, "Dashboard SpeedKmh must stay live even when Road Rumble is 0.00x.");
            Assert.False(last.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerRoadRumble));
            Assert.True(last.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerEngineRpm),
                "Engine RPM indicator must be lit so user sees Engine RPM Vibration is still active.");
            Assert.True(peakEngineSusp > 0.05f, $"Expected active Engine RPM SuspVel peak > 0.05, got {peakEngineSusp:F4}.");
        }

        // Phase B: Bring Engine RPM Vibration to 0.00x as well -> ALL ButtKicker channels MUST be 100% silent (ZERO hidden noise)!
        cfg.Tuning.EngineRpmIntensity = 0.0f;
        using (var engine = new TelemetryEngine(cfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            TelemetryFrame last = new();
            for (int i = 0; i < 40; i++)
                last = engine.ProcessFrame(driving, 0.01f);

            var pkt = SquadronsTelemetry.Core.Protocol.SimHubTelemetryPacket.FromFrame(last, cfg.SimHub, 1, 1, 1, 0.4, 0);
            Assert.Equal(0f, pkt.SuspensionVelocityFrontLeftMps, 5);
            Assert.Equal(0f, pkt.SuspensionVelocityFrontRightMps, 5);
            Assert.Equal(0f, pkt.SuspensionVelocityRearLeftMps, 5);
            Assert.Equal(0f, pkt.SuspensionVelocityRearRightMps, 5);
            Assert.Equal(0f, pkt.EngineRpm, 4);
            Assert.Equal(0f, pkt.GroundSpeedKmh, 4);
            Assert.Equal((byte)0, pkt.AbsActive);
            Assert.Equal("1", last.Gear);
            Assert.Equal(ActiveOutputEffects.None, last.ActiveEffects & (
                ActiveOutputEffects.ButtKickerEngineHum |
                ActiveOutputEffects.ButtKickerGunShaker |
                ActiveOutputEffects.ButtKickerMissileShaker |
                ActiveOutputEffects.ButtKickerBoostShaker |
                ActiveOutputEffects.ButtKickerBoostSustain |
                ActiveOutputEffects.ButtKickerDriftSkid |
                ActiveOutputEffects.ButtKickerHitImpact |
                ActiveOutputEffects.ButtKickerEngineRpm |
                ActiveOutputEffects.ButtKickerRoadRumble |
                ActiveOutputEffects.ButtKickerOffRoadCrash));
        }
    }

    [Fact]
    public void CockpitTheme_ActiveEffectLabel_UsesTypedBooleanDataTriggerNotString()
    {
        // Locate CockpitTheme.xaml from test output directory
        string dir = AppContext.BaseDirectory;
        string? themePath = null;
        for (int i = 0; i < 7 && dir != null; i++)
        {
            string candidate = Path.Combine(dir, "src", "SquadronsTelemetry.App", "Themes", "CockpitTheme.xaml");
            if (File.Exists(candidate))
            {
                themePath = candidate;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName!;
        }

        Assert.NotNull(themePath);
        string xaml = File.ReadAllText(themePath!);
        Assert.Contains("<sys:Boolean>True</sys:Boolean>", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Path=Tag}\" Value=\"True\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void AutoSwitchRunningGame_DefaultsTrueAndMigratesLegacyConfigsOnce()
    {
        // Fresh config defaults Auto-Detect ON
        var fresh = new AppConfig();
        Assert.True(fresh.AutoSwitchRunningGame);

        string tempPath = Path.Combine(Path.GetTempPath(), $"mf_autodetect_{Guid.NewGuid():N}.json");
        try
        {
            // Legacy schema v3 config with AutoSwitchRunningGame=false migrates to true once
            File.WriteAllText(tempPath, """{ "ConfigSchemaVersion": 3, "AutoSwitchRunningGame": false }""");
            var migrated = AppConfig.Load(tempPath);
            Assert.True(migrated.AutoSwitchRunningGame);
            Assert.Equal(AppConfig.CurrentSchemaVersion, migrated.ConfigSchemaVersion);

            // Explicit user choice to disable Auto-Detect in schema v4+ MUST be preserved!
            migrated.AutoSwitchRunningGame = false;
            migrated.Save(tempPath);
            var reloaded = AppConfig.Load(tempPath);
            Assert.False(reloaded.AutoSwitchRunningGame);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void MameHybridRacing_BoostedSteeringMotion_ProducesStrongCorneringAndZeroStationaryRoll()
    {
        var cfg = new AppConfig();
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.MasterGain = 0.50f; // Default 50% gain
        cfg.Tuning.MaxRollAngleDeg = 20f;

        var input = new StubInputProvider
        {
            Current = new FlightControlInput { Roll = 0.50f, Throttle = 0.80f, ActiveDeviceName = "Simagic Alpha" }
        };

        using var mameBridge = new MameTcpBridgeSource(() => cfg.Hooks);
        var hybrid = new MameHybridRacingSource(input, () => cfg.Hotas, mameBridge, () => cfg.Hooks);

        // 1. Stationary (speed = 0) MUST produce strictly zero roll & sway even with 50% wheel deflection
        mameBridge.IngestJsonLine(
            """{"adapter":"outrun","genre":"racing","rom":"outrun","game_name":"Out Run (sitdown/upright, Rev B)","in_game":true,"paused":false,"speed_kmh":0,"speed":0.0,"steer":0.0,"gear":"1","gear_high":0}""",
            DateTime.UtcNow);
        var stopped = hybrid.Sample(0.01f);
        Assert.Equal(0f, stopped.RollDegrees, 3);
        Assert.Equal(0f, stopped.LocalSwayMs2, 3);

        // 2. At 210 km/h with 50% DD wheel turn, raw roll & sway must be strong (Roll < -14 deg, Sway > 14 m/s^2)
        //    so even at 50% MasterGain the user feels crisp ~7-9 deg tilt and ~0.8+ G cornering bite!
        TelemetryFrame moving = new();
        for (int i = 0; i < 40; i++)
        {
            mameBridge.IngestJsonLine(
                """{"adapter":"outrun","genre":"racing","rom":"outrun","game_name":"Out Run (sitdown/upright, Rev B)","in_game":true,"paused":false,"speed_kmh":210,"speed":0.7167,"steer":0.0,"gear":"2","gear_high":1}""",
                DateTime.UtcNow);
            moving = hybrid.Sample(0.01f);
        }

        Assert.True(moving.RollDegrees < -14.0f, $"Expected strong right-turn raw roll <-14 deg at 50% wheel lock, got {moving.RollDegrees:F2}");
        Assert.True(moving.LocalSwayMs2 > 14.0f, $"Expected strong right-turn raw sway >14 m/s^2 at 50% wheel lock, got {moving.LocalSwayMs2:F2}");
    }

    [Fact]
    public void MameLuaV35_GameNameAndParentRom_ResolveDedicatedPerGameProfilesWithIndependentTuning()
    {
        var cfg = new AppConfig();
        using var bridge = new MameTcpBridgeSource(() => cfg.Hooks);

        // 1. OutRun clone ("outrundx" with parent_rom="outrun") -> parses game_name & resolves built-in "mame_outrun"
        Assert.True(bridge.IngestJsonLine(
            """{"adapter":"outrun","genre":"racing","rom":"outrundx","parent_rom":"outrun","game_name":"Out Run (deluxe sitdown)","in_game":true,"paused":false,"speed_kmh":180}""",
            DateTime.UtcNow));
        Assert.Equal("Out Run (deluxe sitdown)", bridge.ActiveGameName);
        Assert.Equal("outrun", bridge.ActiveParentRom);
        Assert.Equal("outrun", bridge.ActiveRomFamily);

        var outrunProfile = GameProfileCatalog.ResolveMameGameProfile(bridge.ActiveRomName, bridge.ActiveParentRom, bridge.ActiveGameName, bridge.ActiveRomGenre);
        Assert.Equal("mame_outrun", outrunProfile.Id);
        Assert.Equal("MAME: OutRun", outrunProfile.DisplayName);
        Assert.Equal(GameGenre.ArcadeRacing, outrunProfile.Genre);
        Assert.Equal(TelemetrySourceMode.MameHybridRacing, outrunProfile.RecommendedSource);

        // 2. Chase H.Q. -> resolves its own separate "mame_chasehq" profile
        var chaseProfile = GameProfileCatalog.ResolveMameGameProfile("chasehq", "", "Chase H.Q. (World)", GameGenre.ArcadeRacing);
        Assert.Equal("mame_chasehq", chaseProfile.Id);
        Assert.Equal("MAME: Chase H.Q.", chaseProfile.DisplayName);

        // 3. After Burner II -> resolves its own Flight profile ("mame_aburner", MameTcpHook default)
        var abProfile = GameProfileCatalog.ResolveMameGameProfile("aburner2", "aburner", "After Burner II", GameGenre.CombatJet);
        Assert.Equal("mame_aburner", abProfile.Id);
        Assert.Equal("MAME: After Burner I/II", abProfile.DisplayName);
        Assert.Equal(GameGenre.CombatJet, abProfile.Genre);
        Assert.Equal(TelemetrySourceMode.MameTcpHook, abProfile.RecommendedSource);

        // 4. Unlisted MAME ROM ("ridgerac" / "Ridge Racer (Rev. RR2, World)") -> creates dedicated dynamic profile "mame_ridgerac" ("MAME: Ridge Racer")
        var dynamicProfile = GameProfileCatalog.ResolveMameGameProfile("ridgerac", "", "Ridge Racer (Rev. RR2, World)", GameGenre.ArcadeRacing);
        Assert.Equal("mame_ridgerac", dynamicProfile.Id);
        Assert.Equal("MAME: Ridge Racer", dynamicProfile.DisplayName);
        Assert.True(AppConfig.IsMameGameId(dynamicProfile.Id));
        Assert.False(AppConfig.IsGenericMameGameId(dynamicProfile.Id));

        // 5. Independent per-game tuning storage: OutRun, Chase H.Q., and Ridge Racer never overwrite each other!
        cfg.Tuning.MasterGain = 0.72f;
        cfg.Tuning.RoadRumbleStrength = 0.25f;
        cfg.SaveActiveGameTuningProfile(outrunProfile.Id, outrunProfile.DisplayName);

        cfg.SwitchGameTuningProfile(outrunProfile.Id, chaseProfile.Id, saveOutgoing: true);
        cfg.Tuning.MasterGain = 0.91f;
        cfg.Tuning.RoadRumbleStrength = 1.40f;
        cfg.SaveActiveGameTuningProfile(chaseProfile.Id, chaseProfile.DisplayName);

        cfg.SwitchGameTuningProfile(chaseProfile.Id, dynamicProfile.Id, saveOutgoing: true);
        cfg.Tuning.MasterGain = 0.60f;
        cfg.SaveActiveGameTuningProfile(dynamicProfile.Id, dynamicProfile.DisplayName);

        Assert.True(cfg.SwitchGameTuningProfile(dynamicProfile.Id, outrunProfile.Id, saveOutgoing: true));
        Assert.Equal(0.72f, cfg.Tuning.MasterGain, 3);
        Assert.Equal(0.25f, cfg.Tuning.RoadRumbleStrength, 3);

        Assert.True(cfg.SwitchGameTuningProfile(outrunProfile.Id, chaseProfile.Id, saveOutgoing: true));
        Assert.Equal(0.91f, cfg.Tuning.MasterGain, 3);
        Assert.Equal(1.40f, cfg.Tuning.RoadRumbleStrength, 3);
    }

    [Fact]
    public void WindowsStartupSettings_DefaultsAndJsonRoundTrip()
    {
        var fresh = new AppConfig();
        Assert.False(fresh.StartWithWindows);
        Assert.Equal(AppStartupWindowMode.Normal, fresh.StartupWindowMode);

        string tempPath = Path.Combine(Path.GetTempPath(), $"mf_startup_{Guid.NewGuid():N}.json");
        try
        {
            fresh.StartWithWindows = true;
            fresh.StartupWindowMode = AppStartupWindowMode.Minimized;
            fresh.Save(tempPath);

            var loaded = AppConfig.Load(tempPath);
            Assert.True(loaded.StartWithWindows);
            Assert.Equal(AppStartupWindowMode.Minimized, loaded.StartupWindowMode);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void BrandingAssets_MultiSizeAppIcon_WidescreenSplash_AndAnimatedSplashXaml_AreValid()
    {
        string dir = AppContext.BaseDirectory;
        string? repoRoot = null;
        for (int i = 0; i < 7 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir, "SquadronsSimHubTelemetry.sln")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName!;
        }
        Assert.NotNull(repoRoot);

        // 1. Multi-resolution Windows AppIcon.ico (ICO magic 00 00 01 00 with >= 5 sizes)
        byte[] ico = File.ReadAllBytes(Path.Combine(repoRoot!, "src", "SquadronsTelemetry.App", "Assets", "AppIcon.ico"));
        Assert.True(ico.Length > 4096);
        Assert.Equal(0, ico[0]);
        Assert.Equal(0, ico[1]);
        Assert.Equal(1, ico[2]);
        Assert.Equal(0, ico[3]);
        int iconCount = ico[4] | (ico[5] << 8);
        Assert.True(iconCount >= 5, $"Expected multi-resolution AppIcon.ico (>=5 frames), got {iconCount}.");

        // 2. Widescreen 1600x900 PNG SplashScreen.png (PNG signature + IHDR width/height)
        byte[] png = File.ReadAllBytes(Path.Combine(repoRoot!, "src", "SquadronsTelemetry.App", "Assets", "SplashScreen.png"));
        Assert.True(png.Length > 32768);
        Assert.Equal(0x89, png[0]);
        Assert.Equal((byte)'P', png[1]);
        Assert.Equal((byte)'N', png[2]);
        Assert.Equal((byte)'G', png[3]);
        int pngW = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        int pngH = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        Assert.Equal(1600, pngW);
        Assert.Equal(900, pngH);

        // 3. SplashWindow.xaml preserves live animated LoadingBarFill, ShimmerTranslate, and dynamic SplashVersionText
        string splashXaml = File.ReadAllText(Path.Combine(repoRoot!, "src", "SquadronsTelemetry.App", "SplashWindow.xaml"));
        Assert.Contains("x:Name=\"LoadingBarFill\"", splashXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ShimmerTranslate\"", splashXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"SplashVersionText\"", splashXaml, StringComparison.Ordinal);
        Assert.Contains("Margin=\"16\"", splashXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void TelemetryEngine_SoftStartProgress_RampsSmoothlyAndReportsIsSoftStartRamping()
    {
        var cfg = new AppConfig();
        cfg.SimHub.OutputEnabled = false;
        cfg.Tuning.SoftStartSeconds = 1.0f;
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;

        using var engine = new TelemetryEngine(cfg);
        Assert.Equal(0f, engine.ActiveSoftStartProgress, 3);
        Assert.False(engine.IsSoftStartRamping);

        engine.EngageOutput();
        var raw = new TelemetryFrame
        {
            IsDataValid = true,
            IsSessionRunning = true,
            IsSessionPaused = false,
            PitchDegrees = 10f
        };

        // Step 0.25s into 1.0s Soft-Start -> clearly ramping
        for (int i = 0; i < 25; i++)
            engine.ProcessFrame(raw, 0.01f);

        Assert.True(engine.IsSoftStartRamping, $"Expected IsSoftStartRamping=true at ~25%, fade={engine.ActiveSoftStartProgress:F2}");
        Assert.InRange(engine.ActiveSoftStartProgress, 0.15f, 0.45f);

        // Complete the ramp -> no longer ramping
        for (int i = 0; i < 100; i++)
            engine.ProcessFrame(raw, 0.01f);

        Assert.False(engine.IsSoftStartRamping);
        Assert.True(engine.ActiveSoftStartProgress >= 0.99f);
    }

    [Fact]
    public void TelemetryEngine_WaitingOrGatedProfiles_NeverStickInSoftStartRampingAtZero()
    {
        // 1) MAME OutRun (MameHybridRacing) waiting for MAME Lua plugin -> must NOT report IsSoftStartRamping=true at 0%
        var mameCfg = new AppConfig();
        mameCfg.SimHub.OutputEnabled = false;
        mameCfg.Tuning.SoftStartSeconds = 1.0f;
        mameCfg.Tuning.OutputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;

        using var mameEngine = new TelemetryEngine(mameCfg);
        mameEngine.EngageOutput();

        var mameWaiting = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.MameHybridRacing,
            Genre = GameGenre.ArcadeRacing,
            IsSessionRunning = false,
            IsSessionPaused = true,
            IsDataValid = false,
            StatusMessage = "Hybrid Waiting for MAME Lua (Wheel: Simagic)"
        };
        var waitingOut = mameEngine.ProcessFrame(mameWaiting, 0.01f);
        Assert.Equal(0f, mameEngine.ActiveSoftStartProgress, 3);
        Assert.False(mameEngine.IsSoftStartRamping);
        Assert.True(mameEngine.IsTransmittingWaitingForActive);
        Assert.Equal("Waiting for MAME Lua Plugin", waitingOut.OutputGateStatus);

        // 2) MAME OutRun connected in Attract/Title screen (InGame=false, IsDataValid=true) -> still holding flat, NOT stuck ramping
        var mameAttract = mameWaiting with
        {
            IsDataValid = true,
            IsSessionRunning = false,
            IsSessionPaused = true,
            StatusMessage = "MAME Hybrid Attract/Menu (outrun) — Holding flat"
        };
        var attractOut = mameEngine.ProcessFrame(mameAttract, 0.01f);
        Assert.False(mameEngine.IsSoftStartRamping);
        Assert.True(mameEngine.IsTransmittingWaitingForActive);
        Assert.Equal("Waiting for MAME Race (Attract / Paused)", attractOut.OutputGateStatus);

        // 3) Once MAME OutRun enters an active race -> ramps smoothly 0% -> 100% and clears IsTransmittingWaitingForActive
        var mameRacing = mameAttract with
        {
            IsSessionRunning = true,
            IsSessionPaused = false,
            SpeedKmh = 180f,
            RollDegrees = -8f
        };
        for (int i = 0; i < 25; i++)
            mameEngine.ProcessFrame(mameRacing, 0.01f);
        Assert.True(mameEngine.IsSoftStartRamping);
        Assert.False(mameEngine.IsTransmittingWaitingForActive);
        Assert.InRange(mameEngine.ActiveSoftStartProgress, 0.15f, 0.45f);

        for (int i = 0; i < 100; i++)
            mameEngine.ProcessFrame(mameRacing, 0.01f);
        Assert.False(mameEngine.IsSoftStartRamping);
        Assert.False(mameEngine.IsTransmittingWaitingForActive);
        Assert.True(mameEngine.ActiveSoftStartProgress >= 0.99f);

        // 4) Non-MAME profiles (e.g. ControllerPhysics with OnlyWhenGameFocused while unfocused, or PauseSync) must also NOT stick in IsSoftStartRamping
        var focusCfg = new AppConfig();
        focusCfg.SimHub.OutputEnabled = false;
        focusCfg.Tuning.SoftStartSeconds = 1.0f;
        focusCfg.Tuning.OutputGateMode = TelemetryOutputGateMode.OnlyWhenGameFocused;
        bool focused = false;
        using var focusEngine = new TelemetryEngine(focusCfg, isGameFocused: () => focused);
        focusEngine.EngageOutput();

        var flightRaw = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            PitchDegrees = 12f
        };
        focusEngine.ProcessFrame(flightRaw, 0.01f);
        Assert.False(focusEngine.IsSoftStartRamping);
        Assert.True(focusEngine.IsTransmittingWaitingForActive);

        // Focus game -> ramps cleanly in
        focused = true;
        for (int i = 0; i < 25; i++)
            focusEngine.ProcessFrame(flightRaw, 0.01f);
        Assert.True(focusEngine.IsSoftStartRamping);
        Assert.False(focusEngine.IsTransmittingWaitingForActive);

        // Toggle Pause Sync ON -> immediately stops claiming "RAMPING IN" while fading to flat
        focusEngine.PauseSyncActive = true;
        focusEngine.ProcessFrame(flightRaw, 0.01f);
        Assert.False(focusEngine.IsSoftStartRamping);
        Assert.True(focusEngine.IsTransmittingWaitingForActive);
    }

    [Fact]
    public void Phase1A_SafetyThemeAndXamlIntegrity_BindingsSlidersAndNoLegacyNavyHexes()
    {
        string dir = AppContext.BaseDirectory;
        string? repoRoot = null;
        for (int i = 0; i < 7 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir, "SquadronsSimHubTelemetry.sln")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName!;
        }
        Assert.NotNull(repoRoot);

        string appRoot = Path.Combine(repoRoot!, "src", "SquadronsTelemetry.App");
        string themeXaml = File.ReadAllText(Path.Combine(appRoot, "Themes", "CockpitTheme.xaml"));
        string mainXaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        string tuningXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "TuningOutputsView.xaml"));

        // 1. Industrial Hardware Console tokens + Button StateLayer hover fix + safe Slider & Wheel-Lock guards
        Assert.Contains("#0E1114", themeXaml, StringComparison.Ordinal);
        Assert.Contains("#161A20", themeXaml, StringComparison.Ordinal);
        Assert.Contains("#272E3A", themeXaml, StringComparison.Ordinal);
        Assert.Contains("#3E495B", themeXaml, StringComparison.Ordinal);
        Assert.Contains("#FF5500", themeXaml, StringComparison.Ordinal);
        Assert.Contains("#FFA500", themeXaml, StringComparison.Ordinal);
        Assert.Contains("#16A34A", themeXaml, StringComparison.Ordinal);
        Assert.Contains("#DC2626", themeXaml, StringComparison.Ordinal);
        Assert.Contains("#F4F6F8", themeXaml, StringComparison.Ordinal);
        Assert.Contains("#8E9AA8", themeXaml, StringComparison.Ordinal);
        Assert.Contains("HazardStripeBrush", themeXaml, StringComparison.Ordinal);
        Assert.Contains("SegmentedProgressBar", themeXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"stateLayer\"", themeXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Value=\"#253A55\"", themeXaml, StringComparison.Ordinal);
        Assert.Contains("Property=\"LargeChange\" Value=\"0.10\"", themeXaml, StringComparison.Ordinal);
        Assert.Contains("Property=\"IsMoveToPointEnabled\" Value=\"False\"", themeXaml, StringComparison.Ordinal);
        Assert.Contains("PreventWheelHijack", themeXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("EffectFlashStoryboard", themeXaml, StringComparison.Ordinal);

        // 2. Brand lockup (unmodified motion_forge_app_icon_transparent.png + bundled Chakra Petch / Share Tech Mono + tagline)
        Assert.Contains("UseLayoutRounding=\"True\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Assets/motion_forge_app_icon_transparent.png", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Assets/Fonts/#Chakra Petch", themeXaml, StringComparison.Ordinal);
        Assert.Contains("Assets/Fonts/#Share Tech Mono", themeXaml, StringComparison.Ordinal);
        Assert.Contains("FEEL EVERY GAME.", mainXaml, StringComparison.Ordinal);
        Assert.Contains("TELEMETRY &amp; MOTION SYNTHESIS ENGINE", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding EngageEmergencyParkCommand}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ResetEmergencyParkCommand}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding CanToggleOutput}\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("LiveStopBrush", mainXaml, StringComparison.Ordinal);

        // 3. Friendly Hit Detector options + steady live LED dots in TuningOutputsView
        Assert.Contains("ImpactDetectionModeOptions", tuningXaml, StringComparison.Ordinal);
        Assert.Contains("LiveEffectLed", tuningXaml, StringComparison.Ordinal);

        // 4. Zero legacy navy / amber-collision hardcoded hexes across MainWindow and all 5 Views
        string[] viewFiles =
        [
            Path.Combine(appRoot, "MainWindow.xaml"),
            Path.Combine(appRoot, "Views", "LiveHudView.xaml"),
            Path.Combine(appRoot, "Views", "GameSetupView.xaml"),
            Path.Combine(appRoot, "Views", "ControllersView.xaml"),
            Path.Combine(appRoot, "Views", "TuningOutputsView.xaml"),
            Path.Combine(appRoot, "Views", "SimHubHealthView.xaml")
        ];
        string[] forbiddenHexes = ["#0B1018", "#0C121C", "#070B11", "#080D15", "#0A0F18", "#475569", "#64748B", "#B45309", "#F59E0B"];
        foreach (string vf in viewFiles)
        {
            string content = File.ReadAllText(vf);
            foreach (string hex in forbiddenHexes)
                Assert.DoesNotContain(hex, content, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void TelemetryEngine_InlineTestTargetMask_IsolatesMotionAndButtKickerIndependently()
    {
        var cfg = new AppConfig();
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.BoostMotionStrength = 1.0f;
        cfg.Tuning.BoostShakerIntensity = 1.0f;

        var idle = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsDataValid = true
        };

        // Case A: ButtKicker-only test target -> Motion axes MUST stay strictly 0 while ButtKicker fires!
        using (var engine = new TelemetryEngine(cfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            for (int i = 0; i < 15; i++)
                engine.ProcessFrame(idle, 0.01f);

            engine.TestTargetMask = TelemetryEngine.InlineTestTargetMask.ButtKicker;
            engine.TriggerTestAfterburnerBurst();

            float peakMotionSurge = 0f;
            float peakBk = 0f;
            for (int i = 0; i < 45; i++)
            {
                var p = engine.ProcessFrame(idle, 0.01f);
                peakMotionSurge = MathF.Max(peakMotionSurge, MathF.Abs(p.LocalSurgeMs2));
                peakBk = MathF.Max(peakBk, p.SuspVelFL);
            }

            Assert.Equal(0f, peakMotionSurge, 4);
            Assert.True(peakBk > 0.05f, $"Expected ButtKicker-only test burst peak > 0.05, got {peakBk:F4}");
        }

        // Case B: Motion-only test target -> ButtKicker MUST stay silent while Motion surge fires!
        using (var engine = new TelemetryEngine(cfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            for (int i = 0; i < 15; i++)
                engine.ProcessFrame(idle, 0.01f);

            engine.TestTargetMask = TelemetryEngine.InlineTestTargetMask.Motion;
            engine.TriggerTestAfterburnerBurst();

            float peakMotionSurge = 0f;
            float peakBk = 0f;
            for (int i = 0; i < 45; i++)
            {
                var p = engine.ProcessFrame(idle, 0.01f);
                peakMotionSurge = MathF.Max(peakMotionSurge, MathF.Abs(p.LocalSurgeMs2));
                peakBk = MathF.Max(peakBk, p.SuspVelFL);
            }

            Assert.True(peakMotionSurge > 0.2f, $"Expected Motion-only test burst surge > 0.2 m/s^2, got {peakMotionSurge:F4}");
            Assert.Equal(0f, peakBk, 4);
        }
    }

    [Fact]
    public void AppConfig_GlobalTactileHardwareAndFlattenedPerGameHotas_PersistAndMigrateCleanly()
    {
        var cfg = new AppConfig();

        // 1. Global ButtKicker layout + ShakeIt routing apply cleanly across game switches
        cfg.Tuning.ButtKickerLayout = ButtKickerLayoutMode.MultiCorner;
        cfg.Tuning.EnableSpeedRoadRumble = false;
        cfg.CaptureGlobalTactileHardwareFromTuning();

        cfg.SwitchGameTuningProfile("sw_squadrons", "mame_outrun", saveOutgoing: true);
        cfg.ApplyGlobalTactileHardwareToTuning();
        Assert.Equal(ButtKickerLayoutMode.MultiCorner, cfg.Tuning.ButtKickerLayout);
        Assert.False(cfg.Tuning.EnableSpeedRoadRumble);

        // 2. Legacy per-ship HOTAS profile ("rebel_galaxy_outlaw::Platypus") seamlessly migrates to flattened per-game slot
        string legacyKey = AppConfig.BuildShipProfileKey("rebel_galaxy_outlaw", "Platypus");
        cfg.PerShipHotasProfiles[legacyKey] = new HotasBindingSettings
        {
            ShipPresetName = "Platypus",
            PrimaryFireButton = 7,
            BoostButton = 11,
            ShipInertia = 0.72f
        };
        cfg.PerGameLastShipPreset["rebel_galaxy_outlaw"] = "Platypus";

        bool migrated = cfg.SwitchGameHotasProfile(string.Empty, "rebel_galaxy_outlaw", saveOutgoing: false);
        Assert.True(migrated);
        Assert.Equal(AppConfig.FlattenedPerGameHotasSlot, cfg.Hotas.ShipPresetName);
        Assert.Equal(7, cfg.Hotas.PrimaryFireButton);
        Assert.Equal(11, cfg.Hotas.BoostButton);
        Assert.Equal(0.72f, cfg.Hotas.ShipInertia, 3);

        // 3. Independent MinimizeToSystemTray defaults true regardless of StartupWindowMode
        Assert.Equal(AppStartupWindowMode.Normal, cfg.StartupWindowMode);
        Assert.True(cfg.MinimizeToSystemTray);
    }

    [Fact]
    public void Phase2_SidebarSubTabsEffectMatrixAndThresholdMeters_XamlIntegrity()
    {
        string dir = AppContext.BaseDirectory;
        string? repoRoot = null;
        for (int i = 0; i < 7 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir, "SquadronsSimHubTelemetry.sln")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName!;
        }
        Assert.NotNull(repoRoot);

        string appRoot = Path.Combine(repoRoot!, "src", "SquadronsTelemetry.App");
        string mainXaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        string gameXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "GameSetupView.xaml"));
        string tuningXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "TuningOutputsView.xaml"));
        string appsXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "SimHubHealthView.xaml"));
        string splashXaml = File.ReadAllText(Path.Combine(appRoot, "SplashWindow.xaml"));

        // Sidebar Rail + Grouped Searchable Game Picker in MainWindow
        Assert.Contains("SidebarNavButton", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ToggleSidebarCommand", mainXaml, StringComparison.Ordinal);
        Assert.Contains("FilteredGamePickerItems", mainXaml, StringComparison.Ordinal);
        Assert.Contains("ToggleFavoriteGameCommand", mainXaml, StringComparison.Ordinal);

        // Game & Controllers 2 sub-tabs + removed duplicated raw-JSON TextBoxes
        Assert.Contains("SubTab: Game, Hook &amp; Gate", gameXaml, StringComparison.Ordinal);
        Assert.Contains("SubTab: Controllers &amp; Bindings", gameXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("MameLatestRawJsonText", gameXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ExternalHookLatestRawJsonText", gameXaml, StringComparison.Ordinal);

        // Effect Matrix 3 sub-tabs + device isolation toggles + Mute buttons + Pill Reset + ThresholdMeterControl
        Assert.Contains("SubTab: Effect Matrix &amp; Test Bench", tuningXaml, StringComparison.Ordinal);
        Assert.Contains("SubTab: 6DOF Axis &amp; Safety", tuningXaml, StringComparison.Ordinal);
        Assert.Contains("SubTab: Hit Detector Sensors", tuningXaml, StringComparison.Ordinal);
        Assert.Contains("TestTargetMotion", tuningXaml, StringComparison.Ordinal);
        Assert.Contains("ToggleMuteEffectCommand", tuningXaml, StringComparison.Ordinal);
        Assert.Contains("ResetTargetSlider", tuningXaml, StringComparison.Ordinal);
        Assert.Contains("ThresholdMeterControl", tuningXaml, StringComparison.Ordinal);

        // Apps & Settings: Global ButtKicker hardware, Advanced Expander, independent MinimizeToSystemTray, VR Voice Previews
        Assert.Contains("ButtKickerLayoutOptions", appsXaml, StringComparison.Ordinal);
        Assert.Contains("<Expander", appsXaml, StringComparison.Ordinal);
        Assert.Contains("MinimizeToSystemTray", appsXaml, StringComparison.Ordinal);
        Assert.Contains("PreviewVoiceActivatedCommand", appsXaml, StringComparison.Ordinal);
        Assert.Contains("TestVoiceEStopCommand", appsXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("#475569", splashXaml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AutoProfileSwitchPopup_ConfigPayloadAndWindowWiring_Verified()
    {
        // 1. ShowProfileSwitchPopup defaults to true and persists across Save/Load
        var cfg = new AppConfig();
        Assert.True(cfg.ShowProfileSwitchPopup);

        string tempFile = Path.Combine(Path.GetTempPath(), $"mf_popup_cfg_{Guid.NewGuid():N}.json");
        try
        {
            cfg.ShowProfileSwitchPopup = false;
            cfg.Save(tempFile);
            var loaded = AppConfig.Load(tempFile);
            Assert.False(loaded.ShowProfileSwitchPopup);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }

        // 2. Notification payload formats clear profile-change message for both direct game and MAME ROM switches
        var direct = new AutoProfileSwitchNotification(
            ProfileId: "rebel_galaxy_outlaw",
            ProfileName: "Rebel Galaxy Outlaw",
            SourceSummary: "HOTAS / Gamepad Physics",
            IsMameDetection: false);
        Assert.Equal("AUTO-DETECT", direct.BadgeText);
        Assert.Equal("Motion Forge has been changed to profile: Rebel Galaxy Outlaw", direct.FullMessage);
        Assert.Contains("Detected running game", direct.DetailLine, StringComparison.Ordinal);

        var mame = new AutoProfileSwitchNotification(
            ProfileId: "mame_outrun",
            ProfileName: "OutRun",
            SourceSummary: "MAME Hybrid Racing",
            IsMameDetection: true,
            MameRomName: "outrun");
        Assert.Equal("MAME DETECTED", mame.BadgeText);
        Assert.Equal("Motion Forge has been changed to profile: OutRun", mame.FullMessage);
        Assert.Contains("MAME ROM: outrun", mame.DetailLine, StringComparison.Ordinal);

        // 3. Verify non-focus-stealing WPF toast window + logo asset + both direct & MAME auto-switch hooks
        string dir = AppContext.BaseDirectory;
        string? repoRoot = null;
        for (int i = 0; i < 7 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir, "SquadronsSimHubTelemetry.sln")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName!;
        }
        Assert.NotNull(repoRoot);

        string appRoot = Path.Combine(repoRoot!, "src", "SquadronsTelemetry.App");
        string toastXaml = File.ReadAllText(Path.Combine(appRoot, "ProfileSwitchToastWindow.xaml"));
        string toastCs = File.ReadAllText(Path.Combine(appRoot, "ProfileSwitchToastWindow.xaml.cs"));
        string mainVmCs = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.cs"));
        string hooksVmCs = File.ReadAllText(Path.Combine(appRoot, "ViewModels", "MainViewModel.GameAndHooks.cs"));
        string mainWindowCs = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"));
        string appsXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "SimHubHealthView.xaml"));

        Assert.Contains("ShowActivated=\"False\"", toastXaml, StringComparison.Ordinal);
        Assert.Contains("Topmost=\"True\"", toastXaml, StringComparison.Ordinal);
        Assert.Contains("WsExNoActivate", toastCs, StringComparison.Ordinal);
        Assert.Contains("WmMouseActivate", toastCs, StringComparison.Ordinal);
        Assert.Contains("Assets/AppIcon.ico", toastCs, StringComparison.Ordinal);
        Assert.Contains("NotifyAutoProfileSwitched(", mainVmCs, StringComparison.Ordinal);
        Assert.Contains("NotifyAutoProfileSwitched(", hooksVmCs, StringComparison.Ordinal);
        Assert.Contains("AutoProfileSwitched += OnAutoProfileSwitched", mainWindowCs, StringComparison.Ordinal);
        Assert.Contains("ShowProfileSwitchPopup", appsXaml, StringComparison.Ordinal);
        Assert.Contains("TestProfileSwitchPopupCommand", appsXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void DedicatedIndustrialTextures_ExistAndAreWiredIntoThemeAndControls()
    {
        string dir = AppContext.BaseDirectory;
        string? repoRoot = null;
        for (int i = 0; i < 7 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir, "SquadronsSimHubTelemetry.sln")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName!;
        }
        Assert.NotNull(repoRoot);

        string appRoot = Path.Combine(repoRoot!, "src", "SquadronsTelemetry.App");
        Assert.True(File.Exists(Path.Combine(appRoot, "Assets", "Textures", "brushed_gunmetal_tile.png")));
        Assert.True(File.Exists(Path.Combine(appRoot, "Assets", "Textures", "attitude_bezel_transparent.png")));
        Assert.True(File.Exists(Path.Combine(appRoot, "Assets", "Textures", "crt_bezel_overlay.png")));

        string csproj = File.ReadAllText(Path.Combine(appRoot, "SquadronsTelemetry.App.csproj"));
        string themeXaml = File.ReadAllText(Path.Combine(appRoot, "Themes", "CockpitTheme.xaml"));
        string horizonCs = File.ReadAllText(Path.Combine(appRoot, "Controls", "ArtificialHorizonControl.cs"));
        string waveformCs = File.ReadAllText(Path.Combine(appRoot, "Controls", "TelemetryWaveformControl.cs"));

        Assert.Contains("Assets\\Textures\\*.png", csproj, StringComparison.Ordinal);
        Assert.Contains("Assets/Textures/brushed_gunmetal_tile.png", themeXaml, StringComparison.Ordinal);
        Assert.Contains("BrushedGunmetalTileBrush", themeXaml, StringComparison.Ordinal);
        Assert.Contains("Assets/Textures/attitude_bezel_transparent.png", horizonCs, StringComparison.Ordinal);
        Assert.Contains("Assets/Textures/crt_bezel_overlay.png", waveformCs, StringComparison.Ordinal);
    }

    private sealed class StubInputProvider : IFlightInputProvider
    {
        public FlightControlInput Current { get; set; } = new();
        public FlightControlInput ReadInput(HotasBindingSettings bindings) => Current;
        public IReadOnlyList<string> EnumerateDevices() => [Current.ActiveDeviceName];
    }
}
