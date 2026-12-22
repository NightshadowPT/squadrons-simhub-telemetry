using System.Diagnostics;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Windows.Memory;

/// <summary>
/// Snapshot of the currently focused Windows foreground window (process image name without extension and window title).
/// </summary>
public readonly record struct ForegroundWindowInfo(
    string ProcessName,
    string WindowTitle,
    bool IsValid);

/// <summary>
/// Lightweight foreground window &amp; running process monitor used to:
/// 1) Automatically gate ambient flight rumble so the rig stays silent when Alt-Tabbed, paused, or closed.
/// 2) Automatically detect when a supported game launches and switch Motion Forge's active game profile.
/// Uses <c>PROCESS_QUERY_LIMITED_INFORMATION</c> + <c>QueryFullProcessImageNameW</c> with <c>GetWindowTextW</c>
/// so elevated, protected, and Easy Anti-Cheat (EAC) games never fail focus detection silently.
/// </summary>
public static class GameWindowMonitor
{
    private const int MaxPathBufferChars = 1024;
    private const int MaxTitleBufferChars = 1024;

    /// <summary>
    /// Reads the currently focused foreground window's process name (without <c>.exe</c>) and window title.
    /// Safe against elevated and Easy Anti-Cheat protected games.
    /// </summary>
    public static ForegroundWindowInfo GetForegroundWindowInfo()
    {
        try
        {
            IntPtr fg = Win32MemoryApi.GetForegroundWindow();
            if (fg == IntPtr.Zero)
                return new ForegroundWindowInfo(string.Empty, string.Empty, false);

            string windowTitle = TryGetWindowTitle(fg);
            string processName = string.Empty;

            _ = Win32MemoryApi.GetWindowThreadProcessId(fg, out uint pid);
            if (pid != 0)
            {
                processName = TryGetProcessNameByPid(pid) ?? string.Empty;
            }

            bool isValid = !string.IsNullOrEmpty(processName) || !string.IsNullOrEmpty(windowTitle);
            return new ForegroundWindowInfo(processName, windowTitle, isValid);
        }
        catch
        {
            return new ForegroundWindowInfo(string.Empty, string.Empty, false);
        }
    }

    /// <summary>
    /// Checks whether the currently focused foreground window matches any of the supplied
    /// <paramref name="processNames"/> (exact normalized or alias/substring match),
    /// <paramref name="windowTitleKeywords"/>, or user <paramref name="customOverride"/> (process or title).
    /// Outputs the captured <paramref name="fgInfo"/> for live diagnostics.
    /// </summary>
    public static bool IsGameWindowFocused(
        IReadOnlyList<string> processNames,
        IReadOnlyList<string>? windowTitleKeywords,
        string? customOverride,
        out ForegroundWindowInfo fgInfo)
    {
        fgInfo = GetForegroundWindowInfo();
        return MatchesGameWindow(fgInfo, processNames, windowTitleKeywords, customOverride);
    }

    /// <summary>
    /// Convenience overload of <see cref="IsGameWindowFocused(IReadOnlyList{string}, IReadOnlyList{string}?, string?, out ForegroundWindowInfo)"/>
    /// when the caller does not need the foreground window info output.
    /// </summary>
    public static bool IsGameWindowFocused(
        IReadOnlyList<string> processNames,
        IReadOnlyList<string>? windowTitleKeywords = null,
        string? customOverride = null) =>
        IsGameWindowFocused(processNames, windowTitleKeywords, customOverride, out _);

    /// <summary>
    /// Pure matching helper that evaluates whether a captured <see cref="ForegroundWindowInfo"/>
    /// matches the given game process names, window title keywords, or user custom override.
    /// </summary>
    public static bool MatchesGameWindow(
        ForegroundWindowInfo fgInfo,
        IReadOnlyList<string>? processNames,
        IReadOnlyList<string>? windowTitleKeywords = null,
        string? customOverride = null)
    {
        if (!fgInfo.IsValid)
            return false;

        string fgProcRaw = fgInfo.ProcessName ?? string.Empty;
        string fgTitle = fgInfo.WindowTitle ?? string.Empty;
        string fgNorm = GameProfileCatalog.NormalizeProcessName(fgProcRaw);
        string fgCompact = NormalizeCompact(fgProcRaw);

        // 1. Explicit user custom override (supports comma/semicolon-separated process or title patterns)
        if (!string.IsNullOrWhiteSpace(customOverride))
        {
            string[] overrideTokens = customOverride.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string token in overrideTokens)
            {
                if (string.IsNullOrWhiteSpace(token))
                    continue;

                if (!string.IsNullOrEmpty(fgNorm))
                {
                    string tokenNorm = GameProfileCatalog.NormalizeProcessName(token);
                    string tokenCompact = NormalizeCompact(token);
                    if (fgNorm.Equals(tokenNorm, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrEmpty(tokenCompact) && tokenCompact.Length >= 3 &&
                         fgCompact.Contains(tokenCompact, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }

                if (!string.IsNullOrEmpty(fgTitle) &&
                    fgTitle.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        // 2. Normalized exact & alias/substring process name match
        if (processNames != null && processNames.Count > 0 && !string.IsNullOrEmpty(fgNorm))
        {
            bool fgLooksLikeLauncher = fgProcRaw.Contains("launcher", StringComparison.OrdinalIgnoreCase);

            foreach (string candidate in processNames)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    continue;

                string candNorm = GameProfileCatalog.NormalizeProcessName(candidate);
                if (string.IsNullOrEmpty(candNorm))
                    continue;

                // Exact normalized match (e.g. "Rebel Galaxy Outlaw" == "RebelGalaxyOutlaw.exe")
                if (fgNorm.Equals(candNorm, StringComparison.OrdinalIgnoreCase))
                    return true;

                // Ignore launcher executables for fuzzy/substring matching unless explicitly listed as a candidate
                if (fgLooksLikeLauncher && !candidate.Contains("launcher", StringComparison.OrdinalIgnoreCase))
                    continue;

                string candCompact = NormalizeCompact(candidate);
                if (string.IsNullOrEmpty(candCompact))
                    continue;

                // Exact compact match (handles hyphens/underscores, e.g. "dosbox-x" vs "dosbox_x")
                if (fgCompact.Equals(candCompact, StringComparison.OrdinalIgnoreCase))
                    return true;

                // Substring / versioned alias match (e.g. "dosbox" -> "dosbox-staging", "mame" -> "mame0270",
                // "starwarssquadrons" -> "starwarssquadrons_trial", "AceCombat8" -> "AceCombat8-Win64-Shipping")
                if (candCompact.Length >= 4 && fgCompact.Contains(candCompact, StringComparison.OrdinalIgnoreCase))
                    return true;

                // Short 3-char aliases (e.g. "RGO", "WCP") require prefix with a separator or digit suffix
                if (candCompact.Length == 3 && MatchesShortAliasPrefix(fgProcRaw, candCompact))
                    return true;
            }
        }

        // 3. Window title keyword fallback (protects against anti-cheat or emulator wrappers;
        //    skips Motion Forge itself AND browsers/chat/shell/IDE apps so Chrome/Discord tabs never spoof game focus!)
        if (windowTitleKeywords != null &&
            windowTitleKeywords.Count > 0 &&
            !string.IsNullOrEmpty(fgTitle) &&
            !IsMotionForgeSelfProcess(fgNorm) &&
            !IsNonGameDesktopProcess(fgNorm))
        {
            foreach (string keyword in windowTitleKeywords)
            {
                if (string.IsNullOrWhiteSpace(keyword))
                    continue;

                string trimmed = keyword.Trim();
                if (trimmed.Length >= 3 && fgTitle.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private static readonly HashSet<string> NonGameDesktopProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "iexplore",
        "discord", "slack", "teams", "ms-teams", "telegram", "whatsapp", "signal", "skype",
        "explorer", "searchhost", "shellexperiencehost", "startmenuexperiencehost", "applicationframehost",
        "code", "devenv", "rider64", "idea64", "notepad", "notepad++", "sublime_text",
        "windowsterminal", "wt", "powershell", "pwsh", "cmd", "conhost",
        "spotify", "vlc", "obs64", "obs32", "simhubwpf", "taskmgr", "mmc", "regedit"
    };

    private static bool IsNonGameDesktopProcess(string normalizedProcessName) =>
        !string.IsNullOrEmpty(normalizedProcessName) && NonGameDesktopProcesses.Contains(normalizedProcessName);

    public static bool IsAnyGameProcessFocused(IReadOnlyList<string> processNames)
    {
        if (processNames.Count == 0)
            return false;

        return IsGameWindowFocused(processNames, windowTitleKeywords: null, customOverride: null, out _);
    }

    /// <summary>
    /// Detects which supported game is currently running (prioritizing the foreground window if a supported game is focused).
    /// Returns the matching GameProfile Id, or null if no supported game is running.
    /// </summary>
    public static string? DetectRunningGameId()
    {
        try
        {
            // 1. Fast path: check foreground window first (~0.05 ms, EAC/elevated-safe)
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
        ForegroundWindowInfo info = GetForegroundWindowInfo();
        return info.IsValid && !string.IsNullOrWhiteSpace(info.ProcessName)
            ? info.ProcessName
            : null;
    }

    private static string? TryGetProcessNameByPid(uint pid)
    {
        // Primary path: OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION) + QueryFullProcessImageNameW
        // Works reliably even for elevated (Admin) and Easy Anti-Cheat protected games!
        IntPtr hProc = IntPtr.Zero;
        try
        {
            hProc = Win32MemoryApi.OpenProcess(Win32MemoryApi.PROCESS_QUERY_LIMITED_INFORMATION, false, (int)pid);
            if (hProc != IntPtr.Zero)
            {
                char[] pathBuf = new char[MaxPathBufferChars];
                uint size = (uint)pathBuf.Length;
                if (Win32MemoryApi.QueryFullProcessImageNameW(hProc, 0, pathBuf, ref size) && size > 0)
                {
                    string fullPath = new string(pathBuf, 0, (int)size);
                    string fileName = Path.GetFileNameWithoutExtension(fullPath);
                    if (!string.IsNullOrWhiteSpace(fileName))
                        return fileName;
                }
            }
        }
        catch
        {
            // Fall through to Process.GetProcessById fallback
        }
        finally
        {
            if (hProc != IntPtr.Zero)
            {
                try { _ = Win32MemoryApi.CloseHandle(hProc); } catch { }
            }
        }

        // Fallback path: managed Process lookup
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    private static string TryGetWindowTitle(IntPtr hWnd)
    {
        try
        {
            int length = Win32MemoryApi.GetWindowTextLengthW(hWnd);
            if (length <= 0)
                return string.Empty;

            int bufLen = Math.Min(length + 1, MaxTitleBufferChars);
            char[] buffer = new char[bufLen];
            int copied = Win32MemoryApi.GetWindowTextW(hWnd, buffer, bufLen);
            return copied > 0 ? new string(buffer, 0, copied).Trim() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string NormalizeCompact(string name) =>
        GameProfileCatalog.NormalizeProcessName(name)
            .Replace("-", "", StringComparison.Ordinal)
            .Replace("_", "", StringComparison.Ordinal);

    private static bool MatchesShortAliasPrefix(string fgProcRaw, string shortAlias)
    {
        string trimmed = fgProcRaw.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (!trimmed.StartsWith(shortAlias, StringComparison.OrdinalIgnoreCase))
            return false;

        if (trimmed.Length == shortAlias.Length)
            return true;

        char next = trimmed[shortAlias.Length];
        return next is '_' or '-' or '.' or ' ' || char.IsDigit(next);
    }

    private static bool IsMotionForgeSelfProcess(string normalizedProcName) =>
        normalizedProcName.Equals("motionforge", StringComparison.OrdinalIgnoreCase) ||
        normalizedProcName.Equals("squadronstelemetry.app", StringComparison.OrdinalIgnoreCase);
}
