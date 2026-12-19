using System.Diagnostics;

namespace SquadronsTelemetry.Windows.SimHub;

public sealed record HookInstallResult(bool Success, string Message);

/// <summary>
/// 1-Click installer for the stock-MAME Lua telemetry plugin (hooks/mame/simhub_bridge/)
/// and helper to locate shipped Ace Combat 7/8 & Wing Commander hook scripts.
/// </summary>
public static class MamePluginInstallerService
{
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
        string srcPluginDir = Path.Combine(hooksRoot, "mame", "simhub_bridge");
        string srcInit = Path.Combine(srcPluginDir, "init.lua");
        string srcManifest = Path.Combine(srcPluginDir, "plugin.json");

        if (!File.Exists(srcInit) || !File.Exists(srcManifest))
            return new HookInstallResult(false, $"Shipped MAME plugin files missing in: {srcPluginDir}");

        try
        {
            string dstDir = Path.Combine(mameFolder, "plugins", "simhub_bridge");
            Directory.CreateDirectory(dstDir);
            File.Copy(srcInit, Path.Combine(dstDir, "init.lua"), overwrite: true);
            File.Copy(srcManifest, Path.Combine(dstDir, "plugin.json"), overwrite: true);

            return new HookInstallResult(
                true,
                $"Installed MAME plugin to:\n{dstDir}\n\nLaunch MAME with:\n  mame.exe -plugin simhub_bridge outrun\n(Or enable 'simhub_bridge' in MAME's Plugins menu and select MameTcpHook in this app!)");
        }
        catch (Exception ex)
        {
            return new HookInstallResult(false, $"Failed to copy MAME plugin: {ex.Message}");
        }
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
