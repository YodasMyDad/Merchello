namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Result of a single upgrade readiness check.
/// </summary>
public class UpgradeCheckItemDto
{
    public string Key { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// "blocker" | "warning" | "info" | "passed"
    /// </summary>
    public string Severity { get; set; } = "passed";

    /// <summary>
    /// "action_required" | "manual_review" | "passed"
    /// </summary>
    public string Status { get; set; } = "passed";

    public bool CanAutoFix { get; set; }
    public string? AutoFixAction { get; set; }
    public int AffectedCount { get; set; }
    public List<UpgradeAffectedItemDto> AffectedItems { get; set; } = [];
    public List<string> GuidanceSteps { get; set; } = [];
    public string? CodeSnippet { get; set; }
    public string? ActionLabel { get; set; }
    public string? ActionTarget { get; set; }
    public string? DocAnchor { get; set; }
}
