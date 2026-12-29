namespace SquadronsTelemetry.Core.Models;

/// <summary>
/// Payload emitted whenever Motion Forge automatically switches the active game profile
/// (either via running game process detection or via the MAME Lua TCP bridge).
/// </summary>
public sealed record AutoProfileSwitchNotification(
    string ProfileId,
    string ProfileName,
    string SourceSummary,
    bool IsMameDetection,
    string? MameRomName = null,
    bool IsPreview = false)
{
    public string Headline => "Motion Forge has been changed to profile";

    public string BadgeText => IsPreview
        ? "PREVIEW"
        : (IsMameDetection ? "MAME DETECTED" : "AUTO-DETECT");

    public string DetailLine
    {
        get
        {
            string source = string.IsNullOrWhiteSpace(SourceSummary) ? "Telemetry Ready" : SourceSummary.Trim();
            if (IsMameDetection && !string.IsNullOrWhiteSpace(MameRomName))
                return $"MAME ROM: {MameRomName.Trim()}  •  {source}";
            if (IsPreview)
                return $"Bottom-right auto-switch preview  •  {source}";
            return $"Detected running game  •  {source}";
        }
    }

    public string FullMessage => $"{Headline}: {ProfileName}";
}
