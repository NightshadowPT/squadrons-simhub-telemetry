using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Live TCP telemetry bridge receiving 60 Hz JSON frames from our stock-MAME Lua plugin
/// (hooks/mame/simhub_bridge/init.lua) over 127.0.0.1:20790.
/// Translates OutRun & classic MAME arcade racer signals (speed, steering, road curve, gear,
/// skidding, off-road shoulders, crashes, and cabinet FFB motors) into rich 6DOF motion & ButtKicker telemetry.
/// </summary>
public sealed class MameTcpBridgeSource : ITelemetrySource
{
    private const double TimeoutSeconds = 2.0;

    private readonly Func<HookSettings> _getHookSettings;
    private readonly object _sync = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Thread? _acceptThread;

    private MamePacket _latest = new();
    private DateTime _lastPacketUtc = DateTime.MinValue;
    private bool _clientConnected;
    private string _activeRom = string.Empty;
    private string _detectedInputs = string.Empty;
    private string _lastRawPayload = string.Empty;
    private long _packetsReceived;
    private long _parseErrorCount;
    private readonly Queue<DateTime> _packetTimestamps = new();
    private float _prevSpeedMps;
    private float _headingDeg;
    private double _posN;
    private double _posE;
    private float _simTime;

    public MameTcpBridgeSource(Func<HookSettings> getHookSettings)
    {
        _getHookSettings = getHookSettings;
    }

    public TelemetrySourceMode Mode => TelemetrySourceMode.MameTcpHook;
    public string DisplayName => "MAME Lua Plugin Hook (OutRun & Arcade Racers)";

    public bool IsMameConnected
    {
        get
        {
            lock (_sync)
            {
                return _clientConnected &&
                       _lastPacketUtc != DateTime.MinValue &&
                       (DateTime.UtcNow - _lastPacketUtc).TotalSeconds < TimeoutSeconds;
            }
        }
    }

    public bool IsHookConnected => IsMameConnected;

    public string ActiveRomName
    {
        get
        {
            lock (_sync)
            {
                return string.IsNullOrEmpty(_activeRom) ? "Waiting for MAME..." : _activeRom;
            }
        }
    }

    public string DetectedInputsSummary
    {
        get
        {
            lock (_sync)
            {
                return string.IsNullOrWhiteSpace(_detectedInputs) ? "None" : _detectedInputs;
            }
        }
    }

    public double PacketRateHz
    {
        get
        {
            lock (_sync)
            {
                if (!_clientConnected || _lastPacketUtc == DateTime.MinValue)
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
        int port = System.Math.Clamp(_getHookSettings().MameTcpPort, 1024, 65535);
        _cts = new CancellationTokenSource();

        try
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _acceptThread = new Thread(() => ListenLoop(_cts.Token))
            {
                Name = "MameTcpBridgeListener",
                IsBackground = true
            };
            _acceptThread.Start();
        }
        catch
        {
            // Port busy or unavailable; Sample() will report status cleanly
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _acceptThread?.Join(500);
        _cts?.Dispose();
        _cts = null;
        _listener = null;
        _acceptThread = null;

        lock (_sync)
        {
            _clientConnected = false;
            _lastPacketUtc = DateTime.MinValue;
            _activeRom = string.Empty;
            _detectedInputs = string.Empty;
            _lastRawPayload = string.Empty;
            _packetsReceived = 0;
            _parseErrorCount = 0;
            _latest = new MamePacket();
            _packetTimestamps.Clear();
        }
        _prevSpeedMps = 0f;
        _headingDeg = 0f;
        _posN = 0;
        _posE = 0;
    }

    /// <summary>
    /// Parses a single JSON line from MAME's Lua plugin. Public for deterministic unit testing.
    /// </summary>
    public bool IngestJsonLine(string line) => IngestJsonLine(line, DateTime.UtcNow);

    /// <summary>
    /// Parses a single JSON line with an explicit UTC timestamp for deterministic testing.
    /// </summary>
    public bool IngestJsonLine(string line, DateTime timestampUtc)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        string trimmed = line.Trim();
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

            string currentRom;
            string currentInputs;
            lock (_sync)
            {
                currentRom = _activeRom;
                currentInputs = _detectedInputs;
            }

            string rom = GetStr(root, "rom", currentRom);
            bool romChanged = !string.Equals(rom, currentRom, StringComparison.OrdinalIgnoreCase);
            string inputs = GetStr(root, "inputs", romChanged ? string.Empty : currentInputs);

            float rawSpeedKmh = GetFloat(root, "speed_kmh", -1f);
            if (rawSpeedKmh > 1000f) rawSpeedKmh = 1000f;

            var pkt = new MamePacket
            {
                Rom = rom,
                Inputs = inputs,
                InGame = GetBool(root, "in_game", true),
                SpeedKmh = rawSpeedKmh,
                SpeedNorm = System.Math.Clamp(GetFloat(root, "speed_norm", 0f), 0f, 1.5f),
                Steer = System.Math.Clamp(GetFloat(root, "steer", 0f), -1f, 1f),
                Throttle = System.Math.Clamp(GetFloat(root, "throttle", 0f), 0f, 1f),
                Brake = System.Math.Clamp(GetFloat(root, "brake", 0f), 0f, 1f),
                RoadCurve = System.Math.Clamp(GetFloat(root, "road_curve", 0f), -1f, 1f),
                Gear = GetStr(root, "gear", "1"),
                Skid = System.Math.Clamp(GetFloat(root, "skid", 0f), 0f, 1f),
                OffRoad = System.Math.Clamp(GetFloat(root, "offroad", 0f), 0f, 1f),
                Crash = System.Math.Clamp(GetFloat(root, "crash", 0f), 0f, 1f),
                FfbMotor = System.Math.Clamp(GetFloat(root, "ffb", 0f), 0f, 1f),
                RpmNorm = System.Math.Clamp(GetFloat(root, "rpm_norm", -1f), -1f, 1f),
                Boost = GetBool(root, "boost", false)
            };

            lock (_sync)
            {
                _latest = pkt;
                _activeRom = pkt.Rom;
                _detectedInputs = pkt.Inputs;
                _lastRawPayload = capturedRaw;
                _packetsReceived++;
                _lastPacketUtc = timestampUtc;
                _clientConnected = true;
                _packetTimestamps.Enqueue(timestampUtc);
                PrunePacketTimestampsLocked(timestampUtc);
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

    public TelemetryFrame Sample(float dt)
    {
        dt = System.Math.Clamp(float.IsFinite(dt) ? dt : 0.016f, 0.001f, 0.1f);
        _simTime += dt;

        MamePacket pkt;
        bool connected;
        lock (_sync)
        {
            pkt = _latest;
            connected = _clientConnected &&
                        _lastPacketUtc != DateTime.MinValue &&
                        (DateTime.UtcNow - _lastPacketUtc).TotalSeconds < TimeoutSeconds;
            if (!connected)
                _packetTimestamps.Clear();
        }

        int port = _getHookSettings().MameTcpPort;
        if (!connected)
        {
            _prevSpeedMps = 0f;
            return new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameTcpHook,
                Genre = GameGenre.ArcadeRacing,
                IsSessionRunning = false,
                IsSessionPaused = true,
                IsDataValid = false,
                StatusMessage = $"Listening on TCP 127.0.0.1:{port} — launch MAME with '-plugin simhub_bridge'",
                VehicleName = "MAME Arcade Racer",
                VehicleId = "mame_generic"
            };
        }

        var (vehName, vehId, maxKmh, maxRpm) = ResolveRomVehicle(pkt.Rom);

        if (!pkt.InGame)
        {
            _prevSpeedMps = 0f;
            return new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameTcpHook,
                Genre = GameGenre.ArcadeRacing,
                IsSessionRunning = false,
                IsSessionPaused = true,
                IsDataValid = true,
                StatusMessage = $"MAME Connected ({pkt.Rom}) — Attract / Menu",
                YawDegrees = _headingDeg,
                PositionNorth = _posN,
                PositionEast = _posE,
                EngineMaxRpm = maxRpm,
                Gear = string.IsNullOrWhiteSpace(pkt.Gear) ? "1" : pkt.Gear,
                VehicleName = vehName,
                VehicleId = vehId
            };
        }

        float speedKmh = pkt.SpeedKmh >= 0f
            ? pkt.SpeedKmh
            : System.Math.Clamp(pkt.SpeedNorm, 0f, 1.2f) * maxKmh;
        float speedNorm = System.Math.Clamp(speedKmh / System.Math.Max(60f, maxKmh), 0f, 1.2f);
        float speedMps = speedKmh / 3.6f;

        // Longitudinal acceleration (Surge) + braking pitch dive / throttle squat
        float rawAccelMs2 = (speedMps - _prevSpeedMps) / dt;
        _prevSpeedMps = speedMps;

        float accelHint = (pkt.Throttle * 9.5f) - (pkt.Brake * 15.0f) + (pkt.Boost ? 8.0f : 0f);
        float surgeMs2 = System.Math.Clamp(rawAccelMs2 * 0.65f + accelHint * 0.35f, -24f, 20f);
        if (pkt.Crash > 0.05f)
            surgeMs2 -= pkt.Crash * 18f;

        // Lateral cornering force: steering + road curve centrifuge
        float lateralTurn = System.Math.Clamp(pkt.Steer - pkt.RoadCurve * 0.75f, -1.5f, 1.5f);
        float cornerFactor = speedNorm * speedNorm; // G-force scales quadratically with speed

        // Automatic skid detection fallback if ROM only gives steer/speed without explicit skid flag
        float inferredSkid = (speedNorm > 0.52f && MathF.Abs(lateralTurn) > 0.68f)
            ? System.Math.Clamp((MathF.Abs(lateralTurn) - 0.68f) * 2.2f * speedNorm, 0f, 1f)
            : 0f;
        float skid = System.Math.Max(pkt.Skid, inferredSkid);
        bool isSkidding = skid > 0.15f;

        // Skid reacts with rear-end traction-loss yaw + lateral shudder!
        float skidJitter = isSkidding ? MathF.Sin(_simTime * 38f) * skid * 4.5f : 0f;
        float swayMs2 = (lateralTurn * cornerFactor * 16.5f) + skidJitter;
        float yawRate = lateralTurn * speedNorm * 68f + (isSkidding ? MathF.Sign(lateralTurn) * skid * 42f : 0f);
        _headingDeg = AngleMath.Wrap360(_headingDeg + yawRate * dt);

        // Car body pitch (+nose down under braking, -nose up under acceleration) & roll (+tilt right on left turn)
        float pitchDeg = System.Math.Clamp(-surgeMs2 * 0.48f, -12f, 14f);
        float rollDeg = System.Math.Clamp(-lateralTurn * cornerFactor * 13.5f, -18f, 18f);

        // Heave from off-road gravel, FFB motor shakes, crash bumps, and subtle high-speed road surface
        float offroadBump = pkt.OffRoad * (MathF.Sin(_simTime * 42f) * 5.5f + MathF.Cos(_simTime * 27f) * 3.0f);
        float ffbBump = pkt.FfbMotor * MathF.Sin(_simTime * 34f) * 4.0f;
        float crashBump = pkt.Crash * 12.0f * MathF.Sin(_simTime * 55f);
        float speedSurface = speedNorm * 0.85f * MathF.Sin(_simTime * (14f + speedNorm * 28f));
        float heaveMs2 = offroadBump + ffbBump + crashBump + speedSurface;

        float rpm = pkt.RpmNorm >= 0f
            ? 1200f + pkt.RpmNorm * (maxRpm - 1200f)
            : 1200f + speedNorm * (maxRpm - 1800f) + (isSkidding ? 900f * skid : 0f);

        float yawRad = _headingDeg * AngleMath.DegToRad;
        _posN += MathF.Cos(yawRad) * speedMps * dt;
        _posE += MathF.Sin(yawRad) * speedMps * dt;

        string status = $"MAME Live: {vehName} ({pkt.Rom}) | {speedKmh:F0} km/h{(isSkidding ? " [SKID]" : "")}{(pkt.OffRoad > 0.1f ? " [OFF-ROAD]" : "")}";

        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.MameTcpHook,
            Genre = GameGenre.ArcadeRacing,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            StatusMessage = status,
            YawDegrees = SanitizeFinite(_headingDeg, 0f),
            PitchDegrees = SanitizeFinite(pitchDeg, 0f),
            RollDegrees = SanitizeFinite(rollDeg, 0f),
            YawRateDegPerSec = SanitizeFinite(yawRate, 0f),
            PitchRateDegPerSec = 0f,
            RollRateDegPerSec = 0f,
            LocalSurgeMs2 = SanitizeFinite(surgeMs2, 0f),
            LocalSwayMs2 = SanitizeFinite(swayMs2, 0f),
            LocalHeaveMs2 = SanitizeFinite(heaveMs2, 0f),
            LocalVelocityForwardMps = SanitizeFinite(speedMps, 0f),
            LocalVelocityLateralMps = isSkidding ? SanitizeFinite(MathF.Sign(lateralTurn) * skid * speedMps * 0.25f, 0f) : 0f,
            PositionNorth = double.IsFinite(_posN) ? _posN : 0.0,
            PositionEast = double.IsFinite(_posE) ? _posE : 0.0,
            PositionUp = 0,
            SpeedKmh = SanitizeFinite(speedKmh, 0f),
            Throttle = pkt.Throttle,
            Brake = pkt.Brake,
            BoostActive = pkt.Boost,
            DriftActive = isSkidding,
            SkidIntensity = skid,
            OffRoadIntensity = System.Math.Max(pkt.OffRoad, pkt.FfbMotor * 0.7f),
            CrashImpact = pkt.Crash,
            BoostLevel = skid,
            EngineRpm = System.Math.Clamp(SanitizeFinite(rpm, 900f), 900f, maxRpm),
            EngineMaxRpm = maxRpm,
            Gear = string.IsNullOrWhiteSpace(pkt.Gear) ? "1" : pkt.Gear,
            VehicleName = vehName,
            VehicleId = vehId
        };
    }

    private void ListenLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                if (!_listener.Pending())
                {
                    Thread.Sleep(50);
                    continue;
                }

                using TcpClient client = _listener.AcceptTcpClient();
                client.ReceiveTimeout = 2000;
                using NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8);

                while (!ct.IsCancellationRequested && client.Connected)
                {
                    string? line;
                    try
                    {
                        line = reader.ReadLine();
                    }
                    catch (IOException ioEx) when (ioEx.InnerException is SocketException sockEx &&
                                                   sockEx.SocketErrorCode == SocketError.TimedOut)
                    {
                        // Detect graceful remote close on idle socket so we recover cleanly to flat/paused
                        bool closed = client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0;
                        if (closed)
                            break;
                        continue;
                    }
                    catch (IOException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    if (line == null)
                        break;

                    IngestJsonLine(line);
                }

                lock (_sync)
                {
                    _clientConnected = false;
                    _activeRom = string.Empty;
                    _detectedInputs = string.Empty;
                    _packetTimestamps.Clear();
                }
            }
            catch
            {
                lock (_sync)
                {
                    _clientConnected = false;
                    _packetTimestamps.Clear();
                }

                if (!ct.IsCancellationRequested)
                    Thread.Sleep(200);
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

    private static (string Name, string VehicleId, float MaxKmh, float MaxRpm) ResolveRomVehicle(string? rom)
    {
        string r = (rom ?? string.Empty).ToLowerInvariant();
        if (r.StartsWith("outrun")) return ("Ferrari Testarossa (OutRun)", "mame_outrun", 293f, 8500f);
        if (r.StartsWith("toutrun")) return ("Ferrari F40 (Turbo OutRun)", "mame_toutrun", 315f, 9000f);
        if (r.StartsWith("orunner")) return ("OutRunners Sports Car", "mame_orunners", 300f, 8800f);
        if (r.StartsWith("daytona")) return ("Hornet Stock Car (Daytona USA)", "mame_daytona", 320f, 9500f);
        if (r.StartsWith("srally")) return ("Celica GT-Four (Sega Rally)", "mame_srallyc", 245f, 8500f);
        if (r.StartsWith("pdrift")) return ("Power Drift Buggy", "mame_pdrift", 265f, 9000f);
        if (r.StartsWith("shangon") || r.StartsWith("hangon")) return ("Super Hang-On GP Bike", "mame_shangon", 324f, 11000f);
        if (r.StartsWith("polepos")) return ("Pole Position F1", "mame_polepos", 310f, 10500f);
        if (r.StartsWith("crusn")) return ("Cruis'n Arcade Car", "mame_crusn", 280f, 8500f);
        if (r.StartsWith("ridgerac")) return ("Ridge Racer GT", "mame_ridgerac", 275f, 9000f);
        if (r.StartsWith("chasehq")) return ("Chase HQ Porsche 928", "mame_chasehq", 290f, 8500f);
        return (string.IsNullOrWhiteSpace(rom) ? "MAME Arcade Racer" : $"MAME Racer ({rom})",
            string.IsNullOrWhiteSpace(rom) ? "mame_generic" : $"mame_{r}", 270f, 8500f);
    }

    private static float GetFloat(JsonElement root, string prop, float fallback)
    {
        if (root.TryGetProperty(prop, out var el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetDouble(out double d) &&
            double.IsFinite(d))
        {
            float f = (float)d;
            if (float.IsFinite(f))
                return f;
        }
        return SanitizeFinite(fallback, 0f);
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

    private sealed class MamePacket
    {
        public string Rom { get; init; } = string.Empty;
        public string Inputs { get; init; } = string.Empty;
        public bool InGame { get; init; }
        public float SpeedKmh { get; init; } = -1f;
        public float SpeedNorm { get; init; }
        public float Steer { get; init; }
        public float Throttle { get; init; }
        public float Brake { get; init; }
        public float RoadCurve { get; init; }
        public string Gear { get; init; } = "1";
        public float Skid { get; init; }
        public float OffRoad { get; init; }
        public float Crash { get; init; }
        public float FfbMotor { get; init; }
        public float RpmNorm { get; init; } = -1f;
        public bool Boost { get; init; }
    }

    public void Dispose() => Stop();
}
