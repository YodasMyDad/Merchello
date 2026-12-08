namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Full site-specific v1-to-v2 upgrade audit report powering the interactive Backoffice Upgrade Assistant.
/// </summary>
public class UpgradeAuditReportDto
{
    public UpgradeStatusDto Status { get; set; } = new();
    public DateTime AuditedAtUtc { get; set; } = DateTime.UtcNow;
    public string UmbracoVersion { get; set; } = string.Empty;
    public string MerchelloVersion { get; set; } = string.Empty;
    public string EnvironmentName { get; set; } = string.Empty;
    public string StoreMode { get; set; } = "advanced";
    public int WarehouseCount { get; set; }
    public int SupplierCount { get; set; }
    public int ProductCount { get; set; }
    public bool HasDigitalProducts { get; set; }
    public bool CanManageUserGroups { get; set; }
    public List<UpgradeUserGroupDto> UserGroups { get; set; } = [];
    public UpgradeSettingsMigrationSummaryDto SettingsMigration { get; set; } = new();
    public UpgradePlaintextSecretsSummaryDto PlaintextSecrets { get; set; } = new();
    public UpgradeLegacyUnpaidInvoicesSummaryDto LegacyUnpaidInvoices { get; set; } = new();
    public UpgradeProviderFixSummaryDto ProviderFixes { get; set; } = new();
    public List<UpgradeCheckItemDto> Checks { get; set; } = [];
}
