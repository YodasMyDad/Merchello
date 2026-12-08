namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Count and inventory of legacy unencrypted secret payloads awaiting Data Protection encryption.
/// </summary>
public class UpgradePlaintextSecretsSummaryDto
{
    public bool DataProtectionAvailable { get; set; }
    public int TotalPlaintextCount { get; set; }
    public int ProviderConfigCount { get; set; }
    public int WebhookSubscriptionCount { get; set; }
    public int SupplierProfileCount { get; set; }
    public int SigningKeyCount { get; set; }
    public List<string> ProviderNames { get; set; } = [];
    public List<string> WebhookNames { get; set; } = [];
    public List<string> SupplierNames { get; set; } = [];
}
