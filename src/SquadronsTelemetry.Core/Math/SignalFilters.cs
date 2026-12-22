using System.Numerics;

namespace SquadronsTelemetry.Core.Math;

/// <summary>
/// First-order exponential low-pass filter parameterized by cutoff frequency (Hz).
/// </summary>
public sealed class LowPassFilter
{
    private float _value;
    private bool _initialized;

    public float Value => _value;

    public void Reset(float initial = 0f)
    {
        _value = float.IsFinite(initial) ? initial : 0f;
        _initialized = false;
    }

    /// <summary>
    /// Resets the filter value while keeping it initialized so the very next Update()
    /// filters smoothly from <paramref name="value"/> instead of bypassing the LPF for 1 frame.
    /// </summary>
    public void ResetInitialized(float value = 0f)
    {
        _value = float.IsFinite(value) ? value : 0f;
        _initialized = true;
    }

    public float Update(float input, float dt, float cutoffHz)
    {
        if (!float.IsFinite(input) || !float.IsFinite(dt) || !float.IsFinite(cutoffHz))
            return _value;

        if (!_initialized || cutoffHz <= 0f || dt <= 0f)
        {
            _value = input;
            _initialized = true;
            return _value;
        }

        float rc = 1.0f / (2.0f * MathF.PI * cutoffHz);
        float alpha = dt / (rc + dt);
        alpha = System.Math.Clamp(alpha, 0f, 1f);
        _value += alpha * (input - _value);
        return _value;
    }
}

/// <summary>
/// First-order high-pass washout filter for returning continuous angles/cues gradually back to center.
/// </summary>
public sealed class WashoutFilter
{
    private float _prevInput;
    private float _prevOutput;
    private bool _initialized;

    public void Reset()
    {
        _prevInput = 0f;
        _prevOutput = 0f;
        _initialized = false;
    }

    /// <summary>
    /// Re-anchors the washout baseline to <paramref name="inputValue"/> with zero output
    /// so an attitude discontinuity does not inject a 99% high-pass step kick.
    /// </summary>
    public void ResetTo(float inputValue)
    {
        _prevInput = float.IsFinite(inputValue) ? inputValue : 0f;
        _prevOutput = 0f;
        _initialized = true;
    }

    public float Update(float input, float dt, float cutoffHz)
    {
        if (!float.IsFinite(input) || !float.IsFinite(dt) || !float.IsFinite(cutoffHz))
            return _prevOutput;

        if (cutoffHz <= 0.0001f || dt <= 0f)
            return input;

        if (!_initialized)
        {
            _prevInput = input;
            _prevOutput = 0f;
            _initialized = true;
            return 0f;
        }

        float rc = 1.0f / (2.0f * MathF.PI * cutoffHz);
        float alpha = rc / (rc + dt);
        float output = alpha * (_prevOutput + input - _prevInput);
        _prevInput = input;
        _prevOutput = output;
        return output;
    }
}

/// <summary>
/// Hard slew-rate limiter guaranteeing an output channel can never change faster than maxUnitsPerSecond,
/// eliminating instantaneous kicks or violent motion spikes from memory glitches, wrap-arounds, or UI jumps.
/// </summary>
public sealed class SlewRateLimiter
{
    private float _value;
    private bool _initialized;

    public float Value => _value;
    public bool WasClamped { get; private set; }

    public void Reset(float initial = 0f)
    {
        _value = float.IsFinite(initial) ? initial : 0f;
        _initialized = true;
        WasClamped = false;
    }

    public float Update(float target, float dt, float maxUnitsPerSecond)
    {
        if (!float.IsFinite(target) || !float.IsFinite(dt) || !float.IsFinite(maxUnitsPerSecond))
        {
            WasClamped = true;
            return _value;
        }

        if (!_initialized)
        {
            _value = 0f; // Always start smoothly from neutral 0.0 to avoid startup kicks
            _initialized = true;
        }

        if (maxUnitsPerSecond <= 0f || dt <= 0f)
        {
            WasClamped = false;
            _value = target;
            return _value;
        }

        float maxStep = maxUnitsPerSecond * dt;
        float delta = target - _value;
        if (MathF.Abs(delta) > maxStep)
        {
            _value += MathF.CopySign(maxStep, delta);
            WasClamped = true;
        }
        else
        {
            _value = target;
            WasClamped = false;
        }

        return _value;
    }

    /// <summary>
    /// Smooth asymptotic soft-knee clamp using tanh: linear near 0, smoothly approaches +/-maxAbs without hard clipping shock.
    /// </summary>
    public static float SoftClamp(float value, float maxAbs, out bool engaged)
    {
        if (!float.IsFinite(value) || !float.IsFinite(maxAbs) || maxAbs <= 0.001f)
        {
            engaged = true;
            return 0f;
        }

        engaged = MathF.Abs(value) > maxAbs * 0.85f;
        return maxAbs * MathF.Tanh(value / maxAbs);
    }

    /// <summary>
    /// Piecewise C1-continuous soft-knee limiter: strictly 1:1 linear up to <paramref name="kneeFraction"/> * maxAbs,
    /// then asymptotically rolls off via tanh toward +/-maxAbs (zero distortion in normal operating range, zero flat-top clipping).
    /// </summary>
    public static float SoftKneeClamp(float value, float maxAbs, float kneeFraction = 0.75f)
    {
        if (!float.IsFinite(value) || !float.IsFinite(maxAbs) || maxAbs <= 0.001f)
            return 0f;

        float safeKneeFrac = float.IsFinite(kneeFraction) ? System.Math.Clamp(kneeFraction, 0.10f, 0.95f) : 0.75f;
        float abs = MathF.Abs(value);
        float knee = maxAbs * safeKneeFrac;
        if (abs <= knee)
            return value;

        float headroom = System.Math.Max(1e-6f, maxAbs - knee);
        float shaped = System.Math.Min(maxAbs, knee + headroom * MathF.Tanh((abs - knee) / headroom));
        return MathF.CopySign(shaped, value);
    }
}

public static class AngleMath
{
    public const float RadToDeg = 180.0f / MathF.PI;
    public const float DegToRad = MathF.PI / 180.0f;

    /// <summary>
    /// Computes shortest signed angular difference (target - previous) in degrees within [-180, 180].
    /// Prevents derivative spikes when crossing +/-180 or 0/360 wrap boundaries.
    /// </summary>
    public static float ShortestAngleDeltaDeg(float currentDeg, float previousDeg)
    {
        if (!float.IsFinite(currentDeg) || !float.IsFinite(previousDeg))
            return 0f;
        float delta = (currentDeg - previousDeg) % 360f;
        if (delta > 180f) delta -= 360f;
        else if (delta < -180f) delta += 360f;
        return delta;
    }

    public static float Wrap360(float deg)
    {
        if (!float.IsFinite(deg))
            return 0f;
        float res = deg % 360f;
        if (res < 0f) res += 360f;
        return res >= 360f ? 0f : res;
    }

    public static float Wrap180(float deg)
    {
        float res = (deg + 180f) % 360f;
        if (res < 0f) res += 360f;
        return res - 180f;
    }

    /// <summary>
    /// Extracts Pitch, Yaw, Roll (in degrees, SimHub convention) from a unit quaternion.
    /// Convention: Pitch +nose down, Roll +bank right, Yaw +clockwise from North (0..360).
    /// </summary>
    public static (float PitchDeg, float YawDeg, float RollDeg) ExtractSimHubEulerDegrees(Quaternion q)
    {
        if (q.LengthSquared() < 1e-8f)
            return (0f, 0f, 0f);

        q = Quaternion.Normalize(q);

        // Y-up, +Z forward, +X right basis:
        // Yaw (around Y), Pitch (around X), Roll (around Z)
        float sinp = 2.0f * (q.W * q.X - q.Y * q.Z);
        float pitchRad = MathF.Abs(sinp) >= 1.0f
            ? MathF.CopySign(MathF.PI / 2.0f, sinp)
            : MathF.Asin(sinp);

        float sinyCosp = 2.0f * (q.W * q.Y + q.Z * q.X);
        float cosyCosp = 1.0f - 2.0f * (q.X * q.X + q.Y * q.Y);
        float yawRad = MathF.Atan2(sinyCosp, cosyCosp);

        float sinrCosp = 2.0f * (q.W * q.Z + q.X * q.Y);
        float cosrCosp = 1.0f - 2.0f * (q.X * q.X + q.Z * q.Z);
        float rollRad = MathF.Atan2(sinrCosp, cosrCosp);

        float pitchDeg = pitchRad * RadToDeg;
        float yawDeg = Wrap360(yawRad * RadToDeg);
        float rollDeg = Wrap180(-rollRad * RadToDeg);

        return (pitchDeg, yawDeg, rollDeg);
    }

    /// <summary>
    /// Validates whether the upper-left 3x3 rotation block of a 4x4 matrix is approximately orthonormal.
    /// Useful both for live memory integrity checking and for the 4x4 Transform Matrix Scanner.
    /// </summary>
    public static bool IsValidTransformMatrix(in Matrix4x4 m, float tolerance = 0.08f)
    {
        if (!IsFinite(m))
            return false;

        var r0 = new Vector3(m.M11, m.M12, m.M13);
        var r1 = new Vector3(m.M21, m.M22, m.M23);
        var r2 = new Vector3(m.M31, m.M32, m.M33);

        float l0 = r0.Length();
        float l1 = r1.Length();
        float l2 = r2.Length();

        if (MathF.Abs(l0 - 1f) > tolerance || MathF.Abs(l1 - 1f) > tolerance || MathF.Abs(l2 - 1f) > tolerance)
            return false;

        if (MathF.Abs(Vector3.Dot(r0, r1)) > tolerance ||
            MathF.Abs(Vector3.Dot(r0, r2)) > tolerance ||
            MathF.Abs(Vector3.Dot(r1, r2)) > tolerance)
            return false;

        // Sanity bound on world coordinates (avoid garbage floats)
        if (MathF.Abs(m.M41) > 1e7f || MathF.Abs(m.M42) > 1e7f || MathF.Abs(m.M43) > 1e7f)
            return false;

        return true;
    }

    private static bool IsFinite(in Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
        float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
        float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
        float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);
}
