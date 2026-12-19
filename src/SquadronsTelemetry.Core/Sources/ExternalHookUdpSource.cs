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

    public ExternalHookUdpSource(
        Func<HookSettings> getHookSettings,
        Func<GameProfile> getGameProfile)
    {
        _getHookSettings = getHookSettings;
        _getGameProfile = getGameProfile;
    }

    public TelemetrySourceMode Mode => TelemetrySourceMode.ExternalHookUdp;
    public string DisplayName => "External Game Hook UDP (AC7 / AC8 / WC Saga / Custom)";
    public bool IsHookConnected => (DateTime.UtcNow - _lastPacketUtc).TotalSeconds < 2.0;

    public void Start()
    {
        Stop();
        int port = System.Math.Clamp(_getHookSettings().ExternalUdpPort, 1024, 65535);
        _cts = new CancellationTokenSource();
        _hasPreviousVel = false;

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
    }

    /// <summary>
    /// Parses a JSON UDP packet from UE4SS (AC7/AC8), FS2Open (WC Saga), or any custom hook.
    /// Public for unit testing.
    /// </summary>
    public bool IngestJsonPacket(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var profile = _getGameProfile();
            DateTime now = DateTime.UtcNow;

            float dt = _hasPreviousVel
                ? (float)System.Math.Clamp((now - _prevPacketUtc).TotalSeconds, 0.005, 0.2)
                : 0.016f;

            float pitch = GetFloat(root, "pitch", 0f);
            float roll = GetFloat(root, "roll", 0f);
            float yaw = AngleMath.Wrap360(GetFloat(root, "yaw", 0f));

            float vx = GetFloat(root, "vx", 0f);
            float vy = GetFloat(root, "vy", 0f);
            float vz = GetFloat(root, "vz", 0f);

            float speedKmh = GetFloat(root, "speed_kmh", MathF.Sqrt(vx * vx + vy * vy + vz * vz) * 3.6f);

            float surgeMs2 = root.TryGetProperty("surge_g", out var sg)
                ? (float)sg.GetDouble() * 9.80665f
                : (root.TryGetProperty("ax", out var ax) ? (float)ax.GetDouble() : (_hasPreviousVel ? (vz - _prevVz) / dt : 0f));

            float swayMs2 = root.TryGetProperty("sway_g", out var wg)
                ? (float)wg.GetDouble() * 9.80665f
                : (root.TryGetProperty("ay", out var ay) ? (float)ay.GetDouble() : (_hasPreviousVel ? (vx - _prevVx) / dt : 0f));

            float heaveMs2 = root.TryGetProperty("heave_g", out var hg)
                ? (float)hg.GetDouble() * 9.80665f
                : (root.TryGetProperty("az", out var az) ? (float)az.GetDouble() : (_hasPreviousVel ? (vy - _prevVy) / dt : 0f));

            float pitchRate = root.TryGetProperty("pitch_rate", out var pr)
                ? (float)pr.GetDouble()
                : (_hasPreviousVel ? AngleMath.ShortestAngleDeltaDeg(pitch, _prevPitch) / dt : 0f);

            float rollRate = root.TryGetProperty("roll_rate", out var rr)
                ? (float)rr.GetDouble()
                : (_hasPreviousVel ? AngleMath.ShortestAngleDeltaDeg(roll, _prevRoll) / dt : 0f);

            float yawRate = root.TryGetProperty("yaw_rate", out var yr)
                ? (float)yr.GetDouble()
                : (_hasPreviousVel ? AngleMath.ShortestAngleDeltaDeg(yaw, _prevYaw) / dt : 0f);

            bool inGame = GetBool(root, "in_game", true);
            bool paused = GetBool(root, "paused", false);
            bool boost = GetBool(root, "boost", false);
            bool drift = GetBool(root, "drift", false);
            bool weapons = GetBool(root, "weapons", false);
            float throttle = System.Math.Clamp(GetFloat(root, "throttle", System.Math.Clamp(speedKmh / 600f, 0f, 1f)), 0f, 1f);
            float skid = System.Math.Clamp(GetFloat(root, "skid", 0f), 0f, 1f);
            float offroad = System.Math.Clamp(GetFloat(root, "offroad", 0f), 0f, 1f);
            float maxRpm = profile.Genre == GameGenre.CombatJet ? 12000f : 10000f;
            float rpm = GetFloat(root, "rpm", 1600f + throttle * (maxRpm - 3600f) + (boost ? 2000f : 0f));

            string gameLabel = GetStr(root, "game", profile.DisplayName);
            string vehicleName = GetStr(root, "vehicle", profile.Vehicles.FirstOrDefault()?.Name ?? profile.DisplayName);
            string vehicleId = GetStr(root, "vehicle_id", profile.Vehicles.FirstOrDefault()?.VehicleId ?? profile.Id);
            string gear = GetStr(root, "gear", boost ? "2" : "1");

            var frame = new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.ExternalHookUdp,
                Genre = profile.Genre,
                IsSessionRunning = inGame,
                IsSessionPaused = paused || !inGame,
                IsDataValid = true,
                StatusMessage = $"External Hook Live: {gameLabel} ({vehicleName})",
                YawDegrees = yaw,
                PitchDegrees = pitch,
                RollDegrees = roll,
                YawRateDegPerSec = yawRate,
                PitchRateDegPerSec = pitchRate,
                RollRateDegPerSec = rollRate,
                LocalSurgeMs2 = surgeMs2,
                LocalSwayMs2 = swayMs2,
                LocalHeaveMs2 = heaveMs2,
                LocalVelocityForwardMps = speedKmh / 3.6f,
                PositionNorth = GetFloat(root, "z", 0f),
                PositionEast = GetFloat(root, "x", 0f),
                PositionUp = GetFloat(root, "y", 0f),
                SpeedKmh = speedKmh,
                Throttle = throttle,
                BoostActive = boost,
                DriftActive = drift || skid > 0.15f,
                SkidIntensity = skid,
                OffRoadIntensity = offroad,
                WeaponsFiring = weapons,
                BoostLevel = GetFloat(root, "boost_level", boost ? 1f : 0.5f),
                EngineRpm = System.Math.Clamp(rpm, 0f, maxRpm),
                EngineMaxRpm = maxRpm,
                Gear = gear,
                VehicleName = vehicleName,
                VehicleId = vehicleId
            };

            lock (_sync)
            {
                _latest = frame;
                _lastPacketUtc = now;
                _prevVx = vx;
                _prevVy = vy;
                _prevVz = vz;
                _prevPitch = pitch;
                _prevRoll = roll;
                _prevYaw = yaw;
                _prevPacketUtc = now;
                _hasPreviousVel = true;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public TelemetryFrame Sample(float dt)
    {
        lock (_sync)
        {
            if ((DateTime.UtcNow - _lastPacketUtc).TotalSeconds < 2.0)
                return _latest;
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

    private static float GetFloat(JsonElement root, string prop, float fallback) =>
        root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number
            ? (float)el.GetDouble()
            : fallback;

    private static bool GetBool(JsonElement root, string prop, bool fallback)
    {
        if (!root.TryGetProperty(prop, out var el)) return fallback;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.GetDouble() != 0,
            _ => fallback
        };
    }

    private static string GetStr(JsonElement root, string prop, string fallback) =>
        root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? fallback
            : fallback;

    public void Dispose() => Stop();
}
