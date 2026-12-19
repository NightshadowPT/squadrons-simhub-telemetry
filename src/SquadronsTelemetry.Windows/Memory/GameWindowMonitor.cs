using System.Diagnostics;

namespace SquadronsTelemetry.Windows.Memory;

/// <summary>
/// Ultra-lightweight (<0.1ms) foreground window check used to automatically gate
/// ambient flight rumble so the rig stays silent when Alt-Tabbed, paused on desktop, or closed.
/// </summary>
public static class GameWindowMonitor
{
    public static bool IsAnyGameProcessFocused(IReadOnlyList<string> processNames)
    {
        if (processNames.Count == 0)
            return false;

        try
        {
            IntPtr fg = Win32MemoryApi.GetForegroundWindow();
            if (fg == IntPtr.Zero)
                return false;

            _ = Win32MemoryApi.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0)
                return false;

            using var proc = Process.GetProcessById((int)pid);
            string fgNorm = Normalize(proc.ProcessName);
            foreach (string candidate in processNames)
            {
                if (fgNorm.Equals(Normalize(candidate), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string Normalize(string name) =>
        name.Replace(".exe", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" ", "", StringComparison.Ordinal)
            .Trim();
}
