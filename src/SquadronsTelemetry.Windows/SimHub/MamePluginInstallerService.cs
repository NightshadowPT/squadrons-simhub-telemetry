using System.Diagnostics;
using System.Text;

namespace SquadronsTelemetry.Windows.SimHub;

public sealed record HookInstallResult(bool Success, string Message);

/// <summary>
/// 1-Click installer for the stock-MAME Lua telemetry plugin (hooks/mame/simhub_bridge/)
/// and helper to locate shipped Ace Combat 7/8 & Wing Commander hook scripts.
/// </summary>
public static class MamePluginInstallerService
{
    private const string PluginName = "simhub_bridge";
    private const string GamesSubdirectory = "games";
    private const string PluginIniEnabledLine = "simhub_bridge             1";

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

            string adapterSummary = installedAdapterCount == 1
                ? "1 game adapter"
                : $"{installedAdapterCount} game adapters";
            string staleCleanupNote = removedStaleCount > 0
                ? $"Removed {removedStaleCount} stale game adapter{(removedStaleCount == 1 ? "" : "s")}.\n\n"
                : string.Empty;

            return new HookInstallResult(
                true,
                $"Installed MAME plugin + {adapterSummary} to:\n{dstDir}\n\n" +
                staleCleanupNote +
                $"Automatically enabled '{PluginName} 1' in:\n{pluginIniPath}\n\n" +
                $"You can now launch MAME normally (e.g. mame.exe outrun) or explicitly with:\n" +
                $"  mame.exe -plugin {PluginName} outrun\n" +
                $"(Select MameTcpHook in Motion Forge to receive live telemetry!)");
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

    public static void OpenHooksFolderInExplorer()
    {
        string dir = FindHooksRoot();
        if (Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
    }
}
