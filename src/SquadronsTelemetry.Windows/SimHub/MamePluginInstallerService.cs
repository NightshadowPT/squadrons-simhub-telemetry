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
    private const string PluginIniEnabledLine = "simhub_bridge             1";

    public static string FindHooksRoot()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "hooks"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "hooks"))
        ];
        return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
    }

    public static HookInstallResult InstallMamePlugin(string mameFolder)
    {
        if (string.IsNullOrWhiteSpace(mameFolder) || !Directory.Exists(mameFolder))
            return new HookInstallResult(false, $"MAME folder not found: '{mameFolder}'. Point to the folder containing mame.exe.");

        string hooksRoot = FindHooksRoot();
        string srcPluginDir = Path.Combine(hooksRoot, "mame", PluginName);
        string srcInit = Path.Combine(srcPluginDir, "init.lua");
        string srcManifest = Path.Combine(srcPluginDir, "plugin.json");

        if (!File.Exists(srcInit) || !File.Exists(srcManifest))
            return new HookInstallResult(false, $"Shipped MAME plugin files missing in: {srcPluginDir}");

        try
        {
            string dstDir = Path.Combine(mameFolder, "plugins", PluginName);
            Directory.CreateDirectory(dstDir);
            File.Copy(srcInit, Path.Combine(dstDir, "init.lua"), overwrite: true);
            File.Copy(srcManifest, Path.Combine(dstDir, "plugin.json"), overwrite: true);

            string pluginIniPath = EnsurePluginEnabledInIni(mameFolder);

            return new HookInstallResult(
                true,
                $"Installed MAME plugin to:\n{dstDir}\n\n" +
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
