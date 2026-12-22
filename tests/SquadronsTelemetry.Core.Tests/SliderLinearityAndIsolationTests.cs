using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Models;
using Xunit;

namespace SquadronsTelemetry.Core.Tests;

/// <summary>
/// Gate 2 Quality Control — Category 2:
/// Full Slider Linearity &amp; Cross-Section Isolation Matrix across Motion Rig, Stick FFB, and ButtKicker sliders,
/// plus MasterGain / HapticsStrength / StickFfb.MasterGain linearity down to 0.00x.
/// </summary>
public sealed class SliderLinearityAndIsolationTests
{
    private const float Dt = 0.01f; // 100 Hz
    private static readonly float[] SliderSteps = [0.00f, 0.50f, 1.00f, 1.50f, 2.00f];

    [Theory]
    [InlineData("EngineRpmMotionStrength")]
    [InlineData("WeaponRecoilMotionStrength")]
    [InlineData("MissileLaunchStrength")]
    [InlineData("BoostMotionStrength")]
    [InlineData("BoostSustainMotionStrength")]
    [InlineData("SkidMotionStrength")]
    [InlineData("MotionHitStrength")]
    public void MotionRigSliders_ZeroIsSilentWithIndicatorOff_AndScalesLinearlyMonotonically(string sliderName)
    {
        float[] metrics = new float[SliderSteps.Length];
        ActiveOutputEffects expectedFlag = sliderName switch
        {
            "EngineRpmMotionStrength" => ActiveOutputEffects.MotionEngineRumble,
            "WeaponRecoilMotionStrength" => ActiveOutputEffects.MotionGunRecoil,
            "MissileLaunchStrength" => ActiveOutputEffects.MotionMissileKick,
            "BoostMotionStrength" => ActiveOutputEffects.MotionBoostKick,
            "BoostSustainMotionStrength" => ActiveOutputEffects.MotionBoostSustain,
            "SkidMotionStrength" => ActiveOutputEffects.MotionDriftSkidBuffet,
            "MotionHitStrength" => ActiveOutputEffects.MotionHitImpact,
            _ => throw new ArgumentOutOfRangeException(nameof(sliderName))
        };

        for (int k = 0; k < SliderSteps.Length; k++)
        {
            float val = SliderSteps[k];
            var cfg = CreateIsolatedZeroConfig();
            cfg.Tuning.MasterGain = 0.22f; // Keeps soft-clamp & 15 G/s hard slew strictly in linear region across 0.50x..2.00x
            cfg.Tuning.MaxGForceClamp = 3.0f;
            cfg.Tuning.MaxAccelSlewGPerSec = 15.0f;
            cfg.Tuning.SmoothingHz = 30.0f;

            switch (sliderName)
            {
                case "EngineRpmMotionStrength": cfg.Tuning.EngineRpmMotionStrength = val; break;
                case "WeaponRecoilMotionStrength": cfg.Tuning.WeaponRecoilMotionStrength = val; break;
                case "MissileLaunchStrength": cfg.Tuning.MissileLaunchStrength = val; break;
                case "BoostMotionStrength": cfg.Tuning.BoostMotionStrength = val; break;
                case "BoostSustainMotionStrength": cfg.Tuning.BoostSustainMotionStrength = val; break;
                case "SkidMotionStrength": cfg.Tuning.SkidMotionStrength = val; break;
                case "MotionHitStrength": cfg.Impact.MotionHitStrength = val; break;
            }

            using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
            engine.EngageOutput();

            var idle = MakeCleanFlightFrame();
            for (int i = 0; i < 25; i++)
                engine.ProcessFrame(idle, Dt);

            TelemetryFrame activeInput = sliderName switch
            {
                "EngineRpmMotionStrength" => idle with { Throttle = 0.55f, EngineRpm = 5200f },
                "WeaponRecoilMotionStrength" => idle with { WeaponsFiring = true },
                "MissileLaunchStrength" => idle with { MissileFired = true },
                "BoostMotionStrength" => idle with { BoostActive = true },
                "BoostSustainMotionStrength" => idle with { BoostActive = true },
                "SkidMotionStrength" => idle with { DriftActive = true },
                "MotionHitStrength" => idle,
                _ => idle
            };

            if (sliderName == "MotionHitStrength")
                engine.ImpactDetector.TriggerTestHitImpact();

            int settleFrames = sliderName switch
            {
                "EngineRpmMotionStrength" => 40,
                "BoostSustainMotionStrength" => 30,
                _ => 0
            };
            int measureFrames = sliderName switch
            {
                "BoostMotionStrength" => 12,
                "MissileLaunchStrength" => 15,
                "MotionHitStrength" => 25,
                _ => 50
            };

            for (int i = 0; i < settleFrames; i++)
                engine.ProcessFrame(activeInput, Dt);

            float sumSq = 0f;
            bool sawFlag = false;
            for (int i = 0; i < measureFrames; i++)
            {
                var p = engine.ProcessFrame(activeInput, Dt);
                if (p.ActiveEffects.HasFlag(expectedFlag))
                    sawFlag = true;

                float axisVal = sliderName switch
                {
                    "EngineRpmMotionStrength" => p.LocalHeaveMs2,
                    "WeaponRecoilMotionStrength" => p.LocalSurgeMs2,
                    "MissileLaunchStrength" => p.LocalSurgeMs2,
                    "BoostMotionStrength" => p.LocalSurgeMs2,
                    "BoostSustainMotionStrength" => p.LocalHeaveMs2,
                    "SkidMotionStrength" => p.LocalSwayMs2,
                    "MotionHitStrength" => p.LocalSurgeMs2,
                    _ => 0f
                };
                sumSq += axisVal * axisVal;
            }

            metrics[k] = MathF.Sqrt(sumSq / measureFrames);

            if (val == 0f)
            {
                Assert.Equal(0f, metrics[k], 5);
                Assert.False(sawFlag, $"Expected {expectedFlag} OFF when {sliderName} == 0.00x.");
            }
            else
            {
                Assert.True(sawFlag, $"Expected {expectedFlag} ON when {sliderName} == {val:F2}x.");
            }
        }

        Assert.True(metrics[2] > 0.08f, $"Expected clear 1.00x baseline for {sliderName}, got {metrics[2]:F4}.");
        for (int k = 1; k < SliderSteps.Length; k++)
        {
            Assert.True(metrics[k] > metrics[k - 1] * 1.15f,
                $"Expected {sliderName} to scale monotonically ({SliderSteps[k - 1]:F2}x={metrics[k - 1]:F4} -> {SliderSteps[k]:F2}x={metrics[k]:F4}).");
        }

        // Verify linear proportionality (within 6% tolerance for gentle tanh soft-knee on Surge/Sway/Heave)
        Assert.InRange(metrics[1] / metrics[2], 0.47f, 0.53f);
        Assert.InRange(metrics[3] / metrics[2], 1.44f, 1.56f);
        Assert.InRange(metrics[4] / metrics[2], 1.88f, 2.08f);
    }

    [Theory]
    [InlineData("EngineRpmIntensity")]
    [InlineData("WeaponShakerIntensity")]
    [InlineData("MissileShakerIntensity")]
    [InlineData("BoostShakerIntensity")]
    [InlineData("BoostSustainShakerIntensity")]
    [InlineData("DriftBuffetShakerIntensity")]
    [InlineData("RoadRumbleStrength")]
    [InlineData("OffRoadAndCrashShakerIntensity")]
    [InlineData("ButtKickerHitStrength")]
    public void ButtKickerSliders_ZeroIsSilentWithIndicatorOff_AndScalesLinearly(string sliderName)
    {
        float[] metrics = new float[SliderSteps.Length];
        ActiveOutputEffects expectedFlag = sliderName switch
        {
            "EngineRpmIntensity" => ActiveOutputEffects.ButtKickerEngineRpm,
            "WeaponShakerIntensity" => ActiveOutputEffects.ButtKickerGunShaker,
            "MissileShakerIntensity" => ActiveOutputEffects.ButtKickerMissileShaker,
            "BoostShakerIntensity" => ActiveOutputEffects.ButtKickerBoostShaker,
            "BoostSustainShakerIntensity" => ActiveOutputEffects.ButtKickerBoostSustain,
            "DriftBuffetShakerIntensity" => ActiveOutputEffects.ButtKickerDriftSkid,
            "RoadRumbleStrength" => ActiveOutputEffects.ButtKickerRoadRumble,
            "OffRoadAndCrashShakerIntensity" => ActiveOutputEffects.ButtKickerOffRoadCrash,
            "ButtKickerHitStrength" => ActiveOutputEffects.ButtKickerHitImpact,
            _ => throw new ArgumentOutOfRangeException(nameof(sliderName))
        };

        bool isRacing = sliderName is "RoadRumbleStrength" or "OffRoadAndCrashShakerIntensity";

        for (int k = 0; k < SliderSteps.Length; k++)
        {
            float val = SliderSteps[k];
            var cfg = CreateIsolatedZeroConfig();
            cfg.Tuning.HapticsStrength = 0.45f; // Keeps even 2.00x below ButtKickerKnee (2.20) for exact 1:1 linearity

            switch (sliderName)
            {
                case "EngineRpmIntensity": cfg.Tuning.EngineRpmIntensity = val; break;
                case "WeaponShakerIntensity": cfg.Tuning.WeaponShakerIntensity = val; break;
                case "MissileShakerIntensity": cfg.Tuning.MissileShakerIntensity = val; break;
                case "BoostShakerIntensity": cfg.Tuning.BoostShakerIntensity = val; break;
                case "BoostSustainShakerIntensity": cfg.Tuning.BoostSustainShakerIntensity = val; break;
                case "DriftBuffetShakerIntensity": cfg.Tuning.DriftBuffetShakerIntensity = val; break;
                case "RoadRumbleStrength": cfg.Tuning.RoadRumbleStrength = val; break;
                case "OffRoadAndCrashShakerIntensity": cfg.Tuning.OffRoadAndCrashShakerIntensity = val; break;
                case "ButtKickerHitStrength": cfg.Impact.ButtKickerHitStrength = val; break;
            }

            using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
            engine.EngageOutput();

            var idle = MakeCleanFlightFrame() with
            {
                Genre = isRacing ? GameGenre.ArcadeRacing : GameGenre.SpaceFlight
            };

            for (int i = 0; i < 25; i++)
                engine.ProcessFrame(idle, Dt);

            TelemetryFrame activeInput = sliderName switch
            {
                "EngineRpmIntensity" => idle with { Throttle = 0.65f, EngineRpm = 5800f },
                "WeaponShakerIntensity" => idle with { WeaponsFiring = true },
                "MissileShakerIntensity" => idle with { MissileFired = true },
                "BoostShakerIntensity" => idle with { BoostActive = true },
                "BoostSustainShakerIntensity" => idle with { BoostActive = true },
                "DriftBuffetShakerIntensity" => idle with { DriftActive = true },
                "RoadRumbleStrength" => idle with { SpeedKmh = 200f },
                "OffRoadAndCrashShakerIntensity" => idle with { OffRoadIntensity = 0.75f, CrashImpact = 0.40f },
                "ButtKickerHitStrength" => idle,
                _ => idle
            };

            if (sliderName == "ButtKickerHitStrength")
                engine.ImpactDetector.TriggerTestHitImpact();

            int settleFrames = sliderName switch
            {
                "EngineRpmIntensity" => 40,
                "BoostSustainShakerIntensity" => 30,
                _ => 0
            };
            int measureFrames = sliderName switch
            {
                "BoostShakerIntensity" => 12,
                "MissileShakerIntensity" => 25,
                "ButtKickerHitStrength" => 25,
                _ => 60
            };

            for (int i = 0; i < settleFrames; i++)
                engine.ProcessFrame(activeInput, Dt);

            float sumSq = 0f;
            bool sawFlag = false;
            for (int i = 0; i < measureFrames; i++)
            {
                var p = engine.ProcessFrame(activeInput, Dt);
                if (p.ActiveEffects.HasFlag(expectedFlag))
                    sawFlag = true;
                sumSq += p.SuspVelFL * p.SuspVelFL;
            }

            metrics[k] = MathF.Sqrt(sumSq / measureFrames);

            if (val == 0f)
            {
                Assert.Equal(0f, metrics[k], 5);
                Assert.False(sawFlag, $"Expected {expectedFlag} OFF when {sliderName} == 0.00x.");
            }
            else
            {
                Assert.True(sawFlag, $"Expected {expectedFlag} ON when {sliderName} == {val:F2}x.");
            }
        }

        Assert.True(metrics[2] > 0.08f, $"Expected clear 1.00x baseline for {sliderName}, got {metrics[2]:F4}.");
        Assert.Equal(metrics[2] * 0.50f, metrics[1], 3);
        Assert.Equal(metrics[2] * 1.50f, metrics[3], 3);
        Assert.Equal(metrics[2] * 2.00f, metrics[4], 3);
    }

    [Theory]
    [InlineData("GunRecoilGain")]
    [InlineData("MissileKickGain")]
    [InlineData("BoostRumbleGain")]
    [InlineData("BoostSustainGain")]
    [InlineData("EngineAndBuffetGain")]
    [InlineData("BuffetGain")]
    [InlineData("DynamicGLoadGain")]
    [InlineData("StickFfbHitStrength")]
    public void StickFfbSliders_ZeroIsSilentWithIndicatorOff_AndScalesLinearly(string sliderName)
    {
        float[] metrics = new float[SliderSteps.Length];
        ActiveStickFfbEffects expectedFlag = sliderName switch
        {
            "GunRecoilGain" => ActiveStickFfbEffects.GunRecoil,
            "MissileKickGain" => ActiveStickFfbEffects.MissileKick,
            "BoostRumbleGain" => ActiveStickFfbEffects.BoostRoar,
            "BoostSustainGain" => ActiveStickFfbEffects.BoostSustain,
            "EngineAndBuffetGain" => ActiveStickFfbEffects.EngineHum,
            "BuffetGain" => ActiveStickFfbEffects.DriftSkidBuffet,
            "DynamicGLoadGain" => ActiveStickFfbEffects.DynamicGLoad,
            "StickFfbHitStrength" => ActiveStickFfbEffects.HitImpact,
            _ => throw new ArgumentOutOfRangeException(nameof(sliderName))
        };

        for (int k = 0; k < SliderSteps.Length; k++)
        {
            float val = SliderSteps[k];
            var synth = new StickFfbSynthesizer();
            var s = new StickFfbSettings
            {
                Enabled = true,
                MasterGain = 0.32f, // Keeps even 2.00x MissileKick below the 0.85 composite 3-slot torque ceiling for exact 1:1 linearity
                GunRecoilGain = 0f,
                MissileKickGain = 0f,
                BoostRumbleGain = 0f,
                BoostSustainGain = 0f,
                EngineAndBuffetGain = 0f,
                BuffetGain = 0f,
                DynamicGLoadGain = 0f
            };
            float hitStrength = 0f;

            switch (sliderName)
            {
                case "GunRecoilGain": s.GunRecoilGain = val; break;
                case "MissileKickGain": s.MissileKickGain = val; break;
                case "BoostRumbleGain": s.BoostRumbleGain = val; break;
                case "BoostSustainGain": s.BoostSustainGain = val; break;
                case "EngineAndBuffetGain": s.EngineAndBuffetGain = val; break;
                case "BuffetGain": s.BuffetGain = val; break;
                case "DynamicGLoadGain": s.DynamicGLoadGain = val; break;
                case "StickFfbHitStrength": hitStrength = val; break;
            }

            var idleRaw = MakeCleanFlightFrame();
            var idleProc = idleRaw;

            // Warm _softEnableFade to 1.0 using neutral idle frames
            for (int i = 0; i < 45; i++)
                synth.Synthesize(idleRaw, idleProc, s, isEmergencyParked: false, Dt, hitImpactStrength: 0f, motionEnabled: true);

            TelemetryFrame activeRaw = sliderName switch
            {
                "GunRecoilGain" => idleRaw with { WeaponsFiring = true },
                "MissileKickGain" => idleRaw with { MissileFired = true },
                "BoostRumbleGain" => idleRaw with { BoostActive = true },
                "BoostSustainGain" => idleRaw with { BoostActive = true },
                "EngineAndBuffetGain" => idleRaw with { Throttle = 0.70f, EngineRpm = 6500f },
                "BuffetGain" => idleRaw with { DriftActive = true },
                "DynamicGLoadGain" => idleRaw with { PitchDegrees = 15f, RollDegrees = 15f },
                "StickFfbHitStrength" => idleRaw,
                _ => idleRaw
            };
            TelemetryFrame activeProc = sliderName switch
            {
                "DynamicGLoadGain" => activeRaw with { LocalSwayMs2 = 14.7f, LocalHeaveMs2 = 14.7f, IsFlightRumbleActive = true },
                "StickFfbHitStrength" => activeRaw with { HitImpactIntensity = 0.85f, HitDirectionX = 0.6f },
                _ => activeRaw
            };

            int settleFrames = sliderName switch
            {
                "BoostSustainGain" => 30,
                "DynamicGLoadGain" => 60,
                _ => 0
            };
            int measureFrames = sliderName switch
            {
                "BoostRumbleGain" => 10,
                "MissileKickGain" => 20,
                _ => 25
            };

            for (int i = 0; i < settleFrames; i++)
                synth.Synthesize(activeRaw, activeProc, s, false, Dt, hitStrength, motionEnabled: true);

            float peakMetric = 0f;
            bool sawFlag = false;
            bool sawActive = false;
            for (int i = 0; i < measureFrames; i++)
            {
                var cmd = synth.Synthesize(activeRaw, activeProc, s, false, Dt, hitStrength, motionEnabled: true);
                if (cmd.ActiveEffects.HasFlag(expectedFlag))
                    sawFlag = true;
                if (cmd.IsActive)
                    sawActive = true;

                float sampleVal = sliderName switch
                {
                    "GunRecoilGain" => cmd.WeaponVibMagnitude,
                    "MissileKickGain" => cmd.WeaponVibMagnitude,
                    "BoostRumbleGain" => cmd.EngineVibMagnitude,
                    "BoostSustainGain" => cmd.EngineVibMagnitude,
                    "EngineAndBuffetGain" => cmd.EngineVibMagnitude,
                    "BuffetGain" => cmd.EngineVibMagnitude,
                    "DynamicGLoadGain" => MathF.Abs(cmd.ConstantForceX) + MathF.Abs(cmd.ConstantForceY),
                    "StickFfbHitStrength" => cmd.WeaponVibMagnitude,
                    _ => 0f
                };
                peakMetric = System.Math.Max(peakMetric, sampleVal);
            }

            metrics[k] = peakMetric;

            if (val == 0f)
            {
                Assert.Equal(0f, metrics[k], 5);
                Assert.False(sawFlag, $"Expected {expectedFlag} OFF when {sliderName} == 0.00x.");
                Assert.False(sawActive, $"Expected StickFfbCommand.IsActive == false when only {sliderName} is set to 0.00x.");
            }
            else
            {
                Assert.True(sawFlag, $"Expected {expectedFlag} ON when {sliderName} == {val:F2}x.");
                Assert.True(sawActive);
            }
        }

        Assert.True(metrics[2] > 0.02f, $"Expected clear 1.00x Stick FFB baseline for {sliderName}, got {metrics[2]:F4}.");
        Assert.Equal(metrics[2] * 0.50f, metrics[1], 3);
        Assert.Equal(metrics[2] * 1.50f, metrics[3], 3);
        Assert.Equal(metrics[2] * 2.00f, metrics[4], 3);
    }

    [Fact]
    public void MasterGain_HapticsStrength_And_StickMasterGain_ScaleLinearlyDownToZero_WithZeroCrossSectionLeakage()
    {
        float[] masterSteps = [0.00f, 0.25f, 0.50f, 0.75f, 1.00f];

        var activeFrame = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            PitchDegrees = 10f,
            RollDegrees = 12f,
            LocalSurgeMs2 = 5.0f,
            Throttle = 0.70f,
            EngineRpm = 6200f,
            EngineMaxRpm = 10000f,
            WeaponsFiring = true
        };

        (float MotionRms, float BkRms, float StickMag, ActiveOutputEffects Flags, bool StickActive) RunPipeline(
            float motionMaster, float hapticsMaster, float stickMaster)
        {
            var cfg = new AppConfig();
            cfg.Tuning.SoftStartSeconds = 0.05f;
            cfg.Tuning.MaxGForceClamp = 4.0f;
            cfg.Tuning.MaxAccelSlewGPerSec = 30.0f;
            cfg.Tuning.MaxAngleSlewDegPerSec = 300.0f;
            cfg.Tuning.MasterGain = motionMaster;
            cfg.Tuning.HapticsStrength = hapticsMaster;
            cfg.Tuning.EngineRpmMotionStrength = 0.50f;
            cfg.Tuning.WeaponRecoilMotionStrength = 0.50f;
            cfg.Tuning.EngineRpmIntensity = 0.60f;
            cfg.Tuning.WeaponShakerIntensity = 0.60f;

            cfg.StickFfb.Enabled = true;
            cfg.StickFfb.MasterGain = stickMaster;
            cfg.StickFfb.EngineAndBuffetGain = 0.80f;
            cfg.StickFfb.GunRecoilGain = 0.80f;
            cfg.StickFfb.DynamicGLoadGain = 0.0f; // Pure raw-driven stick cues so motion isolation is exact

            using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
            var synth = new StickFfbSynthesizer();
            engine.EngageOutput();

            for (int i = 0; i < 60; i++)
            {
                var p = engine.ProcessFrame(activeFrame, Dt);
                synth.Synthesize(activeFrame, p, cfg.StickFfb, false, Dt, 0f, motionEnabled: true);
            }

            float mSumSq = 0f, bkSumSq = 0f, stickPeak = 0f;
            var allFlags = ActiveOutputEffects.None;
            bool stickActive = false;

            for (int i = 0; i < 50; i++)
            {
                var p = engine.ProcessFrame(activeFrame, Dt);
                var cmd = synth.Synthesize(activeFrame, p, cfg.StickFfb, false, Dt, 0f, motionEnabled: true);
                mSumSq += p.LocalHeaveMs2 * p.LocalHeaveMs2;
                bkSumSq += p.SuspVelFL * p.SuspVelFL;
                stickPeak = System.Math.Max(stickPeak, cmd.WeaponVibMagnitude);
                allFlags |= p.ActiveEffects;
                stickActive |= cmd.IsActive;
            }

            return (MathF.Sqrt(mSumSq / 50f), MathF.Sqrt(bkSumSq / 50f), stickPeak, allFlags, stickActive);
        }

        // 1. Sweep Motion MasterGain [0.00..1.00] while Haptics=0.60, Stick=0.50 -> linear Motion down to 0, ZERO change to BK or Stick
        var motionSweep = masterSteps.Select(m => RunPipeline(m, 0.60f, 0.50f)).ToArray();
        Assert.Equal(0f, motionSweep[0].MotionRms, 5);
        Assert.False(motionSweep[0].Flags.HasFlag(ActiveOutputEffects.MotionEngineRumble));
        Assert.False(motionSweep[0].Flags.HasFlag(ActiveOutputEffects.MotionGunRecoil));
        Assert.Equal(motionSweep[4].MotionRms * 0.25f, motionSweep[1].MotionRms, 2);
        Assert.Equal(motionSweep[4].MotionRms * 0.50f, motionSweep[2].MotionRms, 2);
        Assert.Equal(motionSweep[4].MotionRms * 0.75f, motionSweep[3].MotionRms, 2);
        for (int i = 0; i < masterSteps.Length; i++)
        {
            Assert.Equal(motionSweep[4].BkRms, motionSweep[i].BkRms, 4);
            Assert.Equal(motionSweep[4].StickMag, motionSweep[i].StickMag, 4);
        }

        // 2. Sweep ButtKicker HapticsStrength [0.00..1.00] while Motion=0.50, Stick=0.50 -> linear BK down to 0, ZERO change to Motion or Stick
        var bkSweep = masterSteps.Select(h => RunPipeline(0.50f, h, 0.50f)).ToArray();
        Assert.Equal(0f, bkSweep[0].BkRms, 5);
        Assert.False(bkSweep[0].Flags.HasFlag(ActiveOutputEffects.ButtKickerEngineRpm));
        Assert.False(bkSweep[0].Flags.HasFlag(ActiveOutputEffects.ButtKickerGunShaker));
        Assert.Equal(bkSweep[4].BkRms * 0.25f, bkSweep[1].BkRms, 3);
        Assert.Equal(bkSweep[4].BkRms * 0.50f, bkSweep[2].BkRms, 3);
        Assert.Equal(bkSweep[4].BkRms * 0.75f, bkSweep[3].BkRms, 3);
        for (int i = 0; i < masterSteps.Length; i++)
        {
            Assert.Equal(bkSweep[4].MotionRms, bkSweep[i].MotionRms, 4);
            Assert.Equal(bkSweep[4].StickMag, bkSweep[i].StickMag, 4);
        }

        // 3. Sweep StickFfb.MasterGain [0.00..1.00] while Motion=0.50, Haptics=0.60 -> linear Stick down to 0, ZERO change to Motion or BK
        var stickSweep = masterSteps.Select(s => RunPipeline(0.50f, 0.60f, s)).ToArray();
        Assert.Equal(0f, stickSweep[0].StickMag, 5);
        Assert.False(stickSweep[0].StickActive);
        Assert.Equal(stickSweep[4].StickMag * 0.25f, stickSweep[1].StickMag, 3);
        Assert.Equal(stickSweep[4].StickMag * 0.50f, stickSweep[2].StickMag, 3);
        Assert.Equal(stickSweep[4].StickMag * 0.75f, stickSweep[3].StickMag, 3);
        for (int i = 0; i < masterSteps.Length; i++)
        {
            Assert.Equal(stickSweep[4].MotionRms, stickSweep[i].MotionRms, 4);
            Assert.Equal(stickSweep[4].BkRms, stickSweep[i].BkRms, 4);
        }
    }

    [Fact]
    public void CrossSectionIsolation_ZeroingAllSlidersInOneSection_HasZeroEffectOnOtherTwoSections()
    {
        var input = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0.80f,
            EngineRpm = 7200f,
            EngineMaxRpm = 10000f,
            WeaponsFiring = true,
            MissileFired = true,
            BoostActive = true,
            DriftActive = true
        };

        (float MotionEnergy, float BkEnergy, float StickEnergy) Evaluate(bool enableMotionEffects, bool enableBkEffects, bool enableStickEffects)
        {
            var cfg = new AppConfig();
            cfg.Tuning.SoftStartSeconds = 0.05f;
            cfg.Tuning.MasterGain = 0.60f;
            cfg.Tuning.HapticsStrength = 0.70f;

            float m = enableMotionEffects ? 1.0f : 0.0f;
            cfg.Tuning.EngineRpmMotionStrength = m;
            cfg.Tuning.WeaponRecoilMotionStrength = m;
            cfg.Tuning.MissileLaunchStrength = m;
            cfg.Tuning.BoostMotionStrength = m;
            cfg.Tuning.BoostSustainMotionStrength = m;
            cfg.Tuning.SkidMotionStrength = m;
            cfg.Impact.MotionHitStrength = m;

            float b = enableBkEffects ? 1.0f : 0.0f;
            cfg.Tuning.EngineRpmIntensity = b;
            cfg.Tuning.WeaponShakerIntensity = b;
            cfg.Tuning.MissileShakerIntensity = b;
            cfg.Tuning.BoostShakerIntensity = b;
            cfg.Tuning.BoostSustainShakerIntensity = b;
            cfg.Tuning.DriftBuffetShakerIntensity = b;
            cfg.Impact.ButtKickerHitStrength = b;

            float s = enableStickEffects ? 1.0f : 0.0f;
            cfg.StickFfb.Enabled = true;
            cfg.StickFfb.MasterGain = 0.50f;
            cfg.StickFfb.GunRecoilGain = s;
            cfg.StickFfb.MissileKickGain = s;
            cfg.StickFfb.BoostRumbleGain = s;
            cfg.StickFfb.BoostSustainGain = s;
            cfg.StickFfb.EngineAndBuffetGain = s;
            cfg.StickFfb.BuffetGain = s;
            cfg.StickFfb.DynamicGLoadGain = 0.0f;
            cfg.Impact.StickFfbHitStrength = s;

            using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
            var synth = new StickFfbSynthesizer();
            engine.EngageOutput();

            var idle = MakeCleanFlightFrame();
            for (int i = 0; i < 40; i++)
            {
                var p = engine.ProcessFrame(idle, Dt);
                synth.Synthesize(idle, p, cfg.StickFfb, false, Dt, cfg.Impact.StickFfbHitStrength, true);
            }

            engine.ImpactDetector.TriggerTestHitImpact();

            float mSum = 0f, bkSum = 0f, stickSum = 0f;
            for (int i = 0; i < 50; i++)
            {
                var p = engine.ProcessFrame(input, Dt);
                var cmd = synth.Synthesize(input, p, cfg.StickFfb, false, Dt, cfg.Impact.StickFfbHitStrength, true);
                mSum += MathF.Abs(p.LocalSurgeMs2) + MathF.Abs(p.LocalSwayMs2) + MathF.Abs(p.LocalHeaveMs2);
                bkSum += p.SuspVelFL;
                stickSum += cmd.WeaponVibMagnitude + cmd.EngineVibMagnitude + MathF.Abs(cmd.ConstantForceY);
            }
            return (mSum, bkSum, stickSum);
        }

        var allOn = Evaluate(true, true, true);
        var noMotion = Evaluate(false, true, true);
        var noBk = Evaluate(true, false, true);
        var noStick = Evaluate(true, true, false);

        Assert.True(allOn.MotionEnergy > 10f && allOn.BkEnergy > 10f && allOn.StickEnergy > 5f);

        // Zeroing Motion effects -> Motion=0, BK & Stick unchanged
        Assert.Equal(0f, noMotion.MotionEnergy, 4);
        Assert.Equal(allOn.BkEnergy, noMotion.BkEnergy, 4);
        Assert.Equal(allOn.StickEnergy, noMotion.StickEnergy, 4);

        // Zeroing ButtKicker effects -> BK=0, Motion & Stick unchanged
        Assert.Equal(0f, noBk.BkEnergy, 4);
        Assert.Equal(allOn.MotionEnergy, noBk.MotionEnergy, 4);
        Assert.Equal(allOn.StickEnergy, noBk.StickEnergy, 4);

        // Zeroing Stick FFB effects -> Stick=0, Motion & BK unchanged
        Assert.Equal(0f, noStick.StickEnergy, 4);
        Assert.Equal(allOn.MotionEnergy, noStick.MotionEnergy, 4);
        Assert.Equal(allOn.BkEnergy, noStick.BkEnergy, 4);
    }

    private static AppConfig CreateIsolatedZeroConfig()
    {
        var cfg = new AppConfig();
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.MasterGain = 0.50f;
        cfg.Tuning.HapticsStrength = 0.50f;
        cfg.Tuning.EngineRpmMotionStrength = 0f;
        cfg.Tuning.WeaponRecoilMotionStrength = 0f;
        cfg.Tuning.MissileLaunchStrength = 0f;
        cfg.Tuning.BoostMotionStrength = 0f;
        cfg.Tuning.BoostSustainMotionStrength = 0f;
        cfg.Tuning.SkidMotionStrength = 0f;
        cfg.Tuning.EngineRpmIntensity = 0f;
        cfg.Tuning.WeaponShakerIntensity = 0f;
        cfg.Tuning.MissileShakerIntensity = 0f;
        cfg.Tuning.BoostShakerIntensity = 0f;
        cfg.Tuning.BoostSustainShakerIntensity = 0f;
        cfg.Tuning.DriftBuffetShakerIntensity = 0f;
        cfg.Tuning.RoadRumbleStrength = 0f;
        cfg.Tuning.OffRoadAndCrashShakerIntensity = 0f;
        cfg.Impact.MotionHitStrength = 0f;
        cfg.Impact.ButtKickerHitStrength = 0f;
        cfg.Impact.StickFfbHitStrength = 0f;
        return cfg;
    }

    private static TelemetryFrame MakeCleanFlightFrame() => new()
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
}
