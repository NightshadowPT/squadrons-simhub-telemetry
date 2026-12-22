using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Universal local UDP JSON telemetry receiver (default 127.0.0.1:20791) for game-side mod hooks:
/// - Ace Combat 7 UE4SS hook (hooks/unreal/ac7_telemetry_hook.lua)
/// - Ace Combat 8 UE5 UE4SS hook (hooks/unreal/ac8_telemetry_hook.lua)
/// - Wing Commander Saga / FreeSpace 2 Open scripting hook (hooks/wingcommander/wc_telemetry-sct.tbm)
/// - Any custom game/mod script outputting lightweight JSON over UDP
/// </summary>
public sealed class ExternalHookUdpSource : ITelemetrySource
{
    private const double TimeoutSeconds = 2.0;

    private readonly Func<HookSettings> _getHookSettings;
    private readonly Func<GameProfile> _getGameProfile;
    private readonly object _sync = new();

    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Thread? _rxThread;

    private TelemetryFrame _latest = new();
    private DateTime _lastPacketUtc = DateTime.MinValue;
    private bool _hasPreviousVel;
    private float _prevVx, _prevVy, _prevVz;
    private float _prevPitch, _prevRoll, _prevYaw;
    private DateTime _prevPacketUtc;
    private string _lastGameName = string.Empty;
    private string _lastVehicleName = string.Empty;
    private string _lastRawPayload = string.Empty;
    private long _packetsReceived;
    private long _parseErrorCount;
    private readonly Queue<DateTime> _packetTimestamps = new();

    public ExternalHookUdpSource(
        Func<HookSettings> getHookSettings,
        Func<GameProfile> getGameProfile)
    {
        _getHookSettings = getHookSettings;
        _getGameProfile = getGameProfile;
    }

    public TelemetrySourceMode Mode => TelemetrySourceMode.ExternalHookUdp;
    public string DisplayName => "External Game Hook UDP (AC7 / AC8 / WC Saga / Custom)";

    public bool IsHookConnected
    {
        get
        {
            lock (_sync)
            {
                return _lastPacketUtc != DateTime.MinValue &&
                       (DateTime.UtcNow - _lastPacketUtc).TotalSeconds < TimeoutSeconds;
            }
        }
    }

    public string LastGameName
    {
        get
        {
            lock (_sync)
            {
                return _lastGameName;
            }
        }
    }

    public string LastVehicleName
    {
        get
        {
            lock (_sync)
            {
                return _lastVehicleName;
            }
        }
    }

    public double LastPacketAgeSeconds
    {
        get
        {
            lock (_sync)
            {
                if (_lastPacketUtc == DateTime.MinValue)
                    return double.PositiveInfinity;
                return System.Math.Max(0.0, (DateTime.UtcNow - _lastPacketUtc).TotalSeconds);
            }
        }
    }

    public double PacketRateHz
    {
        get
        {
            lock (_sync)
            {
                if (_lastPacketUtc == DateTime.MinValue)
                    return 0.0;

                DateTime now = DateTime.UtcNow;
                if ((now - _lastPacketUtc).TotalSeconds >= TimeoutSeconds)
                {
                    _packetTimestamps.Clear();
                    return 0.0;
                }

                PrunePacketTimestampsLocked(now);
                return _packetTimestamps.Count;
            }
        }
    }

    public string LastRawPayload
    {
        get
        {
            lock (_sync)
            {
                return _lastRawPayload;
            }
        }
    }

    public long PacketsReceived
    {
        get
        {
            lock (_sync)
            {
                return _packetsReceived;
            }
        }
    }

    public long ParseErrorCount
    {
        get
        {
            lock (_sync)
            {
                return _parseErrorCount;
            }
        }
    }

    public void Start()
    {
        Stop();
        int port = System.Math.Clamp(_getHookSettings().ExternalUdpPort, 1024, 65535);
        _cts = new CancellationTokenSource();
        lock (_sync)
        {
            _hasPreviousVel = false;
            _packetTimestamps.Clear();
        }

        try
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
            _udp.Client.ReceiveTimeout = 500;
            _rxThread = new Thread(() => ReceiveLoop(_cts.Token))
            {
                Name = "ExternalHookUdpReceiver",
                IsBackground = true
            };
            _rxThread.Start();
        }
        catch
        {
            // Port busy
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Close(); } catch { }
        _rxThread?.Join(500);
        _cts?.Dispose();
        _cts = null;
        _udp?.Dispose();
        _udp = null;
        _rxThread = null;

        lock (_sync)
        {
            _hasPreviousVel = false;
            _lastPacketUtc = DateTime.MinValue;
            _lastRawPayload = string.Empty;
            _packetsReceived = 0;
            _parseErrorCount = 0;
            _packetTimestamps.Clear();
        }
    }

    /// <summary>
    /// Rotates a world-space vector (+East = vx, +Up = vy, +North = vz) into the aircraft's local body frame
    /// (+Surge forward, +Sway right, +Heave up) using SimHub's Euler convention:
    /// Yaw +clockwise from North (0° = North, 90° = East), Pitch +nose down, Roll +bank right.
    /// </summary>
    public static (float Surge, float Sway, float Heave) RotateWorldToLocal(
        float worldEast, float worldUp, float worldNorth,
        float pitchDeg, float rollDeg, float yawDeg)
    {
        worldEast = SanitizeFinite(worldEast, 0f);
        worldUp = SanitizeFinite(worldUp, 0f);
        worldNorth = SanitizeFinite(worldNorth, 0f);
        pitchDeg = SanitizeFinite(pitchDeg, 0f);
        rollDeg = SanitizeFinite(rollDeg, 0f);
        yawDeg = SanitizeFinite(yawDeg, 0f);

        float yawRad = yawDeg * AngleMath.DegToRad;
        float pitchRad = pitchDeg * AngleMath.DegToRad;
        float rollRad = rollDeg * AngleMath.DegToRad;

        float sy = MathF.Sin(yawRad), cy = MathF.Cos(yawRad);
        float sp = MathF.Sin(pitchRad), cp = MathF.Cos(pitchRad);
        float sr = MathF.Sin(rollRad), cr = MathF.Cos(rollRad);

        // Intrinsic Yaw -> Pitch (+nose down) -> Roll (+bank right) body basis in World (East, Up, North):
        // Forward (+Surge)
        float fx = cp * sy;
        float fy = -sp;
        float fz = cp * cy;

        // Right (+Sway)
        float rx = cr * cy - sr * sp * sy;
        float ry = -sr * cp;
        float rz = -cr * sy - sr * sp * cy;

        // Up (+Heave)
        float ux = sr * cy + cr * sp * sy;
        float uy = cr * cp;
        float uz = -sr * sy + cr * sp * cy;

        float surge = worldEast * fx + worldUp * fy + worldNorth * fz;
        float sway = worldEast * rx + worldUp * ry + worldNorth * rz;
        float heave = worldEast * ux + worldUp * uy + worldNorth * uz;

        return (
            SanitizeFinite(surge, 0f),
            SanitizeFinite(sway, 0f),
            SanitizeFinite(heave, 0f)
        );
    }

    /// <summary>
    /// Parses a JSON UDP packet from UE4SS (AC7/AC8), FS2Open (WC Saga), or any custom hook.
    /// Public for unit testing.
    /// </summary>
    public bool IngestJsonPacket(string json) => IngestJsonPacket(json, DateTime.UtcNow);

    /// <summary>
    /// Parses a JSON UDP packet with an explicit UTC timestamp for deterministic testing.
    /// </summary>
    public bool IngestJsonPacket(string json, DateTime timestampUtc)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;

        string trimmed = json.Trim();
        string capturedRaw = trimmed.Length > 1024 ? trimmed[..1024] + "..." : trimmed;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                lock (_sync)
                {
                    _lastRawPayload = capturedRaw;
                    _parseErrorCount++;
                }
                return false;
            }

            var profile = _getGameProfile();

            bool hasPrev;
            float prevVx, prevVy, prevVz;
            float prevPitch, prevRoll, prevYaw;
            DateTime prevPacketUtc;
            lock (_sync)
            {
                hasPrev = _hasPreviousVel;
                prevVx = _prevVx;
                prevVy = _prevVy;
                prevVz = _prevVz;
                prevPitch = _prevPitch;
                prevRoll = _prevRoll;
                prevYaw = _prevYaw;
                prevPacketUtc = _prevPacketUtc;
            }

            if (hasPrev)
            {
                double rawGap = (timestampUtc - prevPacketUtc).TotalSeconds;
                // Invalidate derivative baseline on any stale gap (> 0.45 s) so resuming after a brief stall
                // never divides a 0.5-1.99 s velocity/angle delta by clamped dt=0.2 s (up to 10x derivative spike!).
                if (rawGap > Safety.UniversalMotionSafetyGuard.StaleHookThresholdSeconds || rawGap < 0.0)
                    hasPrev = false;
            }

            float dt = hasPrev
                ? (float)System.Math.Clamp((timestampUtc - prevPacketUtc).TotalSeconds, 0.005, Safety.UniversalMotionSafetyGuard.StaleHookThresholdSeconds)
                : 0.016f;

            float pitch = SanitizeFinite(GetFloat(root, "pitch", 0f), 0f);
            float roll = SanitizeFinite(GetFloat(root, "roll", 0f), 0f);
            float yaw = SanitizeFinite(AngleMath.Wrap360(GetFloat(root, "yaw", 0f)), 0f);

            float vx = SanitizeFinite(GetFloat(root, "vx", 0f), 0f);
            float vy = SanitizeFinite(GetFloat(root, "vy", 0f), 0f);
            float vz = SanitizeFinite(GetFloat(root, "vz", 0f), 0f);

            float velMagMps = SanitizeFinite(MathF.Sqrt(vx * vx + vy * vy + vz * vz), 0f);
            float speedKmh = MathF.Max(0f, SanitizeFinite(GetFloat(root, "speed_kmh", velMagMps * 3.6f), 0f));

            bool inGame = GetBool(root, "in_game", true);
            bool paused = GetBool(root, "paused", false);
            bool activeFlight = inGame && !paused;

            // Rotate world-space acceleration (dvx/dt, dvy/dt, dvz/dt) into the aircraft's local body frame
            // whenever explicit body-frame acceleration channels (surge_g/ax, sway_g/ay, heave_g/az) are omitted.
            float derivedSurge = 0f, derivedSway = 0f, derivedHeave = 0f;
            if (activeFlight && hasPrev)
            {
                float axWorld = SanitizeFinite((vx - prevVx) / dt, 0f);
                float ayWorld = SanitizeFinite((vy - prevVy) / dt, 0f);
                float azWorld = SanitizeFinite((vz - prevVz) / dt, 0f);
                (derivedSurge, derivedSway, derivedHeave) = RotateWorldToLocal(axWorld, ayWorld, azWorld, pitch, roll, yaw);
            }

            float surgeMs2 = TryGetFiniteFloat(root, "surge_g", out float sg)
                ? SanitizeFinite(sg * 9.80665f, 0f)
                : (TryGetFiniteFloat(root, "ax", out float ax) ? ax : derivedSurge);

            float swayMs2 = TryGetFiniteFloat(root, "sway_g", out float wg)
                ? SanitizeFinite(wg * 9.80665f, 0f)
                : (TryGetFiniteFloat(root, "ay", out float ay) ? ay : derivedSway);

            float heaveMs2 = TryGetFiniteFloat(root, "heave_g", out float hg)
                ? SanitizeFinite(hg * 9.80665f, 0f)
                : (TryGetFiniteFloat(root, "az", out float az) ? az : derivedHeave);

            // Guard derived Euler roll/yaw rates against ±90 deg vertical-loop gimbal flips
            bool nearVerticalGimbal =
                MathF.Abs(MathF.Cos(pitch * AngleMath.DegToRad)) < 0.2588f ||
                MathF.Abs(MathF.Cos(prevPitch * AngleMath.DegToRad)) < 0.2588f;

            float pitchRate = TryGetFiniteFloat(root, "pitch_rate", out float pr)
                ? pr
                : (activeFlight && hasPrev ? System.Math.Clamp(SanitizeFinite(AngleMath.ShortestAngleDeltaDeg(pitch, prevPitch) / dt, 0f), -720f, 720f) : 0f);

            float rollRate = TryGetFiniteFloat(root, "roll_rate", out float rr)
                ? rr
                : (activeFlight && hasPrev && !nearVerticalGimbal ? System.Math.Clamp(SanitizeFinite(AngleMath.ShortestAngleDeltaDeg(roll, prevRoll) / dt, 0f), -720f, 720f) : 0f);

            float yawRate = TryGetFiniteFloat(root, "yaw_rate", out float yr)
                ? yr
                : (activeFlight && hasPrev && !nearVerticalGimbal ? System.Math.Clamp(SanitizeFinite(AngleMath.ShortestAngleDeltaDeg(yaw, prevYaw) / dt, 0f), -720f, 720f) : 0f);

            if (!activeFlight)
            {
                surgeMs2 = 0f;
                swayMs2 = 0f;
                heaveMs2 = 0f;
                pitchRate = 0f;
                rollRate = 0f;
                yawRate = 0f;
            }

            bool boost = activeFlight && GetBool(root, "boost", false);
            bool drift = activeFlight && GetBool(root, "drift", false);
            bool weapons = activeFlight && GetBool(root, "weapons", false);
            float throttle = activeFlight
                ? System.Math.Clamp(GetFloat(root, "throttle", System.Math.Clamp(speedKmh / 600f, 0f, 1f)), 0f, 1f)
                : 0f;
            float skid = activeFlight ? System.Math.Clamp(GetFloat(root, "skid", 0f), 0f, 1f) : 0f;
            float offroad = activeFlight ? System.Math.Clamp(GetFloat(root, "offroad", 0f), 0f, 1f) : 0f;
            float maxRpm = profile.Genre switch
            {
                GameGenre.CombatJet => 12000f,
                GameGenre.ArcadeMotorcycle => 13000f,
                _ => 10000f
            };
            float rpm = activeFlight
                ? System.Math.Clamp(GetFloat(root, "rpm", 1600f + throttle * (maxRpm - 3600f) + (boost ? 2000f : 0f)), 0f, maxRpm)
                : 0f;

            string gameLabel = GetStr(root, "game", profile.DisplayName);
            string vehicleName = GetStr(root, "vehicle", profile.Vehicles.FirstOrDefault()?.Name ?? profile.DisplayName);
            string vehicleId = GetStr(root, "vehicle_id", profile.Vehicles.FirstOrDefault()?.VehicleId ?? profile.Id);
            string gear = GetStr(root, "gear", boost ? "2" : "1");

            double posNorth = SanitizeFinite(GetDouble(root, "z", 0.0), 0.0);
            double posEast = SanitizeFinite(GetDouble(root, "x", 0.0), 0.0);
            double posUp = SanitizeFinite(GetDouble(root, "y", 0.0), 0.0);
            float boostLevel = activeFlight
                ? System.Math.Clamp(GetFloat(root, "boost_level", boost ? 1f : 0.5f), 0f, 1f)
                : 0f;

            var frame = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.ExternalHookUdp,
                Genre = profile.Genre,
                IsSessionRunning = inGame,
                IsSessionPaused = paused || !inGame,
                IsDataValid = true,
                StatusMessage = activeFlight
                    ? $"External Hook Live: {gameLabel} ({vehicleName})"
                    : $"External Hook Paused / Menu: {gameLabel}",
                YawDegrees = activeFlight ? yaw : 0f,
                PitchDegrees = activeFlight ? pitch : 0f,
                RollDegrees = activeFlight ? roll : 0f,
                YawRateDegPerSec = yawRate,
                PitchRateDegPerSec = pitchRate,
                RollRateDegPerSec = rollRate,
                LocalSurgeMs2 = surgeMs2,
                LocalSwayMs2 = swayMs2,
                LocalHeaveMs2 = heaveMs2,
                LocalVelocityForwardMps = activeFlight ? SanitizeFinite(speedKmh / 3.6f, 0f) : 0f,
                PositionNorth = posNorth,
                PositionEast = posEast,
                PositionUp = posUp,
                SpeedKmh = activeFlight ? speedKmh : 0f,
                Throttle = throttle,
                BoostActive = boost,
                DriftActive = drift || skid > 0.15f,
                SkidIntensity = skid,
                OffRoadIntensity = offroad,
                WeaponsFiring = weapons,
                BoostLevel = boostLevel,
                EngineRpm = rpm,
                EngineMaxRpm = maxRpm,
                Gear = gear,
                VehicleName = vehicleName,
                VehicleId = vehicleId
            };

            lock (_sync)
            {
                _latest = frame;
                _lastPacketUtc = timestampUtc;
                _lastGameName = gameLabel;
                _lastVehicleName = vehicleName;
                _lastRawPayload = capturedRaw;
                _packetsReceived++;
                _packetTimestamps.Enqueue(timestampUtc);
                PrunePacketTimestampsLocked(timestampUtc);

                if (activeFlight)
                {
                    _prevVx = vx;
                    _prevVy = vy;
                    _prevVz = vz;
                    _prevPitch = pitch;
                    _prevRoll = roll;
                    _prevYaw = yaw;
                    _prevPacketUtc = timestampUtc;
                    _hasPreviousVel = true;
                }
                else
                {
                    _hasPreviousVel = false;
                }
            }
            return true;
        }
        catch
        {
            lock (_sync)
            {
                _lastRawPayload = capturedRaw;
                _parseErrorCount++;
            }
            return false;
        }
    }

    public TelemetryFrame Sample(float dt) => Sample(dt, DateTime.UtcNow);

    /// <summary>
    /// Samples the latest external UDP hook frame at an explicit UTC timestamp (public for deterministic stale-hook testing).
    /// </summary>
    public TelemetryFrame Sample(float dt, DateTime nowUtc)
    {
        lock (_sync)
        {
            if (_lastPacketUtc != DateTime.MinValue)
            {
                double packetAgeSec = System.Math.Max(0.0, (nowUtc - _lastPacketUtc).TotalSeconds);
                if (packetAgeSec < TimeoutSeconds)
                {
                    return _latest with { PacketAgeSeconds = packetAgeSec };
                }
            }

            _hasPreviousVel = false;
            _packetTimestamps.Clear();
        }

        int port = _getHookSettings().ExternalUdpPort;
        var profile = _getGameProfile();
        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.ExternalHookUdp,
            Genre = profile.Genre,
            IsSessionRunning = false,
            IsSessionPaused = true,
            IsDataValid = false,
            StatusMessage = $"Listening on UDP 127.0.0.1:{port} — waiting for {profile.DisplayName} hook",
            VehicleName = profile.Vehicles.FirstOrDefault()?.Name ?? profile.DisplayName,
            VehicleId = profile.Vehicles.FirstOrDefault()?.VehicleId ?? profile.Id
        };
    }

    private void ReceiveLoop(CancellationToken ct)
    {
        var remote = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested && _udp != null)
        {
            try
            {
                byte[] bytes = _udp.Receive(ref remote);
                string text = Encoding.UTF8.GetString(bytes);
                IngestJsonPacket(text);
            }
            catch (SocketException)
            {
                // Timeout or shutdown
            }
            catch
            {
                if (!ct.IsCancellationRequested)
                    Thread.Sleep(50);
            }
        }
    }

    private void PrunePacketTimestampsLocked(DateTime referenceUtc)
    {
        while (_packetTimestamps.Count > 0 && (referenceUtc - _packetTimestamps.Peek()).TotalSeconds > 1.0)
            _packetTimestamps.Dequeue();
    }

    private static float SanitizeFinite(float value, float fallback) =>
        float.IsFinite(value) ? value : fallback;

    private static double SanitizeFinite(double value, double fallback) =>
        double.IsFinite(value) ? value : fallback;

    private static bool TryGetFiniteFloat(JsonElement root, string prop, out float value)
    {
        if (root.TryGetProperty(prop, out var el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetDouble(out double d) &&
            double.IsFinite(d))
        {
            float f = (float)d;
            if (float.IsFinite(f))
            {
                value = f;
                return true;
            }
        }
        value = 0f;
        return false;
    }

    private static float GetFloat(JsonElement root, string prop, float fallback) =>
        TryGetFiniteFloat(root, prop, out float v) ? v : SanitizeFinite(fallback, 0f);

    private static double GetDouble(JsonElement root, string prop, double fallback)
    {
        if (root.TryGetProperty(prop, out var el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetDouble(out double d) &&
            double.IsFinite(d))
        {
            return d;
        }
        return SanitizeFinite(fallback, 0.0);
    }

    private static bool GetBool(JsonElement root, string prop, bool fallback)
    {
        if (!root.TryGetProperty(prop, out var el)) return fallback;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.TryGetDouble(out double d) && double.IsFinite(d) && d != 0.0,
            _ => fallback
        };
    }

    private static string GetStr(JsonElement root, string prop, string fallback) =>
        root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? fallback
            : fallback;

    public void Dispose() => Stop();
}
