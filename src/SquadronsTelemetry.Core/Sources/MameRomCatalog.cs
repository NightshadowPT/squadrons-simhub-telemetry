using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Metadata describing a known MAME arcade ROM family across racing, motorcycle,
/// combat jet, and space flight motion-cabinet classics.
/// </summary>
public sealed record MameRomInfo(
    string RomFamily,
    string DisplayName,
    string VehicleId,
    GameGenre Genre,
    float MaxSpeedKmh,
    float MaxRpm,
    int DefaultGears,
    string Description);

/// <summary>
/// Extensible registry mapping MAME ROM prefixes (e.g. "outrun", "aburner2" -> "aburner", "gforce2" -> "gforce")
/// to canonical multi-genre vehicle specifications, with clean fallback for any unknown MAME ROM.
/// </summary>
public static class MameRomCatalog
{
    private static readonly MameRomInfo[] AllEntries =
    [
        // ── Arcade Racing (Cars / Buggies / F1 / Rally) ──────────────────────
        new("outrun",   "Ferrari Testarossa (OutRun)",                       "mame_outrun",   GameGenre.ArcadeRacing,     293f,  8500f, 2, "Sega OutRun (1986) — hydraulic Deluxe/Upright arcade highway racer"),
        new("toutrun",  "Ferrari F40 (Turbo OutRun)",                        "mame_toutrun",  GameGenre.ArcadeRacing,     315f,  9000f, 2, "Sega Turbo OutRun (1989) — turbo boost arcade highway racer"),
        new("orunner",  "OutRunners Sports Car",                             "mame_orunners", GameGenre.ArcadeRacing,     300f,  8800f, 2, "Sega OutRunners (1992) — twin-cab arcade highway racer"),
        new("chasehq",  "Porsche 928 (Chase HQ)",                            "mame_chasehq",  GameGenre.ArcadeRacing,     290f,  9000f, 2, "Taito Chase H.Q. (1988) — high-speed police pursuit with turbo & siren"),
        new("sci",      "S.C.I. Interceptor (Special Criminal Investigation)","mame_sci",      GameGenre.ArcadeRacing,     295f,  9000f, 2, "Taito S.C.I. (1989) — Chase H.Q. sequel with turbo pursuit"),
        new("contcirc", "Continental Circus F1",                             "mame_contcirc", GameGenre.ArcadeRacing,     320f, 11000f, 2, "Taito Continental Circus (1987) — 3D Formula 1 arcade racer"),
        new("pdrift",   "Power Drift Buggy",                                 "mame_pdrift",   GameGenre.ArcadeRacing,     265f,  9000f, 2, "Sega Power Drift (1988) — Y-Board roller-coaster buggy motion cab"),
        new("daytona",  "Hornet Stock Car (Daytona USA)",                    "mame_daytona",  GameGenre.ArcadeRacing,     320f,  9500f, 4, "Sega Daytona USA (1994) — Model 2 4-speed stock car FFB cab"),
        new("srally",   "Celica GT-Four (Sega Rally)",                       "mame_srallyc",  GameGenre.ArcadeRacing,     245f,  8500f, 4, "Sega Rally Championship (1995) — Model 2 gravel & tarmac rally cab"),
        new("indy500",  "Indy 500 Open-Wheel",                               "mame_indy500",  GameGenre.ArcadeRacing,     365f, 12000f, 4, "Sega Indy 500 (1995) — Model 2 high-downforce oval racer"),
        new("polepos",  "Pole Position F1",                                  "mame_polepos",  GameGenre.ArcadeRacing,     310f, 10500f, 2, "Namco Pole Position (1982) — classic arcade Grand Prix racer"),
        new("ridgerac", "Ridge Racer GT",                                    "mame_ridgerac", GameGenre.ArcadeRacing,     275f,  9000f, 6, "Namco Ridge Racer (1993) — System 22 arcade drift racer"),
        new("crusn",    "Cruis'n Arcade Car",                                "mame_crusn",    GameGenre.ArcadeRacing,     280f,  8500f, 4, "Midway Cruis'n series — high-speed highway arcade racer"),
        new("smgp",     "Super Monaco GP F1",                                "mame_smgp",     GameGenre.ArcadeRacing,     330f, 12000f, 7, "Sega Super Monaco GP (1989) — X-Board F1 cockpit cabinet"),
        new("overrev",  "Over Rev GT",                                       "mame_overrev",  GameGenre.ArcadeRacing,     285f,  9000f, 4, "Jaleco Over Rev (1997) — Model 2 street drift arcade racer"),
        new("sgt24h",   "Super GT 24h Endurance Car",                        "mame_sgt24h",   GameGenre.ArcadeRacing,     310f,  9500f, 4, "Jaleco Super GT 24h (1996) — Model 2 GT endurance racer"),
        new("stcc",     "Sega Touring Car Championship",                     "mame_stcc",     GameGenre.ArcadeRacing,     290f,  9500f, 4, "Sega Touring Car Championship (1996) — Model 2 touring car racer"),

        // ── Arcade Motorcycles (Lean Bikes / Motocross / Pursuit) ────────────
        new("shangon",  "Super Hang-On GP Bike",                             "mame_shangon",  GameGenre.ArcadeMotorcycle, 324f, 13000f, 2, "Sega Super Hang-On (1987) — sit-on lean bike with turbo boost"),
        new("hangon",   "Hang-On GP Bike",                                   "mame_hangon",   GameGenre.ArcadeMotorcycle, 280f, 12000f, 2, "Sega Hang-On (1985) — original full-body lean motorcycle cabinet"),
        new("enduror",  "Enduro Racer Dirt Bike",                            "mame_enduror",  GameGenre.ArcadeMotorcycle, 210f, 11500f, 2, "Sega Enduro Racer (1986) — off-road motocross jump & wheelie cab"),
        new("gprider",  "GP Rider Superbike",                                "mame_gprider",  GameGenre.ArcadeMotorcycle, 315f, 13500f, 2, "Sega GP Rider (1990) — X-Board twin-bike lean racing cabinet"),
        new("abcop",    "A.B. Cop Cyber Air Bike",                           "mame_abcop",    GameGenre.ArcadeMotorcycle, 300f, 12500f, 2, "Sega A.B. Cop (1990) — X-Board pursuit motorcycle with turbo"),

        // ── Combat Jet / Hydraulic Flight Motion Cabs ────────────────────────
        new("aburner",  "F-14XX Tomcat (After Burner)",                      "mame_aburner",  GameGenre.CombatJet,       1850f, 12000f, 2, "Sega After Burner I/II (1987) — X-Board hydraulic jet cockpit"),
        new("gloc",     "F-14D Air Battle (G-LOC)",                          "mame_gloc",     GameGenre.CombatJet,       1950f, 12000f, 2, "Sega G-LOC: Air Battle (1990) — Y-Board R360 / deluxe jet cockpit"),
        new("strkfgtr", "Strike Fighter Jet",                                "mame_strkfgtr", GameGenre.CombatJet,       1900f, 12000f, 2, "Sega Strike Fighter / After Burner III (1991) — Y-Board combat jet"),
        new("rchase",   "Rail Chase Combat Craft",                           "mame_rchase",   GameGenre.CombatJet,       1200f, 11000f, 2, "Sega Rail Chase (1991) — Y-Board high-speed action motion cab"),

        // ── Space Flight / Cyber Hover Motion Cabs ───────────────────────────
        new("gforce",   "TRY-Z Starfighter (Galaxy Force II)",               "mame_gforce",   GameGenre.SpaceFlight,      980f, 10000f, 2, "Sega Galaxy Force II (1988) — Y-Board 360° Super Deluxe space cockpit"),
        new("sharrier", "Space Harrier Jet-Pack",                            "mame_sharrier", GameGenre.SpaceFlight,      520f, 10000f, 1, "Sega Space Harrier (1985) — hydraulic sit-down flight-stick cabinet"),
        new("starwars", "Red Five X-Wing (Star Wars 1983)",                  "mame_starwars", GameGenre.SpaceFlight,      760f, 10000f, 1, "Atari Star Wars (1983) — vector flight-yoke Death Star trench cockpit"),
        new("esb",      "Snowspeeder / X-Wing (Empire Strikes Back)",        "mame_esb",      GameGenre.SpaceFlight,      780f, 10000f, 1, "Atari The Empire Strikes Back (1985) — vector flight-yoke cockpit"),
        new("nightstr", "Inter-Gray Hovercar (Night Striker)",               "mame_nightstr", GameGenre.SpaceFlight,      680f, 10000f, 1, "Taito Night Striker (1989) — Z-System cyber hover-flight cockpit")
    ];

    // Longest prefixes matched first so e.g. "toutrun" matches before "outrun" and "shangon" before "hangon".
    private static readonly MameRomInfo[] PrefixOrderedEntries = AllEntries
        .OrderByDescending(e => e.RomFamily.Length)
        .ThenBy(e => e.RomFamily, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    /// <summary>
    /// All known built-in MAME ROM families across racing, motorcycles, combat jets, and space flight.
    /// </summary>
    public static IReadOnlyList<MameRomInfo> Entries => AllEntries;

    /// <summary>
    /// Parses a Lua v3 protocol genre string ("racing", "bike", "flight", "space", or enum names) into a <see cref="GameGenre"/>.
    /// </summary>
    public static bool TryParseGenre(string? genreTag, out GameGenre genre)
    {
        if (string.IsNullOrWhiteSpace(genreTag))
        {
            genre = GameGenre.ArcadeRacing;
            return false;
        }

        switch (genreTag.Trim().ToLowerInvariant())
        {
            case "racing":
            case "car":
            case "arcaderacing":
            case "arcade_racing":
                genre = GameGenre.ArcadeRacing;
                return true;

            case "bike":
            case "moto":
            case "motorcycle":
            case "arcademotorcycle":
            case "arcade_motorcycle":
                genre = GameGenre.ArcadeMotorcycle;
                return true;

            case "flight":
            case "jet":
            case "combatjet":
            case "combat_jet":
            case "air":
                genre = GameGenre.CombatJet;
                return true;

            case "space":
            case "spaceflight":
            case "space_flight":
            case "scifi":
            case "sci-fi":
                genre = GameGenre.SpaceFlight;
                return true;

            default:
                genre = GameGenre.ArcadeRacing;
                return false;
        }
    }

    /// <summary>
    /// Resolves a MAME ROM shortname (e.g. "outrun", "aburner2", "gforce2", "shangon", or any custom ROM)
    /// into a <see cref="MameRomInfo"/>. When <paramref name="genreOverride"/> is supplied by the Lua plugin
    /// ("racing", "bike", "flight", "space"), it overrides/confirms the resolved genre cleanly.
    /// </summary>
    public static MameRomInfo Resolve(string? romName, string? genreOverride = null)
    {
        bool hasGenreOverride = TryParseGenre(genreOverride, out GameGenre overrideGenre);
        string rawRom = (romName ?? string.Empty).Trim();
        string norm = rawRom.ToLowerInvariant();

        if (!string.IsNullOrEmpty(norm))
        {
            foreach (var entry in PrefixOrderedEntries)
            {
                if (norm.StartsWith(entry.RomFamily, StringComparison.Ordinal))
                {
                    if (hasGenreOverride && overrideGenre != entry.Genre)
                        return entry with { Genre = overrideGenre };
                    return entry;
                }
            }
        }

        // Clean fallback for empty or unknown MAME ROMs (respecting explicit Lua genre tag if present)
        GameGenre fallbackGenre = hasGenreOverride ? overrideGenre : GameGenre.ArcadeRacing;
        string romFamily = string.IsNullOrEmpty(norm) ? "generic" : norm;
        string vehicleId = string.IsNullOrEmpty(norm) ? "mame_generic" : $"mame_{norm}";

        return fallbackGenre switch
        {
            GameGenre.ArcadeMotorcycle => new MameRomInfo(
                RomFamily: romFamily,
                DisplayName: string.IsNullOrEmpty(rawRom) ? "MAME Arcade Motorcycle" : $"MAME Bike ({rawRom})",
                VehicleId: vehicleId,
                Genre: GameGenre.ArcadeMotorcycle,
                MaxSpeedKmh: 290f,
                MaxRpm: 12500f,
                DefaultGears: 2,
                Description: "Universal MAME arcade motorcycle telemetry profile"),

            GameGenre.CombatJet => new MameRomInfo(
                RomFamily: romFamily,
                DisplayName: string.IsNullOrEmpty(rawRom) ? "MAME Combat Jet" : $"MAME Jet ({rawRom})",
                VehicleId: vehicleId,
                Genre: GameGenre.CombatJet,
                MaxSpeedKmh: 1650f,
                MaxRpm: 12000f,
                DefaultGears: 2,
                Description: "Universal MAME combat jet cockpit telemetry profile"),

            GameGenre.SpaceFlight => new MameRomInfo(
                RomFamily: romFamily,
                DisplayName: string.IsNullOrEmpty(rawRom) ? "MAME Space Craft" : $"MAME Space ({rawRom})",
                VehicleId: vehicleId,
                Genre: GameGenre.SpaceFlight,
                MaxSpeedKmh: 760f,
                MaxRpm: 10000f,
                DefaultGears: 1,
                Description: "Universal MAME space flight cockpit telemetry profile"),

            _ => new MameRomInfo(
                RomFamily: romFamily,
                DisplayName: string.IsNullOrEmpty(rawRom) ? "MAME Arcade Racer" : $"MAME Racer ({rawRom})",
                VehicleId: vehicleId,
                Genre: GameGenre.ArcadeRacing,
                MaxSpeedKmh: 270f,
                MaxRpm: 8500f,
                DefaultGears: 4,
                Description: "Universal MAME arcade racing telemetry profile")
        };
    }

    /// <summary>
    /// Normalizes a MAME ROM shortname (e.g. "outrunra" -> "outrun", "aburner2" -> "aburner")
    /// into its canonical ROM family key for per-ROM profile persistence.
    /// </summary>
    public static string NormalizeRomFamily(string? romName) =>
        string.IsNullOrWhiteSpace(romName)
            ? string.Empty
            : Resolve(romName).RomFamily;
}
