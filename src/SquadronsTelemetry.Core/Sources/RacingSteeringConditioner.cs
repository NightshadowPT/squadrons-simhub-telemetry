namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Smooth C∞ direct-drive steering curve &amp; critically-damped 2nd-order chassis weight-transfer filter
/// shared by <see cref="MameHybridRacingSource"/> and <see cref="FlightModelTelemetrySource"/> (ArcadeRacing).
///
/// Solves two classic motion-rig steering issues:
///   1) Subtle roll on 270° arcade turns (especially on 540°–900° direct-drive bases):
///      scales raw steering via <c>tanh(1.25 * raw * gain)</c> with a finite, gentle slope through center
///      (eliminating the infinite-slope zero-crossing snap of <c>Pow(|x|, 0.58)</c>).
///   2) Abrupt left-to-right direction reversals:
///      filters steering through a critically-damped 2nd-order spring-damper (ζ = 1.0, zero overshoot)
///      with an extra reversal weight-transfer cushion so rapid counter-steering flows like real suspension.
/// </summary>
public sealed class RacingSteeringConditioner
{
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
    /// Smooth C∞ steering curve with strictly finite slope at center (<c>x = 0</c>) and progressive
    /// authority for 270° arcade turns or wider 540°–900° direct-drive wheel bases.
    /// </summary>
    public static float ApplySteeringCurve(float rawWheel, float steeringGain)
    {
        if (!float.IsFinite(rawWheel) || MathF.Abs(rawWheel) <= 0.0005f)
            return 0f;

        float safeRaw = System.Math.Clamp(rawWheel, -1f, 1f);
        float safeGain = float.IsFinite(steeringGain) ? System.Math.Clamp(steeringGain, 0.50f, 3.50f) : 1.65f;
        return System.Math.Clamp(MathF.Tanh(1.25f * safeRaw * safeGain), -1f, 1f);
    }

    /// <summary>
    /// Advances the critically-damped 2nd-order chassis weight-transfer filter (ζ = 1.0, zero overshoot).
    /// Applies a smooth reversal cushion when flipping direction across center so direction changes never snap.
    /// </summary>
    public float Step(float targetSteer, float smoothness01, float dt)
    {
        float safeTarget = float.IsFinite(targetSteer) ? System.Math.Clamp(targetSteer, -1f, 1f) : 0f;
        float safeSmooth = float.IsFinite(smoothness01) ? System.Math.Clamp(smoothness01, 0f, 1f) : 0.45f;
        float safeDt = float.IsFinite(dt) ? System.Math.Clamp(dt, 0.001f, 0.1f) : 0.01f;

        // Natural frequency ω_n (rad/s): 18.0 at 0% (crisp arcade) -> 13.05 at 45% (default) -> 7.0 at 100% (plush GT)
        float omega = 18.0f - 11.0f * safeSmooth;

        // Direction-change cushion: when reversing across center or opposing current lateral velocity,
        // soften ω_n slightly so weight transfers smoothly from left to right with zero snap.
        bool isReversing =
            (safeTarget * _value < -0.002f) ||
            ((safeTarget - _value) * _velocity < -0.01f);
        if (isReversing)
            omega *= 0.78f;

        // Sub-step if dt is large so critical damping stays unconditionally stable with zero overshoot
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
