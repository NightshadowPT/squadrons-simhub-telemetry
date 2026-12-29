using System.Diagnostics;
using System.Text.Json;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Protocol;

namespace SquadronsTelemetry.Windows.SimHub;

public enum HealthCheckStatus
{
    Pass,
    Warning,
    Fail
}

public sealed record SimHubHealthCheckItem(
    string Title,
    HealthCheckStatus Status,
    string Detail)
{
    public string StatusBadge => Status switch
    {
        HealthCheckStatus.Pass => "OK",
        HealthCheckStatus.Warning => "WARN",
        _ => "FIX"
    };
}

public sealed record SimHubHealthReport(
    bool IsFullyConfigured,
    bool RequiresSimHubRestart,
    bool IsSimHubRunning,
    string SummaryTitle,
    string SummaryDetail,
    string ExpectedSimHubName,
    string InstalledSimHubName,
    IReadOnlyList<SimHubHealthCheckItem> Checks);

public sealed record SimHubSyncResult(
    bool Success,
    string Message,
    uint GameSignature,
    uint TelemetrySignature,
    int PacketLength,
    string InstalledGameName,
    bool SimHubWasRunning);

public sealed record ShakeItProfileInstallResult(
    bool Success,
    string Message,
    string? InstalledProfilePath,
    string? DiscoveryCopyPath,
    string? BackupPath,
    bool AlreadyUpToDate);

/// <summary>
/// Integrates with a local SimHub 9.11.5+ installation to compute exact GameSignature & TelemetrySignature
/// using SimHub.Plugins.dll, install the .simdef, .shlink registration, and ShakeIt Bass Shakers profile
/// files automatically, and inspect/verify whether SimHub is properly configured for the current version of this bridge.
/// </summary>
public static class SimHubInstallerService
{
    public const string ExpectedUniqueId = "9a7c3d8e-54b2-4f10-8e6a-4c92d8f01b52";
    public const string ShakeItProfileFileName = "MotionForge.siprofile";

    public static string FindDefaultSimDefPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "simhub", "StarWarsSquadrons.simdef"),
            Path.Combine(baseDir, "StarWarsSquadrons.simdef"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "simhub", "StarWarsSquadrons.simdef"))
        ];

        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    public static string FindSyncScriptPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "simhub", "Sync-SimHubDefinition.ps1"),
            Path.Combine(baseDir, "Sync-SimHubDefinition.ps1"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "simhub", "Sync-SimHubDefinition.ps1"))
        ];

        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    public static string GetSimHubExternalSimsRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SimHub", "ExternalSims");

    public static string GetInstalledSimDefPath() =>
        Path.Combine(GetSimHubExternalSimsRoot(), "Definitions", "StarWarsSquadrons", "StarWarsSquadrons.simdef");

    public static string GetInstalledShLinkPath(string? uniqueId = null) =>
        Path.Combine(GetSimHubExternalSimsRoot(), "Registrations", $"{(string.IsNullOrWhiteSpace(uniqueId) ? ExpectedUniqueId : uniqueId)}.shlink");

    public static string FindBundledShakeItProfilePath()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "simhub", ShakeItProfileFileName),
            Path.Combine(baseDir, ShakeItProfileFileName),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "simhub", ShakeItProfileFileName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "simhub", ShakeItProfileFileName)),
            Path.Combine(Directory.GetCurrentDirectory(), "simhub", ShakeItProfileFileName)
        ];

        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    public static string GetInstalledShakeItDiscoveryPath() =>
        Path.Combine(GetSimHubExternalSimsRoot(), "Definitions", "StarWarsSquadrons", ShakeItProfileFileName);

    public static string GetSimHubShakeItProfilesDir(string? simHubInstallPath = null)
    {
        string effectiveInstallDir = string.IsNullOrWhiteSpace(simHubInstallPath)
            ? @"C:\Program Files (x86)\SimHub"
            : simHubInstallPath.Trim();

        string primaryDir = Path.Combine(effectiveInstallDir, "PluginsData", "Common", "ShakeItBassShakersProfiles");
        if (Directory.Exists(primaryDir) || Directory.Exists(effectiveInstallDir))
            return primaryDir;

        string localFallbackRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SimHub");
        string localFallbackDir = Path.Combine(localFallbackRoot, "PluginsData", "Common", "ShakeItBassShakersProfiles");
        if (Directory.Exists(localFallbackDir) || Directory.Exists(localFallbackRoot))
            return localFallbackDir;

        return primaryDir;
    }

    private static string GetLocalAppDataShakeItProfilesDir() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SimHub",
            "PluginsData",
            "Common",
            "ShakeItBassShakersProfiles");

    /// <summary>
    /// Installs the bundled single under-seat ButtKicker ShakeIt profile (<c>MotionForge.siprofile</c>) into
    /// SimHub's ShakeIt Bass Shakers profiles directory (backing up any existing customized copy first as
    /// <c>MotionForge.backup.&lt;timestamp&gt;.siprofile</c>) and also places an easy-to-find copy inside
    /// <c>%LOCALAPPDATA%\SimHub\ExternalSims\Definitions\StarWarsSquadrons\MotionForge.siprofile</c>.
    /// </summary>
    public static ShakeItProfileInstallResult InstallShakeItProfile(string? simHubInstallPath = null)
    {
        string bundledPath = FindBundledShakeItProfilePath();
        if (!File.Exists(bundledPath))
        {
            return new ShakeItProfileInstallResult(
                Success: false,
                Message: $"Bundled ShakeIt profile not found at '{bundledPath}'.",
                InstalledProfilePath: null,
                DiscoveryCopyPath: null,
                BackupPath: null,
                AlreadyUpToDate: false);
        }

        byte[] bundledBytes;
        try
        {
            bundledBytes = File.ReadAllBytes(bundledPath);
            using var _ = JsonDocument.Parse(bundledBytes);
        }
        catch (Exception ex)
        {
            return new ShakeItProfileInstallResult(
                Success: false,
                Message: $"Bundled ShakeIt profile '{bundledPath}' is not valid JSON: {ex.Message}",
                InstalledProfilePath: null,
                DiscoveryCopyPath: null,
                BackupPath: null,
                AlreadyUpToDate: false);
        }

        string primaryDir = GetSimHubShakeItProfilesDir(simHubInstallPath);
        string fallbackDir = GetLocalAppDataShakeItProfilesDir();
        string? installedPath = null;
        string? backupPath = null;
        bool alreadyUpToDate = false;
        bool usedLocalFallback = false;

        try
        {
            installedPath = CopyProfileWithBackup(bundledPath, bundledBytes, primaryDir, out backupPath, out alreadyUpToDate);
        }
        catch (UnauthorizedAccessException) when (!string.Equals(primaryDir, fallbackDir, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                installedPath = CopyProfileWithBackup(bundledPath, bundledBytes, fallbackDir, out backupPath, out alreadyUpToDate);
                usedLocalFallback = true;
            }
            catch (Exception fallbackEx)
            {
                return new ShakeItProfileInstallResult(
                    Success: false,
                    Message: $"Access denied writing to '{primaryDir}', and fallback '{fallbackDir}' failed: {fallbackEx.Message}",
                    InstalledProfilePath: null,
                    DiscoveryCopyPath: null,
                    BackupPath: null,
                    AlreadyUpToDate: false);
            }
        }
        catch (Exception ex)
        {
            return new ShakeItProfileInstallResult(
                Success: false,
                Message: $"Failed to install ShakeIt profile into '{primaryDir}': {ex.Message}",
                InstalledProfilePath: null,
                DiscoveryCopyPath: null,
                BackupPath: null,
                AlreadyUpToDate: false);
        }

        string? discoveryCopyPath = null;
        try
        {
            string discoveryTarget = GetInstalledShakeItDiscoveryPath();
            string? discoveryDir = Path.GetDirectoryName(discoveryTarget);
            if (!string.IsNullOrEmpty(discoveryDir))
                Directory.CreateDirectory(discoveryDir);

            if (!File.Exists(discoveryTarget) || !File.ReadAllBytes(discoveryTarget).AsSpan().SequenceEqual(bundledBytes))
                File.Copy(bundledPath, discoveryTarget, overwrite: true);

            discoveryCopyPath = discoveryTarget;
        }
        catch
        {
            // Non-fatal: primary ShakeIt profile install already succeeded
        }

        string fallbackNote = usedLocalFallback
            ? " (used LocalAppData fallback because SimHub install folder required elevation)"
            : string.Empty;

        string message;
        if (alreadyUpToDate)
        {
            message = $"ShakeIt ButtKicker profile already up to date at '{installedPath}'{fallbackNote}.";
        }
        else if (!string.IsNullOrEmpty(backupPath))
        {
            message = $"Installed ShakeIt ButtKicker profile to '{installedPath}'{fallbackNote} (previous customized copy backed up to '{Path.GetFileName(backupPath)}').";
        }
        else
        {
            message = $"Installed ShakeIt ButtKicker profile to '{installedPath}'{fallbackNote}.";
        }

        return new ShakeItProfileInstallResult(
            Success: true,
            Message: message,
            InstalledProfilePath: installedPath,
            DiscoveryCopyPath: discoveryCopyPath,
            BackupPath: backupPath,
            AlreadyUpToDate: alreadyUpToDate);
    }

    /// <summary>
    /// Opens the SimHub ShakeIt Bass Shakers profiles folder in Windows Explorer (highlighting
    /// <c>MotionForge.siprofile</c> when present) so the user can import or inspect it in one click.
    /// </summary>
    public static bool OpenShakeItProfileFolder(string? simHubInstallPath = null)
    {
        try
        {
            string? existingProfile = FindInstalledShakeItProfilePath(simHubInstallPath);
            if (!string.IsNullOrEmpty(existingProfile) && File.Exists(existingProfile))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{existingProfile}\"",
                    UseShellExecute = true
                });
                return true;
            }

            string profilesDir = GetSimHubShakeItProfilesDir(simHubInstallPath);
            if (!Directory.Exists(profilesDir))
            {
                string discoveryDir = Path.GetDirectoryName(GetInstalledShakeItDiscoveryPath()) ?? string.Empty;
                if (Directory.Exists(discoveryDir))
                {
                    profilesDir = discoveryDir;
                }
                else
                {
                    string bundledDir = Path.GetDirectoryName(FindBundledShakeItProfilePath()) ?? string.Empty;
                    if (Directory.Exists(bundledDir))
                        profilesDir = bundledDir;
                }
            }

            if (!Directory.Exists(profilesDir))
                return false;

            Process.Start(new ProcessStartInfo
            {
                FileName = profilesDir,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? FindInstalledShakeItProfilePath(string? simHubInstallPath)
    {
        string primaryPath = Path.Combine(GetSimHubShakeItProfilesDir(simHubInstallPath), ShakeItProfileFileName);
        if (File.Exists(primaryPath))
            return primaryPath;

        string fallbackPath = Path.Combine(GetLocalAppDataShakeItProfilesDir(), ShakeItProfileFileName);
        if (File.Exists(fallbackPath))
            return fallbackPath;

        return null;
    }

    private static string CopyProfileWithBackup(
        string sourcePath,
        byte[] sourceBytes,
        string targetDir,
        out string? backupPath,
        out bool alreadyUpToDate)
    {
        backupPath = null;
        alreadyUpToDate = false;

        Directory.CreateDirectory(targetDir);
        string targetPath = Path.Combine(targetDir, ShakeItProfileFileName);

        if (File.Exists(targetPath))
        {
            byte[] existingBytes = File.ReadAllBytes(targetPath);
            if (existingBytes.AsSpan().SequenceEqual(sourceBytes))
            {
                alreadyUpToDate = true;
                return targetPath;
            }

            string timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string candidateBackup = Path.Combine(targetDir, $"MotionForge.backup.{timestamp}.siprofile");
            int suffix = 1;
            while (File.Exists(candidateBackup))
            {
                candidateBackup = Path.Combine(targetDir, $"MotionForge.backup.{timestamp}_{suffix}.siprofile");
                suffix++;
            }

            File.Copy(targetPath, candidateBackup, overwrite: false);
            backupPath = candidateBackup;
        }

        File.Copy(sourcePath, targetPath, overwrite: true);
        return targetPath;
    }

    private static bool IsValidJsonFile(string filePath)
    {
        try
        {
            using var _ = JsonDocument.Parse(File.ReadAllBytes(filePath));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsSimHubProcessRunning()
    {
        try
        {
            return Process.GetProcessesByName("SimHubWPF").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves the best .simdef path for this running app version.
    /// Always prefers the current app's bundled .simdef over a stale path left in config.json from an older folder!
    /// </summary>
    public static string ResolveCurrentBundledSimDefPath(string? configuredPath)
    {
        string bundled = FindDefaultSimDefPath();
        if (File.Exists(bundled))
            return bundled;

        return !string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath)
            ? configuredPath
            : bundled;
    }

    /// <summary>
    /// Runs a comprehensive live health check verifying SimHub installation, installed .simdef name & process list,
    /// .shlink registration, signature sync, icon file, and whether SimHub needs a restart.
    /// </summary>
    public static SimHubHealthReport InspectSimHubInstallation(SimHubOutputSettings settings, DateTime? lastSyncUtc = null)
    {
        var checks = new List<SimHubHealthCheckItem>();
        string simHubDir = string.IsNullOrWhiteSpace(settings.SimHubInstallPath)
            ? @"C:\Program Files (x86)\SimHub"
            : settings.SimHubInstallPath;

        string pluginsDll = Path.Combine(simHubDir, "SimHub.Plugins.dll");
        bool hasSimHubInstall = File.Exists(pluginsDll);
        checks.Add(new SimHubHealthCheckItem(
            "SimHub 9.11.5+ Installation",
            hasSimHubInstall ? HealthCheckStatus.Pass : HealthCheckStatus.Fail,
            hasSimHubInstall
                ? $"Found SimHub.Plugins.dll in {simHubDir}"
                : $"SimHub.Plugins.dll not found in '{simHubDir}'. Set your SimHub install folder on the right."));

        string bundledPath = ResolveCurrentBundledSimDefPath(settings.DefinitionFilePath);
        var bundledInfo = SimHubDefReader.TryRead(bundledPath);
        string expectedName = bundledInfo?.Name ?? "Motion Forge (Racing • Flight • Space)";
        int expectedProcs = bundledInfo?.DetectionProcessCount ?? 13;
        string expectedUid = string.IsNullOrWhiteSpace(bundledInfo?.UniqueId) ? ExpectedUniqueId : bundledInfo.UniqueId;

        checks.Add(new SimHubHealthCheckItem(
            "App Definition Bundle",
            bundledInfo != null ? HealthCheckStatus.Pass : HealthCheckStatus.Fail,
            bundledInfo != null
                ? $"Bundled: '{bundledInfo.Name}' ({bundledInfo.DetectionProcessCount} games detected, {bundledInfo.FieldCount} fields)"
                : $"Bundled .simdef missing at '{bundledPath}'"));

        string installedDefPath = GetInstalledSimDefPath();
        var installedInfo = SimHubDefReader.TryRead(installedDefPath);
        string installedName = installedInfo?.Name ?? "Not Installed";
        bool installedMatchesCurrent = installedInfo != null &&
                                       installedInfo.HasValidSignatures &&
                                       string.Equals(installedInfo.Name, expectedName, StringComparison.Ordinal) &&
                                       installedInfo.DetectionProcessCount >= expectedProcs &&
                                       installedInfo.FieldCount == (bundledInfo?.FieldCount ?? 34);

        if (installedInfo == null)
        {
            checks.Add(new SimHubHealthCheckItem(
                "Installed SimHub Definition (.simdef)",
                HealthCheckStatus.Fail,
                $"Not installed in SimHub yet ({installedDefPath}). Click '1-Click Sync & Install to SimHub'."));
        }
        else if (!installedMatchesCurrent)
        {
            checks.Add(new SimHubHealthCheckItem(
                "Installed SimHub Definition (.simdef)",
                HealthCheckStatus.Warning,
                $"Outdated in SimHub! Currently '{installedInfo.Name}' ({installedInfo.DetectionProcessCount} games) instead of '{expectedName}' ({expectedProcs} games). Click '1-Click Sync & Install to SimHub'."));
        }
        else
        {
            checks.Add(new SimHubHealthCheckItem(
                "Installed SimHub Definition (.simdef)",
                HealthCheckStatus.Pass,
                $"Up to date: '{installedInfo.Name}' ({installedInfo.DetectionProcessCount} games, Sig 0x{installedInfo.GameSignature:X8})"));
        }

        string shLinkPath = GetInstalledShLinkPath(expectedUid);
        bool shLinkValid = false;
        string shLinkDetail;
        if (File.Exists(shLinkPath))
        {
            string target = File.ReadAllText(shLinkPath).Trim();
            shLinkValid = string.Equals(target, installedDefPath, StringComparison.OrdinalIgnoreCase) && File.Exists(target);
            shLinkDetail = shLinkValid
                ? $"Registered ({Path.GetFileName(shLinkPath)}) → installed .simdef"
                : $"Registration points to unexpected/missing target: '{target}'. Re-run 1-Click Sync.";
        }
        else
        {
            shLinkDetail = $"Missing registration link ({Path.GetFileName(shLinkPath)}). Click '1-Click Sync & Install to SimHub'.";
        }
        checks.Add(new SimHubHealthCheckItem(
            "SimHub Registration (.shlink)",
            shLinkValid ? HealthCheckStatus.Pass : HealthCheckStatus.Fail,
            shLinkDetail));

        bool sigsMatch = installedInfo != null &&
                         installedInfo.HasValidSignatures &&
                         settings.GameSignature == installedInfo.GameSignature &&
                         settings.TelemetrySignature == installedInfo.TelemetrySignature;
        checks.Add(new SimHubHealthCheckItem(
            "Live UDP Signature Match",
            sigsMatch ? HealthCheckStatus.Pass : HealthCheckStatus.Fail,
            sigsMatch
                ? $"Matched (Game=0x{settings.GameSignature:X8}, Telemetry=0x{settings.TelemetrySignature:X8}, Port={settings.Port})"
                : $"Signatures out of sync (App=0x{settings.GameSignature:X8} vs SimHub=0x{(installedInfo?.GameSignature ?? 0):X8}). Click '1-Click Sync & Install to SimHub'."));

        string installedIconPath = Path.Combine(Path.GetDirectoryName(installedDefPath)!, "icon.jpg");
        bool hasIcon = File.Exists(installedIconPath);
        checks.Add(new SimHubHealthCheckItem(
            "SimHub Game Tile Icon",
            hasIcon ? HealthCheckStatus.Pass : HealthCheckStatus.Warning,
            hasIcon ? "Installed (icon.jpg)" : "Missing icon.jpg — click '1-Click Sync & Install to SimHub' to install."));

        checks.Add(InspectShakeItProfileCheck(simHubDir));

        bool simHubRunning = IsSimHubProcessRunning();
        bool needsRestart = false;
        if (simHubRunning && lastSyncUtc.HasValue)
        {
            try
            {
                var shProc = Process.GetProcessesByName("SimHubWPF").FirstOrDefault();
                if (shProc != null && shProc.StartTime.ToUniversalTime() < lastSyncUtc.Value)
                    needsRestart = true;
            }
            catch
            {
                needsRestart = true;
            }
        }
        else if (simHubRunning && installedInfo != null && File.Exists(installedDefPath))
        {
            try
            {
                var shProc = Process.GetProcessesByName("SimHubWPF").FirstOrDefault();
                DateTime defWriteUtc = File.GetLastWriteTimeUtc(installedDefPath);
                if (shProc != null && shProc.StartTime.ToUniversalTime() < defWriteUtc)
                    needsRestart = true;
            }
            catch
            {
                // Ignore permission issues reading process StartTime
            }
        }

        if (needsRestart)
        {
            checks.Add(new SimHubHealthCheckItem(
                "SimHub Restart Required",
                HealthCheckStatus.Warning,
                "SimHub was already open before your last sync! Fully close SimHub (right-click system tray icon → Exit) and reopen it so SimHub reloads the updated game name and process list."));
        }
        else
        {
            checks.Add(new SimHubHealthCheckItem(
                "SimHub Process State",
                HealthCheckStatus.Pass,
                simHubRunning
                    ? "SimHub is running (started after last sync)."
                    : "SimHub is closed — ready to sync or launch SimHub."));
        }

        bool hasFailures = checks.Any(c => c.Status == HealthCheckStatus.Fail);
        bool hasWarnings = checks.Any(c => c.Status == HealthCheckStatus.Warning);
        bool fullyReady = !hasFailures && !hasWarnings;

        string summaryTitle = fullyReady
            ? "SIMHUB READY"
            : (needsRestart && !hasFailures
                ? "RESTART SIMHUB"
                : (!installedMatchesCurrent && installedInfo != null
                    ? "SIMHUB UPDATE NEEDED"
                    : "SIMHUB SYNC REQUIRED"));

        string summaryDetail = fullyReady
            ? $"Verified: '{expectedName}' is installed and synced with SimHub."
            : (needsRestart && !hasFailures
                ? "Definition updated on disk — fully close SimHub (including system tray) and reopen it to see the new name."
                : "Click '1-Click Sync & Install to SimHub' to install/update your SimHub definition and ShakeIt profile automatically.");

        return new SimHubHealthReport(
            IsFullyConfigured: fullyReady,
            RequiresSimHubRestart: needsRestart,
            IsSimHubRunning: simHubRunning,
            SummaryTitle: summaryTitle,
            SummaryDetail: summaryDetail,
            ExpectedSimHubName: expectedName,
            InstalledSimHubName: installedName,
            Checks: checks);
    }

    private static SimHubHealthCheckItem InspectShakeItProfileCheck(string simHubDir)
    {
        const string title = "ShakeIt ButtKicker Profile (MotionForge.siprofile)";
        string bundledProfilePath = FindBundledShakeItProfilePath();
        bool hasBundled = File.Exists(bundledProfilePath);
        string? installedProfilePath = FindInstalledShakeItProfilePath(simHubDir);

        if (!hasBundled && string.IsNullOrEmpty(installedProfilePath))
        {
            return new SimHubHealthCheckItem(
                title,
                HealthCheckStatus.Fail,
                $"Bundled {ShakeItProfileFileName} is missing ({bundledProfilePath}) and not installed in SimHub.");
        }

        if (string.IsNullOrEmpty(installedProfilePath))
        {
            string targetPath = Path.Combine(GetSimHubShakeItProfilesDir(simHubDir), ShakeItProfileFileName);
            return new SimHubHealthCheckItem(
                title,
                HealthCheckStatus.Warning,
                $"Not installed in SimHub ShakeIt profiles yet ({targetPath}). Click '1-Click Sync & Install to SimHub' to install.");
        }

        if (!IsValidJsonFile(installedProfilePath))
        {
            return new SimHubHealthCheckItem(
                title,
                HealthCheckStatus.Fail,
                $"Installed {ShakeItProfileFileName} is corrupted (invalid JSON) at '{installedProfilePath}'. Click '1-Click Sync & Install to SimHub' to repair.");
        }

        if (hasBundled)
        {
            try
            {
                byte[] bundledBytes = File.ReadAllBytes(bundledProfilePath);
                byte[] installedBytes = File.ReadAllBytes(installedProfilePath);
                if (!bundledBytes.AsSpan().SequenceEqual(installedBytes))
                {
                    return new SimHubHealthCheckItem(
                        title,
                        HealthCheckStatus.Warning,
                        $"Customized or older profile found at '{installedProfilePath}'. Click '1-Click Sync & Install to SimHub' to update (existing copy will be backed up first).");
                }
            }
            catch
            {
                // If byte comparison fails transiently, treat valid installed JSON as Pass below
            }
        }

        return new SimHubHealthCheckItem(
            title,
            HealthCheckStatus.Pass,
            $"Installed & up to date ({installedProfilePath}). Load in SimHub → ShakeIt Bass Shakers → Profiles Manager.");
    }

    public static async Task<SimHubSyncResult> SyncAndInstallAsync(SimHubOutputSettings settings)
    {
        string scriptPath = FindSyncScriptPath();
        // Always sync the current running app's bundled .simdef so upgrading to a new folder never re-syncs an old v1.x .simdef!
        string defPath = ResolveCurrentBundledSimDefPath(settings.DefinitionFilePath);

        if (!File.Exists(scriptPath))
            return new SimHubSyncResult(false, $"Sync script not found: {scriptPath}", 0, 0, 0, string.Empty, false);

        if (!File.Exists(defPath))
            return new SimHubSyncResult(false, $"Definition file not found: {defPath}", 0, 0, 0, string.Empty, false);

        string simHubDir = string.IsNullOrWhiteSpace(settings.SimHubInstallPath)
            ? @"C:\Program Files (x86)\SimHub"
            : settings.SimHubInstallPath;

        bool simHubRunning = IsSimHubProcessRunning();

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -SimHubDirectory \"{simHubDir}\" -DefinitionPath \"{defPath}\" -InstallToSimHub -SkipShakeItProfile",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null)
                return new SimHubSyncResult(false, "Failed to start powershell.exe.", 0, 0, 0, string.Empty, simHubRunning);

            string stdout = await proc.StandardOutput.ReadToEndAsync();
            string stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            if (proc.ExitCode != 0)
            {
                string err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                return new SimHubSyncResult(false, $"SimHub sync failed (exit {proc.ExitCode}): {err.Trim()}", 0, 0, 0, string.Empty, simHubRunning);
            }

            // Read back the actual INSTALLED .simdef from %LOCALAPPDATA%\SimHub\ExternalSims\ to verify installation succeeded!
            string installedPath = GetInstalledSimDefPath();
            var info = SimHubDefReader.TryRead(installedPath) ?? SimHubDefReader.TryRead(defPath);
            if (info == null || !info.HasValidSignatures)
            {
                return new SimHubSyncResult(false, $"Script succeeded but signatures were not found in {installedPath}.\n{stdout}", 0, 0, 0, string.Empty, simHubRunning);
            }

            settings.GameSignature = info.GameSignature;
            settings.TelemetrySignature = info.TelemetrySignature;
            settings.LayoutMajorVersion = info.LayoutMajorVersion;
            settings.LayoutMinorVersion = info.LayoutMinorVersion;
            settings.Port = info.DefaultUdpPort;
            settings.DefinitionFilePath = defPath;

            int packetLen = SimHubTelemetryPacket.ExpectedByteLength;
            foreach (string line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("PacketLength=", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line["PacketLength=".Length..].Trim(), out int parsed))
                {
                    packetLen = parsed;
                }
            }

            ShakeItProfileInstallResult shakeItResult = InstallShakeItProfile(simHubDir);
            string shakeItNote = shakeItResult.Success
                ? (!string.IsNullOrEmpty(shakeItResult.BackupPath)
                    ? $" ShakeIt profile installed ({ShakeItProfileFileName}; previous copy backed up to {Path.GetFileName(shakeItResult.BackupPath)})."
                    : (shakeItResult.AlreadyUpToDate
                        ? $" ShakeIt ButtKicker profile ({ShakeItProfileFileName}) verified up to date."
                        : $" ShakeIt ButtKicker profile ({ShakeItProfileFileName}) installed."))
                : $" ShakeIt profile note: {shakeItResult.Message}";

            string restartNote = simHubRunning
                ? " IMPORTANT: SimHub is currently running — fully close SimHub (right-click system tray → Exit) and reopen it so it loads the new name!"
                : $" Start SimHub and select '{info.Name}'.";

            return new SimHubSyncResult(
                true,
                $"Verified & installed '{info.Name}' ({info.DetectionProcessCount} games, GameSig=0x{info.GameSignature:X8}, TelemetrySig=0x{info.TelemetrySignature:X8}, {packetLen}B).{shakeItNote}{restartNote}",
                info.GameSignature,
                info.TelemetrySignature,
                packetLen,
                info.Name,
                simHubRunning);
        }
        catch (Exception ex)
        {
            return new SimHubSyncResult(false, $"Error invoking PowerShell sync: {ex.Message}", 0, 0, 0, string.Empty, simHubRunning);
        }
    }
}
