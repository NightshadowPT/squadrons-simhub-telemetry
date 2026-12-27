namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Pure WinMM joystick capability &amp; pedal-axis helpers shared between <c>WindowsInputReader</c>
/// and unit tests. Prevents unimplemented WinMM axes (such as Z or U on a 2-axis flight stick like
/// the MOZA AB9) and untouched centered HOTAS rotaries from reporting phantom 50%–100% throttle or
/// brake locks in Arcade Racing mode.
/// </summary>
public static class WinMmAxisCapabilities
{
    public const uint JoyCapsHasZ = 0x00000001;
    public const uint JoyCapsHasR = 0x00000002;
    public const uint JoyCapsHasU = 0x00000004;
    public const uint JoyCapsHasV = 0x00000008;

    /// <summary>
    /// Returns true if the specified WinMM axis slot (0=X, 1=Y, 2=Z, 3=R, 4=U, 5=V)
    /// is physically supported by the joystick according to <c>JOYCAPSW.wCaps</c>.
    /// When <paramref name="hasCaps"/> is false (driver did not return caps), falls back to true for valid slots 0..5.
    /// </summary>
    public static bool HasAxis(uint wCaps, bool hasCaps, int axisSlot)
    {
        if (axisSlot < 0 || axisSlot > 5)
            return false;

        if (!hasCaps || axisSlot <= 1)
            return true;

        return axisSlot switch
        {
            2 => (wCaps & JoyCapsHasZ) != 0,
            3 => (wCaps & JoyCapsHasR) != 0,
            4 => (wCaps & JoyCapsHasU) != 0,
            5 => (wCaps & JoyCapsHasV) != 0,
            _ => false
        };
    }

    /// <summary>
    /// Resolves a normalized [0, 1] pedal/throttle value from a signed [-1, +1] WinMM axis,
    /// returning 0.0 cleanly whenever the hardware does not expose that axis.
    /// </summary>
    public static float ResolveUnipolarAxis01(
        float signedAxisValue,
        bool axisPresent,
        bool invert)
    {
        if (!axisPresent || !float.IsFinite(signedAxisValue))
            return 0f;

        float raw = invert ? -signedAxisValue : signedAxisValue;
        return System.Math.Clamp((raw + 1f) * 0.5f, 0f, 1f);
    }

    /// <summary>
    /// Resolves a normalized [0, 1] brake pedal axis while guarding against untouched centered
    /// HOTAS rotaries/mini-sticks (resting dead-center at raw ~0.0 / WinMM 32767) that would
    /// otherwise lock Arcade Racing speed at 0 km/h with a permanent 50% brake.
    /// Once the physical axis moves away from its initial resting center by &gt; 0.08, it tracks
    /// continuously across the full [0.0, 1.0] range.
    /// </summary>
    public static float ResolveBrakeAxis01(
        float signedAxisValue,
        bool axisPresent,
        bool invert,
        ref bool brakeAxisHasMoved,
        ref float brakeAxisRestSample,
        ref bool brakeAxisInitialized)
    {
        if (!axisPresent || !float.IsFinite(signedAxisValue))
            return 0f;

        if (!brakeAxisInitialized)
        {
            brakeAxisInitialized = true;
            brakeAxisRestSample = signedAxisValue;
            // A real unpressed pedal rests near an endpoint (-1.0 or +1.0); a centered HOTAS rotary rests near 0.0.
            // If it starts unpressed at the released endpoint (raw == -1.0 after invert -> 0.0), mark moved immediately.
            float initialRaw = invert ? -signedAxisValue : signedAxisValue;
            if (initialRaw <= -0.80f)
                brakeAxisHasMoved = true;
        }
        else if (!brakeAxisHasMoved && MathF.Abs(signedAxisValue - brakeAxisRestSample) > 0.08f)
        {
            brakeAxisHasMoved = true;
        }

        if (!brakeAxisHasMoved && MathF.Abs(signedAxisValue) < 0.06f)
            return 0f;

        float raw = invert ? -signedAxisValue : signedAxisValue;
        return System.Math.Clamp((raw + 1f) * 0.5f, 0f, 1f);
    }
}
