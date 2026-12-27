namespace SquadronsTelemetry.Core.Models;

public enum HookSupportTier
{
    VerifiedBuiltIn = 0,
    ModHookRequiresSetup = 1,
    Experimental = 2
}

public sealed record GameConnectionOption(
    TelemetrySourceMode Mode,
    string DisplayName,
    string Description,
    bool IsRecommended = false,
    HookSupportTier SupportTier = HookSupportTier.VerifiedBuiltIn)
{
    public string TierBadge => SupportTier switch
    {
        HookSupportTier.VerifiedBuiltIn => "VERIFIED BUILT-IN",
        HookSupportTier.ModHookRequiresSetup => "MOD HOOK (SETUP REQUIRED)",
        HookSupportTier.Experimental => "EXPERIMENTAL",
        _ => "CUSTOM"
    };
}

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
    IReadOnlyList<VehiclePreset> Vehicles,
    IReadOnlyList<GameConnectionOption> ConnectionOptions,
    bool DefaultInvertPitch = false,
    bool DefaultInvertRoll = false)
{
    /// <summary>
    /// Case-insensitive window-title substrings used alongside ProcessNames for reliable foreground focus matching.
    /// </summary>
    public string[] WindowTitleKeywords { get; init; } = Array.Empty<string>();

    public string GenreDisplayName => Genre.ToDisplayName();

    public GameConnectionOption GetOptionOrDefault(TelemetrySourceMode mode) =>
        ConnectionOptions.FirstOrDefault(o => o.Mode == mode)
        ?? ConnectionOptions.FirstOrDefault(o => o.IsRecommended)
        ?? ConnectionOptions[0];

    public bool MatchesWindowTitle(string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle))
            return false;

        foreach (string kw in WindowTitleKeywords)
        {
            if (!string.IsNullOrWhiteSpace(kw) &&
                windowTitle.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

/// <summary>
/// Built-in multi-game catalog covering STAR WARS: Squadrons, Rebel Galaxy Outlaw,
/// Ace Combat 7 &amp; 8, Wing Commander series, and MAME Arcade Racing (OutRun &amp; classics).
/// Each game is directly tied 1:1 to its own valid telemetry hook(s).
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
            HookNotes: "Online-safe: HOTAS / Gamepad Flight Physics (works online & offline). For offline single-player without EAC, you can switch to the experimental Offline Memory Reader & 4×4 Matrix Scanner.",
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
            ],
            ConnectionOptions:
            [
                new(TelemetrySourceMode.ControllerPhysics, "HOTAS / Gamepad Physics (Online-Safe)", "Recommended — 100% Easy Anti-Cheat safe. Drives 6DOF motion & wing-cannon shakers directly from your stick, throttle, or gamepad.", true, HookSupportTier.VerifiedBuiltIn),
                new(TelemetrySourceMode.MemoryReader, "Offline Direct Memory Reader", "Experimental — single-player only when Easy Anti-Cheat is inactive. Reads the live Frostbite 4×4 ship transform matrix via pointer chain or scanner.", false, HookSupportTier.Experimental)
            ])
        {
            WindowTitleKeywords = ["STAR WARS: Squadrons", "Star Wars Squadrons", "Squadrons"]
        },

        new(
            Id: "rebel_galaxy_outlaw",
            DisplayName: "Rebel Galaxy Outlaw",
            Genre: GameGenre.SpaceFlight,
            ProcessNames: ["Rebel Galaxy Outlaw", "RebelGalaxyOutlaw", "RGO", "RGO_x64"],
            RecommendedSource: TelemetrySourceMode.ControllerPhysics,
            DefaultBaseOffsetHex: "0x00000000",
            DefaultPointerOffsetsHex: "",
            SwapXZAxes: false,
            UseSpaceRollFolding: true,
            DefaultMaxPitchDeg: 25f,
            DefaultMaxRollDeg: 28f,
            DefaultMaxGClamp: 2.2f,
            HookNotes: "Default: HOTAS / Gamepad Flight Physics with 2nd-order Ship Flight Inertia, per-ship auto-save, and Invert Pitch & Roll enabled by default. Rebel Galaxy Outlaw also has no anti-cheat if you ever wish to try the experimental Direct Memory Reader.",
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
            ],
            ConnectionOptions:
            [
                new(TelemetrySourceMode.ControllerPhysics, "HOTAS / Gamepad Flight Physics (Default)", "Recommended & Default — instant zero-setup 6DOF flight motion with 2nd-order ship inertia, per-ship auto-save & MOZA AB9 FFB.", true, HookSupportTier.VerifiedBuiltIn),
                new(TelemetrySourceMode.MemoryReader, "Direct Memory Reader (No Anti-Cheat)", "Experimental — launch into space and run the 2-stage 4×4 Matrix Scanner to lock directly onto your ship's transform matrix.", false, HookSupportTier.Experimental)
            ],
            DefaultInvertPitch: true,
            DefaultInvertRoll: true)
        {
            WindowTitleKeywords = ["Rebel Galaxy Outlaw", "RebelGalaxyOutlaw"]
        },

        new(
            Id: "ace_combat_7",
            DisplayName: "Ace Combat 7: Skies Unknown",
            Genre: GameGenre.CombatJet,
            ProcessNames: ["Ace7Game"],
            RecommendedSource: TelemetrySourceMode.ControllerPhysics,
            DefaultBaseOffsetHex: "0x00000000",
            DefaultPointerOffsetsHex: "",
            SwapXZAxes: false,
            UseSpaceRollFolding: true,
            DefaultMaxPitchDeg: 30f,
            DefaultMaxRollDeg: 32f,
            DefaultMaxGClamp: 2.8f,
            HookNotes: "Default & Online-Safe: HOTAS / Gamepad Jet Physics (zero modding required). For single-player direct aircraft attitude & speed, install hooks\\unreal\\ac7_telemetry_hook.lua into UE4SS Mods and switch to UE4SS Direct Hook (UDP 20791).",
            Vehicles:
            [
                new("F-22A Raptor",        "ac7_f22a",   GameGenre.CombatJet, 280f, 560f, 45f, 88f, 110f, 230f, 45f, 7.2f, 12000f, 3),
                new("F/A-18F Super Hornet","ac7_fa18f",  GameGenre.CombatJet, 255f, 510f, 40f, 78f, 100f, 210f, 42f, 6.8f, 12000f, 3),
                new("F-14D Super Tomcat",  "ac7_f14d",   GameGenre.CombatJet, 270f, 550f, 42f, 84f, 94f,  195f, 40f, 6.4f, 12000f, 3),
                new("Su-57 Felon",         "ac7_su57",   GameGenre.CombatJet, 285f, 570f, 46f, 90f, 118f, 240f, 50f, 7.5f, 12000f, 3),
                new("X-02S Strike Wyvern", "ac7_x02s",   GameGenre.CombatJet, 300f, 610f, 50f, 96f, 125f, 250f, 52f, 8.0f, 12000f, 3),
                new("A-10C Thunderbolt II","ac7_a10c",   GameGenre.CombatJet, 185f, 290f, 26f, 45f, 82f,  160f, 46f, 5.8f, 10000f, 2)
            ],
            ConnectionOptions:
            [
                new(TelemetrySourceMode.ControllerPhysics, "HOTAS / Gamepad Jet Physics (No Mod / Online-Safe)", "Recommended & Default — zero modding, 100% online-safe. Synthesizes supersonic jet G-forces, afterburner kick & high-G stall buffet from your controller.", true, HookSupportTier.VerifiedBuiltIn),
                new(TelemetrySourceMode.ExternalHookUdp, "UE4SS Direct Unreal Hook (UDP 20791)", "Mod Hook (Setup Required) — reads live aircraft pitch, roll, yaw, velocity & afterburner directly from Ace Combat 7 via ac7_telemetry_hook.lua.", false, HookSupportTier.ModHookRequiresSetup)
            ])
        {
            WindowTitleKeywords = ["ACE COMBAT 7", "Ace Combat 7", "SKIES UNKNOWN"]
        },

        new(
            Id: "ace_combat_8",
            DisplayName: "Ace Combat 8: Wings of Theve",
            Genre: GameGenre.CombatJet,
            ProcessNames: ["AceCombat8", "Ace8-Win64-Shipping", "AceCombat8-Win64-Shipping"],
            RecommendedSource: TelemetrySourceMode.ControllerPhysics,
            DefaultBaseOffsetHex: "0x00000000",
            DefaultPointerOffsetsHex: "",
            SwapXZAxes: false,
            UseSpaceRollFolding: true,
            DefaultMaxPitchDeg: 30f,
            DefaultMaxRollDeg: 32f,
            DefaultMaxGClamp: 2.8f,
            HookNotes: "Default & Online-Safe: HOTAS / Gamepad Jet Physics (zero modding, works immediately). Experimental UE5 hook: install hooks\\unreal\\ac8_telemetry_hook.lua into Game\\Binaries\\Win64\\ue4ss\\Mods (single-player, UDP 20791).",
            Vehicles:
            [
                new("F-15EX Eagle II",     "ac8_f15ex",  GameGenre.CombatJet, 290f, 585f, 47f, 92f, 112f, 225f, 46f, 7.3f, 12000f, 3),
                new("F-22A Raptor",        "ac8_f22a",   GameGenre.CombatJet, 285f, 575f, 46f, 90f, 116f, 235f, 48f, 7.5f, 12000f, 3),
                new("F-35C Lightning II",  "ac8_f35c",   GameGenre.CombatJet, 265f, 530f, 42f, 82f, 104f, 215f, 44f, 7.0f, 12000f, 3),
                new("Su-57 Felon",         "ac8_su57",   GameGenre.CombatJet, 290f, 580f, 48f, 92f, 122f, 245f, 52f, 7.6f, 12000f, 3),
                new("ASF-X Shinden II",    "ac8_asfx",   GameGenre.CombatJet, 295f, 600f, 49f, 95f, 124f, 248f, 54f, 7.8f, 12000f, 3)
            ],
            ConnectionOptions:
            [
                new(TelemetrySourceMode.ControllerPhysics, "HOTAS / Gamepad Jet Physics (No Mod / Online-Safe)", "Recommended & Default — zero modding, 100% online multiplayer safe. Supersonic jet dynamics, afterburner thrust & high-G stall buffet.", true, HookSupportTier.VerifiedBuiltIn),
                new(TelemetrySourceMode.ExternalHookUdp, "UE5 UE4SS Direct Hook (UDP 20791)", "Experimental (Single-Player) — reads live UE5 aircraft attitude, velocity & afterburner directly via ac8_telemetry_hook.lua.", false, HookSupportTier.Experimental)
            ])
        {
            WindowTitleKeywords = ["ACE COMBAT 8", "Ace Combat 8", "Wings of Theve"]
        },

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
            HookNotes: "Classic DOSBox WC1–WC4 / Privateer / Prophecy work immediately with HOTAS Physics (zero emulator patching). For Wing Commander Saga (FS2Open), you can switch to the experimental WC Saga Direct Hook (wc_telemetry-sct.tbm).",
            Vehicles:
            [
                new("F-36 Hornet (WC1)",       "wc_hornet",    GameGenre.SpaceFlight, 38f, 78f, 22f, 50f, 95f,  175f, 80f, 6.8f),
                new("F-44 Rapier (WC1/2)",     "wc_rapier",    GameGenre.SpaceFlight, 44f, 88f, 26f, 56f, 105f, 190f, 86f, 7.2f),
                new("F-86 Hellcat V (WC3/4)",  "wc_hellcat",   GameGenre.SpaceFlight, 46f, 92f, 28f, 60f, 108f, 195f, 88f, 7.4f),
                new("F-103 Excalibur (WC3/4)", "wc_excalibur", GameGenre.SpaceFlight, 52f, 108f, 34f, 70f, 122f, 215f, 95f, 8.0f),
                new("Centurion (Privateer)",   "wc_centurion", GameGenre.SpaceFlight, 45f, 90f, 27f, 58f, 102f, 185f, 84f, 7.0f),
                new("F-109 Vampire (Prophecy)","wc_vampire",   GameGenre.SpaceFlight, 50f, 102f, 32f, 65f, 118f, 210f, 92f, 7.8f)
            ],
            ConnectionOptions:
            [
                new(TelemetrySourceMode.ControllerPhysics, "DOSBox / GOG HOTAS Physics", "Recommended for WC1–WC4, Privateer & Prophecy — zero DOSBox patching needed.", true, HookSupportTier.VerifiedBuiltIn),
                new(TelemetrySourceMode.ExternalHookUdp, "Wing Commander Saga (FS2Open) Hook", "Experimental — copy wc_telemetry-sct.tbm into Wing Commander Saga\\data\\tables\\ for live 6DOF ship telemetry on UDP 20791.", false, HookSupportTier.Experimental)
            ])
        {
            WindowTitleKeywords = ["Wing Commander", "DOSBox", "Privateer", "Prophecy", "WC Saga", "FS2 Open"]
        },

        new(
            Id: "mame_arcade_racing",
            DisplayName: "MAME Arcade — Racing & Bikes",
            Genre: GameGenre.ArcadeRacing,
            ProcessNames: ["mame", "mame64", "cannonball"],
            RecommendedSource: TelemetrySourceMode.MameHybridRacing,
            DefaultBaseOffsetHex: "0x00000000",
            DefaultPointerOffsetsHex: "",
            SwapXZAxes: false,
            UseSpaceRollFolding: false,
            DefaultMaxPitchDeg: 14f,
            DefaultMaxRollDeg: 16f,
            DefaultMaxGClamp: 2.2f,
            HookNotes: "Tailored for Simagic Wheel, Pedals & Shifter + Stock MAME Lua plugin v3.4.0 (Tab 5: Configure Applications → 1-Click Configure MAME). Hybrid Telemetry uses your steering wheel for left/right roll & sway, pedals for acceleration/braking pitch & surge, Simagic Wheel & Pedals for Force Feedback, and MAME live game telemetry for real Speed, Gear Shift, Skid, Off-Road & Crash impacts.",
            Vehicles:
            [
                new("Ferrari Testarossa (OutRun)",          "mame_outrun",   GameGenre.ArcadeRacing,     81.4f,  88f,  16f, 22f,  12f,  16f, 55f, 7.0f,  8500f, 2),
                new("Ferrari F40 (Turbo OutRun)",           "mame_toutrun",  GameGenre.ArcadeRacing,     85.0f,  98f,  18f, 28f,  13f,  17f, 60f, 7.2f,  9000f, 2),
                new("Porsche 928 (Chase HQ)",               "mame_chasehq",  GameGenre.ArcadeRacing,     80.5f,  96f,  18f, 30f,  13f,  17f, 64f, 7.3f,  9000f, 2),
                new("Power Drift Buggy",                    "mame_pdrift",   GameGenre.ArcadeRacing,     74.0f,  80f,  18f, 23f,  16f,  22f, 72f, 7.8f,  9000f, 2),
                new("Super Hang-On GP Bike",                "mame_shangon",  GameGenre.ArcadeMotorcycle, 78.0f,  90f,  20f, 30f,  14f,  32f, 52f, 6.8f, 13000f, 2),
                new("Hornet Stock Car (Daytona USA)",       "mame_daytona",  GameGenre.ArcadeRacing,     88.9f,  92f,  19f, 24f,  12f,  18f, 68f, 7.5f,  9500f, 4),
                new("Celica GT-Four (Sega Rally)",          "mame_srallyc",  GameGenre.ArcadeRacing,     68.0f,  74f,  17f, 21f,  14f,  19f, 75f, 8.0f,  8500f, 4),
                new("Generic MAME Arcade Racer",            "mame_generic",  GameGenre.ArcadeRacing,     75.0f,  85f,  16f, 22f,  12f,  16f, 60f, 7.2f,  8500f, 4)
            ],
            ConnectionOptions:
            [
                new(TelemetrySourceMode.MameHybridRacing, "MAME Hybrid Telemetry (Wheel/Pedals + Live Game Speed/Shift/Skid/Crash)", "Recommended & Default — Simagic steering wheel controls left/right movement, pedals control accelerate/brake, Wheel & Pedals receive FFB, and MAME Lua v3.4.0 supplies real Speed, Gear Shift, Skid, Off-Road & Crash impacts.", true, HookSupportTier.ModHookRequiresSetup),
                new(TelemetrySourceMode.MameTcpHook, "MAME Lua Plugin Only (Stock MAME — Racing & Bikes)", "Pure MAME Lua telemetry (Configure in Tab 5) — 60 Hz OutRun HUD/Z80, Chase HQ, Power Drift, Super Hang-On, Daytona USA & Sega Rally.", false, HookSupportTier.ModHookRequiresSetup),
                new(TelemetrySourceMode.ControllerPhysics, "Simagic / Wheel & Pedals Physics Only (Cannonball / Other)", "Verified Built-In — pure controller kinematics without MAME Lua (2% deadzone, zero roll-folding, FFB routed strictly to Simagic Wheel & Pedals).", false, HookSupportTier.VerifiedBuiltIn)
            ])
        {
            WindowTitleKeywords = ["MAME", "Out Run", "OutRun", "Chase H.Q.", "Chase HQ", "Daytona", "Sega Rally", "Power Drift", "Hang-On", "Cannonball"]
        },

        new(
            Id: "mame_arcade_flight",
            DisplayName: "MAME Arcade — Flight & Space",
            Genre: GameGenre.CombatJet,
            ProcessNames: ["mame", "mame64"],
            RecommendedSource: TelemetrySourceMode.MameTcpHook,
            DefaultBaseOffsetHex: "0x00000000",
            DefaultPointerOffsetsHex: "",
            SwapXZAxes: false,
            UseSpaceRollFolding: true,
            DefaultMaxPitchDeg: 28f,
            DefaultMaxRollDeg: 30f,
            DefaultMaxGClamp: 2.6f,
            HookNotes: "Tailored for MOZA AB9 Force Feedback Stick & VKB STECS Throttle + Stock MAME Lua plugin (Tab 4: Configure Applications → 1-Click Configure MAME). Supports After Burner I/II, Galaxy Force II, Space Harrier, G-LOC & Star Wars 1983.",
            Vehicles:
            [
                new("F-14XX Tomcat (After Burner II)",      "mame_aburner",  GameGenre.CombatJet,       250.0f, 500f,  42f, 85f, 108f, 220f, 48f, 7.2f, 12000f, 2),
                new("TRY-Z Starfighter (Galaxy Force II)",  "mame_gforce",   GameGenre.SpaceFlight,      55.0f, 110f,  34f, 68f, 115f, 210f, 90f, 7.8f, 10000f, 2),
                new("Space Harrier Jet-Pack",               "mame_sharrier", GameGenre.SpaceFlight,      48.0f,  85f,  28f, 54f,  95f, 165f, 75f, 7.0f, 10000f, 1),
                new("F-14D Air Battle (G-LOC)",             "mame_gloc",     GameGenre.CombatJet,       260.0f, 520f,  44f, 88f, 112f, 225f, 50f, 7.4f, 12000f, 2),
                new("Red Five X-Wing (Star Wars 1983)",     "mame_starwars", GameGenre.SpaceFlight,      46.0f,  82f,  26f, 52f,  96f, 170f, 78f, 6.8f, 10000f, 1)
            ],
            ConnectionOptions:
            [
                new(TelemetrySourceMode.MameTcpHook, "MAME Lua Plugin Hook (Stock MAME — Flight & Space)", "Recommended (Configure in Tab 4) — live 60 Hz MAME Lua telemetry for After Burner II, Galaxy Force II, Space Harrier, G-LOC & Star Wars 1983.", true, HookSupportTier.ModHookRequiresSetup),
                new(TelemetrySourceMode.ControllerPhysics, "MOZA AB9 / VKB STECS / HOTAS Flight Physics", "Verified Built-In — tailored for MOZA AB9 Force Feedback Stick + VKB STECS Throttle with Direct Stick Cueing & flight FFB.", false, HookSupportTier.VerifiedBuiltIn)
            ])
        {
            WindowTitleKeywords = ["MAME", "After Burner", "Galaxy Force", "Space Harrier", "G-LOC", "Star Wars", "Night Striker"]
        }
    };

    public static GameProfile GetById(string? id) =>
        Profiles.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? Profiles[0];

    /// <summary>
    /// Matches a sequence of active OS process names (foreground process first if available)
    /// against all supported games and returns the first matching <see cref="GameProfile"/>.
    /// </summary>
    public static GameProfile? MatchRunningProcesses(IEnumerable<string> processNames)
    {
        foreach (string rawName in processNames)
        {
            if (string.IsNullOrWhiteSpace(rawName))
                continue;

            string norm = NormalizeProcessName(rawName);
            foreach (var profile in Profiles)
            {
                foreach (string candidate in profile.ProcessNames)
                {
                    if (norm.Equals(NormalizeProcessName(candidate), StringComparison.OrdinalIgnoreCase))
                        return profile;
                }
            }
        }
        return null;
    }

    public static string NormalizeProcessName(string name) =>
        name.Replace(".exe", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" ", "", StringComparison.Ordinal)
            .Trim();
}
