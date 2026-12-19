using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using SquadronsTelemetry.Core.Math;

namespace SquadronsTelemetry.Windows.Memory;

public sealed record MatrixCandidate(
    IntPtr Address,
    Vector3 Position,
    float PitchDeg,
    float RollDeg,
    float YawDeg,
    float LastDeltaMeters)
{
    public string AddressHex => $"0x{Address.ToInt64():X12}";
    public string Summary => $"{AddressHex} | Pos({Position.X:F1}, {Position.Y:F1}, {Position.Z:F1}) | P:{PitchDeg:F1}° R:{RollDeg:F1}° Y:{YawDeg:F1}° | Δ:{LastDeltaMeters:F2}m";
}

/// <summary>
/// Two-stage Frostbite 4x4 Orthonormal Transform Matrix Scanner.
/// Helps users locate their live ship transform address if a game patch or storefront build
/// (Steam vs. EA App vs. Epic) changes static pointer offsets.
/// </summary>
public sealed class MatrixMemoryScanner
{
    private const int MaxInitialCandidates = 15000;

    /// <summary>
    /// Stage 1: Scans readable committed heap memory for 16-byte-aligned 4x4 Frostbite transform matrices
    /// whose 3x3 rotation block is orthonormal and whose 4th column is (0, 0, 0, 0 or 1).
    /// </summary>
    public async Task<(List<MatrixCandidate> Candidates, string Status)> ScanInitialAsync(
        string processName,
        bool swapXZAxes,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            var results = new List<MatrixCandidate>();
            using var proc = FindProcess(processName);
            if (proc == null)
                return (results, $"Process '{processName}' not found.");

            IntPtr handle = Win32MemoryApi.OpenProcess(
                Win32MemoryApi.PROCESS_VM_READ | Win32MemoryApi.PROCESS_QUERY_INFORMATION,
                false,
                proc.Id);

            if (handle == IntPtr.Zero)
                return (results, "Access denied opening process (ensure offline mode & Administrator rights).");

            try
            {
                var regions = EnumerateReadableRegions(handle);
                long totalBytes = regions.Sum(r => r.Size);
                long scannedBytes = 0;

                float[] f = new float[16];

                foreach (var (baseAddr, size) in regions)
                {
                    ct.ThrowIfCancellationRequested();

                    // Skip giant regions (> 64 MB) in chunks of 4 MB
                    const int chunkSize = 4 * 1024 * 1024;
                    long offset = 0;

                    while (offset < size && results.Count < MaxInitialCandidates)
                    {
                        ct.ThrowIfCancellationRequested();
                        int toRead = (int)System.Math.Min(chunkSize, size - offset);
                        byte[] buf = new byte[toRead];

                        if (Win32MemoryApi.ReadProcessMemory(
                            handle,
                            new IntPtr(baseAddr.ToInt64() + offset),
                            buf,
                            (nuint)toRead,
                            out nuint bytesRead) && bytesRead >= 64)
                        {
                            int limit = (int)bytesRead - 64;
                            for (int i = 0; i <= limit && results.Count < MaxInitialCandidates; i += 16)
                            {
                                // Fast reject on Frostbite 4x4 homogeneous 4th column (f[3], f[7], f[11] == 0)
                                float w0 = BitConverter.ToSingle(buf, i + 12);
                                float w1 = BitConverter.ToSingle(buf, i + 28);
                                float w2 = BitConverter.ToSingle(buf, i + 44);
                                if (w0 != 0f || w1 != 0f || w2 != 0f)
                                    continue;

                                Buffer.BlockCopy(buf, i, f, 0, 64);

                                // Require non-zero world position (ship is flying in space)
                                if (MathF.Abs(f[12]) < 1f && MathF.Abs(f[13]) < 1f && MathF.Abs(f[14]) < 1f)
                                    continue;

                                Matrix4x4 m = TransformKinematics.FromFrostbiteFloats(f, swapXZAxes);
                                if (!AngleMath.IsValidTransformMatrix(m, 0.03f))
                                    continue;

                                var rot = new Matrix4x4(
                                    m.M11, m.M12, m.M13, 0f,
                                    m.M21, m.M22, m.M23, 0f,
                                    m.M31, m.M32, m.M33, 0f,
                                    0f, 0f, 0f, 1f);
                                var (p, y, r) = AngleMath.ExtractSimHubEulerDegrees(Quaternion.CreateFromRotationMatrix(rot));

                                results.Add(new MatrixCandidate(
                                    new IntPtr(baseAddr.ToInt64() + offset + i),
                                    new Vector3(m.M41, m.M42, m.M43),
                                    p, r, y, 0f));
                            }
                        }

                        offset += toRead;
                        scannedBytes += toRead;
                        progress?.Report(totalBytes > 0 ? (double)scannedBytes / totalBytes : 1.0);
                    }
                }

                return (results, $"Found {results.Count} orthonormal 4x4 matrix candidates. Fly/turn briefly, then click 'Filter Moving'.");
            }
            finally
            {
                Win32MemoryApi.CloseHandle(handle);
            }
        }, ct);
    }

    /// <summary>
    /// Stage 2: Re-reads previous candidates and keeps only matrices that remained valid AND moved
    /// smoothly (between minDeltaMeters and maxDeltaMeters), rapidly isolating the player's ship transform.
    /// </summary>
    public async Task<(List<MatrixCandidate> Filtered, string Status)> FilterMovingAsync(
        string processName,
        IReadOnlyList<MatrixCandidate> existing,
        bool swapXZAxes,
        float minDeltaMeters = 0.5f,
        float maxDeltaMeters = 800f,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var kept = new List<MatrixCandidate>();
            if (existing.Count == 0)
                return (kept, "Run Initial Scan first.");

            using var proc = FindProcess(processName);
            if (proc == null)
                return (kept, $"Process '{processName}' not found.");

            IntPtr handle = Win32MemoryApi.OpenProcess(
                Win32MemoryApi.PROCESS_VM_READ | Win32MemoryApi.PROCESS_QUERY_INFORMATION,
                false,
                proc.Id);

            if (handle == IntPtr.Zero)
                return (kept, "Access denied opening process.");

            try
            {
                byte[] buf = new byte[64];
                float[] f = new float[16];

                foreach (var c in existing)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Win32MemoryApi.ReadProcessMemory(handle, c.Address, buf, 64, out nuint read) || read != 64)
                        continue;

                    Buffer.BlockCopy(buf, 0, f, 0, 64);
                    Matrix4x4 m = TransformKinematics.FromFrostbiteFloats(f, swapXZAxes);
                    if (!AngleMath.IsValidTransformMatrix(m, 0.04f))
                        continue;

                    var pos = new Vector3(m.M41, m.M42, m.M43);
                    float delta = Vector3.Distance(pos, c.Position);
                    if (delta < minDeltaMeters || delta > maxDeltaMeters)
                        continue;

                    var rot = new Matrix4x4(
                        m.M11, m.M12, m.M13, 0f,
                        m.M21, m.M22, m.M23, 0f,
                        m.M31, m.M32, m.M33, 0f,
                        0f, 0f, 0f, 1f);
                    var (p, y, r) = AngleMath.ExtractSimHubEulerDegrees(Quaternion.CreateFromRotationMatrix(rot));

                    kept.Add(new MatrixCandidate(c.Address, pos, p, r, y, delta));
                }

                return (kept, $"Narrowed down to {kept.Count} live moving transform matrices. Select one and click 'Use Selected Address'.");
            }
            finally
            {
                Win32MemoryApi.CloseHandle(handle);
            }
        }, ct);
    }

    private static Process? FindProcess(string processName)
    {
        string clean = processName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
        return Process.GetProcesses().FirstOrDefault(p =>
        {
            try
            {
                return p.ProcessName.Equals(clean, StringComparison.OrdinalIgnoreCase) &&
                       !p.ProcessName.Contains("launcher", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        });
    }

    private static List<(IntPtr BaseAddress, long Size)> EnumerateReadableRegions(IntPtr handle)
    {
        var regions = new List<(IntPtr, long)>();
        long addr = 0x10000;
        const long maxAddr = 0x7FFFFFFFFFFF;
        nuint mbiSize = (nuint)Marshal.SizeOf<Win32MemoryApi.MEMORY_BASIC_INFORMATION>();

        while (addr < maxAddr)
        {
            nuint res = Win32MemoryApi.VirtualQueryEx(handle, new IntPtr(addr), out var mbi, mbiSize);
            if (res == 0)
                break;

            long regionSize = mbi.RegionSize.ToInt64();
            if (regionSize <= 0)
                break;

            if (mbi.State == Win32MemoryApi.MEM_COMMIT && Win32MemoryApi.IsReadableProtect(mbi.Protect))
            {
                regions.Add((mbi.BaseAddress, regionSize));
            }

            long next = mbi.BaseAddress.ToInt64() + regionSize;
            if (next <= addr)
                break;
            addr = next;
        }

        return regions;
    }
}
