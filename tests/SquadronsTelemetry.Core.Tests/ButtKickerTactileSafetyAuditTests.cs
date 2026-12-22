using System.Text.Json;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Output;
using Xunit;

namespace SquadronsTelemetry.Core.Tests;

/// <summary>
/// Comprehensive hardware-protection audit tests verifying ALL 5 ButtKicker / tactile safety rules:
///   1) No raw step/square-wave transients (smooth 15–20 ms attack + 100–250 ms exp decay on every event)
///   2) Safe frequency bands (28–42 Hz impacts, 35–55 Hz staggered continuous, <= 65–75 Hz chatter cap)
///      in both ButtKickerTactileSettings and simhub/MotionForge.siprofile
///   3) Soft master output limiter keeping combined stacked output normalized in [0.0, 1.0] <= MasterOutputCeiling (0.85)
///   4) Minimum re-trigger cooldowns preventing rapid-fire transducer machine-gunning
///   5) Idle / pause / menu / focus-loss safety gate decaying all tactile outputs smoothly to 0.0
/// </summary>
public sealed class ButtKickerTactileSafetyAuditTests
{
    private const float Dt100Hz = 0.01f;

    [Theory]
    [InlineData("Crash")]
    [InlineData("GearShift")]
    [InlineData("TurboKick")]
    [InlineData("PrimaryGun")]
    [InlineData("MissileLaunch")]
    [InlineData("HitImpact")]
    public void Rule1_AllEventDrivenTransients_UseSmoothAttackAndExponentialDecay_NoRawSquareStep(string eventKind)
    {
        var cfg = CreateIsolatedTactileConfig();
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        bool isRacing = eventKind is "Crash" or "GearShift";
        var idle = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = isRacing ? GameGenre.ArcadeRacing : GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsDataValid = true,
            EngineRpm = 0f,
            Throttle = 0f
        };

        // Settle soft-start fade completely at zero tactile output
        for (int i = 0; i < 25; i++)
            Assert.Equal(0f, engine.ProcessFrame(idle, Dt100Hz).SuspVelFL, 5);

        TelemetryFrame trigger = eventKind switch
        {
            "Crash" => idle with { CrashImpact = 1.0f },
            "GearShift" => idle with { ShiftKickImpulse = 1.0f },
            "TurboKick" => idle with { BoostActive = true },
            "PrimaryGun" => idle with { WeaponsFiring = true },
            "MissileLaunch" => idle with { MissileFired = true },
            "HitImpact" => idle with { HitImpactIntensity = 1.0f },
            _ => throw new ArgumentOutOfRangeException(nameof(eventKind))
        };

        // Capture single-shot envelope over 350 ms (hold trigger for 1 frame only, then release to 0)
        float[] samples = new float[35];
        bool anyAbsClack = false;
        for (int i = 0; i < samples.Length; i++)
        {
            var frame = i == 0 ? trigger : idle;
            var proc = engine.ProcessFrame(frame, Dt100Hz);
            samples[i] = proc.SuspVelFL;
            anyAbsClack |= proc.AbsPulse;
        }

        float peak = samples.Max();
        int peakIdx = Array.IndexOf(samples, peak);

        // 1. Must produce a clear, hardware-safe impulse
        Assert.True(peak > 0.20f && peak <= cfg.Tactile.MasterOutputCeiling + 0.001f,
            $"[{eventKind}] Peak ({peak:F3}) must be clear (>0.20) and <= ceiling ({cfg.Tactile.MasterOutputCeiling:F2}).");

        // 2. Smooth 15–20 ms attack: Frame 0 MUST be strictly below peak (ZERO instant 0 -> peak square jump!)
        Assert.True(peakIdx >= 1, $"[{eventKind}] Expected smooth attack ramp reaching peak on frame >= 1 (peakIdx={peakIdx}, s0={samples[0]:F3}, s1={samples[1]:F3}).");
        Assert.True(samples[0] < peak * 0.90f, $"[{eventKind}] Frame 0 ({samples[0]:F3}) jumped too close to peak ({peak:F3}) — raw step detected!");

        // 3. Smooth exponential decay over 100–250 ms: decays cleanly after peak and settles near zero by 350 ms
        Assert.True(samples[peakIdx + 4] < peak * 0.85f, $"[{eventKind}] Expected exponential decay after peak.");
        Assert.True(samples[^1] < peak * 0.15f, $"[{eventKind}] Expected impulse tail to settle cleanly by 350 ms (tail={samples[^1]:F3}).");

        // 4. Zero harsh 1-bit binary ABS clack when Suspension Haptics are enabled
        Assert.False(anyAbsClack, $"[{eventKind}] Must not emit raw 1-bit ABS square-wave clack.");
    }

    [Fact]
    public void Rule2_SafeFrequencyBands_EnforcedInCentralConfigAndShakeItProfile()
    {
        var cfg = new ButtKickerTactileSettings();

        // Impact / shift / crash thumps: strictly 28–42 Hz (never < 25 Hz piston bottom-out zone)
        float[] impactFreqs =
        [
            cfg.HitImpactFreqHz,
            cfg.CrashThumpFreqHz,
            cfg.MissileThumpFreqHz,
            cfg.GearShiftThumpFreqHz,
            cfg.TurboKickFreqHz,
            cfg.PrimaryGunFreqHz
        ];
        foreach (float hz in impactFreqs)
            Assert.InRange(hz, 28f, 42f);

        // Continuous engine / speed / ambient hums: strictly 35–55 Hz and staggered (no identical overlapping bands)
        Assert.InRange(cfg.EngineRpmFreqMinHz, 35f, 55f);
        Assert.InRange(cfg.EngineRpmFreqMaxHz, 35f, 55f);
        Assert.InRange(cfg.SpeedRoadFreqMinHz, 35f, 55f);
        Assert.InRange(cfg.SpeedRoadFreqMaxHz, 35f, 55f);
        Assert.InRange(cfg.DriftBuffetFreqHz, 35f, 55f);
        Assert.InRange(cfg.AfterburnerSustainFreqHz, 35f, 55f);

        Assert.NotEqual(cfg.EngineRpmFreqMinHz, cfg.SpeedRoadFreqMinHz);
        Assert.NotEqual(cfg.DriftBuffetFreqHz, cfg.AfterburnerSustainFreqHz);

        // Chatter / rumble cap: strictly <= 75 Hz
        Assert.InRange(cfg.OffRoadChatterFreqHz, 40f, 75f);
        Assert.InRange(cfg.TireSkidChatterFreqHz, 40f, 75f);
        Assert.InRange(cfg.ChatterLowPassCutoffHz, 65f, 75f);

        // Audit simhub/MotionForge.siprofile ShakeIt ToneOutput carriers and disabled binary ABS container
        string profilePath = Path.Combine(AppContext.BaseDirectory, "MotionForge.siprofile");
        Assert.True(File.Exists(profilePath), $"Missing MotionForge.siprofile at {profilePath}");
        using var doc = JsonDocument.Parse(File.ReadAllText(profilePath));
        var byType = doc.RootElement.GetProperty("EffectsContainers")
            .EnumerateArray()
            .ToDictionary(c => c.GetProperty("ContainerType").GetString()!, c => c);

        // Road Vibration (continuous): 35–55 Hz
        var roadVibOut = byType["WheelsVibrationContainer"].GetProperty("Output");
        Assert.InRange(roadVibOut.GetProperty("Frequency").GetInt32(), 35, 55);
        Assert.InRange(roadVibOut.GetProperty("HighFrequency").GetInt32(), 35, 55);

        // Road Impacts: 28–42 Hz
        var impactOut = byType["WheelsImpactContainer"].GetProperty("Output");
        Assert.InRange(impactOut.GetProperty("Frequency").GetInt32(), 28, 42);
        Assert.InRange(impactOut.GetProperty("HighFrequency").GetInt32(), 28, 42);

        // Gear Shift: 28–42 Hz
        var gearOut = byType["GearEffectContainer"].GetProperty("Output");
        Assert.InRange(gearOut.GetProperty("Frequency").GetInt32(), 28, 42);

        // Wheels Lock (skid chatter): <= 75 Hz
        var lockOut = byType["WheelsLockContainer"].GetProperty("Output");
        Assert.InRange(lockOut.GetProperty("Frequency").GetInt32(), 35, 75);
        Assert.InRange(lockOut.GetProperty("HighFrequency").GetInt32(), 35, 75);

        // Raw binary [ABSActive]*100 CustomEffectContainer MUST be muted & disabled
        var absCustom = byType["CustomEffectContainer"];
        Assert.False(absCustom.GetProperty("IsEnabled").GetBoolean());
        Assert.True(absCustom.GetProperty("IsMuted").GetBoolean());
        Assert.Equal(0.0, absCustom.GetProperty("Gain").GetDouble(), 4);
    }

    [Theory]
    [InlineData(0.85f)]
    [InlineData(0.75f)]
    [InlineData(0.95f)]
    public void Rule3_MasterSoftLimiter_PreventsStackedClippingAcrossRacingAndFlight(float customCeiling)
    {
        foreach (GameGenre genre in new[] { GameGenre.ArcadeRacing, GameGenre.SpaceFlight })
        {
            var cfg = new AppConfig();
            cfg.Tuning.SoftStartSeconds = 0.05f;
            cfg.Tuning.HapticsStrength = 2.0f;
            cfg.Tuning.EngineRpmIntensity = 2.0f;
            cfg.Tuning.RoadRumbleStrength = 2.0f;
            cfg.Tuning.OffRoadAndCrashShakerIntensity = 2.0f;
            cfg.Tuning.DriftBuffetShakerIntensity = 2.0f;
            cfg.Tuning.WeaponShakerIntensity = 2.0f;
            cfg.Tuning.MissileShakerIntensity = 2.0f;
            cfg.Tuning.BoostShakerIntensity = 2.0f;
            cfg.Tuning.BoostSustainShakerIntensity = 2.0f;
            cfg.Impact.ButtKickerHitStrength = 2.0f;
            cfg.Tactile.MasterOutputCeiling = customCeiling;
            cfg.Tactile.SoftLimiterKnee = customCeiling * 0.80f;

            using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
            engine.EngageOutput();

            var maxedFrame = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.ControllerPhysics,
                Genre = genre,
                IsSessionRunning = true,
                IsDataValid = true,
                SpeedKmh = 280f,
                Throttle = 1.0f,
                EngineRpm = 8500f,
                EngineMaxRpm = 9000f,
                OffRoadIntensity = 1.0f,
                SkidIntensity = 1.0f,
                CrashImpact = 1.0f,
                ShiftKickImpulse = 1.0f,
                BoostActive = true,
                DriftActive = true,
                WeaponsFiring = true,
                MissileFired = true,
                HitImpactIntensity = 1.0f
            };

            float maxOutput = 0f;
            for (int i = 0; i < 60; i++)
            {
                var p = engine.ProcessFrame(maxedFrame, Dt100Hz);
                Assert.InRange(p.SuspVelFL, 0f, customCeiling + 0.0005f);
                Assert.InRange(p.SuspVelFR, 0f, customCeiling + 0.0005f);
                Assert.InRange(p.SuspVelRL, 0f, customCeiling + 0.0005f);
                Assert.InRange(p.SuspVelRR, 0f, customCeiling + 0.0005f);
                Assert.True(p.SuspVelFL <= 1.0f);
                maxOutput = System.Math.Max(maxOutput, p.SuspVelFL);
            }

            Assert.True(maxOutput > cfg.Tactile.SoftLimiterKnee,
                $"Expected maxed stacked {genre} mix to enter soft-limiter knee (>{cfg.Tactile.SoftLimiterKnee:F2}), got {maxOutput:F3}.");
        }
    }

    [Fact]
    public void Rule4_RapidFireJitteryTriggers_BlockedByPerEventCooldowns()
    {
        var cfg = CreateIsolatedTactileConfig();
        cfg.Tactile.CrashCooldownMs = 650f;
        cfg.Tactile.GearShiftCooldownMs = 200f;

        // 1. Crash jitter: toggle CrashImpact 0 -> 1 every 40 ms for 600 ms -> must ONLY trigger ONCE!
        using (var engine = new TelemetryEngine(cfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            var idle = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameTcpHook,
                Genre = GameGenre.ArcadeRacing,
                IsSessionRunning = true,
                IsDataValid = true
            };
            for (int i = 0; i < 20; i++)
                engine.ProcessFrame(idle, Dt100Hz);

            int peakCount = 0;
            float prev = 0f, prevPrev = 0f;
            for (int i = 0; i < 60; i++) // 600 ms (< 650 ms crash cooldown)
            {
                bool jitterHigh = (i % 4) == 0; // toggles every 40 ms
                var p = engine.ProcessFrame(idle with { CrashImpact = jitterHigh ? 1.0f : 0f }, Dt100Hz);
                if (i >= 2 && prev > prevPrev && prev > p.SuspVelFL && prev > 0.15f)
                    peakCount++;
                prevPrev = prev;
                prev = p.SuspVelFL;
            }
            Assert.Equal(1, peakCount);

            // After cooldown expires (wait 100 ms -> total 700 ms > 650 ms), next crash rising edge fires cleanly
            for (int i = 0; i < 10; i++)
                engine.ProcessFrame(idle, Dt100Hz);

            float secondPeak = 0f;
            for (int i = 0; i < 10; i++)
            {
                var p = engine.ProcessFrame(idle with { CrashImpact = i == 0 ? 1.0f : 0f }, Dt100Hz);
                secondPeak = System.Math.Max(secondPeak, p.SuspVelFL);
            }
            Assert.True(secondPeak > 0.25f, $"Expected crash impulse to re-arm after 650 ms cooldown, got {secondPeak:F3}.");
        }

        // 2. Gear shift jitter: toggle ShiftKickImpulse every 30 ms for 180 ms (< 200 ms cooldown) -> ONLY ONE thump!
        using (var engine = new TelemetryEngine(cfg, isGameFocused: () => true))
        {
            engine.EngageOutput();
            var idle = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameTcpHook,
                Genre = GameGenre.ArcadeRacing,
                IsSessionRunning = true,
                IsDataValid = true
            };
            for (int i = 0; i < 20; i++)
                engine.ProcessFrame(idle, Dt100Hz);

            int shiftPeaks = 0;
            float prev = 0f, prevPrev = 0f;
            for (int i = 0; i < 18; i++) // 180 ms (< 200 ms cooldown)
            {
                bool jitterShift = (i % 3) == 0;
                var p = engine.ProcessFrame(idle with { ShiftKickImpulse = jitterShift ? 1.0f : 0f }, Dt100Hz);
                if (i >= 2 && prev > prevPrev && prev > p.SuspVelFL && prev > 0.15f)
                    shiftPeaks++;
                prevPrev = prev;
                prev = p.SuspVelFL;
            }
            Assert.Equal(1, shiftPeaks);
        }
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("menu")]
    [InlineData("invalid_stale")]
    public void Rule5_IdlePauseMenuOrStaleTelemetry_SmoothlyDecaysAllTactileOutputsToZero(string gateKind)
    {
        var cfg = new AppConfig();
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.EngineRpmIntensity = 1.0f;
        cfg.Tuning.RoadRumbleStrength = 1.0f;
        cfg.Tuning.OffRoadAndCrashShakerIntensity = 1.0f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        var driving = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.MameTcpHook,
            Genre = GameGenre.ArcadeRacing,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            SpeedKmh = 240f,
            Throttle = 0.9f,
            EngineRpm = 7200f,
            EngineMaxRpm = 8500f,
            OffRoadIntensity = 0.8f
        };

        TelemetryFrame live = driving;
        for (int i = 0; i < 50; i++)
            live = engine.ProcessFrame(driving, Dt100Hz);

        Assert.True(live.SuspVelFL > 0.15f, $"Expected active tactile output before gating, got {live.SuspVelFL:F3}.");

        TelemetryFrame gated = gateKind switch
        {
            "paused" => driving with { IsSessionPaused = true },
            "menu" => driving with { IsSessionRunning = false },
            _ => driving with { IsDataValid = false }
        };

        // Must decay smoothly (frame 0 < live, NOT snapped to 0 in a 1-frame hard click!) and reach exact 0.0 cleanly
        var firstGated = engine.ProcessFrame(gated, Dt100Hz);
        Assert.True(firstGated.SuspVelFL > 0.01f && firstGated.SuspVelFL < live.SuspVelFL,
            $"[{gateKind}] Expected smooth decay on first gated frame (live={live.SuspVelFL:F3}, first={firstGated.SuspVelFL:F3}).");

        float prev = firstGated.SuspVelFL;
        TelemetryFrame finalFrame = firstGated;
        for (int i = 0; i < 100; i++)
        {
            finalFrame = engine.ProcessFrame(gated, Dt100Hz);
            Assert.True(finalFrame.SuspVelFL <= prev + 0.0001f, $"[{gateKind}] Tactile decay must be monotonic.");
            prev = finalFrame.SuspVelFL;
        }

        Assert.Equal(0f, finalFrame.SuspVelFL, 5);
        Assert.Equal(0f, finalFrame.SuspVelFR, 5);
        Assert.Equal(0f, finalFrame.SuspVelRL, 5);
        Assert.Equal(0f, finalFrame.SuspVelRR, 5);
        Assert.False(finalFrame.AbsPulse);
        Assert.Equal(0f, finalFrame.SimHubEngineRpm ?? 0f, 5);
    }

    [Fact]
    public void CentralizedTactileConfig_PersistsAllParametersCleanlyThroughJsonRoundTrip()
    {
        var cfg = new AppConfig();
        cfg.Tactile.MasterOutputCeiling = 0.80f;
        cfg.Tactile.SoftLimiterKnee = 0.64f;
        cfg.Tactile.CrashThumpFreqHz = 32f;
        cfg.Tactile.CrashAttackMs = 18f;
        cfg.Tactile.CrashDecayMs = 230f;
        cfg.Tactile.CrashCooldownMs = 700f;
        cfg.Tactile.GearShiftCooldownMs = 220f;
        cfg.Tactile.ChatterLowPassCutoffHz = 68f;
        cfg.Tactile.PauseIdleDecayRatePerSec = 9.5f;

        string path = Path.Combine(Path.GetTempPath(), $"mf_tactile_cfg_{Guid.NewGuid():N}.json");
        try
        {
            cfg.Save(path);
            var loaded = AppConfig.Load(path);
            Assert.Equal(0.80f, loaded.Tactile.MasterOutputCeiling, 3);
            Assert.Equal(0.64f, loaded.Tactile.SoftLimiterKnee, 3);
            Assert.Equal(32f, loaded.Tactile.CrashThumpFreqHz, 3);
            Assert.Equal(18f, loaded.Tactile.CrashAttackMs, 3);
            Assert.Equal(230f, loaded.Tactile.CrashDecayMs, 3);
            Assert.Equal(700f, loaded.Tactile.CrashCooldownMs, 3);
            Assert.Equal(220f, loaded.Tactile.GearShiftCooldownMs, 3);
            Assert.Equal(68f, loaded.Tactile.ChatterLowPassCutoffHz, 3);
            Assert.Equal(9.5f, loaded.Tactile.PauseIdleDecayRatePerSec, 3);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static AppConfig CreateIsolatedTactileConfig()
    {
        var cfg = new AppConfig();
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.EngineRpmIntensity = 0f;
        cfg.Tuning.RoadRumbleStrength = 0f;
        cfg.Tuning.DriftBuffetShakerIntensity = 0f;
        cfg.Tuning.BoostSustainShakerIntensity = 0f;
        cfg.Tuning.OffRoadAndCrashShakerIntensity = 1.0f;
        cfg.Tuning.BoostShakerIntensity = 1.0f;
        cfg.Tuning.WeaponShakerIntensity = 1.0f;
        cfg.Tuning.MissileShakerIntensity = 1.0f;
        cfg.Impact.ButtKickerHitStrength = 1.0f;
        return cfg;
    }
}
