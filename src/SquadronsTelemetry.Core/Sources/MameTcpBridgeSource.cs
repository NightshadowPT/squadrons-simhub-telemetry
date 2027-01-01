using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Live TCP telemetry bridge receiving 60 Hz JSON frames from our stock-MAME Lua plugin
/// (hooks/mame/simhub_bridge/init.lua + games/*.lua) over 127.0.0.1:20790.
/// Supports the v3 Multi-Genre MAME JSON protocol (100% backward-compatible with v2.x racing JSON)
/// across Arcade Racing (OutRun, Chase HQ, Power Drift, Daytona USA, Sega Rally),
/// Arcade Motorcycles (Super Hang-On, Hang-On, Enduro Racer), Combat Jets (After Burner I/II, G-LOC),
/// and Space Flight (Galaxy Force II, Space Harrier, Star Wars 1983, Night Striker).
/// </summary>
public sealed class MameTcpBridgeSource : ITelemetrySource
{
    private const double TimeoutSeconds = 2.0;
    private const int MameListenerSlotCount = 4;
    private static readonly byte[] HandshakeBytes = Encoding.ASCII.GetBytes("MF\n");

    private readonly Func<HookSettings> _getHookSettings;
    private readonly object _sync = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Thread? _acceptThread;
    private Thread? _connectThread;
    private int _basePort = 20790;
    private int _activeStreamOwner;

    private MamePacket _latest = new();
    private DateTime _lastPacketUtc = DateTime.MinValue;
    private bool _clientConnected;
    private int _connectedPort;
    private string _activeRom = string.Empty;
    private string _activeParentRom = string.Empty;
    private string _activeGameName = string.Empty;
    private string _activeRomFamily = string.Empty;
    private string _activeAdapterName = string.Empty;
    private GameGenre _activeRomGenre = GameGenre.ArcadeRacing;
    private string _activeVehicleName = string.Empty;
    private string _detectedInputs = string.Empty;
    private string _lastRawPayload = string.Empty;
    private long _packetsReceived;
    private long _parseErrorCount;
    private readonly Queue<DateTime> _packetTimestamps = new();

    // Per-session kinematics state (Sample thread)
    private readonly OutRunMvpMotionConditioner _outrunConditioner = new();
    private OutRunMvpConditionedOutput _latestOutRunConditioned;
    private string _lastSampledRom = string.Empty;
    private float _prevSpeedMps;
    private float _headingDeg;
    private float _smoothPitchDeg;
    private float _smoothRollDeg;
    private float _smoothYawRate;
    private float _smoothLeanDeg;
    private double _posN;
    private double _posE;
    private double _posU;
    private float _simTime;
    private bool _wasStale;

    private readonly Func<MotionTuningSettings>? _getTuning;
    private readonly Func<ImpactDetectionSettings>? _getImpact;

    public MameTcpBridgeSource(
        Func<HookSettings> getHookSettings,
        Func<MotionTuningSettings>? getTuning = null,
        Func<ImpactDetectionSettings>? getImpact = null)
    {
        _getHookSettings = getHookSettings;
        _getTuning = getTuning;
        _getImpact = getImpact;
    }

    private float GetCrashMotionScale() =>
        _getImpact != null ? System.Math.Clamp(SanitizeFinite(_getImpact().MotionHitStrength, 0.90f), 0f, 2.0f) : 1.0f;

    private float GetSkidMotionScale() =>
        _getTuning != null ? System.Math.Clamp(SanitizeFinite(_getTuning().SkidMotionStrength, 0.85f), 0f, 2.0f) : 1.0f;

    private float GetShiftMotionScale() =>
        _getTuning != null ? System.Math.Clamp(SanitizeFinite(_getTuning().WeaponRecoilMotionStrength, 0.60f), 0f, 2.0f) : 1.0f;

    public OutRunMvpConditionedOutput LatestOutRunConditioned
    {
        get
        {
            lock (_sync)
                return _latestOutRunConditioned;
        }
    }

    public TelemetrySourceMode Mode => TelemetrySourceMode.MameTcpHook;
    public string DisplayName => "MAME Lua Plugin Hook (Racing, Bikes, Flight & Motion Cabs)";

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

    /// <summary>
    /// Active TCP port currently receiving MAME telemetry (e.g. 20791–20794 for v3.2+ non-blocking listener,
    /// or 20790 for legacy client plugins), or 0 when disconnected.
    /// </summary>
    public int ConnectedPort
    {
        get
        {
            lock (_sync)
                return _connectedPort;
        }
    }

    /// <summary>
    /// Returns a lock-free snapshot of the latest live MAME game telemetry (speed, gear, skid, off-road, crash)
    /// for consumption by <see cref="MameHybridRacingSource"/> without opening a second TCP bridge.
    /// </summary>
    public MameHybridTelemetrySnapshot GetHybridSnapshot()
    {
        lock (_sync)
        {
            double packetAgeSec = _lastPacketUtc == DateTime.MinValue
                ? double.PositiveInfinity
                : System.Math.Max(0.0, (DateTime.UtcNow - _lastPacketUtc).TotalSeconds);
            bool connected = _clientConnected && _lastPacketUtc != DateTime.MinValue && packetAgeSec < TimeoutSeconds;
            var pkt = _latest;
            var rom = ResolveRomInfoWithParentFallback(pkt.Rom, pkt.ParentRom, pkt.GenreTag);
            float maxKmh = System.Math.Max(60f, rom.MaxSpeedKmh);
            float speedKmh = pkt.SpeedKmh >= 0f
                ? System.Math.Clamp(SanitizeFinite(pkt.SpeedKmh, 0f), 0f, 1000f)
                : System.Math.Clamp(SanitizeFinite(pkt.HasOutRunMvpFields ? pkt.MvpSpeed : pkt.SpeedNorm, 0f), 0f, 1.25f) * maxKmh;
            float speedNorm = System.Math.Clamp(speedKmh / maxKmh, 0f, 1.25f);
            float crash = System.Math.Clamp(System.Math.Max(SanitizeFinite(pkt.Crash, 0f), SanitizeFinite(pkt.Hit, 0f)), 0f, 1f);
            float offroad = System.Math.Clamp(System.Math.Max(SanitizeFinite(pkt.OffRoad, 0f), pkt.OffRoadFlag ? 0.65f : 0f), 0f, 1f);

            return new MameHybridTelemetrySnapshot(
                IsConnected: connected,
                InGame: pkt.InGame,
                Paused: pkt.Paused,
                PacketAgeSeconds: packetAgeSec,
                RomName: pkt.Rom,
                RomFamily: rom.RomFamily,
                AdapterName: string.IsNullOrWhiteSpace(pkt.Adapter) ? _activeAdapterName : pkt.Adapter,
                RomInfo: rom,
                SpeedKmh: speedKmh,
                SpeedNorm: speedNorm,
                RpmNorm: pkt.RpmNorm >= 0f ? System.Math.Clamp(SanitizeFinite(pkt.RpmNorm, 0f), 0f, 1f) : -1f,
                Gear: string.IsNullOrWhiteSpace(pkt.Gear) ? (pkt.GearHigh ? "2" : "1") : pkt.Gear,
                GearHigh: pkt.GearHigh,
                SkidIntensity: System.Math.Clamp(SanitizeFinite(pkt.Skid, 0f), 0f, 1f),
                OffRoadIntensity: offroad,
                CrashIntensity: crash,
                CrashFlag: pkt.CrashFlag || crash > 0.15f,
                TurboBoost: pkt.Boost || pkt.Turbo,
                RoadCurve: System.Math.Clamp(SanitizeFinite(pkt.RoadCurve, 0f), -1f, 1f),
                MotorX: System.Math.Clamp(SanitizeFinite(pkt.MotorX, 0f), -1f, 1f),
                Steer: System.Math.Clamp(SanitizeFinite(pkt.Steer, 0f), -1f, 1f),
                GameName: pkt.GameName,
                ParentRom: pkt.ParentRom);
        }
    }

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

    /// <summary>
    /// Official game title emitted by MAME Lua v3.5+ (<c>manager.machine.system.description</c>),
    /// e.g. "Out Run (sitdown/upright, Rev B)", or empty string when not reported.
    /// </summary>
    public string ActiveGameName
    {
        get
        {
            lock (_sync)
            {
                return _activeGameName;
            }
        }
    }

    /// <summary>
    /// Optional parent ROM shortname emitted by MAME Lua v3.5+ (<c>manager.machine.system.parent</c>) for clone ROMs.
    /// </summary>
    public string ActiveParentRom
    {
        get
        {
            lock (_sync)
            {
                return _activeParentRom;
            }
        }
    }

    /// <summary>
    /// Canonical MAME ROM family key (e.g. "outrun", "chasehq", "aburner" for "aburner2"),
    /// or empty string when disconnected.
    /// </summary>
    public string ActiveRomFamily
    {
        get
        {
            lock (_sync)
            {
                return _activeRomFamily;
            }
        }
    }

    /// <summary>
    /// Active Lua adapter module name reported by the v3 MAME plugin (e.g. "outrun", "afterburner", "universal"),
    /// or "None" when disconnected.
    /// </summary>
    public string ActiveAdapterName
    {
        get
        {
            lock (_sync)
            {
                return string.IsNullOrEmpty(_activeAdapterName) ? "None" : _activeAdapterName;
            }
        }
    }

    /// <summary>
    /// Resolved <see cref="GameGenre"/> for the active MAME ROM (honoring Lua v3 "genre" override if present).
    /// </summary>
    public GameGenre ActiveRomGenre
    {
        get
        {
            lock (_sync)
            {
                return _activeRomGenre;
            }
        }
    }

    /// <summary>
    /// Human-readable vehicle/cabinet display name for the active MAME ROM, or "None" when disconnected.
    /// </summary>
    public string ActiveVehicleName
    {
        get
        {
            lock (_sync)
            {
                return string.IsNullOrEmpty(_activeVehicleName) ? "None" : _activeVehicleName;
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
        _basePort = port;
        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;

        // 1. Legacy listener on basePort (20790) for backward compatibility with older v2.x/v3.0/v3.1 Lua scripts
        try
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _acceptThread = new Thread(() => ListenLoop(token))
            {
                Name = "MameTcpBridgeListener",
                IsBackground = true
            };
            _acceptThread.Start();
        }
        catch
        {
            // Port busy or unavailable; background client connector can still reach MAME v3.2+ listeners
        }

        // 2. Background client connector for MAME v3.2.0+ non-blocking listening sockets (basePort+1 .. basePort+4)
        _connectThread = new Thread(() => ClientConnectLoop(token))
        {
            Name = "MameTcpBridgeClientConnector",
            IsBackground = true
        };
        _connectThread.Start();
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _acceptThread?.Join(500);
        _connectThread?.Join(600);
        _cts?.Dispose();
        _cts = null;
        _listener = null;
        _acceptThread = null;
        _connectThread = null;
        Interlocked.Exchange(ref _activeStreamOwner, 0);

        lock (_sync)
        {
            _clientConnected = false;
            _connectedPort = 0;
            _lastPacketUtc = DateTime.MinValue;
            _activeRom = string.Empty;
            _activeRomFamily = string.Empty;
            _activeAdapterName = string.Empty;
            _activeRomGenre = GameGenre.ArcadeRacing;
            _activeVehicleName = string.Empty;
            _detectedInputs = string.Empty;
            _lastRawPayload = string.Empty;
            _packetsReceived = 0;
            _parseErrorCount = 0;
            _latest = new MamePacket();
            _latestOutRunConditioned = default;
            _packetTimestamps.Clear();
        }
        ResetKinematicsState(0.0);
        _lastSampledRom = string.Empty;
        _headingDeg = 0f;
        _posN = 0.0;
        _posE = 0.0;
    }

    /// <summary>
    /// Parses a single JSON line from MAME's Lua plugin. Public for deterministic unit testing.
    /// </summary>
    public bool IngestJsonLine(string line) => IngestJsonLine(line, DateTime.UtcNow);

    /// <summary>
    /// Parses a single JSON line with an explicit UTC timestamp for deterministic testing.
    /// Supports v2.x racing JSON, v3 multi-genre MAME JSON, and the OutRun 6-variable MVP profile seamlessly.
    /// Drops out-of-range or NaN/non-numeric OutRun MVP packets before they enter the motion conditioner.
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
                RecordParseError(capturedRaw);
                return false;
            }

            string currentRom;
            string currentParentRom;
            string currentGameName;
            string currentInputs;
            string currentAdapter;
            lock (_sync)
            {
                currentRom = _activeRom;
                currentParentRom = _activeParentRom;
                currentGameName = _activeGameName;
                currentInputs = _detectedInputs;
                currentAdapter = _activeAdapterName;
            }

            string rom = GetStr(root, "rom", currentRom).Trim();
            bool romChanged = !string.Equals(rom, currentRom, StringComparison.OrdinalIgnoreCase);
            string parentRom = GetStr(root, "parent_rom", romChanged ? string.Empty : currentParentRom).Trim();
            string gameName = GetStr(root, "game_name", romChanged ? string.Empty : currentGameName).Trim();
            string inputs = GetStr(root, "inputs", romChanged ? string.Empty : currentInputs);
            string adapterRaw = GetStr(root, "adapter", romChanged ? string.Empty : currentAdapter).Trim();
            string genreTag = GetStr(root, "genre", string.Empty).Trim();

            MameRomInfo romInfo = ResolveRomInfoWithParentFallback(rom, parentRom, genreTag);
            string resolvedAdapter = string.IsNullOrWhiteSpace(adapterRaw) ? "universal" : adapterRaw;

            // ── OutRun MVP 6-variable extraction & strict sanity validation ──
            bool speedPropPresent = root.TryGetProperty("speed", out _);
            bool curvaturePropPresent = root.TryGetProperty("curvature", out _);
            bool slopePropPresent = root.TryGetProperty("slope", out _);
            bool offroadFlagPresent = root.TryGetProperty("offroad_flag", out _);
            bool crashFlagPresent = root.TryGetProperty("crash_flag", out _);
            bool gearHighPresent = root.TryGetProperty("gear_high", out _);

            bool hasMvpSpeed = TryGetFiniteFloat(root, "speed", out float rawMvpSpeed);
            bool hasMvpCurvature = TryGetFiniteFloat(root, "curvature", out float rawMvpCurvature);
            bool hasMvpSlope = TryGetFiniteFloat(root, "slope", out float rawMvpSlope);

            // Reject non-numeric / NaN-string / null values on explicit MVP motion channels immediately
            if ((speedPropPresent && !hasMvpSpeed) ||
                (curvaturePropPresent && !hasMvpCurvature) ||
                (slopePropPresent && !hasMvpSlope))
            {
                RecordParseError(capturedRaw);
                return false;
            }

            ParseGear(root, out string gearLabel, out bool gearHigh);
            bool inGame = GetBool(root, "in_game", true);
            bool paused = GetBool(root, "paused", false);
            bool offRoadFlag = offroadFlagPresent
                ? GetBool(root, "offroad_flag", false)
                : GetFloat(root, "offroad", 0f) > 0.12f;
            bool crashFlag = crashFlagPresent
                ? GetBool(root, "crash_flag", false)
                : GetFloat(root, "crash", 0f) > 0.12f;

            bool hasOutRunMvpFields = hasMvpSpeed || hasMvpCurvature || hasMvpSlope ||
                                      offroadFlagPresent || crashFlagPresent || gearHighPresent;

            float maxAllowedSpeedKmh = romInfo.Genre.IsFlightGenre() ? 3000f : 1000f;
            float rawSpeedKmh = GetFloat(root, "speed_kmh", -1f);
            if (rawSpeedKmh > maxAllowedSpeedKmh)
                rawSpeedKmh = maxAllowedSpeedKmh;

            var outRunCfg = _getHookSettings().OutRunMvp;
            float mvpSpeed = hasMvpSpeed
                ? rawMvpSpeed
                : (rawSpeedKmh >= 0f
                    ? rawSpeedKmh / System.Math.Max(60f, outRunCfg.MaxSpeedKmh)
                    : GetFloat(root, "speed_norm", 0f));
            float mvpCurvature = hasMvpCurvature
                ? rawMvpCurvature
                : GetFloat(root, "road_curve", 0f);
            float mvpSlope = hasMvpSlope ? rawMvpSlope : 0f;

            if (hasOutRunMvpFields)
            {
                var candidate = new OutRunMvpRawSample(
                    Speed: mvpSpeed,
                    Curvature: mvpCurvature,
                    Slope: mvpSlope,
                    OffRoadFlag: offRoadFlag,
                    CrashFlag: crashFlag,
                    GearHigh: gearHigh,
                    InGame: inGame,
                    Paused: paused);

                if (!OutRunMvpMotionConditioner.TryValidate(candidate, outRunCfg, out _))
                {
                    RecordParseError(capturedRaw);
                    return false;
                }
            }

            bool hasPitch = TryGetFiniteFloat(root, "pitch", out float rawPitch);
            bool hasRoll = TryGetFiniteFloat(root, "roll", out float rawRoll);
            bool hasLean = TryGetFiniteFloat(root, "lean", out float rawLean);

            bool boost = GetBool(root, "boost", false);
            bool turbo = GetBool(root, "turbo", false);

            var pkt = new MamePacket
            {
                Rom = rom,
                ParentRom = parentRom,
                GameName = gameName,
                Adapter = resolvedAdapter,
                GenreTag = genreTag,
                Inputs = inputs,
                InGame = inGame,
                Paused = paused,
                SpeedKmh = rawSpeedKmh,
                SpeedNorm = System.Math.Clamp(GetFloat(root, "speed_norm", hasMvpSpeed ? mvpSpeed : 0f), 0f, 1.5f),
                Steer = System.Math.Clamp(GetFloat(root, "steer", 0f), -1f, 1f),
                Throttle = System.Math.Clamp(GetFloat(root, "throttle", 0f), 0f, 1f),
                Brake = System.Math.Clamp(GetFloat(root, "brake", 0f), 0f, 1f),
                RoadCurve = System.Math.Clamp(GetFloat(root, "road_curve", hasMvpCurvature ? mvpCurvature : 0f), -1f, 1f),
                Gear = gearLabel,
                Skid = System.Math.Clamp(GetFloat(root, "skid", 0f), 0f, 1f),
                OffRoad = System.Math.Clamp(GetFloat(root, "offroad", offRoadFlag ? 1f : 0f), 0f, 1f),
                Crash = System.Math.Clamp(GetFloat(root, "crash", crashFlag ? 1f : 0f), 0f, 1f),
                FfbMotor = System.Math.Clamp(GetFloat(root, "ffb", 0f), 0f, 1f),
                RpmNorm = System.Math.Clamp(GetFloat(root, "rpm_norm", -1f), -1f, 1f),
                Boost = boost,
                Turbo = turbo,
                Pitch = hasPitch ? System.Math.Clamp(rawPitch, -1f, 1f) : 0f,
                Roll = hasRoll ? System.Math.Clamp(rawRoll, -1f, 1f) : 0f,
                Yaw = System.Math.Clamp(GetFloat(root, "yaw", 0f), -1f, 1f),
                Lean = hasLean ? System.Math.Clamp(rawLean, -1f, 1f) : 0f,
                HasPitch = hasPitch,
                HasRoll = hasRoll,
                HasLean = hasLean,
                MotorX = System.Math.Clamp(GetFloat(root, "motor_x", 0f), -1f, 1f),
                MotorY = System.Math.Clamp(GetFloat(root, "motor_y", 0f), -1f, 1f),
                MotorZ = System.Math.Clamp(GetFloat(root, "motor_z", 0f), -1f, 1f),
                Weapons = GetBool(root, "weapons", false),
                Missile = GetBool(root, "missile", false),
                Hit = System.Math.Clamp(GetFloat(root, "hit", 0f), 0f, 1f),
                Siren = GetBool(root, "siren", false),
                HasOutRunMvpFields = hasOutRunMvpFields,
                MvpSpeed = mvpSpeed,
                MvpCurvature = mvpCurvature,
                MvpSlope = mvpSlope,
                OffRoadFlag = offRoadFlag,
                CrashFlag = crashFlag,
                GearHigh = gearHigh
            };

            lock (_sync)
            {
                if (_packetsReceived == 0 ||
                    (_lastPacketUtc != DateTime.MinValue &&
                     (timestampUtc - _lastPacketUtc).TotalSeconds > Safety.UniversalMotionSafetyGuard.StaleHookThresholdSeconds))
                {
                    _wasStale = true;
                }

                _latest = pkt;
                _activeRom = pkt.Rom;
                _activeParentRom = pkt.ParentRom;
                _activeGameName = pkt.GameName;
                _activeRomFamily = romInfo.RomFamily;
                _activeAdapterName = resolvedAdapter;
                _activeRomGenre = romInfo.Genre;
                _activeVehicleName = romInfo.DisplayName;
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
            RecordParseError(capturedRaw);
            return false;
        }
    }

    public TelemetryFrame Sample(float dt) => Sample(dt, DateTime.UtcNow);

    /// <summary>
    /// Samples the latest MAME telemetry at an explicit UTC timestamp (public for deterministic timeout/decay unit testing).
    /// </summary>
    public TelemetryFrame Sample(float dt, DateTime nowUtc)
    {
        dt = System.Math.Clamp(float.IsFinite(dt) ? dt : 0.016f, 0.001f, 0.1f);
        _simTime += dt;

        MamePacket pkt;
        bool connected;
        double packetAgeSec;
        lock (_sync)
        {
            pkt = _latest;
            packetAgeSec = _lastPacketUtc == DateTime.MinValue
                ? double.PositiveInfinity
                : System.Math.Max(0.0, (nowUtc - _lastPacketUtc).TotalSeconds);
            connected = _clientConnected &&
                        _lastPacketUtc != DateTime.MinValue &&
                        packetAgeSec < TimeoutSeconds;
            if (!connected)
                _packetTimestamps.Clear();
        }

        var hookSettings = _getHookSettings();
        int port = hookSettings.MameTcpPort;
        if (!connected)
        {
            ResetKinematicsState(0.0);
            _lastSampledRom = string.Empty;
            return new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameTcpHook,
                Genre = GameGenre.ArcadeRacing,
                IsSessionRunning = false,
                IsSessionPaused = true,
                IsDataValid = false,
                StatusMessage = $"Listening on TCP 127.0.0.1:{port} — launch MAME with '-plugin simhub_bridge'",
                VehicleName = "MAME Arcade Cab",
                VehicleId = "mame_generic"
            };
        }

        MameRomInfo romInfo = MameRomCatalog.Resolve(pkt.Rom, pkt.GenreTag);
        if (!string.Equals(_lastSampledRom, pkt.Rom, StringComparison.OrdinalIgnoreCase))
        {
            _lastSampledRom = pkt.Rom;
            ResetKinematicsState(romInfo.Genre.IsFlightGenre() ? 500.0 : 0.0);
        }

        // OutRun / Turbo OutRun 6-variable MVP conditioned motion profile (handles active, zero-speed, pause/attract, and stale-stream smooth decay)
        var outRunCfg = hookSettings.OutRunMvp;
        if (outRunCfg.Enabled && pkt.HasOutRunMvpFields && romInfo.RomFamily is "outrun" or "toutrun")
        {
            return SampleOutRunMvp(dt, pkt, romInfo, packetAgeSec, outRunCfg);
        }

        if (!pkt.InGame || pkt.Paused)
        {
            ResetKinematicsState(romInfo.Genre.IsFlightGenre() ? _posU : 0.0);
            return new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameTcpHook,
                Genre = romInfo.Genre,
                IsSessionRunning = false,
                IsSessionPaused = true,
                IsDataValid = true,
                StatusMessage = pkt.Paused
                    ? $"MAME Paused ({pkt.Rom})"
                    : $"MAME Connected ({pkt.Rom}) — Attract / Menu",
                YawDegrees = SanitizeFinite(_headingDeg, 0f),
                PositionNorth = SanitizeFinite(_posN, 0.0),
                PositionEast = SanitizeFinite(_posE, 0.0),
                PositionUp = SanitizeFinite(_posU, 0.0),
                EngineMaxRpm = romInfo.MaxRpm,
                Gear = string.IsNullOrWhiteSpace(pkt.Gear) ? "1" : pkt.Gear,
                VehicleName = romInfo.DisplayName,
                VehicleId = romInfo.VehicleId
            };
        }

        // If a non-OutRun MAME stream stalls (> 0.45 s), hold heading/position integration instead of drifting
        // blindly while UniversalMotionSafetyGuard smoothly decays the rig to flat.
        if (packetAgeSec > Safety.UniversalMotionSafetyGuard.StaleHookThresholdSeconds)
        {
            _wasStale = true;
            return new TelemetryFrame
            {
                SourceMode = TelemetrySourceMode.MameTcpHook,
                Genre = romInfo.Genre,
                DirectStickAngles = true,
                IsSessionRunning = true,
                IsSessionPaused = false,
                IsDataValid = true,
                StatusMessage = $"MAME Stream Stale ({pkt.Rom}) — Decaying to flat",
                YawDegrees = SanitizeFinite(_headingDeg, 0f),
                PitchDegrees = SanitizeFinite(_smoothPitchDeg, 0f),
                RollDegrees = SanitizeFinite(_smoothRollDeg, 0f),
                PositionNorth = SanitizeFinite(_posN, 0.0),
                PositionEast = SanitizeFinite(_posE, 0.0),
                PositionUp = SanitizeFinite(_posU, 0.0),
                EngineMaxRpm = romInfo.MaxRpm,
                Gear = string.IsNullOrWhiteSpace(pkt.Gear) ? "1" : pkt.Gear,
                VehicleName = romInfo.DisplayName,
                VehicleId = romInfo.VehicleId,
                PacketAgeSeconds = double.IsFinite(packetAgeSec) ? packetAgeSec : 0.0
            };
        }

        bool resumingFromStale = _wasStale;
        _wasStale = false;

        var frame = romInfo.Genre switch
        {
            GameGenre.ArcadeMotorcycle => SampleArcadeMotorcycle(dt, pkt, romInfo, resumingFromStale),
            GameGenre.CombatJet or GameGenre.SpaceFlight => SampleFlightOrSpace(dt, pkt, romInfo, resumingFromStale),
            _ => SampleArcadeRacing(dt, pkt, romInfo, resumingFromStale)
        };
        return frame with { PacketAgeSeconds = double.IsFinite(packetAgeSec) ? packetAgeSec : 0.0 };
    }

    private TelemetryFrame SampleOutRunMvp(
        float dt,
        MamePacket pkt,
        MameRomInfo rom,
        double packetAgeSec,
        OutRunMotionProfileSettings cfg)
    {
        float staleTimeout = System.Math.Clamp(cfg.StaleStreamTimeoutSeconds, 0.05f, 1.90f);
        bool streamFresh = packetAgeSec <= staleTimeout;

        var rawSample = new OutRunMvpRawSample(
            Speed: pkt.MvpSpeed,
            Curvature: pkt.MvpCurvature,
            Slope: pkt.MvpSlope,
            OffRoadFlag: pkt.OffRoadFlag,
            CrashFlag: pkt.CrashFlag,
            GearHigh: pkt.GearHigh,
            InGame: pkt.InGame,
            Paused: pkt.Paused,
            Throttle: pkt.Throttle,
            Brake: pkt.Brake,
            Skid: pkt.Skid,
            ExactSpeedKmh: pkt.SpeedKmh,
            ExactRpmNorm: pkt.RpmNorm);

        OutRunMvpConditionedOutput conditioned = _outrunConditioner.Step(
            rawSample,
            dt,
            streamFresh,
            cfg,
            crashMotionScale: GetCrashMotionScale(),
            skidMotionScale: GetSkidMotionScale(),
            shiftMotionScale: GetShiftMotionScale());
        lock (_sync)
            _latestOutRunConditioned = conditioned;

        float pitchRate = System.Math.Clamp((conditioned.PitchDegrees - _smoothPitchDeg) / dt, -500f, 500f);
        float rollRate = System.Math.Clamp((conditioned.RollDegrees - _smoothRollDeg) / dt, -500f, 500f);
        _smoothPitchDeg = conditioned.PitchDegrees;
        _smoothRollDeg = conditioned.RollDegrees;

        float speedMps = conditioned.SpeedKmh / 3.6f;
        _prevSpeedMps = speedMps;
        _headingDeg = AngleMath.Wrap360(_headingDeg + conditioned.YawRateDegPerSec * dt);
        float yawRad = _headingDeg * AngleMath.DegToRad;
        _posN += MathF.Cos(yawRad) * speedMps * dt;
        _posE += MathF.Sin(yawRad) * speedMps * dt;
        _posU = 0.0;

        bool sessionActive = pkt.InGame && !pkt.Paused;
        bool boost = pkt.Boost || pkt.Turbo;
        float skid = !conditioned.IsDecayingToFlat ? pkt.Skid : 0f;
        bool isSkidding = skid > 0.15f;

        string status;
        if (pkt.Paused)
            status = $"MAME Paused ({pkt.Rom}) — Decaying to flat";
        else if (!pkt.InGame)
            status = $"MAME Connected ({pkt.Rom}) — Attract / Menu (Decaying to flat)";
        else if (!streamFresh)
            status = $"MAME Stream Stale ({pkt.Rom}) — Decaying to flat";
        else
            status = $"MAME OutRun MVP: {rom.DisplayName} ({pkt.Rom}) | {conditioned.SpeedKmh:F0} km/h | Gear {(conditioned.GearHigh ? "HIGH" : "LOW")}" +
                     $"{(boost ? " [TURBO]" : "")}" +
                     $"{(conditioned.ShiftKickActive ? " [SHIFT]" : "")}" +
                     $"{(conditioned.OffRoadIntensity > 0.05f ? " [OFF-ROAD]" : "")}" +
                     $"{(conditioned.CrashImpact > 0.05f ? " [CRASH]" : "")}" +
                     $"{(conditioned.IsDecayingToFlat ? " [IDLE]" : "")}";

        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.MameTcpHook,
            Genre = GameGenre.ArcadeRacing,
            DirectStickAngles = true,
            IsSessionRunning = sessionActive,
            IsSessionPaused = !sessionActive,
            IsDataValid = true,
            StatusMessage = status,
            YawDegrees = SanitizeFinite(_headingDeg, 0f),
            PitchDegrees = SanitizeFinite(conditioned.PitchDegrees, 0f),
            RollDegrees = SanitizeFinite(conditioned.RollDegrees, 0f),
            YawRateDegPerSec = SanitizeFinite(conditioned.YawRateDegPerSec, 0f),
            PitchRateDegPerSec = SanitizeFinite(pitchRate, 0f),
            RollRateDegPerSec = SanitizeFinite(rollRate, 0f),
            LocalSurgeMs2 = SanitizeFinite(conditioned.LocalSurgeMs2, 0f),
            LocalSwayMs2 = SanitizeFinite(conditioned.LocalSwayMs2, 0f),
            LocalHeaveMs2 = SanitizeFinite(conditioned.LocalHeaveMs2, 0f),
            LocalVelocityForwardMps = SanitizeFinite(speedMps, 0f),
            LocalVelocityLateralMps = isSkidding ? SanitizeFinite(MathF.Sign(conditioned.SwayNorm) * skid * speedMps * 0.20f, 0f) : 0f,
            PositionNorth = SanitizeFinite(_posN, 0.0),
            PositionEast = SanitizeFinite(_posE, 0.0),
            PositionUp = 0.0,
            SpeedKmh = SanitizeFinite(conditioned.SpeedKmh, 0f),
            Throttle = SanitizeFinite(pkt.Throttle, 0f),
            Brake = SanitizeFinite(pkt.Brake, 0f),
            BoostActive = boost,
            DriftActive = isSkidding,
            SkidIntensity = SanitizeFinite(skid, 0f),
            OffRoadIntensity = SanitizeFinite(conditioned.OffRoadIntensity, 0f),
            CrashImpact = SanitizeFinite(conditioned.CrashImpact, 0f),
            ShiftKickImpulse = SanitizeFinite(conditioned.ShiftKickImpulse, 0f),
            HitImpactIntensity = 0f, // Single crash channel (CrashImpact) — prevents double-firing Motion + ButtKicker crash impulses!
            BoostLevel = SanitizeFinite(conditioned.ShiftKickActive ? 1.0f : skid, 0f),
            EngineRpm = System.Math.Clamp(SanitizeFinite(conditioned.EngineRpm, 950f), 900f, rom.MaxRpm),
            EngineMaxRpm = rom.MaxRpm,
            Gear = conditioned.Gear,
            VehicleName = rom.DisplayName,
            VehicleId = rom.VehicleId,
            PacketAgeSeconds = double.IsFinite(packetAgeSec) ? packetAgeSec : 0.0
        };
    }

    private TelemetryFrame SampleArcadeRacing(float dt, MamePacket pkt, MameRomInfo rom, bool resumingFromStale)
    {
        bool boost = pkt.Boost || pkt.Turbo;
        float crash = System.Math.Max(pkt.Crash, pkt.Hit);
        float crashScale = GetCrashMotionScale();
        float skidScale = GetSkidMotionScale();

        float speedKmh = pkt.SpeedKmh >= 0f
            ? pkt.SpeedKmh
            : System.Math.Clamp(pkt.SpeedNorm, 0f, 1.25f) * rom.MaxSpeedKmh;
        speedKmh = System.Math.Clamp(SanitizeFinite(speedKmh, 0f), 0f, 1000f);
        float speedNorm = System.Math.Clamp(speedKmh / System.Math.Max(60f, rom.MaxSpeedKmh), 0f, 1.25f);
        float speedMps = speedKmh / 3.6f;

        // Longitudinal acceleration (Surge) + braking pitch dive / throttle squat / turbo kick
        // MED-7 fix: re-anchor baseline cleanly when resuming after a stale stall (> 0.45 s) so speed delta never spikes!
        float rawAccelMs2 = resumingFromStale ? 0f : (speedMps - _prevSpeedMps) / dt;
        _prevSpeedMps = speedMps;

        float accelHint = (pkt.Throttle * 9.5f) - (pkt.Brake * 15.0f) + (boost ? 9.0f : 0f);
        float surgeMs2 = rawAccelMs2 * 0.65f + accelHint * 0.35f;
        if (crash > 0.05f && crashScale > 0.005f)
            surgeMs2 -= crash * 18f * crashScale;
        surgeMs2 = System.Math.Clamp(surgeMs2, -24f, 22f);

        // Lateral cornering force: steering + road curve centrifuge + optional cabinet bank motor fusion
        float steerWithMotor = System.Math.Clamp(pkt.Steer + pkt.MotorX * 0.25f, -1.25f, 1.25f);
        float lateralTurn = System.Math.Clamp(steerWithMotor - pkt.RoadCurve * 0.75f, -1.5f, 1.5f);
        float cornerFactor = speedNorm * speedNorm; // G-force scales quadratically with speed

        // Automatic skid detection fallback if ROM only gives steer/speed without explicit skid flag
        float inferredSkid = (speedNorm > 0.52f && MathF.Abs(lateralTurn) > 0.68f)
            ? System.Math.Clamp((MathF.Abs(lateralTurn) - 0.68f) * 2.2f * speedNorm, 0f, 1f)
            : 0f;
        float skid = System.Math.Max(pkt.Skid, inferredSkid);
        bool isSkidding = skid > 0.15f;

        // Skid reacts with rear-end traction-loss yaw + lateral shudder
        float skidJitter = isSkidding && skidScale > 0.005f ? MathF.Sin(_simTime * 38f) * skid * 4.5f * skidScale : 0f;
        float swayMs2 = (lateralTurn * cornerFactor * 16.5f) + skidJitter;
        float yawRate = lateralTurn * speedNorm * 68f + (isSkidding && skidScale > 0.005f ? MathF.Sign(lateralTurn) * skid * 42f * skidScale : 0f);
        _headingDeg = AngleMath.Wrap360(_headingDeg + yawRate * dt);

        // Car body pitch (+nose down under braking, -nose up under acceleration) & roll (+tilt right on left turn)
        // MED-7 fix: clamp derived racing Euler rates to ±500 deg/s (and 0 on stale resume) so hard arcade reversals
        // never exceed UniversalMotionSafetyGuard's 2000 deg/s sanity ceiling!
        float pitchDeg = System.Math.Clamp(-surgeMs2 * 0.48f + pkt.MotorY * 4.5f, -14f, 14f);
        float rollDeg = System.Math.Clamp(-lateralTurn * cornerFactor * 13.5f + pkt.MotorX * 3.5f, -18f, 18f);
        float pitchRate = resumingFromStale ? 0f : System.Math.Clamp((pitchDeg - _smoothPitchDeg) / dt, -500f, 500f);
        float rollRate = resumingFromStale ? 0f : System.Math.Clamp((rollDeg - _smoothRollDeg) / dt, -500f, 500f);
        _smoothPitchDeg = pitchDeg;
        _smoothRollDeg = rollDeg;

        // Heave from off-road gravel, FFB motor shakes, crash bumps, cabinet motor_z, and subtle high-speed road surface
        float offroadBump = pkt.OffRoad * (MathF.Sin(_simTime * 42f) * 5.5f + MathF.Cos(_simTime * 27f) * 3.0f);
        float ffbBump = pkt.FfbMotor * MathF.Sin(_simTime * 34f) * 4.0f;
        float crashBump = crashScale > 0.005f ? crash * 12.0f * MathF.Sin(_simTime * 55f) * crashScale : 0f;
        float motorBump = pkt.MotorZ * 3.5f;
        float speedSurface = speedNorm * 0.85f * MathF.Sin(_simTime * (14f + speedNorm * 28f));
        float heaveMs2 = offroadBump + ffbBump + crashBump + motorBump + speedSurface;

        float rpm = pkt.RpmNorm >= 0f
            ? 1200f + pkt.RpmNorm * (rom.MaxRpm - 1200f)
            : 1200f + speedNorm * (rom.MaxRpm - 1800f) + (isSkidding ? 900f * skid : 0f) + (boost ? 700f : 0f);

        float yawRad = _headingDeg * AngleMath.DegToRad;
        _posN += MathF.Cos(yawRad) * speedMps * dt;
        _posE += MathF.Sin(yawRad) * speedMps * dt;
        _posU = 0.0;

        string status = $"MAME Live: {rom.DisplayName} ({pkt.Rom}) | {speedKmh:F0} km/h" +
                        $"{(boost ? " [TURBO]" : "")}" +
                        $"{(pkt.Siren ? " [SIREN]" : "")}" +
                        $"{(isSkidding ? " [SKID]" : "")}" +
                        $"{(pkt.OffRoad > 0.1f ? " [OFF-ROAD]" : "")}";

        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.MameTcpHook,
            Genre = GameGenre.ArcadeRacing,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            StatusMessage = status,
            YawDegrees = SanitizeFinite(_headingDeg, 0f),
            PitchDegrees = SanitizeFinite(pitchDeg, 0f),
            RollDegrees = SanitizeFinite(rollDeg, 0f),
            YawRateDegPerSec = SanitizeFinite(yawRate, 0f),
            PitchRateDegPerSec = SanitizeFinite(pitchRate, 0f),
            RollRateDegPerSec = SanitizeFinite(rollRate, 0f),
            LocalSurgeMs2 = SanitizeFinite(surgeMs2, 0f),
            LocalSwayMs2 = SanitizeFinite(swayMs2, 0f),
            LocalHeaveMs2 = SanitizeFinite(heaveMs2, 0f),
            LocalVelocityForwardMps = SanitizeFinite(speedMps, 0f),
            LocalVelocityLateralMps = isSkidding ? SanitizeFinite(MathF.Sign(lateralTurn) * skid * speedMps * 0.25f, 0f) : 0f,
            PositionNorth = SanitizeFinite(_posN, 0.0),
            PositionEast = SanitizeFinite(_posE, 0.0),
            PositionUp = 0.0,
            SpeedKmh = SanitizeFinite(speedKmh, 0f),
            Throttle = SanitizeFinite(pkt.Throttle, 0f),
            Brake = SanitizeFinite(pkt.Brake, 0f),
            BoostActive = boost,
            DriftActive = isSkidding,
            SkidIntensity = SanitizeFinite(skid, 0f),
            OffRoadIntensity = SanitizeFinite(System.Math.Max(pkt.OffRoad, pkt.FfbMotor * 0.7f), 0f),
            CrashImpact = SanitizeFinite(crash, 0f),
            HitImpactIntensity = SanitizeFinite(pkt.Hit, 0f),
            BoostLevel = SanitizeFinite(skid, 0f),
            EngineRpm = System.Math.Clamp(SanitizeFinite(rpm, 900f), 900f, rom.MaxRpm),
            EngineMaxRpm = rom.MaxRpm,
            Gear = string.IsNullOrWhiteSpace(pkt.Gear) ? "1" : pkt.Gear,
            VehicleName = rom.DisplayName,
            VehicleId = rom.VehicleId
        };
    }

    private TelemetryFrame SampleArcadeMotorcycle(float dt, MamePacket pkt, MameRomInfo rom, bool resumingFromStale)
    {
        bool turbo = pkt.Boost || pkt.Turbo;
        float crash = System.Math.Max(pkt.Crash, pkt.Hit);
        float crashScale = GetCrashMotionScale();
        float skidScale = GetSkidMotionScale();

        float speedKmh = pkt.SpeedKmh >= 0f
            ? pkt.SpeedKmh
            : System.Math.Clamp(pkt.SpeedNorm, 0f, 1.25f) * rom.MaxSpeedKmh;
        speedKmh = System.Math.Clamp(SanitizeFinite(speedKmh, 0f), 0f, 1000f);
        float speedNorm = System.Math.Clamp(speedKmh / System.Math.Max(60f, rom.MaxSpeedKmh), 0f, 1.25f);
        float speedMps = speedKmh / 3.6f;

        // Longitudinal surge: crisp sportbike acceleration + turbo wheelie surge + front-fork braking dive
        float rawAccelMs2 = resumingFromStale ? 0f : (speedMps - _prevSpeedMps) / dt;
        _prevSpeedMps = speedMps;

        float accelHint = (pkt.Throttle * 11.0f) - (pkt.Brake * 16.5f) + (turbo ? 10.5f : 0f);
        float surgeMs2 = rawAccelMs2 * 0.60f + accelHint * 0.40f;
        if (crash > 0.05f && crashScale > 0.005f)
            surgeMs2 -= crash * 18f * crashScale;
        surgeMs2 = System.Math.Clamp(surgeMs2, -24f, 24f);

        // Motorcycle lean-angle roll (bike leans INTO turn: +lean = +RollDegrees right) + counter-lean lateral G
        float rawLeanInput = pkt.HasLean
            ? pkt.Lean
            : (pkt.HasRoll && MathF.Abs(pkt.Roll) > 0.001f ? pkt.Roll : pkt.Steer);
        float leanWithMotor = System.Math.Clamp(rawLeanInput + pkt.MotorX * 0.35f, -1.25f, 1.25f);
        float lateralTurn = System.Math.Clamp(leanWithMotor - pkt.RoadCurve * 0.55f, -1.5f, 1.5f);
        float cornerFactor = speedNorm * speedNorm;

        float targetLeanDeg = System.Math.Clamp(leanWithMotor * (8f + 22f * speedNorm), -32f, 32f);
        float leanAlpha = 1f - MathF.Exp(-14f * dt);
        float nextLeanDeg = _smoothLeanDeg + (targetLeanDeg - _smoothLeanDeg) * leanAlpha;
        float rollRate = resumingFromStale ? 0f : System.Math.Clamp((nextLeanDeg - _smoothLeanDeg) / dt, -500f, 500f);
        _smoothLeanDeg = nextLeanDeg;
        _smoothRollDeg = nextLeanDeg;

        // Counter-lean lateral G: leaning into the corner balances part of the centrifugal force, leaving crisp corner bite
        float inferredSkid = (speedNorm > 0.58f && MathF.Abs(lateralTurn) > 0.78f)
            ? System.Math.Clamp((MathF.Abs(lateralTurn) - 0.78f) * 2.1f * speedNorm, 0f, 1f)
            : 0f;
        float skid = System.Math.Max(pkt.Skid, inferredSkid);
        bool isSkidding = skid > 0.15f;

        float skidJitter = isSkidding && skidScale > 0.005f ? MathF.Sin(_simTime * 40f) * skid * 3.8f * skidScale : 0f;
        float leanCounterG = (nextLeanDeg / 32f) * 4.5f * speedNorm;
        float swayMs2 = System.Math.Clamp((lateralTurn * cornerFactor * 14.5f) - leanCounterG + skidJitter, -20f, 20f);
        float yawRate = lateralTurn * speedNorm * 62f + (isSkidding && skidScale > 0.005f ? MathF.Sign(lateralTurn) * skid * 28f * skidScale : 0f);
        _headingDeg = AngleMath.Wrap360(_headingDeg + yawRate * dt);

        // Wheelie pitch (-nose up under turbo/hard accel) + front-fork nose dive (+nose down on braking) + handlebar pull (pitch)
        float wheelieBias = (turbo ? -6.5f : 0f) + (pkt.Throttle > 0.75f && speedNorm < 0.75f ? -2.8f * pkt.Throttle : 0f);
        float riderPitch = pkt.HasPitch ? pkt.Pitch * 8.0f : 0f;
        float targetPitchDeg = System.Math.Clamp(-surgeMs2 * 0.55f + wheelieBias + riderPitch + pkt.MotorY * 5.0f, -18f, 16f);
        float pitchAlpha = 1f - MathF.Exp(-14f * dt);
        float nextPitchDeg = _smoothPitchDeg + (targetPitchDeg - _smoothPitchDeg) * pitchAlpha;
        float pitchRate = resumingFromStale ? 0f : System.Math.Clamp((nextPitchDeg - _smoothPitchDeg) / dt, -500f, 500f);
        _smoothPitchDeg = nextPitchDeg;

        // Road & off-road / motocross jump heave
        float offroadBump = pkt.OffRoad * (MathF.Sin(_simTime * 46f) * 6.2f + MathF.Cos(_simTime * 31f) * 3.4f);
        float ffbBump = pkt.FfbMotor * MathF.Sin(_simTime * 36f) * 3.8f;
        float crashBump = crashScale > 0.005f ? crash * 13.0f * MathF.Sin(_simTime * 55f) * crashScale : 0f;
        float jumpHeave = pkt.MotorZ * 5.0f;
        float speedSurface = speedNorm * 0.95f * MathF.Sin(_simTime * (16f + speedNorm * 32f));
        float heaveMs2 = offroadBump + ffbBump + crashBump + jumpHeave + speedSurface;

        // High-RPM sportbike / dirt-bike engine (11,500 - 13,500 RPM band)
        float maxBikeRpm = System.Math.Clamp(rom.MaxRpm, 11000f, 14000f);
        float rpm = pkt.RpmNorm >= 0f
            ? 1800f + pkt.RpmNorm * (maxBikeRpm - 1800f)
            : 1800f + speedNorm * (maxBikeRpm - 2600f) + (turbo ? 1200f : 0f) + (isSkidding ? 700f * skid : 0f);

        float yawRad = _headingDeg * AngleMath.DegToRad;
        _posN += MathF.Cos(yawRad) * speedMps * dt;
        _posE += MathF.Sin(yawRad) * speedMps * dt;
        _posU = 0.0;

        string status = $"MAME Live: {rom.DisplayName} ({pkt.Rom}) | {speedKmh:F0} km/h | Lean {nextLeanDeg:F0}°" +
                        $"{(turbo ? " [TURBO]" : "")}" +
                        $"{(isSkidding ? " [SLIP]" : "")}" +
                        $"{(pkt.OffRoad > 0.1f ? " [OFF-ROAD]" : "")}";

        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.MameTcpHook,
            Genre = GameGenre.ArcadeMotorcycle,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            StatusMessage = status,
            YawDegrees = SanitizeFinite(_headingDeg, 0f),
            PitchDegrees = SanitizeFinite(nextPitchDeg, 0f),
            RollDegrees = SanitizeFinite(nextLeanDeg, 0f),
            YawRateDegPerSec = SanitizeFinite(yawRate, 0f),
            PitchRateDegPerSec = SanitizeFinite(pitchRate, 0f),
            RollRateDegPerSec = SanitizeFinite(rollRate, 0f),
            LocalSurgeMs2 = SanitizeFinite(surgeMs2, 0f),
            LocalSwayMs2 = SanitizeFinite(swayMs2, 0f),
            LocalHeaveMs2 = SanitizeFinite(heaveMs2, 0f),
            LocalVelocityForwardMps = SanitizeFinite(speedMps, 0f),
            LocalVelocityLateralMps = isSkidding ? SanitizeFinite(MathF.Sign(lateralTurn) * skid * speedMps * 0.20f, 0f) : 0f,
            PositionNorth = SanitizeFinite(_posN, 0.0),
            PositionEast = SanitizeFinite(_posE, 0.0),
            PositionUp = 0.0,
            SpeedKmh = SanitizeFinite(speedKmh, 0f),
            Throttle = SanitizeFinite(pkt.Throttle, 0f),
            Brake = SanitizeFinite(pkt.Brake, 0f),
            BoostActive = turbo,
            DriftActive = isSkidding,
            SkidIntensity = SanitizeFinite(skid, 0f),
            OffRoadIntensity = SanitizeFinite(System.Math.Max(pkt.OffRoad, pkt.FfbMotor * 0.7f), 0f),
            CrashImpact = SanitizeFinite(crash, 0f),
            HitImpactIntensity = SanitizeFinite(pkt.Hit, 0f),
            BoostLevel = SanitizeFinite(turbo ? 1.0f : skid, 0f),
            EngineRpm = System.Math.Clamp(SanitizeFinite(rpm, 1400f), 1400f, maxBikeRpm),
            EngineMaxRpm = maxBikeRpm,
            Gear = string.IsNullOrWhiteSpace(pkt.Gear) ? "1" : pkt.Gear,
            VehicleName = rom.DisplayName,
            VehicleId = rom.VehicleId
        };
    }

    private TelemetryFrame SampleFlightOrSpace(float dt, MamePacket pkt, MameRomInfo rom, bool resumingFromStale)
    {
        bool isJet = rom.Genre == GameGenre.CombatJet;
        bool afterburner = pkt.Boost || pkt.Turbo;
        float hitImpact = System.Math.Max(pkt.Hit, pkt.Crash);

        // Fuse flight stick/yoke inputs with moving-cabinet hydraulic motor axes (motor_x=roll, motor_y=pitch, motor_z=yaw/heave)
        float stickRoll = pkt.HasRoll ? pkt.Roll : pkt.Steer;
        float stickPitch = pkt.Pitch;
        float stickYaw = pkt.Yaw;

        float fusedRoll = FuseAxisWithCabinetMotor(stickRoll, pkt.MotorX);
        float fusedPitch = FuseAxisWithCabinetMotor(stickPitch, pkt.MotorY);
        float fusedYaw = FuseAxisWithCabinetMotor(stickYaw, pkt.MotorZ * 0.65f);

        float maxPitchDeg = isJet ? 30f : 26f;
        float maxRollDeg = isJet ? 34f : 28f;

        float targetPitchDeg = System.Math.Clamp(fusedPitch * maxPitchDeg, -42f, 42f);
        float targetRollDeg = System.Math.Clamp(fusedRoll * maxRollDeg, -45f, 45f);

        float attAlpha = 1f - MathF.Exp(-12f * dt);
        float nextPitchDeg = _smoothPitchDeg + (targetPitchDeg - _smoothPitchDeg) * attAlpha;
        float nextRollDeg = _smoothRollDeg + (targetRollDeg - _smoothRollDeg) * attAlpha;
        float pitchRate = resumingFromStale ? 0f : System.Math.Clamp((nextPitchDeg - _smoothPitchDeg) / dt, -500f, 500f);
        float rollRate = resumingFromStale ? 0f : System.Math.Clamp((nextRollDeg - _smoothRollDeg) / dt, -500f, 500f);
        _smoothPitchDeg = nextPitchDeg;
        _smoothRollDeg = nextRollDeg;

        // Smooth continuous heading driven by bank angle + rudder/yaw
        float targetYawRate = (fusedYaw * 65f) + (nextRollDeg * 1.15f);
        float yawAlpha = 1f - MathF.Exp(-8f * dt);
        _smoothYawRate += (targetYawRate - _smoothYawRate) * yawAlpha;
        _headingDeg = AngleMath.Wrap360(_headingDeg + _smoothYawRate * dt);

        // Airspeed / space speed: arcade flight games cruise forward continuously even without a dedicated throttle lever
        float speedKmh;
        if (pkt.SpeedKmh >= 0f)
        {
            speedKmh = pkt.SpeedKmh;
        }
        else if (pkt.SpeedNorm > 0.001f)
        {
            speedKmh = System.Math.Clamp(pkt.SpeedNorm, 0f, 1.35f) * rom.MaxSpeedKmh;
        }
        else
        {
            float cruiseNorm = 0.45f + pkt.Throttle * 0.40f + (afterburner ? 0.25f : 0f) - (pkt.Brake * 0.20f);
            speedKmh = System.Math.Clamp(cruiseNorm, 0.20f, 1.35f) * rom.MaxSpeedKmh;
        }
        speedKmh = System.Math.Clamp(SanitizeFinite(speedKmh, rom.MaxSpeedKmh * 0.5f), 0f, 3000f);
        float speedNorm = System.Math.Clamp(speedKmh / System.Math.Max(200f, rom.MaxSpeedKmh), 0f, 1.35f);
        float speedMps = speedKmh / 3.6f;

        float rawAccelMs2 = resumingFromStale ? 0f : (speedMps - _prevSpeedMps) / dt;
        _prevSpeedMps = speedMps;

        // Smooth continuous world position & altitude
        float pitchRad = nextPitchDeg * AngleMath.DegToRad;
        float yawRad = _headingDeg * AngleMath.DegToRad;
        float horizMps = MathF.Cos(pitchRad) * speedMps;
        float vertMps = -MathF.Sin(pitchRad) * speedMps; // SimHub: -PitchDegrees is nose UP -> positive climb
        _posN += MathF.Cos(yawRad) * horizMps * dt;
        _posE += MathF.Sin(yawRad) * horizMps * dt;
        _posU = System.Math.Clamp(_posU + vertMps * dt, 20.0, 25000.0);

        // High-G sustained pull-up / bank Gs + afterburner surge + hydraulic heave
        float normPitch = nextPitchDeg / System.Math.Max(15f, maxPitchDeg);
        float normRoll = nextRollDeg / System.Math.Max(15f, maxRollDeg);
        float speedFactor = System.Math.Clamp(0.45f + speedNorm * 0.65f, 0.45f, 1.35f);

        float surgeMs2 = System.Math.Clamp(
            (rawAccelMs2 * 0.18f) + (pkt.Throttle * 4.5f) - (pkt.Brake * 9.0f) + (afterburner ? 11.5f : 0f) - (pkt.Crash * 14f),
            -24f, 24f);

        // Pulling nose up (-normPitch) generates strong positive vertical G (+Heave)
        float heaveMs2 = System.Math.Clamp(
            (-normPitch * (isJet ? 15.0f : 11.5f) * speedFactor) +
            (pkt.MotorZ * 4.5f) +
            (pkt.FfbMotor * MathF.Sin(_simTime * 32f) * 3.5f),
            -26f, 26f);

        float swayMs2 = System.Math.Clamp(
            (normRoll * (isJet ? 9.5f : 8.0f) * speedFactor) - (fusedYaw * 7.5f * speedFactor),
            -22f, 22f);

        // High-G aerodynamic / turn buffet
        float pullExcess = MathF.Max(MathF.Abs(normPitch) - 0.62f, MathF.Abs(normRoll) - 0.72f);
        float highGBuffet = pullExcess > 0f ? System.Math.Clamp(pullExcess * 2.6f, 0f, 1f) : 0f;
        float buffetIntensity = System.Math.Clamp(MathF.Max(pkt.OffRoad, MathF.Max(highGBuffet, pkt.FfbMotor * 0.5f)), 0f, 1f);

        // Effective throttle & turbine/engine RPM (never stalls at 0 in auto-scrolling arcade shooters)
        float effectiveThrottle = pkt.Throttle > 0.01f
            ? pkt.Throttle
            : System.Math.Clamp(0.35f + speedNorm * 0.55f + (afterburner ? 0.10f : 0f), 0f, 1f);

        float rpm = pkt.RpmNorm >= 0f
            ? 1500f + pkt.RpmNorm * (rom.MaxRpm - 1500f)
            : System.Math.Clamp(1800f + effectiveThrottle * (rom.MaxRpm * 0.72f) + (afterburner ? rom.MaxRpm * 0.15f : 0f), 1200f, rom.MaxRpm * 0.92f);

        string status = $"MAME Live: {rom.DisplayName} ({pkt.Rom}) | {speedKmh:F0} km/h" +
                        $"{(afterburner ? " [AFTERBURNER]" : "")}" +
                        $"{(pkt.Weapons ? " [GUNS]" : "")}" +
                        $"{(pkt.Missile ? " [MISSILE]" : "")}" +
                        $"{(hitImpact > 0.1f ? " [HIT]" : "")}";

        return new TelemetryFrame
        {
            SourceMode = TelemetrySourceMode.MameTcpHook,
            Genre = rom.Genre,
            DirectStickAngles = true,
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            StatusMessage = status,
            YawDegrees = SanitizeFinite(_headingDeg, 0f),
            PitchDegrees = SanitizeFinite(nextPitchDeg, 0f),
            RollDegrees = SanitizeFinite(nextRollDeg, 0f),
            YawRateDegPerSec = SanitizeFinite(_smoothYawRate, 0f),
            PitchRateDegPerSec = SanitizeFinite(pitchRate, 0f),
            RollRateDegPerSec = SanitizeFinite(rollRate, 0f),
            LocalSurgeMs2 = SanitizeFinite(surgeMs2, 0f),
            LocalSwayMs2 = SanitizeFinite(swayMs2, 0f),
            LocalHeaveMs2 = SanitizeFinite(heaveMs2, 0f),
            LocalVelocityForwardMps = SanitizeFinite(speedMps, 0f),
            LocalVelocityLateralMps = 0f,
            LocalVelocityUpMps = SanitizeFinite(vertMps, 0f),
            PositionNorth = SanitizeFinite(_posN, 0.0),
            PositionEast = SanitizeFinite(_posE, 0.0),
            PositionUp = SanitizeFinite(_posU, 500.0),
            SpeedKmh = SanitizeFinite(speedKmh, 0f),
            Throttle = SanitizeFinite(effectiveThrottle, 0f),
            Brake = SanitizeFinite(pkt.Brake, 0f),
            BoostActive = afterburner,
            DriftActive = false,
            SkidIntensity = 0f,
            OffRoadIntensity = SanitizeFinite(buffetIntensity, 0f),
            CrashImpact = SanitizeFinite(hitImpact, 0f),
            HitImpactIntensity = SanitizeFinite(hitImpact, 0f),
            WeaponsFiring = pkt.Weapons,
            MissileFired = pkt.Missile,
            BoostLevel = SanitizeFinite(afterburner ? 1.0f : System.Math.Clamp(speedNorm, 0f, 1f), 0f),
            EngineRpm = System.Math.Clamp(SanitizeFinite(rpm, 1500f), 1200f, rom.MaxRpm),
            EngineMaxRpm = rom.MaxRpm,
            Gear = afterburner ? "2" : (string.IsNullOrWhiteSpace(pkt.Gear) ? "1" : pkt.Gear),
            VehicleName = rom.DisplayName,
            VehicleId = rom.VehicleId
        };
    }

    private void ResetKinematicsState(double altitudeMeters)
    {
        _outrunConditioner.Reset();
        lock (_sync)
            _latestOutRunConditioned = default;
        _prevSpeedMps = 0f;
        _smoothPitchDeg = 0f;
        _smoothRollDeg = 0f;
        _smoothYawRate = 0f;
        _smoothLeanDeg = 0f;
        _posU = altitudeMeters;
        // Re-anchor derivative baselines on the first active frame after pause/attract/reset so unpause never spikes surge!
        _wasStale = true;
    }

    private void RecordParseError(string capturedRaw)
    {
        lock (_sync)
        {
            _lastRawPayload = capturedRaw;
            _parseErrorCount++;
        }
    }

    /// <summary>
    /// Parses gear from either "gear_high" (0/1/bool) or "gear" (bool false/true, int 0=Low/1=High or >=2, or string "1"/"2"/"low"/"high").
    /// </summary>
    private static void ParseGear(JsonElement root, out string gearLabel, out bool gearHigh)
    {
        gearLabel = "1";
        gearHigh = false;

        bool hasGearHigh = root.TryGetProperty("gear_high", out _);
        if (hasGearHigh)
        {
            gearHigh = GetBool(root, "gear_high", false);
            gearLabel = gearHigh ? "2" : "1";
        }

        if (!root.TryGetProperty("gear", out var el))
            return;

        switch (el.ValueKind)
        {
            case JsonValueKind.True:
                if (!hasGearHigh) gearHigh = true;
                gearLabel = "2";
                break;
            case JsonValueKind.False:
                if (!hasGearHigh) gearHigh = false;
                gearLabel = "1";
                break;
            case JsonValueKind.Number:
                if (el.TryGetInt32(out int num))
                {
                    if (!hasGearHigh)
                        gearHigh = num >= 1;
                    gearLabel = num <= 0 ? "1" : (num == 1 ? "2" : num.ToString());
                }
                break;
            case JsonValueKind.String:
                string raw = (el.GetString() ?? "1").Trim();
                if (string.IsNullOrEmpty(raw))
                {
                    gearLabel = gearHigh ? "2" : "1";
                    break;
                }
                if (raw.Equals("0", StringComparison.Ordinal) ||
                    raw.Equals("low", StringComparison.OrdinalIgnoreCase) ||
                    raw.Equals("l", StringComparison.OrdinalIgnoreCase))
                {
                    if (!hasGearHigh) gearHigh = false;
                    gearLabel = "1";
                }
                else if (raw.Equals("high", StringComparison.OrdinalIgnoreCase) ||
                         raw.Equals("h", StringComparison.OrdinalIgnoreCase))
                {
                    if (!hasGearHigh) gearHigh = true;
                    gearLabel = "2";
                }
                else if (int.TryParse(raw, out int parsed))
                {
                    if (!hasGearHigh) gearHigh = parsed >= 2;
                    gearLabel = raw;
                }
                else
                {
                    gearLabel = raw;
                }
                break;
        }
    }

    private static float FuseAxisWithCabinetMotor(float stickAxis, float motorAxis)
    {
        bool hasStick = MathF.Abs(stickAxis) > 0.02f;
        bool hasMotor = MathF.Abs(motorAxis) > 0.02f;
        if (hasStick && hasMotor)
            return System.Math.Clamp(stickAxis * 0.65f + motorAxis * 0.55f, -1.25f, 1.25f);
        return hasMotor ? System.Math.Clamp(motorAxis, -1.25f, 1.25f) : System.Math.Clamp(stickAxis, -1.25f, 1.25f);
    }

    private void ListenLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                if (!_listener.Pending())
                {
                    ct.WaitHandle.WaitOne(50);
                    continue;
                }

                using TcpClient client = _listener.AcceptTcpClient();
                if (Volatile.Read(ref _activeStreamOwner) != 0)
                    continue;

                client.NoDelay = true;
                client.ReceiveTimeout = 2000;
                ReadClientStreamLoop(client, _basePort, isClientInitiated: false, ct);
            }
            catch
            {
                if (Volatile.Read(ref _activeStreamOwner) == 0)
                    ClearDisconnectedState();

                if (!ct.IsCancellationRequested)
                    ct.WaitHandle.WaitOne(200);
            }
        }
    }

    /// <summary>
    /// Background connector for MAME simhub_bridge v3.2.0+ non-blocking listening sockets (basePort+1 .. basePort+4).
    /// All connect latency stays off MAME's main emulation thread so MAME never freezes when disconnected.
    /// </summary>
    private void ClientConnectLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (Volatile.Read(ref _activeStreamOwner) != 0)
            {
                ct.WaitHandle.WaitOne(200);
                continue;
            }

            bool connectedAny = false;
            int basePort = _basePort;

            for (int slot = 1; slot <= MameListenerSlotCount && !ct.IsCancellationRequested; slot++)
            {
                if (Volatile.Read(ref _activeStreamOwner) != 0)
                    break;

                int targetPort = basePort + slot;
                if (targetPort > 65535)
                    break;

                TcpClient? client = null;
                try
                {
                    client = new TcpClient();
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(250);
                    client.ConnectAsync(IPAddress.Loopback, targetPort, connectCts.Token).AsTask().GetAwaiter().GetResult();

                    if (Volatile.Read(ref _activeStreamOwner) != 0)
                    {
                        client.Dispose();
                        client = null;
                        break;
                    }

                    bool authenticatedSession = false;
                    try
                    {
                        client.NoDelay = true;
                        client.ReceiveTimeout = 2000;
                        // Abortive close on teardown avoids leaving Windows TIME_WAIT on MAME's bound port
                        client.LingerState = new LingerOption(true, 0);

                        NetworkStream stream = client.GetStream();
                        stream.Write(HandshakeBytes, 0, HandshakeBytes.Length);
                        stream.Flush();

                        authenticatedSession = ReadClientStreamLoop(client, targetPort, isClientInitiated: true, ct);
                    }
                    finally
                    {
                        try { client.Dispose(); } catch { }
                        client = null;
                    }

                    if (authenticatedSession)
                    {
                        connectedAny = true;
                        break;
                    }
                }
                catch
                {
                    try { client?.Dispose(); } catch { }
                }
            }

            if (!ct.IsCancellationRequested)
                ct.WaitHandle.WaitOne(connectedAny ? 150 : 350);
        }
    }

    /// <summary>
    /// Reads newline-delimited MAME JSON frames from <paramref name="client"/>.
    /// Ownership (<see cref="_activeStreamOwner"/>) is claimed only after the first valid MAME JSON line
    /// arrives, so an unrelated listener or probe on an adjacent port can never deadlock or steal ownership
    /// from the real MAME connection.
    /// </summary>
    /// <returns><c>true</c> if this socket established an authenticated MAME session; otherwise <c>false</c>.</returns>
    private bool ReadClientStreamLoop(TcpClient client, int streamPort, bool isClientInitiated, CancellationToken ct)
    {
        using CancellationTokenRegistration cancelReg = ct.Register(() =>
        {
            try { client.Close(); } catch { }
        });
        using NetworkStream stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);

        bool ownsStream = false;
        int initialTimeouts = 0;

        try
        {
            while (!ct.IsCancellationRequested && client.Connected)
            {
                if (!ownsStream && Volatile.Read(ref _activeStreamOwner) != 0)
                    break;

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

                    if (!ownsStream)
                    {
                        if (Volatile.Read(ref _activeStreamOwner) != 0)
                            break;

                        initialTimeouts++;
                        if (isClientInitiated)
                        {
                            // If MAME was sitting on a boot/warning screen during initial connect, re-send "MF\n" once
                            // so the handshake can never be missed, and drop+rescan cleanly after 3 silent timeouts.
                            if (initialTimeouts == 1)
                            {
                                try
                                {
                                    stream.Write(HandshakeBytes, 0, HandshakeBytes.Length);
                                    stream.Flush();
                                }
                                catch
                                {
                                    break;
                                }
                            }
                            else if (initialTimeouts >= 3)
                            {
                                break;
                            }
                        }
                        else if (initialTimeouts >= 1)
                        {
                            // Silent inbound peer on legacy listener that never sent JSON — drop promptly
                            break;
                        }
                    }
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

                if (!ownsStream)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    // Reject our own client-side "MF" probe immediately if another instance or scanner hits our listener
                    if (!isClientInitiated && line.Trim().Equals("MF", StringComparison.Ordinal))
                        break;

                    if (Interlocked.CompareExchange(ref _activeStreamOwner, 1, 0) != 0)
                        break;

                    lock (_sync)
                        _connectedPort = streamPort;

                    if (!IngestJsonLine(line))
                    {
                        // Non-MAME protocol traffic before handshake — release ownership and close immediately
                        lock (_sync)
                            _connectedPort = 0;
                        Interlocked.Exchange(ref _activeStreamOwner, 0);
                        break;
                    }

                    ownsStream = true;
                }
                else
                {
                    IngestJsonLine(line);
                }
            }
        }
        finally
        {
            if (ownsStream)
            {
                ClearDisconnectedState();
                Interlocked.Exchange(ref _activeStreamOwner, 0);
            }
        }

        return ownsStream;
    }

    private void ClearDisconnectedState()
    {
        lock (_sync)
        {
            _clientConnected = false;
            _connectedPort = 0;
            _activeRom = string.Empty;
            _activeRomFamily = string.Empty;
            _activeAdapterName = string.Empty;
            _activeRomGenre = GameGenre.ArcadeRacing;
            _activeVehicleName = string.Empty;
            _detectedInputs = string.Empty;
            _packetTimestamps.Clear();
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

    private static MameRomInfo ResolveRomInfoWithParentFallback(string? rom, string? parentRom, string? genreTag)
    {
        var direct = MameRomCatalog.Resolve(rom, genreTag);
        if (!string.IsNullOrWhiteSpace(parentRom) &&
            !MameRomCatalog.Entries.Any(e => e.RomFamily.Equals(direct.RomFamily, StringComparison.OrdinalIgnoreCase)))
        {
            var parentInfo = MameRomCatalog.Resolve(parentRom, genreTag);
            if (MameRomCatalog.Entries.Any(e => e.RomFamily.Equals(parentInfo.RomFamily, StringComparison.OrdinalIgnoreCase)))
                return parentInfo;
        }
        return direct;
    }

    private sealed class MamePacket
    {
        // Existing v2.x fields
        public string Rom { get; init; } = string.Empty;
        public string ParentRom { get; init; } = string.Empty;
        public string GameName { get; init; } = string.Empty;
        public string Inputs { get; init; } = string.Empty;
        public bool InGame { get; init; }
        public bool Paused { get; init; }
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

        // New v3 multi-genre fields
        public string Adapter { get; init; } = string.Empty;
        public string GenreTag { get; init; } = string.Empty;
        public float Pitch { get; init; }
        public float Roll { get; init; }
        public float Yaw { get; init; }
        public float Lean { get; init; }
        public bool HasPitch { get; init; }
        public bool HasRoll { get; init; }
        public bool HasLean { get; init; }
        public float MotorX { get; init; }
        public float MotorY { get; init; }
        public float MotorZ { get; init; }
        public bool Weapons { get; init; }
        public bool Missile { get; init; }
        public float Hit { get; init; }
        public bool Siren { get; init; }
        public bool Turbo { get; init; }

        // OutRun MVP 6-variable fields
        public bool HasOutRunMvpFields { get; init; }
        public float MvpSpeed { get; init; }
        public float MvpCurvature { get; init; }
        public float MvpSlope { get; init; }
        public bool OffRoadFlag { get; init; }
        public bool CrashFlag { get; init; }
        public bool GearHigh { get; init; }
    }

    public void Dispose() => Stop();
}
