using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Sources;

namespace SquadronsTelemetry.Windows.Memory;

/// <summary>
/// Read-only external memory telemetry extractor for STAR WARS: Squadrons (offline single-player only).
/// Resolves the configurable Frostbite 4x4 ship transform pointer chain (or scanner-locked direct address)
/// and derives 6DOF pitch/roll/yaw, angular rates, velocity, and Surge/Sway/Heave G-forces.
/// </summary>
public sealed class SquadronsMemorySource : ITelemetrySource
{
    private readonly Func<PointerChainProfile> _getProfile;
    private readonly Func<MotionTuningSettings> _getTuning;
    private readonly TransformKinematics _kinematics = new();

    private readonly byte[] _matrixBuf = new byte[64];
    private readonly float[] _matrixFloats = new float[16];

    private Process? _process;
    private IntPtr _processHandle = IntPtr.Zero;
    private IntPtr _moduleBase = IntPtr.Zero;
    private IntPtr _resolvedMatrixAddress = IntPtr.Zero;
    private int _invalidReadStreak;
    private DateTime _lastAttachAttempt = DateTime.MinValue;
    private string _status = "Waiting for starwarssquadrons.exe";

    public SquadronsMemorySource(
        Func<PointerChainProfile> getProfile,
        Func<MotionTuningSettings> getTuning)
    {
        _getProfile = getProfile;
        _getTuning = getTuning;
    }

    public TelemetrySourceMode Mode => TelemetrySourceMode.MemoryReader;
    public string DisplayName => "Process Memory Reader (Offline Single-Player)";
    public IntPtr CurrentMatrixAddress => _resolvedMatrixAddress;
    public int? AttachedProcessId => _process is { HasExited: false } ? _process.Id : null;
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

        if (_process == null || _process.HasExited || _processHandle == IntPtr.Zero)
        {
            if ((DateTime.UtcNow - _lastAttachAttempt).TotalSeconds >= 1.5)
            {
                TryAttach();
            }

            if (_processHandle == IntPtr.Zero)
            {
                return CreateInactiveFrame(_status);
            }
        }

        // Resolve target 4x4 transform matrix address (direct scanner address takes priority if set)
        long directAddr = PointerChainProfile.ParseHex(profile.DirectMatrixAddressHex);
        if (directAddr != 0)
        {
            _resolvedMatrixAddress = new IntPtr(directAddr);
        }
        else if (_resolvedMatrixAddress == IntPtr.Zero || _invalidReadStreak >= 60)
        {
            long baseOff = PointerChainProfile.ParseHex(profile.BaseOffsetHex);
            long[] offsets = profile.ParseOffsets();
            IntPtr startPtr = new IntPtr(_moduleBase.ToInt64() + baseOff);
            _resolvedMatrixAddress = Win32MemoryApi.ResolvePointerChain(_processHandle, startPtr, offsets);
            _invalidReadStreak = 0;

            if (_resolvedMatrixAddress == IntPtr.Zero)
            {
                _status = "Attached to process — pointer unresolved (enter flight or run Matrix Scanner)";
                return CreateInactiveFrame(_status);
            }
        }

        if (!Win32MemoryApi.ReadProcessMemory(_processHandle, _resolvedMatrixAddress, _matrixBuf, 64, out nuint read) || read != 64)
        {
            _invalidReadStreak++;
            _status = $"Read failed at 0x{_resolvedMatrixAddress.ToInt64():X} (re-resolving...)";
            return CreateInactiveFrame(_status);
        }

        Buffer.BlockCopy(_matrixBuf, 0, _matrixFloats, 0, 64);
        Matrix4x4 transform = TransformKinematics.FromFrostbiteFloats(_matrixFloats, profile.SwapFrostbiteXZAxes);

        if (!AngleMath.IsValidTransformMatrix(transform))
        {
            _invalidReadStreak++;
            _status = $"Matrix at 0x{_resolvedMatrixAddress.ToInt64():X} is non-orthonormal (in menu or outdated offset)";
            return CreateInactiveFrame(_status);
        }

        _invalidReadStreak = 0;
        var frame = _kinematics.Compute(transform, dt, profile, tuning.PositionSpikeThresholdMeters);
        _status = $"{frame.StatusMessage} @ 0x{_resolvedMatrixAddress.ToInt64():X}";
        return frame with { StatusMessage = _status };
    }

    private void TryAttach()
    {
        _lastAttachAttempt = DateTime.UtcNow;
        Detach();

        var profile = _getProfile();
        string targetName = string.IsNullOrWhiteSpace(profile.ProcessName)
            ? "starwarssquadrons"
            : profile.ProcessName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();

        Process? found = Process.GetProcesses()
            .FirstOrDefault(p =>
            {
                try
                {
                    return p.ProcessName.Equals(targetName, StringComparison.OrdinalIgnoreCase) &&
                           !p.ProcessName.Contains("launcher", StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    return false;
                }
            });

        if (found == null)
        {
            _status = $"Waiting for {targetName}.exe (offline mode)";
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
                ? "Access denied (EAC active or Administrator privileges needed — use HOTAS Flight Model for online play)"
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
            _status = $"Attached to {found.ProcessName} (PID {found.Id})";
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
    }

    private static TelemetryFrame CreateInactiveFrame(string status) => new()
    {
        SourceMode = TelemetrySourceMode.MemoryReader,
        IsSessionRunning = false,
        IsSessionPaused = true,
        IsDataValid = false,
        StatusMessage = status
    };

    public void Dispose()
    {
        Detach();
    }
}
