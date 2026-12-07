namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Result of encrypting legacy plaintext secrets with ASP.NET Core Data Protection.
/// </summary>
public class EncryptLegacySecretsResultDto
{
    public int ProviderConfigsEncrypted { get; set; }
    public int WebhookSubscriptionsEncrypted { get; set; }
    public int SupplierProfilesEncrypted { get; set; }
    public int SigningKeysEncrypted { get; set; }
    public int TotalEncrypted { get; set; }
    public List<string> Warnings { get; set; } = [];
}
