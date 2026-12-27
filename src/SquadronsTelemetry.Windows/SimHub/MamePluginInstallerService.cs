using System.Diagnostics;
using System.Text;

namespace SquadronsTelemetry.Windows.SimHub;

public sealed record HookInstallResult(bool Success, string Message);

public sealed record MameConfigurationReport(
    bool IsFullyConfigured,
    string SummaryTitle,
    string SummaryDetail,
    string InstalledPluginVersion,
    string BundledPluginVersion,
    int InstalledAdapterCount,
    int BundledAdapterCount,
    IReadOnlyList<SimHubHealthCheckItem> Checks);

/// <summary>
/// 1-Click installer &amp; automated verifier for the stock-MAME Lua telemetry plugin (hooks/mame/simhub_bridge/)
/// and helper to locate shipped Ace Combat 7/8 &amp; Wing Commander hook scripts.
/// </summary>
public static class MamePluginInstallerService
{
    private const string PluginName = "simhub_bridge";
    private const string GamesSubdirectory = "games";
    private const string PluginIniEnabledLine = "simhub_bridge             1";
    private const string MameIniPluginsEnabledLine = "plugins                   1";

    public static string FindHooksRoot()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "hooks"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "hooks")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "hooks"))
        ];
        return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
    }

    /// <summary>
    /// Returns the number of bundled MAME per-game Lua adapter modules (<c>games/*.lua</c>)
    /// found under the default hooks root.
    /// </summary>
    public static int CountBundledAdapters() => CountBundledAdapters(FindHooksRoot());

    /// <summary>
    /// Returns the number of bundled MAME per-game Lua adapter modules (<c>games/*.lua</c>)
    /// found under <paramref name="hooksRoot"/>.
    /// </summary>
    public static int CountBundledAdapters(string hooksRoot)
    {
        if (string.IsNullOrWhiteSpace(hooksRoot))
            return 0;

        string gamesDir = Path.Combine(hooksRoot, "mame", PluginName, GamesSubdirectory);
        return CountAdaptersInDirectory(gamesDir);
    }

    /// <summary>
    /// Returns the sorted list of bundled MAME per-game Lua adapter module names (without the <c>.lua</c> extension)
    /// found under the default hooks root.
    /// </summary>
    public static IReadOnlyList<string> GetBundledAdapterNames() => GetBundledAdapterNames(FindHooksRoot());

    /// <summary>
    /// Returns the sorted list of bundled MAME per-game Lua adapter module names (without the <c>.lua</c> extension)
    /// found under <paramref name="hooksRoot"/>.
    /// </summary>
    public static IReadOnlyList<string> GetBundledAdapterNames(string hooksRoot)
    {
        if (string.IsNullOrWhiteSpace(hooksRoot))
            return Array.Empty<string>();

        string gamesDir = Path.Combine(hooksRoot, "mame", PluginName, GamesSubdirectory);
        if (!Directory.Exists(gamesDir))
            return Array.Empty<string>();

        return Directory.EnumerateFiles(gamesDir, "*.lua", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static MameConfigurationReport InspectMameInstallation(string mameFolder) =>
        InspectMameInstallation(mameFolder, FindHooksRoot());

    public static MameConfigurationReport InspectMameInstallation(string mameFolder, string hooksRoot)
    {
        var checks = new List<SimHubHealthCheckItem>();
        string resolvedHooksRoot = string.IsNullOrWhiteSpace(hooksRoot) ? FindHooksRoot() : hooksRoot;
        string srcPluginDir = Path.Combine(resolvedHooksRoot, "mame", PluginName);
        string bundledVersion = ReadPluginManifestVersion(Path.Combine(srcPluginDir, "plugin.json"));
        int bundledAdapters = CountAdaptersInDirectory(Path.Combine(srcPluginDir, GamesSubdirectory));

        bool folderExists = !string.IsNullOrWhiteSpace(mameFolder) && Directory.Exists(mameFolder);
        bool hasMameExe = folderExists &&
            (File.Exists(Path.Combine(mameFolder, "mame.exe")) ||
             File.Exists(Path.Combine(mameFolder, "mame64.exe")) ||
             File.Exists(Path.Combine(mameFolder, "mame")));

        if (!folderExists)
        {
            checks.Add(new SimHubHealthCheckItem(
                "MAME Folder",
                HealthCheckStatus.Fail,
                string.IsNullOrWhiteSpace(mameFolder)
                    ? "No MAME directory selected yet — click 'Browse...' to point to your MAME folder."
                    : $"Folder not found: {mameFolder}"));
            return new MameConfigurationReport(
                false,
                "MAME Not Configured",
                "Point to your MAME directory (containing mame.exe) and click '1-Click Configure MAME'.",
                "Not installed",
                bundledVersion,
                0,
                bundledAdapters,
                checks);
        }

        checks.Add(new SimHubHealthCheckItem(
            "MAME Folder",
            hasMameExe ? HealthCheckStatus.Pass : HealthCheckStatus.Warning,
            hasMameExe
                ? $"Found MAME executable in {mameFolder}"
                : $"Folder exists ({mameFolder}), but mame.exe was not detected in the root folder."));

        string dstDir = Path.Combine(mameFolder, "plugins", PluginName);
        string dstInit = Path.Combine(dstDir, "init.lua");
        string dstManifest = Path.Combine(dstDir, "plugin.json");
        bool hasPluginFiles = File.Exists(dstInit) && File.Exists(dstManifest);
        string installedVersion = hasPluginFiles ? ReadPluginManifestVersion(dstManifest) : "Not installed";
        bool versionMatches = hasPluginFiles &&
                              (string.IsNullOrEmpty(bundledVersion) ||
                               string.Equals(installedVersion, bundledVersion, StringComparison.OrdinalIgnoreCase));

        checks.Add(new SimHubHealthCheckItem(
            "Lua Bridge Plugin (simhub_bridge)",
            !hasPluginFiles ? HealthCheckStatus.Fail : (versionMatches ? HealthCheckStatus.Pass : HealthCheckStatus.Warning),
            !hasPluginFiles
                ? "Not installed — click '1-Click Configure MAME' to install init.lua and plugin.json."
                : (versionMatches
                    ? $"Installed v{installedVersion} in plugins\\{PluginName}"
                    : $"Installed v{installedVersion}, newer bundled v{bundledVersion} available — click '1-Click Configure MAME' to update.")));

        int installedAdapters = CountAdaptersInDirectory(Path.Combine(dstDir, GamesSubdirectory));
        bool adaptersOk = installedAdapters > 0 && (bundledAdapters == 0 || installedAdapters >= bundledAdapters);
        checks.Add(new SimHubHealthCheckItem(
            "MAME Game Adapters (games/*.lua)",
            installedAdapters == 0 ? HealthCheckStatus.Fail : (adaptersOk ? HealthCheckStatus.Pass : HealthCheckStatus.Warning),
            installedAdapters == 0
                ? "No game adapters installed yet."
                : $"{installedAdapters} of {bundledAdapters} modular games/*.lua adapters installed (OutRun, Chase HQ, After Burner, Galaxy Force, etc.)."));

        bool pluginIniEnabled = IsIniFlagEnabled(Path.Combine(mameFolder, "plugin.ini"), PluginName);
        bool mameIniDisabled = IsMamePluginsExplicitlyDisabled(mameFolder);
        checks.Add(new SimHubHealthCheckItem(
            "MAME Auto-Load (plugin.ini & mame.ini)",
            pluginIniEnabled && !mameIniDisabled ? HealthCheckStatus.Pass : HealthCheckStatus.Warning,
            !pluginIniEnabled
                ? "plugin.ini does not enable 'simhub_bridge 1' yet — click '1-Click Configure MAME'."
                : (mameIniDisabled
                    ? "mame.ini has 'plugins 0' — click '1-Click Configure MAME' to enable 'plugins 1' automatically."
                    : "plugin.ini enables 'simhub_bridge 1' and MAME plugin loading is active.")));

        bool allPass = checks.All(c => c.Status == HealthCheckStatus.Pass);
        bool hasFail = checks.Any(c => c.Status == HealthCheckStatus.Fail);

        string title = allPass
            ? $"MAME Ready (Plugin v{installedVersion})"
            : (hasFail ? "MAME Setup Needed" : "MAME Update Recommended");
        string detail = allPass
            ? $"All {installedAdapters} Lua game adapters installed and enabled in plugin.ini. Launch MAME normally or with '-plugin simhub_bridge <rom>'."
            : "Click '1-Click Configure MAME' to install all Lua scripts, update game adapters, and enable simhub_bridge automatically.";

        return new MameConfigurationReport(
            allPass,
            title,
            detail,
            installedVersion,
            bundledVersion,
            installedAdapters,
            bundledAdapters,
            checks);
    }

    public static HookInstallResult InstallMamePlugin(string mameFolder) =>
        InstallMamePlugin(mameFolder, FindHooksRoot());

    public static HookInstallResult InstallMamePlugin(string mameFolder, string hooksRoot)
    {
        if (string.IsNullOrWhiteSpace(mameFolder) || !Directory.Exists(mameFolder))
            return new HookInstallResult(false, $"MAME folder not found: '{mameFolder}'. Point to the folder containing mame.exe.");

        string resolvedHooksRoot = string.IsNullOrWhiteSpace(hooksRoot) ? FindHooksRoot() : hooksRoot;
        string srcPluginDir = Path.Combine(resolvedHooksRoot, "mame", PluginName);
        string srcInit = Path.Combine(srcPluginDir, "init.lua");
        string srcManifest = Path.Combine(srcPluginDir, "plugin.json");

        if (!File.Exists(srcInit) || !File.Exists(srcManifest))
            return new HookInstallResult(false, $"Shipped MAME plugin files missing in: {srcPluginDir}");

        try
        {
            string dstDir = Path.Combine(mameFolder, "plugins", PluginName);
            CopyDirectoryRecursive(srcPluginDir, dstDir);

            string srcGamesDir = Path.Combine(srcPluginDir, GamesSubdirectory);
            string dstGamesDir = Path.Combine(dstDir, GamesSubdirectory);
            int removedStaleCount = RemoveStaleGameAdapters(srcGamesDir, dstGamesDir);
            int installedAdapterCount = CountAdaptersInDirectory(dstGamesDir);

            string pluginIniPath = EnsurePluginEnabledInIni(mameFolder);
            string? mameIniPath = EnsurePluginsEnabledInMameIni(mameFolder);

            string adapterSummary = installedAdapterCount == 1
                ? "1 game adapter"
                : $"{installedAdapterCount} game adapters";
            string staleCleanupNote = removedStaleCount > 0
                ? $"Removed {removedStaleCount} stale game adapter{(removedStaleCount == 1 ? "" : "s")}.\n"
                : string.Empty;
            string mameIniNote = !string.IsNullOrWhiteSpace(mameIniPath)
                ? $"Enabled 'plugins 1' in: {mameIniPath}\n"
                : string.Empty;

            return new HookInstallResult(
                true,
                $"Configured MAME successfully! Installed simhub_bridge + {adapterSummary} to:\n{dstDir}\n" +
                staleCleanupNote +
                $"Enabled '{PluginName} 1' in: {pluginIniPath}\n" +
                mameIniNote +
                $"Launch any ROM normally (e.g. mame.exe outrun) or with: mame.exe -plugin {PluginName} outrun");
        }
        catch (Exception ex)
        {
            return new HookInstallResult(false, $"Failed to install MAME plugin: {ex.Message}");
        }
    }

    /// <summary>
    /// Recursively copies all files and subdirectories from <paramref name="sourceDir"/> into
    /// <paramref name="destinationDir"/>, creating directories as needed and overwriting existing files.
    /// </summary>
    public static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir))
            throw new DirectoryNotFoundException($"Source directory not found: '{sourceDir}'.");
        if (string.IsNullOrWhiteSpace(destinationDir))
            throw new ArgumentException("Destination directory cannot be empty.", nameof(destinationDir));

        string fullSource = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDir));
        string fullDest = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDir));
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        string sourcePrefix = Path.EndsInDirectorySeparator(fullSource)
            ? fullSource
            : fullSource + Path.DirectorySeparatorChar;

        if (fullDest.Equals(fullSource, comparison) || fullDest.StartsWith(sourcePrefix, comparison))
        {
            throw new InvalidOperationException(
                $"Destination directory '{fullDest}' cannot be the same as or inside source directory '{fullSource}'.");
        }

        CopyDirectoryRecursiveCore(fullSource, fullDest);
    }

    /// <summary>
    /// Removes any stale <c>*.lua</c> files inside <paramref name="dstGamesDir"/> that are no longer
    /// present in <paramref name="srcGamesDir"/>, without touching files outside <paramref name="dstGamesDir"/>.
    /// </summary>
    public static int RemoveStaleGameAdapters(string srcGamesDir, string dstGamesDir)
    {
        if (string.IsNullOrWhiteSpace(dstGamesDir) || !Directory.Exists(dstGamesDir))
            return 0;

        StringComparer pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var expectedRelativePaths = new HashSet<string>(pathComparer);
        if (!string.IsNullOrWhiteSpace(srcGamesDir) && Directory.Exists(srcGamesDir))
        {
            foreach (string srcFile in Directory.EnumerateFiles(srcGamesDir, "*.lua", SearchOption.AllDirectories))
            {
                expectedRelativePaths.Add(Path.GetRelativePath(srcGamesDir, srcFile));
            }
        }

        string fullDstGamesRoot = Path.GetFullPath(dstGamesDir);
        string dstRootPrefix = Path.EndsInDirectorySeparator(fullDstGamesRoot)
            ? fullDstGamesRoot
            : fullDstGamesRoot + Path.DirectorySeparatorChar;

        int removedCount = 0;
        foreach (string dstFile in Directory.EnumerateFiles(fullDstGamesRoot, "*.lua", SearchOption.AllDirectories))
        {
            string fullDstFile = Path.GetFullPath(dstFile);
            if (!fullDstFile.StartsWith(dstRootPrefix, pathComparison))
                continue;

            string relativePath = Path.GetRelativePath(fullDstGamesRoot, fullDstFile);
            if (!expectedRelativePaths.Contains(relativePath))
            {
                File.Delete(fullDstFile);
                removedCount++;
            }
        }

        return removedCount;
    }

    private static void CopyDirectoryRecursiveCore(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);

        foreach (string srcFile in Directory.EnumerateFiles(sourceDir))
        {
            string fileName = Path.GetFileName(srcFile);
            File.Copy(srcFile, Path.Combine(destinationDir, fileName), overwrite: true);
        }

        foreach (string srcSubDir in Directory.EnumerateDirectories(sourceDir))
        {
            string dirName = Path.GetFileName(srcSubDir);
            CopyDirectoryRecursiveCore(srcSubDir, Path.Combine(destinationDir, dirName));
        }
    }

    private static int CountAdaptersInDirectory(string gamesDir)
    {
        if (string.IsNullOrWhiteSpace(gamesDir) || !Directory.Exists(gamesDir))
            return 0;

        return Directory.EnumerateFiles(gamesDir, "*.lua", SearchOption.AllDirectories).Count();
    }

    /// <summary>
    /// Creates or updates &lt;mameFolder&gt;\plugin.ini so that 'simhub_bridge 1' is enabled
    /// without disturbing any other plugin entries or comments.
    /// </summary>
    public static string EnsurePluginEnabledInIni(string mameFolder)
    {
        string pluginIniPath = Path.Combine(mameFolder, "plugin.ini");
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        if (!File.Exists(pluginIniPath))
        {
            string initialContent =
                "#\n" +
                "# PLUGINS OPTIONS\n" +
                "#\n" +
                PluginIniEnabledLine + "\n";
            File.WriteAllText(pluginIniPath, initialContent.Replace("\n", Environment.NewLine), utf8NoBom);
            return pluginIniPath;
        }

        string raw = File.ReadAllText(pluginIniPath);
        string lineEnding = raw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] lines = raw.Replace("\r\n", "\n").Split('\n');

        // Trim a single trailing empty element created by a trailing newline
        int lineCount = lines.Length;
        if (lineCount > 0 && lines[lineCount - 1].Length == 0)
            lineCount--;

        var output = new List<string>(lineCount + 1);
        bool updated = false;

        for (int i = 0; i < lineCount; i++)
        {
            string line = lines[i];
            string trimmed = line.TrimStart();

            if (trimmed.Length > 0 && trimmed[0] != '#' && trimmed[0] != ';')
            {
                int splitIdx = 0;
                while (splitIdx < trimmed.Length && !char.IsWhiteSpace(trimmed[splitIdx]))
                    splitIdx++;

                string key = trimmed[..splitIdx];
                if (key.Equals(PluginName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!updated)
                    {
                        output.Add(PluginIniEnabledLine);
                        updated = true;
                    }
                    continue;
                }
            }

            output.Add(line);
        }

        if (!updated)
        {
            output.Add(PluginIniEnabledLine);
        }

        string finalContent = string.Join(lineEnding, output) + lineEnding;
        File.WriteAllText(pluginIniPath, finalContent, utf8NoBom);
        return pluginIniPath;
    }

    /// <summary>
    /// If <c>mame.ini</c> (or <c>ini\mame.ini</c>) exists in <paramref name="mameFolder"/>, ensures <c>plugins 1</c>
    /// is enabled so stock MAME automatically loads <c>simhub_bridge</c> from <c>plugin.ini</c>.
    /// Returns the path updated, or null if no <c>mame.ini</c> exists yet (MAME defaults to plugins enabled).
    /// </summary>
    public static string? EnsurePluginsEnabledInMameIni(string mameFolder)
    {
        string[] candidates =
        [
            Path.Combine(mameFolder, "mame.ini"),
            Path.Combine(mameFolder, "ini", "mame.ini")
        ];

        string? updatedPath = null;
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        foreach (string iniPath in candidates)
        {
            if (!File.Exists(iniPath))
                continue;

            string raw = File.ReadAllText(iniPath);
            string lineEnding = raw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string[] lines = raw.Replace("\r\n", "\n").Split('\n');
            int lineCount = lines.Length;
            if (lineCount > 0 && lines[lineCount - 1].Length == 0)
                lineCount--;

            var output = new List<string>(lineCount + 1);
            bool found = false;
            bool changed = false;

            for (int i = 0; i < lineCount; i++)
            {
                string line = lines[i];
                string trimmed = line.TrimStart();
                if (trimmed.Length > 0 && trimmed[0] != '#' && trimmed[0] != ';')
                {
                    int splitIdx = 0;
                    while (splitIdx < trimmed.Length && !char.IsWhiteSpace(trimmed[splitIdx]))
                        splitIdx++;

                    string key = trimmed[..splitIdx];
                    if (key.Equals("plugins", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!found)
                        {
                            string rest = trimmed[splitIdx..].Trim();
                            if (!rest.Equals("1", StringComparison.OrdinalIgnoreCase) &&
                                !rest.Equals("true", StringComparison.OrdinalIgnoreCase))
                            {
                                output.Add(MameIniPluginsEnabledLine);
                                changed = true;
                            }
                            else
                            {
                                output.Add(line);
                            }
                            found = true;
                        }
                        continue;
                    }
                }
                output.Add(line);
            }

            if (!found)
            {
                output.Add(MameIniPluginsEnabledLine);
                changed = true;
            }

            if (changed)
            {
                string finalContent = string.Join(lineEnding, output) + lineEnding;
                File.WriteAllText(iniPath, finalContent, utf8NoBom);
                updatedPath ??= iniPath;
            }
        }

        return updatedPath;
    }

    private static string ReadPluginManifestVersion(string manifestPath)
    {
        try
        {
            if (!File.Exists(manifestPath))
                return string.Empty;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (doc.RootElement.TryGetProperty("plugin", out var plugin) &&
                plugin.TryGetProperty("version", out var ver) &&
                ver.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return ver.GetString() ?? string.Empty;
            }
        }
        catch
        {
            // Ignore malformed manifest
        }
        return string.Empty;
    }

    private static bool IsIniFlagEnabled(string iniPath, string keyName)
    {
        try
        {
            if (!File.Exists(iniPath))
                return false;

            foreach (string line in File.ReadLines(iniPath))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] == '#' || trimmed[0] == ';')
                    continue;

                int splitIdx = 0;
                while (splitIdx < trimmed.Length && !char.IsWhiteSpace(trimmed[splitIdx]))
                    splitIdx++;

                string key = trimmed[..splitIdx];
                if (key.Equals(keyName, StringComparison.OrdinalIgnoreCase))
                {
                    string val = trimmed[splitIdx..].Trim();
                    return val.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                           val.Equals("true", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch
        {
            // Ignore read failure
        }
        return false;
    }

    private static bool IsMamePluginsExplicitlyDisabled(string mameFolder)
    {
        string[] candidates =
        [
            Path.Combine(mameFolder, "mame.ini"),
            Path.Combine(mameFolder, "ini", "mame.ini")
        ];

        foreach (string iniPath in candidates)
        {
            try
            {
                if (!File.Exists(iniPath))
                    continue;

                foreach (string line in File.ReadLines(iniPath))
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length == 0 || trimmed[0] == '#' || trimmed[0] == ';')
                        continue;

                    int splitIdx = 0;
                    while (splitIdx < trimmed.Length && !char.IsWhiteSpace(trimmed[splitIdx]))
                        splitIdx++;

                    if (trimmed[..splitIdx].Equals("plugins", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = trimmed[splitIdx..].Trim();
                        if (val.Equals("0", StringComparison.OrdinalIgnoreCase) ||
                            val.Equals("false", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
            catch
            {
                // Ignore read failure
            }
        }
        return false;
    }

    public static void OpenHooksFolderInExplorer()
    {
        string dir = FindHooksRoot();
        if (Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
    }
}
