namespace SquadronsTelemetry.Core.Models;

public sealed record VehiclePreset(
    string Name,
    string VehicleId,
    GameGenre Genre,
    float MaxNormalSpeedMps,
    float MaxBoostSpeedMps,
    float ForwardAccelMs2,
    float BoostAccelMs2,
    float MaxPitchRateDegSec,
    float MaxRollRateDegSec,
    float MaxYawRateDegSec,
    float AngularDamping,
    float MaxRpm = 10000f,
    int MaxGears = 2);

public sealed record GameProfile(
    string Id,
    string DisplayName,
    GameGenre Genre,
    string[] ProcessNames,
    TelemetrySourceMode RecommendedSource,
    string DefaultBaseOffsetHex,
    string DefaultPointerOffsetsHex,
    bool SwapXZAxes,
    bool UseSpaceRollFolding,
    float DefaultMaxPitchDeg,
    float DefaultMaxRollDeg,
    float DefaultMaxGClamp,
    string HookNotes,
    IReadOnlyList<VehiclePreset> Vehicles);

/// <summary>
/// Built-in multi-game catalog covering STAR WARS: Squadrons, Rebel Galaxy Outlaw,
/// Ace Combat 7 & 8, Wing Commander series, and MAME Arcade Racing (OutRun & classics).
/// </summary>
public static class GameProfileCatalog
{
    public static readonly IReadOnlyList<GameProfile> Profiles = new List<GameProfile>
    {
        new(
            Id: "sw_squadrons",
            DisplayName: "STAR WARS: Squadrons",
            Genre: GameGenre.SpaceFlight,
            ProcessNames: ["starwarssquadrons"],
            RecommendedSource: TelemetrySourceMode.ControllerPhysics,
            DefaultBaseOffsetHex: "0x03E9FA18",
            DefaultPointerOffsetsHex: "0x40, 0xC0, 0x88, 0x68, 0x3E0",
            SwapXZAxes: true,
            UseSpaceRollFolding: true,
            DefaultMaxPitchDeg: 25f,
            DefaultMaxRollDeg: 25f,
            DefaultMaxGClamp: 2.0f,
            HookNotes: "Online-safe: use ControllerPhysics (HOTAS/Gamepad). Offline single-player (without EAC): use MemoryReader + 4x4 Matrix Scanner.",
            Vehicles:
            [
                new("T-65B X-Wing",       "sws_xwing",       GameGenre.SpaceFlight, 40.3f, 69.4f, 24f, 52f, 92f,  165f, 75f, 6.5f),
                new("RZ-1 A-Wing",        "sws_awing",       GameGenre.SpaceFlight, 45.8f, 77.8f, 32f, 65f, 118f, 210f, 95f, 8.0f),
                new("BTL-A4 Y-Wing",      "sws_ywing",       GameGenre.SpaceFlight, 34.7f, 61.1f, 18f, 40f, 72f,  130f, 60f, 5.2f),
                new("UT-60D U-Wing",      "sws_uwing",       GameGenre.SpaceFlight, 36.1f, 63.9f, 20f, 44f, 78f,  135f, 65f, 5.5f),
                new("TIE/ln Fighter",     "sws_tiefighter",  GameGenre.SpaceFlight, 41.7f, 72.2f, 27f, 56f, 102f, 180f, 82f, 7.0f),
                new("TIE/in Interceptor", "sws_tieinter",    GameGenre.SpaceFlight, 47.2f, 80.5f, 34f, 68f, 125f, 220f, 98f, 8.5f),
                new("TIE/sa Bomber",      "sws_tiebomber",   GameGenre.SpaceFlight, 34.7f, 61.1f, 19f, 42f, 74f,  132f, 62f, 5.2f),
                new("TIE/d Defender",     "sws_tiedefender", GameGenre.SpaceFlight, 44.4f, 76.4f, 31f, 64f, 112f, 195f, 88f, 7.8f)
            ]),

        new(
            Id: "rebel_galaxy_outlaw",
            DisplayName: "Rebel Galaxy Outlaw",
            Genre: GameGenre.SpaceFlight,
            ProcessNames: ["Rebel Galaxy Outlaw", "RebelGalaxyOutlaw", "RGO"],
            RecommendedSource: TelemetrySourceMode.ControllerPhysics,
            DefaultBaseOffsetHex: "0x00000000",
            DefaultPointerOffsetsHex: "",
            SwapXZAxes: false,
            UseSpaceRollFolding: true,
            DefaultMaxPitchDeg: 25f,
            DefaultMaxRollDeg: 28f,
            DefaultMaxGClamp: 2.2f,
            HookNotes: "Works immediately with ControllerPhysics (HOTAS/Gamepad). For direct ship memory hook (no EAC!), launch RGO into space and run the 2-stage 4x4 Matrix Scanner in the Game Hooks tab.",
            Vehicles:
            [
                new("Platypus",    "rgo_platypus",  GameGenre.SpaceFlight, 42f, 85f, 22f, 48f, 82f,  145f, 72f, 6.0f),
                new("Sandhawk",    "rgo_sandhawk",  GameGenre.SpaceFlight, 52f, 105f, 30f, 62f, 115f, 200f, 92f, 7.8f),
                new("Sonora",      "rgo_sonora",    GameGenre.SpaceFlight, 46f, 92f, 25f, 54f, 95f,  170f, 80f, 6.8f),
                new("Coyote",      "rgo_coyote",    GameGenre.SpaceFlight, 55f, 112f, 34f, 68f, 122f, 215f, 98f, 8.2f),
                new("Dingo",       "rgo_dingo",     GameGenre.SpaceFlight, 48f, 96f, 27f, 56f, 100f, 180f, 84f, 7.0f),
                new("Foxbat",      "rgo_foxbat",    GameGenre.SpaceFlight, 54f, 110f, 33f, 66f, 120f, 210f, 96f, 8.0f),
                new("Blood Eagle", "rgo_bloodeagle",GameGenre.SpaceFlight, 50f, 102f, 29f, 60f, 106f, 185f, 88f, 7.2f),
                new("Durston",     "rgo_durston",   GameGenre.SpaceFlight, 38f, 76f, 18f, 38f, 68f,  118f, 58f, 5.0f)
            ]),

        new(
            Id: "ace_combat_7",
            DisplayName: "Ace Combat 7: Skies Unknown",
            Genre: GameGenre.CombatJet,
            ProcessNames: ["Ace7Game"],
            RecommendedSource: TelemetrySourceMode.ExternalHookUdp,
            DefaultBaseOffsetHex: "0x00000000",
            DefaultPointerOffsetsHex: "",
            SwapXZAxes: false,
            UseSpaceRollFolding: true,
            DefaultMaxPitchDeg: 30f,
            DefaultMaxRollDeg: 32f,
            DefaultMaxGClamp: 2.8f,
            HookNotes: "Best telemetry: drop hooks\\unreal\\ac7_telemetry_hook.lua into UE4SS Mods and select ExternalHookUdp (UDP 20791), or use ControllerPhysics (online-safe) / MemoryReader Matrix Scanner.",
            Vehicles:
            [
                new("F-22A Raptor",        "ac7_f22a",   GameGenre.CombatJet, 280f, 560f, 45f, 88f, 110f, 230f, 45f, 7.2f, 12000f, 3),
                new("F/A-18F Super Hornet","ac7_fa18f",  GameGenre.CombatJet, 255f, 510f, 40f, 78f, 100f, 210f, 42f, 6.8f, 12000f, 3),
                new("F-14D Super Tomcat",  "ac7_f14d",   GameGenre.CombatJet, 270f, 550f, 42f, 84f, 94f,  195f, 40f, 6.4f, 12000f, 3),
                new("Su-57 Felon",         "ac7_su57",   GameGenre.CombatJet, 285f, 570f, 46f, 90f, 118f, 240f, 50f, 7.5f, 12000f, 3),
                new("X-02S Strike Wyvern", "ac7_x02s",   GameGenre.CombatJet, 300f, 610f, 50f, 96f, 125f, 250f, 52f, 8.0f, 12000f, 3),
                new("A-10C Thunderbolt II","ac7_a10c",   GameGenre.CombatJet, 185f, 290f, 26f, 45f, 82f,  160f, 46f, 5.8f, 10000f, 2)
            ]),

        new(
            Id: "ace_combat_8",
            DisplayName: "Ace Combat 8: Wings of Theve",
            Genre: GameGenre.CombatJet,
            ProcessNames: ["AceCombat8", "Ace8-Win64-Shipping", "AceCombat8-Win64-Shipping"],
            RecommendedSource: TelemetrySourceMode.ExternalHookUdp,
            DefaultBaseOffsetHex: "0x00000000",
            DefaultPointerOffsetsHex: "",
            SwapXZAxes: false,
            UseSpaceRollFolding: true,
            DefaultMaxPitchDeg: 30f,
            DefaultMaxRollDeg: 32f,
            DefaultMaxGClamp: 2.8f,
            HookNotes: "UE5: drop hooks\\unreal\\ac8_telemetry_hook.lua into Game\\Binaries\\Win64\\ue4ss\\Mods (single-player) and select ExternalHookUdp (UDP 20791), or use ControllerPhysics for online multiplayer.",
            Vehicles:
            [
                new("F-15EX Eagle II",     "ac8_f15ex",  GameGenre.CombatJet, 290f, 585f, 47f, 92f, 112f, 225f, 46f, 7.3f, 12000f, 3),
                new("F-22A Raptor",        "ac8_f22a",   GameGenre.CombatJet, 285f, 575f, 46f, 90f, 116f, 235f, 48f, 7.5f, 12000f, 3),
                new("F-35C Lightning II",  "ac8_f35c",   GameGenre.CombatJet, 265f, 530f, 42f, 82f, 104f, 215f, 44f, 7.0f, 12000f, 3),
                new("Su-57 Felon",         "ac8_su57",   GameGenre.CombatJet, 290f, 580f, 48f, 92f, 122f, 245f, 52f, 7.6f, 12000f, 3),
                new("ASF-X Shinden II",    "ac8_asfx",   GameGenre.CombatJet, 295f, 600f, 49f, 95f, 124f, 248f, 54f, 7.8f, 12000f, 3)
            ]),

        new(
            Id: "wing_commander",
            DisplayName: "Wing Commander Series (WC1–Prophecy / Saga)",
            Genre: GameGenre.SpaceFlight,
            ProcessNames: ["DOSBox", "dosbox-x", "dosbox", "WC3", "WC4DVD", "WCP", "wcsaga_sse2", "fs2_open"],
            RecommendedSource: TelemetrySourceMode.ControllerPhysics,
            DefaultBaseOffsetHex: "0x00000000",
            DefaultPointerOffsetsHex: "",
            SwapXZAxes: false,
            UseSpaceRollFolding: true,
            DefaultMaxPitchDeg: 25f,
            DefaultMaxRollDeg: 26f,
            DefaultMaxGClamp: 2.0f,
            HookNotes: "Classic DOSBox WC1–WC4 / Privateer / Prophecy: use ControllerPhysics (zero emulator patching!). For Wing Commander Saga (FS2Open): copy hooks\\wingcommander\\wc_telemetry-sct.tbm and use ExternalHookUdp (UDP 20791).",
            Vehicles:
            [
                new("F-36 Hornet (WC1)",       "wc_hornet",    GameGenre.SpaceFlight, 38f, 78f, 22f, 50f, 95f,  175f, 80f, 6.8f),
                new("F-44 Rapier (WC1/2)",     "wc_rapier",    GameGenre.SpaceFlight, 44f, 88f, 26f, 56f, 105f, 190f, 86f, 7.2f),
                new("F-86 Hellcat V (WC3/4)",  "wc_hellcat",   GameGenre.SpaceFlight, 46f, 92f, 28f, 60f, 108f, 195f, 88f, 7.4f),
                new("F-103 Excalibur (WC3/4)", "wc_excalibur", GameGenre.SpaceFlight, 52f, 108f, 34f, 70f, 122f, 215f, 95f, 8.0f),
                new("Centurion (Privateer)",   "wc_centurion", GameGenre.SpaceFlight, 45f, 90f, 27f, 58f, 102f, 185f, 84f, 7.0f),
                new("F-109 Vampire (Prophecy)","wc_vampire",   GameGenre.SpaceFlight, 50f, 102f, 32f, 65f, 118f, 210f, 92f, 7.8f)
            ]),

        new(
            Id: "mame_arcade_racing",
            DisplayName: "MAME Arcade Racing (OutRun & Classics)",
            Genre: GameGenre.ArcadeRacing,
            ProcessNames: ["mame", "mame64", "cannonball"],
            RecommendedSource: TelemetrySourceMode.MameTcpHook,
            DefaultBaseOffsetHex: "0x00000000",
            DefaultPointerOffsetsHex: "",
            SwapXZAxes: false,
            UseSpaceRollFolding: false,
            DefaultMaxPitchDeg: 14f,
            DefaultMaxRollDeg: 16f,
            DefaultMaxGClamp: 2.2f,
            HookNotes: "Click 'Install MAME Telemetry Plugin' in the Game Hooks tab, launch MAME with '-plugin simhub_bridge', and select MameTcpHook (TCP 20790). Supports OutRun (speed, gear, skidding, off-road, ButtKicker rumble) + Daytona, Turbo OutRun, Power Drift, Super Hang-On, Sega Rally, and any MAME racer! Or use ControllerPhysics for Cannonball / other emulators.",
            Vehicles:
            [
                new("Ferrari Testarossa (OutRun)", "mame_outrun",   GameGenre.ArcadeRacing, 81.4f, 88f,  16f, 22f, 12f, 16f, 55f, 7.0f, 8500f, 2),
                new("Ferrari F40 (Turbo OutRun)",  "mame_toutrun",  GameGenre.ArcadeRacing, 85.0f, 98f,  18f, 28f, 13f, 17f, 60f, 7.2f, 9000f, 2),
                new("Hornet Stock Car (Daytona)",  "mame_daytona",  GameGenre.ArcadeRacing, 88.9f, 92f,  19f, 24f, 12f, 18f, 68f, 7.5f, 9500f, 4),
                new("Celica GT-Four (Sega Rally)", "mame_srallyc",  GameGenre.ArcadeRacing, 68.0f, 74f,  17f, 21f, 14f, 19f, 75f, 8.0f, 8500f, 4),
                new("Power Drift Buggy",           "mame_pdrift",   GameGenre.ArcadeRacing, 74.0f, 80f,  18f, 23f, 16f, 22f, 72f, 7.8f, 9000f, 2),
                new("Super Hang-On Bike",          "mame_shangon",  GameGenre.ArcadeRacing, 78.0f, 90f,  20f, 30f, 12f, 28f, 52f, 6.8f, 11000f, 2),
                new("Generic Arcade Racer",        "mame_generic",  GameGenre.ArcadeRacing, 75.0f, 85f,  16f, 22f, 12f, 16f, 60f, 7.2f, 8500f, 4)
            ])
    };

    public static GameProfile GetById(string? id) =>
        Profiles.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? Profiles[0];
}
