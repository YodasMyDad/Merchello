namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Inline actionable provider readiness details surfaced in the Upgrade Assistant.
/// </summary>
public class UpgradeProviderFixSummaryDto
{
    public bool WorldPayMissingWebhookSecret { get; set; }
    public List<string> TestModeMismatchedProviders { get; set; } = [];
    public bool BraintreeNeedsCurrencyMapping { get; set; }
    public List<string> BraintreeObservedCurrencies { get; set; } = [];
    public List<UpgradeSftpSupplierItemDto> SftpSuppliersMissingFingerprint { get; set; } = [];
}
