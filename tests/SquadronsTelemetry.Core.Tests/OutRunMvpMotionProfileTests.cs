using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Protocol;
using SquadronsTelemetry.Core.Sources;
using Xunit;

namespace SquadronsTelemetry.Core.Tests;

/// <summary>
/// Comprehensive verification of the OutRun MVP 6-variable motion profile, safety conditioning stage,
/// sanity validation, and single-pipeline integration through MameTcpBridgeSource -> TelemetryEngine -> SimHub.
/// </summary>
public sealed class OutRunMvpMotionProfileTests
{
    private const float Dt60Hz = 1f / 60f;

    [Fact]
    public void RollAndSway_ZeroSpeedProducesNoRoll_HighSpeedCurveScalesNaturally()
    {
        var cfg = new OutRunMotionProfileSettings();
        var conditioner = new OutRunMvpMotionConditioner();

        // Stationary steering: full curvature at speed == 0 must keep roll & sway strictly 0.0
        for (int i = 0; i < 30; i++)
        {
            var stationary = conditioner.Step(
                new OutRunMvpRawSample(Speed: 0.0f, Curvature: 1.0f, Slope: 0f, OffRoadFlag: false, CrashFlag: false, GearHigh: false),
                Dt60Hz,
                streamFresh: true,
                cfg);
            Assert.Equal(0f, stationary.RollNorm, 4);
            Assert.Equal(0f, stationary.SwayNorm, 4);
            Assert.Equal(0f, stationary.RollDegrees, 4);
        }

        // Low-speed curve vs high-speed curve (same curvature = +0.8 right)
        var lowSpeedCond = new OutRunMvpMotionConditioner();
        var highSpeedCond = new OutRunMvpMotionConditioner();
        OutRunMvpConditionedOutput lowOut = default;
        OutRunMvpConditionedOutput highOut = default;
        for (int i = 0; i < 90; i++)
        {
            lowOut = lowSpeedCond.Step(
                new OutRunMvpRawSample(Speed: 0.30f, Curvature: 0.80f, Slope: 0f, OffRoadFlag: false, CrashFlag: false, GearHigh: false),
                Dt60Hz, streamFresh: true, cfg);
            highOut = highSpeedCond.Step(
                new OutRunMvpRawSample(Speed: 0.90f, Curvature: 0.80f, Slope: 0f, OffRoadFlag: false, CrashFlag: false, GearHigh: true),
                Dt60Hz, streamFresh: true, cfg);
        }

        Assert.True(lowOut.RollNorm > 0.05f);
        Assert.True(highOut.RollNorm > lowOut.RollNorm * 2.5f,
            $"High-speed roll ({highOut.RollNorm:F3}) should scale ~3x larger than low-speed roll ({lowOut.RollNorm:F3}).");
        Assert.InRange(highOut.RollNorm, 0.90f * 0.80f * cfg.GlobalGain * 0.92f, cfg.GlobalGain + 0.001f);
        Assert.True(highOut.RollDegrees < 0f, "Right turn (+curvature) tilts car outward (-RollDegrees in SimHub).");
        Assert.True(highOut.LocalSwayMs2 > 0f);
    }

    [Fact]
    public void Pitch_CombinesSurgeDeltaAndSlopeElevationCorrectly()
    {
        var cfg = new OutRunMotionProfileSettings();

        // 1. Steady speed on uphill slope (+0.8) -> nose UP (-PitchNorm, -PitchDegrees)
        var uphillCond = new OutRunMvpMotionConditioner();
        OutRunMvpConditionedOutput uphill = default;
        for (int i = 0; i < 90; i++)
        {
            uphill = uphillCond.Step(
                new OutRunMvpRawSample(Speed: 0.70f, Curvature: 0f, Slope: 0.80f, OffRoadFlag: false, CrashFlag: false, GearHigh: true),
                Dt60Hz, streamFresh: true, cfg);
        }
        Assert.True(uphill.PitchNorm < -0.10f, $"Uphill slope should tilt nose up (-PitchNorm), got {uphill.PitchNorm:F3}");
        Assert.True(uphill.PitchDegrees < -1.0f);

        // 2. Steady speed on downhill slope (-0.8) -> nose DOWN (+PitchNorm, +PitchDegrees)
        var downhillCond = new OutRunMvpMotionConditioner();
        OutRunMvpConditionedOutput downhill = default;
        for (int i = 0; i < 90; i++)
        {
            downhill = downhillCond.Step(
                new OutRunMvpRawSample(Speed: 0.70f, Curvature: 0f, Slope: -0.80f, OffRoadFlag: false, CrashFlag: false, GearHigh: true),
                Dt60Hz, streamFresh: true, cfg);
        }
        Assert.True(downhill.PitchNorm > 0.10f, $"Downhill slope should tilt nose down (+PitchNorm), got {downhill.PitchNorm:F3}");
        Assert.True(downhill.PitchDegrees > 1.0f);

        // 3. Hard braking on flat road (decreasing speed) -> negative surge + nose-down (+PitchNorm)
        var brakeCond = new OutRunMvpMotionConditioner();
        float spd = 0.90f;
        OutRunMvpConditionedOutput braking = default;
        for (int i = 0; i < 20; i++)
        {
            braking = brakeCond.Step(
                new OutRunMvpRawSample(Speed: spd, Curvature: 0f, Slope: 0f, OffRoadFlag: false, CrashFlag: false, GearHigh: true),
                Dt60Hz, streamFresh: true, cfg);
            spd = MathF.Max(0.10f, spd - 0.02f);
        }
        Assert.True(braking.SurgeNorm < -0.05f, $"Braking should produce negative surge, got {braking.SurgeNorm:F3}");
        Assert.True(braking.PitchNorm > 0.04f, $"Braking should pitch nose down (+PitchNorm), got {braking.PitchNorm:F3}");

        // 4. Hard acceleration on flat road (increasing speed) -> positive surge + nose-up (-PitchNorm)
        var accelCond = new OutRunMvpMotionConditioner();
        spd = 0.15f;
        OutRunMvpConditionedOutput accel = default;
        for (int i = 0; i < 20; i++)
        {
            accel = accelCond.Step(
                new OutRunMvpRawSample(Speed: spd, Curvature: 0f, Slope: 0f, OffRoadFlag: false, CrashFlag: false, GearHigh: false),
                Dt60Hz, streamFresh: true, cfg);
            spd = MathF.Min(0.95f, spd + 0.02f);
        }
        Assert.True(accel.SurgeNorm > 0.05f, $"Acceleration should produce positive surge, got {accel.SurgeNorm:F3}");
        Assert.True(accel.PitchNorm < -0.04f, $"Acceleration should pitch nose up (-PitchNorm), got {accel.PitchNorm:F3}");
    }

    [Fact]
    public void Heave_OffRoadFlagInjectsSpeedScaledHighFrequencyChatter()
    {
        var cfg = new OutRunMotionProfileSettings();
        var fastCond = new OutRunMvpMotionConditioner();
        var slowCond = new OutRunMvpMotionConditioner();
        var tarmacCond = new OutRunMvpMotionConditioner();

        float fastPeak = 0f, slowPeak = 0f, tarmacPeak = 0f;
        int signFlips = 0;
        float prevHeave = 0f;

        for (int i = 0; i < 60; i++)
        {
            var fast = fastCond.Step(
                new OutRunMvpRawSample(Speed: 0.90f, Curvature: 0f, Slope: 0f, OffRoadFlag: true, CrashFlag: false, GearHigh: true),
                Dt60Hz, streamFresh: true, cfg);
            var slow = slowCond.Step(
                new OutRunMvpRawSample(Speed: 0.25f, Curvature: 0f, Slope: 0f, OffRoadFlag: true, CrashFlag: false, GearHigh: false),
                Dt60Hz, streamFresh: true, cfg);
            var tarmac = tarmacCond.Step(
                new OutRunMvpRawSample(Speed: 0.90f, Curvature: 0f, Slope: 0f, OffRoadFlag: false, CrashFlag: false, GearHigh: true),
                Dt60Hz, streamFresh: true, cfg);

            fastPeak = MathF.Max(fastPeak, MathF.Abs(fast.HeaveNorm));
            slowPeak = MathF.Max(slowPeak, MathF.Abs(slow.HeaveNorm));
            tarmacPeak = MathF.Max(tarmacPeak, MathF.Abs(tarmac.HeaveNorm));

            if (i > 2 && MathF.Sign(fast.HeaveNorm) != 0 && MathF.Sign(prevHeave) != 0 &&
                MathF.Sign(fast.HeaveNorm) != MathF.Sign(prevHeave))
            {
                signFlips++;
            }
            prevHeave = fast.HeaveNorm;
        }

        Assert.Equal(0f, tarmacPeak, 4);
        Assert.True(fastPeak > 0.01f && fastPeak <= cfg.GlobalGain * 0.50f,
            $"Off-road chatter should be low-amplitude and present, got peak {fastPeak:F4}");
        Assert.True(fastPeak > slowPeak * 2.0f,
            $"Off-road chatter should scale with speed: fast={fastPeak:F4}, slow={slowPeak:F4}");
        Assert.True(signFlips >= 10,
            $"Off-road chatter should be high-frequency oscillatory (saw {signFlips} zero crossings in 1 s).");
    }

    [Fact]
    public void CrashFlag_RisingEdgeOnly_DampedBelowFullTravel_EnforcesCooldown()
    {
        var cfg = new OutRunMotionProfileSettings
        {
            CrashPeakAmplitude = 0.55f,
            CrashDurationSeconds = 0.24f,
            CrashCooldownSeconds = 0.65f,
            GlobalGain = 0.38f
        };
        var cond = new OutRunMvpMotionConditioner();

        // Cruise clean for 5 frames
        for (int i = 0; i < 5; i++)
            cond.Step(new OutRunMvpRawSample(0.80f, 0f, 0f, false, false, true), Dt60Hz, true, cfg);

        // 1. Rising edge 0 -> 1 held continuously for 60 frames (1.0 s flip animation)
        float firstWindowPeakHeave = 0f;
        float firstWindowPeakCrash = 0f;
        float tailCrash = 0f;
        for (int i = 0; i < 60; i++)
        {
            var o = cond.Step(new OutRunMvpRawSample(0.80f, 0f, 0f, false, CrashFlag: true, true), Dt60Hz, true, cfg);
            if (i < 16)
            {
                firstWindowPeakHeave = MathF.Max(firstWindowPeakHeave, MathF.Abs(o.HeaveNorm));
                firstWindowPeakCrash = MathF.Max(firstWindowPeakCrash, o.CrashImpact);
            }
            else if (i >= 25)
            {
                tailCrash = MathF.Max(tailCrash, o.CrashImpact);
            }
        }

        Assert.True(firstWindowPeakHeave > 0.03f, "Rising edge of crash_flag must trigger a damped heave impact.");
        Assert.True(firstWindowPeakHeave < cfg.GlobalGain * 0.90f,
            $"Crash peak ({firstWindowPeakHeave:F3}) must stay strictly below full travel ({cfg.GlobalGain:F3}).");
        Assert.True(firstWindowPeakCrash > 0.25f);
        Assert.Equal(0f, tailCrash, 4);

        // 2. Second rising edge INSIDE cooldown (reset to 0.20s after edge -> still within 650ms cooldown!)
        var coolCond = new OutRunMvpMotionConditioner();
        coolCond.Step(new OutRunMvpRawSample(0.80f, 0f, 0f, false, false, true), Dt60Hz, true, cfg);
        // Trigger edge #1
        for (int i = 0; i < 16; i++) // 267 ms
            coolCond.Step(new OutRunMvpRawSample(0.80f, 0f, 0f, false, true, true), Dt60Hz, true, cfg);
        // Drop to 0 for 3 frames (50 ms -> total 317 ms < 650 ms)
        for (int i = 0; i < 3; i++)
            coolCond.Step(new OutRunMvpRawSample(0.80f, 0f, 0f, false, false, true), Dt60Hz, true, cfg);
        // Attempt edge #2 inside cooldown -> must be suppressed
        float secondInsideCooldownCrash = 0f;
        for (int i = 0; i < 6; i++)
        {
            var o = coolCond.Step(new OutRunMvpRawSample(0.80f, 0f, 0f, false, true, true), Dt60Hz, true, cfg);
            secondInsideCooldownCrash = MathF.Max(secondInsideCooldownCrash, o.CrashImpact);
        }
        Assert.Equal(0f, secondInsideCooldownCrash, 4);

        // 3. Wait past cooldown (30 frames = 500 ms with CrashFlag=false -> total elapsed > 850 ms > 650 ms), then trigger edge #3
        for (int i = 0; i < 30; i++)
            coolCond.Step(new OutRunMvpRawSample(0.80f, 0f, 0f, false, false, true), Dt60Hz, true, cfg);

        float afterCooldownCrash = 0f;
        for (int i = 0; i < 8; i++)
        {
            var o = coolCond.Step(new OutRunMvpRawSample(0.80f, 0f, 0f, false, true, true), Dt60Hz, true, cfg);
            afterCooldownCrash = MathF.Max(afterCooldownCrash, o.CrashImpact);
        }
        Assert.True(afterCooldownCrash > 0.25f, "Rising edge after cooldown expires must fire cleanly.");
    }

    [Fact]
    public void GearToggle_UpshiftAndDownshift_TriggerSurgePulseAndButtKickerImpulse()
    {
        var cfg = new OutRunMotionProfileSettings();
        var cond = new OutRunMvpMotionConditioner();

        // Cruise steady in Low gear (0)
        for (int i = 0; i < 20; i++)
            cond.Step(new OutRunMvpRawSample(0.55f, 0f, 0f, false, false, GearHigh: false), Dt60Hz, true, cfg);

        // Toggle Low (0) -> High (1) at constant speed
        float maxUpshiftSurge = 0f;
        float maxUpshiftImpulse = 0f;
        bool sawUpshiftActive = false;
        for (int i = 0; i < 12; i++)
        {
            var o = cond.Step(new OutRunMvpRawSample(0.55f, 0f, 0f, false, false, GearHigh: true), Dt60Hz, true, cfg);
            maxUpshiftSurge = MathF.Max(maxUpshiftSurge, o.SurgeNorm);
            maxUpshiftImpulse = MathF.Max(maxUpshiftImpulse, o.ShiftKickImpulse);
            sawUpshiftActive |= o.ShiftKickActive;
            Assert.Equal("2", o.Gear);
        }

        Assert.True(sawUpshiftActive);
        Assert.True(maxUpshiftSurge > 0.015f, $"Upshift should produce brief positive surge pulse, got {maxUpshiftSurge:F4}");
        Assert.True(maxUpshiftImpulse > 0.40f, $"Upshift should expose ButtKicker impulse, got {maxUpshiftImpulse:F4}");

        // Settle
        for (int i = 0; i < 30; i++)
            cond.Step(new OutRunMvpRawSample(0.55f, 0f, 0f, false, false, GearHigh: true), Dt60Hz, true, cfg);

        // Toggle High (1) -> Low (0) at constant speed
        float minDownshiftSurge = 0f;
        float maxDownshiftImpulse = 0f;
        for (int i = 0; i < 12; i++)
        {
            var o = cond.Step(new OutRunMvpRawSample(0.55f, 0f, 0f, false, false, GearHigh: false), Dt60Hz, true, cfg);
            minDownshiftSurge = MathF.Min(minDownshiftSurge, o.SurgeNorm);
            maxDownshiftImpulse = MathF.Max(maxDownshiftImpulse, o.ShiftKickImpulse);
            Assert.Equal("1", o.Gear);
        }

        Assert.True(minDownshiftSurge < -0.01f, $"Downshift should produce brief negative surge pulse, got {minDownshiftSurge:F4}");
        Assert.True(maxDownshiftImpulse > 0.40f, $"Downshift should also expose ButtKicker impulse, got {maxDownshiftImpulse:F4}");
    }

    [Fact]
    public void SafetyLimiters_SmoothingSlewRateAndGlobalGainBoundInstantArcadeStep()
    {
        var cfg = new OutRunMotionProfileSettings
        {
            GlobalGain = 0.38f,
            RollSmoothingAlpha = 0.18f,
            RollSlewPerSec = 1.5f,
            PitchSlewPerSec = 1.5f,
            SurgeSlewPerSec = 2.0f,
            SwaySlewPerSec = 1.5f,
            HeaveSlewPerSec = 2.5f
        };
        var cond = new OutRunMvpMotionConditioner();

        // Instantaneous arcade step from 0 to full right curve + max uphill + off-road + crash
        float prevRoll = 0f, prevPitch = 0f, prevSurge = 0f, prevSway = 0f, prevHeave = 0f;
        float maxRollStep = 0f, maxPitchStep = 0f, maxSurgeStep = 0f, maxSwayStep = 0f, maxHeaveStep = 0f;

        for (int i = 0; i < 120; i++)
        {
            var o = cond.Step(
                new OutRunMvpRawSample(Speed: 1.0f, Curvature: 1.0f, Slope: 1.0f, OffRoadFlag: true, CrashFlag: i == 5, GearHigh: true),
                Dt60Hz, streamFresh: true, cfg);

            // Hard clamp + GlobalGain bound
            Assert.InRange(o.RollNorm, -cfg.GlobalGain - 0.0001f, cfg.GlobalGain + 0.0001f);
            Assert.InRange(o.PitchNorm, -cfg.GlobalGain - 0.0001f, cfg.GlobalGain + 0.0001f);
            Assert.InRange(o.SurgeNorm, -cfg.GlobalGain - 0.0001f, cfg.GlobalGain + 0.0001f);
            Assert.InRange(o.SwayNorm, -cfg.GlobalGain - 0.0001f, cfg.GlobalGain + 0.0001f);
            Assert.InRange(o.HeaveNorm, -cfg.GlobalGain - 0.0001f, cfg.GlobalGain + 0.0001f);

            maxRollStep = MathF.Max(maxRollStep, MathF.Abs(o.RollNorm - prevRoll));
            maxPitchStep = MathF.Max(maxPitchStep, MathF.Abs(o.PitchNorm - prevPitch));
            maxSurgeStep = MathF.Max(maxSurgeStep, MathF.Abs(o.SurgeNorm - prevSurge));
            maxSwayStep = MathF.Max(maxSwayStep, MathF.Abs(o.SwayNorm - prevSway));
            maxHeaveStep = MathF.Max(maxHeaveStep, MathF.Abs(o.HeaveNorm - prevHeave));

            prevRoll = o.RollNorm;
            prevPitch = o.PitchNorm;
            prevSurge = o.SurgeNorm;
            prevSway = o.SwayNorm;
            prevHeave = o.HeaveNorm;
        }

        // Per-frame delta must never exceed SlewPerSec * dt * GlobalGain (plus tiny float epsilon)
        Assert.True(maxRollStep <= cfg.RollSlewPerSec * Dt60Hz * cfg.GlobalGain + 0.001f);
        Assert.True(maxPitchStep <= cfg.PitchSlewPerSec * Dt60Hz * cfg.GlobalGain + 0.001f);
        Assert.True(maxSurgeStep <= cfg.SurgeSlewPerSec * Dt60Hz * cfg.GlobalGain + 0.001f);
        Assert.True(maxSwayStep <= cfg.SwaySlewPerSec * Dt60Hz * cfg.GlobalGain + 0.001f);
        Assert.True(maxHeaveStep <= cfg.HeaveSlewPerSec * Dt60Hz * cfg.GlobalGain + 0.001f);
    }

    [Theory]
    [InlineData("zero_speed")]
    [InlineData("paused")]
    [InlineData("attract")]
    [InlineData("stale_timeout")]
    public void GateTriggers_ZeroSpeedPausedAttractOrStaleStream_SmoothlyDecayToFlat(string mode)
    {
        var hookSettings = new HookSettings();
        using var mame = new MameTcpBridgeSource(() => hookSettings);
        DateTime t = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);

        // Drive hard through an uphill right curve so Roll and Pitch are clearly non-zero
        string activeJson = """{"rom":"outrun","in_game":true,"paused":false,"speed":0.90,"curvature":0.85,"slope":0.70,"offroad_flag":0,"crash_flag":0,"gear":1}""";
        TelemetryFrame tilted = new();
        for (int i = 0; i < 60; i++)
        {
            t = t.AddMilliseconds(16.67);
            Assert.True(mame.IngestJsonLine(activeJson, t));
            tilted = mame.Sample(Dt60Hz, t);
        }

        Assert.True(MathF.Abs(tilted.RollDegrees) > 2.5f, $"Expected non-zero tilted roll, got {tilted.RollDegrees:F2}");
        Assert.True(MathF.Abs(tilted.PitchDegrees) > 1.0f, $"Expected non-zero tilted pitch, got {tilted.PitchDegrees:F2}");

        // Trigger the gate mode and verify smooth monotonic decay (no single-frame snap, settles to 0.0)
        string gatedJson = mode switch
        {
            "zero_speed" => """{"rom":"outrun","in_game":true,"paused":false,"speed":0.0,"curvature":0.85,"slope":0.70,"offroad_flag":1,"crash_flag":0,"gear":0}""",
            "paused" => """{"rom":"outrun","in_game":true,"paused":true,"speed":0.90,"curvature":0.85,"slope":0.70,"offroad_flag":0,"crash_flag":0,"gear":1}""",
            "attract" => """{"rom":"outrun","in_game":false,"paused":false,"speed":0.90,"curvature":0.85,"slope":0.70,"offroad_flag":0,"crash_flag":0,"gear":1}""",
            _ => activeJson
        };

        if (mode == "stale_timeout")
        {
            // Advance clock past StaleStreamTimeoutSeconds (0.40s) without sending any new packets, but stay under TCP disconnect (2.0s)
            t = t.AddMilliseconds(500);
        }

        float firstDecayRoll = 0f;
        TelemetryFrame finalFrame = tilted;
        for (int i = 0; i < 90; i++)
        {
            t = t.AddMilliseconds(16.67);
            if (mode != "stale_timeout")
                Assert.True(mame.IngestJsonLine(gatedJson, t));

            finalFrame = mame.Sample(Dt60Hz, t);
            if (i == 0)
                firstDecayRoll = MathF.Abs(finalFrame.RollDegrees);
        }

        // Smooth decay means frame 1 after gating did NOT snap immediately to 0.0
        Assert.True(firstDecayRoll > 0.5f, $"Mode '{mode}' should decay smoothly rather than snapping to 0 on frame 1 (got {firstDecayRoll:F3}).");
        // After 1.5 seconds of decay, all motion targets have returned to flat 0.0
        Assert.True(MathF.Abs(finalFrame.RollDegrees) < 0.05f, $"Mode '{mode}' should decay roll to 0, got {finalFrame.RollDegrees:F3}");
        Assert.True(MathF.Abs(finalFrame.PitchDegrees) < 0.05f, $"Mode '{mode}' should decay pitch to 0, got {finalFrame.PitchDegrees:F3}");
        Assert.True(MathF.Abs(finalFrame.LocalSurgeMs2) < 0.05f);
        Assert.True(MathF.Abs(finalFrame.LocalSwayMs2) < 0.05f);
        Assert.True(MathF.Abs(finalFrame.LocalHeaveMs2) < 0.05f);
    }

    [Theory]
    [InlineData("""{"rom":"outrun","speed":"NaN","curvature":0.2,"slope":0.0,"offroad_flag":0,"crash_flag":0,"gear":1}""")]
    [InlineData("""{"rom":"outrun","speed":null,"curvature":0.2,"slope":0.0,"offroad_flag":0,"crash_flag":0,"gear":1}""")]
    [InlineData("""{"rom":"outrun","speed":9.5,"curvature":0.2,"slope":0.0,"offroad_flag":0,"crash_flag":0,"gear":1}""")]
    [InlineData("""{"rom":"outrun","speed":-0.5,"curvature":0.2,"slope":0.0,"offroad_flag":0,"crash_flag":0,"gear":1}""")]
    [InlineData("""{"rom":"outrun","speed":0.5,"curvature":4.2,"slope":0.0,"offroad_flag":0,"crash_flag":0,"gear":1}""")]
    [InlineData("""{"rom":"outrun","speed":0.5,"curvature":0.0,"slope":-3.5,"offroad_flag":0,"crash_flag":0,"gear":1}""")]
    [InlineData("""{"rom":"outrun","speed":0.5,"curvature":"Infinity","slope":0.0,"offroad_flag":0,"crash_flag":0,"gear":1}""")]
    public void SanityValidation_DropsOutOfRangeAndNaNPacketsBeforeConditioner(string badJson)
    {
        var hookSettings = new HookSettings();
        using var mame = new MameTcpBridgeSource(() => hookSettings);
        DateTime t = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);

        // Establish a clean baseline packet first
        string goodJson = """{"rom":"outrun","speed":0.60,"curvature":0.30,"slope":0.10,"offroad_flag":0,"crash_flag":0,"gear":1}""";
        Assert.True(mame.IngestJsonLine(goodJson, t));
        long goodCount = mame.PacketsReceived;

        // Corrupt / out-of-range packet must be dropped and counted as parse error without corrupting state
        t = t.AddMilliseconds(16);
        Assert.False(mame.IngestJsonLine(badJson, t));
        Assert.Equal(goodCount, mame.PacketsReceived);
        Assert.Equal(1, mame.ParseErrorCount);

        var frame = mame.Sample(Dt60Hz, t);
        Assert.True(float.IsFinite(frame.RollDegrees));
        Assert.True(float.IsFinite(frame.PitchDegrees));
        Assert.True(float.IsFinite(frame.LocalSurgeMs2));
        Assert.True(float.IsFinite(frame.LocalSwayMs2));
        Assert.True(float.IsFinite(frame.LocalHeaveMs2));
        Assert.True(frame.SpeedKmh > 150f && frame.SpeedKmh < 190f, "Last valid speed should remain intact after dropping bad packet.");
    }

    [Fact]
    public void TryValidate_RejectsNaNAndInfinityDirectly()
    {
        var cfg = new OutRunMotionProfileSettings();
        Assert.False(OutRunMvpMotionConditioner.TryValidate(
            new OutRunMvpRawSample(float.NaN, 0f, 0f, false, false, false), cfg, out _));
        Assert.False(OutRunMvpMotionConditioner.TryValidate(
            new OutRunMvpRawSample(0.5f, float.PositiveInfinity, 0f, false, false, false), cfg, out _));
        Assert.False(OutRunMvpMotionConditioner.TryValidate(
            new OutRunMvpRawSample(0.5f, 0f, float.NegativeInfinity, false, false, false), cfg, out _));
        Assert.True(OutRunMvpMotionConditioner.TryValidate(
            new OutRunMvpRawSample(0.85f, -0.6f, 0.25f, true, false, true), cfg, out _));
    }

    [Fact]
    public void EndToEnd_OutRunMvp6Vars_FlowsThroughExistingSimHubPipelineAndDrivesShiftKick()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.UseSpaceRollFolding = false;
        cfg.Tuning.EnableSpeedRoadRumble = true;
        cfg.Tuning.RoadRumbleStrength = 0.8f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.ButtKickerLayout = ButtKickerLayoutMode.SingleUnderSeat;

        using var mame = new MameTcpBridgeSource(() => cfg.Hooks);
        using var engine = new TelemetryEngine(cfg);
        engine.EngageOutput();

        DateTime t = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
        TelemetryFrame lastProcessed = new();

        // 1. Accelerate in Low gear (gear: 0) through a slight right uphill bend
        for (int i = 0; i < 30; i++)
        {
            t = t.AddMilliseconds(16.67);
            float spd = 0.25f + i * 0.01f;
            string line = $$"""{"rom":"outrun","speed":{{spd:F3}},"curvature":0.55,"slope":0.30,"offroad_flag":0,"crash_flag":0,"gear":0}""";
            Assert.True(mame.IngestJsonLine(line, t));
            lastProcessed = engine.ProcessFrame(mame.Sample(Dt60Hz, t), Dt60Hz);
        }

        Assert.Equal("1", lastProcessed.Gear);
        Assert.True(lastProcessed.SpeedKmh > 140f);
        Assert.True(lastProcessed.EngineRpm > 4000f);
        Assert.True(MathF.Abs(lastProcessed.RollDegrees) > 0.5f);

        // 2. Toggle Low -> High gear (gear: 1) and verify ShiftKick drives SimHub ButtKicker mono symmetric channels
        float peakSuspBeforeShift = lastProcessed.SuspVelFL;
        float peakSuspDuringShift = 0f;
        bool sawShiftFlag = false;
        SimHubTelemetryPacket lastPacket = default;

        for (int i = 0; i < 12; i++)
        {
            t = t.AddMilliseconds(16.67);
            string line = """{"rom":"outrun","speed":0.58,"curvature":0.55,"slope":0.30,"offroad_flag":0,"crash_flag":0,"gear":1}""";
            Assert.True(mame.IngestJsonLine(line, t));
            var raw = mame.Sample(Dt60Hz, t);
            if (raw.ShiftKickImpulse > 0.2f)
                sawShiftFlag = true;
            lastProcessed = engine.ProcessFrame(raw, Dt60Hz);
            peakSuspDuringShift = MathF.Max(peakSuspDuringShift, lastProcessed.SuspVelFL);
            // Single under-seat ButtKicker stays symmetric across all 4 suspension corners
            Assert.Equal(lastProcessed.SuspVelFL, lastProcessed.SuspVelFR, 4);
            Assert.Equal(lastProcessed.SuspVelFL, lastProcessed.SuspVelRL, 4);
            Assert.Equal(lastProcessed.SuspVelFL, lastProcessed.SuspVelRR, 4);

            lastPacket = SimHubTelemetryPacket.FromFrame(lastProcessed, cfg.SimHub, 1, 1, (ulong)(i + 1), (i + 1) * Dt60Hz, 0);
        }

        Assert.True(sawShiftFlag, "Gear toggle 0 -> 1 must produce a ShiftKickImpulse.");
        Assert.True(peakSuspDuringShift > peakSuspBeforeShift + 0.03f,
            $"Gear shift thump should boost ButtKicker suspension velocity (before={peakSuspBeforeShift:F3}, during={peakSuspDuringShift:F3}).");
        Assert.True(peakSuspDuringShift <= cfg.Tactile.MasterOutputCeiling + 0.001f);
        Assert.Equal("2", lastProcessed.Gear);
        Assert.True(lastPacket.GroundSpeedKmh > 150f);
        Assert.True(lastPacket.EngineRpm > 4000f);

        // Verify packet serializes cleanly into the exact existing 568-byte SimHub External Sim v3 frame
        byte[] bytes = lastPacket.ToBytes();
        Assert.Equal(568, bytes.Length);
    }

    [Fact]
    public void OutRunMotionProfileSettings_DefaultsAndJsonRoundTrip()
    {
        var cfg = new AppConfig();
        Assert.True(cfg.Hooks.OutRunMvp.Enabled);
        Assert.InRange(cfg.Hooks.OutRunMvp.GlobalGain, 0.35f, 0.40f);
        Assert.InRange(cfg.Hooks.OutRunMvp.CrashCooldownSeconds, 0.50f, 0.80f);

        cfg.Hooks.OutRunMvp.GlobalGain = 0.42f;
        cfg.Hooks.OutRunMvp.RollSmoothingAlpha = 0.22f;
        cfg.Hooks.OutRunMvp.CrashCooldownSeconds = 0.75f;
        cfg.Hooks.OutRunMvp.ShiftKickButtKickerImpulse = 0.90f;

        string path = Path.Combine(Path.GetTempPath(), $"mf_outrun_mvp_{Guid.NewGuid():N}.json");
        try
        {
            cfg.Save(path);
            var loaded = AppConfig.Load(path);
            Assert.Equal(0.42f, loaded.Hooks.OutRunMvp.GlobalGain, 3);
            Assert.Equal(0.22f, loaded.Hooks.OutRunMvp.RollSmoothingAlpha, 3);
            Assert.Equal(0.75f, loaded.Hooks.OutRunMvp.CrashCooldownSeconds, 3);
            Assert.Equal(0.90f, loaded.Hooks.OutRunMvp.ShiftKickButtKickerImpulse, 3);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
