using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Protocol;

public sealed record UdpSenderStats
{
    public ulong PacketsSent { get; init; }
    public double PacketsPerSecond { get; init; }
    public string Endpoint { get; init; } = "127.0.0.1:20780";
    public bool IsActive { get; init; }
    public bool HasSignatures { get; init; }
    public string? LastError { get; init; }
}

/// <summary>
/// Thread-safe binary UDP emitter targeting SimHub's External Sim Integration receiver.
/// </summary>
public sealed class SimHubUdpSender : IDisposable
{
    private readonly UdpClient _udp;
    private readonly ulong _emitterInstanceId;
    private ulong _sessionId;
    private ulong _packetsCounter;
    private int _discontinuityCounter;

    private readonly Stopwatch _sessionClock = Stopwatch.StartNew();
    private readonly Stopwatch _rateWindow = Stopwatch.StartNew();
    private ulong _packetsInWindow;
    private double _measuredPps;

    private IPEndPoint? _cachedEndpoint;
    private string _cachedHost = string.Empty;
    private int _cachedPort = -1;
    private string? _lastError;

    public SimHubUdpSender()
    {
        _udp = new UdpClient();
        _emitterInstanceId = GenerateNonZeroId();
        _sessionId = GenerateNonZeroId();
    }

    public ulong PacketsSent => _packetsCounter;
    public uint DiscontinuityCounter => unchecked((uint)Volatile.Read(ref _discontinuityCounter));

    public void StartNewSession()
    {
        _sessionId = GenerateNonZeroId();
        _sessionClock.Restart();
        Interlocked.Increment(ref _discontinuityCounter);
    }

    public void SignalDiscontinuity()
    {
        Interlocked.Increment(ref _discontinuityCounter);
    }

    public bool Send(TelemetryFrame frame, SimHubOutputSettings settings, bool forceSend = false)
    {
        if (!forceSend && !settings.OutputEnabled)
            return false;

        try
        {
            IPEndPoint endpoint = ResolveEndpoint(settings.Host, settings.Port);

            if (frame.DiscontinuityTriggered)
                Interlocked.Increment(ref _discontinuityCounter);

            _packetsCounter++;
            uint disc = unchecked((uint)Volatile.Read(ref _discontinuityCounter));

            var packet = SimHubTelemetryPacket.FromFrame(
                frame,
                settings,
                _emitterInstanceId,
                _sessionId,
                _packetsCounter,
                _sessionClock.Elapsed.TotalSeconds,
                disc);

            byte[] bytes = packet.ToBytes();
            _udp.Send(bytes, bytes.Length, endpoint);

            _packetsInWindow++;
            if (_rateWindow.ElapsedMilliseconds >= 500)
            {
                _measuredPps = _packetsInWindow / _rateWindow.Elapsed.TotalSeconds;
                _packetsInWindow = 0;
                _rateWindow.Restart();
            }

            _lastError = null;
            return true;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            return false;
        }
    }

    public UdpSenderStats GetStats(SimHubOutputSettings settings) => new()
    {
        PacketsSent = _packetsCounter,
        PacketsPerSecond = settings.OutputEnabled ? _measuredPps : 0.0,
        Endpoint = $"{settings.Host}:{settings.Port}",
        IsActive = settings.OutputEnabled && _lastError == null,
        HasSignatures = settings.GameSignature != 0 && settings.TelemetrySignature != 0,
        LastError = _lastError
    };

    private IPEndPoint ResolveEndpoint(string host, int port)
    {
        if (_cachedEndpoint != null && _cachedHost == host && _cachedPort == port)
            return _cachedEndpoint;

        IPAddress addr = IPAddress.TryParse(host, out var parsed)
            ? parsed
            : Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork);

        _cachedEndpoint = new IPEndPoint(addr, System.Math.Clamp(port, 1, 65535));
        _cachedHost = host;
        _cachedPort = port;
        return _cachedEndpoint;
    }

    private static ulong GenerateNonZeroId()
    {
        Span<byte> buf = stackalloc byte[8];
        Random.Shared.NextBytes(buf);
        ulong val = BitConverter.ToUInt64(buf);
        return val == 0 ? 1UL : val;
    }

    public void Dispose()
    {
        _udp.Dispose();
    }
}
