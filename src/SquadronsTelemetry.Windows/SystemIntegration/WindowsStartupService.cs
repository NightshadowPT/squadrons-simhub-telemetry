using Microsoft.Win32;

namespace SquadronsTelemetry.Windows.SystemIntegration;

/// <summary>
/// Manages Motion Forge's per-user Windows Boot startup entry under
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> (no administrator privileges required).
/// </summary>
public static class WindowsStartupService
{
    public const string RunRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RegistryValueName = "MotionForge";
    public const string MinimizedArgument = "--minimized";

    /// <summary>
    /// Builds the exact command line stored in the Windows Run registry key.
    /// </summary>
    public static string BuildRunCommand(string executablePath, bool startMinimized)
    {
        string cleaned = (executablePath ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(cleaned))
            return string.Empty;

        return startMinimized
            ? $"\"{cleaned}\" {MinimizedArgument}"
            : $"\"{cleaned}\"";
    }

    /// <summary>
    /// Parses a stored Windows Run command line to detect whether the <c>--minimized</c> flag is present.
    /// </summary>
    public static bool HasMinimizedArgument(string? commandLine) =>
        !string.IsNullOrWhiteSpace(commandLine) &&
        commandLine.Contains(MinimizedArgument, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves the current running MotionForge.exe full path.
    /// </summary>
    public static string GetCurrentExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            processPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        string candidate = Path.Combine(AppContext.BaseDirectory, "MotionForge.exe");
        return File.Exists(candidate) ? candidate : (processPath ?? candidate);
    }

    /// <summary>
    /// Checks whether Motion Forge is currently registered to start on Windows login.
    /// </summary>
    public static bool IsRegistered(out bool registeredMinimized, out string? registeredCommand)
    {
        registeredMinimized = false;
        registeredCommand = null;

        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: false);
            if (key?.GetValue(RegistryValueName) is string cmd && !string.IsNullOrWhiteSpace(cmd))
            {
                registeredCommand = cmd;
                registeredMinimized = HasMinimizedArgument(cmd);
                return true;
            }
        }
        catch
        {
            // Ignore registry read issues
        }

        return false;
    }

    /// <summary>
    /// Enables or disables starting Motion Forge automatically when Windows boots.
    /// </summary>
    public static bool TrySetEnabled(
        bool enabled,
        bool startMinimized,
        out string statusMessage,
        string? executablePath = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            statusMessage = "Windows startup registration is only available on Windows.";
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunRegistrySubKey, writable: true);
            if (key == null)
            {
                statusMessage = "Could not open Windows Startup registry key.";
                return false;
            }

            if (enabled)
            {
                string exePath = string.IsNullOrWhiteSpace(executablePath)
                    ? GetCurrentExecutablePath()
                    : executablePath.Trim();

                if (string.IsNullOrWhiteSpace(exePath))
                {
                    statusMessage = "Could not determine MotionForge.exe path for Windows startup.";
                    return false;
                }

                string command = BuildRunCommand(exePath, startMinimized);
                key.SetValue(RegistryValueName, command, RegistryValueKind.String);
                statusMessage = startMinimized
                    ? "Enabled — Motion Forge will start minimized to the System Tray on Windows boot."
                    : "Enabled — Motion Forge will open normally on Windows boot.";
                return true;
            }
            else
            {
                if (key.GetValue(RegistryValueName) != null)
                    key.DeleteValue(RegistryValueName, throwOnMissingValue: false);

                statusMessage = "Disabled — Motion Forge will not launch automatically on Windows boot.";
                return true;
            }
        }
        catch (Exception ex)
        {
            statusMessage = $"Failed to update Windows startup setting: {ex.Message}";
            return false;
        }
    }
}
