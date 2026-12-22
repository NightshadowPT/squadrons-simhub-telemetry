using System.Numerics;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Math;

/// <summary>
/// Derives full 6DOF motion telemetry (Euler angles, continuous angular rates, world & local velocities,
/// and local Surge/Sway/Heave linear accelerations) from successive 4x4 starfighter world transform matrices.
/// Includes teleport/menu-transition spike rejection so motion platforms never kick unexpectedly.
/// </summary>
public sealed class TransformKinematics
{
    private bool _hasPrevious;
    private Vector3 _prevPos;
    private Vector3 _prevLocalVel;
    private Quaternion _prevQuat = Quaternion.Identity;
    private float _stationarySeconds;

    public void Reset()
    {
        _hasPrevious = false;
        _prevPos = Vector3.Zero;
        _prevLocalVel = Vector3.Zero;
        _prevQuat = Quaternion.Identity;
        _stationarySeconds = 0f;
    }

    /// <summary>
    /// Converts 16 raw floats read from Frostbite / DirectX (translation in row 4: f[12..14]) into a standardized Matrix4x4.
    /// </summary>
    public static Matrix4x4 FromFrostbiteFloats(ReadOnlySpan<float> f, bool swapXZAxes)
    {
        if (f.Length < 16)
            return Matrix4x4.Identity;

        if (swapXZAxes)
        {
            return new Matrix4x4(
                f[2],  f[1],  f[0],  0f,
                f[6],  f[5],  f[4],  0f,
                f[10], f[9],  f[8],  0f,
                f[14], f[13], f[12], 1f);
        }

        return new Matrix4x4(
            f[0],  f[1],  f[2],  0f,
            f[4],  f[5],  f[6],  0f,
            f[8],  f[9],  f[10], 0f,
            f[12], f[13], f[14], 1f);
    }

    /// <summary>
    /// Converts 16 raw floats read from Ogre3D (Rebel Galaxy Outlaw) where translation lives in column 4
    /// (f[3]=Tx, f[7]=Ty, f[11]=Tz) and bottom row is [0, 0, 0, 1], into a standardized row-vector Matrix4x4.
    /// </summary>
    public static Matrix4x4 FromColumnTranslationFloats(ReadOnlySpan<float> f)
    {
        if (f.Length < 16)
            return Matrix4x4.Identity;

        return new Matrix4x4(
            f[0], f[4], f[8],  0f,
            f[1], f[5], f[9],  0f,
            f[2], f[6], f[10], 0f,
            f[3], f[7], f[11], 1f);
    }

    /// <summary>
    /// Detects whether 16 raw floats represent a Frostbite/DirectX row-translation matrix
    /// or an Ogre3D column-translation matrix.
    /// </summary>
    public static TransformMatrixLayout DetectLayout(ReadOnlySpan<float> f)
    {
        if (f.Length < 16)
            return TransformMatrixLayout.RowTranslation4x4;

        bool bottomZero = MathF.Abs(f[12]) < 1e-4f && MathF.Abs(f[13]) < 1e-4f && MathF.Abs(f[14]) < 1e-4f && MathF.Abs(f[15] - 1f) < 1e-3f;
        bool colHasPos = MathF.Abs(f[3]) > 1e-3f || MathF.Abs(f[7]) > 1e-3f || MathF.Abs(f[11]) > 1e-3f;
        if (bottomZero && colHasPos)
            return TransformMatrixLayout.ColumnTranslation4x4;

        return TransformMatrixLayout.RowTranslation4x4;
    }

    public static Matrix4x4 FromRawFloats(ReadOnlySpan<float> f, TransformMatrixLayout layout, bool swapXZAxes)
    {
        TransformMatrixLayout resolved = layout == TransformMatrixLayout.Auto ? DetectLayout(f) : layout;
        return resolved == TransformMatrixLayout.ColumnTranslation4x4
            ? FromColumnTranslationFloats(f)
            : FromFrostbiteFloats(f, swapXZAxes);
    }

    /// <summary>
    /// Computes absolute Pearson correlation |r| in [0, 1] between two equal-length series
    /// (e.g., player HOTAS/Mouse pitch rate vs. candidate matrix pitch rate). Returns 0 if either series is flat.
    /// </summary>
    public static float ComputeAbsCorrelation(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = System.Math.Min(a.Length, b.Length);
        if (n < 6)
            return 0f;

        double sumA = 0, sumB = 0;
        for (int i = 0; i < n; i++)
        {
            sumA += a[i];
            sumB += b[i];
        }
        double meanA = sumA / n;
        double meanB = sumB / n;

        double num = 0, denA = 0, denB = 0;
        for (int i = 0; i < n; i++)
        {
            double da = a[i] - meanA;
            double db = b[i] - meanB;
            num += da * db;
            denA += da * da;
            denB += db * db;
        }

        if (denA < 1e-6 || denB < 1e-6)
            return 0f;

        double r = System.Math.Abs(num / System.Math.Sqrt(denA * denB));
        return float.IsFinite((float)r) ? (float)System.Math.Clamp(r, 0.0, 1.0) : 0f;
    }

    public TelemetryFrame Compute(
        in Matrix4x4 transform,
        float dt,
        PointerChainProfile profile,
        float spikeThresholdMeters)
    {
        dt = System.Math.Clamp(dt, 0.001f, 0.25f);

        var worldPos = new Vector3(transform.M41, transform.M42, transform.M43);

        // Pure rotation block
        var rot = new Matrix4x4(
            transform.M11, transform.M12, transform.M13, 0f,
            transform.M21, transform.M22, transform.M23, 0f,
            transform.M31, transform.M32, transform.M33, 0f,
            0f,            0f,            0f,            1f);

        Quaternion quat = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(rot));
        var (pitchDeg, yawDeg, rollDeg) = AngleMath.ExtractSimHubEulerDegrees(quat);

        if (profile.InvertPitch) pitchDeg = -pitchDeg;
        if (profile.InvertRoll) rollDeg = -rollDeg;
        if (profile.InvertYaw) yawDeg = AngleMath.Wrap360(-yawDeg);

        if (!_hasPrevious)
        {
            _hasPrevious = true;
            _prevPos = worldPos;
            _prevLocalVel = Vector3.Zero;
            _prevQuat = quat;
            _stationarySeconds = 0f;

            return new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MemoryReader,
                IsSessionRunning = true,
                IsDataValid = true,
                StatusMessage = "Memory locked (initializing)",
                PitchDegrees = pitchDeg,
                YawDegrees = yawDeg,
                RollDegrees = rollDeg,
                PositionNorth = worldPos.Z,
                PositionEast = worldPos.X,
                PositionUp = worldPos.Y,
                DiscontinuityTriggered = true
            };
        }

        Vector3 posDelta = worldPos - _prevPos;
        float jumpDist = posDelta.Length();
        // Gimbal-lock-free 3D angular delta via quaternion dot product (immune to ±90° vertical loop Euler roll flips!)
        float dot = System.Math.Clamp(MathF.Abs(Quaternion.Dot(quat, _prevQuat)), 0f, 1f);
        float rotJumpDeg = 2.0f * MathF.Acos(dot) * AngleMath.RadToDeg;
        float maxAllowedRotJumpDeg = 45.0f + 260.0f * dt;
        float safeSpikeThresh = float.IsFinite(spikeThresholdMeters) ? System.Math.Clamp(spikeThresholdMeters, 5f, 200f) : 35f;
        bool isSpike = jumpDist > safeSpikeThresh || rotJumpDeg > maxAllowedRotJumpDeg;

        if (jumpDist < 1e-5f && rotJumpDeg < 1e-3f)
            _stationarySeconds += dt;
        else
            _stationarySeconds = 0f;

        bool isPaused = _stationarySeconds >= 0.90f; // FPS-independent 0.90 s identical transform -> menu / paused

        Vector3 worldVel = isSpike ? Vector3.Zero : posDelta / dt;

        // Transform world velocity into ship-local coordinates (+Z forward, +X right, +Y up)
        bool invertOk = Matrix4x4.Invert(rot, out Matrix4x4 rotInv);
        Vector3 localVel = invertOk ? Vector3.TransformNormal(worldVel, rotInv) : Vector3.Zero;
        if (!invertOk)
            isSpike = true;

        Vector3 localAccel = isSpike || isPaused
            ? Vector3.Zero
            : (localVel - _prevLocalVel) / dt;

        // Gimbal-lock-free body-frame angular velocity from relative quaternion dq = conj(_prevQuat) * quat
        // (completely immune to ±90 deg vertical-loop Euler roll/yaw 180 deg flips!).
        float pitchRate = 0f;
        float yawRate = 0f;
        float rollRate = 0f;
        if (!isSpike && !isPaused)
        {
            Quaternion dq = Quaternion.Normalize(Quaternion.Conjugate(_prevQuat) * quat);
            if (dq.W < 0f)
                dq = new Quaternion(-dq.X, -dq.Y, -dq.Z, -dq.W);

            float halfAngle = MathF.Acos(System.Math.Clamp(dq.W, 0f, 1f));
            float sinHalf = MathF.Sin(halfAngle);
            float scale = (sinHalf > 1e-5f ? (2.0f * halfAngle / sinHalf) : 2.0f) * AngleMath.RadToDeg / dt;

            pitchRate = dq.X * scale;
            yawRate = dq.Y * scale;
            rollRate = -dq.Z * scale;

            if (profile.InvertPitch) pitchRate = -pitchRate;
            if (profile.InvertRoll) rollRate = -rollRate;
            if (profile.InvertYaw) yawRate = -yawRate;
        }

        _prevPos = worldPos;
        _prevLocalVel = isSpike ? Vector3.Zero : localVel;
        _prevQuat = quat;

        float speedMps = localVel.Length();
        float speedKmh = speedMps * 3.6f;

        // Heuristic boost detection when memory reader only sees kinematics (high forward speed + surge)
        bool inferredBoost = speedKmh > 220f || localAccel.Z > 18f;
        float throttleEstimate = System.Math.Clamp(speedKmh / 240f, 0f, 1f);

        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.MemoryReader,
            IsSessionRunning = true,
            IsSessionPaused = isPaused,
            IsDataValid = true,
            StatusMessage = isPaused ? "Game paused / hangar" : "Live memory telemetry",
            YawDegrees = yawDeg,
            PitchDegrees = pitchDeg,
            RollDegrees = rollDeg,
            YawRateDegPerSec = yawRate,
            PitchRateDegPerSec = pitchRate,
            RollRateDegPerSec = rollRate,
            LocalSurgeMs2 = localAccel.Z,
            LocalSwayMs2 = localAccel.X,
            LocalHeaveMs2 = localAccel.Y,
            LocalVelocityForwardMps = localVel.Z,
            LocalVelocityLateralMps = localVel.X,
            LocalVelocityUpMps = localVel.Y,
            PositionNorth = worldPos.Z,
            PositionEast = worldPos.X,
            PositionUp = worldPos.Y,
            SpeedKmh = speedKmh,
            Throttle = throttleEstimate,
            BoostActive = inferredBoost,
            BoostLevel = inferredBoost ? 1f : 0f,
            EngineRpm = 1500f + throttleEstimate * 6500f + (inferredBoost ? 2000f : 0f),
            EngineMaxRpm = 10000f,
            Gear = inferredBoost ? "2" : "1",
            DiscontinuityTriggered = isSpike
        };
    }
}
