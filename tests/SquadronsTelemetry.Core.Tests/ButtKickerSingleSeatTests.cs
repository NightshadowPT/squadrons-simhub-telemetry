using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Models;
using Xunit;

namespace SquadronsTelemetry.Core.Tests;

/// <summary>
/// Gate 2 Quality Control — Category 1:
/// Single Under-Seat ButtKicker invariants (exact mono symmetry, transient priority soft-ducking,
/// smooth soft-knee headroom ceiling, genuine AC waves below 25 Hz Nyquist, and MultiCorner directional preservation).
/// </summary>
public sealed class ButtKickerSingleSeatTests
{
    private const float Dt = 0.01f; // 100 Hz

    [Fact]
    public void DefaultLayoutMode_IsSingleUnderSeat()
    {
        Assert.Equal(ButtKickerLayoutMode.SingleUnderSeat, new MotionTuningSettings().ButtKickerLayout);
        Assert.Equal(ButtKickerLayoutMode.SingleUnderSeat, new AppConfig().Tuning.ButtKickerLayout);
    }

    [Theory]
    [InlineData("EngineRpm")]
    [InlineData("GunRecoil")]
    [InlineData("Missile")]
    [InlineData("BoostKick")]
    [InlineData("BoostSustain")]
    [InlineData("DriftHighG")]
    [InlineData("HitImpact")]
    [InlineData("RacingRoad")]
    [InlineData("RacingSkid")]
    [InlineData("RacingOffRoad")]
    public void SingleUnderSeat_EveryButtKickerEffect_ProducesExactSymmetricMonoOutput(string effectName)
    {
        var cfg = CreateCleanSingleSeatConfig();
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        bool isRacing = effectName.StartsWith("Racing", StringComparison.Ordinal);
        var idle = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = isRacing ? GameGenre.ArcadeRacing : GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0f,
            EngineRpm = 0f,
            EngineMaxRpm = 10000f
        };

        // Settle soft-start fade to 100%
        for (int i = 0; i < 20; i++)
            engine.ProcessFrame(idle, Dt);

        ActiveOutputEffects expectedFlag;
        TelemetryFrame activeInput;
        int settleFrames = 0;
        int measureFrames = 60;

        switch (effectName)
        {
            case "EngineRpm":
                expectedFlag = ActiveOutputEffects.ButtKickerEngineRpm;
                activeInput = idle with { Throttle = 0.75f, EngineRpm = 6800f };
                settleFrames = 40;
                break;
            case "GunRecoil":
                expectedFlag = ActiveOutputEffects.ButtKickerGunShaker;
                activeInput = idle with { WeaponsFiring = true };
                break;
            case "Missile":
                expectedFlag = ActiveOutputEffects.ButtKickerMissileShaker;
                activeInput = idle with { MissileFired = true };
                break;
            case "BoostKick":
                expectedFlag = ActiveOutputEffects.ButtKickerBoostShaker;
                activeInput = idle with { BoostActive = true };
                measureFrames = 12; // Phase 1 kick window (0.00s..0.15s)
                break;
            case "BoostSustain":
                expectedFlag = ActiveOutputEffects.ButtKickerBoostSustain;
                activeInput = idle with { BoostActive = true };
                settleFrames = 30; // Past 0.18s handoff into pure Phase 2 sustain
                break;
            case "DriftHighG":
                expectedFlag = ActiveOutputEffects.ButtKickerDriftSkid;
                activeInput = idle with { DriftActive = true, OffRoadIntensity = 0.55f };
                break;
            case "HitImpact":
                expectedFlag = ActiveOutputEffects.ButtKickerHitImpact;
                activeInput = idle;
                engine.ImpactDetector.TriggerTestHitImpact();
                measureFrames = 30;
                break;
            case "RacingRoad":
                expectedFlag = ActiveOutputEffects.ButtKickerRoadRumble;
                activeInput = idle with { SpeedKmh = 210f };
                break;
            case "RacingSkid":
                expectedFlag = ActiveOutputEffects.ButtKickerDriftSkid;
                activeInput = idle with { SkidIntensity = 0.85f, SpeedKmh = 0f };
                break;
            case "RacingOffRoad":
                expectedFlag = ActiveOutputEffects.ButtKickerOffRoadCrash;
                activeInput = idle with { OffRoadIntensity = 0.80f, CrashImpact = 0.50f, SpeedKmh = 0f };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(effectName));
        }

        for (int i = 0; i < settleFrames; i++)
        {
            var s = engine.ProcessFrame(activeInput, Dt);
            AssertExactMonoSymmetry(s, effectName);
        }

        float peak = 0f;
        bool sawFlag = false;
        for (int i = 0; i < measureFrames; i++)
        {
            var p = engine.ProcessFrame(activeInput, Dt);
            AssertExactMonoSymmetry(p, effectName);
            peak = System.Math.Max(peak, p.SuspVelFL);
            if (p.ActiveEffects.HasFlag(expectedFlag))
                sawFlag = true;
        }

        Assert.True(sawFlag, $"Expected {expectedFlag} active flag for {effectName}.");
        Assert.True(peak > 0.15f, $"Expected clear mono ButtKicker output (>0.15) for {effectName}, got {peak:F4}.");
    }

    [Fact]
    public void SingleUnderSeat_TransientPrioritySoftDucking_AndSoftKneeHeadroomCeiling()
    {
        // Part 1: Verify smooth soft-knee headroom ceiling (<= 2.85, asymptotic 2.80) even with ALL sliders stacked at 2.00x
        {
            var cfg = CreateCleanSingleSeatConfig();
            cfg.Tuning.HapticsStrength = 1.5f;
            cfg.Tuning.EngineRpmIntensity = 2.0f;
            cfg.Tuning.BoostShakerIntensity = 2.0f;
            cfg.Tuning.BoostSustainShakerIntensity = 2.0f;
            cfg.Tuning.WeaponShakerIntensity = 2.0f;
            cfg.Tuning.MissileShakerIntensity = 2.0f;
            cfg.Impact.ButtKickerHitStrength = 2.0f;

            using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
            engine.EngageOutput();

            var stackedBg = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.ControllerPhysics,
                Genre = GameGenre.SpaceFlight,
                IsSessionRunning = true,
                IsDataValid = true,
                Throttle = 1.0f,
                EngineRpm = 9000f,
                EngineMaxRpm = 10000f,
                BoostActive = true
            };

            // Warm into Engine RPM + Afterburner Sustain
            for (int i = 0; i < 60; i++)
                engine.ProcessFrame(stackedBg, Dt);

            // Fire Gun + Missile + Hit Impact simultaneously on top of maxed background
            engine.ImpactDetector.TriggerTestHitImpact();
            var extreme = stackedBg with { WeaponsFiring = true, MissileFired = true };
            float maxSeen = 0f;
            for (int i = 0; i < 50; i++)
            {
                var p = engine.ProcessFrame(extreme, Dt);
                AssertExactMonoSymmetry(p, "ExtremeStacked");
                Assert.True(float.IsFinite(p.SuspVelFL));
                Assert.True(p.SuspVelFL <= cfg.Tactile.MasterOutputCeiling + 0.001f, $"Normalized master ceiling exceeded: {p.SuspVelFL:F4} > {cfg.Tactile.MasterOutputCeiling:F2}");
                Assert.True(p.SuspVelFL <= 1.0f, $"Normalized [0.0, 1.0] bound exceeded: {p.SuspVelFL:F4}");
                maxSeen = System.Math.Max(maxSeen, p.SuspVelFL);
            }

            Assert.True(maxSeen > cfg.Tactile.SoftLimiterKnee, $"Expected stacked 2.0x mix to enter soft-knee region (>{cfg.Tactile.SoftLimiterKnee:F2}), got {maxSeen:F3}");
        }

        // Part 2: Verify clear transient punch above active Engine RPM + Afterburner Sustain for Gun, Missile, and Hit
        foreach (string transient in new[] { "Gun", "Missile", "Hit" })
        {
            var cfg = CreateCleanSingleSeatConfig();
            cfg.Tuning.HapticsStrength = 0.75f;
            cfg.Tuning.EngineRpmIntensity = 0.80f;
            cfg.Tuning.BoostSustainShakerIntensity = 0.50f;
            cfg.Tuning.WeaponShakerIntensity = 1.50f;
            cfg.Tuning.MissileShakerIntensity = 1.50f;
            cfg.Impact.ButtKickerHitStrength = 1.50f;

            using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
            engine.EngageOutput();

            var bgFrame = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.ControllerPhysics,
                Genre = GameGenre.SpaceFlight,
                IsSessionRunning = true,
                IsDataValid = true,
                Throttle = 0.70f,
                EngineRpm = 6200f,
                EngineMaxRpm = 10000f,
                BoostActive = true
            };

            // Settle into pure Engine RPM + Afterburner Sustain background
            for (int i = 0; i < 60; i++)
                engine.ProcessFrame(bgFrame, Dt);

            float bgPeak = 0f;
            for (int i = 0; i < 60; i++)
            {
                var p = engine.ProcessFrame(bgFrame, Dt);
                bgPeak = System.Math.Max(bgPeak, p.SuspVelFL);
            }

            TelemetryFrame transientInput = bgFrame;
            if (transient == "Gun")
                transientInput = bgFrame with { WeaponsFiring = true };
            else if (transient == "Missile")
                transientInput = bgFrame with { MissileFired = true };
            else
                engine.ImpactDetector.TriggerTestHitImpact();

            float transientPeak = 0f;
            for (int i = 0; i < 40; i++)
            {
                var p = engine.ProcessFrame(transientInput, Dt);
                AssertExactMonoSymmetry(p, $"Punch_{transient}");
                Assert.True(p.SuspVelFL <= 2.85f, $"Transient {transient} exceeded ceiling: {p.SuspVelFL:F3}");
                transientPeak = System.Math.Max(transientPeak, p.SuspVelFL);
            }

            Assert.True(transientPeak > bgPeak + 0.15f,
                $"Expected {transient} transient peak ({transientPeak:F3}) to punch clearly above Engine+Sustain background ({bgPeak:F3}).");
        }

        // Part 3: Directly verify transient-priority soft-ducking reduces background energy during transient activity
        //         (Compare silent inter-shot gap right after cannon shots: SingleUnderSeat ducks background by ~30-40%,
        //         while MultiCorner leaves background unducked!)
        {
            var bgFrame = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.ControllerPhysics,
                Genre = GameGenre.SpaceFlight,
                IsSessionRunning = true,
                IsDataValid = true,
                Throttle = 0.85f,
                EngineRpm = 7800f,
                EngineMaxRpm = 10000f,
                BoostActive = true
            };

            var cfgBase = CreateCleanSingleSeatConfig();
            cfgBase.Tuning.HapticsStrength = 0.60f;
            cfgBase.Tuning.EngineRpmIntensity = 1.0f;
            cfgBase.Tuning.BoostSustainShakerIntensity = 0.60f;
            cfgBase.Tuning.WeaponShakerIntensity = 1.0f;
            using var engNoGun = new TelemetryEngine(cfgBase, isGameFocused: () => true);
            engNoGun.EngageOutput();

            var cfgDuck = CreateCleanSingleSeatConfig();
            cfgDuck.Tuning.HapticsStrength = 0.60f;
            cfgDuck.Tuning.EngineRpmIntensity = 1.0f;
            cfgDuck.Tuning.BoostSustainShakerIntensity = 0.60f;
            cfgDuck.Tuning.WeaponShakerIntensity = 1.0f;
            using var engWithGun = new TelemetryEngine(cfgDuck, isGameFocused: () => true);
            engWithGun.EngageOutput();

            // Settle both engines identically in lockstep so wave phases are identical!
            for (int i = 0; i < 70; i++)
            {
                engNoGun.ProcessFrame(bgFrame, Dt);
                engWithGun.ProcessFrame(bgFrame, Dt);
            }

            // Now fire a single damped gun shot on engWithGun and measure immediately after its exponential tail
            // settles (while soft-ducking is still releasing at 8/s!) so background Engine + Boost Sustain is cleanly ducked.
            float unduckedGapSum = 0f;
            float duckedGapSum = 0f;
            int gapSamples = 0;
            var firing = bgFrame with { WeaponsFiring = true };

            for (int i = 0; i < 60; i++) // 4 damped 150 ms shot cycles
            {
                bool fireFrame = (i % 15) == 0;
                var pBase = engNoGun.ProcessFrame(bgFrame, Dt);
                var pGun = engWithGun.ProcessFrame(fireFrame ? firing : bgFrame, Dt);

                // Look specifically at the quiet tail of each 15-frame (150 ms) shot cycle (indices 13..14)
                if (i >= 15 && (i % 15) is >= 13 and <= 14)
                {
                    unduckedGapSum += pBase.SuspVelFL;
                    duckedGapSum += pGun.SuspVelFL;
                    gapSamples++;
                }
            }

            Assert.True(gapSamples >= 6);
            float ratio = duckedGapSum / unduckedGapSum;
            Assert.True(ratio < 0.96f,
                $"Expected SingleUnderSeat transient soft-ducking to reduce background during inter-shot tail (<0.96x), got {ratio:F3}x (ducked={duckedGapSum:F3}, base={unduckedGapSum:F3}).");
        }
    }

    [Theory]
    [InlineData("EngineRpm")]
    [InlineData("AfterburnerSustain")]
    [InlineData("DriftHighG")]
    [InlineData("RacingRoad")]
    [InlineData("RacingSkid")]
    public void ContinuousButtKickerEffects_AreGenuineAcOscillatingWavesBelowNyquist(string effectName)
    {
        var cfg = CreateCleanSingleSeatConfig();
        cfg.Tuning.HapticsStrength = 0.80f;
        cfg.Tuning.EngineRpmIntensity = 1.0f;
        cfg.Tuning.BoostSustainShakerIntensity = 0.80f;
        cfg.Tuning.DriftBuffetShakerIntensity = 1.0f;
        cfg.Tuning.RoadRumbleStrength = 1.0f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        bool isRacing = effectName.StartsWith("Racing", StringComparison.Ordinal);
        var idle = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = isRacing ? GameGenre.ArcadeRacing : GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0f,
            EngineRpm = 0f,
            EngineMaxRpm = 10000f
        };

        for (int i = 0; i < 20; i++)
            engine.ProcessFrame(idle, Dt);

        TelemetryFrame input = effectName switch
        {
            "EngineRpm" => idle with { Throttle = 0.70f, EngineRpm = 6200f },
            "AfterburnerSustain" => idle with { BoostActive = true },
            "DriftHighG" => idle with { DriftActive = true },
            "RacingRoad" => idle with { SpeedKmh = 200f },
            "RacingSkid" => idle with { SkidIntensity = 0.85f, SpeedKmh = 0f },
            _ => throw new ArgumentOutOfRangeException(nameof(effectName))
        };

        // Settle transient ramps / handoffs
        for (int i = 0; i < 50; i++)
            engine.ProcessFrame(input, Dt);

        const int sampleCount = 150; // 1.50s at 100 Hz
        float[] samples = new float[sampleCount];
        float minVal = float.MaxValue;
        float maxVal = float.MinValue;

        for (int i = 0; i < sampleCount; i++)
        {
            var p = engine.ProcessFrame(input, Dt);
            AssertExactMonoSymmetry(p, $"AC_{effectName}");
            float v = p.SuspVelFL;
            samples[i] = v;
            if (v < minVal) minVal = v;
            if (v > maxVal) maxVal = v;
        }

        Assert.True(maxVal > 0.15f, $"Expected non-trivial peak for {effectName}, got {maxVal:F4}");

        // Genuine AC oscillating wave invariant: peak-to-trough swing > 50% of peak (zero flat DC!)
        float swing = maxVal - minVal;
        Assert.True(swing > maxVal * 0.50f,
            $"Expected {effectName} to be a genuine AC wave (swing > 50% of peak), got min={minVal:F4}, max={maxVal:F4}, swing/max={swing / maxVal:P1}");

        // Estimate fundamental frequency via upward crossings of the waveform midpoint
        float midpoint = 0.5f * (minVal + maxVal);
        int upwardCrossings = 0;
        for (int i = 1; i < sampleCount; i++)
        {
            if (samples[i - 1] < midpoint && samples[i] >= midpoint)
                upwardCrossings++;
        }

        float estimatedFreqHz = upwardCrossings / (sampleCount * Dt);
        Assert.True(estimatedFreqHz >= 5.0f && estimatedFreqHz < 25.0f,
            $"Expected {effectName} oscillation frequency in [5, 25) Hz (under SimHub 30 Hz Nyquist), got {estimatedFreqHz:F2} Hz ({upwardCrossings} cycles in 1.5s).");
    }

    [Fact]
    public void MultiCornerMode_PreservesDirectionalGunAlternationAndDirectionalHitBias()
    {
        var cfg = new AppConfig();
        cfg.Tuning.ButtKickerLayout = ButtKickerLayoutMode.MultiCorner;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.WeaponShakerIntensity = 1.0f;
        cfg.Impact.Enabled = true;
        cfg.Impact.Mode = ImpactDetectionMode.AudioOnly;
        cfg.Impact.RequireGameFocus = true;
        cfg.Impact.SuppressDuringSelfFire = false;
        cfg.Impact.AudioSensitivity = 0.85f;
        cfg.Impact.ButtKickerHitStrength = 1.0f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        var idle = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0f,
            EngineRpm = 0f
        };

        for (int i = 0; i < 20; i++)
            engine.ProcessFrame(idle, Dt);

        // 1. Directional L/R cannon alternation across shots
        bool sawLeftStronger = false;
        bool sawRightStronger = false;
        var firing = idle with { WeaponsFiring = true };
        for (int i = 0; i < 40; i++)
        {
            var p = engine.ProcessFrame(firing, Dt);
            if (p.SuspVelFL > p.SuspVelFR * 1.25f && p.SuspVelFL > 0.1f)
                sawLeftStronger = true;
            if (p.SuspVelFR > p.SuspVelFL * 1.25f && p.SuspVelFR > 0.1f)
                sawRightStronger = true;
        }
        Assert.True(sawLeftStronger, "Expected MultiCorner gun fire to produce left-biased shots (FL > FR).");
        Assert.True(sawRightStronger, "Expected MultiCorner gun fire to alternate to right-biased shots (FR > FL).");

        // Let gun settle
        for (int i = 0; i < 20; i++)
            engine.ProcessFrame(idle, Dt);

        // 2. Directional hit bias: left-side audio hit -> FL/RL punched harder than FR/RR
        InjectStereoAudioHit(engine, leftGain: 0.95f, rightGain: 0.15f);
        TelemetryFrame leftHit = idle;
        for (int i = 0; i < 4; i++)
            leftHit = engine.ProcessFrame(idle, Dt);

        Assert.True(leftHit.HitDirectionX > 0.25f, $"Expected +HitDirectionX for left hit, got {leftHit.HitDirectionX:F3}");
        Assert.True(leftHit.SuspVelFL > leftHit.SuspVelFR * 1.15f && leftHit.SuspVelRL > leftHit.SuspVelRR * 1.15f,
            $"Expected MultiCorner left-side hit bias (FL={leftHit.SuspVelFL:F3} > FR={leftHit.SuspVelFR:F3}, RL={leftHit.SuspVelRL:F3} > RR={leftHit.SuspVelRR:F3}).");

        // Wait out refractory & hit decay while streaming silent PCM (just like live WASAPI loopback)
        float[] silentPcm = new float[2048 * 2];
        for (int i = 0; i < 40; i++)
        {
            if (i % 4 == 0)
                engine.ImpactDetector.Audio.ProcessPcmSamples(silentPcm, 2, 48000);
            engine.ProcessFrame(idle, Dt);
        }

        // Right-side audio hit -> FR/RR punched harder than FL/RL
        InjectStereoAudioHit(engine, leftGain: 0.15f, rightGain: 0.95f);
        TelemetryFrame rightHit = idle;
        for (int i = 0; i < 4; i++)
            rightHit = engine.ProcessFrame(idle, Dt);

        Assert.True(rightHit.HitDirectionX < -0.25f, $"Expected -HitDirectionX for right hit, got {rightHit.HitDirectionX:F3}");
        Assert.True(rightHit.SuspVelFR > rightHit.SuspVelFL * 1.15f && rightHit.SuspVelRR > rightHit.SuspVelRL * 1.15f,
            $"Expected MultiCorner right-side hit bias (FR={rightHit.SuspVelFR:F3} > FL={rightHit.SuspVelFL:F3}, RR={rightHit.SuspVelRR:F3} > RL={rightHit.SuspVelRL:F3}).");
    }

    [Fact]
    public void SingleUnderSeat_RmsAntiStacking_PreventsContinuousAndKickSustainOverload()
    {
        // Racing: Engine RPM + Road Texture + Off-Road running simultaneously at nominal gains
        // must blend via RMS power-sum rather than stacking linearly into the 0.85 limiter ceiling!
        var cfg = CreateCleanSingleSeatConfig();
        cfg.Tuning.HapticsStrength = 0.85f;
        cfg.Tuning.EngineRpmIntensity = 0.65f;
        cfg.Tuning.RoadRumbleStrength = 0.60f;
        cfg.Tuning.OffRoadAndCrashShakerIntensity = 1.0f;

        using (var engine = new TelemetryEngine(cfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            var stackedRace = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameHybridRacing,
                Genre = GameGenre.ArcadeRacing,
                IsSessionRunning = true,
                IsDataValid = true,
                SpeedKmh = 260f,
                Throttle = 1.0f,
                EngineRpm = 8000f,
                EngineMaxRpm = 8500f,
                OffRoadIntensity = 1.0f
            };

            float maxPeak = 0f;
            for (int i = 0; i < 80; i++)
            {
                var p = engine.ProcessFrame(stackedRace, Dt);
                AssertExactMonoSymmetry(p, "RmsRaceStack");
                maxPeak = System.Math.Max(maxPeak, p.SuspVelFL);
            }

            // Linear sum would exceed 0.78+ and compress into the soft-limiter; RMS keeps crisp headroom below 0.65!
            Assert.True(maxPeak > 0.25f && maxPeak < 0.65f,
                $"Expected RMS-blended continuous racing stack to retain headroom (<0.65), got {maxPeak:F3}.");
        }

        // Flight: Pressing Afterburner at full throttle (Engine RPM + Boost Kick + Afterburner Sustain)
        // must crossfade cleanly without slamming into the 0.85 ceiling!
        var flightCfg = CreateCleanSingleSeatConfig();
        flightCfg.Tuning.HapticsStrength = 0.85f;
        flightCfg.Tuning.EngineRpmIntensity = 0.65f;
        flightCfg.Tuning.BoostShakerIntensity = 1.0f;
        flightCfg.Tuning.BoostSustainShakerIntensity = 0.75f;

        using (var engine = new TelemetryEngine(flightCfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            var cruise = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.ControllerPhysics,
                Genre = GameGenre.SpaceFlight,
                IsSessionRunning = true,
                IsDataValid = true,
                Throttle = 1.0f,
                EngineRpm = 9000f,
                EngineMaxRpm = 10000f
            };

            for (int i = 0; i < 40; i++)
                engine.ProcessFrame(cruise, Dt);

            float maxBoostPeak = 0f;
            var boosting = cruise with { BoostActive = true };
            for (int i = 0; i < 60; i++)
            {
                var p = engine.ProcessFrame(boosting, Dt);
                AssertExactMonoSymmetry(p, "RmsFlightBoostHandoff");
                maxBoostPeak = System.Math.Max(maxBoostPeak, p.SuspVelFL);
            }

            Assert.True(maxBoostPeak > 0.35f && maxBoostPeak < 0.72f,
                $"Expected clean Boost Kick->Sustain handoff below clipping wall (<0.72), got {maxBoostPeak:F3}.");
        }
    }

    [Fact]
    public void LegacyConfigUpgrade_PreservesDisabledButtKickerChannelToggles()
    {
        string legacyJson = """
        {
          "ConfigSchemaVersion": 4,
          "ActiveGameId": "rebel_galaxy_outlaw",
          "Tuning": {
            "ButtKickerLayout": 0,
            "EnableEngineRpmVibration": true,
            "EnableBoostGearKick": false,
            "EnableWeaponAbsHaptics": false,
            "EnableSuspensionHaptics": true,
            "EnableSpeedRoadRumble": false
          }
        }
        """;

        string path = Path.Combine(Path.GetTempPath(), $"mf_legacy_bk_{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, legacyJson);
            var loaded = AppConfig.Load(path);
            loaded.ApplyGlobalTactileHardwareToTuning();

            Assert.True(loaded.Tuning.EnableEngineRpmVibration);
            Assert.False(loaded.Tuning.EnableBoostGearKick);
            Assert.False(loaded.Tuning.EnableWeaponAbsHaptics);
            Assert.True(loaded.Tuning.EnableSuspensionHaptics);
            Assert.False(loaded.Tuning.EnableSpeedRoadRumble);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static AppConfig CreateCleanSingleSeatConfig()
    {
        var cfg = new AppConfig();
        cfg.Tuning.ButtKickerLayout = ButtKickerLayoutMode.SingleUnderSeat;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.MasterGain = 0.60f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.EnableEngineRpmVibration = true;
        cfg.Tuning.EnableSuspensionHaptics = true;
        cfg.Tuning.EnableWeaponAbsHaptics = true;
        cfg.Tuning.EnableSpeedRoadRumble = true;
        cfg.Tuning.EngineRpmIntensity = 1.0f;
        cfg.Tuning.WeaponShakerIntensity = 1.0f;
        cfg.Tuning.MissileShakerIntensity = 1.0f;
        cfg.Tuning.BoostShakerIntensity = 1.0f;
        cfg.Tuning.BoostSustainShakerIntensity = 1.0f;
        cfg.Tuning.DriftBuffetShakerIntensity = 1.0f;
        cfg.Tuning.OffRoadAndCrashShakerIntensity = 1.0f;
        cfg.Tuning.RoadRumbleStrength = 1.0f;
        cfg.Impact.ButtKickerHitStrength = 1.0f;
        return cfg;
    }

    private static void AssertExactMonoSymmetry(TelemetryFrame f, string context)
    {
        Assert.True(
            MathF.Abs(f.SuspVelFL - f.SuspVelFR) <= 1e-5f &&
            MathF.Abs(f.SuspVelFL - f.SuspVelRL) <= 1e-5f &&
            MathF.Abs(f.SuspVelFL - f.SuspVelRR) <= 1e-5f,
            $"[{context}] SingleUnderSeat must be exact symmetric mono: FL={f.SuspVelFL:F5}, FR={f.SuspVelFR:F5}, RL={f.SuspVelRL:F5}, RR={f.SuspVelRR:F5}");
    }

    private static void InjectStereoAudioHit(TelemetryEngine engine, float leftGain, float rightGain)
    {
        const int samples = 2048;
        const int sr = 48000;
        float[] buf = new float[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)sr;
            float burst = MathF.Sin(2f * MathF.PI * 80f * t) + 0.55f * MathF.Sin(2f * MathF.PI * 620f * t);
            buf[i * 2] = burst * leftGain;
            buf[i * 2 + 1] = burst * rightGain;
        }
        engine.ImpactDetector.Audio.ProcessPcmSamples(buf, 2, sr);
    }
}
