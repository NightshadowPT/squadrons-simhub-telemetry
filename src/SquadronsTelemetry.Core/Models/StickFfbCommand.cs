namespace SquadronsTelemetry.Core.Models;

/// <summary>
/// Normalized 2-axis DirectInput Force Feedback command synthesized at 100 Hz for FFB flight sticks (MOZA AB9 / AB6).
/// All magnitudes are strictly safety-bounded in [-1, +1] / [0, 1] before hardware scaling.
/// </summary>
public readonly record struct StickFfbCommand
{
    /// <summary>Lateral constant force (-1 = left, +1 = right).</summary>
    public float ConstantForceX { get; init; }

    /// <summary>Longitudinal constant force (-1 = pull back recoil/load, +1 = push forward).</summary>
    public float ConstantForceY { get; init; }

    /// <summary>Weapon / impact periodic channel amplitude (0..1) — guns &amp; missile rocket ignition.</summary>
    public float WeaponVibMagnitude { get; init; }

    /// <summary>Weapon / impact periodic channel frequency in Hz (typically 14–44 Hz).</summary>
    public float WeaponVibFreqHz { get; init; }

    /// <summary>Weapon vibration Cartesian direction X (-1..+1).</summary>
    public float WeaponVibDirX { get; init; }

    /// <summary>Weapon vibration Cartesian direction Y (-1..+1).</summary>
    public float WeaponVibDirY { get; init; }

    /// <summary>Engine / boost / maneuver buffet periodic channel amplitude (0..1).</summary>
    public float EngineVibMagnitude { get; init; }

    /// <summary>Engine / boost / buffet frequency in Hz (typically 14–30 Hz).</summary>
    public float EngineVibFreqHz { get; init; }

    /// <summary>True if any non-zero force is actively commanded (L2 norm aligned with DirectInput ActiveThreshold 1.4%).</summary>
    public bool IsActive =>
        (ConstantForceX * ConstantForceX + ConstantForceY * ConstantForceY) > 0.014f * 0.014f ||
        WeaponVibMagnitude > 0.014f ||
        EngineVibMagnitude > 0.014f;

    /// <summary>True 3-slot composite motor torque intensity (0..1) for accurate UI telemetry feedback.</summary>
    public float VisualIntensity => System.Math.Clamp(
        MathF.Sqrt(ConstantForceX * ConstantForceX + ConstantForceY * ConstantForceY) +
        WeaponVibMagnitude +
        EngineVibMagnitude,
        0f, 1f);

    /// <summary>Human-readable summary of active FFB cues (e.g. "GUNS", "MISSILE LAUNCH", "BOOST + ENGINE").</summary>
    public string ActiveCueSummary { get; init; }

    /// <summary>Bitmask of individual Stick FFB effects actively firing in this command.</summary>
    public ActiveStickFfbEffects ActiveEffects { get; init; }

    public static StickFfbCommand Zero => new() { ActiveCueSummary = "IDLE", ActiveEffects = ActiveStickFfbEffects.None };
}

[Flags]
public enum ActiveStickFfbEffects : uint
{
    None           = 0,
    EngineHum      = 1u << 0,
    GunRecoil      = 1u << 1,
    MissileKick    = 1u << 2,
    BoostRoar      = 1u << 3,
    DriftSkidBuffet = 1u << 4,
    HitImpact      = 1u << 5,
    DynamicGLoad   = 1u << 6,
    BoostSustain   = 1u << 7
}
