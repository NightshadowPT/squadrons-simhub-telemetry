using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Sources;

namespace SquadronsTelemetry.Windows.Memory;

/// <summary>
/// Read-only external memory telemetry extractor for offline / no-anti-cheat flight & space games
/// (STAR WARS: Squadrons offline, Rebel Galaxy Outlaw, etc.).
/// Supports both Frostbite/DirectX Row-Translation 4x4 and Ogre3D Column-Translation 4x4 matrices.
/// </summary>
public sealed class SquadronsMemorySource : ITelemetrySource
{
    private readonly Func<PointerChainProfile> _getProfile;
    private readonly Func<MotionTuningSettings> _getTuning;
    private readonly Func<GameProfile>? _getGameProfile;
    private readonly TransformKinematics _kinematics = new();

    private readonly byte[] _matrixBuf = new byte[64];
    private readonly float[] _matrixFloats = new float[16];

    private Process? _process;
    private IntPtr _processHandle = IntPtr.Zero;
    private IntPtr _moduleBase = IntPtr.Zero;
    private IntPtr _resolvedMatrixAddress = IntPtr.Zero;
    private int _invalidReadStreak;
    private DateTime _lastAttachAttempt = DateTime.MinValue;
    private string _status = "Waiting for game process...";

    public SquadronsMemorySource(
        Func<PointerChainProfile> getProfile,
        Func<MotionTuningSettings> getTuning,
        Func<GameProfile>? getGameProfile = null)
    {
        _getProfile = getProfile;
        _getTuning = getTuning;
        _getGameProfile = getGameProfile;
    }

    public TelemetrySourceMode Mode => TelemetrySourceMode.MemoryReader;
    public string DisplayName => "Direct Process Memory Reader (Multi-Engine)";
    public IntPtr CurrentMatrixAddress => _resolvedMatrixAddress;
    public int? AttachedProcessId => _process is { HasExited: false } ? _process.Id : null;
    public string AttachedProcessName => _process is { HasExited: false } ? _process.ProcessName : string.Empty;
    public string LastStatus => _status;

    public void Start()
    {
        _kinematics.Reset();
        _invalidReadStreak = 0;
        _resolvedMatrixAddress = IntPtr.Zero;
        TryAttach();
    }

    public void Stop()
    {
        Detach();
        _kinematics.Reset();
    }

    public void ForceReResolve()
    {
        _resolvedMatrixAddress = IntPtr.Zero;
        _invalidReadStreak = 0;
        _kinematics.Reset();
    }

    public TelemetryFrame Sample(float dt)
    {
        var profile = _getProfile();
        var tuning = _getTuning();
        var game = _getGameProfile?.Invoke();

        if (_process == null || _process.HasExited || _processHandle == IntPtr.Zero)
        {
            if ((DateTime.UtcNow - _lastAttachAttempt).TotalSeconds >= 1.5)
            {
                TryAttach();
            }

            if (_processHandle == IntPtr.Zero)
            {
                return CreateInactiveFrame(_status, game);
            }
        }

        // Resolve target 4x4 transform matrix address (Auto-Detect / Scanner direct address takes priority)
        long directAddr = PointerChainProfile.ParseHex(profile.DirectMatrixAddressHex);
        if (directAddr != 0)
        {
            _resolvedMatrixAddress = new IntPtr(directAddr);
        }
        else if (_resolvedMatrixAddress == IntPtr.Zero || _invalidReadStreak >= 60)
        {
            long baseOff = PointerChainProfile.ParseHex(profile.BaseOffsetHex);
            long[] offsets = profile.ParseOffsets();
            if (baseOff != 0 && offsets.Length > 0)
            {
                IntPtr startPtr = new IntPtr(_moduleBase.ToInt64() + baseOff);
                _resolvedMatrixAddress = Win32MemoryApi.ResolvePointerChain(_processHandle, startPtr, offsets);
            }
            else
            {
                _resolvedMatrixAddress = IntPtr.Zero;
            }
            _invalidReadStreak = 0;

            if (_resolvedMatrixAddress == IntPtr.Zero)
            {
                _kinematics.Reset();
                _status = $"Attached to {_process?.ProcessName} — press F9 in-game (or click Auto-Detect Ship) to lock live motion";
                return CreateInactiveFrame(_status, game);
            }
        }

        if (!Win32MemoryApi.ReadProcessMemory(_processHandle, _resolvedMatrixAddress, _matrixBuf, 64, out nuint read) || read != 64)
        {
            _invalidReadStreak++;
            _kinematics.Reset();
            _status = $"Read failed at 0x{_resolvedMatrixAddress.ToInt64():X} (press F9 in-game to re-lock)";
            return CreateInactiveFrame(_status, game);
        }

        Buffer.BlockCopy(_matrixBuf, 0, _matrixFloats, 0, 64);
        Matrix4x4 transform = TransformKinematics.FromRawFloats(_matrixFloats, profile.MatrixLayout, profile.SwapFrostbiteXZAxes);

        if (!AngleMath.IsValidTransformMatrix(transform))
        {
            _invalidReadStreak++;
            _kinematics.Reset();
            _status = $"Matrix at 0x{_resolvedMatrixAddress.ToInt64():X} inactive (in menu/docked, or press F9 in space to re-lock)";
            return CreateInactiveFrame(_status, game);
        }

        _invalidReadStreak = 0;
        var frame = _kinematics.Compute(transform, dt, profile, tuning.PositionSpikeThresholdMeters);
        _status = $"{frame.StatusMessage} ({_process?.ProcessName} @ 0x{_resolvedMatrixAddress.ToInt64():X})";

        string vehName = game?.Vehicles.FirstOrDefault()?.Name ?? frame.VehicleName;
        string vehId = game?.Vehicles.FirstOrDefault()?.VehicleId ?? frame.VehicleId;

        return frame with
        {
            Genre = game?.Genre ?? frame.Genre,
            VehicleName = vehName,
            VehicleId = vehId,
            StatusMessage = _status
        };
    }

    private void TryAttach()
    {
        _lastAttachAttempt = DateTime.UtcNow;
        Detach();

        var profile = _getProfile();
        var game = _getGameProfile?.Invoke();
        string primary = string.IsNullOrWhiteSpace(profile.ProcessName)
            ? (game?.ProcessNames.FirstOrDefault() ?? "starwarssquadrons")
            : profile.ProcessName;

        Process? found = Win32MemoryApi.FindMatchingProcess(primary, game?.ProcessNames);

        if (found == null)
        {
            _status = $"Waiting for {primary}.exe (launch game into space flight, then press F9 to Auto-Detect)";
            return;
        }

        IntPtr handle = Win32MemoryApi.OpenProcess(
            Win32MemoryApi.PROCESS_VM_READ | Win32MemoryApi.PROCESS_QUERY_INFORMATION,
            false,
            found.Id);

        if (handle == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            _status = err == 5
                ? "Access denied (EAC active or Administrator privileges needed — use Controller Physics for online play)"
                : $"OpenProcess failed (Win32 error {err})";
            found.Dispose();
            return;
        }

        try
        {
            IntPtr baseAddr = found.MainModule?.BaseAddress ?? IntPtr.Zero;
            if (baseAddr == IntPtr.Zero)
            {
                Win32MemoryApi.CloseHandle(handle);
                found.Dispose();
                _status = "Could not read MainModule base address";
                return;
            }

            _process = found;
            _processHandle = handle;
            _moduleBase = baseAddr;
            _status = $"Attached to {found.ProcessName} (PID {found.Id}) — press F9 in-game to Auto-Detect Ship";
        }
        catch (Exception ex)
        {
            Win32MemoryApi.CloseHandle(handle);
            found.Dispose();
            _status = $"Attach error: {ex.Message}";
        }
    }

    private void Detach()
    {
        if (_processHandle != IntPtr.Zero)
        {
            Win32MemoryApi.CloseHandle(_processHandle);
            _processHandle = IntPtr.Zero;
        }

        _process?.Dispose();
        _process = null;
        _moduleBase = IntPtr.Zero;
        _resolvedMatrixAddress = IntPtr.Zero;
        _kinematics.Reset();
    }

    private static TelemetryFrame CreateInactiveFrame(string status, GameProfile? game) => new()
    {
        SourceMode = TelemetrySourceMode.MemoryReader,
        Genre = game?.Genre ?? GameGenre.SpaceFlight,
        IsSessionRunning = false,
        IsSessionPaused = true,
        IsDataValid = false,
        VehicleName = game?.Vehicles.FirstOrDefault()?.Name ?? "Spacecraft",
        VehicleId = game?.Vehicles.FirstOrDefault()?.VehicleId ?? "sws_xwing",
        StatusMessage = status
    };

    public void Dispose()
    {
        Detach();
    }
}
