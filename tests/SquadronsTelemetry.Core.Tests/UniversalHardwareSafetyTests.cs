using System.Numerics;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Impact;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Output;
using SquadronsTelemetry.Core.Protocol;
using SquadronsTelemetry.Core.Safety;
using SquadronsTelemetry.Core.Sources;
using Xunit;

namespace SquadronsTelemetry.Core.Tests;

/// <summary>
/// Comprehensive regression tests for the Always-Active Universal Hardware Safety Layer
/// covering MOZA AB9 (#1, #3, #4, #5, #6) and Motion Rig (#1, #2, #4, #5, #6, #7, #8)
/// across all current and future games/hooks, plus all P0/P1/P2 findings from the
/// 3-discipline Mechatronics / Motion Systems / Functional Safety audit.
/// </summary>
public sealed class UniversalHardwareSafetyTests
{
    private const float Dt = 0.01f; // 100 Hz

    private sealed class RecordingStickFfbService : IStickFfbService
    {
        private volatile bool _isEmergencyInhibited;
        private int _applyCount;
        private int _applyWhileInhibitedCount;
        private int _pauseCount;
        private int _stopAllCount;
        private int _connectGeneration;

        public bool IsConnected => true;
        public string ConnectedDeviceName => "MOZA AB9 Mock";
        public string StatusText => "Mock";
        public int ConnectGeneration
        {
            get => Volatile.Read(ref _connectGeneration);
            set => Volatile.Write(ref _connectGeneration, value);
        }
        public bool IsEmergencyInhibited => _isEmergencyInhibited;
        public int ApplyCount => Volatile.Read(ref _applyCount);
        public int ApplyWhileInhibitedCount => Volatile.Read(ref _applyWhileInhibitedCount);
        public int PauseCount => Volatile.Read(ref _pauseCount);
        public int StopAllCount => Volatile.Read(ref _stopAllCount);

        public IReadOnlyList<string> EnumerateFfbDevices() => [StickFfbSettings.AutoDetectDeviceLabel];
        public void SetWindowHandle(IntPtr hwnd) { }
        public void SetEmergencyInhibit(bool inhibited) => _isEmergencyInhibited = inhibited;
        public void ApplyCommand(StickFfbCommand command, StickFfbSettings settings)
        {
            Interlocked.Increment(ref _applyCount);
            if (_isEmergencyInhibited)
                Interlocked.Increment(ref _applyWhileInhibitedCount);
        }
        public void PauseEffects() => Interlocked.Increment(ref _pauseCount);
        public void StopAll() => Interlocked.Increment(ref _stopAllCount);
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
    public void MotionRig_Issue6_DynamicStopTimeoutScalesWithLiveTiltYawAndAccel_AndStopCompletesStoppingToFlat()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.MaxPitchAngleDeg = 30f;
        cfg.Tuning.MaxAngleSlewDegPerSec = 15f;
        cfg.Tuning.MaxAccelSlewGPerSec = 4.5f;
        cfg.Tuning.SoftStartSeconds = 0.1f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();
        int flatTimeout = engine.ComputeSafeStopTimeoutMs();
        Assert.InRange(flatTimeout, 1500, 2200);

        // Drive rig to steep pitch (~25 deg) AND yaw = 170 deg at 15 deg/s -> return needs 170/15 = 11.33s + ramp/settle!
        var tilted = MakeActiveFlightFrame() with
        {
            PitchDegrees = 25f,
            RollDegrees = 0f,
            YawDegrees = 170f
        };
        for (int i = 0; i < 1200; i++) // 12 seconds at 100 Hz so yaw reaches ~170 deg
            engine.ProcessFrame(tilted, Dt);

        int yawTiltedTimeout = engine.ComputeSafeStopTimeoutMs();
        Assert.True(yawTiltedTimeout > 11000 && yawTiltedTimeout <= 15000,
            $"Expected dynamic stop timeout > 11000 ms for 170 deg yaw at 15 deg/s, got {yawTiltedTimeout} ms.");

        // Also test acceleration-limited stop timeout (0.5 G/s slew from 2.5 G heave -> needs >= 5.0 s + ramp/settle)
        var accelCfg = new AppConfig();
        accelCfg.Tuning.MasterGain = 1.0f;
        accelCfg.Tuning.MaxGForceClamp = 3.0f;
        accelCfg.Tuning.MaxAngleSlewDegPerSec = 180f;
        accelCfg.Tuning.MaxAccelSlewGPerSec = 0.5f;
        accelCfg.Tuning.SoftStartSeconds = 0.1f;
        using var accelEngine = new TelemetryEngine(accelCfg, isGameFocused: () => true);
        accelEngine.EngageOutput();
        var highG = MakeActiveFlightFrame() with { PitchDegrees = 0f, RollDegrees = 0f, YawDegrees = 0f, LocalHeaveMs2 = 25f };
        for (int i = 0; i < 600; i++)
            accelEngine.ProcessFrame(highG, Dt);
        int accelTimeout = accelEngine.ComputeSafeStopTimeoutMs();
        Assert.True(accelTimeout > 5500, $"Expected accel-limited stop timeout > 5500 ms, got {accelTimeout} ms.");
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

    // ═══════════════════════════════════════════════════════════════════════════
    //  v2.19.0-alpha.2 — 3-DISCIPLINE SAFETY AUDIT REGRESSION SUITE (P0 / P1 / P2)
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Audit_CRIT2_EmergencyParkSerializesAgainstFfbDispatchAndInhibitsApplyCommand()
    {
        var mockFfb = new RecordingStickFfbService();
        var cfg = new AppConfig();
        cfg.StickFfb.Enabled = true;
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true, stickFfbService: mockFfb);
        engine.EngageOutput();

        var activeCmd = new StickFfbCommand { ConstantForceX = 0.45f, EngineVibMagnitude = 0.20f, EngineVibFreqHz = 28f };
        engine.DispatchStickFfbOutput(activeCmd, motionEnabled: true, isOutputGatedPaused: false);
        Assert.Equal(1, mockFfb.ApplyCount);

        // Engage E-STOP: sets EmergencyInhibit(true), calls StopAll(), and blocks any subsequent DispatchStickFfbOutput
        engine.TriggerEmergencyPark();
        Assert.True(mockFfb.IsEmergencyInhibited);
        int applyAfterEstop = mockFfb.ApplyCount;

        for (int i = 0; i < 20; i++)
            engine.DispatchStickFfbOutput(activeCmd, motionEnabled: true, isOutputGatedPaused: false);

        Assert.Equal(applyAfterEstop, mockFfb.ApplyCount);
        Assert.Equal(0, mockFfb.ApplyWhileInhibitedCount);

        // Explicit ClearEmergencyPark releases inhibit cleanly
        engine.ClearEmergencyPark();
        Assert.False(mockFfb.IsEmergencyInhibited);
    }

    [Fact]
    public void Audit_HIGH1_InlineAndStickTestTriggersBlockedDuringEmergencyPark_AndNeverLatchInStandby()
    {
        var cfg = new AppConfig();
        cfg.StickFfb.Enabled = true;
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);

        // 1. Clicking inline motion tests while in Standby must NOT latch a burst that fires later on EngageOutput!
        engine.TriggerTestEngineSweep();
        engine.TriggerTestAfterburnerBurst();
        engine.TriggerTestDriftSkidBurst();
        engine.TriggerTestHitImpact();
        Assert.Equal(InlineTestBurstKind.None, engine.ActiveTestBurst);

        // 2. Engaging E-STOP must block ALL inline & direct stick FFB tests (ISO 13850)
        engine.EngageOutput();
        engine.TriggerEmergencyPark();
        engine.TriggerTestEngineSweep();
        engine.TriggerTestGunBurst();
        engine.TriggerTestMissileLaunch();
        engine.TriggerTestAfterburnerBurst();
        engine.TriggerTestDriftSkidBurst();
        engine.TriggerTestHitImpact();
        engine.TriggerTestStickGunBurst();
        engine.TriggerTestStickMissileKick();

        Assert.True(engine.IsEmergencyParked);
        Assert.Equal(InlineTestBurstKind.None, engine.ActiveTestBurst);
    }

    [Fact]
    public void Audit_HIGH2_YawHonorsMasterGainZeroYawGainZeroSoftStart_AndHoldsOnTransientFocusPause()
    {
        // A) MasterGain == 0 and YawGain == 0 must hold yaw strictly stationary
        var cfgZero = new AppConfig();
        cfgZero.Tuning.MasterGain = 0f;
        cfgZero.Tuning.SoftStartSeconds = 0.05f;
        using var engZero = new TelemetryEngine(cfgZero, isGameFocused: () => true);
        engZero.EngageOutput();
        var yawInput = MakeActiveFlightFrame() with { YawDegrees = 90f };
        for (int i = 0; i < 50; i++)
            Assert.Equal(0f, engZero.ProcessFrame(yawInput, Dt).YawDegrees, 4);

        var cfgYawZero = new AppConfig();
        cfgYawZero.Tuning.MasterGain = 1.0f;
        cfgYawZero.Tuning.YawGain = 0f;
        cfgYawZero.Tuning.SoftStartSeconds = 0.05f;
        using var engYawZero = new TelemetryEngine(cfgYawZero, isGameFocused: () => true);
        engYawZero.EngageOutput();
        for (int i = 0; i < 50; i++)
            Assert.Equal(0f, engYawZero.ProcessFrame(yawInput, Dt).YawDegrees, 4);

        // B) Soft-Start scales Yaw slew speed gently on initial engagement
        var cfgSoft = new AppConfig();
        cfgSoft.Tuning.MasterGain = 1.0f;
        cfgSoft.Tuning.YawGain = 1.0f;
        cfgSoft.Tuning.MaxAngleSlewDegPerSec = 100f;
        cfgSoft.Tuning.SoftStartSeconds = 2.0f;
        using var engSoft = new TelemetryEngine(cfgSoft, isGameFocused: () => true);
        engSoft.EngageOutput();
        var frame1 = engSoft.ProcessFrame(yawInput, Dt);
        // Without soft-start scaling, frame 1 would jump 1.0 deg (100 deg/s * 0.01s); with SoftStart floor 0.05 -> 0.05 deg!
        Assert.InRange(frame1.YawDegrees, 0.001f, 0.12f);

        // C) Transient Alt+Tab focus pause holds Yaw stationary instead of sweeping 180 deg back to North!
        bool focused = true;
        var cfgPause = new AppConfig();
        cfgPause.Tuning.MasterGain = 1.0f;
        cfgPause.Tuning.YawGain = 1.0f;
        cfgPause.Tuning.SoftStartSeconds = 0.05f;
        cfgPause.Tuning.MaxAngleSlewDegPerSec = 120f;
        cfgPause.Tuning.OutputGateMode = TelemetryOutputGateMode.OnlyWhenGameFocused;
        using var engPause = new TelemetryEngine(cfgPause, isGameFocused: () => focused);
        engPause.EngageOutput();

        TelemetryFrame beforePause = new();
        for (int i = 0; i < 150; i++)
            beforePause = engPause.ProcessFrame(MakeActiveFlightFrame() with { YawDegrees = 140f }, Dt);
        Assert.True(beforePause.YawDegrees > 100f);

        focused = false;
        TelemetryFrame afterPause = beforePause;
        for (int i = 0; i < 100; i++)
            afterPause = engPause.ProcessFrame(MakeActiveFlightFrame() with { YawDegrees = 140f }, Dt);

        Assert.Equal(beforePause.YawDegrees, afterPause.YawDegrees, 3);
    }

    [Fact]
    public void Audit_HIGH3_LpfResetInitializedFiltersPostDiscontinuity_OneFrameGlitchZeroKick_AndExtremeFiniteRejected()
    {
        // A) LowPassFilter.ResetInitialized(0f) keeps EMA active on frame 1 (does not snap 100% to step!)
        var lp = new LowPassFilter();
        lp.Update(50f, Dt, 5f);
        lp.ResetInitialized(0f);
        float firstAfter = lp.Update(20f, Dt, 5f);
        Assert.InRange(firstAfter, 2.0f, 8.0f); // EMA alpha @ 5 Hz, 10 ms is ~0.24 -> ~4.8, NOT 20.0!

        // B) 1-frame pitch glitch (5 deg -> 85 deg -> 5 deg) triggers only ONE discontinuity, holds 5 deg, and never kicks!
        var guard = new UniversalMotionSafetyGuard();
        var steady = MakeActiveFlightFrame() with { PitchDegrees = 5f, RollDegrees = 0f, LocalSurgeMs2 = 2f };
        for (int i = 0; i < 10; i++)
            guard.Evaluate(steady, Dt, isActiveContext: true);

        var glitch = steady with { PitchDegrees = 85f, LocalSurgeMs2 = 30f };
        var eGlitch = guard.Evaluate(glitch, Dt, isActiveContext: true);
        Assert.True(eGlitch.DiscontinuityDetected);
        Assert.Equal(5f, eGlitch.SanitizedFrame.PitchDegrees, 3);
        Assert.Equal(0f, eGlitch.SanitizedFrame.LocalSurgeMs2, 3);

        // Next frame returns to 5 deg -> must NOT trigger a second false discontinuity!
        var eRecover = guard.Evaluate(steady, Dt, isActiveContext: true);
        Assert.False(eRecover.DiscontinuityDetected);
        Assert.Equal(5f, eRecover.SanitizedFrame.PitchDegrees, 3);

        // C) Finite corrupt memory value 1e38f rejected cleanly by magnitude sanity gate without poisoning state
        // (holds last valid 5 deg pitch smoothly instead of snapping to 0, while zeroing corrupt acceleration!)
        var corrupt = steady with { PitchDegrees = 1e38f, LocalSurgeMs2 = -1e35f };
        var eCorrupt = guard.Evaluate(corrupt, Dt, isActiveContext: true);
        Assert.True(eCorrupt.HasNonFiniteInput);
        Assert.True(eCorrupt.SafetyEngaged);
        Assert.Equal(5f, eCorrupt.SanitizedFrame.PitchDegrees, 3);
        Assert.Equal(0f, eCorrupt.SanitizedFrame.LocalSurgeMs2, 3);
    }

    [Fact]
    public void Audit_HIGH4_LowAccelSlewNotBypassedByVibration_AndSoftKneePreventsFlatClipping()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.MaxGForceClamp = 1.5f;
        cfg.Tuning.MaxAccelSlewGPerSec = 1.0f; // 9.81 m/s^3 -> vib cap must be <= 2.0 G/s = 19.61 m/s^3 (NEVER 90 m/s^3!)
        cfg.Tuning.EngineRpmMotionStrength = 2.0f;
        cfg.Tuning.BoostSustainMotionStrength = 2.0f;
        cfg.Tuning.SoftStartSeconds = 0.1f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        var input = MakeActiveFlightFrame() with
        {
            PitchDegrees = 0f,
            RollDegrees = 0f,
            LocalSurgeMs2 = 0f,
            LocalSwayMs2 = 0f,
            LocalHeaveMs2 = 0f,
            Throttle = 1.0f,
            EngineRpm = 9800f,
            BoostActive = true
        };

        float maxHeaveDeltaPerSec = 0f;
        float prevHeave = 0f;
        for (int i = 0; i < 120; i++)
        {
            var p = engine.ProcessFrame(input, Dt);
            if (i > 0)
            {
                float rate = MathF.Abs(p.LocalHeaveMs2 - prevHeave) / Dt;
                maxHeaveDeltaPerSec = System.Math.Max(maxHeaveDeltaPerSec, rate);
            }
            prevHeave = p.LocalHeaveMs2;
        }

        // Strict bound: base heave slew (1.0 G/s) + vib slew (2.0 G/s) <= 3.1 G/s (~30.5 m/s^3), NEVER the old 90 m/s^3 floor!
        Assert.True(maxHeaveDeltaPerSec <= 31.0f,
            $"Low user MaxAccelSlewGPerSec=1.0 G/s was bypassed by vibration slew: saw {maxHeaveDeltaPerSec:F1} m/s^3.");
    }

    [Fact]
    public void Audit_HIGH5_And_MED7_Ab9CompositeCeiling075_VisualIntensityMatchesComposite_AndGameplayMissileFadesOnPause()
    {
        var synth = new StickFfbSynthesizer();
        var settings = new StickFfbSettings
        {
            Enabled = true,
            MasterGain = 1.0f,
            GunRecoilGain = 2.0f,
            MissileKickGain = 2.0f,
            BoostRumbleGain = 2.0f,
            BoostSustainGain = 2.0f,
            EngineAndBuffetGain = 2.0f,
            BuffetGain = 2.0f,
            DynamicGLoadGain = 2.0f
        };

        var peak = MakeActiveFlightFrame() with
        {
            WeaponsFiring = true,
            MissileFired = true,
            BoostActive = true,
            DriftActive = true,
            Throttle = 1.0f,
            EngineRpm = 10000f,
            LocalSwayMs2 = 25f,
            LocalHeaveMs2 = 25f,
            HitImpactIntensity = 1.0f
        };

        // Step through full load and verify 0.75 composite torque ceiling + exact VisualIntensity accounting
        for (int i = 0; i < 30; i++)
        {
            var cmd = synth.Synthesize(peak, peak, settings, isEmergencyParked: false, Dt, 2.0f, motionEnabled: true);
            float cfMag = MathF.Sqrt(cmd.ConstantForceX * cmd.ConstantForceX + cmd.ConstantForceY * cmd.ConstantForceY);
            float composite = cfMag + cmd.WeaponVibMagnitude + cmd.EngineVibMagnitude;
            Assert.True(composite <= 0.7505f, $"AB9 composite torque {composite:F4} exceeded 0.75 continuous ceiling.");
            Assert.Equal(System.Math.Clamp(composite, 0f, 1f), cmd.VisualIntensity, 3);
        }

        // MED-7: Fire gameplay missile, then immediately pause motion -> must enter RELEASING fade immediately (NOT overrun 450 ms!)
        var synth2 = new StickFfbSynthesizer();
        var missileFrame = MakeActiveFlightFrame() with { MissileFired = true, WeaponsFiring = false, BoostActive = false, DriftActive = false, Throttle = 0f, EngineRpm = 0f, LocalSwayMs2 = 0f, LocalHeaveMs2 = 0f };
        var fired = synth2.Synthesize(missileFrame, missileFrame, settings, isEmergencyParked: false, Dt, 0f, motionEnabled: true);
        Assert.True(fired.IsActive);

        // Immediately pause (motionEnabled = false) -> must decay smoothly to zero within <= 150 ms (15 frames), not 450 ms!
        var idle = missileFrame with { MissileFired = false };
        StickFfbCommand afterPause = fired;
        for (int i = 0; i < 15; i++)
            afterPause = synth2.Synthesize(idle, idle, settings, isEmergencyParked: false, Dt, 0f, motionEnabled: false);
        Assert.False(afterPause.IsActive, "Gameplay missile must fade to zero on pause within <=150 ms instead of overrunning 450 ms.");
    }

    [Fact]
    public void Audit_HIGH7_ShortcutModifierGuardSuppressesStaggeredAltTabReleaseAndRequiresKeyReleaseRearm()
    {
        var guard = new ShortcutModifierGuard();
        double t = 10.0;

        // 1. User presses Alt + Tab (action key = Shift 0x10 or Tab 0x09), lifts Alt first while key is still held -> stays suppressed!
        Assert.False(guard.EvaluateActionKey(0x10, keyIsDown: true, altDown: true, ctrlDown: false, winDown: false, shiftDown: true, tabDown: true, nowSeconds: t));
        t += 0.04; // Alt released 40 ms later while Shift still physically held
        Assert.False(guard.EvaluateActionKey(0x10, keyIsDown: true, altDown: false, ctrlDown: false, winDown: false, shiftDown: true, tabDown: false, nowSeconds: t));
        t += 0.40; // Even AFTER 250 ms holdoff expires, Shift was latched during Alt+Shift+Tab -> stays suppressed until released!
        Assert.False(guard.EvaluateActionKey(0x10, keyIsDown: true, altDown: false, ctrlDown: false, winDown: false, shiftDown: true, tabDown: false, nowSeconds: t));

        // 2. User releases Shift -> re-arms!
        Assert.False(guard.EvaluateActionKey(0x10, keyIsDown: false, altDown: false, ctrlDown: false, winDown: false, shiftDown: false, tabDown: false, nowSeconds: t + 0.02));
        // Clean subsequent Shift press (no modifiers, past holdoff) -> ALLOWED!
        Assert.True(guard.EvaluateActionKey(0x10, keyIsDown: true, altDown: false, ctrlDown: false, winDown: false, shiftDown: true, tabDown: false, nowSeconds: t + 0.04));

        // 3. Shift+Tab (Steam Overlay / reverse Alt+Tab) is suppressed, while Shift+F (gameplay key F=0x46) is allowed!
        Assert.False(guard.EvaluateActionKey(0x10, keyIsDown: true, altDown: false, ctrlDown: false, winDown: false, shiftDown: true, tabDown: true, nowSeconds: t + 0.10));
        Assert.True(guard.EvaluateActionKey(0x46, keyIsDown: true, altDown: false, ctrlDown: false, winDown: false, shiftDown: true, tabDown: false, nowSeconds: t + 0.50));

        // 4. Post-modifier holdoff suppresses stray keystroke 100 ms after Ctrl released
        guard.UpdateFrame(altDown: false, ctrlDown: true, winDown: false, shiftDown: false, tabDown: false, nowSeconds: 20.0);
        Assert.False(guard.EvaluateActionKey(0x46, keyIsDown: true, altDown: false, ctrlDown: false, winDown: false, shiftDown: false, tabDown: false, nowSeconds: 20.10));
    }

    [Fact]
    public void Audit_HIGH8_ScreenAnalyzerHandlesDarkTaskbarUniformCut_NoDelayedPhantomFlash_AndRejectsDarkShieldCutout()
    {
        var screen = new ScreenImpactAnalyzer();
        const int w = 32, h = 18;
        byte[] dark = new byte[w * h * 4];
        byte[] brightWithDarkTaskbar = new byte[w * h * 4];

        for (int y = 0; y < h; y++)
        {
            bool isTaskbar = y >= h - 3; // Bottom edge remains dark taskbar (Windows 11 dark mode)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                dark[o] = 10; dark[o + 1] = 10; dark[o + 2] = 12; dark[o + 3] = 255;
                byte v = isTaskbar ? (byte)15 : (byte)242;
                brightWithDarkTaskbar[o] = v;
                brightWithDarkTaskbar[o + 1] = v;
                brightWithDarkTaskbar[o + 2] = v;
                brightWithDarkTaskbar[o + 3] = 255;
            }
        }

        screen.AnalyzeEdgeGrid(dark, w, h); // Baseline
        // Send 25 consecutive bright desktop frames (1.0 s at 25 Hz) -> MUST produce ZERO score on ALL 25 frames (no 640ms delayed phantom!)
        for (int i = 0; i < 25; i++)
        {
            screen.AnalyzeEdgeGrid(brightWithDarkTaskbar, w, h);
            var reading = screen.SampleAndDecay(0.04f);
            Assert.Equal(0f, reading.EdgeFlashScore01, 4);
        }

        // HIGH-6: Windows 11 dark-mode Chrome/Edge (dark top tab bar + dark bottom taskbar, bright left/right content)
        // leaves only 2 bright edges; symmetric opposite-edge neutral-white cut rejection must suppress ALL 25 frames!
        var screenBrowser = new ScreenImpactAnalyzer();
        byte[] twoDarkEdgeBrowser = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                bool isTopOrBottomBar = y < 6 || y >= h - 6;
                byte v = isTopOrBottomBar ? (byte)20 : (byte)242;
                twoDarkEdgeBrowser[o] = v;
                twoDarkEdgeBrowser[o + 1] = v;
                twoDarkEdgeBrowser[o + 2] = v;
                twoDarkEdgeBrowser[o + 3] = 255;
            }
        }
        screenBrowser.AnalyzeEdgeGrid(dark, w, h);
        for (int i = 0; i < 25; i++)
        {
            screenBrowser.AnalyzeEdgeGrid(twoDarkEdgeBrowser, w, h);
            var reading = screenBrowser.SampleAndDecay(0.04f);
            Assert.Equal(0f, reading.EdgeFlashScore01, 4);
        }

        // HIGH-6: Shield bar dark-mode Alt+Tab cutout (bright blue shield -> solid dark IDE/Discord window)
        // MUST use height >= 2 (height = 4) and prove the shield bar was ACTUALLY read before verifying zero drop!
        const int sw = 64, sh = 4;
        byte[] blueShield = new byte[sw * sh * 4];
        byte[] darkWindow = new byte[sw * sh * 4];
        for (int i = 0; i < sw * sh; i++)
        {
            blueShield[i * 4] = 240; blueShield[i * 4 + 1] = 140; blueShield[i * 4 + 2] = 20; blueShield[i * 4 + 3] = 255; // Bright cyan/blue BGR
            darkWindow[i * 4] = 36; darkWindow[i * 4 + 1] = 28; darkWindow[i * 4 + 2] = 25; darkWindow[i * 4 + 3] = 255;   // Dark IDE/Discord BGR
        }
        screen.AnalyzeShieldBar(blueShield, sw, sh);
        var afterBlue = screen.SampleAndDecay(Dt);
        Assert.True(afterBlue.HasShieldBarReading, "Shield bar test must actually read the blue bar (non-vacuous).");
        Assert.True(afterBlue.ShieldFill01 > 0.90f, $"Expected >90% blue shield fill, got {afterBlue.ShieldFill01:F2}");

        screen.AnalyzeShieldBar(darkWindow, sw, sh);
        var shieldReading = screen.SampleAndDecay(Dt);
        Assert.Equal(0f, shieldReading.ShieldDropAmount01, 4);
    }

    [Fact]
    public void Audit_HIGH9_RawHitCooldown_FutureSourceStaleDecay_AndNeutralInlineTestBurst()
    {
        // A) Sustained raw HitImpactIntensity = 1.0f throttles cleanly after 280 ms (prevents continuous slam)
        var guard = new UniversalMotionSafetyGuard();
        var hitFrame = MakeActiveFlightFrame() with { SourceMode = TelemetrySourceMode.MameTcpHook, HitImpactIntensity = 1.0f };
        var h0 = guard.Evaluate(hitFrame, Dt, isActiveContext: true);
        Assert.Equal(1.0f, h0.SanitizedFrame.HitImpactIntensity, 3);

        // Hold for 10 frames (100 ms) -> still passes cleanly (preserves MAME multi-frame hit window)
        UniversalSafetyEvaluation h10 = h0;
        for (int i = 0; i < 10; i++)
            h10 = guard.Evaluate(hitFrame, Dt, isActiveContext: true);
        Assert.True(h10.SanitizedFrame.HitImpactIntensity >= 0.85f);

        // Hold for 35 more frames (450 ms total) -> throttled to 0.0!
        UniversalSafetyEvaluation hLate = h10;
        for (int i = 0; i < 35; i++)
            hLate = guard.Evaluate(hitFrame, Dt, isActiveContext: true);
        Assert.Equal(0f, hLate.SanitizedFrame.HitImpactIntensity, 3);

        // B) Unknown future TelemetrySourceMode enum value automatically receives universal stale-stream decay!
        var futureStale = MakeActiveFlightFrame() with
        {
            SourceMode = (TelemetrySourceMode)99,
            PacketAgeSeconds = 0.75
        };
        var futureEval = guard.Evaluate(futureStale, Dt, isActiveContext: true);
        Assert.True(futureEval.IsStaleStream);
        Assert.True(futureEval.SafetyEngaged);

        // C) Inline Test Burst over a frozen steeply tilted unfocused game stays flat (0 deg Pitch/Roll) and never lurches!
        bool focused = false;
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.OnlyWhenGameFocused;
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => focused);
        engine.EngageOutput();
        engine.TriggerTestGunBurst();

        var frozenSteepRaw = MakeActiveFlightFrame() with
        {
            SourceMode = TelemetrySourceMode.ExternalHookUdp,
            PitchDegrees = 28f,
            RollDegrees = -30f,
            PacketAgeSeconds = 5.0 // Stale frozen unfocused game!
        };

        for (int i = 0; i < 30; i++)
        {
            var p = engine.ProcessFrame(frozenSteepRaw, Dt);
            Assert.InRange(MathF.Abs(p.PitchDegrees), 0f, 0.05f);
            Assert.InRange(MathF.Abs(p.RollDegrees), 0f, 0.05f);
        }
    }

    [Fact]
    public void Audit_MED1_SimHubWirePacketStaysUnpausedDuringMotionAndTactileDecay()
    {
        var simHub = new SimHubOutputSettings();
        var decayingMotion = MakeActiveFlightFrame() with
        {
            IsSessionRunning = true,
            IsSessionPaused = true,
            PitchDegrees = 12f,
            RollDegrees = 0f
        };
        var pktMotion = SimHubTelemetryPacket.FromFrame(decayingMotion, simHub, 1, 1, 1, 1.0, 0);
        Assert.Equal(0, pktMotion.IsSessionPaused);
        Assert.Equal(1, pktMotion.IsUserInControl);

        var settledFlat = decayingMotion with
        {
            PitchDegrees = 0f,
            RollDegrees = 0f,
            LocalSurgeMs2 = 0f,
            LocalSwayMs2 = 0f,
            LocalHeaveMs2 = 0f,
            SuspVelFL = 0f,
            SuspVelFR = 0f,
            SuspVelRL = 0f,
            SuspVelRR = 0f,
            EngineRpm = 0f
        };
        var pktFlat = SimHubTelemetryPacket.FromFrame(settledFlat, simHub, 2, 1, 1, 2.0, 0);
        Assert.Equal(1, pktFlat.IsSessionPaused);
        Assert.Equal(0, pktFlat.IsUserInControl);
    }

    [Fact]
    public void Audit_MED4_MED6_MED9_ExternalUdpStaleGapZeroSpike_FlightModelStableAt100ms_AndConfigSanitizerBounds()
    {
        // A) MED-4: ExternalHookUdpSource resets derivative baseline across stale gaps (>0.45 s) -> ZERO 10x spike!
        var cfg = new AppConfig();
        var profile = GameProfileCatalog.GetById("ace_combat_7");
        var ext = new ExternalHookUdpSource(() => cfg.Hooks, () => profile);
        DateTime t0 = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(ext.IngestJsonPacket("""{"game":"AceCombat7","in_game":true,"pitch":0.0,"roll":0.0,"speed_kmh":300}""", t0));
        // 0.65 s stall gap followed by big jump in pitch/speed -> must NOT synthesize derivative spike!
        Assert.True(ext.IngestJsonPacket("""{"game":"AceCombat7","in_game":true,"pitch":20.0,"roll":25.0,"speed_kmh":900}""", t0.AddMilliseconds(650)));
        var recovered = ext.Sample(Dt, t0.AddMilliseconds(660));
        Assert.Equal(0f, recovered.PitchRateDegPerSec, 3);
        Assert.Equal(0f, recovered.RollRateDegPerSec, 3);

        // B) MED-6: FlightModelTelemetrySource adaptive substeps stay finite, bounded, and converge cleanly at dt = 0.10 s with low inertia + full stick!
        var rgoCfg = new AppConfig();
        rgoCfg.Hotas.ShipInertia = 0.05f;
        var flightSrc = new FlightModelTelemetrySource(
            new FullStickInputProvider(),
            () => rgoCfg.Hotas,
            () => GameProfileCatalog.GetById("rebel_galaxy_outlaw"));
        flightSrc.Start();
        TelemetryFrame lastFlight = new();
        for (int i = 0; i < 40; i++)
        {
            var f = flightSrc.Sample(0.10f);
            Assert.True(float.IsFinite(f.PitchDegrees) && MathF.Abs(f.PitchDegrees) <= 50f);
            Assert.True(float.IsFinite(f.RollDegrees) && MathF.Abs(f.RollDegrees) <= 50f);
            Assert.True(float.IsFinite(f.LocalSurgeMs2) && MathF.Abs(f.LocalSurgeMs2) <= 60f);
            if (i >= 20)
            {
                // Verify steady-state convergence (no +/-50 deg Euler instability oscillation!)
                Assert.True(MathF.Abs(f.PitchDegrees - lastFlight.PitchDegrees) < 0.5f,
                    $"Euler instability oscillation detected at dt=0.10s: {lastFlight.PitchDegrees:F2} -> {f.PitchDegrees:F2}");
            }
            lastFlight = f;
        }

        // C) MED-9: AppConfig.ImportProfileJson & SanitizeSafetyBounds enforce hardware safety bounds on poisoned values
        string poisonedJson = """
        {
          "GameId": "rebel_galaxy_outlaw",
          "Tuning": {
            "MaxPitchAngleDeg": 90.0,
            "MaxRollAngleDeg": 180.0,
            "MaxGForceClamp": 25.0,
            "MaxAngleSlewDegPerSec": 9999.0,
            "MaxAccelSlewGPerSec": 500.0,
            "SmoothingHz": 500.0,
            "MasterGain": 50.0
          },
          "StickFfb": {
            "MasterGain": 10.0,
            "GunRecoilGain": 99.0
          }
        }
        """;
        var imported = new AppConfig();
        Assert.NotNull(imported.ImportProfileJson(poisonedJson));
        Assert.InRange(imported.Tuning.MaxPitchAngleDeg, 5f, TelemetryEngine.MaxAllowedPitchRollDeg);
        Assert.InRange(imported.Tuning.MaxRollAngleDeg, 5f, TelemetryEngine.MaxAllowedPitchRollDeg);
        Assert.InRange(imported.Tuning.MaxGForceClamp, 0.3f, TelemetryEngine.MaxAllowedGForce);
        Assert.InRange(imported.Tuning.MaxAngleSlewDegPerSec, 10f, TelemetryEngine.MaxAllowedAngleSlewDegPerSec);
        Assert.InRange(imported.Tuning.MaxAccelSlewGPerSec, 0.5f, TelemetryEngine.MaxAllowedAccelSlewGPerSec);
        Assert.InRange(imported.Tuning.SmoothingHz, 1f, TelemetryEngine.MaxAllowedSmoothingHz);
        Assert.InRange(imported.Tuning.MasterGain, 0f, TelemetryEngine.MaxAllowedAxisGain);
        Assert.InRange(imported.StickFfb.MasterGain, 0f, 1f);
        Assert.InRange(imported.StickFfb.GunRecoilGain, 0f, 2f);

        imported.Tuning.PositionSpikeThresholdMeters = 1_000_000_000f;
        imported.SanitizeSafetyBounds();
        Assert.InRange(imported.Tuning.PositionSpikeThresholdMeters, 2f, 200f);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // v2.19.0-alpha.3 End-to-End, Concurrency & Adversarial Regression Suite
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Audit_v3_HIGH2_HIGH3_MED9_EngageOutputRefusesEStop_HardwareF12RisingEdge_AndTestBurstBlockedDuringStop()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        var ffb = new RecordingStickFfbService();
        bool f12Down = false;
        using var engine = new TelemetryEngine(
            cfg,
            stickFfbService: ffb,
            isHardwareEmergencyStopPressed: () => f12Down);

        engine.EngageOutput();
        Assert.Equal(TelemetryOutputState.Transmitting, engine.OutputState);

        // 1. HIGH-3 + ISO 13850 §4.1.4: Hardware F12 rising edge engages E-Stop AND transitions Transmitting -> StoppingToFlat
        // so SimHub receives smooth slew-limited ramp-to-flat packets into Standby, and clearing E-Stop NEVER auto-restarts!
        f12Down = true;
        engine.PollHardwareEmergencyStop();
        Assert.True(engine.IsEmergencyParked);
        Assert.True(ffb.IsEmergencyInhibited);
        Assert.Equal(TelemetryOutputState.StoppingToFlat, engine.OutputState);

        // Double-tapping F12 (release -> press again) MUST NEVER clear E-Stop (ISO 13850 one-way latch!)
        f12Down = false;
        engine.PollHardwareEmergencyStop();
        f12Down = true;
        engine.PollHardwareEmergencyStop();
        Assert.True(engine.IsEmergencyParked);
        Assert.True(ffb.IsEmergencyInhibited);
        f12Down = false;

        // 2. HIGH-2: EngageOutput() MUST refuse to clear active E-Stop (both while StoppingToFlat AND from Standby)!
        engine.EngageOutput();
        Assert.True(engine.IsEmergencyParked);
        Assert.True(ffb.IsEmergencyInhibited);

        using var standbyEngine = new TelemetryEngine(new AppConfig(), stickFfbService: new RecordingStickFfbService());
        standbyEngine.TriggerEmergencyPark();
        Assert.Equal(TelemetryOutputState.Standby, standbyEngine.OutputState);
        standbyEngine.EngageOutput();
        Assert.True(standbyEngine.IsEmergencyParked);
        Assert.Equal(TelemetryOutputState.Standby, standbyEngine.OutputState);

        // Level to Standby, then verify ClearEmergencyPark() stays in Standby (ISO 13850 §4.1.4 two-step restart!)
        for (int i = 0; i < 160; i++)
            engine.ProcessFrame(MakeActiveFlightFrame() with { PitchDegrees = 0f, RollDegrees = 0f, EngineRpm = 0f }, Dt);
        Assert.Equal(TelemetryOutputState.Standby, engine.OutputState);

        engine.ClearEmergencyPark();
        Assert.False(engine.IsEmergencyParked);
        Assert.False(ffb.IsEmergencyInhibited);
        Assert.Equal(TelemetryOutputState.Standby, engine.OutputState); // NEVER auto-restarts live motion!

        // 3. NEW-HIGH-1 + MED-9 + HIGH-2: EngageOutput(), inline test bursts, AND direct Stick FFB test bursts
        // MUST ALL be refused during StoppingToFlat!
        engine.EngageOutput();
        Assert.Equal(TelemetryOutputState.Transmitting, engine.OutputState);
        for (int i = 0; i < 30; i++)
            engine.ProcessFrame(MakeActiveFlightFrame() with { PitchDegrees = 20f }, Dt);
        engine.BeginStopToFlat();
        Assert.Equal(TelemetryOutputState.StoppingToFlat, engine.OutputState);

        engine.EngageOutput();
        Assert.Equal(TelemetryOutputState.StoppingToFlat, engine.OutputState);

        engine.TriggerTestGunBurst();
        engine.TriggerTestHitImpact();
        engine.TriggerTestStickGunBurst();
        engine.TriggerTestStickMissileKick();
        Assert.Equal(TelemetryOutputState.StoppingToFlat, engine.OutputState);
        Assert.Equal(InlineTestBurstKind.None, engine.ActiveTestBurst);
        Assert.False(engine.LatestFfbCommand.IsActive);
    }

    [Fact]
    public async Task Audit_v3_CRIT2_MED2_MultiThreadedRunLoopEmergencyStopStress_AndStopUnconditionallyStopsAb9()
    {
        var cfg = new AppConfig();
        cfg.SimHub.TargetHz = 100;
        cfg.SimHub.Host = "127.0.0.1";
        cfg.SimHub.Port = 20799; // Ephemeral local test port
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.StickFfb.Enabled = true;
        cfg.StickFfb.MasterGain = 1.0f;

        var ffb = new RecordingStickFfbService();
        var sim = new SimulatorTelemetrySource();

        using var engine = new TelemetryEngine(cfg, stickFfbService: ffb, isGameFocused: () => true);
        engine.RegisterSource(sim);
        engine.SetActiveSource(TelemetrySourceMode.TestSimulator);
        engine.Start();
        engine.EngageOutput();

        // Wait briefly for real 100 Hz worker thread to drive AB9 commands
        await Task.Delay(80);
        Assert.True(ffb.ApplyCount > 0, "Real 100 Hz RunLoop must actually drive AB9 ApplyCommand during test.");

        // NEW-MED-4: True multi-threaded race — Thread A hammers TriggerEmergencyPark while Thread B hammers ClearEmergencyPark + EngageOutput!
        using var stopRace = new CancellationTokenSource();
        var threadA = Task.Run(() =>
        {
            for (int i = 0; i < 60 && !stopRace.IsCancellationRequested; i++)
            {
                engine.TriggerEmergencyPark();
                Thread.Sleep(3);
            }
        });
        var threadB = Task.Run(() =>
        {
            for (int i = 0; i < 60 && !stopRace.IsCancellationRequested; i++)
            {
                engine.ClearEmergencyPark();
                engine.EngageOutput();
                Thread.Sleep(3);
            }
        });
        await Task.WhenAll(threadA, threadB);

        // Strict linearizability invariant: _emergencyParked and ffb.IsEmergencyInhibited MUST NEVER split-state!
        Assert.Equal(engine.IsEmergencyParked, ffb.IsEmergencyInhibited);
        // ZERO ApplyCommand calls may EVER land while IsEmergencyInhibited is true!
        Assert.Equal(0, ffb.ApplyWhileInhibitedCount);

        // Cleanly clear if race ended parked, engage, then test full BeginStopToFlat -> Standby -> Stop()!
        if (engine.IsEmergencyParked)
            engine.ClearEmergencyPark();
        for (int i = 0; i < 250 && engine.OutputState == TelemetryOutputState.StoppingToFlat; i++)
            Thread.Sleep(15);
        engine.EngageOutput();
        Thread.Sleep(40);

        engine.BeginStopToFlat();
        bool reachedStandby = false;
        for (int i = 0; i < 300; i++)
        {
            if (engine.OutputState == TelemetryOutputState.Standby)
            {
                reachedStandby = true;
                break;
            }
            Thread.Sleep(15);
        }
        Assert.True(reachedStandby, "Real threaded BeginStopToFlat must reach Standby smoothly.");

        // Non-vacuous MED-2 assertion: capture StopAllCount AFTER Standby is already reached, RIGHT BEFORE engine.Stop()!
        int stopAllBeforeStop = ffb.StopAllCount;
        engine.Stop();
        Assert.False(engine.IsRunning);
        Assert.True(ffb.StopAllCount > stopAllBeforeStop, "MED-2: Stop() itself must unconditionally call StopAll() on AB9.");
    }

    [Fact]
    public void Audit_v3_HIGH4_LOW2_VerticalLoopZenithQuaternionRatesPassGuardEndToEnd_AndUdpGimbalGuard()
    {
        // A) TransformKinematics vertical loop through exact 90-deg pitch zenith (84 -> 90 -> 84)
        // must produce smooth finite body-frame rates (ZERO 18,000 deg/s Euler flip spike!)
        var kin = new TransformKinematics();
        var guard = new UniversalMotionSafetyGuard();
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        // Smooth pitch-up loop at 60 deg/s passing directly through 90 deg zenith (t = 0..0.30s -> 81 deg .. 99 deg)
        var ptrProfile = new PointerChainProfile();
        for (int i = 0; i < 35; i++)
        {
            float pitchDeg = 81f + i * 0.6f; // 60 deg/s at dt=0.01s, crosses exact 90.0 deg at i=15!
            float pitchRad = pitchDeg * MathF.PI / 180f;
            var q = Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitchRad);
            var rot = Matrix4x4.CreateFromQuaternion(q);
            rot.M43 = i * 1.5f;
            var sample = kin.Compute(in rot, Dt, ptrProfile, 50f);

            var rawFrame = MakeActiveFlightFrame() with
            {
                SourceMode = TelemetrySourceMode.MemoryReader,
                DirectStickAngles = false,
                PitchDegrees = sample.PitchDegrees,
                RollDegrees = sample.RollDegrees,
                YawDegrees = sample.YawDegrees,
                PitchRateDegPerSec = sample.PitchRateDegPerSec,
                RollRateDegPerSec = sample.RollRateDegPerSec,
                YawRateDegPerSec = sample.YawRateDegPerSec
            };

            var eval = guard.Evaluate(rawFrame, Dt, isActiveContext: true);
            Assert.False(eval.HasNonFiniteInput, $"Loop zenith frame {i} (pitch={pitchDeg:F1}) falsely triggered non-finite fault (rollRate={sample.RollRateDegPerSec:F1}, yawRate={sample.YawRateDegPerSec:F1})!");
            Assert.False(eval.DiscontinuityDetected, $"Loop zenith frame {i} (pitch={pitchDeg:F1}) falsely triggered discontinuity!");
            Assert.True(MathF.Abs(sample.RollRateDegPerSec) < 25f, $"Roll rate spiked near zenith: {sample.RollRateDegPerSec:F1}");
            Assert.True(MathF.Abs(sample.YawRateDegPerSec) < 25f, $"Yaw rate spiked near zenith: {sample.YawRateDegPerSec:F1}");

            var processed = engine.ProcessFrame(rawFrame, Dt);
            Assert.True(float.IsFinite(processed.PitchDegrees) && float.IsFinite(processed.RollDegrees));
        }

        // B) ExternalHookUdpSource near gimbal lock (pitch=89 deg) with 0 -> 180 deg roll/yaw Euler flip
        // must suppress Euler roll/yaw rate differentiation (ZERO 18,000 deg/s spike!)
        var extCfg = new AppConfig();
        var ext = new ExternalHookUdpSource(() => extCfg.Hooks, () => GameProfileCatalog.GetById("ace_combat_7"));
        DateTime t0 = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(ext.IngestJsonPacket("""{"game":"AceCombat7","in_game":true,"pitch":89.0,"roll":0.0,"yaw":0.0,"speed_kmh":600}""", t0));
        Assert.True(ext.IngestJsonPacket("""{"game":"AceCombat7","in_game":true,"pitch":89.0,"roll":180.0,"yaw":180.0,"speed_kmh":600}""", t0.AddMilliseconds(10)));
        var gimbalSample = ext.Sample(Dt, t0.AddMilliseconds(15));
        Assert.Equal(0f, gimbalSample.RollRateDegPerSec, 3);
        Assert.Equal(0f, gimbalSample.YawRateDegPerSec, 3);

        // C) LOW-2 + Blind Spot #2: ExternalHookUdp stale frame fed end-to-end through TelemetryEngine decays flat to 0!
        var liveUdp = ext.Sample(Dt, t0.AddMilliseconds(20)) with { PitchDegrees = 22f, RollDegrees = -18f };
        for (int i = 0; i < 40; i++)
            engine.ProcessFrame(liveUdp, Dt);

        var staleUdp = ext.Sample(Dt, t0.AddSeconds(1.2)); // >0.45s stale!
        Assert.True(staleUdp.PacketAgeSeconds > 0.45);
        TelemetryFrame decayed = staleUdp;
        for (int i = 0; i < 200; i++)
            decayed = engine.ProcessFrame(staleUdp, Dt);
        Assert.InRange(MathF.Abs(decayed.PitchDegrees), 0f, 0.05f);
        Assert.InRange(MathF.Abs(decayed.RollDegrees), 0f, 0.05f);
    }

    [Fact]
    public void Audit_v3_MED1_LowSlewVibrationZeroTrapezoidClippingAndBoundedTotalSlew()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.MaxAccelSlewGPerSec = 1.0f; // Low comfort slew cap (9.80665 m/s^3)
        cfg.Tuning.EngineRpmMotionStrength = 2.0f;
        cfg.Tuning.BoostSustainMotionStrength = 2.0f;
        cfg.Tuning.HeaveGain = 2.0f;
        cfg.Tuning.SwayGain = 2.0f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        var maxVibFrame = MakeActiveFlightFrame() with
        {
            Throttle = 1.0f,
            EngineRpm = 10000f,
            BoostActive = true,
            LocalHeaveMs2 = 0f,
            LocalSwayMs2 = 0f
        };

        // Warm up soft-start and afterburner sustain fade
        TelemetryFrame prev = engine.ProcessFrame(maxVibFrame, Dt);
        for (int i = 0; i < 60; i++)
            prev = engine.ProcessFrame(maxVibFrame, Dt);

        // Measure peak heave delta/dt across 1.0 s of combined max Engine + BoostSustain vibration
        float maxHeaveSlewMs3 = 0f;
        for (int i = 0; i < 100; i++)
        {
            var cur = engine.ProcessFrame(maxVibFrame, Dt);
            float slew = MathF.Abs(cur.LocalHeaveMs2 - prev.LocalHeaveMs2) / Dt;
            if (slew > maxHeaveSlewMs3)
                maxHeaveSlewMs3 = slew;
            prev = cur;
        }

        // At 1.0 G/s user cap: vibration slew MUST be <= 1.0x user cap (9.81 m/s^3), and AGC keeps it smoothly inside!
        Assert.True(maxHeaveSlewMs3 <= 1.0f * 9.80665f + 0.35f,
            $"MED-1 violation: low-slew vibration exceeded 1.0x user cap ({maxHeaveSlewMs3:F2} m/s^3 vs 9.81 m/s^3).");
        Assert.True(maxHeaveSlewMs3 > 2.0f,
            $"Vibration should still remain alive (not silenced), got peak slew {maxHeaveSlewMs3:F2} m/s^3.");
    }

    [Fact]
    public void Audit_v3_MED3_SimHubWireHoldsSessionRunningDuringExitDecayRpmAndEStopYaw()
    {
        var simHub = new SimHubOutputSettings();

        // 1. Mid-tilt menu/attract exit where raw.IsSessionRunning flipped false -> wire packet MUST stay unpaused & running!
        var menuExitTilted = MakeActiveFlightFrame() with
        {
            IsSessionRunning = false,
            IsSessionPaused = true,
            PitchDegrees = 10f,
            RollDegrees = 0f
        };
        var pktTilted = SimHubTelemetryPacket.FromFrame(menuExitTilted, simHub, 1, 1, 1, 1.0, 0);
        Assert.Equal(1, pktTilted.IsSessionRunning);
        Assert.Equal(0, pktTilted.IsSessionPaused);

        // 2. Angular rate still decaying -> wire packet stays running & unpaused
        var rateDecaying = menuExitTilted with { PitchDegrees = 0f, PitchRateDegPerSec = 15f };
        var pktRate = SimHubTelemetryPacket.FromFrame(rateDecaying, simHub, 2, 1, 1, 1.01, 0);
        Assert.Equal(1, pktRate.IsSessionRunning);
        Assert.Equal(0, pktRate.IsSessionPaused);

        // 3. E-Stop Yaw returning to 0 deg -> wire packet stays running & unpaused
        var eStopYaw = menuExitTilted with { PitchDegrees = 0f, IsEmergencyParked = true, YawDegrees = 90f };
        var pktYaw = SimHubTelemetryPacket.FromFrame(eStopYaw, simHub, 3, 1, 1, 1.02, 0);
        Assert.Equal(1, pktYaw.IsSessionRunning);
        Assert.Equal(0, pktYaw.IsSessionPaused);

        // 4. SimHubEngineRpm decaying smoothly -> wire packet stays running & unpaused
        var rpmDecaying = menuExitTilted with { PitchDegrees = 0f, SimHubEngineRpm = 2400f };
        var pktRpm = SimHubTelemetryPacket.FromFrame(rpmDecaying, simHub, 4, 1, 1, 1.03, 0);
        Assert.Equal(1, pktRpm.IsSessionRunning);
        Assert.Equal(0, pktRpm.IsSessionPaused);

        // 5. Once fully flat & silent -> wire packet cleanly reports paused & stopped
        var flatSilent = menuExitTilted with
        {
            PitchDegrees = 0f,
            RollDegrees = 0f,
            YawDegrees = 0f,
            PitchRateDegPerSec = 0f,
            RollRateDegPerSec = 0f,
            YawRateDegPerSec = 0f,
            LocalSurgeMs2 = 0f,
            LocalSwayMs2 = 0f,
            LocalHeaveMs2 = 0f,
            SuspVelFL = 0f,
            SuspVelFR = 0f,
            SuspVelRL = 0f,
            SuspVelRR = 0f,
            EngineRpm = 0f,
            SimHubEngineRpm = 0f
        };
        var pktDone = SimHubTelemetryPacket.FromFrame(flatSilent, simHub, 5, 1, 1, 2.0, 0);
        Assert.Equal(0, pktDone.IsSessionRunning);
        Assert.Equal(1, pktDone.IsSessionPaused);

        // 6. End-to-end Racing mode: SimHubEngineRpm (> 0 while driving) decays smoothly & monotonically to 0 on Pause Sync!
        var raceCfg = new AppConfig();
        raceCfg.Tuning.SoftStartSeconds = 0.05f;
        raceCfg.Tuning.MasterGain = 1.0f;
        raceCfg.Tuning.HapticsStrength = 1.0f;
        raceCfg.Tuning.EngineRpmIntensity = 1.0f;
        using var raceEngine = new TelemetryEngine(raceCfg, isGameFocused: () => true);
        raceEngine.EngageOutput();
        var racingFrame = MakeActiveFlightFrame() with
        {
            Genre = GameGenre.ArcadeRacing,
            Throttle = 0.90f,
            EngineRpm = 7200f,
            EngineMaxRpm = 8000f,
            SpeedKmh = 210f
        };
        TelemetryFrame activeRace = racingFrame;
        for (int i = 0; i < 60; i++)
            activeRace = raceEngine.ProcessFrame(racingFrame, Dt);
        float activeSimHubRpm = activeRace.SimHubEngineRpm ?? 0f;
        Assert.True(activeSimHubRpm > 4000f, $"Expected active racing SimHubEngineRpm > 4000, got {activeSimHubRpm:F1}");

        raceEngine.TogglePauseSync();
        var paused1 = raceEngine.ProcessFrame(racingFrame, Dt);
        float p1Rpm = paused1.SimHubEngineRpm ?? 0f;
        Assert.True(p1Rpm > 0f && p1Rpm < activeSimHubRpm, $"MED-3: Racing SimHubEngineRpm must decay smoothly ({activeSimHubRpm:F1} -> {p1Rpm:F1}).");
        float prevRpm = p1Rpm;
        TelemetryFrame finalRace = paused1;
        for (int i = 0; i < 140; i++)
        {
            finalRace = raceEngine.ProcessFrame(racingFrame, Dt);
            float curRpm = finalRace.SimHubEngineRpm ?? 0f;
            Assert.True(curRpm <= prevRpm + 0.01f, "MED-3: Racing SimHubEngineRpm must decay monotonically.");
            prevRpm = curRpm;
        }
        Assert.Equal(0f, finalRace.SimHubEngineRpm ?? 0f, 4);
    }

    [Fact]
    public void Audit_v3_MED4_MED5_MED6_LOW5_GuardGimbalCosine_Coherent2FrameGlitch_PulsedCooldown_AndNaNAge()
    {
        // A) MED-4: Wrapped level pitch (355 deg == -5 deg) MUST NOT disable roll discontinuity detection!
        var guardGimbal = new UniversalMotionSafetyGuard();
        var levelWrapped = MakeActiveFlightFrame() with { PitchDegrees = 355f, RollDegrees = 0f, YawDegrees = 0f };
        guardGimbal.Evaluate(levelWrapped, Dt, isActiveContext: true);
        var rollJump = levelWrapped with { RollDegrees = 90f };
        var evalJump = guardGimbal.Evaluate(rollJump, Dt, isActiveContext: true);
        Assert.True(evalJump.DiscontinuityDetected, "MED-4: Wrapped 355 deg pitch is level (-5 deg) and must catch a 90 deg roll jump!");

        // B) MED-5: Incoherent 2-frame garbage (5 -> +85 -> -85) MUST stay held at 5 deg instead of accepting -85!
        var guardGlitch = new UniversalMotionSafetyGuard();
        var baseline = MakeActiveFlightFrame() with { PitchDegrees = 5f, RollDegrees = 0f, YawDegrees = 0f };
        guardGlitch.Evaluate(baseline, Dt, isActiveContext: true);
        var glitch1 = baseline with { PitchDegrees = 85f };
        var e1 = guardGlitch.Evaluate(glitch1, Dt, isActiveContext: true);
        Assert.True(e1.DiscontinuityDetected);
        Assert.Equal(5f, e1.SanitizedFrame.PitchDegrees, 2);

        var glitch2 = baseline with { PitchDegrees = -85f }; // Incoherent opposite sign!
        var e2 = guardGlitch.Evaluate(glitch2, Dt, isActiveContext: true);
        Assert.True(e2.DiscontinuityDetected);
        Assert.Equal(5f, e2.SanitizedFrame.PitchDegrees, 2);

        // C) MED-6: Pulsed 1 -> 0 -> 1 inside 100 ms MUST be blocked by 650 ms cooldown (both Crash & Hit),
        // and Hit crossing 0.12 at t = 0.25s MUST decay monotonically (never jump upward!)
        var guardPulse = new UniversalMotionSafetyGuard();
        var baseFrame = MakeActiveFlightFrame() with { SourceMode = TelemetrySourceMode.MameTcpHook };
        var c1 = guardPulse.Evaluate(baseFrame with { CrashImpact = 1.0f, HitImpactIntensity = 1.0f }, Dt, isActiveContext: true);
        Assert.Equal(1.0f, c1.SanitizedFrame.CrashImpact, 3);
        Assert.Equal(1.0f, c1.SanitizedFrame.HitImpactIntensity, 3);

        // Drop to 0 for 2 frames (20 ms) -> clears active impulse, keeps 650 ms cooldown armed
        guardPulse.Evaluate(baseFrame with { CrashImpact = 0f, HitImpactIntensity = 0f }, Dt, isActiveContext: true);
        guardPulse.Evaluate(baseFrame with { CrashImpact = 0f, HitImpactIntensity = 0f }, Dt, isActiveContext: true);

        // Re-pulse 1.0 at t=30 ms -> MUST be blocked by 650 ms cooldown!
        var cRePulse = guardPulse.Evaluate(baseFrame with { CrashImpact = 1.0f, HitImpactIntensity = 1.0f }, Dt, isActiveContext: true);
        Assert.Equal(0f, cRePulse.SanitizedFrame.CrashImpact, 3);
        Assert.Equal(0f, cRePulse.SanitizedFrame.HitImpactIntensity, 3);

        // Wait 700 ms at 0 -> cooldown expires -> clean re-trigger works!
        for (int i = 0; i < 70; i++)
            guardPulse.Evaluate(baseFrame with { CrashImpact = 0f, HitImpactIntensity = 0f }, Dt, isActiveContext: true);
        var cRearmed = guardPulse.Evaluate(baseFrame with { CrashImpact = 1.0f, HitImpactIntensity = 1.0f }, Dt, isActiveContext: true);
        Assert.Equal(1.0f, cRearmed.SanitizedFrame.CrashImpact, 3);
        Assert.Equal(1.0f, cRearmed.SanitizedFrame.HitImpactIntensity, 3);

        // Hit monotonicity across [0.08, 0.12) tail boundary AND past 280 ms impulse expiry while cooldown active
        var guardMono = new UniversalMotionSafetyGuard();
        float prevHitOut = 1.0f;
        for (int i = 0; i < 35; i++)
        {
            float hitIn = i < 24 ? 1.0f : 0.10f; // Drops into [0.08, 0.12) while decay ceiling is below 0.10
            var res = guardMono.Evaluate(baseFrame with { HitImpactIntensity = hitIn }, Dt, isActiveContext: true);
            Assert.True(res.SanitizedFrame.HitImpactIntensity <= prevHitOut + 0.001f,
                $"MED-6: Hit tail jumped upward at frame {i}: {prevHitOut:F4} -> {res.SanitizedFrame.HitImpactIntensity:F4}");
            prevHitOut = res.SanitizedFrame.HitImpactIntensity;
        }

        // D) LOW-5: Non-finite PacketAgeSeconds = NaN fails safe to stale!
        var guardNaN = new UniversalMotionSafetyGuard();
        var nanAgeEval = guardNaN.Evaluate(baseFrame with { PacketAgeSeconds = double.NaN }, Dt, isActiveContext: true);
        Assert.True(nanAgeEval.IsStaleStream);
        Assert.True(nanAgeEval.SafetyEngaged);
    }

    [Fact]
    public void Audit_v3_MED7_MameRacingSteerReversalBoundedAndStaleResumeZeroSpike()
    {
        var mameCfg = new AppConfig();
        var mame = new MameTcpBridgeSource(() => mameCfg.Hooks);
        var guard = new UniversalMotionSafetyGuard();
        DateTime t0 = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

        // Non-OutRun ArcadeRacing (Chase HQ) full steer reversal -1 -> +1 at 240 km/h
        // (previously synthesized 3600 deg/s rollRate -> false Guard fault!)
        Assert.True(mame.IngestJsonLine("""{"v":3,"rom":"chasehq","genre":"ArcadeRacing","in_game":true,"speed_kmh":240,"steer":-1.0,"road_curve":-1.0,"road_slope":0.0}""", t0));
        var f1 = mame.Sample(Dt, t0.AddMilliseconds(5));
        Assert.True(mame.IngestJsonLine("""{"v":3,"rom":"chasehq","genre":"ArcadeRacing","in_game":true,"speed_kmh":240,"steer":1.0,"road_curve":1.0,"road_slope":1.0,"crash":1}""", t0.AddMilliseconds(10)));
        var f2 = mame.Sample(Dt, t0.AddMilliseconds(15));

        Assert.True(MathF.Abs(f2.RollRateDegPerSec) <= 500.1f, $"MED-7: RollRate exceeded 500 deg/s ({f2.RollRateDegPerSec:F1}).");
        Assert.True(MathF.Abs(f2.PitchRateDegPerSec) <= 500.1f, $"MED-7: PitchRate exceeded 500 deg/s ({f2.PitchRateDegPerSec:F1}).");
        var eval = guard.Evaluate(f2, Dt, isActiveContext: true);
        Assert.False(eval.HasNonFiniteInput, "MED-7: Valid MAME steer reversal must NEVER trigger Guard non-finite rate fault!");

        // 0.65 s stall gap followed by big speed/steer jump -> _wasStale re-anchors cleanly with ZERO derivative spike!
        var stale = mame.Sample(Dt, t0.AddMilliseconds(660));
        Assert.True(stale.PacketAgeSeconds > 0.45);
        Assert.True(mame.IngestJsonLine("""{"v":3,"rom":"chasehq","genre":"ArcadeRacing","in_game":true,"speed_kmh":50,"steer":0.0,"road_curve":0.0,"road_slope":0.0}""", t0.AddMilliseconds(670)));
        var resumed = mame.Sample(Dt, t0.AddMilliseconds(675));
        Assert.True(MathF.Abs(resumed.PitchRateDegPerSec) <= 1f, $"MED-7: Stale resume spiked PitchRate ({resumed.PitchRateDegPerSec:F1}).");
        Assert.True(MathF.Abs(resumed.RollRateDegPerSec) <= 1f, $"MED-7: Stale resume spiked RollRate ({resumed.RollRateDegPerSec:F1}).");
    }

    [Fact]
    public void Audit_v3_MED8_MED10_MED11_LOW3_LOW4_LOW7_PreservedAttitude_ExplicitCtrlBind_ConfigSanitizer_AndStopTimeout()
    {
        // A) MED-8: Single-channel accel NaN preserves held PitchDegrees through TelemetryEngine (no 50% LPF dip!)
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.SmoothingHz = 12f;
        cfg.Tuning.MaxPitchAngleDeg = 25f;
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        TelemetryFrame rawSteady = MakeActiveFlightFrame() with { PitchDegrees = 20f, RollDegrees = 10f };
        TelemetryFrame steady = rawSteady;
        for (int i = 0; i < 60; i++)
            steady = engine.ProcessFrame(rawSteady, Dt);
        float pitchBefore = steady.PitchDegrees;
        Assert.True(pitchBefore > 15f, $"Expected steady pitch > 15 deg before NaN injection, got {pitchBefore:F2}");

        var accelNaN = MakeActiveFlightFrame() with { PitchDegrees = 20f, RollDegrees = 10f, LocalSurgeMs2 = float.NaN };
        var afterNaN = engine.ProcessFrame(accelNaN, Dt);
        Assert.True(afterNaN.PitchDegrees > pitchBefore - 0.5f,
            $"MED-8: Single-channel accel NaN caused pitch dip ({pitchBefore:F2} -> {afterNaN.PitchDegrees:F2}).");

        // B) MED-10: ShortcutModifierGuard allows explicit Ctrl (0x11) and Alt (0x12) action binds while blocking OS chords!
        var smg = new ShortcutModifierGuard();
        smg.UpdateFrame(altDown: false, ctrlDown: true, winDown: false, shiftDown: false, tabDown: false, nowSeconds: 1.0);
        Assert.True(smg.EvaluateActionKey(0x11, keyIsDown: true, altDown: false, ctrlDown: true, winDown: false, shiftDown: false, tabDown: false, nowSeconds: 1.01),
            "Explicitly bound Ctrl key must NOT be self-suppressed.");
        Assert.False(smg.EvaluateActionKey(0x20, keyIsDown: true, altDown: false, ctrlDown: true, winDown: false, shiftDown: false, tabDown: false, nowSeconds: 1.01),
            "Unbound Spacebar during Ctrl chord MUST be suppressed.");

        smg.UpdateFrame(altDown: true, ctrlDown: false, winDown: false, shiftDown: false, tabDown: false, nowSeconds: 2.0);
        Assert.True(smg.EvaluateActionKey(0x12, keyIsDown: true, altDown: true, ctrlDown: false, winDown: false, shiftDown: false, tabDown: false, nowSeconds: 2.01),
            "Explicitly bound Alt key must NOT be self-suppressed.");
        Assert.False(smg.EvaluateActionKey(0x20, keyIsDown: true, altDown: true, ctrlDown: false, winDown: false, shiftDown: false, tabDown: false, nowSeconds: 2.01),
            "Unbound Spacebar during Alt chord MUST be suppressed.");

        // C) MED-11: AppConfig.SanitizeSafetyBounds fails safe on invalid OutputGateMode & clamps Impact/Tactile/Hotas
        var poisoned = new AppConfig();
        poisoned.Tuning.OutputGateMode = (TelemetryOutputGateMode)99;
        poisoned.Tuning.ButtKickerLayout = (ButtKickerLayoutMode)99;
        poisoned.Tuning.MissileLaunchStrength = float.NaN;
        poisoned.Impact.MotionHitStrength = 50f;
        poisoned.Impact.AudioSensitivity = -5f;
        poisoned.Impact.ScreenFlashSensitivity = 99f;
        poisoned.Tactile.MasterOutputCeiling = 10f;
        poisoned.Hotas.ShipInertia = float.PositiveInfinity;
        poisoned.SanitizeSafetyBounds();
        Assert.Equal(TelemetryOutputGateMode.OnlyWhenGameFocused, poisoned.Tuning.OutputGateMode);
        Assert.Equal(ButtKickerLayoutMode.SingleUnderSeat, poisoned.Tuning.ButtKickerLayout);
        Assert.InRange(poisoned.Tuning.MissileLaunchStrength, 0f, 2f);
        Assert.InRange(poisoned.Impact.MotionHitStrength, 0f, 2f);
        Assert.InRange(poisoned.Impact.AudioSensitivity, 0f, 1f);
        Assert.InRange(poisoned.Impact.ScreenFlashSensitivity, 0f, 1f);
        Assert.InRange(poisoned.Tactile.MasterOutputCeiling, 0.20f, 1.0f);
        Assert.InRange(poisoned.Hotas.ShipInertia, 0f, 1f);

        // D) LOW-3: ComputeSafeStopTimeoutMs at 10 deg/s from 180 deg live Yaw allows full return (>= 19500 ms, capped <= 22000 ms)
        cfg.Tuning.MaxAngleSlewDegPerSec = 180f;
        var yaw180 = MakeActiveFlightFrame() with { YawDegrees = 180f };
        for (int i = 0; i < 120; i++)
            engine.ProcessFrame(yaw180, Dt);
        cfg.Tuning.MaxAngleSlewDegPerSec = 10f;
        Assert.InRange(engine.ComputeSafeStopTimeoutMs(), 19500, 22000);

        // E) LOW-4: Non-vacuous SoftKneeClamp checks (both early-return <= 0.001f AND active knee > 0.001f with NaN / 0.95f)
        float tiny = SlewRateLimiter.SoftKneeClamp(10f, 0.0005f, float.NaN);
        Assert.True(float.IsFinite(tiny) && MathF.Abs(tiny) <= 0.0005f + 1e-6f);
        float activeNaNKnee = SlewRateLimiter.SoftKneeClamp(10f, 0.002f, float.NaN);
        Assert.True(float.IsFinite(activeNaNKnee) && activeNaNKnee > 0.001f && activeNaNKnee <= 0.002f + 1e-6f);
        float activeHighKnee = SlewRateLimiter.SoftKneeClamp(10f, 0.002f, 0.95f);
        Assert.True(float.IsFinite(activeHighKnee) && activeHighKnee > 0.0015f && activeHighKnee <= 0.002f + 1e-6f);

        // F) LOW-7 + NEW-LOW-4: Inline test burst over unfocused frozen high-RPM/shift frame zeroes Throttle/EngineRpm/SpeedKmh/ShiftKickImpulse
        var cfgBurst = new AppConfig();
        cfgBurst.Tuning.OutputGateMode = TelemetryOutputGateMode.OnlyWhenGameFocused;
        cfgBurst.Tuning.SoftStartSeconds = 0.05f;
        using var burstEngine = new TelemetryEngine(cfgBurst, isGameFocused: () => false);
        burstEngine.EngageOutput();
        burstEngine.TriggerTestGunBurst();
        var frozenHighRpm = MakeActiveFlightFrame() with
        {
            Throttle = 0.95f,
            EngineRpm = 9500f,
            SpeedKmh = 800f,
            PitchDegrees = 25f,
            ShiftKickImpulse = 1.0f
        };
        var burstOut = burstEngine.ProcessFrame(frozenHighRpm, Dt);
        Assert.Equal(0f, burstOut.Throttle, 4);
        Assert.Equal(0f, burstOut.SpeedKmh, 4);
        Assert.Equal(0f, burstOut.EngineRpm, 4);
        Assert.Equal(0f, burstOut.ShiftKickImpulse, 4);
    }

    [Fact]
    public void Audit_v3_AdversarialClosures_BoostSwayContinuity_SlowTactileStop_All4MameGenres_AndTactileNaN()
    {
        // 1. MED-NEW-3: Boost Sustain Sway with non-zero primary accel stays smoothly bounded (ZERO 52% phase-wrap click!)
        var cfgSway = new AppConfig();
        cfgSway.Tuning.MasterGain = 1.0f;
        cfgSway.Tuning.SoftStartSeconds = 0.05f;
        cfgSway.Tuning.MaxAccelSlewGPerSec = 1.0f; // 9.80665 m/s^3
        cfgSway.Tuning.EngineRpmMotionStrength = 2.0f;
        cfgSway.Tuning.BoostSustainMotionStrength = 2.0f;
        cfgSway.Tuning.HeaveGain = 2.0f;
        cfgSway.Tuning.SwayGain = 2.0f;
        using var swayEngine = new TelemetryEngine(cfgSway, isGameFocused: () => true);
        swayEngine.EngageOutput();

        var boostFrame = MakeActiveFlightFrame() with
        {
            Throttle = 1.0f,
            EngineRpm = 10000f,
            BoostActive = true,
            LocalHeaveMs2 = 3.0f,
            LocalSwayMs2 = 2.5f
        };
        TelemetryFrame prevSway = swayEngine.ProcessFrame(boostFrame, Dt);
        for (int i = 0; i < 60; i++)
            prevSway = swayEngine.ProcessFrame(boostFrame, Dt);

        float maxCombinedHeaveSlew = 0f;
        float maxCombinedSwaySlew = 0f;
        for (int i = 0; i < 150; i++) // 1.5 s > 10 full 7.4 Hz cycles!
        {
            var cur = swayEngine.ProcessFrame(boostFrame with { LocalHeaveMs2 = (i % 40 < 20) ? 5f : -5f }, Dt);
            maxCombinedHeaveSlew = System.Math.Max(maxCombinedHeaveSlew, MathF.Abs(cur.LocalHeaveMs2 - prevSway.LocalHeaveMs2) / Dt);
            maxCombinedSwaySlew = System.Math.Max(maxCombinedSwaySlew, MathF.Abs(cur.LocalSwayMs2 - prevSway.LocalSwayMs2) / Dt);
            prevSway = cur;
        }
        // Combined base + vib slew MUST stay <= 2.0x user cap (19.61 m/s^3), and sway vibration alone <= 1.0x (9.81 m/s^3)
        Assert.True(maxCombinedHeaveSlew <= 2.0f * 9.80665f + 0.5f, $"Combined heave slew exceeded 2.0x cap: {maxCombinedHeaveSlew:F2}");
        Assert.True(maxCombinedSwaySlew <= 1.0f * 9.80665f + 0.35f, $"Boost sustain sway slew exceeded 1.0x cap (phase wrap?): {maxCombinedSwaySlew:F2}");

        // 2. MED-NEW-4 + LOW-NEW-4: StoppingToFlat waits for slow PauseIdleDecayRatePerSec = 1.5f so final packet is cleanly paused!
        var cfgSlow = new AppConfig();
        cfgSlow.Tuning.SoftStartSeconds = 0.05f;
        cfgSlow.Tuning.MasterGain = 1.0f;
        cfgSlow.Tuning.HapticsStrength = 1.0f;
        cfgSlow.Tuning.EngineRpmIntensity = 1.0f;
        cfgSlow.Tactile.PauseIdleDecayRatePerSec = 1.5f; // Legal minimum (slowest decay!)
        using var slowEngine = new TelemetryEngine(cfgSlow, isGameFocused: () => true);
        slowEngine.EngageOutput();
        var flatHighRpmRace = MakeActiveFlightFrame() with
        {
            Genre = GameGenre.ArcadeRacing,
            PitchDegrees = 0f,
            RollDegrees = 0f,
            Throttle = 1.0f,
            EngineRpm = 8000f,
            EngineMaxRpm = 8000f,
            SpeedKmh = 240f
        };
        for (int i = 0; i < 60; i++)
            slowEngine.ProcessFrame(flatHighRpmRace, Dt);

        slowEngine.BeginStopToFlat();
        TelemetryFrame lastSlow = flatHighRpmRace;
        int steps = 0;
        while (slowEngine.OutputState == TelemetryOutputState.StoppingToFlat && steps < 700)
        {
            lastSlow = slowEngine.ProcessFrame(flatHighRpmRace, Dt);
            steps++;
        }
        Assert.Equal(TelemetryOutputState.Standby, slowEngine.OutputState);
        Assert.True(steps > 130, $"StoppingToFlat must wait for slow tactile decay, finished too early in {steps} frames.");
        Assert.Equal(0f, lastSlow.SimHubEngineRpm ?? 0f, 3);
        var finalWirePkt = SimHubTelemetryPacket.FromFrame(lastSlow with { IsSessionRunning = false, IsSessionPaused = true }, cfgSlow.SimHub, 99, 1, 1, 5.0, 0);
        Assert.Equal(1, finalWirePkt.IsSessionPaused);

        // LOW-NEW-4: SimHubPacket with null SimHubEngineRpm but non-zero EngineRpm holds wireRunning=1, wirePaused=0
        var nullRpmFrame = flatHighRpmRace with { IsSessionRunning = false, IsSessionPaused = true, SimHubEngineRpm = null, EngineRpm = 2400f };
        var nullRpmPkt = SimHubTelemetryPacket.FromFrame(nullRpmFrame, cfgSlow.SimHub, 100, 1, 1, 5.1, 0);
        Assert.Equal(1, nullRpmPkt.IsSessionRunning);
        Assert.Equal(0, nullRpmPkt.IsSessionPaused);

        // 3. NEW-MED-1 (Motion): Unpause & stale-resume across ALL 4 MAME genres (OutRunMvp, Racing, Motorcycle, FlightOrSpace) -> ZERO surge spike!
        var mameCfg = new AppConfig();
        DateTime t0 = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

        // 3a) OutRunMvp stale & unpause re-anchor (no speed-delta spike or phantom shift kick)
        var outrun = new MameTcpBridgeSource(() => mameCfg.Hooks);
        Assert.True(outrun.IngestJsonLine("""{"v":3,"rom":"outrun","genre":"ArcadeRacing","in_game":true,"paused":false,"speed":0.2,"curvature":0.0,"slope":0.0,"gear_high":0,"offroad":0,"crash":0}""", t0));
        outrun.Sample(Dt, t0.AddMilliseconds(5));
        outrun.Sample(Dt, t0.AddMilliseconds(600)); // >0.45s stale!
        Assert.True(outrun.IngestJsonLine("""{"v":3,"rom":"outrun","genre":"ArcadeRacing","in_game":true,"paused":false,"speed":0.95,"curvature":0.0,"slope":0.0,"gear_high":1,"offroad":0,"crash":0}""", t0.AddMilliseconds(610)));
        var outrunResumed = outrun.Sample(Dt, t0.AddMilliseconds(615));
        Assert.Equal(0f, outrunResumed.ShiftKickImpulse, 3);
        Assert.True(MathF.Abs(outrunResumed.LocalSurgeMs2) < 2.0f, $"OutRunMvp stale resume spiked surge: {outrunResumed.LocalSurgeMs2:F2}");

        // 3b) ArcadeRacing (Chase HQ) mid-race connect + brief unpause -> ZERO +22 m/s^2 surge spike!
        var chase = new MameTcpBridgeSource(() => mameCfg.Hooks);
        Assert.True(chase.IngestJsonLine("""{"v":3,"rom":"chasehq","genre":"ArcadeRacing","in_game":true,"paused":false,"speed_kmh":240,"steer":0.0}""", t0));
        var chaseFirst = chase.Sample(Dt, t0.AddMilliseconds(5));
        Assert.True(MathF.Abs(chaseFirst.LocalSurgeMs2) < 1.0f, $"ChaseHQ initial connect spiked surge: {chaseFirst.LocalSurgeMs2:F2}");
        Assert.True(chase.IngestJsonLine("""{"v":3,"rom":"chasehq","genre":"ArcadeRacing","in_game":true,"paused":true,"speed_kmh":240,"steer":0.0}""", t0.AddMilliseconds(20)));
        chase.Sample(Dt, t0.AddMilliseconds(25));
        Assert.True(chase.IngestJsonLine("""{"v":3,"rom":"chasehq","genre":"ArcadeRacing","in_game":true,"paused":false,"speed_kmh":240,"steer":0.0}""", t0.AddMilliseconds(40)));
        var chaseUnpaused = chase.Sample(Dt, t0.AddMilliseconds(45));
        Assert.True(MathF.Abs(chaseUnpaused.LocalSurgeMs2) < 1.0f, $"ChaseHQ unpause spiked surge: {chaseUnpaused.LocalSurgeMs2:F2}");

        // 3c) ArcadeMotorcycle (Hang-On) brief unpause -> ZERO surge spike!
        var bike = new MameTcpBridgeSource(() => mameCfg.Hooks);
        Assert.True(bike.IngestJsonLine("""{"v":3,"rom":"hangon","genre":"ArcadeMotorcycle","in_game":true,"paused":true,"speed_kmh":220,"lean":0.0}""", t0));
        bike.Sample(Dt, t0.AddMilliseconds(5));
        Assert.True(bike.IngestJsonLine("""{"v":3,"rom":"hangon","genre":"ArcadeMotorcycle","in_game":true,"paused":false,"speed_kmh":220,"lean":0.0}""", t0.AddMilliseconds(20)));
        var bikeUnpaused = bike.Sample(Dt, t0.AddMilliseconds(25));
        Assert.True(MathF.Abs(bikeUnpaused.LocalSurgeMs2) < 1.0f, $"Hang-On unpause spiked surge: {bikeUnpaused.LocalSurgeMs2:F2}");

        // 3d) FlightOrSpace (After Burner II) brief unpause -> ZERO surge spike!
        var jet = new MameTcpBridgeSource(() => mameCfg.Hooks);
        Assert.True(jet.IngestJsonLine("""{"v":3,"rom":"aburner2","genre":"CombatJet","in_game":true,"paused":true,"speed_kmh":900,"pitch":0.0,"roll":0.0}""", t0));
        jet.Sample(Dt, t0.AddMilliseconds(5));
        Assert.True(jet.IngestJsonLine("""{"v":3,"rom":"aburner2","genre":"CombatJet","in_game":true,"paused":false,"speed_kmh":900,"pitch":0.0,"roll":0.0}""", t0.AddMilliseconds(20)));
        var jetUnpaused = jet.Sample(Dt, t0.AddMilliseconds(25));
        Assert.True(MathF.Abs(jetUnpaused.LocalSurgeMs2) < 2.0f, $"AfterBurner unpause spiked surge: {jetUnpaused.LocalSurgeMs2:F2}");

        // 4. HIGH-4 / LOW-2 exact quaternion rate sign (+60 deg/s), InvertPitch, negative zenith (-90 deg), and 0.40s non-stale UDP gap
        var kinSign = new TransformKinematics();
        var profNormal = new PointerChainProfile();
        var profInv = new PointerChainProfile { InvertPitch = true };
        var qA = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 88f * MathF.PI / 180f);
        var qB = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 88.6f * MathF.PI / 180f); // +0.6 deg in 0.01s = +60 deg/s
        var mA = Matrix4x4.CreateFromQuaternion(qA);
        var mB = Matrix4x4.CreateFromQuaternion(qB);
        kinSign.Compute(in mA, Dt, profNormal, 50f);
        var sNormal = kinSign.Compute(in mB, Dt, profNormal, 50f);
        Assert.InRange(sNormal.PitchRateDegPerSec, 58f, 62f);

        var kinInv = new TransformKinematics();
        kinInv.Compute(in mA, Dt, profInv, 50f);
        var sInv = kinInv.Compute(in mB, Dt, profInv, 50f);
        Assert.InRange(sInv.PitchRateDegPerSec, -62f, -58f);

        // Negative zenith (-90 deg)
        var kinNeg = new TransformKinematics();
        for (int i = 0; i < 12; i++)
        {
            float pDeg = -87f - i * 0.6f; // passes through -90.0 deg
            var m = Matrix4x4.CreateFromQuaternion(Quaternion.CreateFromAxisAngle(Vector3.UnitX, pDeg * MathF.PI / 180f));
            var sn = kinNeg.Compute(in m, Dt, profNormal, 50f);
            Assert.True(MathF.Abs(sn.RollRateDegPerSec) < 20f && MathF.Abs(sn.YawRateDegPerSec) < 20f);
        }

        // LOW-2: 0.40 s non-stale UDP gap divides by 0.40 s (not clamped to 0.20 s -> no 2x rate inflation!)
        var extLow2 = new ExternalHookUdpSource(() => mameCfg.Hooks, () => GameProfileCatalog.GetById("ace_combat_7"));
        Assert.True(extLow2.IngestJsonPacket("""{"game":"AceCombat7","in_game":true,"pitch":0.0,"roll":0.0,"speed_kmh":300}""", t0));
        Assert.True(extLow2.IngestJsonPacket("""{"game":"AceCombat7","in_game":true,"pitch":20.0,"roll":0.0,"speed_kmh":300}""", t0.AddMilliseconds(400)));
        var low2Sample = extLow2.Sample(Dt, t0.AddMilliseconds(405));
        Assert.InRange(low2Sample.PitchRateDegPerSec, 48f, 52f); // 20 deg / 0.40 s = 50 deg/s (would be 100 deg/s if clamped to 0.20s!)

        // 5. MED-5 positive coherent respawn (5 -> 85 -> 86) AND NEW-LOW-3 _prevPitchDeg = 85 deg gimbal edge case
        var guardRespawn = new UniversalMotionSafetyGuard();
        var fBase = MakeActiveFlightFrame() with { PitchDegrees = 5f, RollDegrees = 0f, YawDegrees = 0f };
        guardRespawn.Evaluate(fBase, Dt, isActiveContext: true);
        var r1 = guardRespawn.Evaluate(fBase with { PitchDegrees = 85f }, Dt, isActiveContext: true);
        Assert.Equal(5f, r1.SanitizedFrame.PitchDegrees, 2); // Frame 1 held
        var r2 = guardRespawn.Evaluate(fBase with { PitchDegrees = 86f }, Dt, isActiveContext: true);
        Assert.Equal(86f, r2.SanitizedFrame.PitchDegrees, 2); // Coherent Frame 2 accepted!

        var guardGimbalEdge = new UniversalMotionSafetyGuard();
        var gStart = MakeActiveFlightFrame() with { PitchDegrees = 85f, RollDegrees = 0f, YawDegrees = 0f };
        guardGimbalEdge.Evaluate(gStart, Dt, isActiveContext: true);
        guardGimbalEdge.Evaluate(gStart with { PitchDegrees = 0f, RollDegrees = 90f, YawDegrees = 0f }, Dt, isActiveContext: true);
        var gIncoherent = guardGimbalEdge.Evaluate(gStart with { PitchDegrees = 0f, RollDegrees = -90f, YawDegrees = 180f }, Dt, isActiveContext: true);
        Assert.True(gIncoherent.DiscontinuityDetected);
        Assert.Equal(85f, gIncoherent.SanitizedFrame.PitchDegrees, 2); // Must stay held at 85, NOT accept incoherent roll/yaw!

        // 6. NEW-MED-5: PerShipHotasProfiles + ButtKickerTactileSettings NaN sanitization & synthesizer NaN resilience
        var nanCfg = new AppConfig();
        nanCfg.PerShipHotasProfiles["RGO_Sandhawk"] = new HotasBindingSettings { Deadzone = float.NaN, ShipInertia = 99f, StickResponsiveness = -10f };
        nanCfg.Tactile.EngineRpmFreqMinHz = float.NaN;
        nanCfg.Tactile.EngineRpmGainRacing = float.PositiveInfinity;
        nanCfg.Tactile.CrashCooldownMs = float.NaN;
        nanCfg.SanitizeSafetyBounds();
        Assert.InRange(nanCfg.PerShipHotasProfiles["RGO_Sandhawk"].Deadzone, 0f, 0.45f);
        Assert.InRange(nanCfg.PerShipHotasProfiles["RGO_Sandhawk"].ShipInertia, 0f, 1f);
        Assert.InRange(nanCfg.Tactile.EngineRpmFreqMinHz, 35f, 50f);
        Assert.InRange(nanCfg.Tactile.EngineRpmGainRacing, 0f, 1.5f);
        Assert.InRange(nanCfg.Tactile.CrashCooldownMs, 250f, 3000f);

        // Even with raw unsanitized NaN tactile settings, ButtKickerTactileSynthesizer stays 100% finite!
        var rawNaNTac = new ButtKickerTactileSettings
        {
            EngineRpmFreqMinHz = float.NaN,
            SpeedRoadFreqMinHz = float.NaN,
            ChatterLowPassCutoffHz = float.NaN,
            MasterOutputCeiling = float.NaN,
            SoftLimiterKnee = float.NaN
        };
        var synthNaN = new ButtKickerTactileSynthesizer();
        var tacOut = synthNaN.Step(
            new ButtKickerSynthesizerInput(flatHighRpmRace, true, false, true, 1f, 0.9f, 0.9f, 1f, 0f, 0f, 0f, 7000f, 8000f),
            new MotionTuningSettings(),
            new ImpactDetectionSettings(),
            rawNaNTac,
            Dt);
        Assert.True(float.IsFinite(tacOut.SuspVelFL) && float.IsFinite(tacOut.SimHubEngineRpm));

        // 7. MED-9: SimHubUdpSender.Send(..., forceSend: true) transmits final flat paused packet even when OutputEnabled == false!
        using var udpSender = new SimHubUdpSender();
        var udpSettings = new SimHubOutputSettings { Host = "127.0.0.1", Port = 20798, OutputEnabled = false };
        Assert.False(udpSender.Send(flatHighRpmRace, udpSettings, forceSend: false));
        Assert.True(udpSender.Send(flatHighRpmRace with { IsSessionRunning = false, IsSessionPaused = true }, udpSettings, forceSend: true));
        Assert.Equal(1UL, udpSender.GetStats(udpSettings).PacketsSent);
    }

    private sealed class FullStickInputProvider : IFlightInputProvider
    {
        public FlightControlInput ReadInput(HotasBindingSettings bindings) => new()
        {
            HasActiveDevice = true,
            ActiveDeviceName = "MockFullStick",
            Pitch = 1.0f,
            Roll = 1.0f,
            Yaw = 0.5f,
            Throttle = 1.0f
        };

        public IReadOnlyList<string> EnumerateDevices() => ["MockFullStick"];
    }
}
