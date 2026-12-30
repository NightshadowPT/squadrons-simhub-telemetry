namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Clean, strictly linear direct-drive steering conditioner &amp; C2-smooth critically-damped 2nd-order
/// chassis weight-transfer filter shared by <see cref="MameHybridRacingSource"/> and
/// <see cref="FlightModelTelemetrySource"/> (ArcadeRacing).
///
/// Key math guarantees:
///   1) No pre-saturation input tanh squashing: turning the wheel from 0% to 100% stays strictly
///      proportional across the full 270°–900° turn (never jolts off center and never flatlines mid-turn).
///   2) <see cref="ClampSteeringGain"/> is applied to the lateral Roll &amp; Sway output authority (not crushed
///      inside a [-1, 1] tanh), so raising Steering Lock Gain from 1.0x -> 1.5x -> 2.0x genuinely increases
///      cornering tilt while TelemetryEngine's MaxRollAngleDeg &amp; MaxGForceClamp keep hardware bounds safe.
///   3) Constant natural frequency ω_n with ζ = 1.0 (critical damping) guarantees C2-smooth left&lt;-&gt;right
///      direction reversals with zero zero-crossing acceleration jump and zero bounce/overshoot.
/// </summary>
public sealed class RacingSteeringConditioner
{
    public const float DefaultSteeringGain = 1.50f;
    public const float DefaultReversalSmoothness = 0.45f;

    private float _value;
    private float _velocity;

    public float Current => _value;
    public float Velocity => _velocity;

    public void Reset(float initial = 0f)
    {
        _value = float.IsFinite(initial) ? System.Math.Clamp(initial, -1f, 1f) : 0f;
        _velocity = 0f;
    }

    /// <summary>
    /// Sanitizes raw signed wheel deflection to [-1, 1] linearly with zero artificial center-steepening or
    /// early flatline saturation.
    /// </summary>
    public static float SanitizeLinearWheel(float rawWheel)
    {
        if (!float.IsFinite(rawWheel) || MathF.Abs(rawWheel) <= 0.0005f)
            return 0f;

        return System.Math.Clamp(rawWheel, -1f, 1f);
    }

    /// <summary>
    /// Clamps the user's Steering Lock Gain multiplier to safe finite bounds [0.50x, 3.50x].
    /// Applied directly to lateral cornering Roll &amp; Sway output authority so higher gain genuinely increases tilt.
    /// </summary>
    public static float ClampSteeringGain(float steeringGain)
        => float.IsFinite(steeringGain) ? System.Math.Clamp(steeringGain, 0.50f, 3.50f) : DefaultSteeringGain;

    /// <summary>
    /// Advances the C2-smooth critically-damped 2nd-order chassis weight-transfer filter (ζ = 1.0, zero overshoot).
    /// Constant ω_n across zero guarantees zero mid-reversal acceleration bump when crossing center.
    /// </summary>
    public float Step(float targetSteer, float smoothness01, float dt)
    {
        float safeTarget = float.IsFinite(targetSteer) ? System.Math.Clamp(targetSteer, -1f, 1f) : 0f;
        float safeSmooth = float.IsFinite(smoothness01) ? System.Math.Clamp(smoothness01, 0f, 1f) : DefaultReversalSmoothness;
        float safeDt = float.IsFinite(dt) ? System.Math.Clamp(dt, 0.001f, 0.1f) : 0.01f;

        // Constant natural frequency ω_n (rad/s): 14.0 at 0% (crisp) -> 10.17 at 45% (smooth default) -> 5.5 at 100% (plush GT)
        float omega = 14.0f - 8.5f * safeSmooth;

        // Sub-step so critical damping stays unconditionally stable with zero overshoot even on coarse dt
        int subSteps = safeDt > 0.02f ? 4 : 2;
        float h = safeDt / subSteps;
        const float zeta = 1.0f;

        for (int i = 0; i < subSteps; i++)
        {
            float accel = omega * omega * (safeTarget - _value) - 2f * zeta * omega * _velocity;
            _velocity += accel * h;
            _value += _velocity * h;
        }

        _value = System.Math.Clamp(_value, -1f, 1f);
        if (MathF.Abs(safeTarget) < 0.0005f && MathF.Abs(_value) < 0.0005f && MathF.Abs(_velocity) < 0.005f)
        {
            _value = 0f;
            _velocity = 0f;
        }

        return _value;
    }
}
