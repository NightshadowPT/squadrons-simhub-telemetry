using System.Text.Json;

namespace SquadronsTelemetry.Core.Protocol;

public sealed record SimHubDefinitionInfo
{
    public string Name { get; init; } = string.Empty;
    public string UniqueId { get; init; } = string.Empty;
    public int DefaultUdpPort { get; init; } = 20780;
    public uint GameSignature { get; init; }
    public uint TelemetrySignature { get; init; }
    public ushort LayoutMajorVersion { get; init; } = 1;
    public ushort LayoutMinorVersion { get; init; } = 0;
    public int FieldCount { get; init; }
    public int DetectionProcessCount { get; init; }
    public string IconPath { get; init; } = string.Empty;
    public bool HasValidSignatures => GameSignature != 0 && TelemetrySignature != 0;
}

/// <summary>
/// Parses a SimHub External Sim Integration .simdef file at runtime to synchronize
/// GameSignature, TelemetrySignature, DefaultUDPPort, game name, process list, and layout versions.
/// </summary>
public static class SimHubDefReader
{
    public static SimHubDefinitionInfo? TryRead(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;

            string name = root.TryGetProperty("Name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            string uniqueId = root.TryGetProperty("UniqueId", out var u) ? u.GetString() ?? string.Empty : string.Empty;
            int port = root.TryGetProperty("DefaultUDPPort", out var p) ? p.GetInt32() : 20780;
            uint gameSig = root.TryGetProperty("GameSignature", out var gs) ? gs.GetUInt32() : 0;
            uint telSig = root.TryGetProperty("TelemetrySignature", out var ts) ? ts.GetUInt32() : 0;
            string iconPath = root.TryGetProperty("IconPath", out var ip) ? ip.GetString() ?? string.Empty : string.Empty;

            int procCount = 0;
            if (root.TryGetProperty("DetectionProcesses", out var dp) && dp.ValueKind == JsonValueKind.Array)
                procCount = dp.GetArrayLength();

            ushort major = 1;
            ushort minor = 0;
            int fieldCount = 0;

            if (root.TryGetProperty("TelemetryDefinition", out var td))
            {
                if (td.TryGetProperty("LayoutMajorVersion", out var maj)) major = (ushort)maj.GetInt32();
                if (td.TryGetProperty("LayoutMinorVersion", out var min)) minor = (ushort)min.GetInt32();
                if (td.TryGetProperty("Fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
                    fieldCount = fields.GetArrayLength();
            }

            return new SimHubDefinitionInfo
            {
                Name = name,
                UniqueId = uniqueId,
                DefaultUdpPort = port,
                GameSignature = gameSig,
                TelemetrySignature = telSig,
                LayoutMajorVersion = major,
                LayoutMinorVersion = minor,
                FieldCount = fieldCount,
                DetectionProcessCount = procCount,
                IconPath = iconPath
            };
        }
        catch
        {
            return null;
        }
    }
}
