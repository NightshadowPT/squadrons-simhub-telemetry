using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Windows.Memory;

public sealed record MatrixCandidate(
    IntPtr Address,
    TransformMatrixLayout Layout,
    Vector3 Position,
    float PitchDeg,
    float RollDeg,
    float YawDeg,
    float LastDeltaMeters,
    float TotalRotationDeg = 0f,
    float MatchScore = 0f)
{
    public string AddressHex => $"0x{Address.ToInt64():X12}";
    public string LayoutTag => Layout == TransformMatrixLayout.ColumnTranslation4x4 ? "Ogre/Col" : "Row4x4";
    public string Summary => MatchScore > 0f
        ? $"{AddressHex} [{LayoutTag}] Match:{MatchScore:P0} | Rot:{TotalRotationDeg:F0}° Δ:{LastDeltaMeters:F1}m | P:{PitchDeg:F1}° R:{RollDeg:F1}°"
        : $"{AddressHex} [{LayoutTag}] | Pos({Position.X:F1}, {Position.Y:F1}, {Position.Z:F1}) | P:{PitchDeg:F1}° R:{RollDeg:F1}° | Δ:{LastDeltaMeters:F2}m";
}

public sealed record AutoDetectResult(
    bool Success,
    MatrixCandidate? BestCandidate,
    List<MatrixCandidate> RankedCandidates,
    string Status);

/// <summary>
/// Multi-engine Hands-Free Ship Transform Auto-Detector & 4x4 Matrix Scanner.
/// Supports BOTH Frostbite/DirectX Row-Translation 4x4 (STAR WARS: Squadrons) AND
/// Ogre3D Column-Translation 4x4 (Rebel Galaxy Outlaw) across the full writable heap,
/// using live HOTAS / Gamepad / Mouse input-to-motion correlation to isolate your ship automatically.
/// </summary>
public sealed class MatrixMemoryScanner
{
    // Generous cap across ONLY writable private heap (no premature 15,000 cutoff in static assets!)
    private const int MaxSweepCandidates = 250_000;

    /// <summary>
    /// Fully automated, zero-Alt-Tab player ship detector:
    /// 1) Auto-waits until the target game window is focused (or starts immediately when triggered via F9 in-game).
    /// 2) Sweeps ALL writable dynamic heap regions for both Ogre3D (Column-Translation) and Frostbite (Row-Translation) 4x4 matrices.
    /// 3) Filters to live moving/rotating entities over 1.2s while you fly.
    /// 4) Tracks all moving candidates at 20 Hz for 4.0s while correlating their Pitch/Roll/Yaw rates against your live HOTAS/Gamepad/Mouse inputs.
    /// 5) Auto-locks the highest-scoring player ship matrix and plays a confirmation chime.
    /// </summary>
    public async Task<AutoDetectResult> AutoDetectPlayerShipAsync(
        string primaryProcessName,
        IReadOnlyList<string> fallbackProcessNames,
        bool swapXZAxes,
        TransformMatrixLayout preferredLayout,
        Func<FlightControlInput> readControllerInput,
        bool playChime,
        IProgress<(double ProgressPct, string Status)>? progress,
        CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            progress?.Report((2, $"Looking for running game ({primaryProcessName})..."));
            using var proc = Win32MemoryApi.FindMatchingProcess(primaryProcessName, fallbackProcessNames);
            if (proc == null)
            {
                PlayFailTone(playChime);
                return new AutoDetectResult(false, null, new(), $"Game process not found (checked: {string.Join(", ", fallbackProcessNames)}). Launch the game into space flight first.");
            }

            // Stage 1: Wait automatically for game window focus so the user never has to race Alt-Tab!
            if (!Win32MemoryApi.IsProcessInForeground(proc.Id))
            {
                DateTime waitStart = DateTime.UtcNow;
                const double maxWaitSec = 45.0;
                while (!Win32MemoryApi.IsProcessInForeground(proc.Id))
                {
                    ct.ThrowIfCancellationRequested();
                    double elapsed = (DateTime.UtcNow - waitStart).TotalSeconds;
                    if (elapsed >= maxWaitSec)
                    {
                        PlayFailTone(playChime);
                        return new AutoDetectResult(false, null, new(), $"Timed out waiting for {proc.ProcessName} window focus. Switch into the game and press F9 to auto-detect.");
                    }

                    progress?.Report((5, $"Switch into {proc.ProcessName} and fly normally — Auto-Detect starts automatically once focused ({maxWaitSec - elapsed:F0}s)..."));
                    Thread.Sleep(200);
                }

                // Short settle after Alt-Tab so game unpauses cleanly
                Thread.Sleep(600);
            }

            PlayStartTone(playChime);

            IntPtr handle = Win32MemoryApi.OpenProcess(
                Win32MemoryApi.PROCESS_VM_READ | Win32MemoryApi.PROCESS_QUERY_INFORMATION,
                false,
                proc.Id);

            if (handle == IntPtr.Zero)
            {
                PlayFailTone(playChime);
                return new AutoDetectResult(false, null, new(), $"Access denied opening {proc.ProcessName}. Run this app as Administrator (and ensure Easy Anti-Cheat is inactive).");
            }

            try
            {
                // Stage 2: Full writable dynamic heap sweep (Row4x4 + Ogre3D Col4x4)
                progress?.Report((10, $"Sweeping {proc.ProcessName} writable heap for 4×4 ship transforms (keep flying)..."));
                var sweepProgress = new Progress<double>(p => progress?.Report((10 + p * 35.0, $"Sweeping {proc.ProcessName} memory ({p:P0}) — keep pitching & rolling...")));
                var initial = SweepWritableHeap(handle, swapXZAxes, preferredLayout, sweepProgress, ct);

                if (initial.Count == 0)
                {
                    PlayFailTone(playChime);
                    return new AutoDetectResult(false, null, new(), $"No 4×4 orthonormal transforms found in {proc.ProcessName}. Make sure you are actively flying in space (not docked or in menus).");
                }

                // Stage 3: Wait 1.1s while player flies & isolate ONLY moving/rotating matrices
                progress?.Report((48, $"Found {initial.Count:N0} transforms — isolating live moving ships (keep flying)..."));
                Thread.Sleep(1100);
                ct.ThrowIfCancellationRequested();

                var moving = FilterDynamicCandidates(handle, initial, swapXZAxes, minDeltaMeters: 0.15f, minAngleDeg: 1.2f, maxDeltaMeters: 6000f, ct);
                if (moving.Count == 0)
                {
                    // Retry once more in case player was flying straight or paused briefly
                    progress?.Report((54, "No motion seen yet — pitch up/down and roll left/right now..."));
                    Thread.Sleep(1400);
                    ct.ThrowIfCancellationRequested();
                    moving = FilterDynamicCandidates(handle, initial, swapXZAxes, minDeltaMeters: 0.10f, minAngleDeg: 0.8f, maxDeltaMeters: 8000f, ct);
                }

                if (moving.Count == 0)
                {
                    PlayFailTone(playChime);
                    return new AutoDetectResult(false, null, new(), $"Found {initial.Count:N0} matrices in {proc.ProcessName}, but none moved. Make sure the game is unpaused and you are actively steering in space.");
                }

                // If lots of moving objects (e.g. big space battle), narrow down cleanly with a 0.5s pass
                if (moving.Count > 600)
                {
                    progress?.Report((58, $"Narrowing {moving.Count} moving entities..."));
                    Thread.Sleep(500);
                    ct.ThrowIfCancellationRequested();
                    var tighter = FilterDynamicCandidates(handle, moving, swapXZAxes, minDeltaMeters: 0.05f, minAngleDeg: 0.5f, maxDeltaMeters: 4000f, ct);
                    if (tighter.Count > 0)
                        moving = tighter;
                }

                // Cap correlation tracking pool to top 500 most active moving candidates for crisp 20 Hz sampling
                if (moving.Count > 500)
                {
                    moving = moving
                        .OrderByDescending(c => c.TotalRotationDeg + c.LastDeltaMeters * 0.2f)
                        .Take(500)
                        .ToList();
                }

                // Stage 4: Live 20 Hz Input-to-Motion Correlation (4.0 seconds = 80 frames)
                const int sampleCount = 80;
                const int sampleIntervalMs = 50; // 20 Hz

                var trackers = moving.Select(c => new CorrelationTracker(c, sampleCount)).ToList();
                float[] stickPitch = new float[sampleCount];
                float[] stickRoll = new float[sampleCount];
                float[] stickYaw = new float[sampleCount];
                float[] mouseDx = new float[sampleCount];
                float[] mouseDy = new float[sampleCount];

                Win32MemoryApi.GetCursorPos(out var prevMouse);
                byte[] buf = new byte[64];
                float[] f = new float[16];

                for (int s = 0; s < sampleCount; s++)
                {
                    ct.ThrowIfCancellationRequested();
                    var sw = Stopwatch.StartNew();

                    double pct = 60.0 + (s / (double)sampleCount) * 38.0;
                    if (s % 5 == 0)
                    {
                        double secLeft = ((sampleCount - s) * sampleIntervalMs) / 1000.0;
                        progress?.Report((pct, $"Correlating your ship's pitch & roll ({secLeft:F1}s left) — keep pitching & rolling!"));
                    }

                    // Sample player controls (HOTAS / Wheel / Gamepad / Keyboard + Mouse)
                    FlightControlInput inp = readControllerInput();
                    stickPitch[s] = inp.Pitch;
                    stickRoll[s] = inp.Roll;
                    stickYaw[s] = inp.Yaw;

                    Win32MemoryApi.GetCursorPos(out var curMouse);
                    mouseDx[s] = curMouse.X - prevMouse.X;
                    mouseDy[s] = curMouse.Y - prevMouse.Y;
                    prevMouse = curMouse;

                    // Sample every moving candidate matrix
                    for (int t = 0; t < trackers.Count; t++)
                    {
                        var tr = trackers[t];
                        if (!Win32MemoryApi.ReadProcessMemory(handle, tr.Initial.Address, buf, 64, out nuint read) || read != 64)
                        {
                            tr.InvalidFrames++;
                            continue;
                        }

                        Buffer.BlockCopy(buf, 0, f, 0, 64);
                        Matrix4x4 m = TransformKinematics.FromRawFloats(f, tr.Initial.Layout, swapXZAxes);
                        if (!AngleMath.IsValidTransformMatrix(m, 0.05f))
                        {
                            tr.InvalidFrames++;
                            continue;
                        }

                        var pos = new Vector3(m.M41, m.M42, m.M43);
                        var (p, y, r) = ExtractEuler(m);
                        tr.RecordSample(s, pos, p, r, y);
                    }

                    int sleepMs = sampleIntervalMs - (int)sw.ElapsedMilliseconds;
                    if (sleepMs > 2)
                        Thread.Sleep(sleepMs);
                }

                // Stage 5: Rank every candidate by Input Correlation + Stability + Multi-Axis Maneuvering
                var ranked = new List<MatrixCandidate>();
                foreach (var tr in trackers)
                {
                    if (tr.ValidFrames < sampleCount * 0.75)
                        continue; // Reject transient/reallocated memory

                    if (tr.TotalRotDeg < 4.0f && tr.TotalDistMeters < 1.0f)
                        continue; // Stationary or non-rotating

                    float corrP = System.Math.Max(
                        TransformKinematics.ComputeAbsCorrelation(stickPitch, tr.PitchRates),
                        TransformKinematics.ComputeAbsCorrelation(mouseDy, tr.PitchRates));
                    float corrR = System.Math.Max(
                        TransformKinematics.ComputeAbsCorrelation(stickRoll, tr.RollRates),
                        TransformKinematics.ComputeAbsCorrelation(mouseDx, tr.RollRates));
                    float corrY = System.Math.Max(
                        TransformKinematics.ComputeAbsCorrelation(stickYaw, tr.YawRates),
                        TransformKinematics.ComputeAbsCorrelation(mouseDx, tr.YawRates));

                    // Cross-axis check in case mouse/stick X maps to yaw instead of roll or vice versa
                    float corrCross = System.Math.Max(
                        TransformKinematics.ComputeAbsCorrelation(stickRoll, tr.YawRates),
                        TransformKinematics.ComputeAbsCorrelation(stickPitch, tr.YawRates));

                    float inputCorr = (corrP * 0.40f) + (System.Math.Max(corrR, corrCross) * 0.40f) + (corrY * 0.20f);
                    float peakAxisCorr = System.Math.Max(System.Math.Max(corrP, corrR), System.Math.Max(corrY, corrCross));

                    // Smooth continuous flight quality (rewards active multi-axis rotation + smooth non-teleporting travel)
                    float stability = (float)tr.ValidFrames / sampleCount;
                    float rotActivity = System.Math.Clamp(tr.TotalRotDeg / 120f, 0f, 1f);
                    float multiAxisBonus = (tr.PitchRotTotal > 3f && (tr.RollRotTotal > 3f || tr.YawRotTotal > 3f)) ? 0.15f : 0f;
                    float layoutBonus = (preferredLayout != TransformMatrixLayout.Auto && tr.Initial.Layout == preferredLayout) ? 0.08f : 0f;
                    float jumpPenalty = tr.JumpSpikes > 2 ? 0.35f : 0f;

                    float combinedScore = System.Math.Clamp(
                        (inputCorr * 0.45f) + (peakAxisCorr * 0.25f) + (stability * 0.12f) + (rotActivity * 0.10f) + multiAxisBonus + layoutBonus - jumpPenalty,
                        0.01f, 0.99f);

                    ranked.Add(new MatrixCandidate(
                        tr.Initial.Address,
                        tr.Initial.Layout,
                        tr.LastPos,
                        tr.LastPitch,
                        tr.LastRoll,
                        tr.LastYaw,
                        tr.TotalDistMeters,
                        tr.TotalRotDeg,
                        combinedScore));
                }

                ranked = ranked.OrderByDescending(c => c.MatchScore).Take(60).ToList();

                if (ranked.Count == 0)
                {
                    PlayFailTone(playChime);
                    return new AutoDetectResult(false, null, new(), "No stable rotating ship matrix survived tracking. Try flying in open space and press F9 again.");
                }

                var best = ranked[0];
                PlaySuccessChime(playChime);
                progress?.Report((100, $"Auto-Locked {proc.ProcessName} @ {best.AddressHex} [{best.LayoutTag}] (Match: {best.MatchScore:P0})!"));

                return new AutoDetectResult(
                    true,
                    best,
                    ranked,
                    $"Auto-Locked {proc.ProcessName} @ {best.AddressHex} [{best.LayoutTag}] (Match: {best.MatchScore:P0}, Rot: {best.TotalRotationDeg:F0}°)! {ranked.Count} candidates ranked.");
            }
            finally
            {
                Win32MemoryApi.CloseHandle(handle);
            }
        }, ct);
    }

    /// <summary>
    /// Manual Stage 1 fallback: Sweeps ALL writable dynamic heap regions for both Ogre3D and Frostbite 4x4 matrices.
    /// </summary>
    public async Task<(List<MatrixCandidate> Candidates, string Status)> ScanInitialAsync(
        string processName,
        IReadOnlyList<string> fallbackProcessNames,
        bool swapXZAxes,
        TransformMatrixLayout preferredLayout,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            using var proc = Win32MemoryApi.FindMatchingProcess(processName, fallbackProcessNames);
            if (proc == null)
                return (new List<MatrixCandidate>(), $"Process '{processName}' not found.");

            IntPtr handle = Win32MemoryApi.OpenProcess(
                Win32MemoryApi.PROCESS_VM_READ | Win32MemoryApi.PROCESS_QUERY_INFORMATION,
                false,
                proc.Id);

            if (handle == IntPtr.Zero)
                return (new List<MatrixCandidate>(), "Access denied opening process (run as Administrator & ensure offline mode).");

            try
            {
                var results = SweepWritableHeap(handle, swapXZAxes, preferredLayout, progress, ct);
                return (results, $"Found {results.Count:N0} dynamic 4×4 matrices in {proc.ProcessName}. Fly/turn, then click '2. Filter Moving' — or use Hands-Free Auto-Detect [F9]!");
            }
            finally
            {
                Win32MemoryApi.CloseHandle(handle);
            }
        }, ct);
    }

    /// <summary>
    /// Manual Stage 2 fallback: Keeps matrices that remained orthonormal and moved or rotated smoothly.
    /// </summary>
    public async Task<(List<MatrixCandidate> Filtered, string Status)> FilterMovingAsync(
        string processName,
        IReadOnlyList<string> fallbackProcessNames,
        IReadOnlyList<MatrixCandidate> existing,
        bool swapXZAxes,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            if (existing.Count == 0)
                return (new List<MatrixCandidate>(), "Run Initial Scan first (or click Hands-Free Auto-Detect).");

            using var proc = Win32MemoryApi.FindMatchingProcess(processName, fallbackProcessNames);
            if (proc == null)
                return (new List<MatrixCandidate>(), $"Process '{processName}' not found.");

            IntPtr handle = Win32MemoryApi.OpenProcess(
                Win32MemoryApi.PROCESS_VM_READ | Win32MemoryApi.PROCESS_QUERY_INFORMATION,
                false,
                proc.Id);

            if (handle == IntPtr.Zero)
                return (new List<MatrixCandidate>(), "Access denied opening process.");

            try
            {
                var kept = FilterDynamicCandidates(handle, existing, swapXZAxes, minDeltaMeters: 0.2f, minAngleDeg: 1.0f, maxDeltaMeters: 6000f, ct);
                return (kept, $"Narrowed down to {kept.Count} live moving transform matrices. Select one and click 'Lock Selected Address'.");
            }
            finally
            {
                Win32MemoryApi.CloseHandle(handle);
            }
        }, ct);
    }

    private static List<MatrixCandidate> SweepWritableHeap(
        IntPtr handle,
        bool swapXZAxes,
        TransformMatrixLayout preferredLayout,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var results = new List<MatrixCandidate>(4096);
        var regions = EnumerateWritableRegions(handle);
        long totalBytes = regions.Sum(r => r.Size);
        long scannedBytes = 0;

        bool scanRow = preferredLayout is TransformMatrixLayout.Auto or TransformMatrixLayout.RowTranslation4x4;
        bool scanCol = preferredLayout is TransformMatrixLayout.Auto or TransformMatrixLayout.ColumnTranslation4x4;

        const int chunkSize = 4 * 1024 * 1024;
        byte[] buf = new byte[chunkSize];

        foreach (var (baseAddr, size) in regions)
        {
            ct.ThrowIfCancellationRequested();
            long offset = 0;

            while (offset < size && results.Count < MaxSweepCandidates)
            {
                ct.ThrowIfCancellationRequested();
                int toRead = (int)System.Math.Min(chunkSize, size - offset);

                if (Win32MemoryApi.ReadProcessMemory(
                    handle,
                    new IntPtr(baseAddr.ToInt64() + offset),
                    buf,
                    (nuint)toRead,
                    out nuint bytesRead) && bytesRead >= 64)
                {
                    ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, (int)bytesRead));
                    int maxIndex = floats.Length - 16;

                    for (int i = 0; i <= maxIndex && results.Count < MaxSweepCandidates; i++)
                    {
                        TransformMatrixLayout matchedLayout = TransformMatrixLayout.Auto;

                        // Fast inline check A: Ogre3D / Column-Translation 4x4 (f[12..14]==0, f[15]==1, pos in f[3],f[7],f[11])
                        if (scanCol &&
                            floats[i + 15] == 1f &&
                            floats[i + 12] == 0f &&
                            floats[i + 13] == 0f &&
                            floats[i + 14] == 0f)
                        {
                            float tx = floats[i + 3], ty = floats[i + 7], tz = floats[i + 11];
                            if (float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(tz) &&
                                (MathF.Abs(tx) > 0.5f || MathF.Abs(ty) > 0.5f || MathF.Abs(tz) > 0.5f) &&
                                MathF.Abs(tx) < 1e7f && MathF.Abs(ty) < 1e7f && MathF.Abs(tz) < 1e7f)
                            {
                                matchedLayout = TransformMatrixLayout.ColumnTranslation4x4;
                            }
                        }

                        // Fast inline check B: Frostbite / DirectX Row-Translation 4x4 (16-byte aligned: f[3]==f[7]==f[11]==0, pos in f[12..14])
                        if (matchedLayout == TransformMatrixLayout.Auto && scanRow && (i & 3) == 0 &&
                            floats[i + 3] == 0f &&
                            floats[i + 7] == 0f &&
                            floats[i + 11] == 0f &&
                            (floats[i + 15] == 1f || floats[i + 15] == 0f))
                        {
                            float tx = floats[i + 12], ty = floats[i + 13], tz = floats[i + 14];
                            if (float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(tz) &&
                                (MathF.Abs(tx) > 0.5f || MathF.Abs(ty) > 0.5f || MathF.Abs(tz) > 0.5f) &&
                                MathF.Abs(tx) < 1e7f && MathF.Abs(ty) < 1e7f && MathF.Abs(tz) < 1e7f)
                            {
                                matchedLayout = TransformMatrixLayout.RowTranslation4x4;
                            }
                        }

                        if (matchedLayout == TransformMatrixLayout.Auto)
                            continue;

                        ReadOnlySpan<float> slice = floats.Slice(i, 16);
                        Matrix4x4 m = TransformKinematics.FromRawFloats(slice, matchedLayout, swapXZAxes);
                        if (!AngleMath.IsValidTransformMatrix(m, 0.03f))
                            continue;

                        var (p, y, r) = ExtractEuler(m);
                        results.Add(new MatrixCandidate(
                            new IntPtr(baseAddr.ToInt64() + offset + (long)i * 4),
                            matchedLayout,
                            new Vector3(m.M41, m.M42, m.M43),
                            p, r, y, 0f));

                        // Advance past this 64-byte matrix to avoid overlapping false hits
                        i += 15;
                    }
                }

                offset += toRead;
                scannedBytes += toRead;
                progress?.Report(totalBytes > 0 ? (double)scannedBytes / totalBytes : 1.0);
            }
        }

        return results;
    }

    private static List<MatrixCandidate> FilterDynamicCandidates(
        IntPtr handle,
        IReadOnlyList<MatrixCandidate> existing,
        bool swapXZAxes,
        float minDeltaMeters,
        float minAngleDeg,
        float maxDeltaMeters,
        CancellationToken ct)
    {
        var kept = new List<MatrixCandidate>();
        byte[] buf = new byte[64];
        float[] f = new float[16];

        foreach (var c in existing)
        {
            ct.ThrowIfCancellationRequested();
            if (!Win32MemoryApi.ReadProcessMemory(handle, c.Address, buf, 64, out nuint read) || read != 64)
                continue;

            Buffer.BlockCopy(buf, 0, f, 0, 64);
            Matrix4x4 m = TransformKinematics.FromRawFloats(f, c.Layout, swapXZAxes);
            if (!AngleMath.IsValidTransformMatrix(m, 0.04f))
                continue;

            var pos = new Vector3(m.M41, m.M42, m.M43);
            float delta = Vector3.Distance(pos, c.Position);
            if (delta > maxDeltaMeters)
                continue;

            var (p, y, r) = ExtractEuler(m);
            float angDelta =
                MathF.Abs(AngleMath.ShortestAngleDeltaDeg(p, c.PitchDeg)) +
                MathF.Abs(AngleMath.ShortestAngleDeltaDeg(r, c.RollDeg)) +
                MathF.Abs(AngleMath.ShortestAngleDeltaDeg(y, c.YawDeg));

            if (delta < minDeltaMeters && angDelta < minAngleDeg)
                continue;

            kept.Add(new MatrixCandidate(c.Address, c.Layout, pos, p, r, y, delta, c.TotalRotationDeg + angDelta));
        }

        return kept;
    }

    private static (float Pitch, float Yaw, float Roll) ExtractEuler(in Matrix4x4 m)
    {
        var rot = new Matrix4x4(
            m.M11, m.M12, m.M13, 0f,
            m.M21, m.M22, m.M23, 0f,
            m.M31, m.M32, m.M33, 0f,
            0f,    0f,    0f,    1f);
        return AngleMath.ExtractSimHubEulerDegrees(Quaternion.CreateFromRotationMatrix(rot));
    }

    private static List<(IntPtr BaseAddress, long Size)> EnumerateWritableRegions(IntPtr handle)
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

            if (Win32MemoryApi.IsWritableDynamicRegion(mbi))
                regions.Add((mbi.BaseAddress, regionSize));

            long next = mbi.BaseAddress.ToInt64() + regionSize;
            if (next <= addr)
                break;
            addr = next;
        }

        return regions;
    }

    private static void PlayStartTone(bool enabled)
    {
        if (!enabled) return;
        try { Win32MemoryApi.Beep(880, 110); } catch { }
    }

    private static void PlaySuccessChime(bool enabled)
    {
        if (!enabled) return;
        try
        {
            Win32MemoryApi.Beep(660, 100);
            Win32MemoryApi.Beep(990, 160);
        }
        catch { }
    }

    private static void PlayFailTone(bool enabled)
    {
        if (!enabled) return;
        try
        {
            Win32MemoryApi.Beep(330, 140);
            Win32MemoryApi.Beep(260, 180);
        }
        catch { }
    }

    private sealed class CorrelationTracker
    {
        public MatrixCandidate Initial { get; }
        public float[] PitchRates { get; }
        public float[] RollRates { get; }
        public float[] YawRates { get; }

        public int ValidFrames { get; private set; }
        public int InvalidFrames { get; set; }
        public int JumpSpikes { get; private set; }
        public float TotalDistMeters { get; private set; }
        public float TotalRotDeg { get; private set; }
        public float PitchRotTotal { get; private set; }
        public float RollRotTotal { get; private set; }
        public float YawRotTotal { get; private set; }

        public Vector3 LastPos { get; private set; }
        public float LastPitch { get; private set; }
        public float LastRoll { get; private set; }
        public float LastYaw { get; private set; }
        private bool _hasPrev;

        public CorrelationTracker(MatrixCandidate initial, int sampleCount)
        {
            Initial = initial;
            PitchRates = new float[sampleCount];
            RollRates = new float[sampleCount];
            YawRates = new float[sampleCount];
            LastPos = initial.Position;
            LastPitch = initial.PitchDeg;
            LastRoll = initial.RollDeg;
            LastYaw = initial.YawDeg;
        }

        public void RecordSample(int idx, Vector3 pos, float pitch, float roll, float yaw)
        {
            ValidFrames++;
            if (_hasPrev)
            {
                float dPos = Vector3.Distance(pos, LastPos);
                if (dPos > 300f)
                {
                    JumpSpikes++;
                }
                else
                {
                    TotalDistMeters += dPos;
                }

                float dp = AngleMath.ShortestAngleDeltaDeg(pitch, LastPitch);
                float dr = AngleMath.ShortestAngleDeltaDeg(roll, LastRoll);
                float dy = AngleMath.ShortestAngleDeltaDeg(yaw, LastYaw);

                PitchRates[idx] = dp;
                RollRates[idx] = dr;
                YawRates[idx] = dy;

                PitchRotTotal += MathF.Abs(dp);
                RollRotTotal += MathF.Abs(dr);
                YawRotTotal += MathF.Abs(dy);
                TotalRotDeg += MathF.Abs(dp) + MathF.Abs(dr) + MathF.Abs(dy);
            }

            _hasPrev = true;
            LastPos = pos;
            LastPitch = pitch;
            LastRoll = roll;
            LastYaw = yaw;
        }
    }
}
