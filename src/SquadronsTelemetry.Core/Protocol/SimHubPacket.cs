using System.Runtime.InteropServices;
using System.Text;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Protocol;

/// <summary>
/// Byte-exact SimHub 9.11.5+ External Sim Integration binary UDP packet matching StarWarsSquadrons.simdef.
/// Total size: 55-byte header + 505-byte standard fields + 8-byte custom fields = 568 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct SimHubTelemetryPacket
{
    public const int ExpectedByteLength = 568;

    // ── Header (55 bytes) ─────────────────────────────────────────────────────
    public uint GameSignature;
    public uint TelemetrySignature;
    public ushort LayoutMajorVersion;
    public ushort LayoutMinorVersion;
    public ulong EmitterInstanceId;
    public byte PacketId;
    public ulong PacketsCounter;
    public byte IsSessionRunning;
    public byte IsSessionPaused;
    public ulong SessionId;
    public byte IsReplay;
    public byte IsUserInControl;
    public byte IsAIInControl;
    public byte IsSpectator;
    public double SessionTimeSeconds;
    public uint PhysicsDiscontinuityCounter;

    // ── Standard Fields (505 bytes) ───────────────────────────────────────────
    public float YawDegrees;
    public float PitchDegrees;
    public float RollDegrees;

    public float YawRateDegreesPerSecond;
    public float PitchRateDegreesPerSecond;
    public float RollRateDegreesPerSecond;

    public float LocalSurgeMs2;
    public float LocalSwayMs2;
    public float LocalHeaveMs2;

    public float LocalVelocityForwardMps;
    public float LocalVelocityLateralMps;
    public float LocalVelocityUpMps;

    public double VehiclePositionNorth;
    public double VehiclePositionEast;
    public double VehiclePositionUp;

    public float SpeedKmh;
    public float GroundSpeedKmh;

    public fixed byte VehicleName[256];
    public fixed byte VehicleId[128];

    public float EngineRpm;
    public float EngineMaxRpm;
    public float Throttle;

    public fixed byte Gear[8];
    public int MaxGears;

    public byte AbsActive;

    public float SuspensionVelocityFrontLeftMps;
    public float SuspensionVelocityFrontRightMps;
    public float SuspensionVelocityRearLeftMps;
    public float SuspensionVelocityRearRightMps;

    // ── Custom Fields (8 bytes) ───────────────────────────────────────────────
    public byte BoostActive;
    public byte DriftActive;
    public byte WeaponsFiring;
    public float BoostLevel;
    public byte DataSourceMode;

    public static SimHubTelemetryPacket FromFrame(
        TelemetryFrame frame,
        SimHubOutputSettings settings,
        ulong emitterInstanceId,
        ulong sessionId,
        ulong packetCounter,
        double sessionTimeSeconds,
        uint discontinuityCounter)
    {
        bool motionOrTactileNonZero =
            MathF.Abs(Sanitize(frame.PitchDegrees)) > 0.05f ||
            MathF.Abs(Sanitize(frame.RollDegrees)) > 0.05f ||
            MathF.Abs(Sanitize(frame.LocalSurgeMs2)) > 0.05f ||
            MathF.Abs(Sanitize(frame.LocalSwayMs2)) > 0.05f ||
            MathF.Abs(Sanitize(frame.LocalHeaveMs2)) > 0.05f ||
            MathF.Abs(Sanitize(frame.PitchRateDegPerSec)) > 0.5f ||
            MathF.Abs(Sanitize(frame.RollRateDegPerSec)) > 0.5f ||
            MathF.Abs(Sanitize(frame.YawRateDegPerSec)) > 0.5f ||
            (frame.IsEmergencyParked && MathF.Abs(AngleMath.ShortestAngleDeltaDeg(Sanitize(frame.YawDegrees), 0f)) > 0.25f) ||
            Sanitize(frame.SuspVelFL) > 0.002f ||
            Sanitize(frame.SuspVelFR) > 0.002f ||
            Sanitize(frame.SuspVelRL) > 0.002f ||
            Sanitize(frame.SuspVelRR) > 0.002f ||
            Sanitize(frame.SimHubEngineRpm ?? frame.EngineRpm) > 10f;

        bool stillDecayingToNeutral =
            (frame.IsSessionPaused || !frame.IsSessionRunning) &&
            motionOrTactileNonZero;

        bool wireRunning = frame.IsSessionRunning || stillDecayingToNeutral;
        bool wirePaused = frame.IsSessionPaused && !stillDecayingToNeutral;

        var pkt = new SimHubTelemetryPacket
        {
            GameSignature = settings.GameSignature,
            TelemetrySignature = settings.TelemetrySignature,
            LayoutMajorVersion = settings.LayoutMajorVersion,
            LayoutMinorVersion = settings.LayoutMinorVersion,
            EmitterInstanceId = emitterInstanceId,
            PacketId = 0,
            PacketsCounter = packetCounter,
            IsSessionRunning = (byte)(wireRunning ? 1 : 0),
            IsSessionPaused = (byte)(wirePaused ? 1 : 0),
            SessionId = sessionId,
            IsReplay = 0,
            IsUserInControl = (byte)(wireRunning && !wirePaused ? 1 : 0),
            IsAIInControl = 0,
            IsSpectator = 0,
            SessionTimeSeconds = sessionTimeSeconds,
            PhysicsDiscontinuityCounter = discontinuityCounter,

            YawDegrees = Sanitize(frame.YawDegrees),
            PitchDegrees = Sanitize(frame.PitchDegrees),
            RollDegrees = Sanitize(frame.RollDegrees),

            YawRateDegreesPerSecond = Sanitize(frame.YawRateDegPerSec),
            PitchRateDegreesPerSecond = Sanitize(frame.PitchRateDegPerSec),
            RollRateDegreesPerSecond = Sanitize(frame.RollRateDegPerSec),

            LocalSurgeMs2 = Sanitize(frame.LocalSurgeMs2),
            LocalSwayMs2 = Sanitize(frame.LocalSwayMs2),
            LocalHeaveMs2 = Sanitize(frame.LocalHeaveMs2),

            LocalVelocityForwardMps = Sanitize(frame.LocalVelocityForwardMps),
            LocalVelocityLateralMps = Sanitize(frame.LocalVelocityLateralMps),
            LocalVelocityUpMps = Sanitize(frame.LocalVelocityUpMps),

            VehiclePositionNorth = SanitizeDouble(frame.PositionNorth),
            VehiclePositionEast = SanitizeDouble(frame.PositionEast),
            VehiclePositionUp = SanitizeDouble(frame.PositionUp),

            SpeedKmh = Sanitize(frame.SpeedKmh),
            GroundSpeedKmh = frame.Genre.IsGroundVehicle() ? Sanitize(frame.SimHubGroundSpeedKmh ?? frame.SpeedKmh) : 0f,

            EngineRpm = Sanitize(frame.SimHubEngineRpm ?? frame.EngineRpm),
            EngineMaxRpm = Sanitize(frame.EngineMaxRpm <= 0f ? 10000f : frame.EngineMaxRpm),
            Throttle = System.Math.Clamp(Sanitize(frame.Throttle), 0f, 1f),
            MaxGears = 2,

            AbsActive = (byte)(frame.AbsPulse ? 1 : 0),

            SuspensionVelocityFrontLeftMps = Sanitize(frame.SuspVelFL),
            SuspensionVelocityFrontRightMps = Sanitize(frame.SuspVelFR),
            SuspensionVelocityRearLeftMps = Sanitize(frame.SuspVelRL),
            SuspensionVelocityRearRightMps = Sanitize(frame.SuspVelRR),

            BoostActive = (byte)(frame.BoostActive ? 1 : 0),
            DriftActive = (byte)(frame.DriftActive ? 1 : 0),
            WeaponsFiring = (byte)(frame.WeaponsFiring ? 1 : 0),
            BoostLevel = System.Math.Clamp(Sanitize(frame.BoostLevel), 0f, 1f),
            DataSourceMode = (byte)frame.SourceMode
        };

        WriteUtf8Z(pkt.VehicleName, 256, frame.VehicleName);
        WriteUtf8Z(pkt.VehicleId, 128, frame.VehicleId);
        WriteUtf8Z(pkt.Gear, 8, string.IsNullOrEmpty(frame.Gear) ? "1" : frame.Gear);

        return pkt;
    }

    public byte[] ToBytes()
    {
        int size = sizeof(SimHubTelemetryPacket);
        byte[] buffer = new byte[size];
        fixed (byte* dst = buffer)
        {
            Buffer.MemoryCopy(
                System.Runtime.CompilerServices.Unsafe.AsPointer(ref this),
                dst,
                size,
                size);
        }
        return buffer;
    }

    public static SimHubTelemetryPacket FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < sizeof(SimHubTelemetryPacket))
            throw new ArgumentException($"Expected at least {sizeof(SimHubTelemetryPacket)} bytes, got {bytes.Length}.");

        SimHubTelemetryPacket pkt = default;
        fixed (byte* src = bytes)
        {
            Buffer.MemoryCopy(
                src,
                &pkt,
                sizeof(SimHubTelemetryPacket),
                sizeof(SimHubTelemetryPacket));
        }
        return pkt;
    }

    public static string ReadUtf8Z(byte* src, int capacity)
    {
        int len = 0;
        while (len < capacity && src[len] != 0)
            len++;
        return Encoding.UTF8.GetString(src, len);
    }

    private static void WriteUtf8Z(byte* dst, int capacity, string? text)
    {
        for (int i = 0; i < capacity; i++)
            dst[i] = 0;

        if (string.IsNullOrEmpty(text) || capacity <= 1)
            return;

        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        int count = System.Math.Min(utf8.Length, capacity - 1);
        for (int i = 0; i < count; i++)
            dst[i] = utf8[i];
        dst[count] = 0;
    }

    private static float Sanitize(float v) => float.IsFinite(v) ? v : 0f;
    private static double SanitizeDouble(double v) => double.IsFinite(v) ? v : 0.0;
}
