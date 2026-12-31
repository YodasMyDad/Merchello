namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Lightweight upgrade status payload returned for dashboard and banner gating.
/// </summary>
public class UpgradeStatusDto
{
    public bool IsV1UpgradeDetected { get; set; }
    public bool IsFreshV2Install { get; set; }
    public string? SourceVersionLabel { get; set; }
    public string TargetVersionLabel { get; set; } = string.Empty;
    public DateTime? DetectedUtc { get; set; }
    public bool UpgradeCompleted { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public bool UpgradeDismissed { get; set; }
    public bool LegacyUnpaidInvoiceExpirationPaused { get; set; }

    /// <summary>
    /// True when the upgrade flags cannot be read from the database. Automatic expiration of unpaid invoices is then paused
    /// as a precaution, whether or not this site was upgraded from v1.
    /// </summary>
    public bool IsUpgradeStateUnreadable { get; set; }
    public int BlockerCount { get; set; }
    public int WarningCount { get; set; }
    public int AutoFixableCount { get; set; }
    public int PassedCount { get; set; }
    public int TotalChecks { get; set; }
    public bool ShouldShowUpgradeWizard { get; set; }
    public bool ShouldShowUpgradeBanner { get; set; }
}
