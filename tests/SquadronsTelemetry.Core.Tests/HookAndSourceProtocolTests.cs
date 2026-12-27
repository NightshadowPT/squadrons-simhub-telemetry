using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Sources;
using Xunit;

namespace SquadronsTelemetry.Core.Tests;

/// <summary>
/// Gate 2 Quality Control — Category 4:
/// Isolated Hook &amp; Source Protocol Tests:
/// ExternalHookUdpSource body-frame rotation / JSON resilience / timeout recovery,
/// MameTcpBridgeSource OutRun &amp; non-OutRun parsing / diagnostics / TCP disconnect recovery,
/// TransformKinematics spike guard &amp; NaN rejection, and GameProfileCatalog honest support tiers.
/// </summary>
public sealed class HookAndSourceProtocolTests
{
    [Fact]
    public void ExternalHookUdpSource_RotateWorldToLocal_IsExactAtAllCardinalHeadingsAndAttitudes()
    {
        // Heading 0° (North): +North => +Surge, +East => +Sway, +Up => +Heave
        var (s0N, w0N, h0N) = ExternalHookUdpSource.RotateWorldToLocal(0f, 0f, 10f, pitchDeg: 0f, rollDeg: 0f, yawDeg: 0f);
        Assert.Equal(10f, s0N, 3);
        Assert.Equal(0f, w0N, 3);
        Assert.Equal(0f, h0N, 3);

        var (s0E, w0E, h0E) = ExternalHookUdpSource.RotateWorldToLocal(10f, 0f, 0f, pitchDeg: 0f, rollDeg: 0f, yawDeg: 0f);
        Assert.Equal(0f, s0E, 3);
        Assert.Equal(10f, w0E, 3);
        Assert.Equal(0f, h0E, 3);

        var (s0U, w0U, h0U) = ExternalHookUdpSource.RotateWorldToLocal(0f, 10f, 0f, pitchDeg: 0f, rollDeg: 0f, yawDeg: 0f);
        Assert.Equal(0f, s0U, 3);
        Assert.Equal(0f, w0U, 3);
        Assert.Equal(10f, h0U, 3);

        // Heading 90° (East): +East => pure +Surge, +North => -Sway (North is to port/left), +Up => +Heave
        var (s90E, w90E, h90E) = ExternalHookUdpSource.RotateWorldToLocal(10f, 0f, 0f, pitchDeg: 0f, rollDeg: 0f, yawDeg: 90f);
        Assert.Equal(10f, s90E, 3);
        Assert.Equal(0f, w90E, 3);
        Assert.Equal(0f, h90E, 3);

        var (s90N, w90N, h90N) = ExternalHookUdpSource.RotateWorldToLocal(0f, 0f, 10f, pitchDeg: 0f, rollDeg: 0f, yawDeg: 90f);
        Assert.Equal(0f, s90N, 3);
        Assert.Equal(-10f, w90N, 3);
        Assert.Equal(0f, h90N, 3);

        // Heading 180° (South): -North (South) => pure +Surge, +East => -Sway, +Up => +Heave
        var (s180S, w180S, h180S) = ExternalHookUdpSource.RotateWorldToLocal(0f, 0f, -10f, pitchDeg: 0f, rollDeg: 0f, yawDeg: 180f);
        Assert.Equal(10f, s180S, 3);
        Assert.Equal(0f, w180S, 3);
        Assert.Equal(0f, h180S, 3);

        var (s180E, w180E, h180E) = ExternalHookUdpSource.RotateWorldToLocal(10f, 0f, 0f, pitchDeg: 0f, rollDeg: 0f, yawDeg: 180f);
        Assert.Equal(0f, s180E, 3);
        Assert.Equal(-10f, w180E, 3);
        Assert.Equal(0f, h180E, 3);

        // Heading 270° (West): -East (West) => pure +Surge, +North => +Sway (North is to starboard/right), +Up => +Heave
        var (s270W, w270W, h270W) = ExternalHookUdpSource.RotateWorldToLocal(-10f, 0f, 0f, pitchDeg: 0f, rollDeg: 0f, yawDeg: 270f);
        Assert.Equal(10f, s270W, 3);
        Assert.Equal(0f, w270W, 3);
        Assert.Equal(0f, h270W, 3);

        var (s270N, w270N, h270N) = ExternalHookUdpSource.RotateWorldToLocal(0f, 0f, 10f, pitchDeg: 0f, rollDeg: 0f, yawDeg: 270f);
        Assert.Equal(0f, s270N, 3);
        Assert.Equal(10f, w270N, 3);
        Assert.Equal(0f, h270N, 3);

        // Pitch +90° (nose straight down at heading 0°): world Down (0, -10, 0) => pure +Surge
        var (sp, wp, hp) = ExternalHookUdpSource.RotateWorldToLocal(0f, -10f, 0f, pitchDeg: 90f, rollDeg: 0f, yawDeg: 0f);
        Assert.Equal(10f, sp, 3);
        Assert.Equal(0f, wp, 3);
        Assert.Equal(0f, hp, 3);

        // Roll +90° (banked 90° right at heading 0°): world East => +Heave, world Up => -Sway
        var (srE, wrE, hrE) = ExternalHookUdpSource.RotateWorldToLocal(10f, 0f, 0f, pitchDeg: 0f, rollDeg: 90f, yawDeg: 0f);
        Assert.Equal(0f, srE, 3);
        Assert.Equal(0f, wrE, 3);
        Assert.Equal(10f, hrE, 3);

        // Non-finite inputs are safely sanitized to finite zeros
        var (sNan, wNan, hNan) = ExternalHookUdpSource.RotateWorldToLocal(float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.NaN, 0f, 90f);
        Assert.Equal(0f, sNan, 5);
        Assert.Equal(0f, wNan, 5);
        Assert.Equal(0f, hNan, 5);

        // End-to-end velocity-delta differentiation through IngestJsonPacket at yaw=90° (accelerating East -> pure +Surge!)
        var hookSettings = new HookSettings();
        var ac7 = GameProfileCatalog.GetById("ace_combat_7");
        using var src = new ExternalHookUdpSource(() => hookSettings, () => ac7);
        DateTime t0 = DateTime.UtcNow.AddMilliseconds(-100);
        DateTime t1 = DateTime.UtcNow;

        Assert.True(src.IngestJsonPacket("""{"in_game":true,"yaw":90.0,"pitch":0.0,"roll":0.0,"vx":100.0,"vy":0.0,"vz":0.0}""", t0));
        Assert.True(src.IngestJsonPacket("""{"in_game":true,"yaw":90.0,"pitch":0.0,"roll":0.0,"vx":102.0,"vy":0.0,"vz":0.0}""", t1));

        var frame = src.Sample(0.016f);
        Assert.InRange(frame.LocalSurgeMs2, 19.5f, 20.5f); // dvx/dt = 2.0 / 0.1 = +20 m/s²
        Assert.InRange(MathF.Abs(frame.LocalSwayMs2), 0f, 0.05f);
        Assert.InRange(MathF.Abs(frame.LocalHeaveMs2), 0f, 0.05f);
    }

    [Fact]
    public void ExternalHookUdpSource_HandlesMalformedJsonNaNOverflow_AndRecoversAfterTwoSecondTimeout()
    {
        var hookSettings = new HookSettings();
        var ac7 = GameProfileCatalog.GetById("ace_combat_7");
        using var src = new ExternalHookUdpSource(() => hookSettings, () => ac7);

        // 1. Malformed, truncated, empty, and non-object JSON payloads must return false cleanly
        string[] badPayloads = ["", "   ", "{broken", "{\"pitch\": 12.5", "[1,2,3]", "\"hello\"", "42", "null"];
        foreach (string bad in badPayloads)
            Assert.False(src.IngestJsonPacket(bad));
        Assert.False(src.IsHookConnected);

        // 2. Float overflow & non-numeric strings are sanitized to finite values
        string overflowJson = """{"game":"Ace Combat 7","vehicle":"F-22A Raptor","in_game":true,"pitch":1e39,"roll":"NaN","yaw":1e308,"vx":1e39,"vy":-1e39,"vz":0,"speed_kmh":-50}""";
        Assert.True(src.IngestJsonPacket(overflowJson, DateTime.UtcNow));
        Assert.True(src.IsHookConnected);
        Assert.Equal("Ace Combat 7", src.LastGameName);
        Assert.Equal("F-22A Raptor", src.LastVehicleName);
        Assert.True(src.PacketRateHz >= 1.0);
        Assert.True(src.LastPacketAgeSeconds < 1.0);

        var sanitized = src.Sample(0.016f);
        Assert.True(float.IsFinite(sanitized.PitchDegrees));
        Assert.True(float.IsFinite(sanitized.RollDegrees));
        Assert.True(float.IsFinite(sanitized.YawDegrees));
        Assert.True(float.IsFinite(sanitized.LocalSurgeMs2));
        Assert.True(float.IsFinite(sanitized.SpeedKmh) && sanitized.SpeedKmh >= 0f);

        // 3. Paused / !in_game packet zeroes rates & accelerations cleanly
        Assert.True(src.IngestJsonPacket("""{"game":"Ace Combat 7","in_game":true,"paused":true,"pitch":25,"roll":30,"surge_g":2.0}""", DateTime.UtcNow));
        var pausedFrame = src.Sample(0.016f);
        Assert.True(pausedFrame.IsSessionPaused);
        Assert.Equal(0f, pausedFrame.PitchDegrees, 4);
        Assert.Equal(0f, pausedFrame.RollDegrees, 4);
        Assert.Equal(0f, pausedFrame.LocalSurgeMs2, 4);

        // 4. >2.0s timeout recovers cleanly to flat/paused disconnected state
        DateTime staleTime = DateTime.UtcNow.AddSeconds(-2.5);
        Assert.True(src.IngestJsonPacket("""{"game":"Ace Combat 7","in_game":true,"pitch":18,"roll":-22,"surge_g":1.5}""", staleTime));

        Assert.False(src.IsHookConnected);
        Assert.Equal(0.0, src.PacketRateHz);
        Assert.True(src.LastPacketAgeSeconds >= 2.0);

        var timedOut = src.Sample(0.016f);
        Assert.False(timedOut.IsSessionRunning);
        Assert.True(timedOut.IsSessionPaused);
        Assert.False(timedOut.IsDataValid);
        Assert.Equal(0f, timedOut.PitchDegrees, 4);
        Assert.Equal(0f, timedOut.RollDegrees, 4);
        Assert.Equal(0f, timedOut.LocalSurgeMs2, 4);
    }

    [Fact]
    public void MameTcpBridgeSource_ParsesOutRunAndNonOutRunPackets_InputsSummary_PacketRate_AndTimeoutRecovery()
    {
        var hookSettings = new HookSettings();
        using var mame = new MameTcpBridgeSource(() => hookSettings);

        Assert.False(mame.IsHookConnected);
        Assert.Equal("Waiting for MAME...", mame.ActiveRomName);
        Assert.Equal("None", mame.DetectedInputsSummary);
        Assert.Equal(0.0, mame.PacketRateHz);

        // Malformed / non-object JSON rejected safely
        Assert.False(mame.IngestJsonLine(""));
        Assert.False(mame.IngestJsonLine("{truncated"));
        Assert.False(mame.IngestJsonLine("[1,2]"));

        // 1. OutRun packet with inputs summary
        DateTime now = DateTime.UtcNow;
        string outrun = """{"rom":"outrun","inputs":"steer+gas+brake+gear","in_game":true,"speed_kmh":240,"steer":0.5,"throttle":1.0,"brake":0.0,"gear":"2","skid":0.3,"offroad":0.1}""";
        for (int i = 0; i < 6; i++)
            Assert.True(mame.IngestJsonLine(outrun, now.AddMilliseconds(-50 * (5 - i))));

        Assert.True(mame.IsHookConnected);
        Assert.True(mame.IsMameConnected);
        Assert.Equal("outrun", mame.ActiveRomName);
        Assert.Equal("steer+gas+brake+gear", mame.DetectedInputsSummary);
        Assert.Equal(6.0, mame.PacketRateHz);
        Assert.True(mame.LastPacketAgeSeconds < 1.0);

        var outrunFrame = mame.Sample(0.016f);
        Assert.True(outrunFrame.IsSessionRunning);
        Assert.False(outrunFrame.IsSessionPaused);
        Assert.Equal("mame_outrun", outrunFrame.VehicleId);
        Assert.Equal(240f, outrunFrame.SpeedKmh, 1);

        // 2. Non-OutRun ROM packets (Daytona, Sega Rally, unknown custom ROM) + inputs summary reset on ROM switch
        Assert.True(mame.IngestJsonLine("""{"rom":"daytona","inputs":"steer+gas+brake+4gear","in_game":true,"speed_norm":0.85,"steer":-0.4,"throttle":1.0,"gear":"4"}""", DateTime.UtcNow));
        Assert.Equal("daytona", mame.ActiveRomName);
        Assert.Equal("steer+gas+brake+4gear", mame.DetectedInputsSummary);
        var daytonaFrame = mame.Sample(0.016f);
        Assert.Equal("mame_daytona", daytonaFrame.VehicleId);
        Assert.Equal("4", daytonaFrame.Gear);
        Assert.True(daytonaFrame.SpeedKmh > 250f);

        // Switch ROM without "inputs" field -> clears previous ROM's inputs summary to "None"
        Assert.True(mame.IngestJsonLine("""{"rom":"srallyc","in_game":true,"speed_norm":0.7,"offroad":0.6,"steer":0.3}""", DateTime.UtcNow));
        Assert.Equal("srallyc", mame.ActiveRomName);
        Assert.Equal("None", mame.DetectedInputsSummary);
        Assert.Equal("mame_srallyc", mame.Sample(0.016f).VehicleId);

        // Generic unknown ROM with overflow float
        Assert.True(mame.IngestJsonLine("""{"rom":"radm","in_game":true,"speed_kmh":1e39,"steer":0.2}""", DateTime.UtcNow));
        var genericFrame = mame.Sample(0.016f);
        Assert.Equal("mame_radm", genericFrame.VehicleId);
        Assert.True(float.IsFinite(genericFrame.SpeedKmh) && genericFrame.SpeedKmh <= 1000f);

        // 3. Attract / Menu state (in_game: false)
        Assert.True(mame.IngestJsonLine("""{"rom":"outrun","in_game":false,"speed_kmh":200}""", DateTime.UtcNow));
        var menuFrame = mame.Sample(0.016f);
        Assert.False(menuFrame.IsSessionRunning);
        Assert.True(menuFrame.IsSessionPaused);
        Assert.Equal(0f, menuFrame.LocalSurgeMs2, 4);
        Assert.Equal(0f, menuFrame.LocalSwayMs2, 4);

        // 4. >2.0s timeout recovery -> disconnected, flat/paused, PacketRateHz == 0
        Assert.True(mame.IngestJsonLine(outrun, DateTime.UtcNow.AddSeconds(-2.5)));
        Assert.False(mame.IsHookConnected);
        Assert.Equal(0.0, mame.PacketRateHz);
        Assert.True(mame.LastPacketAgeSeconds >= 2.0);

        var timedOut = mame.Sample(0.016f);
        Assert.False(timedOut.IsSessionRunning);
        Assert.True(timedOut.IsSessionPaused);
        Assert.False(timedOut.IsDataValid);
        Assert.Equal(0f, timedOut.PitchDegrees, 4);
        Assert.Equal(0f, timedOut.RollDegrees, 4);
        Assert.Equal(0f, timedOut.LocalSurgeMs2, 4);
    }

    [Fact]
    public void MameTcpBridgeSource_LiveLoopbackTcpDisconnect_RecoversCleanlyToFlatPaused()
    {
        // Reserve a free non-overlapping port block (basePort .. basePort+4) so parallel xUnit tests on Windows never collide
        int port = FindFreePortBlock(startPort: 39810, stride: 10);

        var hookSettings = new HookSettings { MameTcpPort = port };
        using var mame = new MameTcpBridgeSource(() => hookSettings);
        mame.Start();

        using (var client = new TcpClient())
        {
            client.Connect(IPAddress.Loopback, port);
            using var writer = new StreamWriter(client.GetStream(), Encoding.UTF8) { AutoFlush = true };
            writer.WriteLine("""{"rom":"outrun","inputs":"steer+gas+gear","in_game":true,"speed_kmh":215,"steer":0.4,"throttle":0.9,"gear":"2"}""");

            SpinWait.SpinUntil(() => mame.IsHookConnected && mame.ActiveRomName == "outrun", TimeSpan.FromSeconds(2));
            Assert.True(mame.IsHookConnected);
            Assert.Equal("outrun", mame.ActiveRomName);
            Assert.Equal("steer+gas+gear", mame.DetectedInputsSummary);

            var live = mame.Sample(0.016f);
            Assert.True(live.IsSessionRunning);
            Assert.Equal(215f, live.SpeedKmh, 1);
        }

        // Client closed socket -> ListenLoop must detect EOF and recover to disconnected flat/paused cleanly
        bool disconnected = SpinWait.SpinUntil(() => !mame.IsHookConnected && mame.ActiveRomName == "Waiting for MAME...", TimeSpan.FromSeconds(3));
        Assert.True(disconnected, "Expected MameTcpBridgeSource to detect peer disconnect cleanly.");
        Assert.Equal("None", mame.DetectedInputsSummary);
        Assert.Equal(0.0, mame.PacketRateHz);

        var afterDisconnect = mame.Sample(0.016f);
        Assert.False(afterDisconnect.IsSessionRunning);
        Assert.True(afterDisconnect.IsSessionPaused);
        Assert.False(afterDisconnect.IsDataValid);
        Assert.Equal(0f, afterDisconnect.LocalSurgeMs2, 4);
    }

    [Fact]
    public void TransformKinematics_TeleportSpikeGuard_Recovery_AndNaNRejection()
    {
        var kin = new TransformKinematics();
        var profile = new PointerChainProfile { SwapFrostbiteXZAxes = false };

        // Frame 0: initial lock
        var f0 = kin.Compute(Matrix4x4.CreateTranslation(0f, 10f, 0f), 0.01f, profile, spikeThresholdMeters: 35f);
        Assert.True(f0.DiscontinuityTriggered);

        // Frame 1: smooth forward motion (+0.4m in 0.01s = 40 m/s)
        var f1 = kin.Compute(Matrix4x4.CreateTranslation(0f, 10f, 0.4f), 0.01f, profile, spikeThresholdMeters: 35f);
        Assert.False(f1.DiscontinuityTriggered);
        Assert.InRange(f1.LocalVelocityForwardMps, 39.5f, 40.5f);

        // Frame 2: teleport 120m (> 35m spike threshold) -> spike guard zeros accel & angular rates
        var fSpike = kin.Compute(Matrix4x4.CreateTranslation(0f, 10f, 120.4f), 0.01f, profile, spikeThresholdMeters: 35f);
        Assert.True(fSpike.DiscontinuityTriggered);
        Assert.Equal(0f, fSpike.LocalSurgeMs2, 5);
        Assert.Equal(0f, fSpike.LocalSwayMs2, 5);
        Assert.Equal(0f, fSpike.LocalHeaveMs2, 5);
        Assert.Equal(0f, fSpike.PitchRateDegPerSec, 5);
        Assert.Equal(0f, fSpike.RollRateDegPerSec, 5);
        Assert.Equal(0f, fSpike.YawRateDegPerSec, 5);

        // Frame 3: normal step after teleport (+0.3m in 0.01s = 30 m/s) -> cleanly recovers with finite output
        var fRecovered = kin.Compute(Matrix4x4.CreateTranslation(0f, 10f, 120.7f), 0.01f, profile, spikeThresholdMeters: 35f);
        Assert.False(fRecovered.DiscontinuityTriggered);
        Assert.InRange(fRecovered.LocalVelocityForwardMps, 29.5f, 30.5f);
        Assert.True(float.IsFinite(fRecovered.LocalSurgeMs2));

        // NaN & Infinity rejection in transform validation, correlation, and signal filters
        var nanRot = Matrix4x4.Identity;
        nanRot.M11 = float.NaN;
        Assert.False(AngleMath.IsValidTransformMatrix(nanRot));

        var nanPos = Matrix4x4.Identity;
        nanPos.M42 = float.NaN;
        Assert.False(AngleMath.IsValidTransformMatrix(nanPos));

        var infPos = Matrix4x4.Identity;
        infPos.M43 = float.PositiveInfinity;
        Assert.False(AngleMath.IsValidTransformMatrix(infPos));

        var negInfRot = Matrix4x4.Identity;
        negInfRot.M23 = float.NegativeInfinity;
        Assert.False(AngleMath.IsValidTransformMatrix(negInfRot));

        float[] seriesA = [0f, 1f, float.NaN, 3f, 4f, 5f, 6f, 7f];
        float[] seriesB = [0f, 2f, 4f, 6f, 8f, 10f, 12f, 14f];
        Assert.Equal(0f, TransformKinematics.ComputeAbsCorrelation(seriesA, seriesB));

        var lp = new LowPassFilter();
        lp.Update(5f, 0.01f, 10f);
        Assert.True(float.IsFinite(lp.Update(float.NaN, 0.01f, 10f)));
        Assert.True(float.IsFinite(lp.Update(float.PositiveInfinity, 0.01f, 10f)));

        var slew = new SlewRateLimiter();
        slew.Update(5f, 0.01f, 50f);
        float slewNan = slew.Update(float.NaN, 0.01f, 50f);
        Assert.True(float.IsFinite(slewNan));
        Assert.True(slew.WasClamped);

        float clampedNan = SlewRateLimiter.SoftClamp(float.NaN, 2.0f, out bool nanEngaged);
        Assert.Equal(0f, clampedNan);
        Assert.True(nanEngaged);
    }

    [Fact]
    public void GameProfileCatalog_HasHonestSupportTiers_SafeAc7Ac8Defaults_AndWindowTitleKeywords()
    {
        var ac7 = GameProfileCatalog.GetById("ace_combat_7");
        Assert.Equal(TelemetrySourceMode.ControllerPhysics, ac7.RecommendedSource);
        var ac7DefaultOpt = ac7.GetOptionOrDefault(ac7.RecommendedSource);
        Assert.True(ac7DefaultOpt.IsRecommended);
        Assert.Equal(HookSupportTier.VerifiedBuiltIn, ac7DefaultOpt.SupportTier);
        Assert.Equal("VERIFIED BUILT-IN", ac7DefaultOpt.TierBadge);
        Assert.Contains(ac7.ConnectionOptions, o => o.Mode == TelemetrySourceMode.ExternalHookUdp && o.SupportTier == HookSupportTier.ModHookRequiresSetup);

        var ac8 = GameProfileCatalog.GetById("ace_combat_8");
        Assert.Equal(TelemetrySourceMode.ControllerPhysics, ac8.RecommendedSource);
        var ac8DefaultOpt = ac8.GetOptionOrDefault(ac8.RecommendedSource);
        Assert.True(ac8DefaultOpt.IsRecommended);
        Assert.Equal(HookSupportTier.VerifiedBuiltIn, ac8DefaultOpt.SupportTier);
        Assert.Equal("VERIFIED BUILT-IN", ac8DefaultOpt.TierBadge);
        Assert.Contains(ac8.ConnectionOptions, o => o.Mode == TelemetrySourceMode.ExternalHookUdp && o.SupportTier == HookSupportTier.Experimental);

        var wc = GameProfileCatalog.GetById("wing_commander");
        Assert.Equal(TelemetrySourceMode.ControllerPhysics, wc.RecommendedSource);
        Assert.Contains(wc.ConnectionOptions, o => o.Mode == TelemetrySourceMode.ExternalHookUdp && o.SupportTier == HookSupportTier.Experimental);

        var mame = GameProfileCatalog.GetById("mame_arcade_racing");
        Assert.Contains(mame.ConnectionOptions, o => o.Mode == TelemetrySourceMode.MameTcpHook && o.SupportTier == HookSupportTier.ModHookRequiresSetup);
        Assert.Contains(mame.ConnectionOptions, o => o.Mode == TelemetrySourceMode.ControllerPhysics && o.SupportTier == HookSupportTier.VerifiedBuiltIn);

        var validBadges = new HashSet<string>
        {
            "VERIFIED BUILT-IN",
            "MOD HOOK (SETUP REQUIRED)",
            "EXPERIMENTAL"
        };

        foreach (var profile in GameProfileCatalog.Profiles)
        {
            Assert.NotNull(profile.WindowTitleKeywords);
            Assert.NotEmpty(profile.WindowTitleKeywords);
            Assert.All(profile.WindowTitleKeywords, kw => Assert.False(string.IsNullOrWhiteSpace(kw)));

            // Verify case-insensitive MatchesWindowTitle works on every profile's keywords and rejects unrelated titles
            string sampleTitle = $"Playing {profile.WindowTitleKeywords[0].ToLowerInvariant()} — Fullscreen";
            Assert.True(profile.MatchesWindowTitle(sampleTitle), $"Expected {profile.Id} to match '{sampleTitle}'.");
            Assert.False(profile.MatchesWindowTitle(null));
            Assert.False(profile.MatchesWindowTitle(""));
            Assert.False(profile.MatchesWindowTitle("Notepad - Untitled"));

            foreach (var opt in profile.ConnectionOptions)
            {
                Assert.True(Enum.IsDefined(opt.SupportTier), $"Undefined SupportTier on {profile.Id}/{opt.Mode}");
                Assert.Contains(opt.TierBadge, validBadges);

                if (opt.Mode == TelemetrySourceMode.MemoryReader)
                    Assert.Equal(HookSupportTier.Experimental, opt.SupportTier);
            }
        }
    }

    [Fact]
    public void MameTcpBridgeSource_TracksRawPayload_PacketCount_AndParseErrors()
    {
        using var src = new MameTcpBridgeSource(() => new HookSettings());
        DateTime t0 = DateTime.UtcNow;

        string validJson = """{"rom":"outrun","inputs":"steer+gas+brake+gear(tog)+bank_pos","in_game":true,"speed_kmh":-1.0,"speed_norm":0.78,"steer":0.45,"throttle":0.95,"brake":0.0,"road_curve":-0.35,"gear":"2","skid":0.25,"offroad":0.40,"crash":0.0,"ffb":0.40,"vib_motor":1.00,"bank_dir":1,"bank_spd":4,"bank_pos":-0.30,"brake_lamp":0}""";
        Assert.True(src.IngestJsonLine(validJson, t0));
        Assert.Equal(validJson, src.LastRawPayload);
        Assert.Equal(1, src.PacketsReceived);
        Assert.Equal(0, src.ParseErrorCount);

        var frame = src.Sample(0.016f);
        Assert.True(frame.IsDataValid);
        Assert.True(frame.IsSessionRunning);
        Assert.InRange(frame.SpeedKmh, 220f, 235f);
        Assert.Equal("2", frame.Gear);
        Assert.Equal("steer+gas+brake+gear(tog)+bank_pos", src.DetectedInputsSummary);

        // Malformed payload increments ParseErrorCount without clobbering PacketsReceived
        Assert.False(src.IngestJsonLine("{not-valid-json", t0.AddMilliseconds(20)));
        Assert.Equal(1, src.PacketsReceived);
        Assert.Equal(1, src.ParseErrorCount);
        Assert.Equal("{not-valid-json", src.LastRawPayload);

        src.Stop();
        Assert.Equal(string.Empty, src.LastRawPayload);
        Assert.Equal(0, src.PacketsReceived);
        Assert.Equal(0, src.ParseErrorCount);
    }

    [Fact]
    public void ExternalHookUdpSource_TracksRawPayload_PacketCount_AndParseErrors()
    {
        var ac7 = GameProfileCatalog.GetById("ace_combat_7");
        using var src = new ExternalHookUdpSource(() => new HookSettings(), () => ac7);
        DateTime t0 = DateTime.UtcNow;

        string validJson = """{"game":"Ace Combat 7","vehicle":"F-22A Raptor","in_game":true,"paused":false,"pitch":-12.5,"roll":35.0,"yaw":180.0,"speed_kmh":920.0,"throttle":0.88,"boost":true}""";
        Assert.True(src.IngestJsonPacket(validJson, t0));
        Assert.Equal(validJson, src.LastRawPayload);
        Assert.Equal(1, src.PacketsReceived);
        Assert.Equal(0, src.ParseErrorCount);

        Assert.False(src.IngestJsonPacket("[1,2,3]", t0.AddMilliseconds(16)));
        Assert.Equal(1, src.PacketsReceived);
        Assert.Equal(1, src.ParseErrorCount);
        Assert.Equal("[1,2,3]", src.LastRawPayload);

        src.Stop();
        Assert.Equal(string.Empty, src.LastRawPayload);
        Assert.Equal(0, src.PacketsReceived);
        Assert.Equal(0, src.ParseErrorCount);
    }

    [Fact]
    public void MameOutRunLuaPlugin_UsesVerifiedSegaOrunPortsAndOutputs_WithNoUnverifiedRamAddresses()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string initPath = Path.Combine(repoRoot, "hooks", "mame", "simhub_bridge", "init.lua");
        string outrunPath = Path.Combine(repoRoot, "hooks", "mame", "simhub_bridge", "games", "outrun.lua");
        Assert.True(File.Exists(initPath), $"Missing MAME Lua router at {initPath}");
        Assert.True(File.Exists(outrunPath), $"Missing MAME OutRun adapter at {outrunPath}");

        string initLua = File.ReadAllText(initPath);
        string outrunLua = File.ReadAllText(outrunPath);

        // Must NOT contain unverified 68000 RAM addresses that could freeze in_game=false in either file
        foreach (string content in new[] { initLua, outrunLua })
        {
            Assert.DoesNotContain("0x6080D", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("0x60A00", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("0x60A16", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("0x60A18", content, StringComparison.OrdinalIgnoreCase);
        }

        // Must bind verified MAME segaorun.cpp ports & outputs in games/outrun.lua
        Assert.Contains(":ADC.0", outrunLua);
        Assert.Contains(":ADC.1", outrunLua);
        Assert.Contains(":ADC.2", outrunLua);
        Assert.Contains(":ADC.3", outrunLua);
        Assert.Contains(":SERVICE", outrunLua);
        Assert.Contains("Vibration_motor", outrunLua);
        Assert.Contains("Bank_Motor_Direction", outrunLua);
        Assert.Contains("Bank_Motor_Speed", outrunLua);
        Assert.Contains("Brake_lamp", outrunLua);

        // Must distinguish Bank_Motor_Direction 1 (left) vs 2 (right) rather than treating all non-zero as +1
        Assert.Contains("bank_dir == 2", outrunLua);
        Assert.Contains("gear_is_toggle", initLua);
    }

    [Fact]
    public async Task MameTcpBridgeSource_ConnectsToNonBlockingMameListener_SendsHandshake_StreamsOutRun_AndRecoversOnDisconnect()
    {
        // Reserve a free base port where basePort+2 is also free so we exercise slot fallback (simulating TIME_WAIT on slot 1)
        int basePort = 34560;
        TcpListener? mockMameListener = null;
        for (int candidate = 34560; candidate < 34660; candidate += 6)
        {
            try
            {
                var probe = new TcpListener(IPAddress.Loopback, candidate + 2);
                probe.Start();
                basePort = candidate;
                mockMameListener = probe;
                break;
            }
            catch
            {
                // Port busy, try next block
            }
        }
        Assert.NotNull(mockMameListener);

        using (mockMameListener!)
        {
            var hookSettings = new HookSettings { MameTcpPort = basePort };
            using var mame = new MameTcpBridgeSource(() => hookSettings);
            mame.Start();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using TcpClient acceptedFromMotionForge = await mockMameListener.AcceptTcpClientAsync(cts.Token);
            using NetworkStream serverStream = acceptedFromMotionForge.GetStream();

            // 1. Verify Motion Forge immediately sends the "MF\n" handshake that wakes MAME's non-blocking select(0) reader
            var handshakeBuf = new byte[16];
            int handshakeRead = await serverStream.ReadAsync(handshakeBuf, cts.Token);
            string handshake = Encoding.ASCII.GetString(handshakeBuf, 0, handshakeRead);
            Assert.Equal("MF\n", handshake);

            // 2. Stream OutRun v3 JSON frames from the mock MAME listener into Motion Forge
            using (var writer = new StreamWriter(serverStream, Encoding.UTF8, leaveOpen: true) { AutoFlush = true })
            {
                string packet = "{\"adapter\":\"outrun\",\"genre\":\"racing\",\"rom\":\"outrun\",\"inputs\":\"steer+gas+brake+gear(tog)\",\"in_game\":true,\"paused\":false,\"speed\":0.82,\"curvature\":0.55,\"slope\":0.0,\"offroad_flag\":0,\"crash_flag\":0,\"gear_high\":1,\"speed_kmh\":-1,\"speed_norm\":0.82,\"steer\":0.55,\"throttle\":1.0,\"brake\":0.0,\"road_curve\":0.25,\"gear\":\"2\",\"skid\":0.30,\"offroad\":0.0,\"crash\":0.0,\"ffb\":0.20}";
                for (int i = 0; i < 6; i++)
                {
                    await writer.WriteLineAsync(packet);
                    await Task.Delay(15, cts.Token);
                }
            }

            bool connected = SpinWait.SpinUntil(() => mame.IsMameConnected && mame.PacketsReceived >= 3, 2000);
            Assert.True(connected, "Expected MameTcpBridgeSource to connect to mock MAME listener and ingest OutRun packets.");
            Assert.Equal("outrun", mame.ActiveRomName);
            Assert.Equal("outrun", mame.ActiveAdapterName);

            TelemetryFrame live = mame.Sample(0.016f);
            Assert.True(live.IsDataValid);
            Assert.False(live.IsSessionPaused);

            // 3. Close mock MAME listener socket -> Motion Forge must detect disconnect and recover cleanly to flat/paused
            acceptedFromMotionForge.Close();
            bool disconnected = SpinWait.SpinUntil(() => !mame.IsMameConnected, 3500);
            Assert.True(disconnected, "Expected MameTcpBridgeSource to detect mock MAME disconnect cleanly.");

            TelemetryFrame after = mame.Sample(0.016f);
            Assert.True(after.IsSessionPaused);
            Assert.Equal(0f, after.PitchDegrees, 3);
            Assert.Equal(0f, after.RollDegrees, 3);
        }
    }

    [Fact]
    public async Task MameTcpBridgeSource_AdjacentPortsConcurrentInstances_NeverDeadlock()
    {
        // Deterministically reproduces the Windows sequential ephemeral-port collision where Instance B
        // listens on Instance A's basePort+1 while Instance A's ClientConnectLoop probes basePort+1..+4.
        int portA = FindFreePortBlock(startPort: 39970, stride: 10);
        int portB = portA + 1;

        var settingsA = new HookSettings { MameTcpPort = portA };
        var settingsB = new HookSettings { MameTcpPort = portB };
        using var mameA = new MameTcpBridgeSource(() => settingsA);
        using var mameB = new MameTcpBridgeSource(() => settingsB);
        mameA.Start();
        mameB.Start();

        // Give ClientConnectLoop a moment to probe portA+1 (= portB) before real clients connect
        await Task.Delay(120);

        using (var clientA = new TcpClient())
        using (var clientB = new TcpClient())
        {
            await clientA.ConnectAsync(IPAddress.Loopback, portA);
            await clientB.ConnectAsync(IPAddress.Loopback, portB);

            using var writerA = new StreamWriter(clientA.GetStream(), Encoding.UTF8) { AutoFlush = true };
            using var writerB = new StreamWriter(clientB.GetStream(), Encoding.UTF8) { AutoFlush = true };

            await writerA.WriteLineAsync("""{"rom":"outrun","inputs":"steer+gas","in_game":true,"speed_kmh":210,"steer":0.3,"throttle":0.9,"gear":"2"}""");
            await writerB.WriteLineAsync("""{"rom":"chasehq","inputs":"steer+gas+turbo","in_game":true,"speed_kmh":240,"steer":-0.2,"throttle":1.0,"gear":"2"}""");

            bool bothConnected = SpinWait.SpinUntil(
                () => mameA.IsHookConnected && mameA.ActiveRomName == "outrun" &&
                      mameB.IsHookConnected && mameB.ActiveRomName == "chasehq",
                TimeSpan.FromSeconds(3));

            Assert.True(bothConnected, "Expected adjacent-port MameTcpBridgeSource instances to reject cross-probes and accept real clients without deadlocking.");
            Assert.Equal(portA, mameA.ConnectedPort);
            Assert.Equal(portB, mameB.ConnectedPort);
        }

        bool bothDisconnected = SpinWait.SpinUntil(() => !mameA.IsHookConnected && !mameB.IsHookConnected, TimeSpan.FromSeconds(3));
        Assert.True(bothDisconnected);
    }

    [Fact]
    public async Task MameTcpBridgeSource_NonMameDecoyOnSlot1_StillConnectsToRealMameOnSlot2()
    {
        int basePort = FindFreePortBlock(startPort: 40010, stride: 10);
        using var decoyListener = new TcpListener(IPAddress.Loopback, basePort + 1);
        using var realMameListener = new TcpListener(IPAddress.Loopback, basePort + 2);
        decoyListener.Start();
        realMameListener.Start();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));

        // Decoy service accepts connections on slot 1, sends non-JSON HTTP error, and closes
        Task decoyTask = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                try
                {
                    using TcpClient decoyClient = await decoyListener.AcceptTcpClientAsync(cts.Token);
                    using NetworkStream ds = decoyClient.GetStream();
                    byte[] banner = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\n");
                    await ds.WriteAsync(banner, cts.Token);
                    await ds.FlushAsync(cts.Token);
                }
                catch
                {
                    break;
                }
            }
        }, cts.Token);

        var hookSettings = new HookSettings { MameTcpPort = basePort };
        using var mame = new MameTcpBridgeSource(() => hookSettings);
        mame.Start();

        using TcpClient acceptedReal = await realMameListener.AcceptTcpClientAsync(cts.Token);
        using NetworkStream realStream = acceptedReal.GetStream();
        var buf = new byte[16];
        int read = await realStream.ReadAsync(buf, cts.Token);
        Assert.Equal("MF\n", Encoding.ASCII.GetString(buf, 0, read));

        using var writer = new StreamWriter(realStream, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync("""{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"speed":0.75,"curvature":0.40,"gear_high":1}""");

        bool connected = SpinWait.SpinUntil(() => mame.IsMameConnected && mame.ConnectedPort == basePort + 2, TimeSpan.FromSeconds(3));
        Assert.True(connected, "Expected MameTcpBridgeSource to skip non-MAME decoy on slot 1 and connect to real MAME on slot 2.");
        Assert.Equal("outrun", mame.ActiveRomName);

        cts.Cancel();
        try { decoyListener.Stop(); } catch { }
        try { await decoyTask; } catch { }
    }

    private static int FindFreePortBlock(int startPort, int stride)
    {
        for (int candidate = startPort; candidate < startPort + stride * 10; candidate += stride)
        {
            try
            {
                using var probe = new TcpListener(IPAddress.Loopback, candidate);
                probe.Start();
                return candidate;
            }
            catch
            {
                // Port busy, try next block
            }
        }
        return startPort;
    }
}
