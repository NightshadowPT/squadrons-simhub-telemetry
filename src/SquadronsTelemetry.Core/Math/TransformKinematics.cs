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
    private float _prevPitchDeg;
    private float _prevYawDeg;
    private float _prevRollDeg;
    private int _stationaryFrames;

    public void Reset()
    {
        _hasPrevious = false;
        _prevPos = Vector3.Zero;
        _prevLocalVel = Vector3.Zero;
        _prevPitchDeg = 0f;
        _prevYawDeg = 0f;
        _prevRollDeg = 0f;
        _stationaryFrames = 0;
    }

    /// <summary>
    /// Converts 16 raw floats read from Star Wars: Squadrons (Frostbite engine) into a standardized Matrix4x4.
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

        Quaternion quat = Quaternion.CreateFromRotationMatrix(rot);
        var (pitchDeg, yawDeg, rollDeg) = AngleMath.ExtractSimHubEulerDegrees(quat);

        if (profile.InvertPitch) pitchDeg = -pitchDeg;
        if (profile.InvertRoll) rollDeg = -rollDeg;
        if (profile.InvertYaw) yawDeg = AngleMath.Wrap360(-yawDeg);

        if (!_hasPrevious)
        {
            _hasPrevious = true;
            _prevPos = worldPos;
            _prevLocalVel = Vector3.Zero;
            _prevPitchDeg = pitchDeg;
            _prevYawDeg = yawDeg;
            _prevRollDeg = rollDeg;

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
        bool isSpike = jumpDist > spikeThresholdMeters;

        if (jumpDist < 1e-5f)
            _stationaryFrames++;
        else
            _stationaryFrames = 0;

        bool isPaused = _stationaryFrames > 90; // ~0.9s identical transform -> menu / paused

        Vector3 worldVel = isSpike ? Vector3.Zero : posDelta / dt;

        // Transform world velocity into ship-local coordinates (+Z forward, +X right, +Y up)
        Matrix4x4.Invert(rot, out Matrix4x4 rotInv);
        Vector3 localVel = Vector3.TransformNormal(worldVel, rotInv);

        Vector3 localAccel = isSpike || isPaused
            ? Vector3.Zero
            : (localVel - _prevLocalVel) / dt;

        float pitchRate = isSpike ? 0f : AngleMath.ShortestAngleDeltaDeg(pitchDeg, _prevPitchDeg) / dt;
        float yawRate = isSpike ? 0f : AngleMath.ShortestAngleDeltaDeg(yawDeg, _prevYawDeg) / dt;
        float rollRate = isSpike ? 0f : AngleMath.ShortestAngleDeltaDeg(rollDeg, _prevRollDeg) / dt;

        _prevPos = worldPos;
        _prevLocalVel = isSpike ? Vector3.Zero : localVel;
        _prevPitchDeg = pitchDeg;
        _prevYawDeg = yawDeg;
        _prevRollDeg = rollDeg;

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
