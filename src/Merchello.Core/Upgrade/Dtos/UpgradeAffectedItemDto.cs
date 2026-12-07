namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Individual file, record, or resource impacted by a v1-to-v2 breaking change check.
/// </summary>
public class UpgradeAffectedItemDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public string? FilePath { get; set; }
    public int? LineNumber { get; set; }
    public string? MatchedPattern { get; set; }
    public string? EditPath { get; set; }
}
