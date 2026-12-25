using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Models;
using Xunit;

namespace SquadronsTelemetry.Core.Tests;

/// <summary>
/// Gate 2 Quality Control — Category 3:
/// 3-Mode Telemetry Output Gate (AlwaysWhenStarted, OnlyWhenGameFocused, GameFocusedAndPlaying),
/// smooth focus-loss/return transitions, idle standby, Pause Sync, and all 6 inline Test bursts while unfocused.
/// </summary>
public sealed class OutputGateAndInlineTestBurstTests
{
    private const float Dt = 0.01f; // 100 Hz

    [Fact]
    public void AlwaysWhenStarted_StreamsNormallyWhenGameIsUnfocused()
    {
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;
        cfg.Tuning.MasterGain = 0.80f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.10f;
        cfg.StickFfb.Enabled = true;
        cfg.StickFfb.MasterGain = 0.50f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => false);
        var synth = new StickFfbSynthesizer();
        engine.EngageOutput();

        var flying = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            PitchDegrees = 16f,
            RollDegrees = 20f,
            LocalSurgeMs2 = 10f,
            Throttle = 0.75f,
            EngineRpm = 6800f,
            EngineMaxRpm = 10000f,
            WeaponsFiring = true
        };

        TelemetryFrame proc = flying;
        StickFfbCommand ffb = StickFfbCommand.Zero;
        for (int i = 0; i < 60; i++)
        {
            proc = engine.ProcessFrame(flying, Dt);
            ffb = synth.Synthesize(flying, proc, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);
        }

        Assert.False(proc.IsOutputGatedPaused);
        Assert.False(proc.IsSessionPaused);
        Assert.Equal("Active (Always On)", proc.OutputGateStatus);
        Assert.True(proc.PitchDegrees > 8f, $"Expected active pitch while unfocused in AlwaysWhenStarted, got {proc.PitchDegrees:F2}");
        Assert.True(proc.RollDegrees > 10f);
        Assert.True(proc.EngineRpm > 5000f);
        Assert.True(ffb.IsActive);
    }

    [Fact]
    public void OnlyWhenGameFocused_SmoothlyParksOnFocusLoss_SilencesOutputs_AndSoftStartsOnFocusReturn()
    {
        bool focused = true;
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.OnlyWhenGameFocused;
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.50f;
        cfg.Tuning.MaxAngleSlewDegPerSec = 100f; // Max 1.0 deg per 10ms frame
        cfg.Tuning.MaxAccelSlewGPerSec = 8.0f;   // Max 0.08 G per 10ms frame
        cfg.Tuning.EngineRpmMotionStrength = 0f; // Isolate pure tilt/surge ramp checks cleanly
        cfg.Tuning.WeaponRecoilMotionStrength = 0f;
        cfg.StickFfb.Enabled = true;
        cfg.StickFfb.MasterGain = 0.60f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => focused);
        var synth = new StickFfbSynthesizer();
        engine.EngageOutput();

        var flying = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            PitchDegrees = 18f,
            RollDegrees = 22f,
            LocalSurgeMs2 = 12f,
            Throttle = 0.80f,
            EngineRpm = 7400f,
            EngineMaxRpm = 10000f,
            WeaponsFiring = true
        };

        // 1. Focused: streams actively across Motion, ButtKicker, and Stick FFB
        TelemetryFrame activeFrame = flying;
        StickFfbCommand activeFfb = StickFfbCommand.Zero;
        float activePeakSusp = 0f;
        for (int i = 0; i < 100; i++)
        {
            activeFrame = engine.ProcessFrame(flying, Dt);
            activeFfb = synth.Synthesize(flying, activeFrame, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);
            activePeakSusp = System.Math.Max(activePeakSusp, activeFrame.SuspVelFL);
        }

        Assert.False(activeFrame.IsOutputGatedPaused);
        Assert.False(activeFrame.IsSessionPaused);
        Assert.True(activeFrame.PitchDegrees > 12f);
        Assert.True(activeFrame.RollDegrees > 14f);
        Assert.True(activeFrame.SurgeG > 0.8f);
        Assert.True(activePeakSusp > 0.3f);
        Assert.True(activeFrame.EngineRpm > 5500f);
        Assert.True(activeFfb.IsActive);

        // 2. Focus lost: immediately pauses gate, zeroes haptics/RPM/StickFFB, and smoothly slew-ramps motion to 0.0 (ZERO step jump!)
        focused = false;
        TelemetryFrame prev = activeFrame;
        TelemetryFrame firstUnfocused = engine.ProcessFrame(flying, Dt);
        var firstUnfocusedFfb = synth.Synthesize(flying, firstUnfocused, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);

        Assert.True(firstUnfocused.IsOutputGatedPaused);
        Assert.True(firstUnfocused.IsSessionPaused);
        Assert.Contains("Not Focused", firstUnfocused.OutputGateStatus, StringComparison.OrdinalIgnoreCase);
        Assert.True(firstUnfocused.SuspVelFL < activePeakSusp, "Focus loss must begin decaying tactile output smoothly.");
        Assert.True(firstUnfocused.EngineRpm < activeFrame.EngineRpm, "Focus loss must begin decaying EngineRpm smoothly.");
        Assert.True((firstUnfocused.SimHubEngineRpm ?? 0f) <= (activeFrame.SimHubEngineRpm ?? 0f),
            "Focus loss must not raise SimHubEngineRpm.");
        // AB9 #3: smooth exponential release fade on focus loss (strictly smaller than active force, never snaps in 1 frame)
        Assert.True(firstUnfocusedFfb.VisualIntensity < activeFfb.VisualIntensity,
            "Focus loss must begin decaying Stick FFB smoothly without snapping to 0 in 1 frame.");

        // Must NOT snap straight to 0 on frame 1
        Assert.True(firstUnfocused.PitchDegrees > activeFrame.PitchDegrees * 0.7f,
            $"Focus loss snapped pitch instead of ramping smoothly ({activeFrame.PitchDegrees:F2} -> {firstUnfocused.PitchDegrees:F2}).");

        float maxPitchStep = MathF.Abs(firstUnfocused.PitchDegrees - prev.PitchDegrees);
        float maxSurgeGStep = MathF.Abs(firstUnfocused.SurgeG - prev.SurgeG);
        prev = firstUnfocused;

        TelemetryFrame parked = firstUnfocused;
        StickFfbCommand lastFfb = firstUnfocusedFfb;
        float prevSusp = firstUnfocused.SuspVelFL;
        float prevRpm = firstUnfocused.EngineRpm;
        float prevSimHubRpm = firstUnfocused.SimHubEngineRpm ?? 0f;
        float prevFfbInt = firstUnfocusedFfb.VisualIntensity;
        for (int i = 0; i < 160; i++)
        {
            parked = engine.ProcessFrame(flying, Dt);
            lastFfb = synth.Synthesize(flying, parked, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);
            maxPitchStep = System.Math.Max(maxPitchStep, MathF.Abs(parked.PitchDegrees - prev.PitchDegrees));
            maxSurgeGStep = System.Math.Max(maxSurgeGStep, MathF.Abs(parked.SurgeG - prev.SurgeG));
            Assert.True(parked.IsOutputGatedPaused);
            Assert.True(parked.IsSessionPaused);
            Assert.True(parked.SuspVelFL <= prevSusp + 0.0001f, "ButtKicker must decay monotonically toward 0.0 on focus loss.");
            Assert.True(parked.EngineRpm <= prevRpm + 0.01f, "EngineRpm must decay monotonically toward 0.0 on focus loss.");
            Assert.True((parked.SimHubEngineRpm ?? 0f) <= prevSimHubRpm + 0.01f, "SimHubEngineRpm must decay monotonically toward 0.0 on focus loss.");
            Assert.True(lastFfb.VisualIntensity <= prevFfbInt + 0.0001f, "Stick FFB must decay monotonically toward 0.0 on focus loss.");
            prevSusp = parked.SuspVelFL;
            prevRpm = parked.EngineRpm;
            prevSimHubRpm = parked.SimHubEngineRpm ?? 0f;
            prevFfbInt = lastFfb.VisualIntensity;
            if (i >= 30)
                Assert.False(lastFfb.IsActive, "Stick FFB must finish smooth release fade within ~300 ms.");
            prev = parked;
        }
        Assert.False(lastFfb.IsActive);
        Assert.Equal(0f, lastFfb.WeaponVibMagnitude, 5);
        Assert.Equal(0f, lastFfb.ConstantForceY, 5);
        Assert.Equal(0f, parked.EngineRpm, 5);
        Assert.Equal(0f, parked.SimHubEngineRpm ?? 0f, 5);
        Assert.Equal(0f, parked.SuspVelFL, 5);
        Assert.Equal(0f, parked.SuspVelFR, 5);
        Assert.Equal(0f, parked.SuspVelRL, 5);
        Assert.Equal(0f, parked.SuspVelRR, 5);

        // Verify strictly slew-bounded ramp-out and fully flat final state
        Assert.True(maxPitchStep <= cfg.Tuning.MaxAngleSlewDegPerSec * Dt + 0.05f,
            $"Pitch step exceeded slew cap on focus loss: {maxPitchStep:F3} deg/frame");
        Assert.True(maxSurgeGStep <= cfg.Tuning.MaxAccelSlewGPerSec * Dt + 0.02f,
            $"Surge step exceeded slew cap on focus loss: {maxSurgeGStep:F4} G/frame");
        Assert.InRange(MathF.Abs(parked.PitchDegrees), 0f, 0.01f);
        Assert.InRange(MathF.Abs(parked.RollDegrees), 0f, 0.01f);
        Assert.InRange(MathF.Abs(parked.SurgeG), 0f, 0.01f);

        // 3. Focus returns: soft-starts smoothly back in (no step jump!)
        focused = true;
        var returnFrame1 = engine.ProcessFrame(flying, Dt);
        Assert.False(returnFrame1.IsOutputGatedPaused);
        Assert.False(returnFrame1.IsSessionPaused);
        Assert.True(MathF.Abs(returnFrame1.PitchDegrees) < 1.2f,
            $"Focus return should soft-start gently from 0, got {returnFrame1.PitchDegrees:F2} deg on frame 1.");

        prev = returnFrame1;
        float maxReturnPitchStep = MathF.Abs(returnFrame1.PitchDegrees);
        TelemetryFrame resumed = returnFrame1;
        StickFfbCommand resumedFfb = StickFfbCommand.Zero;
        for (int i = 0; i < 100; i++)
        {
            resumed = engine.ProcessFrame(flying, Dt);
            resumedFfb = synth.Synthesize(flying, resumed, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);
            maxReturnPitchStep = System.Math.Max(maxReturnPitchStep, MathF.Abs(resumed.PitchDegrees - prev.PitchDegrees));
            prev = resumed;
        }

        Assert.True(maxReturnPitchStep <= cfg.Tuning.MaxAngleSlewDegPerSec * Dt + 0.05f,
            $"Focus return exceeded slew limit: {maxReturnPitchStep:F3} deg/frame");
        Assert.True(resumed.PitchDegrees > 12f, $"Expected smooth return to active pitch, got {resumed.PitchDegrees:F2}");
        Assert.True(resumed.EngineRpm > 5500f);
        Assert.True(resumedFfb.IsActive);
    }

    [Fact]
    public void GameFocusedAndPlaying_ParksOnHookPausedOrNotInGame_AndResumesSmoothly()
    {
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.GameFocusedAndPlaying;
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.25f;
        cfg.Tuning.EngineRpmMotionStrength = 0f;
        cfg.StickFfb.Enabled = true;
        cfg.StickFfb.MasterGain = 0.50f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        var synth = new StickFfbSynthesizer();
        engine.EngageOutput();

        var hookLive = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ExternalHookUdp,
            Genre = GameGenre.CombatJet,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            PitchDegrees = 16f,
            RollDegrees = -18f,
            Throttle = 0.85f,
            EngineRpm = 9000f,
            EngineMaxRpm = 12000f
        };

        TelemetryFrame active = hookLive;
        for (int i = 0; i < 60; i++)
            active = engine.ProcessFrame(hookLive, Dt);
        Assert.False(active.IsOutputGatedPaused);
        Assert.True(active.PitchDegrees > 10f);

        // 1. Hook reports paused = true -> smoothly parks flat
        var hookPaused = hookLive with { IsSessionPaused = true };
        TelemetryFrame p1 = engine.ProcessFrame(hookPaused, Dt);
        Assert.True(p1.IsOutputGatedPaused);
        Assert.True(p1.IsSessionPaused);
        Assert.Contains("Menu / Paused", p1.OutputGateStatus, StringComparison.OrdinalIgnoreCase);
        Assert.False(synth.Synthesize(hookPaused, p1, cfg.StickFfb, false, Dt, 1f, true).IsActive);

        TelemetryFrame parked = p1;
        for (int i = 0; i < 150; i++)
            parked = engine.ProcessFrame(hookPaused, Dt);
        Assert.InRange(MathF.Abs(parked.PitchDegrees), 0f, 0.01f);
        Assert.InRange(MathF.Abs(parked.RollDegrees), 0f, 0.01f);
        Assert.Equal(0f, parked.SuspVelFL, 5);
        Assert.Equal(0f, parked.EngineRpm, 5);

        // 2. Hook resumes -> soft-starts back smoothly
        TelemetryFrame r1 = engine.ProcessFrame(hookLive, Dt);
        Assert.False(r1.IsOutputGatedPaused);
        Assert.True(MathF.Abs(r1.PitchDegrees) < 1.5f);

        TelemetryFrame resumed = r1;
        for (int i = 0; i < 60; i++)
            resumed = engine.ProcessFrame(hookLive, Dt);
        Assert.True(resumed.PitchDegrees > 10f);

        // 3. Hook reports in_game = false (IsSessionRunning = false) -> parks flat again
        var hookMenu = hookLive with { IsSessionRunning = false };
        TelemetryFrame menuParked = hookMenu;
        for (int i = 0; i < 150; i++)
            menuParked = engine.ProcessFrame(hookMenu, Dt);
        Assert.True(menuParked.IsOutputGatedPaused);
        Assert.InRange(MathF.Abs(menuParked.PitchDegrees), 0f, 0.01f);
        Assert.Equal(0f, menuParked.SuspVelFL, 5);
    }

    [Fact]
    public void GameFocusedAndPlaying_ParksAfterIdleStandbySeconds_AndResumesOnPilotInput()
    {
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.GameFocusedAndPlaying;
        cfg.Tuning.IdleStandbySeconds = 2.0f;
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.20f;
        cfg.StickFfb.Enabled = true;
        cfg.StickFfb.MasterGain = 0.50f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        var synth = new StickFfbSynthesizer();
        engine.EngageOutput();

        var activeInput = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            RollDegrees = 16f,
            Throttle = 0.70f,
            EngineRpm = 6200f,
            EngineMaxRpm = 10000f
        };

        var zeroInput = activeInput with
        {
            RollDegrees = 0f,
            PitchDegrees = 0f,
            Throttle = 0f,
            EngineRpm = 0f
        };

        // Actively fly first
        TelemetryFrame live = activeInput;
        for (int i = 0; i < 40; i++)
            live = engine.ProcessFrame(activeInput, Dt);
        Assert.False(live.IsOutputGatedPaused);

        // Zero throttle + zero inputs for 1.5s (< IdleStandbySeconds = 2.0s) -> still not idle-paused
        TelemetryFrame midIdle = zeroInput;
        for (int i = 0; i < 150; i++)
            midIdle = engine.ProcessFrame(zeroInput, Dt);
        Assert.False(midIdle.IsOutputGatedPaused);

        // Continue past 2.0s threshold (another 0.7s -> 2.2s total) -> enters Pilot Idle Standby
        TelemetryFrame standby = midIdle;
        for (int i = 0; i < 70; i++)
            standby = engine.ProcessFrame(zeroInput, Dt);
        Assert.True(standby.IsOutputGatedPaused);
        Assert.True(standby.IsSessionPaused);
        Assert.Contains("Idle Standby", standby.OutputGateStatus, StringComparison.OrdinalIgnoreCase);
        Assert.False(synth.Synthesize(zeroInput, standby, cfg.StickFfb, false, Dt, 1f, true).IsActive);

        // Pilot moves throttle/stick -> immediately exits idle standby and smoothly resumes!
        TelemetryFrame wake1 = engine.ProcessFrame(activeInput, Dt);
        Assert.False(wake1.IsOutputGatedPaused);
        Assert.False(wake1.IsSessionPaused);
        Assert.True(MathF.Abs(wake1.RollDegrees) < 2.0f, "Resume from idle standby should soft-start smoothly.");

        TelemetryFrame resumed = wake1;
        for (int i = 0; i < 60; i++)
            resumed = engine.ProcessFrame(activeInput, Dt);
        Assert.True(resumed.RollDegrees > 10f);
        Assert.True(resumed.EngineRpm > 5000f);
    }

    [Fact]
    public void GameFocusedAndPlaying_ParksOnPauseSyncActive_AndResumesSmoothly()
    {
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.GameFocusedAndPlaying;
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.20f;
        cfg.Tuning.EngineRpmMotionStrength = 0f;
        cfg.StickFfb.Enabled = true;
        cfg.StickFfb.MasterGain = 0.50f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        var synth = new StickFfbSynthesizer();
        engine.EngageOutput();

        var flying = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            PitchDegrees = 15f,
            RollDegrees = 18f,
            Throttle = 0.75f,
            EngineRpm = 6500f,
            EngineMaxRpm = 10000f
        };

        for (int i = 0; i < 50; i++)
            engine.ProcessFrame(flying, Dt);

        // Engage Pause Sync
        engine.TogglePauseSync();
        Assert.True(engine.PauseSyncActive);

        TelemetryFrame p1 = engine.ProcessFrame(flying, Dt);
        Assert.True(p1.IsOutputGatedPaused);
        Assert.True(p1.IsSessionPaused);
        Assert.Contains("Pause Sync", p1.OutputGateStatus, StringComparison.OrdinalIgnoreCase);
        Assert.True(p1.PitchDegrees > 8f, "Pause Sync should ramp smoothly rather than snapping instantly.");
        Assert.True(p1.EngineRpm > 0f && p1.EngineRpm < flying.EngineRpm, "Pause Sync should decay EngineRpm smoothly rather than snapping to 0 in 1 frame.");
        Assert.False(synth.Synthesize(flying, p1, cfg.StickFfb, false, Dt, 1f, true).IsActive);

        TelemetryFrame parked = p1;
        float prevPauseRpm = p1.EngineRpm;
        for (int i = 0; i < 150; i++)
        {
            parked = engine.ProcessFrame(flying, Dt);
            Assert.True(parked.EngineRpm <= prevPauseRpm + 0.01f, "EngineRpm must decay monotonically during Pause Sync.");
            prevPauseRpm = parked.EngineRpm;
        }
        Assert.Equal(0f, parked.EngineRpm, 5);
        Assert.Equal(0f, parked.SimHubEngineRpm ?? 0f, 5);
        Assert.Equal(0f, parked.SuspVelFL, 5);
        Assert.Equal(0f, parked.SuspVelRL, 5);
        Assert.InRange(MathF.Abs(parked.PitchDegrees), 0f, 0.01f);
        Assert.InRange(MathF.Abs(parked.RollDegrees), 0f, 0.01f);

        // Release Pause Sync -> resumes smoothly
        engine.TogglePauseSync();
        Assert.False(engine.PauseSyncActive);

        TelemetryFrame resumed = parked;
        for (int i = 0; i < 60; i++)
            resumed = engine.ProcessFrame(flying, Dt);
        Assert.False(resumed.IsOutputGatedPaused);
        Assert.True(resumed.PitchDegrees > 10f);
        Assert.True(resumed.EngineRpm > 5000f);
    }

    [Theory]
    [InlineData("EngineSweep")]
    [InlineData("GunBurst")]
    [InlineData("MissileLaunch")]
    [InlineData("AfterburnerBurst")]
    [InlineData("DriftSkidBurst")]
    [InlineData("HitImpact")]
    public void InlineTestBursts_PlayCleanlyWhileUnfocused_AndStaySafetyClamped(string burstName)
    {
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.OnlyWhenGameFocused;
        cfg.Tuning.MasterGain = 1.50f;
        cfg.Tuning.MaxGForceClamp = 1.50f;
        cfg.Tuning.HapticsStrength = 1.50f;
        cfg.Tuning.EngineRpmMotionStrength = 2.0f;
        cfg.Tuning.WeaponRecoilMotionStrength = 2.0f;
        cfg.Tuning.MissileLaunchStrength = 2.0f;
        cfg.Tuning.BoostMotionStrength = 2.0f;
        cfg.Tuning.BoostSustainMotionStrength = 2.0f;
        cfg.Tuning.SkidMotionStrength = 2.0f;
        cfg.Tuning.EngineRpmIntensity = 2.0f;
        cfg.Tuning.WeaponShakerIntensity = 2.0f;
        cfg.Tuning.MissileShakerIntensity = 2.0f;
        cfg.Tuning.BoostShakerIntensity = 2.0f;
        cfg.Tuning.BoostSustainShakerIntensity = 2.0f;
        cfg.Tuning.DriftBuffetShakerIntensity = 2.0f;
        cfg.Impact.MotionHitStrength = 2.0f;
        cfg.Impact.ButtKickerHitStrength = 2.0f;

        // Game is UNFOCUSED throughout!
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => false);
        engine.EngageOutput();

        var unfocusedIdle = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0f,
            EngineRpm = 0f,
            EngineMaxRpm = 10000f
        };

        // Confirm unfocused baseline is paused & flat
        var baseline = engine.ProcessFrame(unfocusedIdle, Dt);
        Assert.True(baseline.IsOutputGatedPaused);
        Assert.Equal(0f, baseline.SuspVelFL, 5);

        InlineTestBurstKind expectedKind;
        ActiveOutputEffects expectedMotionFlag;
        ActiveOutputEffects expectedBkFlag;

        switch (burstName)
        {
            case "EngineSweep":
                engine.TriggerTestEngineSweep();
                expectedKind = InlineTestBurstKind.EngineSweep;
                expectedMotionFlag = ActiveOutputEffects.MotionEngineRumble;
                expectedBkFlag = ActiveOutputEffects.ButtKickerEngineRpm;
                break;
            case "GunBurst":
                engine.TriggerTestGunBurst();
                expectedKind = InlineTestBurstKind.GunBurst;
                expectedMotionFlag = ActiveOutputEffects.MotionGunRecoil;
                expectedBkFlag = ActiveOutputEffects.ButtKickerGunShaker;
                break;
            case "MissileLaunch":
                engine.TriggerTestMissileLaunch();
                expectedKind = InlineTestBurstKind.MissileLaunch;
                expectedMotionFlag = ActiveOutputEffects.MotionMissileKick;
                expectedBkFlag = ActiveOutputEffects.ButtKickerMissileShaker;
                break;
            case "AfterburnerBurst":
                engine.TriggerTestAfterburnerBurst();
                expectedKind = InlineTestBurstKind.AfterburnerBurst;
                expectedMotionFlag = ActiveOutputEffects.MotionBoostKick | ActiveOutputEffects.MotionBoostSustain;
                expectedBkFlag = ActiveOutputEffects.ButtKickerBoostShaker | ActiveOutputEffects.ButtKickerBoostSustain;
                break;
            case "DriftSkidBurst":
                engine.TriggerTestDriftSkidBurst();
                expectedKind = InlineTestBurstKind.DriftSkidBurst;
                expectedMotionFlag = ActiveOutputEffects.MotionDriftSkidBuffet;
                expectedBkFlag = ActiveOutputEffects.ButtKickerDriftSkid;
                break;
            case "HitImpact":
                engine.TriggerTestHitImpact();
                expectedKind = InlineTestBurstKind.HitImpact;
                expectedMotionFlag = ActiveOutputEffects.MotionHitImpact;
                expectedBkFlag = ActiveOutputEffects.ButtKickerHitImpact;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(burstName));
        }

        Assert.Equal(expectedKind, engine.ActiveTestBurst);
        Assert.True(engine.IsInlineTestActive);

        float peakMotion = 0f;
        float peakBk = 0f;
        var seenFlags = ActiveOutputEffects.None;
        bool sawPreviewStatus = false;

        // Run 2.3s (230 frames) to cover the full burst + completion back to paused
        for (int i = 0; i < 230; i++)
        {
            var p = engine.ProcessFrame(unfocusedIdle, Dt);
            seenFlags |= p.ActiveEffects;
            if (p.OutputGateStatus.StartsWith("Test Preview", StringComparison.Ordinal))
            {
                sawPreviewStatus = true;
                Assert.False(p.IsOutputGatedPaused);
            }

            // Safety clamps MUST hold on every single frame even with 2.0x sliders!
            Assert.True(float.IsFinite(p.SurgeG) && float.IsFinite(p.SwayG) && float.IsFinite(p.HeaveG));
            Assert.True(MathF.Abs(p.SurgeG) <= cfg.Tuning.MaxGForceClamp + 0.05f, $"[{burstName}] SurgeG exceeded clamp: {p.SurgeG:F3}");
            Assert.True(MathF.Abs(p.SwayG) <= cfg.Tuning.MaxGForceClamp + 0.05f, $"[{burstName}] SwayG exceeded clamp: {p.SwayG:F3}");
            Assert.True(MathF.Abs(p.HeaveG) <= cfg.Tuning.MaxGForceClamp + 0.05f, $"[{burstName}] HeaveG exceeded clamp: {p.HeaveG:F3}");
            Assert.True(p.SuspVelFL <= 2.85f && p.SuspVelRL <= 2.85f, $"[{burstName}] ButtKicker exceeded ceiling: {p.SuspVelFL:F3}");

            peakMotion = System.Math.Max(peakMotion, MathF.Abs(p.LocalSurgeMs2) + MathF.Abs(p.LocalSwayMs2) + MathF.Abs(p.LocalHeaveMs2));
            peakBk = System.Math.Max(peakBk, p.SuspVelFL);
        }

        Assert.True(sawPreviewStatus, $"Expected Test Preview gate status during {burstName}.");
        Assert.True((seenFlags & expectedMotionFlag) == expectedMotionFlag,
            $"Expected motion flags {expectedMotionFlag} during {burstName}, saw {seenFlags}.");
        Assert.True((seenFlags & expectedBkFlag) == expectedBkFlag,
            $"Expected ButtKicker flags {expectedBkFlag} during {burstName}, saw {seenFlags}.");
        Assert.True(peakMotion > 0.4f, $"Expected non-trivial motion preview for {burstName}, got {peakMotion:F3}.");
        Assert.True(peakBk > 0.25f, $"Expected non-trivial ButtKicker preview for {burstName}, got {peakBk:F3}.");

        // After completion, engine must automatically return to unfocused paused state
        Assert.False(engine.IsInlineTestActive);
        Assert.Equal(InlineTestBurstKind.None, engine.ActiveTestBurst);

        var postBurst = engine.ProcessFrame(unfocusedIdle, Dt);
        Assert.True(postBurst.IsOutputGatedPaused);
        Assert.Equal(0f, postBurst.SuspVelFL, 5);
    }

    [Fact]
    public void CancelTestBurst_ImmediatelyStopsActiveInlinePreview()
    {
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.OnlyWhenGameFocused;
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => false);
        engine.EngageOutput();

        engine.TriggerTestEngineSweep();
        Assert.True(engine.IsInlineTestActive);
        Assert.Equal(InlineTestBurstKind.EngineSweep, engine.ActiveTestBurst);

        engine.CancelTestBurst();
        Assert.False(engine.IsInlineTestActive);
        Assert.Equal(InlineTestBurstKind.None, engine.ActiveTestBurst);

        var f = engine.ProcessFrame(new TelemetryFrame { IsSessionRunning = true, IsDataValid = true }, Dt);
        Assert.True(f.IsOutputGatedPaused);
    }

    [Theory]
    [InlineData(TelemetryOutputGateMode.AlwaysWhenStarted, TelemetrySourceMode.ControllerPhysics)]
    [InlineData(TelemetryOutputGateMode.OnlyWhenGameFocused, TelemetrySourceMode.ControllerPhysics)]
    [InlineData(TelemetryOutputGateMode.AlwaysWhenStarted, TelemetrySourceMode.TestSimulator)]
    public void PauseSyncActive_ParksSmoothlyAndSilencesOutputs_AcrossAllGateModesAndTestSimulator(
        TelemetryOutputGateMode gateMode,
        TelemetrySourceMode sourceMode)
    {
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = gateMode;
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.20f;
        cfg.Tuning.EngineRpmMotionStrength = 0f;
        cfg.StickFfb.Enabled = true;
        cfg.StickFfb.MasterGain = 0.55f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        var synth = new StickFfbSynthesizer();
        engine.EngageOutput();

        var flying = new TelemetryFrame
        {
            SourceMode = sourceMode,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            PitchDegrees = 16f,
            RollDegrees = 20f,
            LocalSurgeMs2 = 10f,
            Throttle = 0.80f,
            EngineRpm = 7200f,
            EngineMaxRpm = 10000f,
            WeaponsFiring = true
        };

        TelemetryFrame live = flying;
        StickFfbCommand liveFfb = StickFfbCommand.Zero;
        for (int i = 0; i < 60; i++)
        {
            live = engine.ProcessFrame(flying, Dt);
            liveFfb = synth.Synthesize(flying, live, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);
        }

        Assert.False(live.IsOutputGatedPaused);
        Assert.True(live.PitchDegrees > 10f);
        Assert.True(live.EngineRpm > 5000f);
        Assert.True(liveFfb.IsActive);

        // Engage Pause Sync: must smoothly ramp to flat and silence ButtKicker + Stick FFB in EVERY gate mode & TestSimulator
        engine.TogglePauseSync();
        Assert.True(engine.PauseSyncActive);

        var p1 = engine.ProcessFrame(flying, Dt);
        var p1Ffb = synth.Synthesize(flying, p1, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);
        Assert.True(p1.IsOutputGatedPaused);
        Assert.True(p1.IsSessionPaused);
        Assert.Contains("Pause Sync", p1.OutputGateStatus, StringComparison.OrdinalIgnoreCase);
        Assert.True(p1.PitchDegrees > 8f, "Pause Sync should ramp smoothly rather than snapping instantly.");
        Assert.True(p1.EngineRpm > 0f && p1.EngineRpm < live.EngineRpm, "Pause Sync should decay EngineRpm smoothly rather than snapping to 0 in 1 frame.");
        Assert.True((p1.SimHubEngineRpm ?? 0f) <= (live.SimHubEngineRpm ?? 0f),
            "Pause Sync must not raise SimHubEngineRpm.");
        Assert.True(p1Ffb.VisualIntensity < liveFfb.VisualIntensity,
            "Pause Sync must begin decaying Stick FFB smoothly without snapping to 0 in 1 frame.");

        TelemetryFrame parked = p1;
        StickFfbCommand lastFfb = p1Ffb;
        float prevSusp = p1.SuspVelFL;
        float prevRpm = p1.EngineRpm;
        float prevSimHubRpm = p1.SimHubEngineRpm ?? 0f;
        float prevFfbInt = p1Ffb.VisualIntensity;
        for (int i = 0; i < 150; i++)
        {
            parked = engine.ProcessFrame(flying, Dt);
            lastFfb = synth.Synthesize(flying, parked, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);
            Assert.True(parked.IsOutputGatedPaused);
            Assert.True(parked.SuspVelFL <= prevSusp + 0.0001f, "ButtKicker must decay monotonically toward 0.0 while paused.");
            Assert.True(parked.EngineRpm <= prevRpm + 0.01f, "EngineRpm must decay monotonically toward 0.0 while paused.");
            Assert.True((parked.SimHubEngineRpm ?? 0f) <= prevSimHubRpm + 0.01f, "SimHubEngineRpm must decay monotonically toward 0.0 while paused.");
            Assert.True(lastFfb.VisualIntensity <= prevFfbInt + 0.0001f, "Stick FFB must decay monotonically toward 0.0 while paused.");
            prevSusp = parked.SuspVelFL;
            prevRpm = parked.EngineRpm;
            prevSimHubRpm = parked.SimHubEngineRpm ?? 0f;
            prevFfbInt = lastFfb.VisualIntensity;
            if (i >= 30)
                Assert.False(lastFfb.IsActive, "Stick FFB must finish smooth release fade within ~300 ms.");
        }
        Assert.False(lastFfb.IsActive);
        Assert.Equal(0f, parked.EngineRpm, 5);
        Assert.Equal(0f, parked.SimHubEngineRpm ?? 0f, 5);
        Assert.Equal(0f, parked.SuspVelFL, 5);
        Assert.Equal(0f, parked.SuspVelRL, 5);

        Assert.InRange(MathF.Abs(parked.PitchDegrees), 0f, 0.01f);
        Assert.InRange(MathF.Abs(parked.RollDegrees), 0f, 0.01f);
        Assert.InRange(MathF.Abs(parked.SurgeG), 0f, 0.01f);

        // Release Pause Sync -> smoothly resumes streaming
        engine.TogglePauseSync();
        Assert.False(engine.PauseSyncActive);

        TelemetryFrame resumed = parked;
        StickFfbCommand resumedFfb = StickFfbCommand.Zero;
        for (int i = 0; i < 60; i++)
        {
            resumed = engine.ProcessFrame(flying, Dt);
            resumedFfb = synth.Synthesize(flying, resumed, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);
        }

        Assert.False(resumed.IsOutputGatedPaused);
        Assert.True(resumed.PitchDegrees > 10f);
        Assert.True(resumed.EngineRpm > 5000f);
        Assert.True(resumedFfb.IsActive);
    }

    [Fact]
    public void ManualHotkey_StartsFlatInMenus_TogglesOnSmoothly_TogglesOffToFlat_AndAutoDisarmsOnFocusLoss()
    {
        bool focused = true;
        bool hotkeyDown = false;
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.ManualHotkey;
        cfg.Tuning.MotionHotkeyRequiresGameFocus = true;
        cfg.Tuning.MotionToggleKeyVk = MotionTuningSettings.DefaultMotionToggleKeyVk; // F10
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.40f;
        cfg.Tuning.MaxAngleSlewDegPerSec = 100f; // Max 1.0 deg per 10ms frame
        cfg.Tuning.MaxAccelSlewGPerSec = 8.0f;   // Max 0.08 G per 10ms frame
        cfg.Tuning.EngineRpmMotionStrength = 0f; // Isolate pure tilt/surge ramp checks cleanly
        cfg.Tuning.WeaponRecoilMotionStrength = 0f;
        cfg.StickFfb.Enabled = true;
        cfg.StickFfb.MasterGain = 0.60f;

        using var engine = new TelemetryEngine(
            cfg,
            isGameFocused: () => focused,
            isMotionToggleHotkeyPressed: () => hotkeyDown);
        var synth = new StickFfbSynthesizer();
        engine.EngageOutput();

        var flying = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            PitchDegrees = 18f,
            RollDegrees = 22f,
            LocalSurgeMs2 = 12f,
            Throttle = 0.85f,
            EngineRpm = 7600f,
            EngineMaxRpm = 10000f,
            WeaponsFiring = true
        };

        // 1. Starts flat & silent even though game is focused and live inputs are arriving (Menu Safe!)
        TelemetryFrame menuFrame = flying;
        StickFfbCommand menuFfb = StickFfbCommand.Zero;
        for (int i = 0; i < 40; i++)
        {
            menuFrame = engine.ProcessFrame(flying, Dt);
            menuFfb = synth.Synthesize(flying, menuFrame, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);
        }

        Assert.False(engine.ManualMotionActive);
        Assert.True(menuFrame.IsOutputGatedPaused);
        Assert.True(menuFrame.IsSessionPaused);
        Assert.Contains("Paused", menuFrame.OutputGateStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0f, menuFrame.PitchDegrees, 4);
        Assert.Equal(0f, menuFrame.RollDegrees, 4);
        Assert.Equal(0f, menuFrame.SurgeG, 4);
        Assert.Equal(0f, menuFrame.SuspVelFL, 5);
        Assert.Equal(0f, menuFrame.EngineRpm, 5);
        Assert.False(menuFfb.IsActive);

        // 2. Press hotkey (rising edge at t = 1.0s) -> activates motion; holding key must NOT re-toggle
        hotkeyDown = true;
        engine.PollMotionToggleHotkey(1.00);
        Assert.True(engine.ManualMotionActive);
        engine.PollMotionToggleHotkey(1.05); // still held
        Assert.True(engine.ManualMotionActive);
        engine.PollMotionToggleHotkey(1.50); // still held past debounce
        Assert.True(engine.ManualMotionActive);

        // Rapid bounce (< 0.25s after toggle at t = 1.00) -> MUST NOT toggle off
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(1.10);
        hotkeyDown = true;
        engine.PollMotionToggleHotkey(1.18); // 180ms < 250ms debounce
        Assert.True(engine.ManualMotionActive);
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(1.22);

        // Frame 1 after activation must Soft-Start gently (no step jump!)
        TelemetryFrame firstActive = engine.ProcessFrame(flying, Dt);
        Assert.False(firstActive.IsOutputGatedPaused);
        Assert.False(firstActive.IsSessionPaused);
        Assert.True(MathF.Abs(firstActive.PitchDegrees) < 1.2f,
            $"Hotkey activation must Soft-Start smoothly from 0, got {firstActive.PitchDegrees:F2} deg on frame 1.");

        TelemetryFrame activeFrame = firstActive;
        StickFfbCommand activeFfb = StickFfbCommand.Zero;
        float activePeakSusp = 0f;
        for (int i = 0; i < 100; i++)
        {
            activeFrame = engine.ProcessFrame(flying, Dt);
            activeFfb = synth.Synthesize(flying, activeFrame, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);
            activePeakSusp = System.Math.Max(activePeakSusp, activeFrame.SuspVelFL);
        }

        Assert.False(activeFrame.IsOutputGatedPaused);
        Assert.Contains("Active", activeFrame.OutputGateStatus, StringComparison.OrdinalIgnoreCase);
        Assert.True(activeFrame.PitchDegrees > 12f);
        Assert.True(activeFrame.RollDegrees > 14f);
        Assert.True(activeFrame.SurgeG > 0.8f);
        Assert.True(activePeakSusp > 0.3f);
        Assert.True(activeFrame.EngineRpm > 5500f);
        Assert.True(activeFfb.IsActive);

        // 3. Second rising edge at t = 2.0s (>= 250ms debounce) -> toggles OFF and smoothly parks flat
        hotkeyDown = true;
        engine.PollMotionToggleHotkey(2.00);
        Assert.False(engine.ManualMotionActive);
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(2.05);

        TelemetryFrame prev = activeFrame;
        TelemetryFrame p1 = engine.ProcessFrame(flying, Dt);
        StickFfbCommand p1Ffb = synth.Synthesize(flying, p1, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);
        Assert.True(p1.IsOutputGatedPaused);
        Assert.True(p1.IsSessionPaused);
        Assert.True(p1.PitchDegrees > activeFrame.PitchDegrees * 0.7f,
            $"Hotkey pause snapped pitch instead of ramping smoothly ({activeFrame.PitchDegrees:F2} -> {p1.PitchDegrees:F2}).");
        Assert.True(p1Ffb.VisualIntensity < activeFfb.VisualIntensity,
            "Hotkey pause must begin decaying Stick FFB smoothly.");

        float maxPitchStep = MathF.Abs(p1.PitchDegrees - prev.PitchDegrees);
        float maxSurgeStep = MathF.Abs(p1.SurgeG - prev.SurgeG);
        prev = p1;

        TelemetryFrame parked = p1;
        StickFfbCommand lastFfb = p1Ffb;
        for (int i = 0; i < 160; i++)
        {
            parked = engine.ProcessFrame(flying, Dt);
            lastFfb = synth.Synthesize(flying, parked, cfg.StickFfb, false, Dt, 1.0f, motionEnabled: true);
            maxPitchStep = System.Math.Max(maxPitchStep, MathF.Abs(parked.PitchDegrees - prev.PitchDegrees));
            maxSurgeStep = System.Math.Max(maxSurgeStep, MathF.Abs(parked.SurgeG - prev.SurgeG));
            prev = parked;
        }

        Assert.True(maxPitchStep <= cfg.Tuning.MaxAngleSlewDegPerSec * Dt + 0.05f,
            $"Pitch step exceeded slew cap on hotkey pause: {maxPitchStep:F3} deg/frame");
        Assert.True(maxSurgeStep <= cfg.Tuning.MaxAccelSlewGPerSec * Dt + 0.02f,
            $"Surge step exceeded slew cap on hotkey pause: {maxSurgeStep:F4} G/frame");
        Assert.InRange(MathF.Abs(parked.PitchDegrees), 0f, 0.01f);
        Assert.InRange(MathF.Abs(parked.RollDegrees), 0f, 0.01f);
        Assert.InRange(MathF.Abs(parked.SurgeG), 0f, 0.01f);
        Assert.Equal(0f, parked.SuspVelFL, 5);
        Assert.Equal(0f, parked.EngineRpm, 5);
        Assert.False(lastFfb.IsActive);

        // 4. Re-activate via hotkey, ramp up, then simulate Alt+Tab focus loss -> MUST auto-disarm!
        hotkeyDown = true;
        engine.PollMotionToggleHotkey(3.00);
        Assert.True(engine.ManualMotionActive);
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(3.05);

        for (int i = 0; i < 80; i++)
            activeFrame = engine.ProcessFrame(flying, Dt);
        Assert.True(activeFrame.PitchDegrees > 10f);

        focused = false;
        TelemetryFrame lostFocus = engine.ProcessFrame(flying, Dt);
        Assert.False(engine.ManualMotionActive); // Auto-disarmed on Alt+Tab!
        Assert.True(lostFocus.IsOutputGatedPaused);
        Assert.Contains("Not Focused", lostFocus.OutputGateStatus, StringComparison.OrdinalIgnoreCase);

        for (int i = 0; i < 160; i++)
            parked = engine.ProcessFrame(flying, Dt);
        Assert.InRange(MathF.Abs(parked.PitchDegrees), 0f, 0.01f);

        // Returning focus without pressing hotkey MUST remain safely flat (menu-safe!)
        focused = true;
        for (int i = 0; i < 40; i++)
            parked = engine.ProcessFrame(flying, Dt);
        Assert.False(engine.ManualMotionActive);
        Assert.True(parked.IsOutputGatedPaused);
        Assert.InRange(MathF.Abs(parked.PitchDegrees), 0f, 0.01f);
    }

    [Fact]
    public void ManualHotkey_RespectsEStop_Standby_StoppingToFlat_FocusOffMode_AndConfigSanitizer()
    {
        bool focused = true;
        bool hotkeyDown = false;
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.ManualHotkey;
        cfg.Tuning.MotionHotkeyRequiresGameFocus = true;
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.10f;

        using var engine = new TelemetryEngine(
            cfg,
            isGameFocused: () => focused,
            isMotionToggleHotkeyPressed: () => hotkeyDown);

        // 1. In Standby: hotkey MUST NEVER arm motion
        Assert.Equal(TelemetryOutputState.Standby, engine.OutputState);
        hotkeyDown = true;
        engine.PollMotionToggleHotkey(1.00);
        Assert.False(engine.ManualMotionActive);
        engine.SetManualMotionActive(true);
        Assert.False(engine.ManualMotionActive);
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(1.05);

        // 2. Engage -> arm -> TriggerEmergencyPark (ISO 13850): MUST disarm immediately & refuse re-arm while E-Stop latched
        engine.EngageOutput();
        Assert.False(engine.ManualMotionActive);

        hotkeyDown = true;
        engine.PollMotionToggleHotkey(2.00);
        Assert.True(engine.ManualMotionActive);
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(2.05);

        engine.TriggerEmergencyPark();
        Assert.True(engine.IsEmergencyParked);
        Assert.False(engine.ManualMotionActive);

        hotkeyDown = true;
        engine.PollMotionToggleHotkey(3.00); // MUST NOT clear E-Stop or arm motion
        Assert.True(engine.IsEmergencyParked);
        Assert.False(engine.ManualMotionActive);
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(3.05);

        engine.ClearEmergencyPark();
        Assert.False(engine.IsEmergencyParked);
        Assert.False(engine.ManualMotionActive); // Still disarmed after clearing E-Stop

        // Finish leveling from StoppingToFlat -> Standby (ISO 13850 refuses EngageOutput until flat & Standby!)
        var flatFrame = new TelemetryFrame { SourceMode = TelemetrySourceMode.ControllerPhysics, IsSessionRunning = true, IsDataValid = true };
        for (int i = 0; i < 80 && engine.OutputState != TelemetryOutputState.Standby; i++)
            engine.ProcessFrame(flatFrame, Dt);
        Assert.Equal(TelemetryOutputState.Standby, engine.OutputState);

        // 3. During StoppingToFlat: hotkey MUST NOT arm motion
        engine.EngageOutput();
        Assert.Equal(TelemetryOutputState.Transmitting, engine.OutputState);
        hotkeyDown = true;
        engine.PollMotionToggleHotkey(4.00);
        Assert.True(engine.ManualMotionActive);
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(4.05);

        engine.BeginStopToFlat();
        Assert.Equal(TelemetryOutputState.StoppingToFlat, engine.OutputState);
        Assert.False(engine.ManualMotionActive);

        hotkeyDown = true;
        engine.PollMotionToggleHotkey(5.00);
        Assert.False(engine.ManualMotionActive);
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(5.05);

        // Finish StoppingToFlat -> Standby before engaging for focus guard test
        for (int i = 0; i < 80 && engine.OutputState != TelemetryOutputState.Standby; i++)
            engine.ProcessFrame(flatFrame, Dt);
        Assert.Equal(TelemetryOutputState.Standby, engine.OutputState);

        // 4. Focus guard on vs off
        engine.EngageOutput();
        Assert.Equal(TelemetryOutputState.Transmitting, engine.OutputState);
        focused = false;
        cfg.Tuning.MotionHotkeyRequiresGameFocus = true;
        hotkeyDown = true;
        engine.PollMotionToggleHotkey(6.00); // Ignored while unfocused when RequireGameFocus == true
        Assert.False(engine.ManualMotionActive);
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(6.05);

        cfg.Tuning.MotionHotkeyRequiresGameFocus = false;
        hotkeyDown = true;
        engine.PollMotionToggleHotkey(7.00); // Allowed while unfocused when RequireGameFocus == false
        Assert.True(engine.ManualMotionActive);
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(7.05);

        var flying = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            PitchDegrees = 16f,
            RollDegrees = 18f,
            Throttle = 0.7f,
            EngineRpm = 6000f,
            EngineMaxRpm = 10000f
        };
        TelemetryFrame liveUnfocused = flying;
        for (int i = 0; i < 60; i++)
            liveUnfocused = engine.ProcessFrame(flying, Dt);
        Assert.False(liveUnfocused.IsOutputGatedPaused);
        Assert.True(liveUnfocused.PitchDegrees > 8f);

        // 5. Config safety sanitizer (F12 forbidden) + per-game profile persistence + JSON round-trip
        var configCheck = new AppConfig();
        configCheck.ActiveGameId = "rebel_galaxy_outlaw";
        configCheck.Tuning.OutputGateMode = TelemetryOutputGateMode.ManualHotkey;
        configCheck.Tuning.MotionToggleKeyVk = 0x7B; // Forbidden F12 E-Stop key!
        configCheck.Tuning.MotionHotkeyRequiresGameFocus = false;
        configCheck.SanitizeSafetyBounds();
        Assert.Equal(MotionTuningSettings.DefaultMotionToggleKeyVk, configCheck.Tuning.MotionToggleKeyVk);

        // Bind a custom HOTAS button on RGO, switch to OutRun (first visit), customize OutRun differently, switch back -> preserved per game!
        configCheck.Tuning.MotionToggleKeyVk = 0;
        configCheck.Tuning.MotionToggleButton = 14;
        configCheck.Tuning.MotionToggleDeviceId = "guid-vkb-stecs";
        configCheck.Tuning.MotionToggleDeviceName = "VKB STECS";
        Assert.False(configCheck.SwitchGameTuningProfile("rebel_galaxy_outlaw", "mame_outrun"));

        configCheck.Tuning.OutputGateMode = TelemetryOutputGateMode.GameFocusedAndPlaying;
        configCheck.Tuning.MotionToggleButton = 0;
        configCheck.Tuning.MotionToggleDeviceId = string.Empty;
        configCheck.Tuning.MotionToggleDeviceName = string.Empty;
        configCheck.Tuning.MotionToggleKeyVk = 0x78; // F9
        configCheck.Tuning.MotionHotkeyRequiresGameFocus = true;

        Assert.True(configCheck.SwitchGameTuningProfile("mame_outrun", "rebel_galaxy_outlaw"));
        Assert.Equal(TelemetryOutputGateMode.ManualHotkey, configCheck.Tuning.OutputGateMode);
        Assert.Equal(14, configCheck.Tuning.MotionToggleButton);
        Assert.Equal("VKB STECS", configCheck.Tuning.MotionToggleDeviceName);
        Assert.False(configCheck.Tuning.MotionHotkeyRequiresGameFocus);

        string json = System.Text.Json.JsonSerializer.Serialize(configCheck);
        var roundTripped = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(json);
        Assert.NotNull(roundTripped);
        roundTripped!.SanitizeSafetyBounds();
        Assert.Equal(TelemetryOutputGateMode.ManualHotkey, roundTripped.Tuning.OutputGateMode);
        Assert.Equal(14, roundTripped.Tuning.MotionToggleButton);
        Assert.Equal("guid-vkb-stecs", roundTripped.Tuning.MotionToggleDeviceId);
        Assert.Equal("VKB STECS", roundTripped.Tuning.MotionToggleDeviceName);
        Assert.True(roundTripped.PerGameTuningProfiles.TryGetValue("mame_outrun", out var outrunTuning));
        Assert.Equal(TelemetryOutputGateMode.GameFocusedAndPlaying, outrunTuning!.Tuning.OutputGateMode);
        Assert.Equal(0x78, outrunTuning.Tuning.MotionToggleKeyVk);
    }

    [Fact]
    public void ManualHotkey_EmitsToggledEvent_AndSuppressesAudioImpactDuringVoiceCue()
    {
        bool focused = true;
        bool hotkeyDown = false;
        var cfg = new AppConfig();
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.ManualHotkey;
        cfg.Tuning.MotionHotkeyVoiceEnabled = true;
        cfg.Tuning.MotionHotkeyVoiceVolume = 0.85f;
        cfg.Impact.Enabled = true;
        cfg.Impact.Mode = ImpactDetectionMode.AudioOnly;
        cfg.Impact.AudioSensitivity = 0.90f;
        cfg.Impact.RequireGameFocus = true;

        using var engine = new TelemetryEngine(
            cfg,
            isGameFocused: () => focused,
            isMotionToggleHotkeyPressed: () => hotkeyDown);

        var announced = new List<bool>();
        engine.ManualMotionToggled += activated => announced.Add(activated);

        var flying = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            PitchDegrees = 10f,
            RollDegrees = 8f,
            Throttle = 0.6f,
            EngineRpm = 5500f,
            EngineMaxRpm = 10000f
        };

        // Engaging into Menu-Safe standby must NOT speak
        engine.EngageOutput();
        Assert.Empty(announced);

        // Prime focus state cleanly (past 400ms focus-change blank window)
        for (int i = 0; i < 60; i++)
            engine.ProcessFrame(flying, Dt);

        // 1. Hotkey engages motion -> emits true ("Motion Activated") and suppresses audio impact for 2.2s
        hotkeyDown = true;
        engine.PollMotionToggleHotkey(1.00);
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(1.05);
        Assert.Equal(new[] { true }, announced);

        // Feed a loud synthetic vocal-band + sub-bass transient simulating WASAPI loopback hearing our voice cue
        const int sr = 48000;
        var loudVoiceBurst = new float[sr / 10 * 2]; // 100 ms stereo
        for (int i = 0; i < loudVoiceBurst.Length / 2; i++)
        {
            float t = i / (float)sr;
            float s = 0.75f * MathF.Sin(2f * MathF.PI * 520f * t) + 0.55f * MathF.Sin(2f * MathF.PI * 95f * t);
            loudVoiceBurst[i * 2] = s;
            loudVoiceBurst[i * 2 + 1] = s;
        }
        engine.ImpactDetector.Audio.ProcessPcmSamples(loudVoiceBurst, 2, sr);
        engine.ProcessFrame(flying, Dt);

        // MUST NOT false-trigger an incoming hit while voice cue suppression is active!
        Assert.Equal(0, engine.LatestImpactState.TotalHitsDetected);
        Assert.True(engine.LatestImpactState.IsSelfFireSuppressed);

        // 2. Advance past the 2.2 s voice cue suppression window -> real incoming audio hits detect normally again!
        for (int i = 0; i < 240; i++)
            engine.ProcessFrame(flying, Dt);
        engine.ImpactDetector.Audio.ProcessPcmSamples(loudVoiceBurst, 2, sr);
        engine.ProcessFrame(flying, Dt);
        Assert.True(engine.LatestImpactState.TotalHitsDetected >= 1,
            "Audio impact detection must resume normally after the 2.2 s voice cue suppression expires.");

        // 3. Hotkey disengages motion -> emits false ("Motion Deactivated")
        hotkeyDown = true;
        engine.PollMotionToggleHotkey(4.00);
        hotkeyDown = false;
        engine.PollMotionToggleHotkey(4.05);
        Assert.Equal(new[] { true, false }, announced);

        // 4. Silent safety resets (E-STOP / BeginStopToFlat) must NOT emit spurious hotkey voice events
        engine.TriggerEmergencyPark();
        engine.ClearEmergencyPark();
        Assert.Equal(new[] { true, false }, announced);

        // 5. Voice volume sanitizer & CopyFrom round-trip
        var voiceCfg = new AppConfig();
        voiceCfg.Tuning.MotionHotkeyVoiceEnabled = false;
        voiceCfg.Tuning.MotionHotkeyVoiceVolume = float.NaN;
        voiceCfg.SanitizeSafetyBounds();
        Assert.Equal(0.85f, voiceCfg.Tuning.MotionHotkeyVoiceVolume, 3);

        voiceCfg.Tuning.MotionHotkeyVoiceVolume = 3.5f;
        voiceCfg.SanitizeSafetyBounds();
        Assert.Equal(1.00f, voiceCfg.Tuning.MotionHotkeyVoiceVolume, 3);

        voiceCfg.Tuning.MotionHotkeyVoiceVolume = 0.01f;
        voiceCfg.SanitizeSafetyBounds();
        Assert.Equal(0.10f, voiceCfg.Tuning.MotionHotkeyVoiceVolume, 3);

        var cloned = voiceCfg.Tuning.Clone();
        Assert.False(cloned.MotionHotkeyVoiceEnabled);
        Assert.Equal(0.10f, cloned.MotionHotkeyVoiceVolume, 3);
    }
}

