using System.Net;
using System.Net.Sockets;
using System.Numerics;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Protocol;
using SquadronsTelemetry.Core.Sources;
using Xunit;

namespace SquadronsTelemetry.Core.Tests;

public sealed class TelemetryCoreTests
{
    [Fact]
    public unsafe void SimHubPacket_Size_MustBeExactly568Bytes()
    {
        Assert.Equal(568, sizeof(SimHubTelemetryPacket));
        Assert.Equal(SimHubTelemetryPacket.ExpectedByteLength, sizeof(SimHubTelemetryPacket));
    }

    [Fact]
    public unsafe void SimHubPacket_RoundTrip_PreservesAllFieldsAndStrings()
    {
        var settings = new SimHubOutputSettings
        {
            GameSignature = 0xDEADBEEF,
            TelemetrySignature = 0x12345678,
            LayoutMajorVersion = 1,
            LayoutMinorVersion = 0
        };

        var frame = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            YawDegrees = 135.5f,
            PitchDegrees = -12.25f,
            RollDegrees = 41.75f,
            YawRateDegPerSec = 30f,
            PitchRateDegPerSec = -15f,
            RollRateDegPerSec = 88f,
            LocalSurgeMs2 = 19.6f,
            LocalSwayMs2 = -4.9f,
            LocalHeaveMs2 = 9.8f,
            LocalVelocityForwardMps = 62f,
            SpeedKmh = 223.2f,
            PositionNorth = 1200.5,
            PositionEast = -340.25,
            PositionUp = 510.0,
            Throttle = 0.85f,
            BoostLevel = 0.6f,
            BoostActive = true,
            DriftActive = true,
            WeaponsFiring = true,
            EngineRpm = 9400f,
            EngineMaxRpm = 10000f,
            Gear = "2",
            VehicleName = "T-65B X-Wing",
            VehicleId = "sws_xwing",
            AbsPulse = true,
            SuspVelFL = 0.75f,
            SuspVelFR = 0.25f,
            SuspVelRL = 0.65f,
            SuspVelRR = 0.65f
        };

        var pkt = SimHubTelemetryPacket.FromFrame(frame, settings, 999UL, 777UL, 42UL, 12.345, 3u);
        byte[] bytes = pkt.ToBytes();
        Assert.Equal(568, bytes.Length);

        var decoded = SimHubTelemetryPacket.FromBytes(bytes);

        Assert.Equal(0xDEADBEEFu, decoded.GameSignature);
        Assert.Equal(0x12345678u, decoded.TelemetrySignature);
        Assert.Equal(999UL, decoded.EmitterInstanceId);
        Assert.Equal(777UL, decoded.SessionId);
        Assert.Equal(42UL, decoded.PacketsCounter);
        Assert.Equal(3u, decoded.PhysicsDiscontinuityCounter);
        Assert.Equal(1, decoded.IsSessionRunning);
        Assert.Equal(135.5f, decoded.YawDegrees, 3);
        Assert.Equal(-12.25f, decoded.PitchDegrees, 3);
        Assert.Equal(41.75f, decoded.RollDegrees, 3);
        Assert.Equal(19.6f, decoded.LocalSurgeMs2, 3);
        Assert.Equal(9400f, decoded.EngineRpm, 2);
        Assert.Equal(1, decoded.AbsActive);
        Assert.Equal(1, decoded.BoostActive);
        Assert.Equal(1, decoded.DriftActive);
        Assert.Equal(1, decoded.WeaponsFiring);
        Assert.Equal(0.6f, decoded.BoostLevel, 3);
        Assert.Equal((byte)TelemetrySourceMode.ControllerPhysics, decoded.DataSourceMode);

        Assert.Equal("T-65B X-Wing", SimHubTelemetryPacket.ReadUtf8Z(decoded.VehicleName, 256));
        Assert.Equal("sws_xwing", SimHubTelemetryPacket.ReadUtf8Z(decoded.VehicleId, 128));
        Assert.Equal("2", SimHubTelemetryPacket.ReadUtf8Z(decoded.Gear, 8));
    }

    [Fact]
    public void SimHubDefReader_ParsesShippedSimDef()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "StarWarsSquadrons.simdef");
        Assert.True(File.Exists(path), $"Missing test asset: {path}");

        var info = SimHubDefReader.TryRead(path);
        Assert.NotNull(info);
        Assert.Equal("Motion Forge (Racing • Flight • Space)", info!.Name);
        Assert.Equal(20780, info.DefaultUdpPort);
        Assert.Equal(34, info.FieldCount);
        Assert.Equal(13, info.DetectionProcessCount);
        Assert.Equal("icon.jpg", info.IconPath);
    }

    [Fact]
    public void TransformKinematics_ComputesForwardVelocityAndRejectsTeleportSpikes()
    {
        var kin = new TransformKinematics();
        var profile = new PointerChainProfile { SwapFrostbiteXZAxes = false };

        var m0 = Matrix4x4.CreateTranslation(0f, 100f, 0f);
        var f0 = kin.Compute(m0, 0.01f, profile, 40f);
        Assert.True(f0.DiscontinuityTriggered);

        // Move +0.5m along +Z in 0.01s -> 50 m/s = 180 km/h
        var m1 = Matrix4x4.CreateTranslation(0f, 100f, 0.5f);
        var f1 = kin.Compute(m1, 0.01f, profile, 40f);
        Assert.False(f1.DiscontinuityTriggered);
        Assert.InRange(f1.LocalVelocityForwardMps, 49.5f, 50.5f);
        Assert.InRange(f1.SpeedKmh, 178f, 182f);

        // Teleport 500 meters in one frame -> spike guard triggers & zeros acceleration
        var mSpike = Matrix4x4.CreateTranslation(0f, 100f, 500.5f);
        var fSpike = kin.Compute(mSpike, 0.01f, profile, 40f);
        Assert.True(fSpike.DiscontinuityTriggered);
        Assert.Equal(0f, fSpike.LocalSurgeMs2);
        Assert.Equal(0f, fSpike.LocalSwayMs2);
        Assert.Equal(0f, fSpike.LocalHeaveMs2);
    }

    [Fact]
    public void OrthonormalMatrixValidator_AcceptsRotationAndRejectsGarbage()
    {
        var valid = Matrix4x4.CreateFromYawPitchRoll(0.4f, -0.2f, 0.7f) * Matrix4x4.CreateTranslation(10f, 20f, 30f);
        Assert.True(AngleMath.IsValidTransformMatrix(valid));

        var garbage = new Matrix4x4(
            5f, 0f, 0f, 0f,
            0f, 0.1f, 0f, 0f,
            0f, 0f, 9f, 0f,
            10f, 20f, 30f, 1f);
        Assert.False(AngleMath.IsValidTransformMatrix(garbage));
    }

    [Fact]
    public void FlightModelSource_RespondsToThrottleBoostAndPitch()
    {
        var fakeInput = new StaticInputProvider(new FlightControlInput
        {
            Pitch = -0.8f,
            Roll = 0.5f,
            Yaw = 0.2f,
            Throttle = 1.0f,
            BoostHeld = true,
            PrimaryFireHeld = true,
            ActiveDeviceName = "Test HOTAS",
            HasActiveDevice = true
        });

        var bindings = new HotasBindingSettings { ShipPresetName = "RZ-1 A-Wing" };
        using var src = new FlightModelTelemetrySource(fakeInput, () => bindings);
        src.Start();

        TelemetryFrame last = new();
        for (int i = 0; i < 60; i++)
            last = src.Sample(1f / 60f);

        Assert.True(last.IsSessionRunning);
        Assert.True(last.BoostActive);
        Assert.True(last.WeaponsFiring);
        Assert.True(last.SpeedKmh > 120f);
        Assert.Equal("RZ-1 A-Wing", last.VehicleName);
        Assert.Equal("sws_awing", last.VehicleId);
        Assert.True(last.BoostLevel < 1.0f); // Boost capacitor drains while boosting
    }

    [Fact]
    public void TelemetryEngine_ClampsExcessiveGForcesAndTriggersHaptics()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.MaxGForceClamp = 2.0f;
        cfg.Tuning.MaxAccelSlewGPerSec = 20.0f;
        cfg.Tuning.SoftStartSeconds = 0.2f;
        cfg.Tuning.SmoothingHz = 50f;

        using var engine = new TelemetryEngine(cfg);
        engine.EngageOutput();

        var raw = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.TestSimulator,
            IsSessionRunning = true,
            IsDataValid = true,
            LocalSurgeMs2 = 80.0f, // ~8G -> must soft-clamp strictly below 2.0G
            BoostActive = true,
            WeaponsFiring = true,
            EngineRpm = 9000f,
            EngineMaxRpm = 10000f
        };

        TelemetryFrame processed = raw;
        for (int i = 0; i < 80; i++)
            processed = engine.ProcessFrame(raw, 0.01f);

        Assert.InRange(processed.SurgeG, 1.85f, 2.01f);
        Assert.True(processed.SafetyLimiterEngaged);
        Assert.Equal("2", processed.Gear);
        Assert.True(processed.SuspVelRL > 0f);
    }

    [Fact]
    public void SafetyPipeline_SlewRateLimiter_PreventsViolentSingleFrameKicks()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SmoothingHz = 50f;
        cfg.Tuning.SoftStartSeconds = 0.1f;
        cfg.Tuning.MaxAngleSlewDegPerSec = 50f;  // Max 0.5 deg per 10ms frame
        cfg.Tuning.MaxAccelSlewGPerSec = 4.0f;   // Max 0.04 G per 10ms frame

        using var engine = new TelemetryEngine(cfg);
        engine.EngageOutput();

        // Warm up soft-start at neutral 0
        var neutral = new TelemetryFrame { IsSessionRunning = true, IsDataValid = true };
        for (int i = 0; i < 30; i++)
            engine.ProcessFrame(neutral, 0.01f);

        // Inject a violent sudden step (+85 deg pitch, +10 G surge) in one 10ms frame
        var violentStep = new TelemetryFrame
        {
            IsSessionRunning = true,
            IsDataValid = true,
            PitchDegrees = 85f,
            LocalSurgeMs2 = 98.0665f
        };

        var afterOneFrame = engine.ProcessFrame(violentStep, 0.01f);

        Assert.InRange(MathF.Abs(afterOneFrame.PitchDegrees), 0f, 0.55f);
        Assert.InRange(MathF.Abs(afterOneFrame.SurgeG), 0f, 0.045f);
        Assert.True(afterOneFrame.SafetyLimiterEngaged);
    }

    [Fact]
    public void SafetyPipeline_SpaceRollFolding_Eliminates180DegreeWrapSnap()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.UseSpaceRollFolding = true;
        cfg.Tuning.AngleWashoutHz = 0f;
        cfg.Tuning.SmoothingHz = 40f;
        cfg.Tuning.SoftStartSeconds = 0.1f;
        cfg.Tuning.MaxAngleSlewDegPerSec = 200f;

        using var engine = new TelemetryEngine(cfg);
        engine.EngageOutput();

        // Settle at +178 deg roll
        TelemetryFrame prev = new();
        for (int i = 0; i < 40; i++)
            prev = engine.ProcessFrame(new TelemetryFrame { IsSessionRunning = true, IsDataValid = true, RollDegrees = 178f }, 0.01f);

        // Cross the +/-180 deg Euler boundary to -178 deg (would be a 356 deg snap without folding!)
        var crossed = engine.ProcessFrame(new TelemetryFrame { IsSessionRunning = true, IsDataValid = true, RollDegrees = -178f }, 0.01f);

        Assert.True(MathF.Abs(crossed.RollDegrees - prev.RollDegrees) < 2.5f,
            $"Expected smooth roll wrap across +/-180°, but jumped from {prev.RollDegrees:F2}° to {crossed.RollDegrees:F2}°");
    }

    [Fact]
    public void SafetyPipeline_SoftEmergencyStop_GentlyParksRigToNeutral()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.1f;
        cfg.Tuning.AngleWashoutHz = 0f;
        cfg.Tuning.SmoothingHz = 30f;

        using var engine = new TelemetryEngine(cfg);
        engine.EngageOutput();

        var flying = new TelemetryFrame
        {
            IsSessionRunning = true,
            IsDataValid = true,
            PitchDegrees = 20f,
            LocalSurgeMs2 = 14f
        };

        TelemetryFrame beforePark = flying;
        for (int i = 0; i < 50; i++)
            beforePark = engine.ProcessFrame(flying, 0.01f);
        Assert.True(beforePark.PitchDegrees > 10f);

        // Engage Soft E-STOP: must ramp smoothly, NOT slam straight to 0 on frame 1
        engine.TriggerEmergencyPark();
        var frame1 = engine.ProcessFrame(flying, 0.01f);
        Assert.True(frame1.IsEmergencyParked);
        Assert.True(frame1.PitchDegrees > 5f, "Soft E-STOP should ramp smoothly rather than snapping instantly to 0.");

        // After ~1.2 seconds of ramp-out, all motion & haptics must be safely parked at 0
        TelemetryFrame parked = frame1;
        for (int i = 0; i < 150; i++)
            parked = engine.ProcessFrame(flying, 0.01f);

        Assert.InRange(MathF.Abs(parked.PitchDegrees), 0f, 0.05f);
        Assert.InRange(MathF.Abs(parked.SurgeG), 0f, 0.02f);
        Assert.Equal(0f, parked.EngineRpm);
    }

    [Fact]
    public void SafetyPipeline_Watchdog_NeutralizesNaNAndInfinityMemoryGlitches()
    {
        var cfg = new AppConfig();
        using var engine = new TelemetryEngine(cfg);
        engine.EngageOutput();

        var corrupted = new TelemetryFrame
        {
            IsSessionRunning = true,
            IsDataValid = true,
            PitchDegrees = float.NaN,
            RollDegrees = float.PositiveInfinity,
            LocalSurgeMs2 = float.NegativeInfinity
        };

        var result = engine.ProcessFrame(corrupted, 0.01f);
        Assert.True(result.SafetyLimiterEngaged);
        Assert.True(float.IsFinite(result.PitchDegrees));
        Assert.True(float.IsFinite(result.RollDegrees));
        Assert.True(float.IsFinite(result.LocalSurgeMs2));
    }

    [Fact]
    public void SimulatorAndEngine_StartStrictlyFlat_WhenEngagingFromStandby()
    {
        var cfg = new AppConfig { ActiveSource = TelemetrySourceMode.TestSimulator };
        using var sim = new SimulatorTelemetrySource();
        using var engine = new TelemetryEngine(cfg);
        engine.RegisterSource(sim);
        sim.Start();

        // Advance simulator for 5 seconds while engine is in Safe Standby
        for (int i = 0; i < 500; i++)
            engine.ProcessFrame(sim.Sample(0.01f), 0.01f);

        // Engage output: simulator and engine must start 100% flat (0 deg, 0 G)
        engine.EngageOutput();
        for (int i = 0; i < 20; i++)
        {
            var frame = engine.ProcessFrame(sim.Sample(0.01f), 0.01f);
            Assert.Equal(0f, frame.PitchDegrees, 3);
            Assert.Equal(0f, frame.RollDegrees, 3);
            Assert.Equal(0f, frame.LocalSurgeMs2, 3);
            Assert.Equal(0f, frame.LocalSwayMs2, 3);
            Assert.Equal(0f, frame.LocalHeaveMs2, 3);
        }
    }

    [Fact]
    public void TelemetryEngine_BeginStopToFlat_SmoothlyLevelsPlatformBeforeStandby()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.AngleWashoutHz = 0f;
        cfg.Tuning.SoftStartSeconds = 0.2f;
        using var engine = new TelemetryEngine(cfg);
        engine.EngageOutput();

        var tilted = new TelemetryFrame
        {
            IsSessionRunning = true,
            IsDataValid = true,
            PitchDegrees = 20f,
            RollDegrees = 25f,
            LocalSurgeMs2 = 12f
        };

        TelemetryFrame activeFrame = tilted;
        for (int i = 0; i < 80; i++)
            activeFrame = engine.ProcessFrame(tilted, 0.01f);

        Assert.True(activeFrame.PitchDegrees > 10f);
        Assert.Equal(TelemetryOutputState.Transmitting, engine.OutputState);

        // Request Stop & Level: must stay in StoppingToFlat while smoothly gliding to 0, then enter Standby
        engine.BeginStopToFlat();
        Assert.Equal(TelemetryOutputState.StoppingToFlat, engine.OutputState);

        var firstStopFrame = engine.ProcessFrame(tilted, 0.01f);
        Assert.True(firstStopFrame.PitchDegrees > 5f, "Stop should smoothly glide rather than snap instantaneously.");

        TelemetryFrame last = firstStopFrame;
        for (int i = 0; i < 220; i++)
            last = engine.ProcessFrame(tilted, 0.01f);

        Assert.Equal(TelemetryOutputState.Standby, engine.OutputState);
        Assert.Equal(0f, last.PitchDegrees, 2);
        Assert.Equal(0f, last.RollDegrees, 2);
        Assert.Equal(0f, last.LocalSurgeMs2, 2);
        Assert.False(cfg.SimHub.OutputEnabled);
    }

    [Fact]
    public void SimulatorTelemetrySource_SwitchingManeuver_CrossfadesSmoothlyWithoutJolt()
    {
        using var sim = new SimulatorTelemetrySource();
        sim.Start();

        // Advance DogfightOrbit past flat hold & ramp-in so platform is actively banked/pitched
        TelemetryFrame beforeSwitch = new();
        for (int i = 0; i < 320; i++)
            beforeSwitch = sim.Sample(0.01f);

        Assert.True(MathF.Abs(beforeSwitch.RollDegrees) > 5f || MathF.Abs(beforeSwitch.PitchDegrees) > 5f);

        // Switch maneuver mid-flight to BoostAndDrift
        sim.ActiveManeuver = SimulatorManeuver.BoostAndDrift;
        var afterSwitch = sim.Sample(0.01f);

        Assert.True(MathF.Abs(afterSwitch.PitchDegrees - beforeSwitch.PitchDegrees) < 2.0f,
            $"Pitch jolted on maneuver switch: {beforeSwitch.PitchDegrees:F2} -> {afterSwitch.PitchDegrees:F2}");
        Assert.True(MathF.Abs(afterSwitch.RollDegrees - beforeSwitch.RollDegrees) < 3.0f,
            $"Roll jolted on maneuver switch: {beforeSwitch.RollDegrees:F2} -> {afterSwitch.RollDegrees:F2}");
        Assert.True(MathF.Abs(afterSwitch.SurgeG - beforeSwitch.SurgeG) < 0.15f,
            $"Surge jolted on maneuver switch: {beforeSwitch.SurgeG:F2} -> {afterSwitch.SurgeG:F2}");
    }

    [Fact]
    public void DefaultAppConfig_StartsInConservativeSafeStandby()
    {
        var cfg = new AppConfig();
        Assert.False(cfg.SimHub.OutputEnabled);
        Assert.True(cfg.Tuning.MasterGain <= 0.5f);
        Assert.True(cfg.Tuning.MaxGForceClamp <= 2.0f);
        Assert.True(cfg.Tuning.UseSpaceRollFolding);
        Assert.True(cfg.Tuning.MaxAngleSlewDegPerSec <= 150f);
        Assert.True(cfg.Tuning.MaxAccelSlewGPerSec <= 10f);
        Assert.True(cfg.Hotas.UseDirectStickCueing);
    }

    [Fact]
    public void SimHubUdpSender_TransmitsExact568ByteDatagramOverLoopback()
    {
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        receiver.Client.ReceiveTimeout = 2000;
        int port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

        var settings = new SimHubOutputSettings
        {
            Host = "127.0.0.1",
            Port = port,
            OutputEnabled = true,
            GameSignature = 0xCAFEBABE,
            TelemetrySignature = 0x0BADF00D
        };

        using var sender = new SimHubUdpSender();
        var frame = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.TestSimulator,
            IsSessionRunning = true,
            IsDataValid = true,
            SpeedKmh = 215f,
            PitchDegrees = 14.5f
        };

        Assert.True(sender.Send(frame, settings));

        IPEndPoint remote = new(IPAddress.Any, 0);
        byte[] received = receiver.Receive(ref remote);

        Assert.Equal(568, received.Length);
        var pkt = SimHubTelemetryPacket.FromBytes(received);
        Assert.Equal(0xCAFEBABEu, pkt.GameSignature);
        Assert.Equal(0x0BADF00Du, pkt.TelemetrySignature);
        Assert.Equal(215f, pkt.SpeedKmh, 2);
        Assert.Equal(14.5f, pkt.PitchDegrees, 2);
    }

    [Fact]
    public void GameProfileCatalog_IncludesAllSixRequestedGameFamilies()
    {
        Assert.Contains(GameProfileCatalog.Profiles, p => p.Id == "sw_squadrons" && p.Genre == GameGenre.SpaceFlight);
        Assert.Contains(GameProfileCatalog.Profiles, p => p.Id == "rebel_galaxy_outlaw" && p.Genre == GameGenre.SpaceFlight);
        Assert.Contains(GameProfileCatalog.Profiles, p => p.Id == "ace_combat_7" && p.Genre == GameGenre.CombatJet);
        Assert.Contains(GameProfileCatalog.Profiles, p => p.Id == "ace_combat_8" && p.Genre == GameGenre.CombatJet);
        Assert.Contains(GameProfileCatalog.Profiles, p => p.Id == "wing_commander" && p.Genre == GameGenre.SpaceFlight);
        Assert.Contains(GameProfileCatalog.Profiles, p => p.Id == "mame_arcade_racing" && p.Genre == GameGenre.ArcadeRacing);

        foreach (var profile in GameProfileCatalog.Profiles)
        {
            Assert.NotEmpty(profile.Vehicles);
            Assert.NotEmpty(profile.ProcessNames);
            Assert.NotEmpty(profile.ConnectionOptions);
            Assert.Contains(profile.ConnectionOptions, o => o.Mode == profile.RecommendedSource && o.IsRecommended);
            Assert.DoesNotContain(profile.ConnectionOptions, o => o.Mode == TelemetrySourceMode.TestSimulator);
        }

        // Only MAME Arcade Racing should expose MameTcpHook
        Assert.Contains(GameProfileCatalog.GetById("mame_arcade_racing").ConnectionOptions, o => o.Mode == TelemetrySourceMode.MameTcpHook);
        Assert.DoesNotContain(GameProfileCatalog.GetById("ace_combat_8").ConnectionOptions, o => o.Mode == TelemetrySourceMode.MameTcpHook);
        Assert.DoesNotContain(GameProfileCatalog.GetById("sw_squadrons").ConnectionOptions, o => o.Mode == TelemetrySourceMode.MameTcpHook);
    }

    [Fact]
    public void MameTcpBridgeSource_OutRunSkidAndSpeed_DrivesMotionAndButtKickerHaptics()
    {
        var hookSettings = new HookSettings();
        using var mame = new MameTcpBridgeSource(() => hookSettings);

        string outrunJson = """{"rom":"outrun","in_game":true,"speed_kmh":265.0,"steer":0.85,"throttle":1.0,"brake":0.0,"road_curve":-0.45,"gear":"2","skid":0.85,"offroad":0.40,"crash":0.0,"ffb":0.6}""";
        Assert.True(mame.IngestJsonLine(outrunJson));

        var raw = mame.Sample(0.016f);
        Assert.Equal(GameGenre.ArcadeRacing, raw.Genre);
        Assert.Equal("mame_outrun", raw.VehicleId);
        Assert.Equal("2", raw.Gear);
        Assert.True(raw.IsSessionRunning);
        Assert.True(raw.DriftActive);
        Assert.True(raw.SkidIntensity >= 0.8f);
        Assert.True(MathF.Abs(raw.LocalSwayMs2) > 5.0f, "Cornering + skidding should produce clear lateral sway.");
        Assert.True(MathF.Abs(raw.YawRateDegPerSec) > 30.0f, "Skidding should produce strong traction-loss yaw rate.");

        // Pipe through TelemetryEngine to verify speed-proportional ButtKicker & skid haptics
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.1f;
        cfg.Tuning.UseSpaceRollFolding = false;
        cfg.Tuning.EnableSpeedRoadRumble = true;
        cfg.Tuning.RoadRumbleStrength = 1.0f;
        cfg.Tuning.SkidMotionStrength = 1.0f;
        using var engine = new TelemetryEngine(cfg);
        engine.EngageOutput();

        bool sawAbsSkidPulse = false;
        TelemetryFrame processed = raw;
        for (int i = 0; i < 40; i++)
        {
            processed = engine.ProcessFrame(mame.Sample(0.016f), 0.016f);
            if (processed.AbsPulse) sawAbsSkidPulse = true;
        }

        Assert.Equal("2", processed.Gear);
        Assert.True(sawAbsSkidPulse, "High-intensity OutRun skidding should trigger SimHub ABS skid pulses.");
        Assert.True(processed.SuspVelFL > 0.15f && processed.SuspVelRL > 0.15f,
            "High speed + skid + off-road should drive 4-corner ButtKicker suspension shakers.");
    }

    [Fact]
    public void ExternalHookUdpSource_IngestsAceCombat8AndWingCommanderPackets()
    {
        var hookSettings = new HookSettings();
        var ac8Profile = GameProfileCatalog.GetById("ace_combat_8");
        using var hook = new ExternalHookUdpSource(() => hookSettings, () => ac8Profile);

        string ac8Json1 = """{"game":"Ace Combat 8","vehicle":"F-15EX Eagle II","vehicle_id":"ac8_f15ex","in_game":true,"pitch":18.5,"roll":-42.0,"yaw":95.0,"speed_kmh":1450.0,"vx":0,"vy":0,"vz":402.7,"throttle":1.0,"boost":true,"gear":"2"}""";
        Assert.True(hook.IngestJsonPacket(ac8Json1));

        var frame = hook.Sample(0.016f);
        Assert.Equal(GameGenre.CombatJet, frame.Genre);
        Assert.Equal("ac8_f15ex", frame.VehicleId);
        Assert.Equal(18.5f, frame.PitchDegrees, 2);
        Assert.Equal(-42.0f, frame.RollDegrees, 2);
        Assert.True(frame.BoostActive);
        Assert.Equal(1450.0f, frame.SpeedKmh, 1);
    }

    [Fact]
    public void FlightModelSource_ArcadeRacingMode_SimulatesSpeedCorneringSkidAndBrakingDive()
    {
        var input = new FlightControlInput
        {
            Roll = 0.9f,      // Hard right steering wheel input
            Throttle = 1.0f,  // Full gas
            Brake = 0.0f,
            DriftHeld = true, // High gear / handbrake skid
            ActiveDeviceName = "Test Wheel",
            HasActiveDevice = true
        };

        var fakeProvider = new StaticInputProvider(input);
        var bindings = new HotasBindingSettings { ShipPresetName = "Ferrari Testarossa (OutRun)" };
        var racingProfile = GameProfileCatalog.GetById("mame_arcade_racing");

        using var src = new FlightModelTelemetrySource(fakeProvider, () => bindings, () => racingProfile);
        src.Start();

        TelemetryFrame driving = new();
        for (int i = 0; i < 180; i++)
            driving = src.Sample(1f / 60f);

        Assert.Equal(GameGenre.ArcadeRacing, driving.Genre);
        Assert.Equal("mame_outrun", driving.VehicleId);
        Assert.True(driving.SpeedKmh > 120f);
        Assert.True(driving.SkidIntensity > 0.1f);
        Assert.True(MathF.Abs(driving.LocalSwayMs2) > 2.0f);
    }

    [Fact]
    public void TransformKinematics_DetectsAndDecodesOgre3DColumnTranslationMatrix_ForRebelGalaxyOutlaw()
    {
        // Construct an Ogre3D Ogre::Matrix4 (row-major with translation in column 4: f[3]=Tx, f[7]=Ty, f[11]=Tz, bottom row [0,0,0,1])
        var rot = Matrix4x4.CreateFromYawPitchRoll(0.5f, -0.25f, 0.35f);
        float[] ogreFloats =
        [
            rot.M11, rot.M21, rot.M31,  125.5f,
            rot.M12, rot.M22, rot.M32,  -40.0f,
            rot.M13, rot.M23, rot.M33,  880.25f,
            0f,      0f,      0f,       1f
        ];

        Assert.Equal(TransformMatrixLayout.ColumnTranslation4x4, TransformKinematics.DetectLayout(ogreFloats));

        Matrix4x4 decoded = TransformKinematics.FromRawFloats(ogreFloats, TransformMatrixLayout.Auto, swapXZAxes: false);
        Assert.True(AngleMath.IsValidTransformMatrix(decoded));
        Assert.Equal(125.5f, decoded.M41, 3);
        Assert.Equal(-40.0f, decoded.M42, 3);
        Assert.Equal(880.25f, decoded.M43, 3);
        Assert.Equal(rot.M11, decoded.M11, 4);
        Assert.Equal(rot.M23, decoded.M23, 4);
    }

    [Fact]
    public void InputCorrelation_DistinguishesPlayerShipFromIndependentAiShips()
    {
        int n = 60;
        float[] playerStick = new float[n];
        float[] playerShipInvertedRate = new float[n];
        float[] aiWingmanRate = new float[n];

        for (int i = 0; i < n; i++)
        {
            float t = i * 0.1f;
            playerStick[i] = MathF.Sin(t * 1.7f) + 0.4f * MathF.Cos(t * 3.1f);
            // Player ship responds strongly (even if axis is inverted!)
            playerShipInvertedRate[i] = -playerStick[i] * 45.0f + 0.5f * MathF.Sin(t * 9f);
            // AI wingman flies an unrelated trajectory
            aiWingmanRate[i] = MathF.Cos(t * 4.3f + 1.2f) * 30.0f;
        }

        float playerCorr = TransformKinematics.ComputeAbsCorrelation(playerStick, playerShipInvertedRate);
        float aiCorr = TransformKinematics.ComputeAbsCorrelation(playerStick, aiWingmanRate);

        Assert.True(playerCorr > 0.95f, $"Expected high player correlation, got {playerCorr:F3}");
        Assert.True(aiCorr < 0.35f, $"Expected low AI correlation, got {aiCorr:F3}");
    }

    [Fact]
    public void DirectStickCueing_HoldsCleanTiltWithoutRollReversalOrGimbalFlip()
    {
        var holdRightInput = new FlightControlInput
        {
            Roll = 1.0f,
            Pitch = 0.0f,
            Yaw = 0.0f,
            Throttle = 0.7f,
            ActiveDeviceName = "Test HOTAS",
            HasActiveDevice = true
        };

        var bindings = new HotasBindingSettings { UseDirectStickCueing = true, StickResponsiveness = 0.9f };
        var rgo = GameProfileCatalog.GetById("rebel_galaxy_outlaw");
        using var src = new FlightModelTelemetrySource(new StaticInputProvider(holdRightInput), () => bindings, () => rgo);
        src.Start();

        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.1f;
        cfg.Tuning.EnableFlightAmbientRumble = false;
        using var engine = new TelemetryEngine(cfg);
        engine.EngageOutput();

        // Hold stick 100% right for 3 full seconds (180 frames) — must stay steadily banked right with zero reversal or pitch bleed!
        TelemetryFrame last = new();
        for (int i = 0; i < 180; i++)
        {
            last = engine.ProcessFrame(src.Sample(1f / 60f), 1f / 60f);
            if (i > 40)
            {
                Assert.True(last.RollDegrees > 15f, $"Roll reversed or washed out at frame {i}: {last.RollDegrees:F2}°");
                Assert.InRange(MathF.Abs(last.PitchDegrees), 0f, 0.25f);
            }
        }
    }

    [Fact]
    public void EngineRpmVibration_IsSilentAtIdle_ActiveWhileCruising_AndGunFireInjectsSurgeRecoil()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.1f;
        cfg.Tuning.EngineRpmMotionStrength = 0.6f;
        cfg.Tuning.EngineRpmIntensity = 1.0f;
        cfg.Tuning.WeaponRecoilMotionStrength = 1.0f;

        using var engine = new TelemetryEngine(cfg, () => true);
        engine.EngageOutput();

        var idleFrame = new TelemetryFrame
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

        // 1. At 0% throttle / 0 RPM -> Engine RPM Vibration must remain silent!
        TelemetryFrame idleOut = idleFrame;
        for (int i = 0; i < 40; i++)
            idleOut = engine.ProcessFrame(idleFrame, 1f / 60f);

        Assert.Equal(0f, idleOut.LocalHeaveMs2, 4);
        Assert.Equal(0f, idleOut.EngineRpm, 3);
        Assert.False(idleOut.ActiveEffects.HasFlag(ActiveOutputEffects.MotionEngineRumble));
        Assert.False(idleOut.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerEngineRpm));

        // 2. Cruising with throttle & EngineRpm -> Engine RPM Vibration activates on BOTH Motion Rig & ButtKicker!
        var cruising = idleFrame with { Throttle = 0.6f, SpeedKmh = 140f, EngineRpm = 5400f };
        float maxHeaveAbs = 0f;
        TelemetryFrame inFlight = cruising;
        for (int i = 0; i < 80; i++)
        {
            inFlight = engine.ProcessFrame(cruising, 1f / 60f);
            maxHeaveAbs = System.Math.Max(maxHeaveAbs, MathF.Abs(inFlight.LocalHeaveMs2));
        }

        Assert.True(inFlight.EngineRpm > 4000f, "Expected ButtKicker Engine RPM output while cruising.");
        Assert.True(maxHeaveAbs > 0.05f, "Expected subtle motion-rig Engine RPM micro-vibration while cruising.");
        Assert.True(inFlight.ActiveEffects.HasFlag(ActiveOutputEffects.MotionEngineRumble));
        Assert.True(inFlight.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerEngineRpm));

        // 3. Firing guns -> must inject a negative Surge recoil kick!
        var firing = cruising with { WeaponsFiring = true };
        float minSurge = 0f;
        for (int i = 0; i < 30; i++)
        {
            var f = engine.ProcessFrame(firing, 1f / 60f);
            minSurge = System.Math.Min(minSurge, f.LocalSurgeMs2);
        }

        Assert.True(minSurge < -0.5f, $"Expected negative Surge recoil kick while firing guns, got {minSurge:F3} m/s²");
    }

    [Fact]
    public void ShipInertia_StartsSmoothlyAcceleratesAndCarriesMomentumOnDirectionReversal()
    {
        var inputProvider = new MutableInputProvider(new FlightControlInput
        {
            Roll = 1.0f,
            Pitch = 0.0f,
            Yaw = 0.0f,
            Throttle = 0.65f,
            ActiveDeviceName = "Test HOTAS",
            HasActiveDevice = true
        });

        var bindings = new HotasBindingSettings
        {
            UseDirectStickCueing = true,
            StickResponsiveness = 0.75f,
            ShipInertia = 0.55f,
            ShipPresetName = "Platypus (Starter Freighter)"
        };
        var rgo = GameProfileCatalog.GetById("rebel_galaxy_outlaw");
        using var src = new FlightModelTelemetrySource(inputProvider, () => bindings, () => rgo);
        src.Start();

        const float dt = 1f / 60f;
        var f1 = src.Sample(dt);
        var f2 = src.Sample(dt);
        var f3 = src.Sample(dt);

        // 2nd-order inertia: frame 1 starts gently from rest and accelerates over early frames (S-curve start)
        Assert.True(f1.RollDegrees > 0f && f1.RollDegrees < 3.0f,
            $"Expected gentle initial launch with inertia, got {f1.RollDegrees:F2}°");
        Assert.True(f3.RollRateDegPerSec > f1.RollRateDegPerSec,
            $"Expected rotational velocity to accelerate from rest ({f1.RollRateDegPerSec:F1} -> {f3.RollRateDegPerSec:F1} deg/s)");

        // Settle into steady bank right
        TelemetryFrame steady = f3;
        for (int i = 0; i < 120; i++)
            steady = src.Sample(dt);

        Assert.True(steady.RollDegrees > 20f, $"Expected steady right bank, got {steady.RollDegrees:F2}°");

        // Snap stick hard left (-1.0) while banking right -> must decelerate smoothly before crossing zero and building speed left
        inputProvider.Current = inputProvider.Current with { Roll = -1.0f };
        var rev1 = src.Sample(dt);
        var rev2 = src.Sample(dt);
        var rev6 = rev2;
        for (int i = 0; i < 4; i++)
            rev6 = src.Sample(dt);

        Assert.True(rev1.RollDegrees > 15f,
            $"Expected ship mass to resist instant snap on reversal, got {rev1.RollDegrees:F2}°");
        Assert.True(rev6.RollRateDegPerSec < rev1.RollRateDegPerSec,
            $"Expected counter-thrust braking to accelerate smoothly toward left ({rev1.RollRateDegPerSec:F1} -> {rev6.RollRateDegPerSec:F1} deg/s)");

        TelemetryFrame settledLeft = rev6;
        for (int i = 0; i < 150; i++)
            settledLeft = src.Sample(dt);

        Assert.True(settledLeft.RollDegrees < -20f, $"Expected smooth settlement into left bank, got {settledLeft.RollDegrees:F2}°");
    }

    [Fact]
    public void Fire2MissileLaunch_TriggersHeavySurgeHeaveAndFourCornerWhooshWithCooldown()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.1f;
        cfg.Tuning.EnableFlightAmbientRumble = false;
        cfg.Tuning.EnableSuspensionHaptics = true;
        cfg.Tuning.EnableWeaponAbsHaptics = true;
        cfg.Tuning.MissileLaunchStrength = 1.0f;

        using var engine = new TelemetryEngine(cfg);
        engine.EngageOutput();

        var idle = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0.5f,
            SpeedKmh = 120f
        };

        // Ramp soft-start to 100%
        for (int i = 0; i < 20; i++)
            engine.ProcessFrame(idle, 1f / 60f);

        // Hold Fire 2 (MissileFired) for 0.60s (36 frames) — should fire ONE discrete missile launch (0.42s), then stay in cooldown until 0.75s
        var missileHeld = idle with { MissileFired = true };
        float minSurge = 0f;
        float maxHeave = 0f;
        float maxFrontSusp = 0f;
        float maxRearSusp = 0f;
        bool sawAbsThump = false;
        bool sawLaunchingFlag = false;
        bool launchingStillTrueAtHalfSec = false;

        for (int i = 0; i < 36; i++)
        {
            var f = engine.ProcessFrame(missileHeld, 1f / 60f);
            minSurge = System.Math.Min(minSurge, f.LocalSurgeMs2);
            maxHeave = System.Math.Max(maxHeave, f.LocalHeaveMs2);
            maxFrontSusp = System.Math.Max(maxFrontSusp, f.SuspVelFL);
            maxRearSusp = System.Math.Max(maxRearSusp, f.SuspVelRL);
            if (f.AbsPulse) sawAbsThump = true;
            if (f.IsMissileLaunching) sawLaunchingFlag = true;
            if (i == 32) launchingStillTrueAtHalfSec = f.IsMissileLaunching; // ~0.55s > 0.42s envelope, < 0.75s cooldown
        }

        Assert.True(sawLaunchingFlag, "Expected IsMissileLaunching HUD flag to activate on Fire 2.");
        Assert.False(sawAbsThump, "Expected zero harsh 1-bit ABS square-wave clack when smooth damped Suspension Haptics are active.");
        Assert.True(minSurge < -2.0f, $"Expected heavy negative Surge missile recoil kick, got {minSurge:F2} m/s²");
        Assert.True(maxHeave > 0.5f, $"Expected positive Heave pylon-drop thump, got {maxHeave:F2} m/s²");
        Assert.True(maxFrontSusp > 0.25f && maxRearSusp > 0.25f,
            $"Expected 4-corner ButtKicker damped missile thump/whoosh, got FL={maxFrontSusp:F2}, RL={maxRearSusp:F2}");
        Assert.False(launchingStillTrueAtHalfSec,
            "Missile launch should finish after ~0.42s and wait for its 0.75s reload cooldown rather than machine-gun pulsing.");
    }

    [Fact]
    public void AppConfig_PerShipHotasProfiles_AutosaveAndRestoreIndependentlyAcrossShipsAndDisk()
    {
        string tempConfigPath = Path.Combine(Path.GetTempPath(), $"sws_per_ship_test_{Guid.NewGuid():N}.json");
        try
        {
            var cfg = new AppConfig { ActiveGameId = "rebel_galaxy_outlaw" };

            // Configure Platypus in Rebel Galaxy Outlaw
            cfg.SwitchShipHotasProfile("rebel_galaxy_outlaw", "Platypus (Starter Freighter)", saveOutgoing: false);
            cfg.Hotas.ShipInertia = 0.72f;
            cfg.Hotas.StickResponsiveness = 0.60f;
            cfg.Hotas.Deadzone = 0.08f;
            cfg.Hotas.PrimaryFireButton = 1;
            cfg.Hotas.AuxFireButton = 6;
            cfg.SaveActiveShipHotasProfile("rebel_galaxy_outlaw");

            // Switch to Coyote -> inherits hardware buttons so user doesn't rebind from scratch, then customize independently
            bool coyoteExisted = cfg.SwitchShipHotasProfile("rebel_galaxy_outlaw", "Coyote (Heavy Fighter)", saveOutgoing: true);
            Assert.False(coyoteExisted);
            Assert.Equal(6, cfg.Hotas.AuxFireButton);

            cfg.Hotas.ShipInertia = 0.35f;
            cfg.Hotas.StickResponsiveness = 0.95f;
            cfg.Hotas.Deadzone = 0.03f;
            cfg.Hotas.AuxFireButton = 5;
            cfg.SaveActiveShipHotasProfile("rebel_galaxy_outlaw");
            cfg.Save(tempConfigPath);

            // Reload from disk and verify both ships restore their exact independent settings
            var reloaded = AppConfig.Load(tempConfigPath);
            Assert.Equal("Coyote (Heavy Fighter)", reloaded.PerGameLastShipPreset["rebel_galaxy_outlaw"]);

            Assert.True(reloaded.SwitchShipHotasProfile("rebel_galaxy_outlaw", "Platypus (Starter Freighter)", saveOutgoing: false));
            Assert.Equal(0.72f, reloaded.Hotas.ShipInertia, 3);
            Assert.Equal(0.60f, reloaded.Hotas.StickResponsiveness, 3);
            Assert.Equal(0.08f, reloaded.Hotas.Deadzone, 3);
            Assert.Equal(6, reloaded.Hotas.AuxFireButton);

            Assert.True(reloaded.SwitchShipHotasProfile("rebel_galaxy_outlaw", "Coyote (Heavy Fighter)", saveOutgoing: true));
            Assert.Equal(0.35f, reloaded.Hotas.ShipInertia, 3);
            Assert.Equal(0.95f, reloaded.Hotas.StickResponsiveness, 3);
            Assert.Equal(0.03f, reloaded.Hotas.Deadzone, 3);
            Assert.Equal(5, reloaded.Hotas.AuxFireButton);
        }
        finally
        {
            if (File.Exists(tempConfigPath))
                File.Delete(tempConfigPath);
        }
    }

    [Fact]
    public void StickFfbSynthesizer_ProducesDistinctGunRecoilMissileKickBoostAndRespectsSafetyCapAndEStop()
    {
        var synth = new StickFfbSynthesizer();
        var settings = new StickFfbSettings
        {
            Enabled = true,
            MasterGain = 0.50f,
            GunRecoilGain = 1.0f,
            MissileKickGain = 1.0f,
            BoostRumbleGain = 1.0f,
            EngineAndBuffetGain = 0.6f,
            DynamicGLoadGain = 0.0f
        };

        var idleRaw = new TelemetryFrame
        {
            Genre = GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0.5f
        };
        var idleProc = idleRaw with { IsFlightRumbleActive = false };

        // 1. Idle frame (out of game / no buttons) -> silent motors
        StickFfbCommand idleCmd = StickFfbCommand.Zero;
        for (int i = 0; i < 30; i++)
            idleCmd = synth.Synthesize(idleRaw, idleProc, settings, isEmergencyParked: false, 1f / 60f);
        Assert.False(idleCmd.IsActive);

        // 2. Machine gun (Fire 1) -> crisp periodic recoil + backward Y pulse
        var gunRaw = idleRaw with { WeaponsFiring = true };
        var gunCmd = synth.Synthesize(gunRaw, idleProc, settings, isEmergencyParked: false, 1f / 60f);
        Assert.True(gunCmd.IsActive);
        Assert.True(gunCmd.WeaponVibMagnitude > 0.15f, $"Expected gun vibration magnitude, got {gunCmd.WeaponVibMagnitude:F3}");
        Assert.InRange(gunCmd.WeaponVibFreqHz, 14f, 22f);
        Assert.True(gunCmd.ConstantForceY < -0.05f, $"Expected backward gun recoil pull, got {gunCmd.ConstantForceY:F3}");
        Assert.Contains("GUNS", gunCmd.ActiveCueSummary);

        // 3. Missile launch (Fire 2) -> stronger Phase 1 ejection kick, then Phase 2 high-freq rocket whoosh, then cooldown
        var missileRaw = idleRaw with { MissileFired = true };
        var mPhase1 = synth.Synthesize(missileRaw, idleProc, settings, isEmergencyParked: false, 1f / 60f);
        Assert.True(mPhase1.ConstantForceY < gunCmd.ConstantForceY,
            $"Expected stronger missile ejection kick than gun recoil ({mPhase1.ConstantForceY:F3} vs {gunCmd.ConstantForceY:F3})");
        Assert.Contains("MISSILE", mPhase1.ActiveCueSummary);

        StickFfbCommand mPhase2 = mPhase1;
        for (int i = 0; i < 8; i++) // advance ~133ms into rocket-motor ignition whoosh
            mPhase2 = synth.Synthesize(missileRaw, idleProc, settings, isEmergencyParked: false, 1f / 60f);
        Assert.True(mPhase2.WeaponVibFreqHz >= 30f, $"Expected high-frequency rocket ignition whoosh, got {mPhase2.WeaponVibFreqHz:F1} Hz");

        // Advance past 0.45s envelope (still inside 0.75s cooldown) -> missile stops instead of machine-gunning
        StickFfbCommand mCooldown = mPhase2;
        for (int i = 0; i < 24; i++)
            mCooldown = synth.Synthesize(missileRaw, idleProc, settings, isEmergencyParked: false, 1f / 60f);
        Assert.DoesNotContain("MISSILE", mCooldown.ActiveCueSummary);

        // 4. Hard safety ceiling even when gains maxed
        var maxed = new StickFfbSettings { Enabled = true, MasterGain = 1.0f, MissileKickGain = 2.0f, GunRecoilGain = 2.0f };
        synth.TriggerTestMissileLaunch();
        var maxCmd = synth.Synthesize(idleRaw with { WeaponsFiring = true, BoostActive = true }, idleProc, maxed, isEmergencyParked: false, 1f / 60f);
        Assert.InRange(MathF.Abs(maxCmd.ConstantForceY), 0f, 0.851f);
        Assert.InRange(maxCmd.WeaponVibMagnitude, 0f, 0.851f);

        // 5. SOFT E-STOP [F12] immediately zeros all FFB
        var eStopCmd = synth.Synthesize(gunRaw, idleProc, maxed, isEmergencyParked: true, 1f / 60f);
        Assert.False(eStopCmd.IsActive);
        Assert.Equal(0f, eStopCmd.ConstantForceY);
        Assert.Equal(0f, eStopCmd.WeaponVibMagnitude);
    }

    [Fact]
    public void NonMotionEffectSliders_DefaultToBaselineAndScaleIndependently()
    {
        var defaults = new MotionTuningSettings();
        Assert.Equal(1.0f, defaults.EngineRpmIntensity);
        Assert.Equal(1.0f, defaults.WeaponShakerIntensity);
        Assert.Equal(1.0f, defaults.MissileShakerIntensity);
        Assert.Equal(1.0f, defaults.BoostShakerIntensity);
        Assert.Equal(1.0f, defaults.DriftBuffetShakerIntensity);
        Assert.Equal(1.0f, defaults.OffRoadAndCrashShakerIntensity);

        // Verify BoostShakerIntensity & EngineRpmIntensity scale independently
        var cfgBase = new AppConfig();
        cfgBase.Tuning.SoftStartSeconds = 0.05f;
        cfgBase.Tuning.EnableFlightAmbientRumble = false;
        using var engineBase = new TelemetryEngine(cfgBase);
        engineBase.EngageOutput();

        var cfgScaled = new AppConfig();
        cfgScaled.Tuning.SoftStartSeconds = 0.05f;
        cfgScaled.Tuning.EnableFlightAmbientRumble = false;
        cfgScaled.Tuning.EngineRpmIntensity = 0.5f;
        cfgScaled.Tuning.BoostShakerIntensity = 1.8f;
        cfgScaled.Tuning.BoostSustainShakerIntensity = 1.8f;
        cfgScaled.Tuning.WeaponShakerIntensity = 0.0f;
        using var engineScaled = new TelemetryEngine(cfgScaled);
        engineScaled.EngageOutput();

        // 1. EngineRpmIntensity scales ButtKicker Engine RPM amplitude strictly linearly (without distorting live EngineRpm!)
        var cruiseOnly = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0.60f,
            EngineRpm = 5000f,
            EngineMaxRpm = 10000f
        };

        float baseEngineSum = 0f;
        float halfEngineSum = 0f;
        for (int i = 0; i < 60; i++)
        {
            var fb = engineBase.ProcessFrame(cruiseOnly, 1f / 60f);
            var fs = engineScaled.ProcessFrame(cruiseOnly, 1f / 60f);
            if (i >= 30)
            {
                baseEngineSum += fb.SuspVelRL;
                halfEngineSum += fs.SuspVelRL;
            }
        }
        Assert.True(baseEngineSum > 2.0f, $"Expected active ButtKicker Engine RPM wave, got sum {baseEngineSum:F3}");
        Assert.Equal(baseEngineSum * 0.5f, halfEngineSum, 2);

        // 2. BoostSustainShakerIntensity scales independently (isolate from EngineRpmIntensity tested above)
        var boostAndFire = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsDataValid = true,
            EngineRpm = 0f,
            EngineMaxRpm = 8000f,
            BoostActive = true,
            WeaponsFiring = true
        };

        TelemetryFrame fBase = boostAndFire;
        TelemetryFrame fScaled = boostAndFire;
        for (int i = 0; i < 20; i++)
        {
            fBase = engineBase.ProcessFrame(boostAndFire, 1f / 60f);
            fScaled = engineScaled.ProcessFrame(boostAndFire, 1f / 60f);
        }

        Assert.True(fScaled.SuspVelRL > fBase.SuspVelRL * 1.4f,
            $"Expected BoostSustainShakerIntensity=1.8x to increase rear boost shaker ({fBase.SuspVelRL:F3} -> {fScaled.SuspVelRL:F3})");
        Assert.True(fScaled.SuspVelFL > fBase.SuspVelFL * 1.4f);
    }

    [Fact]
    public void RebelGalaxyOutlaw_DefaultsToHotasWithInvertPitchAndRoll_AndMigratesLegacyConfig()
    {
        var rgo = GameProfileCatalog.GetById("rebel_galaxy_outlaw");
        Assert.Equal(TelemetrySourceMode.ControllerPhysics, rgo.RecommendedSource);
        Assert.True(rgo.DefaultInvertPitch);
        Assert.True(rgo.DefaultInvertRoll);

        // Fresh ship initialization for RGO applies Invert Pitch & Roll = true by default
        var fresh = new AppConfig();
        fresh.SwitchShipHotasProfile(rgo.Id, "Platypus", saveOutgoing: false, rgo.DefaultInvertPitch, rgo.DefaultInvertRoll);
        Assert.True(fresh.Hotas.InvertPitchAxis);
        Assert.True(fresh.Hotas.InvertRollAxis);

        // Legacy v2.6 config without ConfigSchemaVersion migrates RGO back to ControllerPhysics + Invert Pitch/Roll once
        string tempPath = Path.Combine(Path.GetTempPath(), $"mf_legacy_rgo_{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempPath, """
            {
              "ActiveGameId": "rebel_galaxy_outlaw",
              "ActiveSource": 1,
              "PerGameConnectionModes": { "rebel_galaxy_outlaw": 1 },
              "Hotas": { "InvertPitchAxis": false, "InvertRollAxis": false, "ShipPresetName": "Platypus" }
            }
            """);

            var migrated = AppConfig.Load(tempPath);
            Assert.Equal(AppConfig.CurrentSchemaVersion, migrated.ConfigSchemaVersion);
            Assert.Equal(TelemetrySourceMode.ControllerPhysics, migrated.PerGameConnectionModes["rebel_galaxy_outlaw"]);
            Assert.Equal(TelemetrySourceMode.ControllerPhysics, migrated.ActiveSource);
            Assert.True(migrated.Hotas.InvertPitchAxis);
            Assert.True(migrated.Hotas.InvertRollAxis);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    [Fact]
    public void GameProfileCatalog_MatchRunningProcesses_DetectsSupportedGames()
    {
        var rgo = GameProfileCatalog.MatchRunningProcesses(["explorer", "RebelGalaxyOutlaw.exe", "discord"]);
        Assert.NotNull(rgo);
        Assert.Equal("rebel_galaxy_outlaw", rgo!.Id);

        var rgoShort = GameProfileCatalog.MatchRunningProcesses(["RGO_x64"]);
        Assert.NotNull(rgoShort);
        Assert.Equal("rebel_galaxy_outlaw", rgoShort!.Id);

        var mame = GameProfileCatalog.MatchRunningProcesses(["chrome", "mame64.exe"]);
        Assert.NotNull(mame);
        Assert.Equal("mame_arcade_racing", mame!.Id);

        var ac8 = GameProfileCatalog.MatchRunningProcesses(["AceCombat8-Win64-Shipping"]);
        Assert.NotNull(ac8);
        Assert.Equal("ace_combat_8", ac8!.Id);

        Assert.Null(GameProfileCatalog.MatchRunningProcesses(["explorer", "notepad", "SimHubWPF"]));
    }

    [Fact]
    public void AudioTransientAnalyzer_DetectsDirectionalImpactSpikes_AndAdaptsToSteadyBackground()
    {
        var analyzer = new SquadronsTelemetry.Core.Impact.AudioTransientAnalyzer();
        const int sr = 48000;
        float[] chunk = new float[2048 * 2]; // stereo ~42 ms

        // 1. Feed 2 seconds of steady moderate background drone (music/engine) -> adaptive floor rises so score stays low
        SquadronsTelemetry.Core.Impact.AudioTransientReading steady = default;
        for (int c = 0; c < 50; c++)
        {
            for (int i = 0; i < 2048; i++)
            {
                float t = (c * 2048 + i) / (float)sr;
                float s = 0.08f * MathF.Sin(2f * MathF.PI * 80f * t);
                chunk[i * 2] = s;
                chunk[i * 2 + 1] = s;
            }
            steady = analyzer.ProcessPcmSamples(chunk, 2, sr);
        }
        Assert.True(steady.TransientScore01 < 0.20f, $"Steady background drone should not spike, got {steady.TransientScore01:F3}");

        // 2. Inject sudden loud left-side explosion/shield hit (sub-bass 75 Hz + metallic crack 650 Hz on LEFT channel)
        for (int i = 0; i < 2048; i++)
        {
            float t = i / (float)sr;
            float burst = 0.85f * MathF.Sin(2f * MathF.PI * 75f * t) + 0.55f * MathF.Sin(2f * MathF.PI * 650f * t);
            chunk[i * 2] = burst;         // strong Left channel hit
            chunk[i * 2 + 1] = burst * 0.2f;
        }
        var hit = analyzer.ProcessPcmSamples(chunk, 2, sr);
        Assert.True(hit.TransientScore01 > 0.55f, $"Expected strong impact transient spike, got {hit.TransientScore01:F3}");
        Assert.True(hit.StereoDirectionX > 0.3f, $"Left-side hit should push right (+X), got {hit.StereoDirectionX:F3}");
    }

    [Fact]
    public void ScreenImpactAnalyzer_DetectsDirectionalRedEdgeFlash_AndShieldBarDrops()
    {
        var screen = new SquadronsTelemetry.Core.Impact.ScreenImpactAnalyzer();
        const int w = 64, h = 36;
        byte[] bgra = new byte[w * h * 4];

        // 1. Dark space baseline
        for (int i = 0; i < 10; i++)
            screen.AnalyzeEdgeGrid(bgra, w, h);

        // 2. Flash bright red damage vignette along the LEFT edge
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < 10; x++)
            {
                int o = (y * w + x) * 4;
                bgra[o] = 15;     // B
                bgra[o + 1] = 20; // G
                bgra[o + 2] = 240;// R
                bgra[o + 3] = 255;
            }
        }
        screen.AnalyzeEdgeGrid(bgra, w, h);
        var flashReading = screen.SampleAndDecay(0.04f);
        Assert.True(flashReading.EdgeFlashScore01 > 0.35f, $"Expected red edge flash detection, got {flashReading.EdgeFlashScore01:F3}");
        Assert.True(flashReading.DirectionX > 0.4f, $"Left-edge flash should kick right (+X), got {flashReading.DirectionX:F3}");

        // 3. Shield Bar Watcher: 100% cyan bar -> drops to 65% -> detects ~35% drop; pitch-black transition does NOT false-trigger
        const int sw = 100, sh = 10;
        byte[] bar = new byte[sw * sh * 4];
        void FillBar(int litCols)
        {
            Array.Clear(bar);
            for (int y = 0; y < sh; y++)
                for (int x = 0; x < litCols; x++)
                {
                    int o = (y * sw + x) * 4;
                    bar[o] = 240; bar[o + 1] = 200; bar[o + 2] = 40; bar[o + 3] = 255; // Bright cyan shield
                }
        }

        FillBar(100);
        for (int i = 0; i < 5; i++) screen.AnalyzeShieldBar(bar, sw, sh);
        var full = screen.SampleAndDecay(0.04f);
        Assert.True(full.HasShieldBarReading);
        Assert.True(full.ShieldFill01 > 0.95f);

        // Take hit -> shield drops to 65%
        FillBar(65);
        screen.AnalyzeShieldBar(bar, sw, sh);
        screen.AnalyzeShieldBar(bar, sw, sh);
        var dropped = screen.SampleAndDecay(0.04f);
        Assert.True(dropped.ShieldDropAmount01 > 0.15f, $"Expected shield drop detection, got {dropped.ShieldDropAmount01:F3}");

        // Sudden pitch-black loading screen -> rejected without false hit
        Array.Clear(bar);
        screen.AnalyzeShieldBar(bar, sw, sh);
        var black = screen.SampleAndDecay(0.04f);
        Assert.Equal(0f, black.ShieldDropAmount01, 3);
    }

    [Fact]
    public void HybridImpactDetector_SuppressesSelfFire_ConfirmsHybridHit_AndDrivesMotionButtKickerAndMozaFfb()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.EnableFlightAmbientRumble = false;
        cfg.Impact.Enabled = true;
        cfg.Impact.Mode = ImpactDetectionMode.AudioOnly;
        cfg.Impact.RequireGameFocus = true;
        cfg.Impact.SuppressDuringSelfFire = true;
        cfg.Impact.AudioSensitivity = 0.75f;
        cfg.Impact.MotionHitStrength = 1.0f;
        cfg.Impact.ButtKickerHitStrength = 1.0f;
        cfg.Impact.StickFfbHitStrength = 1.0f;

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        var idle = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0.5f
        };

        // Warm soft start
        for (int i = 0; i < 15; i++)
            engine.ProcessFrame(idle, 1f / 60f);

        // Helper to push a loud stereo audio impact burst
        void InjectAudioBurst()
        {
            float[] buf = new float[2048 * 2];
            for (int i = 0; i < 2048; i++)
            {
                float t = i / 48000f;
                float s = 0.9f * MathF.Sin(2f * MathF.PI * 80f * t) + 0.5f * MathF.Sin(2f * MathF.PI * 600f * t);
                buf[i * 2] = s;
                buf[i * 2 + 1] = s * 0.25f;
            }
            engine.ImpactDetector.Audio.ProcessPcmSamples(buf, 2, 48000);
        }

        // 1. While firing own guns -> audio burst must be SUPPRESSED by Self-Fire Sidechain Gate!
        InjectAudioBurst();
        var selfFireFrame = engine.ProcessFrame(idle with { WeaponsFiring = true }, 1f / 60f);
        Assert.Equal(0f, selfFireFrame.HitImpactIntensity, 3);
        Assert.True(engine.LatestImpactState.IsSelfFireSuppressed);

        // Wait out 0.30s self-fire suppression window
        for (int i = 0; i < 25; i++)
            engine.ProcessFrame(idle, 1f / 60f);

        // 2. Now inject incoming enemy impact while NOT firing -> triggers Motion Surge/Sway, ButtKicker & MOZA AB9 FFB!
        InjectAudioBurst();
        TelemetryFrame hitFrame = idle;
        TelemetryFrame peakHitFrame = idle;
        float peakHitSuspFL = 0f, peakHitSuspRL = 0f;
        for (int i = 0; i < 5; i++)
        {
            hitFrame = engine.ProcessFrame(idle, 1f / 60f);
            if (hitFrame.HitImpactIntensity > peakHitFrame.HitImpactIntensity)
                peakHitFrame = hitFrame;
            peakHitSuspFL = System.Math.Max(peakHitSuspFL, hitFrame.SuspVelFL);
            peakHitSuspRL = System.Math.Max(peakHitSuspRL, hitFrame.SuspVelRL);
        }

        Assert.True(peakHitFrame.HitImpactIntensity > 0.35f, $"Expected active hit envelope, got {peakHitFrame.HitImpactIntensity:F3}");
        Assert.True(hitFrame.LocalSurgeMs2 < -1.0f, $"Expected backward Surge hit jolt, got {hitFrame.LocalSurgeMs2:F2} m/s²");
        Assert.True(peakHitSuspFL > 0.25f && peakHitSuspRL > 0.25f,
            $"Expected 4-corner ButtKicker hit thump (peak FL={peakHitSuspFL:F3}, RL={peakHitSuspRL:F3}).");

        var ffbSynth = new StickFfbSynthesizer();
        var ffbSettings = new StickFfbSettings { Enabled = true, MasterGain = 0.6f };
        var ffbCmd = ffbSynth.Synthesize(idle, peakHitFrame, ffbSettings, isEmergencyParked: false, 0.2f, cfg.Impact.StickFfbHitStrength);
        Assert.True(ffbCmd.IsActive);
        Assert.Contains("HIT IMPACT", ffbCmd.ActiveCueSummary);
        Assert.True(ffbCmd.WeaponVibMagnitude > 0.10f);
    }

    [Fact]
    public void StickFfbSynthesizer_StopsAllGameplaySignalsWhenMotionDisabled()
    {
        var synth = new StickFfbSynthesizer();
        var settings = new StickFfbSettings
        {
            Enabled = true,
            MasterGain = 0.8f
        };

        var activeFrame = new TelemetryFrame
        {
            IsSessionRunning = true,
            IsDataValid = true,
            WeaponsFiring = true,
            MissileFired = true,
            IsMissileLaunching = true,
            BoostActive = true,
            Throttle = 0.9f,
            EngineRpm = 7200f,
            EngineMaxRpm = 8000f,
            HitImpactIntensity = 0.9f,
            LocalSurgeMs2 = 18f,
            LocalSwayMs2 = 12f
        };

        // When Motion is NOT enabled (Standby / StoppingToFlat), NO gameplay signals may be sent to MOZA AB9!
        var standbyCmd = synth.Synthesize(
            activeFrame, activeFrame, settings,
            isEmergencyParked: false,
            dt: 0.016f,
            hitImpactStrength: 1.0f,
            motionEnabled: false);

        Assert.False(standbyCmd.IsActive);
        Assert.Equal(0f, standbyCmd.ConstantForceX, 4);
        Assert.Equal(0f, standbyCmd.ConstantForceY, 4);
        Assert.Equal(0f, standbyCmd.WeaponVibMagnitude, 4);
        Assert.Equal(0f, standbyCmd.EngineVibMagnitude, 4);

        // Once Motion IS enabled (START MOTION clicked), AB9 signals come alive immediately!
        StickFfbCommand liveCmd = StickFfbCommand.Zero;
        for (int i = 0; i < 15; i++)
        {
            liveCmd = synth.Synthesize(
                activeFrame, activeFrame, settings,
                isEmergencyParked: false,
                dt: 0.016f,
                hitImpactStrength: 1.0f,
                motionEnabled: true);
        }

        Assert.True(liveCmd.IsActive);
        Assert.True(liveCmd.WeaponVibMagnitude > 0.1f);
    }

    [Fact]
    public void HotasBindingSettings_KeyAndButtonBindings_FormatAndPersistPerShip()
    {
        Assert.Equal("Btn #5", HotasBindingSettings.FormatBindingDisplay(joyButton: 5, keyVk: 0x20, joyIndexOverride: -1, primaryJoyIndex: 0));
        Assert.Equal("J1: Btn #4", HotasBindingSettings.FormatBindingDisplay(joyButton: 4, keyVk: 0x10, joyIndexOverride: 1, primaryJoyIndex: 0));
        Assert.Equal("STECS: Btn #47", HotasBindingSettings.FormatBindingDisplay(joyButton: 47, keyVk: 0, deviceName: "VKBsim STECS THROTTLE MAX"));
        Assert.Equal("STECS: Hat1 Up", HotasBindingSettings.FormatBindingDisplay(joyButton: 129, keyVk: 0, deviceName: "VKBsim STECS THROTTLE MAX"));
        Assert.Equal("STECS: Axis Rz+", HotasBindingSettings.FormatBindingDisplay(joyButton: 155, keyVk: 0, deviceName: "VKBsim STECS THROTTLE MAX"));
        Assert.Equal("STECS: Slider1-", HotasBindingSettings.FormatBindingDisplay(joyButton: 158, keyVk: 0, deviceName: "VKBsim STECS THROTTLE MAX"));
        Assert.Equal("AB9: Btn #1", HotasBindingSettings.FormatBindingDisplay(joyButton: 1, keyVk: 0, deviceName: "MOZA AB9 FFB Base"));
        Assert.Equal("Key: Space", HotasBindingSettings.FormatBindingDisplay(joyButton: 0, keyVk: 0x20));
        Assert.Equal("Key: M", HotasBindingSettings.FormatBindingDisplay(joyButton: 0, keyVk: 0x4D));
        Assert.Equal("Unbound", HotasBindingSettings.FormatBindingDisplay(joyButton: 0, keyVk: 0));

        var cfg = new AppConfig();
        cfg.SwitchShipHotasProfile("rebel_galaxy_outlaw", "Sandhawk", saveOutgoing: false);
        cfg.Hotas.PrimaryFireButton = 1;
        cfg.Hotas.PrimaryFireDeviceId = "11111111-1111-1111-1111-111111111111";
        cfg.Hotas.PrimaryFireDeviceName = "MOZA AB9 FFB Base";
        cfg.Hotas.BoostButton = 47; // High button on VKB STECS (>32, DirectInput8 only!)
        cfg.Hotas.BoostDeviceId = "22222222-2222-2222-2222-222222222222";
        cfg.Hotas.BoostDeviceName = "VKBsim STECS THROTTLE MAX";
        cfg.Hotas.DriftButton = 129; // POV Hat1 Up on VKB STECS
        cfg.Hotas.DriftDeviceId = "22222222-2222-2222-2222-222222222222";
        cfg.Hotas.DriftDeviceName = "VKBsim STECS THROTTLE MAX";
        cfg.Hotas.AuxFireButton = 0;
        cfg.Hotas.AuxFireKeyVk = 0x4D; // Key: M for missiles!
        cfg.SaveActiveShipHotasProfile("rebel_galaxy_outlaw");

        // Switch to Coyote and configure differently
        cfg.SwitchShipHotasProfile("rebel_galaxy_outlaw", "Coyote", saveOutgoing: true);
        cfg.Hotas.PrimaryFireButton = 2;
        cfg.Hotas.BoostButton = 12;
        cfg.Hotas.BoostDeviceId = string.Empty;
        cfg.Hotas.BoostDeviceName = string.Empty;
        cfg.Hotas.AuxFireButton = 2;
        cfg.Hotas.AuxFireKeyVk = 0x46;
        cfg.SaveActiveShipHotasProfile("rebel_galaxy_outlaw");

        // Switch back to Sandhawk and verify every AB9 / VKB STECS / POV / Keyboard binding restored
        bool restored = cfg.SwitchShipHotasProfile("rebel_galaxy_outlaw", "Sandhawk", saveOutgoing: true);
        Assert.True(restored);
        Assert.Equal(1, cfg.Hotas.PrimaryFireButton);
        Assert.Equal("MOZA AB9 FFB Base", cfg.Hotas.PrimaryFireDeviceName);
        Assert.Equal(47, cfg.Hotas.BoostButton);
        Assert.Equal("22222222-2222-2222-2222-222222222222", cfg.Hotas.BoostDeviceId);
        Assert.Equal("VKBsim STECS THROTTLE MAX", cfg.Hotas.BoostDeviceName);
        Assert.Equal(129, cfg.Hotas.DriftButton);
        Assert.Equal(0, cfg.Hotas.AuxFireButton);
        Assert.Equal(0x4D, cfg.Hotas.AuxFireKeyVk);
    }

    [Fact]
    public void EngineRpmMotionVibration_IsZeroAtIdle_FasterFrequency_SwellsOnAccel_DipsOnDecel_AndReturnsToBaseline()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.HeaveGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.EngineRpmMotionStrength = 1.0f;
        cfg.Tuning.EngineRpmIntensity = 1.0f;

        using var engine = new TelemetryEngine(cfg, () => true);
        engine.EngageOutput();

        TelemetryFrame MakeFrame(float throttle) => new()
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = throttle,
            EngineRpm = throttle <= 0.02f ? 0f : 1200f + throttle * 6600f,
            EngineMaxRpm = 10000f
        };

        const float dt = 0.01f; // 100 Hz

        // 1. At 0% throttle -> ZERO motion micro-vibration and ZERO ButtKicker Engine RPM!
        TelemetryFrame idleOut = MakeFrame(0f);
        float maxIdleHeave = 0f;
        for (int i = 0; i < 80; i++)
        {
            idleOut = engine.ProcessFrame(MakeFrame(0f), dt);
            maxIdleHeave = System.Math.Max(maxIdleHeave, MathF.Abs(idleOut.LocalHeaveMs2));
        }
        Assert.Equal(0f, maxIdleHeave, 4);
        Assert.Equal(0f, idleOut.EngineRpm, 4);
        Assert.False(idleOut.ActiveEffects.HasFlag(ActiveOutputEffects.MotionEngineRumble));

        // 2. Steady 50% throttle -> crisp oscillation (>=9 Hz => >=18 zero crossings per sec)
        for (int i = 0; i < 120; i++)
            engine.ProcessFrame(MakeFrame(0.50f), dt);

        int zeroCrossings = 0;
        float prevSign = 0f;
        float steady50SumSq = 0f;
        for (int i = 0; i < 100; i++) // 1.0 second window
        {
            var f = engine.ProcessFrame(MakeFrame(0.50f), dt);
            steady50SumSq += f.LocalHeaveMs2 * f.LocalHeaveMs2;
            float sign = MathF.Sign(f.LocalHeaveMs2);
            if (prevSign != 0f && sign != 0f && sign != prevSign)
                zeroCrossings++;
            if (sign != 0f)
                prevSign = sign;
        }
        float steady50Rms = MathF.Sqrt(steady50SumSq / 100f);
        Assert.True(zeroCrossings >= 14, $"Expected crisp engine frequency (>=7 Hz => >=14 zero crossings/sec), got {zeroCrossings}");
        Assert.True(steady50Rms > 0.35f, $"Expected clear steady 50% Engine RPM RMS for physical rig actuators, got {steady50Rms:F3}");
        Assert.Equal("STECS: Axis Z", HotasBindingSettings.FormatThrottleBindingDisplay("VKBsim STECS THROTTLE MAX", 2));

        // 3. Accelerating smoothly across 50% (0.35 -> 0.65) -> average vibration must EXCEED steady 50% baseline!
        for (int i = 0; i < 120; i++)
            engine.ProcessFrame(MakeFrame(0.35f), dt);

        float accelSumSq = 0f;
        for (int i = 0; i < 40; i++) // 0.35 -> 0.65 over 0.4s (centered at 0.50)
        {
            float thr = 0.35f + (0.30f * i / 39f);
            var f = engine.ProcessFrame(MakeFrame(thr), dt);
            accelSumSq += f.LocalHeaveMs2 * f.LocalHeaveMs2;
        }
        float accelRms = MathF.Sqrt(accelSumSq / 40f);
        Assert.True(accelRms > steady50Rms * 1.15f,
            $"Expected accelerating Engine RPM RMS ({accelRms:F3}) to exceed steady 50% baseline ({steady50Rms:F3})");

        // 4. Decelerating smoothly across 50% (0.65 -> 0.35) -> average vibration must DIP BELOW steady 50% baseline!
        for (int i = 0; i < 120; i++)
            engine.ProcessFrame(MakeFrame(0.65f), dt);

        float decelSumSq = 0f;
        for (int i = 0; i < 40; i++) // 0.65 -> 0.35 over 0.4s (centered at 0.50)
        {
            float thr = 0.65f - (0.30f * i / 39f);
            var f = engine.ProcessFrame(MakeFrame(thr), dt);
            decelSumSq += f.LocalHeaveMs2 * f.LocalHeaveMs2;
        }
        float decelRms = MathF.Sqrt(decelSumSq / 40f);
        Assert.True(decelRms < steady50Rms * 0.88f,
            $"Expected decelerating Engine RPM RMS ({decelRms:F3}) to dip below steady 50% baseline ({steady50Rms:F3})");

        // 5. Stop moving throttle at 50% -> smoothly settles right back to the 50% steady baseline!
        for (int i = 0; i < 150; i++)
            engine.ProcessFrame(MakeFrame(0.50f), dt);

        float settledSumSq = 0f;
        for (int i = 0; i < 100; i++)
        {
            var f = engine.ProcessFrame(MakeFrame(0.50f), dt);
            settledSumSq += f.LocalHeaveMs2 * f.LocalHeaveMs2;
        }
        float settledRms = MathF.Sqrt(settledSumSq / 100f);
        Assert.InRange(settledRms, steady50Rms * 0.90f, steady50Rms * 1.10f);
    }

    [Fact]
    public void PerOutputEffectIndependence_AllowsEffectsOnButtKickerAndStickWhileOffOnMotionRig()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.05f;

        // Example requested by user: Engine RPM Vibration & Missiles OFF (0.00x) on Motion Rig,
        // but ON for ButtKicker AND MOZA AB9 Stick FFB!
        cfg.Tuning.EngineRpmMotionStrength = 0.0f;
        cfg.Tuning.EngineRpmIntensity = 1.0f;
        cfg.Tuning.MissileLaunchStrength = 0.0f;
        cfg.Tuning.MissileShakerIntensity = 1.0f;
        cfg.Tuning.HapticsStrength = 1.0f;

        cfg.StickFfb.Enabled = true;
        cfg.StickFfb.MasterGain = 0.60f;
        cfg.StickFfb.EngineAndBuffetGain = 0.80f;
        cfg.StickFfb.BuffetGain = 0.0f;
        cfg.StickFfb.MissileKickGain = 1.0f;

        using var engine = new TelemetryEngine(cfg, () => true);
        var synth = new StickFfbSynthesizer();
        engine.EngageOutput();

        const float dt = 0.01f;
        var steadyFlightRaw = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0.70f,
            EngineRpm = 6200f,
            EngineMaxRpm = 10000f
        };

        // 1. Settle steady flight: Motion Rig heave/sway = EXACT 0, ButtKicker EngineRpm > 0, Stick FFB Engine RPM > 0
        TelemetryFrame processed = steadyFlightRaw;
        StickFfbCommand ffb = StickFfbCommand.Zero;
        for (int i = 0; i < 100; i++)
        {
            processed = engine.ProcessFrame(steadyFlightRaw, dt);
            ffb = synth.Synthesize(steadyFlightRaw, processed, cfg.StickFfb, isEmergencyParked: false, dt, motionEnabled: true);
        }

        Assert.Equal(0f, processed.LocalHeaveMs2, 4);
        Assert.Equal(0f, processed.LocalSwayMs2, 4);
        Assert.True(processed.EngineRpm > 5000f, $"Expected ButtKicker Engine RPM even with Motion Rig Engine RPM at 0.00x, got {processed.EngineRpm:F0}");
        Assert.True(ffb.EngineVibMagnitude > 0.01f, $"Expected Stick FFB Engine RPM vibration even with Motion Rig at 0.00x, got {ffb.EngineVibMagnitude:F3}");
        Assert.Contains("ENGINE RPM", ffb.ActiveCueSummary);
        Assert.False(processed.ActiveEffects.HasFlag(ActiveOutputEffects.MotionEngineRumble));
        Assert.True(processed.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerEngineRpm));
        Assert.True(ffb.ActiveEffects.HasFlag(ActiveStickFfbEffects.EngineHum));

        // 2. Fire missile with Motion Rig MissileLaunchStrength = 0.00x -> Motion Rig surge/heave = 0, ButtKicker & Stick FFB BOTH fire!
        var missileRaw = steadyFlightRaw with { MissileFired = true };
        var missileProc = engine.ProcessFrame(missileRaw, dt);
        var missileProcPeak = engine.ProcessFrame(missileRaw, dt); // Frame 2 reaches smooth 18 ms attack peak
        var missileFfb = synth.Synthesize(missileRaw, missileProc, cfg.StickFfb, isEmergencyParked: false, dt, motionEnabled: true);

        Assert.Equal(0f, missileProc.LocalSurgeMs2, 4);
        Assert.Equal(0f, missileProc.LocalHeaveMs2, 4);
        Assert.False(missileProc.AbsPulse, "Expected zero raw 1-bit ABS clack when smooth damped Suspension Haptics are active.");
        Assert.True(missileProcPeak.SuspVelFL > 0.30f, $"Expected ButtKicker damped missile shaker even when Motion Rig missile kick is 0.00x, got {missileProcPeak.SuspVelFL:F3}");
        Assert.True(missileFfb.WeaponVibMagnitude > 0.10f, "Expected Stick FFB missile kick even when Motion Rig missile kick is 0.00x");
        Assert.Contains("MISSILE", missileFfb.ActiveCueSummary);
        Assert.False(missileProc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionMissileKick));
        Assert.True(missileProc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerMissileShaker));
        Assert.True(missileFfb.ActiveEffects.HasFlag(ActiveStickFfbEffects.MissileKick));

        // 3. Stick FFB Engine RPM (0.00x) vs Drift/High-G Buffet (1.00x) are independently decoupled!
        cfg.StickFfb.EngineAndBuffetGain = 0.0f;
        cfg.StickFfb.BuffetGain = 1.0f;
        var steadyNoHumFfb = synth.Synthesize(steadyFlightRaw, processed, cfg.StickFfb, isEmergencyParked: false, dt, motionEnabled: true);
        Assert.Equal(0f, steadyNoHumFfb.EngineVibMagnitude, 4);
        Assert.False(steadyNoHumFfb.ActiveEffects.HasFlag(ActiveStickFfbEffects.EngineHum));

        var driftRaw = steadyFlightRaw with { DriftActive = true };
        var driftFfb = synth.Synthesize(driftRaw, processed, cfg.StickFfb, isEmergencyParked: false, dt, motionEnabled: true);
        Assert.True(driftFfb.EngineVibMagnitude > 0.05f, "Expected independent Stick FFB Drift/High-G buffet when Engine RPM is 0.00x");
        Assert.Contains("BUFFET", driftFfb.ActiveCueSummary);
        Assert.True(driftFfb.ActiveEffects.HasFlag(ActiveStickFfbEffects.DriftSkidBuffet));
        Assert.False(driftFfb.ActiveEffects.HasFlag(ActiveStickFfbEffects.EngineHum));
    }

    [Fact]
    public void AfterburnerTwoPhase_TightDeterministicHandoff_AndIndependentKickVsSustainSliders()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.02f;
        cfg.Tuning.EngineRpmMotionStrength = 0.0f;
        cfg.Tuning.BoostMotionStrength = 1.0f;
        cfg.Tuning.BoostSustainMotionStrength = 1.0f;
        cfg.Tuning.BoostShakerIntensity = 1.0f;
        cfg.Tuning.BoostSustainShakerIntensity = 1.0f;
        cfg.Tuning.HapticsStrength = 1.0f;

        cfg.StickFfb.Enabled = true;
        cfg.StickFfb.MasterGain = 0.60f;
        cfg.StickFfb.EngineAndBuffetGain = 0.0f;
        cfg.StickFfb.BoostRumbleGain = 1.0f;
        cfg.StickFfb.BoostSustainGain = 1.0f;

        using var engine = new TelemetryEngine(cfg, () => true);
        var synth = new StickFfbSynthesizer();
        engine.EngageOutput();

        const float dt = 0.01f; // 100 Hz
        var baseFrame = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0.5f,
            EngineRpm = 0f,
            EngineMaxRpm = 10000f,
            BoostActive = false
        };

        // Warm up soft-start
        for (int i = 0; i < 10; i++)
        {
            var p = engine.ProcessFrame(baseFrame, dt);
            synth.Synthesize(baseFrame, p, cfg.StickFfb, false, dt, motionEnabled: true);
        }

        // 1. t = 0.02s into afterburner -> Phase 1 Kick active across all 3 devices, Sustain not yet active
        var boostFrame = baseFrame with { BoostActive = true };
        TelemetryFrame kickProc = baseFrame;
        StickFfbCommand kickFfb = StickFfbCommand.Zero;
        for (int i = 0; i < 2; i++)
        {
            kickProc = engine.ProcessFrame(boostFrame, dt);
            kickFfb = synth.Synthesize(boostFrame, kickProc, cfg.StickFfb, false, dt, motionEnabled: true);
        }

        Assert.True(kickProc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionBoostKick));
        Assert.True(kickProc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerBoostShaker));
        Assert.True(kickFfb.ActiveEffects.HasFlag(ActiveStickFfbEffects.BoostRoar));
        Assert.False(kickProc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionBoostSustain));
        Assert.False(kickProc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerBoostSustain));

        // 2. t = 0.22s into afterburner (tight deterministic handoff finished!) -> Phase 1 Kick done, Phase 2 Sustain active on all 3!
        TelemetryFrame sustainProc = kickProc;
        StickFfbCommand sustainFfb = kickFfb;
        float maxSustainHeave = 0f;
        for (int i = 0; i < 20; i++)
        {
            sustainProc = engine.ProcessFrame(boostFrame, dt);
            sustainFfb = synth.Synthesize(boostFrame, sustainProc, cfg.StickFfb, false, dt, motionEnabled: true);
            if (i >= 15)
                maxSustainHeave = System.Math.Max(maxSustainHeave, MathF.Abs(sustainProc.LocalHeaveMs2));
        }

        Assert.False(sustainProc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionBoostKick));
        Assert.True(sustainProc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionBoostSustain));
        Assert.True(sustainProc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerBoostSustain));
        Assert.True(sustainFfb.ActiveEffects.HasFlag(ActiveStickFfbEffects.BoostSustain));
        Assert.True(maxSustainHeave > 0.20f, $"Expected Motion Rig afterburner sustain vibration, got {maxSustainHeave:F3}");
        Assert.True(sustainProc.SuspVelRL > 0.12f, $"Expected ButtKicker afterburner sustain shaker, got {sustainProc.SuspVelRL:F3}");
        Assert.True(sustainFfb.EngineVibMagnitude > 0.05f, $"Expected Stick FFB afterburner sustain vibration, got {sustainFfb.EngineVibMagnitude:F3}");

        // 3. Dial Afterburner Sustain Vibration to 0.00x on all 3 devices -> EXACT ZERO sustain vibration while still holding afterburner!
        cfg.Tuning.BoostSustainMotionStrength = 0.0f;
        cfg.Tuning.BoostSustainShakerIntensity = 0.0f;
        cfg.StickFfb.BoostSustainGain = 0.0f;

        TelemetryFrame zeroSustainProc = sustainProc;
        StickFfbCommand zeroSustainFfb = sustainFfb;
        for (int i = 0; i < 30; i++)
        {
            zeroSustainProc = engine.ProcessFrame(boostFrame, dt);
            zeroSustainFfb = synth.Synthesize(boostFrame, zeroSustainProc, cfg.StickFfb, false, dt, motionEnabled: true);
        }

        Assert.Equal(0f, zeroSustainProc.LocalHeaveMs2, 3);
        Assert.Equal(0f, zeroSustainProc.LocalSwayMs2, 3);
        Assert.Equal(0f, zeroSustainProc.SuspVelRL, 3);
        Assert.Equal(0f, zeroSustainFfb.EngineVibMagnitude, 3);
        Assert.False(zeroSustainProc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionBoostSustain));
        Assert.False(zeroSustainProc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerBoostSustain));
        Assert.False(zeroSustainFfb.ActiveEffects.HasFlag(ActiveStickFfbEffects.BoostSustain));
    }

    [Fact]
    public void AfterburnerContinuousHold_NeverRetriggersKick_NoFlightGroundSpeed_AndFullThrottleRpmNeverStops()
    {
        var inputProvider = new MutableInputProvider(new FlightControlInput
        {
            Throttle = 1.0f,
            BoostHeld = false,
            HasActiveDevice = true,
            ActiveDeviceName = "VKBsim STECS + MOZA AB9"
        });
        var bindings = new HotasBindingSettings { ShipPresetName = "Sandhawk" };
        var rgoProfile = GameProfileCatalog.GetById("rebel_galaxy_outlaw");
        using var src = new FlightModelTelemetrySource(inputProvider, () => bindings, () => rgoProfile);
        src.Start();

        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 0.60f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.EngineRpmMotionStrength = 0.80f;
        cfg.Tuning.EngineRpmIntensity = 1.50f;
        cfg.Tuning.BoostMotionStrength = 1.0f;
        cfg.Tuning.BoostSustainMotionStrength = 1.0f;
        cfg.Tuning.BoostShakerIntensity = 1.0f;
        cfg.Tuning.BoostSustainShakerIntensity = 1.0f;
        cfg.Tuning.HapticsStrength = 1.0f;

        using var engine = new TelemetryEngine(cfg, () => true);
        engine.EngageOutput();
        const float dt = 0.01f; // 100 Hz

        // 1. Steady 100% FULL throttle (no boost): Engine RPM Vibration must stay strong and NEVER stop!
        for (int i = 0; i < 120; i++)
            engine.ProcessFrame(src.Sample(dt), dt);

        float fullThrottleSumSq = 0f;
        float minFullRpm = float.MaxValue;
        float maxFullRpm = 0f;
        for (int i = 0; i < 100; i++)
        {
            var raw = src.Sample(dt);
            var proc = engine.ProcessFrame(raw, dt);
            fullThrottleSumSq += proc.LocalHeaveMs2 * proc.LocalHeaveMs2;
            minFullRpm = System.Math.Min(minFullRpm, proc.EngineRpm);
            maxFullRpm = System.Math.Max(maxFullRpm, proc.EngineRpm);
            Assert.True(proc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionEngineRumble));
            Assert.True(proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerEngineRpm));
        }
        float fullThrottleRms = MathF.Sqrt(fullThrottleSumSq / 100f);
        Assert.True(fullThrottleRms > 0.60f, $"Expected strong steady Engine RPM Motion RMS at 100% throttle, got {fullThrottleRms:F3}");
        Assert.True(minFullRpm > 7000f, $"Expected ButtKicker EngineRpm active at 100% throttle, got min {minFullRpm:F0}");
        Assert.True(maxFullRpm <= 10000f * 0.941f, $"Expected ButtKicker EngineRpm capped <= 94% MaxRpm to prevent SimHub redline cutout, got {maxFullRpm:F0}");

        // 2. Hold Afterburner continuously for 6.0 seconds (well past _boostCharge draining to 0!):
        //    Kick fires ONCE at start (t < 0.20s), NEVER retriggers, Sustain stays continuously active,
        //    and GroundSpeedKmh is 0f in SimHubPacket (no hidden ground road-rumble)!
        inputProvider.Current = inputProvider.Current with { BoostHeld = true };
        int kickFramesAfterStart = 0;
        int sustainFramesAfterHandoff = 0;
        float peakSustainSusp = 0f;
        float maxBoostSpeedKmh = 0f;
        for (int i = 0; i < 600; i++) // 6.0 seconds
        {
            var raw = src.Sample(dt);
            var proc = engine.ProcessFrame(raw, dt);
            maxBoostSpeedKmh = System.Math.Max(maxBoostSpeedKmh, proc.SpeedKmh);

            if (i >= 25) // after t = 0.25s
            {
                if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionBoostKick) ||
                    proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerBoostShaker))
                {
                    kickFramesAfterStart++;
                }
                if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionBoostSustain) &&
                    proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerBoostSustain))
                {
                    sustainFramesAfterHandoff++;
                    peakSustainSusp = System.Math.Max(peakSustainSusp, proc.SuspVelRL);
                }
            }

            if (i == 300)
            {
                var pkt = SimHubTelemetryPacket.FromFrame(proc, new SimHubOutputSettings(), 1, 1, 1, 3.0, 0);
                Assert.Equal(0f, pkt.GroundSpeedKmh);
            }
        }

        Assert.Equal(0, kickFramesAfterStart);
        Assert.Equal(575, sustainFramesAfterHandoff);
        Assert.True(peakSustainSusp > 0.60f && peakSustainSusp <= cfg.Tactile.MasterOutputCeiling + 0.001f,
            $"Expected strong clip-free ButtKicker sustain vibration peak (0.60..{cfg.Tactile.MasterOutputCeiling:F2}), got {peakSustainSusp:F3}");
        Assert.True(maxBoostSpeedKmh < 290f, $"Expected flight SpeedKmh bounded within SimHub DefaultMaxSpeed (<290 km/h), got {maxBoostSpeedKmh:F1}");
    }

    [Fact]
    public void EngineRpmVibration_IsStrictlyMonotonicAcrossFullThrottleRange_AndLinearAcrossButtKickerSlider()
    {
        // 1. Verify strictly monotonic increase from 0% -> 25% -> 50% -> 75% -> 100% throttle across ALL 3 outputs
        //    (Motion Rig Heave, ButtKicker SuspVel, and Stick FFB EngineHum) with ZERO halfway dip and ZERO max-throttle stop!
        float[] throttleSteps = [0.00f, 0.25f, 0.50f, 0.75f, 1.00f];
        float[] motionRms = new float[throttleSteps.Length];
        float[] bkRms = new float[throttleSteps.Length];
        float[] stickMag = new float[throttleSteps.Length];

        var rgoProfile = GameProfileCatalog.GetById("rebel_galaxy_outlaw");
        var bindings = new HotasBindingSettings { ShipPresetName = "Sandhawk" };
        var stickSettings = new StickFfbSettings { Enabled = true, EngineAndBuffetGain = 1.0f, MasterGain = 0.60f };
        const float dt = 0.01f;

        for (int s = 0; s < throttleSteps.Length; s++)
        {
            float t = throttleSteps[s];
            var inputProvider = new StaticInputProvider(new FlightControlInput
            {
                Throttle = t,
                HasActiveDevice = true,
                ActiveDeviceName = "VKBsim STECS + MOZA AB9"
            });
            using var src = new FlightModelTelemetrySource(inputProvider, () => bindings, () => rgoProfile);
            src.Start();

            var cfg = new AppConfig();
            cfg.Tuning.MasterGain = 0.60f;
            cfg.Tuning.SoftStartSeconds = 0.05f;
            cfg.Tuning.EngineRpmMotionStrength = 0.60f;
            cfg.Tuning.EngineRpmIntensity = 1.00f;
            cfg.Tuning.HapticsStrength = 1.00f;

            using var engine = new TelemetryEngine(cfg, () => true);
            engine.EngageOutput();
            var stickSynth = new StickFfbSynthesizer();

            // Settle steady-state (1.2s)
            for (int i = 0; i < 120; i++)
            {
                var raw = src.Sample(dt);
                var proc = engine.ProcessFrame(raw, dt);
                stickSynth.Synthesize(raw, proc, stickSettings, false, dt, 0f, true);
            }

            float mSumSq = 0f;
            float bSumSq = 0f;
            float ffbPeak = 0f;
            for (int i = 0; i < 100; i++)
            {
                var raw = src.Sample(dt);
                var proc = engine.ProcessFrame(raw, dt);
                var cmd = stickSynth.Synthesize(raw, proc, stickSettings, false, dt, 0f, true);

                mSumSq += proc.LocalHeaveMs2 * proc.LocalHeaveMs2;
                bSumSq += proc.SuspVelRL * proc.SuspVelRL;
                ffbPeak = System.Math.Max(ffbPeak, cmd.EngineVibMagnitude);

                // In Flight/Space with Suspension Haptics enabled, SimHubPacket.EngineRpm MUST be 0
                // so SimHub's car RPMs / Parametric Engine curve & redline cutoff never dip or cut out!
                var pkt = SimHubTelemetryPacket.FromFrame(proc, new SimHubOutputSettings(), 1, 1, (ulong)i, i * dt, 0);
                Assert.Equal(0f, pkt.EngineRpm);
            }

            motionRms[s] = MathF.Sqrt(mSumSq / 100f);
            bkRms[s] = MathF.Sqrt(bSumSq / 100f);
            stickMag[s] = ffbPeak;
        }

        // Idle (0% throttle) must be completely silent on all 3 outputs
        Assert.Equal(0f, motionRms[0], 4);
        Assert.Equal(0f, bkRms[0], 4);
        Assert.Equal(0f, stickMag[0], 4);

        // Strictly monotonically increasing from 0% -> 25% -> 50% -> 75% -> 100% (no dip at 50%, no stop at 100%!)
        for (int s = 1; s < throttleSteps.Length; s++)
        {
            Assert.True(motionRms[s] > motionRms[s - 1] * 1.15f,
                $"Motion Rig Engine RPM must increase monotonically ({throttleSteps[s - 1]:P0}={motionRms[s - 1]:F3} -> {throttleSteps[s]:P0}={motionRms[s]:F3})");
            Assert.True(bkRms[s] > bkRms[s - 1] * 1.15f,
                $"ButtKicker Engine RPM must increase monotonically ({throttleSteps[s - 1]:P0}={bkRms[s - 1]:F3} -> {throttleSteps[s]:P0}={bkRms[s]:F3})");
            Assert.True(stickMag[s] > stickMag[s - 1] * 1.10f,
                $"Stick FFB Engine RPM must increase monotonically ({throttleSteps[s - 1]:P0}={stickMag[s - 1]:F3} -> {throttleSteps[s]:P0}={stickMag[s]:F3})");
        }

        // 2. Verify ButtKicker Engine RPM slider (0.00x -> 0.50x -> 1.00x -> 1.50x -> 2.00x) is 100% LINEAR!
        float[] sliderSteps = [0.00f, 0.50f, 1.00f, 1.50f, 2.00f];
        float[] sliderRms = new float[sliderSteps.Length];
        var steadyCruise = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0.60f,
            EngineRpm = 5200f,
            EngineMaxRpm = 10000f
        };

        for (int k = 0; k < sliderSteps.Length; k++)
        {
            var cfg = new AppConfig();
            cfg.Tuning.SoftStartSeconds = 0.05f;
            cfg.Tuning.HapticsStrength = 1.0f;
            cfg.Tuning.EngineRpmIntensity = sliderSteps[k];
            using var eng = new TelemetryEngine(cfg, () => true);
            eng.EngageOutput();

            for (int i = 0; i < 100; i++)
                eng.ProcessFrame(steadyCruise, dt);

            float sumSq = 0f;
            for (int i = 0; i < 100; i++)
            {
                var proc = eng.ProcessFrame(steadyCruise, dt);
                sumSq += proc.SuspVelRL * proc.SuspVelRL;
                if (sliderSteps[k] == 0f)
                    Assert.False(proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerEngineRpm));
                else
                    Assert.True(proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerEngineRpm));
            }
            sliderRms[k] = MathF.Sqrt(sumSq / 100f);
        }

        Assert.Equal(0f, sliderRms[0], 4);
        Assert.True(sliderRms[2] > 0.14f, $"Expected clear ButtKicker Engine RPM baseline at 1.00x, got {sliderRms[2]:F3}");
        Assert.Equal(sliderRms[2] * 0.50f, sliderRms[1], 3);
        Assert.Equal(sliderRms[2] * 1.50f, sliderRms[3], 3);
        Assert.Equal(sliderRms[2] * 2.00f, sliderRms[4], 3);
    }

    [Fact]
    public void AllSlidersAudit_MasterGainLinearity_AngleWashout_DcFreeDriftAndRoad_AndInpcNotifications()
    {
        const float dt = 0.01f;

        // 1. MotionTuningSettings implements INotifyPropertyChanged for live UI slider labels & resets
        var tuning = new MotionTuningSettings();
        var changedProps = new List<string>();
        tuning.PropertyChanged += (_, e) => { if (e.PropertyName != null) changedProps.Add(e.PropertyName); };
        tuning.MasterGain = 0.75f;
        tuning.EngineRpmMotionStrength = 0.90f;
        tuning.BoostSustainShakerIntensity = 1.25f;
        tuning.AngleWashoutHz = 0.40f;
        Assert.Contains(nameof(MotionTuningSettings.MasterGain), changedProps);
        Assert.Contains(nameof(MotionTuningSettings.EngineRpmMotionStrength), changedProps);
        Assert.Contains(nameof(MotionTuningSettings.BoostSustainShakerIntensity), changedProps);
        Assert.Contains(nameof(MotionTuningSettings.AngleWashoutHz), changedProps);

        // 2. Master Motion Gain scales Engine RPM & Afterburner Sustain linearly all the way down to 0.00x (no 0.50 floor!)
        var flightFrame = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsDataValid = true,
            Throttle = 0.80f,
            EngineRpm = 6800f,
            EngineMaxRpm = 10000f,
            BoostActive = true
        };

        float MeasureMotionHeaveRms(float masterGain)
        {
            var cfg = new AppConfig();
            cfg.Tuning.SoftStartSeconds = 0.05f;
            cfg.Tuning.MasterGain = masterGain;
            cfg.Tuning.EngineRpmMotionStrength = 0.60f;
            cfg.Tuning.BoostSustainMotionStrength = 0.60f;
            using var eng = new TelemetryEngine(cfg, () => true);
            eng.EngageOutput();
            for (int i = 0; i < 80; i++) eng.ProcessFrame(flightFrame, dt);
            float sumSq = 0f;
            for (int i = 0; i < 60; i++)
            {
                var p = eng.ProcessFrame(flightFrame, dt);
                sumSq += p.LocalHeaveMs2 * p.LocalHeaveMs2;
            }
            return MathF.Sqrt(sumSq / 60f);
        }

        float rms00 = MeasureMotionHeaveRms(0.00f);
        float rms20 = MeasureMotionHeaveRms(0.20f);
        float rms40 = MeasureMotionHeaveRms(0.40f);
        Assert.Equal(0f, rms00, 4);
        Assert.True(rms20 > 0.10f);
        Assert.Equal(rms20 * 2.0f, rms40, 2);

        // 3. AngleWashoutHz works in DirectStickAngles mode when > 0.00 Hz (still holds tilt cleanly at 0.00 Hz default)
        var bankFrame = flightFrame with { RollDegrees = 20f, BoostActive = false, EngineRpm = 0f, Throttle = 0f };
        var cfgNoWash = new AppConfig();
        cfgNoWash.Tuning.SoftStartSeconds = 0.05f;
        cfgNoWash.Tuning.AngleWashoutHz = 0.0f;
        using var engNoWash = new TelemetryEngine(cfgNoWash, () => true);
        engNoWash.EngageOutput();

        var cfgWash = new AppConfig();
        cfgWash.Tuning.SoftStartSeconds = 0.05f;
        cfgWash.Tuning.AngleWashoutHz = 0.60f;
        using var engWash = new TelemetryEngine(cfgWash, () => true);
        engWash.EngageOutput();

        TelemetryFrame lastNoWash = bankFrame, lastWash = bankFrame;
        for (int i = 0; i < 300; i++) // 3.0s steady bank
        {
            lastNoWash = engNoWash.ProcessFrame(bankFrame, dt);
            lastWash = engWash.ProcessFrame(bankFrame, dt);
        }
        Assert.True(lastNoWash.RollDegrees > 8.0f, $"Expected steady bank held with AngleWashoutHz=0, got {lastNoWash.RollDegrees:F2}");
        Assert.True(lastWash.RollDegrees < lastNoWash.RollDegrees * 0.25f, $"Expected AngleWashoutHz=0.60 to wash out steady DirectStick bank ({lastNoWash.RollDegrees:F2} -> {lastWash.RollDegrees:F2})");

        // 4. ButtKicker Flight Drift Buffet is an AC oscillating wave (not flat DC!) and scales 100% linearly with DriftBuffetShakerIntensity
        var driftFrame = flightFrame with { BoostActive = false, DriftActive = true, EngineRpm = 0f, Throttle = 0f };
        var cfgDrift1 = new AppConfig();
        cfgDrift1.Tuning.SoftStartSeconds = 0.05f;
        cfgDrift1.Tuning.HapticsStrength = 0.50f;
        cfgDrift1.Tuning.DriftBuffetShakerIntensity = 1.0f;
        using var engDrift1 = new TelemetryEngine(cfgDrift1, () => true);
        engDrift1.EngageOutput();

        var cfgDrift2 = new AppConfig();
        cfgDrift2.Tuning.SoftStartSeconds = 0.05f;
        cfgDrift2.Tuning.HapticsStrength = 0.50f;
        cfgDrift2.Tuning.DriftBuffetShakerIntensity = 2.0f;
        using var engDrift2 = new TelemetryEngine(cfgDrift2, () => true);
        engDrift2.EngageOutput();

        float minDrift1 = float.MaxValue, maxDrift1 = 0f, sumDrift1 = 0f, sumDrift2 = 0f;
        for (int i = 0; i < 120; i++)
        {
            var p1 = engDrift1.ProcessFrame(driftFrame, dt);
            var p2 = engDrift2.ProcessFrame(driftFrame, dt);
            if (i >= 40)
            {
                minDrift1 = System.Math.Min(minDrift1, p1.SuspVelRL);
                maxDrift1 = System.Math.Max(maxDrift1, p1.SuspVelRL);
                sumDrift1 += p1.SuspVelRL;
                sumDrift2 += p2.SuspVelRL;
            }
        }
        Assert.True((maxDrift1 - minDrift1) > 0.15f, $"Expected full-swing AC oscillation on ButtKicker Drift Buffet (min={minDrift1:F3}, max={maxDrift1:F3})");
        Assert.Equal(sumDrift1 * 2.0f, sumDrift2, 2);

        // 5. Low ButtKicker Gun slider (0.10x) stays gentle without firing binary 100% ABS clack
        var gunFrame = flightFrame with { BoostActive = false, WeaponsFiring = true, EngineRpm = 0f, Throttle = 0f };
        var cfgLowGun = new AppConfig();
        cfgLowGun.Tuning.SoftStartSeconds = 0.05f;
        cfgLowGun.Tuning.HapticsStrength = 1.0f;
        cfgLowGun.Tuning.WeaponShakerIntensity = 0.10f;
        using var engLowGun = new TelemetryEngine(cfgLowGun, () => true);
        engLowGun.EngageOutput();

        bool lowGunAbsFired = false;
        float lowGunSuspPeak = 0f;
        for (int i = 0; i < 40; i++)
        {
            var p = engLowGun.ProcessFrame(gunFrame, dt);
            lowGunAbsFired |= p.AbsPulse;
            lowGunSuspPeak = System.Math.Max(lowGunSuspPeak, System.Math.Max(p.SuspVelFL, p.SuspVelFR));
        }
        Assert.False(lowGunAbsFired, "Expected binary ABS clack muted when WeaponShakerIntensity is dialed down to 0.10x.");
        Assert.True(lowGunSuspPeak > 0.03f, $"Expected soft proportional suspension pulse at 0.10x, got {lowGunSuspPeak:F3}");

        // 6. Stick FFB Drift/High-G Buffet does NOT false-trigger on gentle cruising turns (e.g. 50 deg/s roll)
        var synth = new StickFfbSynthesizer();
        var stickCfg = new StickFfbSettings { Enabled = true, MasterGain = 0.60f, EngineAndBuffetGain = 0.50f, BuffetGain = 1.0f };
        var gentleTurnRaw = flightFrame with { BoostActive = false, DriftActive = false, OffRoadIntensity = 0f };
        var gentleTurnProc = gentleTurnRaw with { RollRateDegPerSec = 50f, PitchRateDegPerSec = 20f, IsFlightRumbleActive = true };
        var gentleCmd = synth.Synthesize(gentleTurnRaw, gentleTurnProc, stickCfg, false, dt, 0f, true);
        Assert.False(gentleCmd.ActiveEffects.HasFlag(ActiveStickFfbEffects.DriftSkidBuffet));
        Assert.True(gentleCmd.ActiveEffects.HasFlag(ActiveStickFfbEffects.EngineHum));
    }

    [Fact]
    public void ButtKickerPrimaryGunRecoil_ReachesRearSeat_NoAbsDistortion_AndScalesLinearly()
    {
        const float dt = 0.01f;
        var gunOnlyFrame = new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ControllerPhysics,
            Genre = GameGenre.SpaceFlight,
            IsSessionRunning = true,
            IsDataValid = true,
            WeaponsFiring = true,
            Throttle = 0f,
            EngineRpm = 0f
        };

        float[] sliders = [0.00f, 0.50f, 1.00f, 1.50f, 2.00f];
        float[] rearRms = new float[sliders.Length];

        for (int k = 0; k < sliders.Length; k++)
        {
            var cfg = new AppConfig();
            cfg.Tuning.SoftStartSeconds = 0.05f;
            cfg.Tuning.HapticsStrength = 0.50f; // Keeps 2.00x cleanly below 0.68 soft-limiter knee for exact 1:1 linearity
            cfg.Tuning.WeaponShakerIntensity = sliders[k];
            using var eng = new TelemetryEngine(cfg, () => true);
            eng.EngageOutput();

            // Settle soft-start fade
            for (int i = 0; i < 15; i++)
                eng.ProcessFrame(gunOnlyFrame with { WeaponsFiring = false }, dt);

            float sumSqRear = 0f;
            int troughFrames = 0;
            bool anyAbs = false;
            float peakRear = 0f;
            float peakFront = 0f;

            for (int i = 0; i < 90; i++) // 6 full cannon rounds at 150 ms cooldown (0.90s)
            {
                var p = eng.ProcessFrame(gunOnlyFrame, dt);
                anyAbs |= p.AbsPulse;
                float rearAvg = 0.5f * (p.SuspVelRL + p.SuspVelRR);
                float frontAvg = 0.5f * (p.SuspVelFL + p.SuspVelFR);
                sumSqRear += rearAvg * rearAvg;
                peakRear = System.Math.Max(peakRear, rearAvg);
                peakFront = System.Math.Max(peakFront, frontAvg);
                if (rearAvg <= 0.035f)
                    troughFrames++;
            }

            // Never fire harsh 1-bit ABS distortion when 4-corner Suspension Haptics are active!
            Assert.False(anyAbs, $"Expected zero harsh ABS distortion on gun fire at slider={sliders[k]:F2}x.");

            if (sliders[k] == 0f)
            {
                Assert.Equal(0f, peakRear, 4);
                Assert.Equal(0f, peakFront, 4);
            }
            else
            {
                Assert.True(peakRear > 0.10f * sliders[k], $"Expected rear/seat ButtKicker punch at {sliders[k]:F2}x, got {peakRear:F3}");
                Assert.True(troughFrames >= 10, $"Expected distinct low-energy gap between damped cannon shots, got only {troughFrames} trough frames.");
            }

            rearRms[k] = MathF.Sqrt(sumSqRear / 90f);
        }

        Assert.Equal(0f, rearRms[0], 4);
        Assert.Equal(rearRms[2] * 0.50f, rearRms[1], 3);
        Assert.Equal(rearRms[2] * 1.50f, rearRms[3], 3);
        Assert.Equal(rearRms[2] * 2.00f, rearRms[4], 3);
    }

    private sealed class StaticInputProvider(FlightControlInput input) : IFlightInputProvider
    {
        public FlightControlInput ReadInput(HotasBindingSettings bindings) => input;
        public IReadOnlyList<string> EnumerateDevices() => [input.ActiveDeviceName];
    }

    private sealed class MutableInputProvider(FlightControlInput initial) : IFlightInputProvider
    {
        public FlightControlInput Current { get; set; } = initial;
        public FlightControlInput ReadInput(HotasBindingSettings bindings) => Current;
        public IReadOnlyList<string> EnumerateDevices() => [Current.ActiveDeviceName];
    }
}
