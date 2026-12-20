using System.Diagnostics;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Windows.Memory;

/// <summary>
/// Lightweight foreground window &amp; running process monitor used to:
/// 1) Automatically gate ambient flight rumble so the rig stays silent when Alt-Tabbed, paused, or closed.
/// 2) Automatically detect when a supported game launches and switch Motion Forge's active game profile.
/// </summary>
public static class GameWindowMonitor
{
    public static bool IsAnyGameProcessFocused(IReadOnlyList<string> processNames)
    {
        if (processNames.Count == 0)
            return false;

        string? fgName = TryGetForegroundProcessName();
        if (string.IsNullOrWhiteSpace(fgName))
            return false;

        string fgNorm = GameProfileCatalog.NormalizeProcessName(fgName);
        foreach (string candidate in processNames)
        {
            if (fgNorm.Equals(GameProfileCatalog.NormalizeProcessName(candidate), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Detects which supported game is currently running (prioritizing the foreground window if a supported game is focused).
    /// Returns the matching GameProfile Id, or null if no supported game is running.
    /// </summary>
    public static string? DetectRunningGameId()
    {
        try
        {
            // 1. Fast path: check foreground window first (~0.05 ms)
            string? fgName = TryGetForegroundProcessName();
            if (!string.IsNullOrWhiteSpace(fgName))
            {
                var fgMatch = GameProfileCatalog.MatchRunningProcesses([fgName]);
                if (fgMatch != null)
                    return fgMatch.Id;
            }

            // 2. Scan running processes (disposing every Process handle cleanly)
            var runningNames = new List<string>(128);
            Process[] procs = Process.GetProcesses();
            try
            {
                foreach (var p in procs)
                {
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(p.ProcessName))
                            runningNames.Add(p.ProcessName);
                    }
                    catch
                    {
                        // Ignore protected/exiting processes
                    }
                }
            }
            finally
            {
                foreach (var p in procs)
                {
                    try { p.Dispose(); } catch { }
                }
            }

            return GameProfileCatalog.MatchRunningProcesses(runningNames)?.Id;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetForegroundProcessName()
    {
        try
        {
            IntPtr fg = Win32MemoryApi.GetForegroundWindow();
            if (fg == IntPtr.Zero)
                return null;

            _ = Win32MemoryApi.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0)
                return null;

            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }
}
