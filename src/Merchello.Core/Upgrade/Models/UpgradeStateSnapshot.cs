namespace Merchello.Core.Upgrade.Models;

/// <summary>
/// Persisted state snapshot tracking detected v1-to-v2 upgrades and completion flags.
/// </summary>
public sealed record UpgradeStateSnapshot
{
    public bool IsV1UpgradeDetected { get; init; }
    public bool IsFreshV2Install { get; init; }
    public DateTime? DetectedUtc { get; init; }
    public IReadOnlyList<string> SourceMigrations { get; init; } = [];
    public string? SourceVersionLabel { get; init; }
    public bool UpgradeCompleted { get; init; }
    public DateTime? CompletedUtc { get; init; }
    public bool UpgradeDismissed { get; init; }
    public bool LegacyUnpaidInvoicesAcknowledged { get; init; }
}
