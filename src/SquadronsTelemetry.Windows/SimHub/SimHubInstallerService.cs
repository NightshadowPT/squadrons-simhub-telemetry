using System.Diagnostics;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Protocol;

namespace SquadronsTelemetry.Windows.SimHub;

public sealed record SimHubSyncResult(
    bool Success,
    string Message,
    uint GameSignature,
    uint TelemetrySignature,
    int PacketLength);

/// <summary>
/// Integrates with a local SimHub 9.11.5+ installation to compute exact GameSignature & TelemetrySignature
/// using SimHub.Plugins.dll and install the .simdef and .shlink registration files automatically.
/// </summary>
public static class SimHubInstallerService
{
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

    public static async Task<SimHubSyncResult> SyncAndInstallAsync(SimHubOutputSettings settings)
    {
        string scriptPath = FindSyncScriptPath();
        string defPath = string.IsNullOrWhiteSpace(settings.DefinitionFilePath)
            ? FindDefaultSimDefPath()
            : settings.DefinitionFilePath;

        if (!File.Exists(scriptPath))
            return new SimHubSyncResult(false, $"Sync script not found: {scriptPath}", 0, 0, 0);

        if (!File.Exists(defPath))
            return new SimHubSyncResult(false, $"Definition file not found: {defPath}", 0, 0, 0);

        string simHubDir = string.IsNullOrWhiteSpace(settings.SimHubInstallPath)
            ? @"C:\Program Files (x86)\SimHub"
            : settings.SimHubInstallPath;

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -SimHubDirectory \"{simHubDir}\" -DefinitionPath \"{defPath}\" -InstallToSimHub",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null)
                return new SimHubSyncResult(false, "Failed to start powershell.exe.", 0, 0, 0);

            string stdout = await proc.StandardOutput.ReadToEndAsync();
            string stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            if (proc.ExitCode != 0)
            {
                string err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                return new SimHubSyncResult(false, $"SimHub sync failed (exit {proc.ExitCode}): {err.Trim()}", 0, 0, 0);
            }

            var info = SimHubDefReader.TryRead(defPath);
            if (info == null || !info.HasValidSignatures)
            {
                return new SimHubSyncResult(false, $"Script succeeded but signatures were not found in {defPath}.\n{stdout}", 0, 0, 0);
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

            return new SimHubSyncResult(
                true,
                $"Synced & installed to SimHub! GameSig=0x{info.GameSignature:X8}, TelemetrySig=0x{info.TelemetrySignature:X8}, Packet={packetLen}B. Restart SimHub and select 'STAR WARS: Squadrons (Telemetry Bridge)'.",
                info.GameSignature,
                info.TelemetrySignature,
                packetLen);
        }
        catch (Exception ex)
        {
            return new SimHubSyncResult(false, $"Error invoking PowerShell sync: {ex.Message}", 0, 0, 0);
        }
    }
}
