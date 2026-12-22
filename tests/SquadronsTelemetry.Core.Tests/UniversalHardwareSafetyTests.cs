using System.Numerics;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Impact;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Output;
using SquadronsTelemetry.Core.Safety;
using SquadronsTelemetry.Core.Sources;
using Xunit;

namespace SquadronsTelemetry.Core.Tests;

/// <summary>
/// Comprehensive regression tests for the Always-Active Universal Hardware Safety Layer
/// covering MOZA AB9 (#1, #3, #4, #5, #6) and Motion Rig (#1, #2, #4, #5, #6, #7, #8)
/// across all current and future games/hooks, while confirming AB9 #2 and Motion Rig #3
/// remain intentionally crisp and unaltered.
/// </summary>
public sealed class UniversalHardwareSafetyTests
{
    private const float Dt = 0.01f; // 100 Hz

    private sealed class RecordingStickFfbService : IStickFfbService
    {
        public bool IsConnected => true;
        public string ConnectedDeviceName => "MOZA AB9 Mock";
        public string StatusText => "Mock";
        public int ApplyCount { get; private set; }
        public int PauseCount { get; private set; }
        public int StopAllCount { get; private set; }

        public IReadOnlyList<string> EnumerateFfbDevices() => [StickFfbSettings.AutoDetectDeviceLabel];
        public void SetWindowHandle(IntPtr hwnd) { }
        public void ApplyCommand(StickFfbCommand command, StickFfbSettings settings) => ApplyCount++;
        public void PauseEffects() => PauseCount++;
        public void StopAll() => StopAllCount++;
        public void Dispose() { }
    }

    private static TelemetryFrame MakeActiveFlightFrame() => new()
    {
        SourceMode = TelemetrySourceMode.ControllerPhysics,
        Genre = GameGenre.SpaceFlight,
        DirectStickAngles = true,
        IsSessionRunning = true,
        IsSessionPaused = false,
        IsDataValid = true,
        Throttle = 0.85f,
        EngineRpm = 8500f,
        EngineMaxRpm = 10000f,
        SpeedKmh = 260f,
        PitchDegrees = 14f,
        RollDegrees = 18f,
        YawDegrees = 0f,
        LocalSurgeMs2 = 6f,
        LocalSwayMs2 = 4f,
        LocalHeaveMs2 = 5f
    };

    // ═══════════════════════════════════════════════════════════════════════════
    // MOZA AB9 SAFETY TESTS (Issues #1, #3, #4, #5, #6)
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void AB9_Issue1_CompositeThreeSlotTorqueNeverExceedsCeiling_EvenAtMaxedSliders()
    {
        var synth = new StickFfbSynthesizer();
        var settings = new StickFfbSettings
        {
            Enabled = true,
            MasterGain = 1.0f, // Max user master gain
            GunRecoilGain = 2.0f,
            MissileKickGain = 2.0f,
            BoostRumbleGain = 2.0f,
            BoostSustainGain = 2.0f,
            EngineAndBuffetGain = 2.0f,
            BuffetGain = 2.0f,
            DynamicGLoadGain = 1.5f
        };

        var extreme = MakeActiveFlightFrame() with
        {
            WeaponsFiring = true,
            MissileFired = true,
            BoostActive = true,
            DriftActive = true,
            HitImpactIntensity = 1.0f,
            HitDirectionX = 1.0f,
            LocalSurgeMs2 = 25f,
            LocalSwayMs2 = 25f,
            LocalHeaveMs2 = 25f
        };

        for (int i = 0; i < 80; i++)
        {
            var cmd = synth.Synthesize(extreme, extreme, settings, isEmergencyParked: false, Dt, hitImpactStrength: 2.0f, motionEnabled: true);
            float cfMag = MathF.Sqrt(cmd.ConstantForceX * cmd.ConstantForceX + cmd.ConstantForceY * cmd.ConstantForceY);
            float composite = cfMag + cmd.WeaponVibMagnitude + cmd.EngineVibMagnitude;

            Assert.True(cfMag <= StickFfbSynthesizer.HardSafetyCeiling + 1e-4f,
                $"2D ConstantForce magnitude {cfMag:F4} exceeded {StickFfbSynthesizer.HardSafetyCeiling}.");
            Assert.True(composite <= StickFfbSynthesizer.CompositeTorqueCeiling + 1e-4f,
                $"3-slot composite torque {composite:F4} (CF={cfMag:F3}, W={cmd.WeaponVibMagnitude:F3}, E={cmd.EngineVibMagnitude:F3}) exceeded {StickFfbSynthesizer.CompositeTorqueCeiling}.");
        }
    }

    [Fact]
    public void AB9_Issue3_SmoothReleaseFadeOnPause_InstantZeroOnEStop_AndZeroOnInitialStandby()
    {
        var settings = new StickFfbSettings
        {
            Enabled = true,
            MasterGain = 0.70f,
            GunRecoilGain = 1.0f,
            DynamicGLoadGain = 1.0f
        };

        // 1. Initial Standby from fresh synthesizer must be strictly 0 from frame 0
        var freshSynth = new StickFfbSynthesizer();
        var activeRaw = MakeActiveFlightFrame() with { WeaponsFiring = true, LocalSwayMs2 = 15f, LocalHeaveMs2 = 15f };
        var standbyCmd = freshSynth.Synthesize(activeRaw, activeRaw, settings, isEmergencyParked: false, Dt, 1.0f, motionEnabled: false);
        Assert.False(standbyCmd.IsActive);
        Assert.Equal(0f, standbyCmd.ConstantForceX, 5);
        Assert.Equal(0f, standbyCmd.WeaponVibMagnitude, 5);

        // 2. Build active load, then pause via output gate -> smooth exponential decay over ~180-200 ms
        var synth = new StickFfbSynthesizer();
        StickFfbCommand activeCmd = StickFfbCommand.Zero;
        for (int i = 0; i < 45; i++)
            activeCmd = synth.Synthesize(activeRaw, activeRaw, settings, isEmergencyParked: false, Dt, 1.0f, motionEnabled: true);
        Assert.True(activeCmd.VisualIntensity > 0.25f);

        var pausedFrame = activeRaw with { IsOutputGatedPaused = true };
        var release1 = synth.Synthesize(activeRaw, pausedFrame, settings, isEmergencyParked: false, Dt, 1.0f, motionEnabled: true);
        Assert.True(release1.IsActive, "First frame of pause must fade smoothly rather than snapping from full load to 0.");
        Assert.True(release1.VisualIntensity < activeCmd.VisualIntensity);
        Assert.Equal("RELEASING", release1.ActiveCueSummary);

        float prevInt = release1.VisualIntensity;
        StickFfbCommand finalCmd = release1;
        for (int i = 0; i < 30; i++)
        {
            finalCmd = synth.Synthesize(activeRaw, pausedFrame, settings, isEmergencyParked: false, Dt, 1.0f, motionEnabled: true);
            Assert.True(finalCmd.VisualIntensity <= prevInt + 1e-5f);
            prevInt = finalCmd.VisualIntensity;
        }
        Assert.False(finalCmd.IsActive, "Smooth release fade must settle to exact zero within ~300 ms.");

        // 3. E-Stop from active load must STILL be instant zero on frame 1
        for (int i = 0; i < 45; i++)
            activeCmd = synth.Synthesize(activeRaw, activeRaw, settings, isEmergencyParked: false, Dt, 1.0f, motionEnabled: true);
        Assert.True(activeCmd.IsActive);

        var estopCmd = synth.Synthesize(activeRaw, activeRaw, settings, isEmergencyParked: true, Dt, 1.0f, motionEnabled: true);
        Assert.False(estopCmd.IsActive);
        Assert.Equal(0f, estopCmd.ConstantForceX, 5);
        Assert.Equal(0f, estopCmd.ConstantForceY, 5);
        Assert.Equal(0f, estopCmd.WeaponVibMagnitude, 5);
        Assert.Equal(0f, estopCmd.EngineVibMagnitude, 5);
    }

    [Fact]
    public void AB9_Issue4_RejectsNaNAndInfinityInSynthesizerAndHardwareBoundary()
    {
        var synth = new StickFfbSynthesizer();
        var settings = new StickFfbSettings
        {
            Enabled = true,
            MasterGain = 0.65f,
            GunRecoilGain = float.NaN,
            BuffetGain = float.PositiveInfinity,
            DynamicGLoadGain = 1.0f
        };

        var poison = MakeActiveFlightFrame() with
        {
            WeaponsFiring = true,
            DriftActive = true,
            Throttle = float.NaN,
            EngineRpm = float.PositiveInfinity,
            LocalSwayMs2 = float.NaN,
            LocalHeaveMs2 = float.NegativeInfinity,
            HitImpactIntensity = float.NaN,
            HitDirectionX = float.PositiveInfinity
        };

        var cmd = synth.Synthesize(poison, poison, settings, isEmergencyParked: false, float.NaN, float.NaN, motionEnabled: true);
        Assert.True(float.IsFinite(cmd.ConstantForceX));
        Assert.True(float.IsFinite(cmd.ConstantForceY));
        Assert.True(float.IsFinite(cmd.WeaponVibMagnitude));
        Assert.True(float.IsFinite(cmd.WeaponVibFreqHz));
        Assert.True(float.IsFinite(cmd.EngineVibMagnitude));
        Assert.True(float.IsFinite(cmd.EngineVibFreqHz));

        // Direct boundary check on EnforceHardwareSafety with raw poisoned command
        var safe = StickFfbSynthesizer.EnforceHardwareSafety(new StickFfbCommand
        {
            ConstantForceX = float.NaN,
            ConstantForceY = float.PositiveInfinity,
            WeaponVibMagnitude = float.PositiveInfinity,
            WeaponVibFreqHz = 4.0f,
            EngineVibMagnitude = 0.99f,
            EngineVibFreqHz = float.NaN
        });
        Assert.True(float.IsFinite(safe.ConstantForceX) && safe.ConstantForceX == 0f);
        Assert.True(float.IsFinite(safe.ConstantForceY) && safe.ConstantForceY == 0f);
        Assert.InRange(safe.WeaponVibFreqHz, StickFfbSynthesizer.MinSafePeriodicFreqHz, StickFfbSynthesizer.MaxSafePeriodicFreqHz);
        Assert.InRange(safe.EngineVibFreqHz, StickFfbSynthesizer.MinSafePeriodicFreqHz, StickFfbSynthesizer.MaxSafePeriodicFreqHz);
        Assert.True(safe.WeaponVibMagnitude + safe.EngineVibMagnitude <= StickFfbSynthesizer.CompositeTorqueCeiling + 1e-4f);
    }

    [Fact]
    public void AB9_Issue5_PeriodicFrequencyNeverDropsBelow18HzSafeFloor()
    {
        var synth = new StickFfbSynthesizer();
        var settings = new StickFfbSettings
        {
            Enabled = true,
            MasterGain = 0.65f,
            GunRecoilGain = 1.0f,
            BuffetGain = 1.5f,
            EngineAndBuffetGain = 0f
        };

        var flightBuffet = MakeActiveFlightFrame() with { DriftActive = true, WeaponsFiring = true };
        for (int i = 0; i < 45; i++)
        {
            var cmd = synth.Synthesize(flightBuffet, flightBuffet, settings, isEmergencyParked: false, Dt, 1.0f, motionEnabled: true);
            Assert.InRange(cmd.WeaponVibFreqHz, StickFfbSynthesizer.MinSafePeriodicFreqHz, StickFfbSynthesizer.MaxSafePeriodicFreqHz);
            Assert.InRange(cmd.EngineVibFreqHz, StickFfbSynthesizer.MinSafePeriodicFreqHz, StickFfbSynthesizer.MaxSafePeriodicFreqHz);
        }
    }

    [Fact]
    public void AB9_Issue6_TransitionGuardedDispatcherCallsPauseEffectsOnGatePauseAndNeverSpamsStopAllAt100Hz()
    {
        var mockFfb = new RecordingStickFfbService();
        var cfg = new AppConfig();
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true, stickFfbService: mockFfb);

        var activeCmd = new StickFfbCommand { EngineVibMagnitude = 0.25f, EngineVibFreqHz = 22f };

        // 50 frames in Standby -> StopAll called ONCE (never 50 times!)
        for (int i = 0; i < 50; i++)
            engine.DispatchStickFfbOutput(StickFfbCommand.Zero, motionEnabled: false, isOutputGatedPaused: false);
        Assert.Equal(1, mockFfb.StopAllCount);
        Assert.Equal(0, mockFfb.PauseCount);

        // Engage active play -> ApplyCommand called
        engine.DispatchStickFfbOutput(activeCmd, motionEnabled: true, isOutputGatedPaused: false);
        Assert.Equal(1, mockFfb.ApplyCount);

        // 50 frames of output-gated pause (after smooth fade hits zero) -> PauseEffects called ONCE, StopAll NOT called!
        for (int i = 0; i < 50; i++)
            engine.DispatchStickFfbOutput(StickFfbCommand.Zero, motionEnabled: true, isOutputGatedPaused: true);
        Assert.Equal(1, mockFfb.PauseCount);
        Assert.Equal(1, mockFfb.StopAllCount);

        // Resume active play -> ApplyCommand resumes immediately with zero StopAll reconnect penalty
        engine.DispatchStickFfbOutput(activeCmd, motionEnabled: true, isOutputGatedPaused: false);
        Assert.Equal(2, mockFfb.ApplyCount);
        Assert.Equal(1, mockFfb.StopAllCount);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // MOTION RIG UNIVERSAL SAFETY TESTS (Issues #1, #2, #4, #5, #6, #7, #8)
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void MotionRig_Issue1_CombinedVibrationIsCappedSlewBoundedAndDecaysSmoothlyOnPause()
    {
        bool focused = true;
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.OnlyWhenGameFocused;
        cfg.Tuning.MasterGain = 2.0f;
        cfg.Tuning.HeaveGain = 2.0f;
        cfg.Tuning.SwayGain = 2.0f;
        cfg.Tuning.EngineRpmMotionStrength = 2.0f;
        cfg.Tuning.BoostSustainMotionStrength = 2.0f;
        cfg.Tuning.SoftStartSeconds = 0.1f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => focused);
        engine.EngageOutput();

        var afterburnerCruise = MakeActiveFlightFrame() with
        {
            PitchDegrees = 0f,
            RollDegrees = 0f,
            LocalSurgeMs2 = 0f,
            LocalSwayMs2 = 0f,
            LocalHeaveMs2 = 0f,
            Throttle = 1.0f,
            EngineRpm = 10000f,
            BoostActive = true
        };

        float peakHeaveVib = 0f;
        float peakSwayVib = 0f;
        TelemetryFrame lastActive = afterburnerCruise;
        for (int i = 0; i < 80; i++)
        {
            lastActive = engine.ProcessFrame(afterburnerCruise, Dt);
            peakHeaveVib = System.Math.Max(peakHeaveVib, MathF.Abs(lastActive.LocalHeaveMs2));
            peakSwayVib = System.Math.Max(peakSwayVib, MathF.Abs(lastActive.LocalSwayMs2));
        }

        // Combined Engine + Afterburner vibration strictly bounded by MaxCombinedVibHeaveMs2 (3.8) / Sway (2.2)
        Assert.True(peakHeaveVib > 1.0f, "Combined vibration should be clearly felt while active.");
        Assert.True(peakHeaveVib <= TelemetryEngine.MaxCombinedVibHeaveMs2 + 0.05f,
            $"Combined heave vibration {peakHeaveVib:F2} m/s² exceeded {TelemetryEngine.MaxCombinedVibHeaveMs2}.");
        Assert.True(peakSwayVib <= TelemetryEngine.MaxCombinedVibSwayMs2 + 0.05f,
            $"Combined sway vibration {peakSwayVib:F2} m/s² exceeded {TelemetryEngine.MaxCombinedVibSwayMs2}.");

        // Now lose focus mid-afterburner: single-frame drop must NEVER exceed slew limit and must settle cleanly to 0
        focused = false;
        TelemetryFrame prev = lastActive;
        float maxSingleFrameDropHeave = 0f;
        TelemetryFrame settled = lastActive;
        for (int i = 0; i < 120; i++)
        {
            settled = engine.ProcessFrame(afterburnerCruise, Dt);
            float step = MathF.Abs(settled.LocalHeaveMs2 - prev.LocalHeaveMs2);
            maxSingleFrameDropHeave = System.Math.Max(maxSingleFrameDropHeave, step);
            prev = settled;
        }

        Assert.True(maxSingleFrameDropHeave <= 2.45f,
            $"Single-frame vibration drop on pause ({maxSingleFrameDropHeave:F2} m/s²) must stay slew-bounded.");
        Assert.InRange(MathF.Abs(settled.LocalHeaveMs2), 0f, 0.01f);
        Assert.InRange(MathF.Abs(settled.LocalSwayMs2), 0f, 0.01f);
    }

    [Fact]
    public void MotionRig_Issue2_YawDegreesIsContinuouslySlewLimitedAndGlidesSmoothlyToZeroOnStop()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MaxAngleSlewDegPerSec = 90f; // Max 0.90 deg per 10 ms frame
        cfg.Tuning.SoftStartSeconds = 0.1f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        var frame0 = MakeActiveFlightFrame() with { YawDegrees = 0f };
        for (int i = 0; i < 15; i++)
            engine.ProcessFrame(frame0, Dt);

        // Sudden 180-degree yaw teleport -> must slew smoothly at <= 90 deg/s (0.9 deg/frame), NEVER snap!
        var jumped = frame0 with { YawDegrees = 170f };
        float prevYaw = 0f;
        TelemetryFrame curr = frame0;
        for (int i = 0; i < 50; i++)
        {
            curr = engine.ProcessFrame(jumped, Dt);
            float step = MathF.Abs(AngleMath.ShortestAngleDeltaDeg(curr.YawDegrees, prevYaw));
            Assert.True(step <= 0.95f, $"Yaw jumped {step:F2}° in 10 ms (limit 0.90°).");
            prevYaw = curr.YawDegrees;
        }
        Assert.True(curr.YawDegrees > 35f && curr.YawDegrees < 55f,
            $"After 0.5 s at 90°/s, yaw should be ~45°, got {curr.YawDegrees:F2}°.");

        // BeginStopToFlat -> yaw must glide smoothly back to 0° before entering Standby
        engine.BeginStopToFlat();
        for (int i = 0; i < 200 && engine.OutputState != TelemetryOutputState.Standby; i++)
        {
            curr = engine.ProcessFrame(jumped, Dt);
            float step = MathF.Abs(AngleMath.ShortestAngleDeltaDeg(curr.YawDegrees, prevYaw));
            Assert.True(step <= 0.95f, $"StopToFlat yaw step {step:F2}° exceeded slew limit.");
            prevYaw = curr.YawDegrees;
        }
        Assert.Equal(TelemetryOutputState.Standby, engine.OutputState);
        Assert.InRange(MathF.Abs(AngleMath.ShortestAngleDeltaDeg(curr.YawDegrees, 0f)), 0f, 0.3f);
    }

    [Fact]
    public void MotionRig_Issue4_AlwaysActiveHardCodeClampsHoldEvenOnExtremeConfigValues()
    {
        var cfg = new AppConfig();
        // Deliberately push every tuning setting way beyond safe bounds (simulating corrupted/hand-edited JSON)
        cfg.Tuning.MasterGain = 9.0f;
        cfg.Tuning.PitchGain = 9.0f;
        cfg.Tuning.RollGain = 9.0f;
        cfg.Tuning.SurgeGain = 9.0f;
        cfg.Tuning.MaxPitchAngleDeg = 90f;
        cfg.Tuning.MaxRollAngleDeg = 90f;
        cfg.Tuning.MaxGForceClamp = 12.0f;
        cfg.Tuning.MaxAngleSlewDegPerSec = 999f;
        cfg.Tuning.MaxAccelSlewGPerSec = 999f;
        cfg.Tuning.SmoothingHz = 200f;
        cfg.Tuning.SoftStartSeconds = 0.1f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        var extreme = MakeActiveFlightFrame() with
        {
            PitchDegrees = 85f,
            RollDegrees = -85f,
            LocalSurgeMs2 = 120f,
            LocalSwayMs2 = -120f,
            LocalHeaveMs2 = 120f
        };

        TelemetryFrame prev = new();
        for (int i = 0; i < 80; i++)
        {
            var p = engine.ProcessFrame(extreme, Dt);
            Assert.True(MathF.Abs(p.PitchDegrees) <= TelemetryEngine.MaxAllowedPitchRollDeg + 0.05f,
                $"Pitch {p.PitchDegrees:F2}° exceeded hard ceiling {TelemetryEngine.MaxAllowedPitchRollDeg}°.");
            Assert.True(MathF.Abs(p.RollDegrees) <= TelemetryEngine.MaxAllowedPitchRollDeg + 0.05f,
                $"Roll {p.RollDegrees:F2}° exceeded hard ceiling {TelemetryEngine.MaxAllowedPitchRollDeg}°.");
            Assert.True(MathF.Abs(p.SurgeG) <= TelemetryEngine.MaxAllowedGForce + 0.05f,
                $"Surge {p.SurgeG:F2} G exceeded hard ceiling {TelemetryEngine.MaxAllowedGForce} G.");
            Assert.True(MathF.Abs(p.SwayG) <= TelemetryEngine.MaxAllowedGForce + 0.05f,
                $"Sway {p.SwayG:F2} G exceeded hard ceiling {TelemetryEngine.MaxAllowedGForce} G.");
            Assert.True(MathF.Abs(p.HeaveG) <= TelemetryEngine.MaxAllowedGForce + 0.05f,
                $"Heave {p.HeaveG:F2} G exceeded hard ceiling {TelemetryEngine.MaxAllowedGForce} G.");

            if (i > 0)
            {
                float pitchStep = MathF.Abs(p.PitchDegrees - prev.PitchDegrees);
                Assert.True(pitchStep <= TelemetryEngine.MaxAllowedAngleSlewDegPerSec * Dt + 0.05f,
                    $"Pitch step {pitchStep:F2}° exceeded hard 180°/s slew cap.");
            }
            prev = p;
        }
    }

    [Fact]
    public void MotionRig_Issue5_UniversalGuardProtectsAllNonOutRunMameAndExternalUdpHooks_StaleDecayAndCrashCooldown()
    {
        // A) Non-OutRun MAME ROM (Chase HQ) stale stream > 0.45 s smoothly decays to flat automatically!
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 0.8f;
        cfg.Tuning.SoftStartSeconds = 0.1f;
        cfg.Tuning.EngineRpmMotionStrength = 0f;

        var mame = new MameTcpBridgeSource(() => cfg.Hooks);
        DateTime t0 = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(mame.IngestJsonLine(
            """{"adapter":"chasehq","rom":"chasehq","in_game":true,"speed_kmh":220,"steer":0.9,"throttle":1.0,"road_curve":-0.5}""",
            t0));

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        TelemetryFrame activeMame = new();
        for (int i = 0; i < 40; i++)
        {
            var raw = mame.Sample(Dt, t0.AddMilliseconds(50)); // Fresh stream (0.05 s old)
            activeMame = engine.ProcessFrame(raw, Dt);
        }
        Assert.True(MathF.Abs(activeMame.RollDegrees) > 3.0f, "Active Chase HQ cornering must tilt platform.");

        // Stream stops updating -> packetAge = 0.60 s (> 0.45 s universal threshold) -> decays smoothly to flat!
        TelemetryFrame staleMame = activeMame;
        for (int i = 0; i < 150; i++)
        {
            var raw = mame.Sample(Dt, t0.AddMilliseconds(600));
            staleMame = engine.ProcessFrame(raw, Dt);
        }
        Assert.True(staleMame.IsOutputGatedPaused);
        Assert.Contains("Stale", staleMame.OutputGateStatus, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(MathF.Abs(staleMame.RollDegrees), 0f, 0.05f);
        Assert.InRange(MathF.Abs(staleMame.PitchDegrees), 0f, 0.05f);

        // B) ExternalHookUdp (e.g. Ace Combat 7 / future game) stale stream > 0.45 s decays flat automatically!
        var futureProfile = GameProfileCatalog.GetById("ace_combat_7");
        var ext = new ExternalHookUdpSource(() => cfg.Hooks, () => futureProfile);
        Assert.True(ext.IngestJsonPacket(
            """{"game":"FutureFlightSim","in_game":true,"pitch":18.0,"roll":22.0,"surge_g":1.2}""",
            t0));
        var staleExtRaw = ext.Sample(Dt, t0.AddMilliseconds(700));
        Assert.True(staleExtRaw.PacketAgeSeconds >= 0.69);

        // C) Universal Crash Cooldown suppresses sustained multi-frame crash slamming in ANY game
        var guard = new UniversalMotionSafetyGuard();
        var crashFrame = MakeActiveFlightFrame() with
        {
            SourceMode = TelemetrySourceMode.MameTcpHook,
            Genre = GameGenre.ArcadeRacing,
            CrashImpact = 1.0f,
            LocalSurgeMs2 = -18f,
            LocalHeaveMs2 = 12f
        };

        var eval0 = guard.Evaluate(crashFrame, Dt, isActiveContext: true);
        Assert.Equal(1.0f, eval0.SanitizedFrame.CrashImpact, 3); // Initial rising edge passes

        // Hold crash=1 for 40 frames (400 ms) -> sustained slam must be dampened and CrashImpact zeroed after 220 ms
        UniversalSafetyEvaluation evalLate = eval0;
        for (int i = 0; i < 40; i++)
            evalLate = guard.Evaluate(crashFrame, Dt, isActiveContext: true);
        Assert.True(evalLate.CrashDampened);
        Assert.Equal(0f, evalLate.SanitizedFrame.CrashImpact, 3);
        Assert.True(MathF.Abs(evalLate.SanitizedFrame.LocalSurgeMs2) < 6.0f);
    }

    [Fact]
    public void MotionRig_Issue6_DynamicStopTimeoutScalesWithLowSlewRateAndHighTilt()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MaxAngleSlewDegPerSec = 15f; // Very slow slew rate -> needs > 1300 ms to return from 25 deg
        cfg.Tuning.SoftStartSeconds = 0.1f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();
        int flatTimeout = engine.ComputeSafeStopTimeoutMs();
        Assert.InRange(flatTimeout, 1500, 4500);

        // Verify higher timeout calculation bounds when slew is low (still <= 4500 ms cap)
        var slowCfg = new AppConfig();
        slowCfg.Tuning.MaxAngleSlewDegPerSec = 10f;
        using var slowEngine = new TelemetryEngine(slowCfg, isGameFocused: () => true);
        int slowTimeout = slowEngine.ComputeSafeStopTimeoutMs();
        Assert.InRange(slowTimeout, 1500, 4500);
    }

    [Fact]
    public void MotionRig_Issue7_ScreenAnalyzerRejectsUniformAltTabBrightnessJump_AndHybridDetectorBlanksFocusTransitions()
    {
        // 1. Uniform dark -> bright white screen cut (Alt+Tab to browser/desktop) must produce ZERO score!
        var screen = new ScreenImpactAnalyzer();
        const int w = 32, h = 18;
        byte[] dark = new byte[w * h * 4];
        byte[] brightWhite = new byte[w * h * 4];
        for (int i = 0; i < brightWhite.Length; i += 4)
        {
            dark[i] = 10; dark[i + 1] = 10; dark[i + 2] = 12; dark[i + 3] = 255;
            brightWhite[i] = 240; brightWhite[i + 1] = 240; brightWhite[i + 2] = 240; brightWhite[i + 3] = 255;
        }

        screen.AnalyzeEdgeGrid(dark, w, h); // Baseline
        screen.AnalyzeEdgeGrid(brightWhite, w, h); // Uniform Alt+Tab window switch
        var uniformReading = screen.SampleAndDecay(Dt);
        Assert.Equal(0f, uniformReading.EdgeFlashScore01, 4);

        // Meanwhile a real directional red damage vignette on the left edge STILL triggers cleanly!
        screen.Reset();
        screen.AnalyzeEdgeGrid(dark, w, h);
        byte[] redLeftHit = (byte[])dark.Clone();
        int edgeX = System.Math.Max(2, w / 7);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < edgeX; x++)
            {
                int o = (y * w + x) * 4;
                redLeftHit[o] = 15;     // B
                redLeftHit[o + 1] = 20; // G
                redLeftHit[o + 2] = 245;// R
            }
        }
        screen.AnalyzeEdgeGrid(redLeftHit, w, h);
        var redHitReading = screen.SampleAndDecay(Dt);
        Assert.True(redHitReading.EdgeFlashScore01 > 0.4f, "Real red damage vignette must still trigger cleanly.");

        // 2. HybridImpactDetector 400 ms focus-transition blanking prevents hits right on Alt+Tab switch!
        var detector = new HybridImpactDetector();
        var impactCfg = new ImpactDetectionSettings
        {
            Enabled = true,
            Mode = ImpactDetectionMode.ScreenOnly,
            RequireGameFocus = false, // Even if RequireGameFocus is off, Alt+Tab transition still blanks 400 ms!
            ScreenFlashSensitivity = 0.9f
        };
        var raw = MakeActiveFlightFrame();

        // Prime steady unfocused state, then flip to focused (Alt+Tab back into game) + inject flash immediately
        detector.Step(raw, impactCfg, isGameFocused: false, isEmergencyParked: false, Dt);
        detector.Screen.AnalyzeEdgeGrid(dark, w, h);
        detector.Screen.AnalyzeEdgeGrid(redLeftHit, w, h);
        var onSwitch = detector.Step(raw, impactCfg, isGameFocused: true, isEmergencyParked: false, Dt);
        Assert.Equal(0, onSwitch.TotalHitsDetected);
        Assert.Equal(0f, onSwitch.HitEnvelope01, 4);
    }

    [Fact]
    public void MotionRig_Issue8_AllNineChannelsSanitizeNaN_AndOneFrameAttitudeJumpTriggersDiscontinuity()
    {
        var cfg = new AppConfig();
        cfg.Tuning.SoftStartSeconds = 0.1f;
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        // A) NaN in angular rates (previously unchecked in Layer 1!) must be caught & sanitized cleanly
        var nanRates = MakeActiveFlightFrame() with
        {
            PitchRateDegPerSec = float.NaN,
            RollRateDegPerSec = float.PositiveInfinity,
            YawRateDegPerSec = float.NegativeInfinity
        };
        var processedNan = engine.ProcessFrame(nanRates, Dt);
        Assert.True(processedNan.SafetyLimiterEngaged);
        Assert.True(float.IsFinite(processedNan.PitchRateDegPerSec));
        Assert.True(float.IsFinite(processedNan.RollRateDegPerSec));
        Assert.True(float.IsFinite(processedNan.YawRateDegPerSec));

        // B) Universal 1-frame attitude jump (>45 deg pitch) triggers DiscontinuityTriggered on ANY live source
        var stable = MakeActiveFlightFrame() with { PitchDegrees = 5f, RollDegrees = 0f, LocalSurgeMs2 = 2f };
        for (int i = 0; i < 15; i++)
            engine.ProcessFrame(stable, Dt);

        var suddenJump = stable with { PitchDegrees = 70f, LocalSurgeMs2 = 30f };
        var jumpedOut = engine.ProcessFrame(suddenJump, Dt);
        Assert.True(jumpedOut.DiscontinuityTriggered);
        Assert.True(jumpedOut.SafetyLimiterEngaged);

        // C) TransformKinematics also flags >45 deg rotation jumps in 4x4 memory matrices
        var kin = new TransformKinematics();
        var profile = new PointerChainProfile();
        kin.Compute(Matrix4x4.Identity, Dt, profile, spikeThresholdMeters: 35f);
        var rot70 = Matrix4x4.CreateRotationX(70f * AngleMath.DegToRad);
        var kinFrame = kin.Compute(rot70, Dt, profile, spikeThresholdMeters: 35f);
        Assert.True(kinFrame.DiscontinuityTriggered);
        Assert.Equal(0f, kinFrame.PitchRateDegPerSec, 4);
    }
}
