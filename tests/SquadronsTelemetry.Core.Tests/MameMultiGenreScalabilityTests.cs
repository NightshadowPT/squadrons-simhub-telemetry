using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SquadronsTelemetry.Core;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Protocol;
using SquadronsTelemetry.Core.Sources;
using Xunit;

namespace SquadronsTelemetry.Core.Tests;

/// <summary>
/// Comprehensive Multi-Genre MAME Scalability Verification Suite:
/// 1. MameRomCatalog (all 4 genres, longest-prefix matching, unknown fallback, genreOverride)
/// 2. Multi-genre MameTcpBridgeSource kinematics &amp; v3 protocol (+ v2.x backward compat + live loopback TCP ROM switches)
/// 3. TelemetryEngine + StickFfbSynthesizer multi-genre pipeline (ArcadeMotorcycle vs CombatJet vs SpaceFlight)
/// 4. Per-ROM Tuning Persistence (AppConfig Build/Parse/Switch/Save/Load round-trip)
/// 5. Recursive MAME Plugin Installer (MamePluginInstallerService runtime verification via reflection on net8.0)
/// 6. Modular MAME Lua Adapter Audit (plugin.json v3.0.0, init.lua, all 9 games/*.lua, zero CPU RAM reads)
/// </summary>
public sealed class MameMultiGenreScalabilityTests
{
    private const float Dt = 0.01f; // 100 Hz

    private static string ResolveRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (Directory.Exists(Path.Combine(dir, "hooks", "mame", "simhub_bridge")) &&
                Directory.Exists(Path.Combine(dir, "src")))
            {
                return dir;
            }
            string? parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || parent == dir)
                break;
            dir = parent;
        }

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 1. MameRomCatalog
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void MameRomCatalog_EntriesCoverAllFourGenres_WithValidSpecifications()
    {
        Assert.True(MameRomCatalog.Entries.Count >= 31, $"Expected at least 31 ROM entries, got {MameRomCatalog.Entries.Count}");

        var genresPresent = MameRomCatalog.Entries.Select(e => e.Genre).Distinct().ToHashSet();
        Assert.Contains(GameGenre.ArcadeRacing, genresPresent);
        Assert.Contains(GameGenre.ArcadeMotorcycle, genresPresent);
        Assert.Contains(GameGenre.CombatJet, genresPresent);
        Assert.Contains(GameGenre.SpaceFlight, genresPresent);

        var uniqueFamilies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in MameRomCatalog.Entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.RomFamily));
            Assert.True(uniqueFamilies.Add(entry.RomFamily), $"Duplicate RomFamily: {entry.RomFamily}");
            Assert.False(string.IsNullOrWhiteSpace(entry.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(entry.VehicleId));
            Assert.True(entry.MaxSpeedKmh > 100f);
            Assert.True(entry.MaxRpm >= 6000f);
            Assert.True(entry.DefaultGears >= 1);
            Assert.False(string.IsNullOrWhiteSpace(entry.Description));
        }
    }

    [Theory]
    // Racing (including longest-prefix outrun vs toutrun, Model 2, Taito, Sega X/Y-Board)
    [InlineData("outrun",    "outrun",   GameGenre.ArcadeRacing,     "mame_outrun")]
    [InlineData("outrunra",  "outrun",   GameGenre.ArcadeRacing,     "mame_outrun")]
    [InlineData("toutrun",   "toutrun",  GameGenre.ArcadeRacing,     "mame_toutrun")]
    [InlineData("toutrun2",  "toutrun",  GameGenre.ArcadeRacing,     "mame_toutrun")]
    [InlineData("chasehq",   "chasehq",  GameGenre.ArcadeRacing,     "mame_chasehq")]
    [InlineData("chasehqu",  "chasehq",  GameGenre.ArcadeRacing,     "mame_chasehq")]
    [InlineData("sci",       "sci",      GameGenre.ArcadeRacing,     "mame_sci")]
    [InlineData("sciu",      "sci",      GameGenre.ArcadeRacing,     "mame_sci")]
    [InlineData("contcirc",  "contcirc", GameGenre.ArcadeRacing,     "mame_contcirc")]
    [InlineData("pdrift",    "pdrift",   GameGenre.ArcadeRacing,     "mame_pdrift")]
    [InlineData("smgp",      "smgp",     GameGenre.ArcadeRacing,     "mame_smgp")]
    [InlineData("daytona",   "daytona",  GameGenre.ArcadeRacing,     "mame_daytona")]
    [InlineData("daytonas",  "daytona",  GameGenre.ArcadeRacing,     "mame_daytona")]
    [InlineData("srallyc",   "srally",   GameGenre.ArcadeRacing,     "mame_srallyc")]
    [InlineData("indy500",   "indy500",  GameGenre.ArcadeRacing,     "mame_indy500")]
    [InlineData("stcc",      "stcc",     GameGenre.ArcadeRacing,     "mame_stcc")]
    [InlineData("sgt24h",    "sgt24h",   GameGenre.ArcadeRacing,     "mame_sgt24h")]
    [InlineData("overrev",   "overrev",  GameGenre.ArcadeRacing,     "mame_overrev")]
    // Motorcycles (including longest-prefix shangon vs hangon)
    [InlineData("shangon",   "shangon",  GameGenre.ArcadeMotorcycle, "mame_shangon")]
    [InlineData("shangon1",  "shangon",  GameGenre.ArcadeMotorcycle, "mame_shangon")]
    [InlineData("hangon",    "hangon",   GameGenre.ArcadeMotorcycle, "mame_hangon")]
    [InlineData("enduror",   "enduror",  GameGenre.ArcadeMotorcycle, "mame_enduror")]
    [InlineData("gprider",   "gprider",  GameGenre.ArcadeMotorcycle, "mame_gprider")]
    [InlineData("abcop",     "abcop",    GameGenre.ArcadeMotorcycle, "mame_abcop")]
    // Combat Jets (including aburner vs aburner2)
    [InlineData("aburner",   "aburner",  GameGenre.CombatJet,        "mame_aburner")]
    [InlineData("aburner2",  "aburner",  GameGenre.CombatJet,        "mame_aburner")]
    [InlineData("aburner2g", "aburner",  GameGenre.CombatJet,        "mame_aburner")]
    [InlineData("gloc",      "gloc",     GameGenre.CombatJet,        "mame_gloc")]
    [InlineData("glocr360",  "gloc",     GameGenre.CombatJet,        "mame_gloc")]
    [InlineData("strkfgtr",  "strkfgtr", GameGenre.CombatJet,        "mame_strkfgtr")]
    [InlineData("rchase",    "rchase",   GameGenre.CombatJet,        "mame_rchase")]
    // Space Flight / Rail Shooters
    [InlineData("gforce2",   "gforce",   GameGenre.SpaceFlight,      "mame_gforce")]
    [InlineData("gforce2j",  "gforce",   GameGenre.SpaceFlight,      "mame_gforce")]
    [InlineData("sharrier",  "sharrier", GameGenre.SpaceFlight,      "mame_sharrier")]
    [InlineData("starwars",  "starwars", GameGenre.SpaceFlight,      "mame_starwars")]
    [InlineData("esb",       "esb",      GameGenre.SpaceFlight,      "mame_esb")]
    [InlineData("nightstr",  "nightstr", GameGenre.SpaceFlight,      "mame_nightstr")]
    public void MameRomCatalog_ResolvesAllKnownFamiliesAndLongestPrefixes(
        string romName,
        string expectedFamily,
        GameGenre expectedGenre,
        string expectedVehicleId)
    {
        MameRomInfo info = MameRomCatalog.Resolve(romName);
        Assert.Equal(expectedFamily, info.RomFamily);
        Assert.Equal(expectedGenre, info.Genre);
        Assert.Equal(expectedVehicleId, info.VehicleId);
        Assert.Equal(expectedFamily, MameRomCatalog.NormalizeRomFamily(romName));
    }

    [Fact]
    public void MameRomCatalog_UnknownRomFallback_AndGenreOverrideParsing()
    {
        // Unknown ROM without override -> ArcadeRacing fallback
        MameRomInfo unknown = MameRomCatalog.Resolve("radm");
        Assert.Equal("radm", unknown.RomFamily);
        Assert.Equal("mame_radm", unknown.VehicleId);
        Assert.Equal(GameGenre.ArcadeRacing, unknown.Genre);
        Assert.Contains("radm", unknown.DisplayName);

        // Empty / whitespace ROM -> generic fallback
        MameRomInfo empty = MameRomCatalog.Resolve("   ");
        Assert.Equal("generic", empty.RomFamily);
        Assert.Equal("mame_generic", empty.VehicleId);
        Assert.Equal(GameGenre.ArcadeRacing, empty.Genre);
        Assert.Equal(string.Empty, MameRomCatalog.NormalizeRomFamily("  "));

        // Unknown ROM with explicit Lua v3 genreOverride for each of the 4 genres
        Assert.Equal(GameGenre.ArcadeRacing, MameRomCatalog.Resolve("customcar", "racing").Genre);
        Assert.Equal(GameGenre.ArcadeMotorcycle, MameRomCatalog.Resolve("shangupb", "bike").Genre);
        Assert.Equal(GameGenre.CombatJet, MameRomCatalog.Resolve("skyfighter", "flight").Genre);
        Assert.Equal(GameGenre.SpaceFlight, MameRomCatalog.Resolve("tomcatsw", "space").Genre);

        // Known ROM genre override (e.g., rchase overridden to "space" by afterburner.lua)
        MameRomInfo rchaseSpace = MameRomCatalog.Resolve("rchase", "space");
        Assert.Equal("rchase", rchaseSpace.RomFamily);
        Assert.Equal(GameGenre.SpaceFlight, rchaseSpace.Genre);

        // TryParseGenre valid aliases & invalid tags
        Assert.True(MameRomCatalog.TryParseGenre("racing", out var g1) && g1 == GameGenre.ArcadeRacing);
        Assert.True(MameRomCatalog.TryParseGenre("bike", out var g2) && g2 == GameGenre.ArcadeMotorcycle);
        Assert.True(MameRomCatalog.TryParseGenre("motorcycle", out var g3) && g3 == GameGenre.ArcadeMotorcycle);
        Assert.True(MameRomCatalog.TryParseGenre("flight", out var g4) && g4 == GameGenre.CombatJet);
        Assert.True(MameRomCatalog.TryParseGenre("jet", out var g5) && g5 == GameGenre.CombatJet);
        Assert.True(MameRomCatalog.TryParseGenre("space", out var g6) && g6 == GameGenre.SpaceFlight);
        Assert.False(MameRomCatalog.TryParseGenre("unknown_genre", out _));
        Assert.False(MameRomCatalog.TryParseGenre(null, out _));
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 2. Multi-Genre MameTcpBridgeSource Kinematics & v3 Protocol
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void MameTcpBridgeSource_RacingKinematics_OutRunChaseHqDaytonaPowerDrift()
    {
        using var mame = new MameTcpBridgeSource(() => new HookSettings());
        DateTime now = DateTime.UtcNow;

        // OutRun: high speed cornering + braking dive
        Assert.True(mame.IngestJsonLine(
            """{"adapter":"outrun","genre":"racing","rom":"outrun","inputs":"steer+gas+brake+gear(tog)","in_game":true,"speed_norm":0.90,"steer":0.75,"throttle":1.0,"brake":0.0,"road_curve":-0.3,"gear":"2","ffb":0.4}""",
            now));
        var outrun = mame.Sample(0.016f);
        Assert.Equal(GameGenre.ArcadeRacing, outrun.Genre);
        Assert.Equal("outrun", mame.ActiveRomFamily);
        Assert.Equal("outrun", mame.ActiveAdapterName);
        Assert.Equal(GameGenre.ArcadeRacing, mame.ActiveRomGenre);
        Assert.True(outrun.SpeedKmh > 250f);
        Assert.True(outrun.LocalSwayMs2 > 5f);
        Assert.True(outrun.RollDegrees < -3f); // Car tilts opposite to turn
        AssertAllFinite(outrun);

        // Chase HQ: turbo + siren
        Assert.True(mame.IngestJsonLine(
            """{"adapter":"chasehq","genre":"racing","rom":"chasehq","inputs":"steer+gas+brake+turbo","in_game":true,"speed_norm":1.05,"steer":0.1,"throttle":1.0,"turbo":true,"boost":true,"siren":true,"gear":"2"}""",
            now));
        var chasehq = mame.Sample(0.016f);
        Assert.Equal(GameGenre.ArcadeRacing, chasehq.Genre);
        Assert.Equal("chasehq", mame.ActiveRomFamily);
        Assert.Equal("chasehq", mame.ActiveAdapterName);
        Assert.True(chasehq.BoostActive);
        Assert.Contains("[TURBO]", chasehq.StatusMessage);
        Assert.Contains("[SIREN]", chasehq.StatusMessage);
        AssertAllFinite(chasehq);

        // Daytona USA: 4-speed H-shifter + 320 km/h class
        Assert.True(mame.IngestJsonLine(
            """{"adapter":"model2_racers","genre":"racing","rom":"daytona","inputs":"steer+gas+brake+4gear","in_game":true,"speed_norm":0.95,"steer":-0.4,"throttle":1.0,"gear":"4"}""",
            now));
        var daytona = mame.Sample(0.016f);
        Assert.Equal("daytona", mame.ActiveRomFamily);
        Assert.Equal("model2_racers", mame.ActiveAdapterName);
        Assert.Equal("4", daytona.Gear);
        Assert.Equal(9500f, daytona.EngineMaxRpm);
        Assert.True(daytona.SpeedKmh > 290f);
        AssertAllFinite(daytona);

        // Power Drift: hydraulic bank motor_x shifts roll & sway even with neutral steer
        Assert.True(mame.IngestJsonLine(
            """{"adapter":"powerdrift","genre":"racing","rom":"pdrift","inputs":"steer+gas+brake+bank","in_game":true,"speed_norm":0.85,"steer":0.0,"throttle":1.0,"motor_x":0.85,"gear":"2"}""",
            now));
        var pdrift = mame.Sample(0.016f);
        Assert.Equal("pdrift", mame.ActiveRomFamily);
        Assert.Equal("powerdrift", mame.ActiveAdapterName);
        Assert.True(MathF.Abs(pdrift.RollDegrees) > 0.5f, $"Power Drift bank motor_x should tilt cabinet roll, got {pdrift.RollDegrees}");
        Assert.True(pdrift.LocalSwayMs2 > 1.0f);
        AssertAllFinite(pdrift);
    }

    [Fact]
    public void MameTcpBridgeSource_MotorcycleKinematics_SuperHangOnLeanTurbo_AndEnduroRacerWheelie()
    {
        using var mame = new MameTcpBridgeSource(() => new HookSettings());
        DateTime now = DateTime.UtcNow;

        // Super Hang-On: positive lean leans INTO right turn (+RollDegrees), supercharger turbo, high RPM band
        Assert.True(mame.IngestJsonLine(
            """{"adapter":"superhangon","genre":"bike","rom":"shangon","inputs":"lean+gas+brake+turbo","in_game":true,"speed_norm":0.95,"steer":0.8,"lean":0.85,"throttle":1.0,"turbo":true,"boost":true}""",
            now));
        TelemetryFrame bike = default!;
        for (int i = 0; i < 15; i++)
            bike = mame.Sample(0.016f);

        Assert.Equal(GameGenre.ArcadeMotorcycle, bike.Genre);
        Assert.Equal("shangon", mame.ActiveRomFamily);
        Assert.Equal("superhangon", mame.ActiveAdapterName);
        Assert.Equal(GameGenre.ArcadeMotorcycle, mame.ActiveRomGenre);
        Assert.True(bike.BoostActive);
        Assert.True(bike.RollDegrees > 10f, $"Bike must lean INTO right turn (+RollDegrees), got {bike.RollDegrees}");
        Assert.True(bike.EngineRpm > 9500f && bike.EngineMaxRpm == 13000f, $"Expected high sportbike RPM, got {bike.EngineRpm}/{bike.EngineMaxRpm}");
        Assert.Contains("[TURBO]", bike.StatusMessage);
        AssertAllFinite(bike);

        // Enduro Racer: handlebar pull-back wheelie pitch (-PitchDegrees = nose UP) + jump motor_z heave
        Assert.True(mame.IngestJsonLine(
            """{"adapter":"superhangon","genre":"bike","rom":"enduror","inputs":"lean+gas+wheelie","in_game":true,"speed_norm":0.65,"lean":0.0,"pitch":-0.9,"throttle":1.0,"motor_z":0.95,"offroad":0.6}""",
            now));
        TelemetryFrame enduro = default!;
        float peakHeave = 0f;
        for (int i = 0; i < 15; i++)
        {
            enduro = mame.Sample(0.016f);
            peakHeave = MathF.Max(peakHeave, MathF.Abs(enduro.LocalHeaveMs2));
        }

        Assert.Equal(GameGenre.ArcadeMotorcycle, enduro.Genre);
        Assert.Equal("enduror", mame.ActiveRomFamily);
        Assert.True(enduro.PitchDegrees < -6f, $"Enduro Racer wheelie should pitch nose up (-PitchDegrees), got {enduro.PitchDegrees}");
        Assert.True(peakHeave > 4.0f, $"Enduro Racer jump/offroad heave peak should exceed 4 m/s², got {peakHeave}");
        AssertAllFinite(enduro);
    }

    [Fact]
    public void MameTcpBridgeSource_CombatJetKinematics_AfterBurner2AndGLocHydraulicsAndHit()
    {
        using var mame = new MameTcpBridgeSource(() => new HookSettings());
        DateTime now = DateTime.UtcNow;

        // After Burner II: yoke pull-up (pitch = -0.85 -> nose UP -> positive vertical Heave G), bank right, vulcan + missile + afterburner
        Assert.True(mame.IngestJsonLine(
            """{"adapter":"afterburner","genre":"flight","rom":"aburner2","inputs":"stick_x+stick_y+throttle+vulcan+missile","in_game":true,"speed_norm":0.90,"pitch":-0.85,"roll":0.70,"throttle":0.95,"boost":true,"weapons":true,"missile":true}""",
            now));
        TelemetryFrame ab2 = default!;
        for (int i = 0; i < 20; i++)
            ab2 = mame.Sample(0.016f);

        Assert.Equal(GameGenre.CombatJet, ab2.Genre);
        Assert.Equal("aburner", mame.ActiveRomFamily);
        Assert.Equal("afterburner", mame.ActiveAdapterName);
        Assert.Equal(GameGenre.CombatJet, mame.ActiveRomGenre);
        Assert.True(ab2.PitchDegrees < -15f, $"Pulling back pitch=-0.85 should pitch nose up, got {ab2.PitchDegrees}");
        Assert.True(ab2.RollDegrees > 15f, $"Banking right roll=+0.70 should roll right, got {ab2.RollDegrees}");
        Assert.True(ab2.LocalHeaveMs2 > 6f, $"Pulling up should generate positive vertical G heave, got {ab2.LocalHeaveMs2}");
        Assert.True(ab2.WeaponsFiring);
        Assert.True(ab2.MissileFired);
        Assert.True(ab2.BoostActive);
        Assert.Contains("[AFTERBURNER]", ab2.StatusMessage);
        Assert.Contains("[GUNS]", ab2.StatusMessage);
        Assert.Contains("[MISSILE]", ab2.StatusMessage);
        AssertAllFinite(ab2);

        // G-LOC: real hydraulic motor_x / motor_y fusion even with stick centered + direct hit impact
        Assert.True(mame.IngestJsonLine(
            """{"adapter":"afterburner","genre":"flight","rom":"gloc","inputs":"stick_x+stick_y+throttle+pistons","in_game":true,"pitch":0.0,"roll":0.0,"motor_x":-0.80,"motor_y":-0.75,"throttle":0.80,"hit":0.90}""",
            now));
        TelemetryFrame gloc = default!;
        for (int i = 0; i < 20; i++)
            gloc = mame.Sample(0.016f);

        Assert.Equal(GameGenre.CombatJet, gloc.Genre);
        Assert.Equal("gloc", mame.ActiveRomFamily);
        Assert.True(gloc.PitchDegrees < -12f, $"G-LOC hydraulic motor_y=-0.75 must drive pitch, got {gloc.PitchDegrees}");
        Assert.True(gloc.RollDegrees < -12f, $"G-LOC hydraulic motor_x=-0.80 must drive roll, got {gloc.RollDegrees}");
        Assert.Equal(0.90f, gloc.HitImpactIntensity, 3);
        Assert.Equal(0.90f, gloc.CrashImpact, 3);
        Assert.Contains("[HIT]", gloc.StatusMessage);
        AssertAllFinite(gloc);
    }

    [Theory]
    [InlineData("gforce2",  "galaxyforce",  "gforce")]
    [InlineData("sharrier", "spaceharrier", "sharrier")]
    [InlineData("starwars", "starwars",     "starwars")]
    [InlineData("nightstr", "chasehq",      "nightstr")]
    public void MameTcpBridgeSource_SpaceAndRailShooters_ResolveToSpaceFlightWithValidKinematics(
        string rom, string adapter, string expectedFamily)
    {
        using var mame = new MameTcpBridgeSource(() => new HookSettings());
        string json = $$"""{"adapter":"{{adapter}}","genre":"space","rom":"{{rom}}","inputs":"stick_x+stick_y+fire","in_game":true,"pitch":-0.6,"roll":0.5,"weapons":true,"hit":0.4}""";
        Assert.True(mame.IngestJsonLine(json, DateTime.UtcNow));

        TelemetryFrame frame = default!;
        for (int i = 0; i < 15; i++)
            frame = mame.Sample(0.016f);

        Assert.Equal(GameGenre.SpaceFlight, frame.Genre);
        Assert.Equal(expectedFamily, mame.ActiveRomFamily);
        Assert.Equal(adapter, mame.ActiveAdapterName);
        Assert.Equal(GameGenre.SpaceFlight, mame.ActiveRomGenre);
        Assert.True(frame.SpeedKmh > 150f, $"Auto-scrolling space shooter {rom} should have non-zero cruise airspeed");
        Assert.True(frame.WeaponsFiring);
        Assert.Equal(0.4f, frame.HitImpactIntensity, 3);
        Assert.True(frame.PitchDegrees < -8f);
        Assert.True(frame.RollDegrees > 8f);
        AssertAllFinite(frame);
    }

    [Fact]
    public void MameTcpBridgeSource_BackwardCompatibleWithV2Json_OmittingAdapterGenreAndFlightFields()
    {
        using var mame = new MameTcpBridgeSource(() => new HookSettings());
        DateTime now = DateTime.UtcNow;

        // Legacy v2.x racing JSON (no adapter, no genre, no pitch/roll/lean/weapons/hit)
        string v2OutRun = """{"rom":"outrun","inputs":"steer+gas+brake+gear","in_game":true,"speed_kmh":220,"steer":0.4,"throttle":0.9,"brake":0.0,"gear":"2","skid":0.2,"offroad":0.0}""";
        Assert.True(mame.IngestJsonLine(v2OutRun, now));
        Assert.Equal("outrun", mame.ActiveRomFamily);
        Assert.Equal("universal", mame.ActiveAdapterName);
        Assert.Equal(GameGenre.ArcadeRacing, mame.ActiveRomGenre);

        var frame1 = mame.Sample(0.016f);
        Assert.Equal(GameGenre.ArcadeRacing, frame1.Genre);
        Assert.Equal(220f, frame1.SpeedKmh, 1);
        AssertAllFinite(frame1);

        // Legacy v2.x JSON for a combat jet ROM still resolves CombatJet via MameRomCatalog!
        string v2Jet = """{"rom":"aburner2","in_game":true,"speed_norm":0.85,"steer":0.5,"throttle":1.0,"boost":true}""";
        Assert.True(mame.IngestJsonLine(v2Jet, now));
        Assert.Equal("aburner", mame.ActiveRomFamily);
        Assert.Equal("universal", mame.ActiveAdapterName);
        Assert.Equal(GameGenre.CombatJet, mame.ActiveRomGenre);

        var frame2 = mame.Sample(0.016f);
        Assert.Equal(GameGenre.CombatJet, frame2.Genre);
        Assert.True(frame2.BoostActive);
        AssertAllFinite(frame2);
    }

    [Fact]
    public async Task MameTcpBridgeSource_LiveLoopbackTcp_StreamsSequentialRomSwitchesAcrossAll4GenresAndRecoversOnDisconnect()
    {
        // Reserve a free non-overlapping port block (basePort .. basePort+4) so parallel xUnit tests on Windows never collide
        int port = 39860;
        for (int candidate = 39860; candidate < 39960; candidate += 10)
        {
            try
            {
                using var probe = new TcpListener(IPAddress.Loopback, candidate);
                probe.Start();
                port = candidate;
                break;
            }
            catch
            {
                // Port busy, try next block
            }
        }

        var hookSettings = new HookSettings { MameTcpPort = port };
        using var mame = new MameTcpBridgeSource(() => hookSettings);
        mame.Start();

        var sequence = new (string Rom, string Adapter, string GenreTag, string ExpectedFamily, GameGenre ExpectedGenre, string ExpectedVehicleContains)[]
        {
            ("outrun",   "outrun",      "racing", "outrun",  GameGenre.ArcadeRacing,     "OutRun"),
            ("shangon",  "superhangon", "bike",   "shangon", GameGenre.ArcadeMotorcycle, "Super Hang-On"),
            ("aburner2", "afterburner", "flight", "aburner", GameGenre.CombatJet,        "After Burner"),
            ("gforce2",  "galaxyforce", "space",  "gforce",  GameGenre.SpaceFlight,      "Galaxy Force"),
            ("chasehq",  "chasehq",     "racing", "chasehq", GameGenre.ArcadeRacing,     "Chase HQ")
        };

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            await using var stream = client.GetStream();
            await using var writer = new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true };

            long expectedMinPackets = 0;
            foreach (var step in sequence)
            {
                string line = $$"""{"adapter":"{{step.Adapter}}","genre":"{{step.GenreTag}}","rom":"{{step.Rom}}","inputs":"live_test","in_game":true,"speed_norm":0.80,"steer":0.35,"lean":0.40,"pitch":-0.50,"roll":0.45,"throttle":0.90,"boost":true,"weapons":true}""";
                await writer.WriteLineAsync(line);
                expectedMinPackets++;

                bool switched = await WaitUntilAsync(
                    () => mame.IsMameConnected &&
                          mame.ActiveRomFamily == step.ExpectedFamily &&
                          mame.PacketsReceived >= expectedMinPackets,
                    timeoutMs: 2500);

                Assert.True(switched, $"Timed out waiting for ROM switch to {step.Rom}");
                Assert.Equal(step.ExpectedFamily, mame.ActiveRomFamily);
                Assert.Equal(step.Adapter, mame.ActiveAdapterName);
                Assert.Equal(step.ExpectedGenre, mame.ActiveRomGenre);
                Assert.Contains(step.ExpectedVehicleContains, mame.ActiveVehicleName, StringComparison.OrdinalIgnoreCase);

                var frame = mame.Sample(0.016f);
                Assert.True(frame.IsSessionRunning);
                Assert.Equal(step.ExpectedGenre, frame.Genre);
                AssertAllFinite(frame);
            }

            Assert.True(mame.PacketsReceived >= sequence.Length);
        }

        // After client closes TCP socket, MameTcpBridgeSource must cleanly recover to flat/paused & reset diagnostics
        bool disconnected = await WaitUntilAsync(() => !mame.IsMameConnected, timeoutMs: 3500);
        Assert.True(disconnected, "Expected MameTcpBridgeSource to detect clean TCP disconnect");
        Assert.Equal(string.Empty, mame.ActiveRomFamily);
        Assert.Equal("None", mame.ActiveAdapterName);
        Assert.Equal("None", mame.ActiveVehicleName);

        var recovered = mame.Sample(0.016f);
        Assert.False(recovered.IsSessionRunning);
        Assert.True(recovered.IsSessionPaused);
        Assert.False(recovered.IsDataValid);
        Assert.Equal(0f, recovered.PitchDegrees, 4);
        Assert.Equal(0f, recovered.RollDegrees, 4);
        Assert.Equal(0f, recovered.LocalSurgeMs2, 4);
        AssertAllFinite(recovered);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 3. TelemetryEngine + StickFfbSynthesizer Multi-Genre Pipeline
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void TelemetryEngine_MameArcadeMotorcycle_ProducesRoadRumbleTurboKickLeanRoll_AndMonoHeadroomSafety()
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.ButtKickerLayout = ButtKickerLayoutMode.SingleUnderSeat;
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;
        cfg.Tuning.HapticsStrength = 1.5f;
        cfg.Tuning.RoadRumbleStrength = 1.5f;
        cfg.Tuning.BoostShakerIntensity = 1.5f;
        cfg.Tuning.OffRoadAndCrashShakerIntensity = 1.5f;
        cfg.Tuning.DriftBuffetShakerIntensity = 1.5f;
        cfg.Tuning.EngineRpmIntensity = 1.5f;
        AppConfig.ApplyGenreSafetyDefaults(cfg.Tuning, GameGenre.ArcadeMotorcycle);

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();

        using var mame = new MameTcpBridgeSource(() => new HookSettings());
        DateTime now = DateTime.UtcNow;

        // First settle at cruise speed without turbo so turbo rising edge fires cleanly
        Assert.True(mame.IngestJsonLine(
            """{"adapter":"superhangon","genre":"bike","rom":"shangon","in_game":true,"speed_norm":0.80,"lean":0.75,"throttle":0.95,"turbo":false}""",
            now));
        for (int i = 0; i < 20; i++)
            engine.ProcessFrame(mame.Sample(Dt), Dt);

        // Engage supercharger turbo + heavy lean + skid + offroad + crash to test both effects AND mono headroom ceiling (<= 2.80f)
        Assert.True(mame.IngestJsonLine(
            """{"adapter":"superhangon","genre":"bike","rom":"shangon","in_game":true,"speed_norm":1.05,"lean":0.90,"throttle":1.0,"turbo":true,"boost":true,"skid":0.85,"offroad":0.75,"crash":0.60}""",
            now));

        bool sawRoadRumble = false;
        bool sawTurboKick = false;
        float maxLeanRoll = 0f;
        float maxGroundSpeedPacket = 0f;

        for (int i = 0; i < 25; i++)
        {
            var raw = mame.Sample(Dt);
            var processed = engine.ProcessFrame(raw, Dt);

            // Exact SingleUnderSeat mono symmetry & anti-clipping headroom safety ceiling
            Assert.Equal(processed.SuspVelFL, processed.SuspVelFR, 5);
            Assert.Equal(processed.SuspVelFL, processed.SuspVelRL, 5);
            Assert.Equal(processed.SuspVelFL, processed.SuspVelRR, 5);
            Assert.InRange(processed.SuspVelFL, 0f, 2.80f);

            if (processed.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerRoadRumble))
                sawRoadRumble = true;
            if (processed.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerBoostShaker))
                sawTurboKick = true;
            if (processed.RollDegrees > maxLeanRoll)
                maxLeanRoll = processed.RollDegrees;

            var pkt = SimHubTelemetryPacket.FromFrame(processed, cfg.SimHub, 1, 1, (ulong)(i + 1), i * Dt, 0);
            if (pkt.GroundSpeedKmh > maxGroundSpeedPacket)
                maxGroundSpeedPacket = pkt.GroundSpeedKmh;
        }

        Assert.True(sawRoadRumble, "ArcadeMotorcycle must produce ground speed ButtKickerRoadRumble");
        Assert.True(sawTurboKick, "ArcadeMotorcycle supercharger turbo must fire ButtKickerBoostShaker");
        Assert.True(maxLeanRoll > 8f, $"ArcadeMotorcycle right lean should produce positive RollDegrees, got {maxLeanRoll}");
        Assert.True(maxGroundSpeedPacket > 250f, $"ArcadeMotorcycle SimHub packet must populate GroundSpeedKmh, got {maxGroundSpeedPacket}");
    }

    [Theory]
    [InlineData("aburner2", "afterburner", "flight", GameGenre.CombatJet)]
    [InlineData("gforce2",  "galaxyforce", "space",  GameGenre.SpaceFlight)]
    public void TelemetryEngine_AndStickFfb_MameCombatJetAndSpaceFlight_ZeroGroundSpeed_FullWeaponsMissileAfterburnerAndHitFusion(
        string rom, string adapter, string genreTag, GameGenre expectedGenre)
    {
        var cfg = new AppConfig();
        cfg.Tuning.MasterGain = 1.0f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.ButtKickerLayout = ButtKickerLayoutMode.SingleUnderSeat;
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;
        cfg.Tuning.HapticsStrength = 1.0f;
        cfg.Tuning.EnableSpeedRoadRumble = true; // Even if enabled, Flight/Space MUST produce ZERO road rumble & ZERO GroundSpeedKmh!
        cfg.Tuning.RoadRumbleStrength = 1.5f;
        cfg.Tuning.EngineRpmIntensity = 1.0f;
        cfg.Tuning.EngineRpmMotionStrength = 0.6f;
        cfg.Tuning.WeaponShakerIntensity = 1.0f;
        cfg.Tuning.WeaponRecoilMotionStrength = 0.8f;
        cfg.Tuning.MissileShakerIntensity = 1.0f;
        cfg.Tuning.MissileLaunchStrength = 1.0f;
        cfg.Tuning.BoostShakerIntensity = 1.0f;
        cfg.Tuning.BoostMotionStrength = 0.8f;
        cfg.Tuning.BoostSustainShakerIntensity = 1.0f;
        cfg.Tuning.BoostSustainMotionStrength = 0.8f;
        cfg.Impact.MotionHitStrength = 1.2f;
        cfg.Impact.ButtKickerHitStrength = 1.2f;
        cfg.Impact.StickFfbHitStrength = 1.2f;
        cfg.StickFfb.Enabled = true;
        cfg.StickFfb.MasterGain = 0.85f;
        AppConfig.ApplyGenreSafetyDefaults(cfg.Tuning, expectedGenre);

        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.EngageOutput();
        var ffb = new StickFfbSynthesizer();

        using var mame = new MameTcpBridgeSource(() => new HookSettings());
        DateTime now = DateTime.UtcNow;

        // 1. Baseline cruise (no boost/weapons/missile/hit) -> settle soft-start + engine RPM vibration
        Assert.True(mame.IngestJsonLine(
            $$"""{"adapter":"{{adapter}}","genre":"{{genreTag}}","rom":"{{rom}}","in_game":true,"speed_norm":0.75,"pitch":-0.25,"roll":0.20,"throttle":0.75,"boost":false,"weapons":false,"missile":false,"hit":0.0}""",
            now));

        bool sawEngineBk = false;
        bool sawEngineMotion = false;
        for (int i = 0; i < 45; i++)
        {
            var raw = mame.Sample(Dt);
            var proc = engine.ProcessFrame(raw, Dt);
            var pkt = SimHubTelemetryPacket.FromFrame(proc, cfg.SimHub, 1, 1, (ulong)(i + 1), i * Dt, 0);

            Assert.Equal(expectedGenre, proc.Genre);
            Assert.Equal(0f, pkt.GroundSpeedKmh, 5); // ZERO hidden car speed rumble!
            Assert.False(proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerRoadRumble));

            if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerEngineRpm)) sawEngineBk = true;
            if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionEngineRumble)) sawEngineMotion = true;
            ffb.Synthesize(raw, proc, cfg.StickFfb, isEmergencyParked: false, Dt, cfg.Impact.StickFfbHitStrength, motionEnabled: true);
        }
        Assert.True(sawEngineBk, $"{rom} must produce active ButtKickerEngineRpm");
        Assert.True(sawEngineMotion, $"{rom} must produce active MotionEngineRumble");

        // 2. Engage guns + missile + afterburner kick & sustain (run 35 frames = 0.35s across Phase 1 kick + Phase 2 sustain)
        Assert.True(mame.IngestJsonLine(
            $$"""{"adapter":"{{adapter}}","genre":"{{genreTag}}","rom":"{{rom}}","in_game":true,"speed_norm":1.05,"pitch":-0.55,"roll":0.45,"throttle":1.0,"boost":true,"weapons":true,"missile":true,"hit":0.0}""",
            now));

        bool sawGunBk = false, sawGunMotion = false;
        bool sawMissileBk = false, sawMissileMotion = false;
        bool sawBoostKickBk = false, sawBoostSustainBk = false;
        bool sawBoostKickMotion = false, sawBoostSustainMotion = false;
        bool sawStickGuns = false, sawStickMissile = false, sawStickBoostSustain = false;

        for (int i = 0; i < 35; i++)
        {
            var raw = mame.Sample(Dt);
            var proc = engine.ProcessFrame(raw, Dt);
            var pkt = SimHubTelemetryPacket.FromFrame(proc, cfg.SimHub, 1, 1, (ulong)(100 + i), i * Dt, 0);
            Assert.Equal(0f, pkt.GroundSpeedKmh, 5);
            Assert.False(proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerRoadRumble));

            if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerGunShaker)) sawGunBk = true;
            if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionGunRecoil)) sawGunMotion = true;
            if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerMissileShaker)) sawMissileBk = true;
            if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionMissileKick)) sawMissileMotion = true;
            if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerBoostShaker)) sawBoostKickBk = true;
            if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerBoostSustain)) sawBoostSustainBk = true;
            if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionBoostKick)) sawBoostKickMotion = true;
            if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionBoostSustain)) sawBoostSustainMotion = true;

            var cmd = ffb.Synthesize(raw, proc, cfg.StickFfb, isEmergencyParked: false, Dt, cfg.Impact.StickFfbHitStrength, motionEnabled: true);
            if (cmd.ActiveEffects.HasFlag(ActiveStickFfbEffects.GunRecoil)) sawStickGuns = true;
            if (cmd.ActiveEffects.HasFlag(ActiveStickFfbEffects.MissileKick)) sawStickMissile = true;
            if (cmd.ActiveEffects.HasFlag(ActiveStickFfbEffects.BoostSustain)) sawStickBoostSustain = true;
        }

        Assert.True(sawGunBk && sawGunMotion && sawStickGuns, $"{rom} must fire Gun Recoil across Motion, ButtKicker, and Stick FFB");
        Assert.True(sawMissileBk && sawMissileMotion && sawStickMissile, $"{rom} must fire Missile Kick across Motion, ButtKicker, and Stick FFB");
        Assert.True(sawBoostKickBk && sawBoostKickMotion, $"{rom} must fire Afterburner Kick on Motion & ButtKicker");
        Assert.True(sawBoostSustainBk && sawBoostSustainMotion && sawStickBoostSustain, $"{rom} must fire Afterburner Sustain across Motion, ButtKicker, and Stick FFB");

        // 3. Direct MAME v3 "hit" impact fusion (without audio/screen detector firing!) on Motion + ButtKicker + Stick FFB
        Assert.True(mame.IngestJsonLine(
            $$"""{"adapter":"{{adapter}}","genre":"{{genreTag}}","rom":"{{rom}}","in_game":true,"speed_norm":0.85,"pitch":0.0,"roll":0.0,"throttle":0.80,"boost":false,"weapons":false,"missile":false,"hit":0.88}""",
            now));

        bool sawHitMotion = false, sawHitBk = false, sawHitStick = false;
        for (int i = 0; i < 10; i++)
        {
            var raw = mame.Sample(Dt);
            var proc = engine.ProcessFrame(raw, Dt);
            Assert.True(proc.HitImpactIntensity >= 0.85f);

            if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.MotionHitImpact)) sawHitMotion = true;
            if (proc.ActiveEffects.HasFlag(ActiveOutputEffects.ButtKickerHitImpact)) sawHitBk = true;

            var cmd = ffb.Synthesize(raw, proc, cfg.StickFfb, isEmergencyParked: false, Dt, cfg.Impact.StickFfbHitStrength, motionEnabled: true);
            if (cmd.ActiveEffects.HasFlag(ActiveStickFfbEffects.HitImpact)) sawHitStick = true;
        }

        Assert.True(sawHitMotion, $"{rom} direct MAME hit must drive MotionHitImpact");
        Assert.True(sawHitBk, $"{rom} direct MAME hit must drive ButtKickerHitImpact");
        Assert.True(sawHitStick, $"{rom} direct MAME hit must drive StickHitImpact");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 4. Per-ROM Tuning Persistence (AppConfig)
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void AppConfig_PerRomMameTuningKeysSwitchingSafetyInheritance_AndSaveLoadRoundTrip()
    {
        // Key building & parsing (BuildMameRomProfileKey normalizes case/whitespace & is idempotent)
        Assert.Equal("mame_arcade_racing", AppConfig.BuildMameRomProfileKey(null));
        Assert.Equal("mame_arcade_racing", AppConfig.BuildMameRomProfileKey("   "));
        Assert.Equal("mame_arcade_racing::outrun", AppConfig.BuildMameRomProfileKey("OutRun"));
        Assert.Equal("mame_arcade_racing::outrun", AppConfig.BuildMameRomProfileKey("mame_arcade_racing::outrun"));
        Assert.Equal("mame_arcade_racing::aburner", AppConfig.BuildMameRomProfileKey(MameRomCatalog.NormalizeRomFamily("aburner2")));
        Assert.Equal("mame_arcade_racing::gforce", AppConfig.BuildMameRomProfileKey(MameRomCatalog.NormalizeRomFamily("gforce2")));
        Assert.Equal("mame_arcade_racing::shangon", AppConfig.BuildMameRomProfileKey(MameRomCatalog.NormalizeRomFamily("shangon1")));

        Assert.True(AppConfig.TryParseMameRomProfileKey("mame_arcade_racing::outrun", out string p1) && p1 == "outrun");
        Assert.True(AppConfig.TryParseMameRomProfileKey("MAME_ARCADE_RACING::ABURNER", out string p2) && p2 == "aburner");
        Assert.False(AppConfig.TryParseMameRomProfileKey("mame_arcade_racing", out _));
        Assert.False(AppConfig.TryParseMameRomProfileKey("mame_arcade_racing::", out _));
        Assert.False(AppConfig.TryParseMameRomProfileKey("ace_combat_7", out _));

        // Base MAME defaults saved first
        var cfg = new AppConfig { ActiveGameId = AppConfig.MameGameId };
        cfg.Tuning.MasterGain = 0.62f;
        cfg.Tuning.HapticsStrength = 0.88f;
        cfg.StickFfb.MasterGain = 0.72f;
        cfg.SaveActiveGameTuningProfile(AppConfig.MameGameId, "MAME Base");

        // Switch across 5 ROMs across all 4 genres: outrun -> chasehq -> aburner2 -> gforce2 -> shangon
        // First visit to each inherits base MAME defaults (0.62 / 0.88 / 0.72) + genre-appropriate safety limits!
        string activeKey = AppConfig.MameGameId;

        // 1) outrun (ArcadeRacing)
        Assert.False(cfg.SwitchMameRomTuningProfile(activeKey, "outrun"));
        activeKey = AppConfig.BuildMameRomProfileKey("outrun");
        Assert.Equal(0.62f, cfg.Tuning.MasterGain, 3);
        Assert.Equal(0.88f, cfg.Tuning.HapticsStrength, 3);
        Assert.False(cfg.Tuning.UseSpaceRollFolding);
        Assert.Equal(14f, cfg.Tuning.MaxPitchAngleDeg);
        Assert.Equal(20f, cfg.Tuning.MaxRollAngleDeg);
        cfg.Tuning.MasterGain = 0.41f;
        cfg.Tuning.RoadRumbleStrength = 1.35f;

        // 2) chasehq (ArcadeRacing)
        Assert.False(cfg.SwitchMameRomTuningProfile(activeKey, "chasehq"));
        activeKey = AppConfig.BuildMameRomProfileKey("chasehq");
        Assert.Equal(0.62f, cfg.Tuning.MasterGain, 3); // Inherited from base MAME, NOT outrun!
        cfg.Tuning.MasterGain = 0.55f;
        cfg.Tuning.BoostShakerIntensity = 1.65f;

        // 3) aburner2 (CombatJet)
        Assert.False(cfg.SwitchMameRomTuningProfile(activeKey, "aburner2", GameGenre.CombatJet));
        activeKey = AppConfig.BuildMameRomProfileKey("aburner2");
        Assert.Equal("mame_arcade_racing::aburner2", activeKey);
        Assert.Equal(0.62f, cfg.Tuning.MasterGain, 3);
        Assert.True(cfg.Tuning.UseSpaceRollFolding);
        Assert.Equal(28f, cfg.Tuning.MaxPitchAngleDeg);
        Assert.Equal(30f, cfg.Tuning.MaxRollAngleDeg);
        Assert.Equal(2.6f, cfg.Tuning.MaxGForceClamp);
        cfg.Tuning.MasterGain = 0.78f;
        cfg.StickFfb.GunRecoilGain = 1.45f;

        // 4) gforce2 (SpaceFlight)
        Assert.False(cfg.SwitchMameRomTuningProfile(activeKey, "gforce2", GameGenre.SpaceFlight));
        activeKey = AppConfig.BuildMameRomProfileKey("gforce2");
        Assert.Equal("mame_arcade_racing::gforce2", activeKey);
        Assert.Equal(0.62f, cfg.Tuning.MasterGain, 3);
        Assert.True(cfg.Tuning.UseSpaceRollFolding);
        Assert.Equal(25f, cfg.Tuning.MaxPitchAngleDeg);
        Assert.Equal(26f, cfg.Tuning.MaxRollAngleDeg);
        cfg.Tuning.MasterGain = 0.68f;
        cfg.Impact.ButtKickerHitStrength = 1.55f;

        // 5) shangon (ArcadeMotorcycle)
        Assert.False(cfg.SwitchMameRomTuningProfile(activeKey, "shangon", GameGenre.ArcadeMotorcycle));
        activeKey = AppConfig.BuildMameRomProfileKey("shangon");
        Assert.Equal(0.62f, cfg.Tuning.MasterGain, 3);
        Assert.False(cfg.Tuning.UseSpaceRollFolding);
        Assert.Equal(16f, cfg.Tuning.MaxPitchAngleDeg);
        Assert.Equal(28f, cfg.Tuning.MaxRollAngleDeg);
        cfg.Tuning.MasterGain = 0.51f;
        cfg.Tuning.RollGain = 1.25f;
        cfg.SaveActiveGameTuningProfile(activeKey);

        // Round-trip through AppConfig.Save / AppConfig.Load
        string tempFile = Path.Combine(Path.GetTempPath(), $"mf_per_rom_test_{Guid.NewGuid():N}.json");
        try
        {
            cfg.Save(tempFile);
            var loaded = AppConfig.Load(tempFile);

            // Switch back through all 5 ROMs and verify every independent slider survived intact!
            Assert.True(loaded.SwitchMameRomTuningProfile(activeKey, "outrun", saveOutgoing: false));
            Assert.Equal(0.41f, loaded.Tuning.MasterGain, 3);
            Assert.Equal(1.35f, loaded.Tuning.RoadRumbleStrength, 3);

            Assert.True(loaded.SwitchMameRomTuningProfile("mame_arcade_racing::outrun", "chasehq", saveOutgoing: false));
            Assert.Equal(0.55f, loaded.Tuning.MasterGain, 3);
            Assert.Equal(1.65f, loaded.Tuning.BoostShakerIntensity, 3);

            Assert.True(loaded.SwitchMameRomTuningProfile("mame_arcade_racing::chasehq", "aburner2", saveOutgoing: false));
            Assert.Equal(0.78f, loaded.Tuning.MasterGain, 3);
            Assert.Equal(1.45f, loaded.StickFfb.GunRecoilGain, 3);
            Assert.Equal(30f, loaded.Tuning.MaxRollAngleDeg, 3);

            Assert.True(loaded.SwitchMameRomTuningProfile("mame_arcade_racing::aburner2", "gforce2", saveOutgoing: false));
            Assert.Equal(0.68f, loaded.Tuning.MasterGain, 3);
            Assert.Equal(1.55f, loaded.Impact.ButtKickerHitStrength, 3);

            Assert.True(loaded.SwitchMameRomTuningProfile("mame_arcade_racing::gforce2", "shangon", saveOutgoing: false));
            Assert.Equal(0.51f, loaded.Tuning.MasterGain, 3);
            Assert.Equal(1.25f, loaded.Tuning.RollGain, 3);
            Assert.Equal(28f, loaded.Tuning.MaxRollAngleDeg, 3);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 5. Recursive MAME Plugin Installer (MamePluginInstallerService)
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void MamePluginInstallerService_RecursiveInstallStalePruningIniEnableAndAdapterCount()
    {
        string repoRoot = ResolveRepoRoot();
        string hooksRoot = Path.Combine(repoRoot, "hooks");

        // Locate built SquadronsTelemetry.Windows.dll (matches current config first, then fallback)
        bool isRelease = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
        string[] dllCandidates = isRelease
            ? [
                Path.Combine(repoRoot, "src", "SquadronsTelemetry.Windows", "bin", "Release", "net8.0-windows", "SquadronsTelemetry.Windows.dll"),
                Path.Combine(repoRoot, "src", "SquadronsTelemetry.Windows", "bin", "Debug", "net8.0-windows", "SquadronsTelemetry.Windows.dll")
              ]
            : [
                Path.Combine(repoRoot, "src", "SquadronsTelemetry.Windows", "bin", "Debug", "net8.0-windows", "SquadronsTelemetry.Windows.dll"),
                Path.Combine(repoRoot, "src", "SquadronsTelemetry.Windows", "bin", "Release", "net8.0-windows", "SquadronsTelemetry.Windows.dll")
              ];

        string? windowsDll = dllCandidates.FirstOrDefault(File.Exists);
        Assert.True(windowsDll != null, "SquadronsTelemetry.Windows.dll not found — build solution before running tests.");

        Assembly winAsm = Assembly.LoadFrom(windowsDll);
        Type? installerType = winAsm.GetType("SquadronsTelemetry.Windows.SimHub.MamePluginInstallerService");
        Assert.NotNull(installerType);

        // 1. CountBundledAdapters(hooksRoot) == 9 & GetBundledAdapterNames(hooksRoot)
        MethodInfo countMethod = installerType.GetMethod("CountBundledAdapters", [typeof(string)])!;
        MethodInfo namesMethod = installerType.GetMethod("GetBundledAdapterNames", [typeof(string)])!;
        MethodInfo installMethod = installerType.GetMethod("InstallMamePlugin", [typeof(string), typeof(string)])!;
        Assert.NotNull(countMethod);
        Assert.NotNull(namesMethod);
        Assert.NotNull(installMethod);

        int adapterCount = (int)countMethod.Invoke(null, [hooksRoot])!;
        Assert.Equal(9, adapterCount);

        var adapterNames = ((IReadOnlyList<string>)namesMethod.Invoke(null, [hooksRoot])!).ToArray();
        Assert.Equal(
            new[] { "afterburner", "chasehq", "galaxyforce", "model2_racers", "outrun", "powerdrift", "spaceharrier", "starwars", "superhangon" },
            adapterNames);

        // 2. Full recursive install + stale .lua pruning + non-.lua & sibling plugin preservation + plugin.ini auto-enable
        string tempMame = Path.Combine(Path.GetTempPath(), $"mf_mame_install_test_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempMame);

            // Seed pre-existing stale .lua adapter, non-.lua user note inside games/, sibling plugin, and disabled plugin.ini
            string existingGamesDir = Path.Combine(tempMame, "plugins", "simhub_bridge", "games");
            string siblingDir = Path.Combine(tempMame, "plugins", "hiscore");
            Directory.CreateDirectory(existingGamesDir);
            Directory.CreateDirectory(siblingDir);

            string staleLua = Path.Combine(existingGamesDir, "obsolete_adapter.lua");
            string userNote = Path.Combine(existingGamesDir, "README.txt");
            string siblingLua = Path.Combine(siblingDir, "init.lua");
            string pluginIni = Path.Combine(tempMame, "plugin.ini");

            File.WriteAllText(staleLua, "-- stale");
            File.WriteAllText(userNote, "keep me");
            File.WriteAllText(siblingLua, "-- sibling plugin");
            File.WriteAllText(pluginIni, "# MAME plugins\nhiscore 1\nsimhub_bridge 0\ncheat 1\n");

            object result = installMethod.Invoke(null, [tempMame, hooksRoot])!;
            bool success = (bool)result.GetType().GetProperty("Success")!.GetValue(result)!;
            string message = (string)result.GetType().GetProperty("Message")!.GetValue(result)!;

            Assert.True(success, $"InstallMamePlugin failed: {message}");
            Assert.Contains("9 game adapters", message);
            Assert.Contains("Removed 1 stale game adapter", message);

            string dstPlugin = Path.Combine(tempMame, "plugins", "simhub_bridge");
            Assert.True(File.Exists(Path.Combine(dstPlugin, "init.lua")));
            Assert.True(File.Exists(Path.Combine(dstPlugin, "plugin.json")));

            foreach (string name in adapterNames)
                Assert.True(File.Exists(Path.Combine(existingGamesDir, $"{name}.lua")), $"Missing copied adapter {name}.lua");

            // Stale .lua pruned; non-.lua & sibling plugin untouched!
            Assert.False(File.Exists(staleLua), "Stale *.lua in simhub_bridge/games must be pruned");
            Assert.True(File.Exists(userNote), "Non-.lua files in simhub_bridge/games must be preserved");
            Assert.True(File.Exists(siblingLua), "Sibling plugins must NEVER be touched");

            // plugin.ini updated cleanly
            string iniAfter = File.ReadAllText(pluginIni);
            Assert.Contains("simhub_bridge             1", iniAfter);
            Assert.DoesNotContain("simhub_bridge 0", iniAfter);
            Assert.Contains("hiscore 1", iniAfter);
            Assert.Contains("cheat 1", iniAfter);

            // Missing MAME folder rejected safely
            object badResult = installMethod.Invoke(null, [Path.Combine(tempMame, "nonexistent_dir"), hooksRoot])!;
            Assert.False((bool)badResult.GetType().GetProperty("Success")!.GetValue(badResult)!);
        }
        finally
        {
            if (Directory.Exists(tempMame))
                Directory.Delete(tempMame, recursive: true);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 6. Modular MAME Lua Adapter Audit Test
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void ModularMameLuaPlugin_ManifestAndAllNineAdapters_ExistWithVerifiedTagsAndZeroCpuRamReads()
    {
        string repoRoot = ResolveRepoRoot();
        string pluginRoot = Path.Combine(repoRoot, "hooks", "mame", "simhub_bridge");
        string initPath = Path.Combine(pluginRoot, "init.lua");
        string manifestPath = Path.Combine(pluginRoot, "plugin.json");
        string gamesDir = Path.Combine(pluginRoot, "games");

        Assert.True(File.Exists(initPath));
        Assert.True(File.Exists(manifestPath));
        Assert.True(Directory.Exists(gamesDir));

        // Verify plugin.json version == "3.5.1"
        using (var doc = JsonDocument.Parse(File.ReadAllText(manifestPath)))
        {
            var plugin = doc.RootElement.GetProperty("plugin");
            Assert.Equal("simhub_bridge", plugin.GetProperty("name").GetString());
            Assert.Equal("3.5.1", plugin.GetProperty("version").GetString());
        }

        // Verify exact 9 modular adapters exist and have verified MAME driver tags/outputs/shares
        var expectedAdapters = new Dictionary<string, string[]>
        {
            ["outrun.lua"]        = [":ADC.0", ":ADC.1", ":ADC.2", ":ADC.3", ":SERVICE", ":textram", "0xCB6", "0xDB4", ":soundcpu", "0xFA20", "0xFA2E", "0xFA60", "0xFA6E", "read_port_analog", "Vibration_motor", "Bank_Motor_Direction", "Brake_lamp", "offroad_flag", "crash_flag", "curvature", "slope", "gear_high", "hud_missing_frames", "last_hud_speed_kmh", "hud_glitch_frames"],
            ["chasehq.lua"]       = [":DSWA", ":STEER", ":STICKX", ":STICKY", "genout5", "genout6", "genout7", "nightstr"],
            ["afterburner.lua"]   = [":mainpcb:ADC0", ":ADC.5", "left_motor_position_nor", "right_motor_position_nor", "crash_lamp", "P1_Gun_Recoil"],
            ["galaxyforce.lua"]   = [":ADC.0", ":ADC.1", ":ADC.2", ":GENERAL", "gforce2"],
            ["spaceharrier.lua"]  = [":ADC0", ":ADC1", ":SERVICE", "sharrier"],
            ["superhangon.lua"]   = [":ADC.0", ":ADC0", ":SERVICE", ":UNKNOWN", "shangon", "enduror", "gprider", "abcop"],
            ["powerdrift.lua"]    = ["bank_motor_position", "vibration_motor", "upright_wheel_motor", "MA_Steering_Wheel_motor", "pdrift", "smgp"],
            ["starwars.lua"]      = [":STICKX", ":STICKY", ":IN0", ":IN1", "led0", "starwars", "esb"],
            ["model2_racers.lua"] = [":STEER", ":ACCEL", ":BRAKE", ":IN1", ":IN2", "daytona", "srally", "indy500", "stcc", "sgt24h", "overrev"]
        };

        string[] actualLuaFiles = Directory.GetFiles(gamesDir, "*.lua").Select(Path.GetFileName).OrderBy(n => n).ToArray()!;
        Assert.Equal(expectedAdapters.Keys.OrderBy(n => n).ToArray(), actualLuaFiles);

        // Strictly forbid unverified 68000 workram guesses across all scripts
        string[] forbiddenUnverifiedRamTokens = ["0x6080D", "0x60A00", "0x60A16", "0x60A18"];

        // Audit init.lua + all 9 games/*.lua for zero unverified 68k workram guesses, non-blocking listening socket, & MAME 0.251 compatibility
        string initContent = File.ReadAllText(initPath);
        Assert.Contains("3.5.1", initContent);
        Assert.Contains("\"game_name\":\"%s\"", initContent);
        Assert.Contains("\"parent_rom\":\"%s\"", initContent);
        Assert.Contains("sys.description", initContent);
        Assert.Contains("read_port_analog", initContent);
        Assert.Contains("share_u16", initContent);
        Assert.Contains("cpu_u8", initContent);
        Assert.Contains("cpu_u16", initContent);
        Assert.Contains("analog_reverse", initContent);
        Assert.Contains("emu.file, \"\", 7", initContent);
        Assert.Contains("emu.file, \"rwc\"", initContent);
        Assert.Contains("LISTEN_PORTS", initContent);
        Assert.DoesNotContain("emu.file, \"w\"", initContent); // Strictly forbid blocking Windows client connect() on MAME main thread!
        Assert.Contains("universal", initContent);
        Assert.Contains("register_start", initContent);
        Assert.Contains("register_stop", initContent);
        Assert.Contains("register_frame", initContent);
        Assert.Contains("register_periodic", initContent);
        Assert.Contains("set_folder", initContent);
        foreach (string bad in forbiddenUnverifiedRamTokens)
            Assert.DoesNotContain(bad, initContent, StringComparison.OrdinalIgnoreCase);

        foreach (var (fileName, requiredTokens) in expectedAdapters)
        {
            string fullPath = Path.Combine(gamesDir, fileName);
            string content = File.ReadAllText(fullPath);

            foreach (string bad in forbiddenUnverifiedRamTokens)
                Assert.DoesNotContain(bad, content, StringComparison.OrdinalIgnoreCase);

            foreach (string token in requiredTokens)
                Assert.Contains(token, content);

            Assert.Contains("return adapter", content);
        }
    }

    // ── MAME Zero-Motion Regression Tests (v2.21.0-alpha.3) ───────────────────

    [Fact]
    public void WinMmAxisCapabilities_TwoAxisStickAndCenteredRotary_PreventPhantomBrakeLock()
    {
        // Case 1: 2-axis flight stick (e.g. MOZA AB9) with wCaps = 0 (only X & Y exist)
        Assert.True(WinMmAxisCapabilities.HasAxis(0u, hasCaps: true, axisSlot: 0));
        Assert.True(WinMmAxisCapabilities.HasAxis(0u, hasCaps: true, axisSlot: 1));
        Assert.False(WinMmAxisCapabilities.HasAxis(0u, hasCaps: true, axisSlot: 2)); // Z absent
        Assert.False(WinMmAxisCapabilities.HasAxis(0u, hasCaps: true, axisSlot: 4)); // U (Brake) absent

        bool moved = false;
        float rest = 0f;
        bool init = false;
        // WinMM reports 32767 (0.0) or 65535 (+1.0) on non-existent U axis -> must resolve to 0.0 (zero phantom brake!)
        Assert.Equal(0f, WinMmAxisCapabilities.ResolveBrakeAxis01(0.0f, axisPresent: false, invert: false, ref moved, ref rest, ref init));
        Assert.Equal(0f, WinMmAxisCapabilities.ResolveBrakeAxis01(1.0f, axisPresent: false, invert: false, ref moved, ref rest, ref init));
        Assert.Equal(0f, WinMmAxisCapabilities.ResolveUnipolarAxis01(0.0f, axisPresent: false, invert: true));

        // Case 2: 6-axis HOTAS with a centered untouched U rotary sitting dead-center (0.0)
        Assert.True(WinMmAxisCapabilities.HasAxis(WinMmAxisCapabilities.JoyCapsHasU, hasCaps: true, axisSlot: 4));
        bool rotaryMoved = false;
        float rotaryRest = 0f;
        bool rotaryInit = false;
        Assert.Equal(0f, WinMmAxisCapabilities.ResolveBrakeAxis01(0.0f, axisPresent: true, invert: false, ref rotaryMoved, ref rotaryRest, ref rotaryInit));
        Assert.False(rotaryMoved);
        // Once the user intentionally moves that axis (> 0.08 delta), it tracks smoothly across [0, 1]
        float pressed = WinMmAxisCapabilities.ResolveBrakeAxis01(0.60f, axisPresent: true, invert: false, ref rotaryMoved, ref rotaryRest, ref rotaryInit);
        Assert.True(rotaryMoved);
        Assert.InRange(pressed, 0.79f, 0.81f);

        // Case 3: Real unpressed racing brake pedal resting at -1.0 endpoint tracks immediately
        bool pedalMoved = false;
        float pedalRest = 0f;
        bool pedalInit = false;
        Assert.Equal(0f, WinMmAxisCapabilities.ResolveBrakeAxis01(-1.0f, axisPresent: true, invert: false, ref pedalMoved, ref pedalRest, ref pedalInit));
        Assert.True(pedalMoved);
        float halfPedal = WinMmAxisCapabilities.ResolveBrakeAxis01(0.0f, axisPresent: true, invert: false, ref pedalMoved, ref pedalRest, ref pedalInit);
        Assert.InRange(halfPedal, 0.49f, 0.51f);
    }

    [Fact]
    public void ControllerPhysics_MameOutRunHighGearAndGas_BuildsSpeedAndProducesStrongMotion()
    {
        var mameProfile = GameProfileCatalog.GetById(AppConfig.MameGameId);
        var bindings = new HotasBindingSettings { ShipPresetName = "Ferrari Testarossa (OutRun)" };
        var fakeInput = new StaticFlightInputProvider(new FlightControlInput
        {
            Roll = 0.85f,       // Hard right turn
            Throttle = 1.0f,    // Full gas
            Brake = 0.0f,       // Zero phantom brake
            DriftHeld = true,   // High Gear in OutRun (MaxGears == 2) — must NOT trigger handbrake braking!
            ActiveDeviceName = "MOZA AB9 + Keyboard",
            HasActiveDevice = true
        });

        var src = new FlightModelTelemetrySource(fakeInput, () => bindings, () => mameProfile);
        src.Start();

        TelemetryFrame last = new();
        float peakSwayMs2 = 0f;
        for (int i = 0; i < 300; i++)
        {
            last = src.Sample(1f / 60f);
            if (i >= 270)
                peakSwayMs2 = MathF.Max(peakSwayMs2, MathF.Abs(last.LocalSwayMs2));
        }

        Assert.True(last.SpeedKmh > 220f, $"Expected OutRun to accelerate past 220 km/h in High Gear, got {last.SpeedKmh:F1} km/h");
        Assert.True(MathF.Abs(last.RollDegrees) > 6.0f, $"Expected clear cornering roll (>6 deg), got {last.RollDegrees:F2} deg");
        Assert.True(peakSwayMs2 > 8.0f, $"Expected clear cornering sway (>8 m/s^2), got peak {peakSwayMs2:F2} m/s^2");
        Assert.Equal("2", last.Gear);
    }

    [Fact]
    public async Task MameTcpBridge_OutRunThroughTelemetryEngine_ProducesLivelyBoundedMotionAndReportsLivePort()
    {
        int basePort = 39830;
        int mameListenPort = basePort + 1;
        using var mameListener = new TcpListener(IPAddress.Loopback, mameListenPort);
        mameListener.Start();

        var cfg = new AppConfig
        {
            ActiveGameId = AppConfig.MameGameId,
            ActiveSource = TelemetrySourceMode.MameTcpHook
        };
        cfg.Hooks.MameTcpPort = basePort;
        cfg.SimHub.OutputEnabled = true;
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;
        cfg.Tuning.MasterGain = 0.70f;
        cfg.Tuning.SoftStartSeconds = 0.10f;

        using var bridge = new MameTcpBridgeSource(() => cfg.Hooks);
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.RegisterSource(bridge);
        bridge.Start();

        try
        {
            using var acceptCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using TcpClient mameSide = await mameListener.AcceptTcpClientAsync(acceptCts.Token);
            using NetworkStream stream = mameSide.GetStream();

            // Verify handshake bytes ("MF\n") arrive immediately
            byte[] buf = new byte[16];
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            int n = await stream.ReadAsync(buf, readCts.Token);
            Assert.Contains("MF", Encoding.ASCII.GetString(buf, 0, n));

            // Stream high-speed right-hand OutRun curve frames
            string json = "{\"adapter\":\"outrun\",\"genre\":\"racing\",\"rom\":\"outrun\",\"inputs\":\"steer+gas+brake+gear(tog)\"," +
                          "\"in_game\":true,\"paused\":false,\"speed\":0.92,\"curvature\":0.85,\"slope\":0.25," +
                          "\"offroad_flag\":0,\"crash_flag\":0,\"gear_high\":1,\"speed_norm\":0.92," +
                          "\"steer\":0.85,\"throttle\":1.0,\"brake\":0.0,\"gear\":\"2\"}\n";
            byte[] payload = Encoding.UTF8.GetBytes(json);

            TelemetryFrame engineOut = new();
            for (int i = 0; i < 60; i++)
            {
                await stream.WriteAsync(payload, readCts.Token);
                await stream.FlushAsync(readCts.Token);
                if (i == 0)
                    Assert.True(await WaitUntilAsync(() => bridge.IsMameConnected, 2000));
                engineOut = engine.ProcessFrame(bridge.Sample(1f / 60f), 1f / 60f);
                await Task.Delay(5);
            }

            Assert.Equal(mameListenPort, bridge.ConnectedPort);
            Assert.True(MathF.Abs(engineOut.RollDegrees) > 3.5f,
                $"Expected clearly felt OutRun corner roll (>3.5 deg at default 0.70 MasterGain), got {engineOut.RollDegrees:F2} deg");
            Assert.True(MathF.Abs(engineOut.LocalSwayMs2) > 3.0f,
                $"Expected clearly felt OutRun lateral sway (>3.0 m/s^2 at default 0.70 MasterGain), got {engineOut.LocalSwayMs2:F2} m/s^2");
            Assert.InRange(MathF.Abs(engineOut.RollDegrees), 3.5f, cfg.Tuning.MaxRollAngleDeg + 0.1f);
        }
        finally
        {
            bridge.Stop();
            mameListener.Stop();
        }
    }

    [Fact]
    public async Task MameTcpBridge_DelayedMameHandshake_ResendsHandshakeAndRecoversCleanly()
    {
        int basePort = 39840;
        int mameListenPort = basePort + 1;
        using var mameListener = new TcpListener(IPAddress.Loopback, mameListenPort);
        mameListener.Start();

        var hooks = new HookSettings { MameTcpPort = basePort };
        using var bridge = new MameTcpBridgeSource(() => hooks);
        bridge.Start();

        try
        {
            using var acceptCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using TcpClient mameSide = await mameListener.AcceptTcpClientAsync(acceptCts.Token);
            using NetworkStream stream = mameSide.GetStream();

            // Consume first handshake and intentionally stay silent past the 2s ReceiveTimeout (simulating MAME boot screen)
            byte[] buf1 = new byte[16];
            int n1 = await stream.ReadAsync(buf1, acceptCts.Token);
            Assert.Contains("MF", Encoding.ASCII.GetString(buf1, 0, n1));

            // Wait for the automatic handshake re-send after the first 2s timeout
            byte[] buf2 = new byte[16];
            using var resendCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            int n2 = await stream.ReadAsync(buf2, resendCts.Token);
            Assert.Contains("MF", Encoding.ASCII.GetString(buf2, 0, n2));

            // Now stream a valid OutRun frame and verify live connection recovers cleanly
            byte[] line = Encoding.UTF8.GetBytes("{\"adapter\":\"outrun\",\"genre\":\"racing\",\"rom\":\"outrun\",\"in_game\":true,\"speed\":0.75,\"curvature\":0.50,\"gear_high\":1}\n");
            await stream.WriteAsync(line, resendCts.Token);
            await stream.FlushAsync(resendCts.Token);

            Assert.True(await WaitUntilAsync(() => bridge.IsMameConnected && bridge.ConnectedPort == mameListenPort, 2000));
            Assert.Equal("outrun", bridge.ActiveRomName);
        }
        finally
        {
            bridge.Stop();
            mameListener.Stop();
        }
    }

    [Fact]
    public void UiCleanupAndSimHubBanner_MatchRequestedLayoutAndHalfHeightDimensions()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

        // 1. Verify simhub/icon.jpg is a valid high-resolution 1024x512 JPEG (exact 2:1 half-height banner proportions)
        string iconPath = Path.Combine(repoRoot, "simhub", "icon.jpg");
        Assert.True(File.Exists(iconPath), $"Missing {iconPath}");
        byte[] jpg = File.ReadAllBytes(iconPath);
        Assert.True(TryReadJpegDimensions(jpg, out int width, out int height), "simhub/icon.jpg must be a valid JPEG.");
        Assert.Equal(1024, width);
        Assert.Equal(512, height);
        Assert.Equal(height * 2, width);

        // 2. Verify 4-section Collapsible Sidebar Rail workspace (Dashboard & HUD, Game & Controllers, Tuning & Effects, Apps & Settings)
        string mainWindowXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "SquadronsTelemetry.App", "MainWindow.xaml"));
        Assert.Contains("Nav: Dashboard &amp; HUD", mainWindowXaml);
        Assert.Contains("Nav: Game &amp; Controllers", mainWindowXaml);
        Assert.Contains("Nav: Tuning &amp; Effects", mainWindowXaml);
        Assert.Contains("Nav: Apps &amp; Settings", mainWindowXaml);
        Assert.DoesNotContain("SIMHUB &amp; HEALTH CHECK", mainWindowXaml);

        // 3. Verify Configure Applications view has MAME directory browse + 1-click configuration + health checks + diagnostic logs
        string appConfigXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "SquadronsTelemetry.App", "Views", "SimHubHealthView.xaml"));
        Assert.Contains("BrowseMameFolderCommand", appConfigXaml);
        Assert.Contains("InstallMamePluginCommand", appConfigXaml);
        Assert.Contains("MameHealthChecks", appConfigXaml);
        Assert.Contains("BrowseSimHubFolderCommand", appConfigXaml);
        Assert.Contains("OpenLogsFolderCommand", appConfigXaml);

        // 4. Verify Vehicle Preset selector, duplicate hotkey checkbox, and voice preview buttons are removed from GameSetupView
        string gameSetupXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "SquadronsTelemetry.App", "Views", "GameSetupView.xaml"));
        Assert.DoesNotContain("VehiclePresetNames", gameSetupXaml);
        Assert.DoesNotContain("SelectedVehiclePresetName", gameSetupXaml);
        Assert.DoesNotContain("UseManualMotionHotkey", gameSetupXaml);
        Assert.DoesNotContain("PreviewVoiceActivatedCommand", gameSetupXaml);
        Assert.DoesNotContain("PreviewVoiceDeactivatedCommand", gameSetupXaml);
        Assert.Contains("OutputGateMode", gameSetupXaml);

        // 5. Verify v2.23 top bar cleanup (Game Hook Setup & Test Rig Mode removed from MainWindow top bar)
        Assert.DoesNotContain("Game Hook Setup", mainWindowXaml);
        Assert.DoesNotContain("OpenHookSetupCommand", mainWindowXaml);
        Assert.DoesNotContain("ToggleTestRigModeCommand", mainWindowXaml);
        Assert.DoesNotContain("TestRigButtonText", mainWindowXaml);

        // 6. Verify Test Rig Mode is integrated directly inside Tab 3 (TuningOutputsView)
        string tuningXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "SquadronsTelemetry.App", "Views", "TuningOutputsView.xaml"));
        Assert.Contains("ToggleTestRigModeCommand", tuningXaml);
        Assert.Contains("TestRigButtonText", tuningXaml);
        Assert.Contains("SimulatorManeuvers", tuningXaml);
        Assert.Contains("ActiveManeuver", tuningXaml);

        // 7. Verify switching games always stops motion cleanly via _engine.BeginStopToFlat()
        string vmGameSwitch = File.ReadAllText(Path.Combine(repoRoot, "src", "SquadronsTelemetry.App", "ViewModels", "MainViewModel.GameAndHooks.cs"));
        Assert.Contains("_engine.BeginStopToFlat()", vmGameSwitch);
    }

    [Fact]
    public void MameSplitProfiles_RacingSimagicAndFlightAb9Stecs_ApplyDefaultsAndPreserveSavedSelections()
    {
        var racing = GameProfileCatalog.GetById(AppConfig.MameGameId);
        var flight = GameProfileCatalog.GetById(AppConfig.MameFlightGameId);

        Assert.Equal("mame_arcade_racing", racing.Id);
        Assert.Equal("mame_arcade_flight", flight.Id);
        Assert.Equal(GameGenre.ArcadeRacing, racing.Genre);
        Assert.Equal(GameGenre.CombatJet, flight.Genre);
        Assert.True(AppConfig.IsMameGameId(racing.Id));
        Assert.True(AppConfig.IsMameGameId(flight.Id));
        Assert.False(AppConfig.IsMameGameId("rebel_galaxy_outlaw"));

        // Racing profile targets Simagic Wheel & Pedals; Flight profile targets MOZA AB9 & VKB STECS
        Assert.Contains("Simagic", racing.HookNotes, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AB9", flight.HookNotes, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VKB", flight.HookNotes, StringComparison.OrdinalIgnoreCase);

        // First-time switch to Racing applies Simagic wheel/pedal defaults (2% deadzone, non-inverted pedals)
        var cfg = new AppConfig();
        bool racingRestored = cfg.SwitchShipHotasProfile(
            racing.Id, "OutRun", saveOutgoing: false,
            genreDefaults: racing.Genre, preferredJoystickIndex: 1);
        Assert.False(racingRestored);
        Assert.Equal(0.02f, cfg.Hotas.Deadzone, precision: 3);
        Assert.False(cfg.Hotas.InvertThrottleAxis);
        Assert.False(cfg.Hotas.InvertBrakeAxis);
        Assert.False(cfg.Hotas.InvertRollAxis);
        Assert.Equal(1, cfg.Hotas.JoystickIndex);

        // Save Racing customizations, switch to Flight (AB9 + VKB STECS defaults), then switch back: saved selection MUST be preserved!
        cfg.Hotas.Deadzone = 0.07f;
        cfg.Hotas.JoystickIndex = 3;
        cfg.SaveActiveShipHotasProfile(racing.Id);

        bool flightRestored = cfg.SwitchShipHotasProfile(
            flight.Id, "After Burner", saveOutgoing: false,
            genreDefaults: flight.Genre, preferredJoystickIndex: 2);
        Assert.False(flightRestored);
        Assert.Equal(0.05f, cfg.Hotas.Deadzone, precision: 3);
        Assert.True(cfg.Hotas.InvertThrottleAxis);
        Assert.Equal(2, cfg.Hotas.JoystickIndex);

        bool racingRestoredSecond = cfg.SwitchShipHotasProfile(
            racing.Id, "OutRun", saveOutgoing: false,
            genreDefaults: racing.Genre, preferredJoystickIndex: 0);
        Assert.True(racingRestoredSecond);
        Assert.Equal(0.07f, cfg.Hotas.Deadzone, precision: 3);
        Assert.Equal(3, cfg.Hotas.JoystickIndex);
    }

    [Fact]
    public void OutRunConditioner_60HzStreamSampledAt100Hz_ProducesClearlyFeltGasBrakeCornerAndShiftMotion()
    {
        var cfg = new OutRunMotionProfileSettings();
        Assert.InRange(cfg.GlobalGain, 0.35f, 0.40f); // User comfort constraint preserved

        var cond = new OutRunMvpMotionConditioner();
        float speed = 0f;
        float peakAccelSurgeMs2 = 0f;
        float peakAccelPitchDeg = 0f;
        float peakCornerRollDeg = 0f;
        float peakCornerSwayMs2 = 0f;
        float peakBrakeSurgeMs2 = 0f;
        float peakBrakePitchDeg = 0f;

        // Phase 1: Full throttle acceleration at 60 Hz updates sampled at 100 Hz (40% duplicate ticks!)
        for (int tick = 0; tick < 150; tick++)
        {
            // Advance simulated OutRun 60 Hz frame only on ticks where a new 60 Hz frame arrives (~3 out of 5 ticks)
            if ((tick * 60) / 100 != ((tick - 1) * 60) / 100 || tick == 0)
                speed = MathF.Min(1.0f, speed + 0.52f * (1f / 60f));

            var sample = new OutRunMvpRawSample(
                Speed: speed,
                Curvature: 0f,
                Slope: 0f,
                OffRoadFlag: false,
                CrashFlag: false,
                GearHigh: false,
                InGame: true,
                Paused: false,
                Throttle: 1.0f,
                Brake: 0.0f);
            var outp = cond.Step(sample, 0.01f, streamFresh: true, settings: cfg);
            peakAccelSurgeMs2 = MathF.Max(peakAccelSurgeMs2, outp.LocalSurgeMs2);
            peakAccelPitchDeg = MathF.Min(peakAccelPitchDeg, outp.PitchDegrees);
        }

        // Phase 2: High-speed right-hand curve
        for (int tick = 0; tick < 100; tick++)
        {
            var sample = new OutRunMvpRawSample(
                Speed: 0.90f,
                Curvature: 0.85f,
                Slope: 0.15f,
                OffRoadFlag: false,
                CrashFlag: false,
                GearHigh: true,
                InGame: true,
                Paused: false,
                Throttle: 1.0f,
                Brake: 0.0f);
            var outp = cond.Step(sample, 0.01f, streamFresh: true, settings: cfg);
            peakCornerRollDeg = MathF.Max(peakCornerRollDeg, MathF.Abs(outp.RollDegrees));
            peakCornerSwayMs2 = MathF.Max(peakCornerSwayMs2, MathF.Abs(outp.LocalSwayMs2));
        }

        // Phase 3: Hard braking dive at 60 Hz updates sampled at 100 Hz
        speed = 0.90f;
        for (int tick = 0; tick < 80; tick++)
        {
            if ((tick * 60) / 100 != ((tick - 1) * 60) / 100)
                speed = MathF.Max(0.10f, speed - 0.80f * (1f / 60f));

            var sample = new OutRunMvpRawSample(
                Speed: speed,
                Curvature: 0f,
                Slope: 0f,
                OffRoadFlag: false,
                CrashFlag: false,
                GearHigh: true,
                InGame: true,
                Paused: false,
                Throttle: 0.0f,
                Brake: 1.0f);
            var outp = cond.Step(sample, 0.01f, streamFresh: true, settings: cfg);
            peakBrakeSurgeMs2 = MathF.Min(peakBrakeSurgeMs2, outp.LocalSurgeMs2);
            peakBrakePitchDeg = MathF.Max(peakBrakePitchDeg, outp.PitchDegrees);
        }

        // SimHub convention: -Pitch = nose-up squat on gas, +Pitch = nose-down dive on brake
        Assert.True(peakAccelSurgeMs2 > 3.5f, $"Expected strong gas acceleration surge (>3.5 m/s^2), got {peakAccelSurgeMs2:F2}");
        Assert.True(peakAccelPitchDeg < -2.5f, $"Expected clear nose-up gas squat pitch (<-2.5 deg), got {peakAccelPitchDeg:F2}");
        Assert.True(peakCornerRollDeg > 7.5f, $"Expected clearly felt corner roll (>7.5 deg), got {peakCornerRollDeg:F2}");
        Assert.True(peakCornerSwayMs2 > 6.5f, $"Expected clearly felt corner sway (>6.5 m/s^2), got {peakCornerSwayMs2:F2}");
        Assert.True(peakBrakeSurgeMs2 < -4.5f, $"Expected strong braking dive surge (<-4.5 m/s^2), got {peakBrakeSurgeMs2:F2}");
        Assert.True(peakBrakePitchDeg > 3.0f, $"Expected clear nose-down braking pitch (>3.0 deg), got {peakBrakePitchDeg:F2}");
    }

    [Fact]
    public void MameHybridRacing_WheelPedalsAndValidatedGameEffects_DriveMotionAndButtKickerCleanly()
    {
        var racingProfile = GameProfileCatalog.GetById(AppConfig.MameGameId);
        Assert.Equal(TelemetrySourceMode.MameHybridRacing, racingProfile.RecommendedSource);
        Assert.Contains(racingProfile.ConnectionOptions, o => o.Mode == TelemetrySourceMode.MameHybridRacing);

        var cfg = new AppConfig
        {
            ActiveGameId = AppConfig.MameGameId,
            ActiveSource = TelemetrySourceMode.MameHybridRacing
        };
        cfg.SimHub.OutputEnabled = true;
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;
        cfg.Tuning.MasterGain = 0.80f;
        cfg.Tuning.SoftStartSeconds = 0.10f;
        cfg.Tuning.SkidMotionStrength = 1.0f;
        cfg.Impact.MotionHitStrength = 1.0f;

        var fakeInput = new MutableFlightInputProvider
        {
            Current = new FlightControlInput { ActiveDeviceName = "Simagic Alpha + P1000 Pedals", HasActiveDevice = true }
        };

        using var mameBridge = new MameTcpBridgeSource(() => cfg.Hooks);
        var hybrid = new MameHybridRacingSource(fakeInput, () => cfg.Hotas, mameBridge, () => cfg.Hooks);
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.RegisterSource(hybrid);

        DateTime now = DateTime.UtcNow;

        // 1. Stationary on start line (0 km/h): turning wheel left/right or pressing brake must NOT violently roll/dive!
        Assert.True(mameBridge.IngestJsonLine(
            """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":0,"speed":0.0,"rpm_norm":0.10,"gear":"1","gear_high":0,"skid":0.0,"offroad":0.0,"crash":0.0,"crash_flag":0}""",
            now));
        fakeInput.Current = new FlightControlInput { Roll = 1.0f, Throttle = 0.0f, Brake = 1.0f, ActiveDeviceName = "Simagic Alpha", HasActiveDevice = true };
        TelemetryFrame stationaryOut = new();
        for (int i = 0; i < 30; i++)
            stationaryOut = engine.ProcessFrame(hybrid.Sample(0.01f), 0.01f);
        Assert.True(MathF.Abs(stationaryOut.RollDegrees) < 0.25f, $"Stationary wheel turn should stay flat, got {stationaryOut.RollDegrees:F2} deg");
        Assert.True(MathF.Abs(stationaryOut.LocalSwayMs2) < 0.25f, $"Stationary sway should stay near 0, got {stationaryOut.LocalSwayMs2:F2}");

        // 2. Gas pedal + Speed climbing + Steering Right -> positive surge, nose-up squat (-Pitch), right turn outward roll (-Roll) & positive sway
        fakeInput.Current = new FlightControlInput { Roll = 0.85f, Throttle = 1.0f, Brake = 0.0f, ActiveDeviceName = "Simagic Alpha", HasActiveDevice = true };
        TelemetryFrame rightTurnOut = new();
        for (int i = 0; i < 60; i++)
        {
            float kmh = 80f + i * 2.5f;
            Assert.True(mameBridge.IngestJsonLine(
                FormattableString.Invariant($"{{\"adapter\":\"outrun\",\"genre\":\"racing\",\"rom\":\"outrun\",\"in_game\":true,\"paused\":false,\"speed_kmh\":{kmh:F1},\"speed\":{kmh / 293f:F4},\"rpm_norm\":0.75,\"gear\":\"1\",\"gear_high\":0,\"skid\":0.0,\"offroad\":0.0,\"crash\":0.0,\"crash_flag\":0}}"),
                DateTime.UtcNow));
            rightTurnOut = engine.ProcessFrame(hybrid.Sample(0.01f), 0.01f);
        }
        Assert.True(rightTurnOut.SpeedKmh > 200f, $"Expected live HUD speed >200 km/h, got {rightTurnOut.SpeedKmh:F1}");
        Assert.True(rightTurnOut.LocalSurgeMs2 > 3.5f, $"Expected gas surge >3.5 m/s^2, got {rightTurnOut.LocalSurgeMs2:F2}");
        Assert.True(rightTurnOut.PitchDegrees < -2.0f, $"Expected nose-up gas squat <-2.0 deg, got {rightTurnOut.PitchDegrees:F2}");
        Assert.True(rightTurnOut.RollDegrees < -4.0f, $"Expected wheel-right outward roll <-4.0 deg, got {rightTurnOut.RollDegrees:F2}");
        Assert.True(rightTurnOut.LocalSwayMs2 > 4.0f, $"Expected wheel-right lateral sway >4.0 m/s^2, got {rightTurnOut.LocalSwayMs2:F2}");

        // 3. Steering Left -> reverses Roll & Sway cleanly; Brake pedal -> strong braking dive (+Pitch, -Surge)
        fakeInput.Current = new FlightControlInput { Roll = -0.85f, Throttle = 0.0f, Brake = 1.0f, ActiveDeviceName = "Simagic Alpha", HasActiveDevice = true };
        TelemetryFrame leftBrakeOut = new();
        for (int i = 0; i < 50; i++)
        {
            float kmh = 225f - i * 1.6f;
            Assert.True(mameBridge.IngestJsonLine(
                FormattableString.Invariant($"{{\"adapter\":\"outrun\",\"genre\":\"racing\",\"rom\":\"outrun\",\"in_game\":true,\"paused\":false,\"speed_kmh\":{kmh:F1},\"speed\":{kmh / 293f:F4},\"rpm_norm\":0.65,\"gear\":\"1\",\"gear_high\":0,\"skid\":0.0,\"offroad\":0.0,\"crash\":0.0,\"crash_flag\":0}}"),
                DateTime.UtcNow));
            leftBrakeOut = engine.ProcessFrame(hybrid.Sample(0.01f), 0.01f);
        }
        Assert.True(leftBrakeOut.RollDegrees > 4.0f, $"Expected wheel-left outward roll >4.0 deg, got {leftBrakeOut.RollDegrees:F2}");
        Assert.True(leftBrakeOut.LocalSwayMs2 < -4.0f, $"Expected wheel-left lateral sway <-4.0 m/s^2, got {leftBrakeOut.LocalSwayMs2:F2}");
        Assert.True(leftBrakeOut.LocalSurgeMs2 < -4.0f, $"Expected brake surge <-4.0 m/s^2, got {leftBrakeOut.LocalSurgeMs2:F2}");
        Assert.True(leftBrakeOut.PitchDegrees > 2.5f, $"Expected nose-down braking dive >2.5 deg, got {leftBrakeOut.PitchDegrees:F2}");

        // 4. Gear Shift (1 -> 2) from Game Telemetry -> ShiftKickImpulse + ButtKicker thump
        fakeInput.Current = new FlightControlInput { Roll = 0.0f, Throttle = 1.0f, Brake = 0.0f, ActiveDeviceName = "Simagic Alpha", HasActiveDevice = true };
        Assert.True(mameBridge.IngestJsonLine(
            """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":210,"speed":0.7167,"rpm_norm":0.85,"gear":"2","gear_high":1,"skid":0.0,"offroad":0.0,"crash":0.0,"crash_flag":0}""",
            DateTime.UtcNow));
        float peakShiftImpulse = 0f;
        for (int i = 0; i < 15; i++)
        {
            var rawShift = hybrid.Sample(0.01f);
            peakShiftImpulse = MathF.Max(peakShiftImpulse, rawShift.ShiftKickImpulse);
            engine.ProcessFrame(rawShift, 0.01f);
        }
        Assert.True(peakShiftImpulse > 0.60f, $"Expected crisp Gear Shift kick impulse (>0.60), got {peakShiftImpulse:F2}");

        // 5. Real Game Skid (Z80 INIT_SLIP -> skid=0.92) -> DriftActive, Motion Rig Drift/Skid Buffet, & ButtKicker Tire Skid chatter!
        Assert.True(mameBridge.IngestJsonLine(
            """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":235,"speed":0.8020,"rpm_norm":0.82,"gear":"2","gear_high":1,"skid":0.92,"offroad":0.0,"crash":0.0,"crash_flag":0}""",
            DateTime.UtcNow));
        bool sawMotionSkid = false;
        bool sawBkSkid = false;
        for (int i = 0; i < 25; i++)
        {
            var rawSkid = hybrid.Sample(0.01f);
            var procSkid = engine.ProcessFrame(rawSkid, 0.01f);
            if ((procSkid.ActiveEffects & ActiveOutputEffects.MotionDriftSkidBuffet) != 0) sawMotionSkid = true;
            if ((procSkid.ActiveEffects & ActiveOutputEffects.ButtKickerDriftSkid) != 0) sawBkSkid = true;
        }
        Assert.True(sawMotionSkid, "Expected game Skid telemetry to engage Motion Rig Drift/Skid Buffet!");
        Assert.True(sawBkSkid, "Expected game Skid telemetry to engage ButtKicker Tire Skid chatter!");

        // 6. Real Game Crash (Z80 CRASH2 -> crash_flag=1, crash=1.0) -> Motion Impact Jolt + ButtKicker Crash Thump!
        Assert.True(mameBridge.IngestJsonLine(
            """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":180,"speed":0.6143,"rpm_norm":0.40,"gear":"1","gear_high":0,"skid":0.0,"offroad":0.0,"crash":1.0,"crash_flag":1}""",
            DateTime.UtcNow));
        bool sawMotionCrash = false;
        bool sawBkCrash = false;
        float minCrashSurge = 0f;
        for (int i = 0; i < 25; i++)
        {
            var rawCrash = hybrid.Sample(0.01f);
            var procCrash = engine.ProcessFrame(rawCrash, 0.01f);
            minCrashSurge = MathF.Min(minCrashSurge, procCrash.LocalSurgeMs2);
            if ((procCrash.ActiveEffects & ActiveOutputEffects.MotionHitImpact) != 0) sawMotionCrash = true;
            if ((procCrash.ActiveEffects & ActiveOutputEffects.ButtKickerOffRoadCrash) != 0) sawBkCrash = true;
        }
        Assert.True(sawMotionCrash, "Expected game Crash telemetry to engage Motion Rig Crash/Hit Impact!");
        Assert.True(sawBkCrash, "Expected game Crash telemetry to engage ButtKicker Crash Impact!");
        Assert.True(minCrashSurge < -3.0f, $"Expected negative crash impact surge jolt (<-3.0 m/s^2), got {minCrashSurge:F2}");

        // 7. Attract / Menu screen (in_game=false) -> decays cleanly back to flat 0.0 even if wheel/pedals move!
        fakeInput.Current = new FlightControlInput { Roll = 1.0f, Throttle = 1.0f, Brake = 0.0f, ActiveDeviceName = "Simagic Alpha", HasActiveDevice = true };
        Assert.True(mameBridge.IngestJsonLine(
            """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":false,"paused":false,"speed_kmh":0,"speed":0.0,"gear":"1","gear_high":0,"skid":0.0,"offroad":0.0,"crash":0.0,"crash_flag":0}""",
            DateTime.UtcNow));
        TelemetryFrame menuOut = new();
        for (int i = 0; i < 120; i++)
            menuOut = engine.ProcessFrame(hybrid.Sample(0.01f), 0.01f);
        Assert.True(MathF.Abs(menuOut.RollDegrees) < 0.1f && MathF.Abs(menuOut.PitchDegrees) < 0.1f,
            $"Attract/menu screen must decay to flat, got Pitch={menuOut.PitchDegrees:F2}, Roll={menuOut.RollDegrees:F2}");
    }

    private sealed class MutableFlightInputProvider : IFlightInputProvider
    {
        public FlightControlInput Current { get; set; } = new();
        public FlightControlInput ReadInput(HotasBindingSettings bindings) => Current;
        public IReadOnlyList<string> EnumerateDevices() => [Current.ActiveDeviceName];
    }

    private static bool TryReadJpegDimensions(byte[] data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            return false;

        int i = 2;
        while (i + 9 < data.Length)
        {
            if (data[i] != 0xFF)
                return false;
            while (i < data.Length && data[i] == 0xFF)
                i++;
            if (i >= data.Length)
                return false;

            byte marker = data[i++];
            if (marker == 0xD9 || marker == 0xDA)
                break;

            if (i + 2 > data.Length)
                return false;
            int segmentLen = (data[i] << 8) | data[i + 1];
            if (segmentLen < 2 || i + segmentLen > data.Length)
                return false;

            // SOF0 / SOF1 / SOF2 markers carry image height & width
            if (marker is 0xC0 or 0xC1 or 0xC2)
            {
                height = (data[i + 3] << 8) | data[i + 4];
                width = (data[i + 5] << 8) | data[i + 6];
                return true;
            }
            i += segmentLen;
        }
        return false;
    }

    [Fact]
    public void DirectInputPedalResolver_AutoDiscoversSimagicNonDefaultSlots_AndCombinedBaseBrakePastAxeCount()
    {
        // Case 1: Standalone Simagic P1000 (AxeCount=3) exposing Clutch=X(0), Brake=Ry(4), Gas=Rx(3) with inverted rest polarity (65535 -> 0)
        var resolver = new DirectInputPedalResolver();
        int[] rest = [0, 0, 0, 65535, 65535, 0, 32767, 32767];
        resolver.Sample("SIMAGIC P1000 Pedals", rest, reportedAxisCount: 3, isSeparatePedalsDevice: true,
            excludedWheelAxisSlot: 0, configuredGasSlot: 2, configuredBrakeSlot: 4,
            invertGas: false, invertBrake: false, needGas: true, needBrake: true,
            out bool hasGas0, out float gas0, out bool hasBrake0, out float brake0);
        Assert.True(hasGas0);
        Assert.True(hasBrake0);
        Assert.Equal(0f, gas0, 3);
        Assert.Equal(0f, brake0, 3);

        // Press Gas pedal on Rx (slot 3) -> must auto-latch slot 3 and report full gas even though AxeCount=3!
        int[] gasPressed = [0, 0, 0, 0, 65535, 0, 32767, 32767];
        resolver.Sample("SIMAGIC P1000 Pedals", gasPressed, reportedAxisCount: 3, isSeparatePedalsDevice: true,
            excludedWheelAxisSlot: 0, configuredGasSlot: 2, configuredBrakeSlot: 4,
            invertGas: false, invertBrake: false, needGas: true, needBrake: true,
            out bool hasGas1, out float gas1, out bool hasBrake1, out float brake1);
        Assert.True(hasGas1);
        Assert.True(gas1 > 0.95f, $"Expected full gas on auto-discovered Rx slot 3, got {gas1:F3}");
        Assert.Equal(3, resolver.ResolvedGasSlot);
        Assert.Equal(0f, brake1, 3);

        // Press Brake pedal on Ry (slot 4) -> must auto-latch slot 4 cleanly without colliding with Gas!
        int[] brakePressed = [0, 0, 0, 65535, 0, 0, 32767, 32767];
        resolver.Sample("SIMAGIC P1000 Pedals", brakePressed, reportedAxisCount: 3, isSeparatePedalsDevice: true,
            excludedWheelAxisSlot: 0, configuredGasSlot: 2, configuredBrakeSlot: 4,
            invertGas: false, invertBrake: false, needGas: true, needBrake: true,
            out _, out float gas2, out bool hasBrake2, out float brake2);
        Assert.Equal(0f, gas2, 3);
        Assert.True(hasBrake2);
        Assert.True(brake2 > 0.95f, $"Expected full brake on auto-discovered Ry slot 4, got {brake2:F3}");
        Assert.Equal(4, resolver.ResolvedBrakeSlot);

        // Case 2: Combined Simagic Alpha wheelbase (AxeCount=3: Steering=X(0), Gas=Z(2), Brake=Ry(4))
        // Steering wheel turning full lock on X(0) must NEVER leak into pedals, and Brake on slot 4 (> AxeCount=3) must work!
        int[] combinedRest = [32767, 0, 0, 0, 0, 0, 32767, 32767];
        resolver.Sample("SIMAGIC Alpha", combinedRest, reportedAxisCount: 3, isSeparatePedalsDevice: false,
            excludedWheelAxisSlot: 0, configuredGasSlot: 2, configuredBrakeSlot: 4,
            invertGas: false, invertBrake: false, needGas: true, needBrake: true,
            out _, out float cGas0, out _, out float cBrake0);
        Assert.Equal(0f, cGas0, 3);
        Assert.Equal(0f, cBrake0, 3);

        int[] combinedTurnAndBrake = [65535, 0, 49151, 0, 65535, 0, 32767, 32767];
        resolver.Sample("SIMAGIC Alpha", combinedTurnAndBrake, reportedAxisCount: 3, isSeparatePedalsDevice: false,
            excludedWheelAxisSlot: 0, configuredGasSlot: 2, configuredBrakeSlot: 4,
            invertGas: false, invertBrake: false, needGas: true, needBrake: true,
            out bool cHasGas, out float cGas, out bool cHasBrake, out float cBrake);
        Assert.True(cHasGas && cGas > 0.70f, $"Expected ~75% gas on combined slot 2, got {cGas:F3}");
        Assert.True(cHasBrake && cBrake > 0.95f, $"Expected full brake on combined slot 4 even when AxeCount=3, got {cBrake:F3}");
    }

    [Fact]
    public void ControllerPhysics_OutRunSimagicWheel_MovesImmediatelyOnSteering_AndStaysFlatWhenCentered()
    {
        var outRunProfile = GameProfileCatalog.GetById("mame_outrun");
        var bindings = new HotasBindingSettings();

        // 1. Centered wheel + zero gas -> dead flat 0.0 on all motion axes
        var centered = new FlightModelTelemetrySource(
            new StaticFlightInputProvider(new FlightControlInput
            {
                Roll = 0f,
                Throttle = 0f,
                Brake = 0f,
                ActiveDeviceName = "SIMAGIC Alpha",
                HasActiveDevice = true
            }),
            () => bindings,
            () => outRunProfile);
        centered.Start();
        TelemetryFrame flat = centered.Sample(1f / 60f);
        Assert.Equal(0f, flat.RollDegrees, 3);
        Assert.Equal(0f, flat.LocalSwayMs2, 3);
        Assert.Equal(0f, flat.PitchDegrees, 3);

        // 2. Turning a 900-deg Simagic wheel ~90 deg right (Roll = 0.25) with zero gas (desk test):
        //    First frame must ramp smoothly (no abrupt instant snap!), and sustained turn delivers unmistakable Roll & Sway!
        var deskSteer = new FlightModelTelemetrySource(
            new StaticFlightInputProvider(new FlightControlInput
            {
                Roll = 0.25f,
                Throttle = 0f,
                Brake = 0f,
                ActiveDeviceName = "SIMAGIC Alpha",
                HasActiveDevice = true
            }),
            () => bindings,
            () => outRunProfile);
        deskSteer.Start();
        TelemetryFrame firstFrame = deskSteer.Sample(1f / 60f);
        Assert.True(MathF.Abs(firstFrame.RollDegrees) < 1.5f, $"First frame should ramp smoothly without snapping, got {firstFrame.RollDegrees:F2} deg");

        TelemetryFrame steered = firstFrame;
        for (int i = 0; i < 20; i++)
            steered = deskSteer.Sample(1f / 60f);
        Assert.True(MathF.Abs(steered.RollDegrees) > 2.5f, $"Expected clear desk-test steering roll (>2.5 deg), got {steered.RollDegrees:F2} deg");
        Assert.True(MathF.Abs(steered.LocalSwayMs2) > 2.0f, $"Expected clear desk-test steering sway (>2 m/s^2), got {steered.LocalSwayMs2:F2} m/s^2");
        AssertAllFinite(steered);
    }

    [Fact]
    public void RacingSteeringConditioner_SmoothZeroCrossing_270DegGainAndZeroOvershootReversal()
    {
        // 1. Strictly linear wheel input (ZERO center-steepening jolt, ZERO early flatline!)
        Assert.Equal(0.05f, RacingSteeringConditioner.SanitizeLinearWheel(0.05f), 4);
        Assert.Equal(0.50f, RacingSteeringConditioner.SanitizeLinearWheel(0.50f), 4);
        Assert.Equal(1.00f, RacingSteeringConditioner.SanitizeLinearWheel(1.00f), 4);

        // 2. Raising WheelSteeringGain from 1.00x -> 2.00x genuinely doubles actual Roll & Sway tilt on a 270-deg turn
        //    (even at 50% and 100% raw wheel deflection — never capped at 1.0 by an input tanh!)
        var outRunProfile = GameProfileCatalog.GetById("mame_outrun");
        float MeasureSteadyRoll(float wheelRaw, float steeringGain)
        {
            var b = new HotasBindingSettings { WheelSteeringGain = steeringGain, SteeringReversalSmoothness = 0.45f };
            var src = new FlightModelTelemetrySource(
                new StaticFlightInputProvider(new FlightControlInput
                {
                    Roll = wheelRaw,
                    Throttle = 0.80f,
                    ActiveDeviceName = "SIMAGIC Alpha",
                    HasActiveDevice = true
                }),
                () => b,
                () => outRunProfile);
            src.Start();
            TelemetryFrame last = new();
            for (int i = 0; i < 90; i++)
                last = src.Sample(0.01f);
            return MathF.Abs(last.RollDegrees);
        }

        float rollAt1x = MeasureSteadyRoll(0.50f, 1.00f);
        float rollAt2x = MeasureSteadyRoll(0.50f, 2.00f);
        Assert.True(rollAt2x > rollAt1x * 1.90f && rollAt2x < rollAt1x * 2.10f,
            $"Expected WheelSteeringGain 2.0x ({rollAt2x:F2} deg) to be ~2x of 1.0x ({rollAt1x:F2} deg).");

        // Full 100% lock on a 270-deg wheel MUST ALSO increase substantially from 1.0x -> 2.0x (not flatline!)
        float fullLock1x = MeasureSteadyRoll(1.00f, 1.00f);
        float fullLock2x = MeasureSteadyRoll(1.00f, 2.00f);
        Assert.True(fullLock2x > fullLock1x * 1.75f,
            $"Expected full-lock 270-deg Roll to scale clearly from 1.0x ({fullLock1x:F2} deg) to 2.0x ({fullLock2x:F2} deg).");

        // 3. Critically-damped 2nd-order reversal damper: flipping -1.0 -> +1.0 must never overshoot +1.0,
        //    and higher SteeringReversalSmoothness produces a measurably softer peak reversal rate!
        float MeasurePeakReversalRate(float smoothness, out float maxVal)
        {
            var cond = new RacingSteeringConditioner();
            cond.Reset(-1.0f);
            float prev = cond.Current;
            float peakRate = 0f;
            maxVal = -1f;
            for (int i = 0; i < 150; i++)
            {
                float cur = cond.Step(1.0f, smoothness, 0.01f);
                peakRate = MathF.Max(peakRate, MathF.Abs(cur - prev) / 0.01f);
                maxVal = MathF.Max(maxVal, cur);
                prev = cur;
            }
            return peakRate;
        }

        float crispRate = MeasurePeakReversalRate(0.0f, out float crispMax);
        float defaultRate = MeasurePeakReversalRate(0.45f, out float defaultMax);
        float plushRate = MeasurePeakReversalRate(0.90f, out float plushMax);

        Assert.True(crispMax <= 1.0001f && defaultMax <= 1.0001f && plushMax <= 1.0001f, "Critically-damped reversal must have ZERO overshoot.");
        Assert.True(defaultRate < crispRate * 0.80f, $"Default 45% softness ({defaultRate:F2}/s) must soften reversals vs 0% ({crispRate:F2}/s).");
        Assert.True(plushRate < defaultRate * 0.70f, $"High 90% softness ({plushRate:F2}/s) must soften reversals further vs 45% ({defaultRate:F2}/s).");
    }

    [Fact]
    public void MameHybridOutRun_SkidOffRoadAndCrash_ProduceStrongUnthrottledMotionAndZeroFalseCrashDampening()
    {
        var cfg = new AppConfig
        {
            ActiveGameId = "mame_outrun",
            ActiveSource = TelemetrySourceMode.MameHybridRacing
        };
        cfg.SimHub.OutputEnabled = true;
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;
        cfg.Tuning.MasterGain = 0.50f; // Default user MasterGain
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.SkidMotionStrength = 0.85f;
        cfg.Impact.MotionHitStrength = 0.90f;

        var fakeInput = new MutableFlightInputProvider
        {
            Current = new FlightControlInput { Roll = 0f, Throttle = 0.85f, Brake = 0f, ActiveDeviceName = "SIMAGIC Alpha", HasActiveDevice = true }
        };

        using var mameBridge = new MameTcpBridgeSource(() => cfg.Hooks);
        var hybrid = new MameHybridRacingSource(fakeInput, () => cfg.Hotas, mameBridge, () => cfg.Hooks);
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        var safetyGuard = new Safety.UniversalMotionSafetyGuard();
        engine.RegisterSource(hybrid);

        // Warm up smooth straight tarmac cruise at 220 km/h
        float baseHeavePeak = 0f;
        float baseSwayPeak = 0f;
        for (int i = 0; i < 60; i++)
        {
            Assert.True(mameBridge.IngestJsonLine(
                """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":220,"speed":0.75,"rpm_norm":0.75,"gear":"2","gear_high":1,"skid":0.0,"offroad":0.0,"crash":0.0,"crash_flag":0}""",
                DateTime.UtcNow));
            var raw = hybrid.Sample(0.01f);
            safetyGuard.Evaluate(raw, 0.01f, true);
            var outFrame = engine.ProcessFrame(raw, 0.01f);
            if (i >= 35)
            {
                baseHeavePeak = MathF.Max(baseHeavePeak, MathF.Abs(outFrame.LocalHeaveMs2));
                baseSwayPeak = MathF.Max(baseSwayPeak, MathF.Abs(outFrame.LocalSwayMs2));
            }
        }

        // 1. OFF-ROAD: sand/grass gravel must deliver unmistakable Heave chatter + Roll bump over tarmac baseline
        float offroadHeavePeak = 0f;
        float offroadRollPeak = 0f;
        for (int i = 0; i < 40; i++)
        {
            Assert.True(mameBridge.IngestJsonLine(
                """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":180,"speed":0.61,"rpm_norm":0.62,"gear":"2","gear_high":1,"skid":0.0,"offroad":0.95,"offroad_flag":1,"crash":0.0,"crash_flag":0}""",
                DateTime.UtcNow));
            var raw = hybrid.Sample(0.01f);
            var outFrame = engine.ProcessFrame(raw, 0.01f);
            offroadHeavePeak = MathF.Max(offroadHeavePeak, MathF.Abs(outFrame.LocalHeaveMs2));
            offroadRollPeak = MathF.Max(offroadRollPeak, MathF.Abs(outFrame.RollDegrees));
        }
        Assert.True(offroadHeavePeak > baseHeavePeak + 2.5f,
            $"Off-road must deliver strong Heave chatter above tarmac ({baseHeavePeak:F2}), got {offroadHeavePeak:F2} m/s^2.");
        Assert.True(offroadRollPeak > 0.8f,
            $"Off-road must add noticeable Roll chatter, got {offroadRollPeak:F2} deg.");

        // 2. SKIDDING: tire screech must produce strong lateral Sway shudder & Heave buffet even with neutral steering
        float skidSwayPeak = 0f;
        float skidHeavePeak = 0f;
        for (int i = 0; i < 40; i++)
        {
            Assert.True(mameBridge.IngestJsonLine(
                """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":210,"speed":0.72,"rpm_norm":0.72,"gear":"2","gear_high":1,"skid":0.90,"offroad":0.0,"offroad_flag":0,"crash":0.0,"crash_flag":0}""",
                DateTime.UtcNow));
            var raw = hybrid.Sample(0.01f);
            var outFrame = engine.ProcessFrame(raw, 0.01f);
            skidSwayPeak = MathF.Max(skidSwayPeak, MathF.Abs(outFrame.LocalSwayMs2));
            skidHeavePeak = MathF.Max(skidHeavePeak, MathF.Abs(outFrame.LocalHeaveMs2));
        }
        Assert.True(skidSwayPeak > baseSwayPeak + 2.5f,
            $"Skidding must deliver strong lateral Sway shudder above baseline ({baseSwayPeak:F2}), got {skidSwayPeak:F2} m/s^2.");
        Assert.True(skidHeavePeak > baseHeavePeak + 1.0f,
            $"Skidding must deliver noticeable Heave buffet above baseline ({baseHeavePeak:F2}), got {skidHeavePeak:F2} m/s^2.");

        // 3. CRASH: single legitimate OutRun crash must deliver strong negative Surge + Pitch dive + Heave hit
        //    AND must NEVER falsely trip UniversalMotionSafetyGuard.CrashDampened during its 210 ms impulse!
        float crashMinSurge = 0f;
        float crashMaxPitch = 0f;
        float crashHeavePeak = 0f;
        bool anyFalseCrashDampened = false;
        for (int i = 0; i < 25; i++)
        {
            Assert.True(mameBridge.IngestJsonLine(
                """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":120,"speed":0.41,"rpm_norm":0.40,"gear":"1","gear_high":0,"skid":0.0,"offroad":0.0,"offroad_flag":0,"crash":0.95,"crash_flag":1}""",
                DateTime.UtcNow));
            var raw = hybrid.Sample(0.01f);
            var guardEval = safetyGuard.Evaluate(raw, 0.01f, true);
            if (guardEval.CrashDampened)
                anyFalseCrashDampened = true;
            var outFrame = engine.ProcessFrame(raw, 0.01f);
            crashMinSurge = MathF.Min(crashMinSurge, outFrame.LocalSurgeMs2);
            crashMaxPitch = MathF.Max(crashMaxPitch, outFrame.PitchDegrees);
            crashHeavePeak = MathF.Max(crashHeavePeak, MathF.Abs(outFrame.LocalHeaveMs2));
        }
        Assert.False(anyFalseCrashDampened, "Legitimate single OutRun crash must NOT falsely trigger UniversalMotionSafetyGuard 70% crash dampening!");
        Assert.True(crashMinSurge < -4.0f, $"OutRun crash must produce strong backward Surge jolt (<-4.0 m/s^2), got {crashMinSurge:F2} m/s^2.");
        Assert.True(crashMaxPitch > 2.0f, $"OutRun crash must produce forward nose-down Pitch jolt (>2.0 deg), got {crashMaxPitch:F2} deg.");
        Assert.True(crashHeavePeak > 2.5f, $"OutRun crash must produce punchy Heave impact (>2.5 m/s^2), got {crashHeavePeak:F2} m/s^2.");
    }

    [Fact]
    public void ConfigSchemaV5Migration_DisablesSpaceCombatImpactDetectorOnRacingProfiles_PreservesFlightProfiles()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"mf_schema_v5_{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempPath, """
            {
              "ConfigSchemaVersion": 4,
              "ActiveGameId": "mame_outrun",
              "Impact": { "Enabled": true, "MotionHitStrength": 0.90, "ButtKickerHitStrength": 1.0 },
              "PerGameTuningProfiles": {
                "mame_outrun": {
                  "Impact": { "Enabled": true, "MotionHitStrength": 0.90 }
                },
                "mame_arcade_racing": {
                  "Impact": { "Enabled": true }
                },
                "rebel_galaxy_outlaw": {
                  "Impact": { "Enabled": true }
                },
                "mame_aburner": {
                  "Impact": { "Enabled": true }
                }
              }
            }
            """);

            var migrated = AppConfig.Load(tempPath);

            Assert.Equal(AppConfig.CurrentSchemaVersion, migrated.ConfigSchemaVersion);
            Assert.False(migrated.Impact.Enabled);
            Assert.False(migrated.PerGameTuningProfiles["mame_outrun"].Impact.Enabled);
            Assert.False(migrated.PerGameTuningProfiles["mame_arcade_racing"].Impact.Enabled);
            // Flight/space profiles MUST remain strictly untouched!
            Assert.True(migrated.PerGameTuningProfiles["rebel_galaxy_outlaw"].Impact.Enabled);
            Assert.True(migrated.PerGameTuningProfiles["mame_aburner"].Impact.Enabled);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void MameHybridOutRun_MotionSlidersAtZero_CompletelyDisableCrashSkidAndShiftOnMotionRig_WhilePreservingButtKicker()
    {
        float MeasureCrashMinSurge(float motionHitStrength, out float crashHeavePeak, out bool sawMotionCrashLed, out bool sawBkCrashLed)
        {
            var cfg = new AppConfig
            {
                ActiveGameId = "mame_outrun",
                ActiveSource = TelemetrySourceMode.MameHybridRacing
            };
            cfg.SimHub.OutputEnabled = true;
            cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;
            cfg.Tuning.MasterGain = 0.50f;
            cfg.Tuning.SoftStartSeconds = 0.05f;
            cfg.Tuning.EngineRpmMotionStrength = 0f; // Isolate crash heave cleanly
            cfg.Tuning.OffRoadAndCrashShakerIntensity = 1.0f;
            cfg.Impact.MotionHitStrength = motionHitStrength;

            var fakeInput = new MutableFlightInputProvider
            {
                Current = new FlightControlInput { Roll = 0f, Throttle = 0.85f, Brake = 0f, ActiveDeviceName = "SIMAGIC Alpha", HasActiveDevice = true }
            };

            using var mameBridge = new MameTcpBridgeSource(() => cfg.Hooks, () => cfg.Tuning, () => cfg.Impact);
            var hybrid = new MameHybridRacingSource(fakeInput, () => cfg.Hotas, mameBridge, () => cfg.Hooks, () => cfg.Tuning, () => cfg.Impact);
            using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
            engine.RegisterSource(hybrid);

            // Warm up smooth straight tarmac cruise at 220 km/h
            for (int i = 0; i < 60; i++)
            {
                Assert.True(mameBridge.IngestJsonLine(
                    """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":220,"speed":0.75,"rpm_norm":0.75,"gear":"2","gear_high":1,"skid":0.0,"offroad":0.0,"crash":0.0,"crash_flag":0}""",
                    DateTime.UtcNow));
                engine.ProcessFrame(hybrid.Sample(0.01f), 0.01f);
            }

            float minSurge = float.MaxValue;
            crashHeavePeak = 0f;
            sawMotionCrashLed = false;
            sawBkCrashLed = false;
            for (int i = 0; i < 25; i++)
            {
                Assert.True(mameBridge.IngestJsonLine(
                    """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":110,"speed":0.375,"rpm_norm":0.40,"gear":"2","gear_high":1,"skid":0.0,"offroad":0.0,"crash":0.95,"crash_flag":1}""",
                    DateTime.UtcNow));
                var outFrame = engine.ProcessFrame(hybrid.Sample(0.01f), 0.01f);
                minSurge = MathF.Min(minSurge, outFrame.LocalSurgeMs2);
                crashHeavePeak = MathF.Max(crashHeavePeak, MathF.Abs(outFrame.LocalHeaveMs2));
                if ((outFrame.ActiveEffects & ActiveOutputEffects.MotionHitImpact) != 0) sawMotionCrashLed = true;
                if ((outFrame.ActiveEffects & ActiveOutputEffects.ButtKickerOffRoadCrash) != 0) sawBkCrashLed = true;
            }
            return minSurge;
        }

        // 1. Crash / Collision Impact slider at 0.00x MUST completely disable the Motion Rig crash kick & LED,
        //    while ButtKicker crash haptics remain independently active!
        float surge0 = MeasureCrashMinSurge(0.00f, out float heave0, out bool led0, out bool bk0);
        float surgeHalf = MeasureCrashMinSurge(0.50f, out float heaveHalf, out bool ledHalf, out bool bkHalf);
        float surgeFull = MeasureCrashMinSurge(1.00f, out float heaveFull, out bool ledFull, out bool bkFull);

        Assert.False(led0, "MotionHitImpact LED must stay OFF when MotionHitStrength == 0.00x.");
        Assert.True(bk0, "ButtKicker crash haptics must remain active independently when MotionHitStrength == 0.00x.");
        Assert.True(surge0 > 0.5f, $"At MotionHitStrength=0.00x, forward gas surge must NOT reverse into a crash kick (got min surge {surge0:F2} m/s^2).");
        Assert.True(heave0 < 0.8f, $"At MotionHitStrength=0.00x, crash heave spike must be eliminated (got {heave0:F2} m/s^2).");

        Assert.True(ledHalf && ledFull && bkHalf && bkFull);
        Assert.True(surgeHalf < -1.0f, $"At MotionHitStrength=0.50x, expected moderate crash kick, got {surgeHalf:F2} m/s^2.");
        Assert.True(surgeFull < surgeHalf - 1.5f, $"At MotionHitStrength=1.00x ({surgeFull:F2}), expected stronger crash kick than 0.50x ({surgeHalf:F2}).");
        Assert.True(heaveFull > heaveHalf + 0.8f, $"At MotionHitStrength=1.00x ({heaveFull:F2}), expected stronger crash heave than 0.50x ({heaveHalf:F2}).");

        // 2. Car Skid Motion == 0.00x & Gear Shift Motion == 0.00x MUST disable their Motion Rig cues while keeping ButtKicker active!
        var cfgMute = new AppConfig
        {
            ActiveGameId = "mame_outrun",
            ActiveSource = TelemetrySourceMode.MameHybridRacing
        };
        cfgMute.SimHub.OutputEnabled = true;
        cfgMute.Tuning.OutputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;
        cfgMute.Tuning.MasterGain = 0.50f;
        cfgMute.Tuning.SoftStartSeconds = 0.05f;
        cfgMute.Tuning.EngineRpmMotionStrength = 0.0f; // Isolate Skid sway cleanly from Engine RPM lateral vibration
        cfgMute.Tuning.SkidMotionStrength = 0.0f;
        cfgMute.Tuning.WeaponRecoilMotionStrength = 0.0f;
        cfgMute.Tuning.DriftBuffetShakerIntensity = 1.0f;
        cfgMute.Tuning.WeaponShakerIntensity = 1.0f;

        var inputMute = new MutableFlightInputProvider
        {
            Current = new FlightControlInput { Roll = 0f, Throttle = 0.50f, Brake = 0f, ActiveDeviceName = "SIMAGIC Alpha", HasActiveDevice = true }
        };
        using var bridgeMute = new MameTcpBridgeSource(() => cfgMute.Hooks, () => cfgMute.Tuning, () => cfgMute.Impact);
        var hybridMute = new MameHybridRacingSource(inputMute, () => cfgMute.Hotas, bridgeMute, () => cfgMute.Hooks, () => cfgMute.Tuning, () => cfgMute.Impact);
        using var engineMute = new TelemetryEngine(cfgMute, isGameFocused: () => true);
        engineMute.RegisterSource(hybridMute);

        for (int i = 0; i < 40; i++)
        {
            Assert.True(bridgeMute.IngestJsonLine(
                """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":200,"speed":0.68,"rpm_norm":0.70,"gear":"1","gear_high":0,"skid":0.0,"offroad":0.0,"crash":0.0,"crash_flag":0}""",
                DateTime.UtcNow));
            engineMute.ProcessFrame(hybridMute.Sample(0.01f), 0.01f);
        }

        // Trigger heavy skid + gear shift 1 -> 2 with both Motion sliders at 0.00x
        float maxSkidSway = 0f;
        bool sawMotionSkid = false;
        bool sawBkSkid = false;
        bool sawMotionShift = false;
        bool sawBkShift = false;
        for (int i = 0; i < 20; i++)
        {
            Assert.True(bridgeMute.IngestJsonLine(
                """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":200,"speed":0.68,"rpm_norm":0.70,"gear":"2","gear_high":1,"skid":0.95,"offroad":0.0,"crash":0.0,"crash_flag":0}""",
                DateTime.UtcNow));
            var raw = hybridMute.Sample(0.01f);
            var outFrame = engineMute.ProcessFrame(raw, 0.01f);
            maxSkidSway = MathF.Max(maxSkidSway, MathF.Abs(outFrame.LocalSwayMs2));
            if ((outFrame.ActiveEffects & ActiveOutputEffects.MotionDriftSkidBuffet) != 0) sawMotionSkid = true;
            if ((outFrame.ActiveEffects & ActiveOutputEffects.ButtKickerDriftSkid) != 0) sawBkSkid = true;
            if ((outFrame.ActiveEffects & ActiveOutputEffects.MotionGunRecoil) != 0) sawMotionShift = true;
            if (raw.ShiftKickImpulse > 0.1f) sawBkShift = true;
        }
        Assert.True(maxSkidSway < 0.05f, $"SkidMotionStrength=0.00x must zero skid sway on Motion Rig, got {maxSkidSway:F3} m/s^2.");
        Assert.False(sawMotionSkid, "MotionDriftSkidBuffet LED must stay OFF when SkidMotionStrength == 0.00x.");
        Assert.True(sawBkSkid, "ButtKicker skid haptics must remain active when SkidMotionStrength == 0.00x.");
        Assert.False(sawMotionShift, "MotionGunRecoil (Gear Shift) LED must stay OFF when WeaponRecoilMotionStrength == 0.00x.");
        Assert.True(sawBkShift, "Gear shift impulse for ButtKicker must remain active when WeaponRecoilMotionStrength == 0.00x.");
    }

    [Fact]
    public void MameTcpBridgeOutRun_MotionHitStrengthZero_DisablesCrashMotionWhilePreservingButtKicker()
    {
        var cfg = new AppConfig
        {
            ActiveGameId = "mame_outrun",
            ActiveSource = TelemetrySourceMode.MameTcpHook
        };
        cfg.SimHub.OutputEnabled = true;
        cfg.Tuning.OutputGateMode = TelemetryOutputGateMode.AlwaysWhenStarted;
        cfg.Tuning.MasterGain = 0.60f;
        cfg.Tuning.SoftStartSeconds = 0.05f;
        cfg.Tuning.EngineRpmMotionStrength = 0f;
        cfg.Impact.MotionHitStrength = 0.0f;

        using var mame = new MameTcpBridgeSource(() => cfg.Hooks, () => cfg.Tuning, () => cfg.Impact);
        using var engine = new TelemetryEngine(cfg, isGameFocused: () => true);
        engine.RegisterSource(mame);

        for (int i = 0; i < 40; i++)
        {
            Assert.True(mame.IngestJsonLine(
                """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":200,"speed":0.68,"rpm_norm":0.70,"gear":"2","gear_high":1,"throttle":0.6,"brake":0.0,"skid":0.0,"offroad_flag":0,"crash_flag":0,"crash":0.0}""",
                DateTime.UtcNow));
            engine.ProcessFrame(mame.Sample(0.01f), 0.01f);
        }

        float maxCrashHeave = 0f;
        bool sawMotionLed = false;
        bool sawBkCrash = false;
        for (int i = 0; i < 20; i++)
        {
            Assert.True(mame.IngestJsonLine(
                """{"adapter":"outrun","genre":"racing","rom":"outrun","in_game":true,"paused":false,"speed_kmh":200,"speed":0.68,"rpm_norm":0.70,"gear":"2","gear_high":1,"throttle":0.6,"brake":0.0,"skid":0.0,"offroad_flag":0,"crash_flag":1,"crash":1.0}""",
                DateTime.UtcNow));
            var outFrame = engine.ProcessFrame(mame.Sample(0.01f), 0.01f);
            maxCrashHeave = MathF.Max(maxCrashHeave, MathF.Abs(outFrame.LocalHeaveMs2));
            if ((outFrame.ActiveEffects & ActiveOutputEffects.MotionHitImpact) != 0) sawMotionLed = true;
            if ((outFrame.ActiveEffects & ActiveOutputEffects.ButtKickerOffRoadCrash) != 0) sawBkCrash = true;
        }

        Assert.True(maxCrashHeave < 0.05f, $"Pure MAME OutRun with MotionHitStrength=0.00x must produce zero crash heave, got {maxCrashHeave:F3} m/s^2.");
        Assert.False(sawMotionLed, "MotionHitImpact LED must be OFF when MotionHitStrength == 0.00x.");
        Assert.True(sawBkCrash, "ButtKicker crash haptics must remain active when MotionHitStrength == 0.00x.");
    }

    private sealed class StaticFlightInputProvider : IFlightInputProvider
    {
        private readonly FlightControlInput _input;
        public StaticFlightInputProvider(FlightControlInput input) => _input = input;
        public FlightControlInput ReadInput(HotasBindingSettings bindings) => _input;
        public IReadOnlyList<string> EnumerateDevices() => [_input.ActiveDeviceName];
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static void AssertAllFinite(TelemetryFrame f)
    {
        Assert.True(float.IsFinite(f.YawDegrees));
        Assert.True(float.IsFinite(f.PitchDegrees));
        Assert.True(float.IsFinite(f.RollDegrees));
        Assert.True(float.IsFinite(f.YawRateDegPerSec));
        Assert.True(float.IsFinite(f.PitchRateDegPerSec));
        Assert.True(float.IsFinite(f.RollRateDegPerSec));
        Assert.True(float.IsFinite(f.LocalSurgeMs2));
        Assert.True(float.IsFinite(f.LocalSwayMs2));
        Assert.True(float.IsFinite(f.LocalHeaveMs2));
        Assert.True(double.IsFinite(f.PositionNorth));
        Assert.True(double.IsFinite(f.PositionEast));
        Assert.True(double.IsFinite(f.PositionUp));
        Assert.True(float.IsFinite(f.SpeedKmh));
        Assert.True(float.IsFinite(f.EngineRpm));
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
                return true;
            await Task.Delay(25);
        }
        return predicate();
    }
}
