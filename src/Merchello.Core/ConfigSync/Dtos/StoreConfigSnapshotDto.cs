namespace Merchello.Core.ConfigSync.Dtos;

/// <summary>
/// Deterministic, zero-PII, zero-secret JSON snapshot of a Merchello store's configuration for Git/CI/CD/uSync/Deploy (P6.1).
/// </summary>
public class StoreConfigSnapshotDto
{
    public string SchemaVersion { get; set; } = "1.0";
    public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
    public string StoreKey { get; set; } = "default";
    public StoreConfigSettingsSnapshotDto StoreSettings { get; set; } = new();
    public List<ConfigSyncTaxGroupDto> TaxGroups { get; set; } = [];
    public List<ConfigSyncMarketDto> Markets { get; set; } = [];
    public List<ConfigSyncCustomOrderStatusDto> CustomOrderStatuses { get; set; } = [];
    public List<ConfigSyncReturnReasonDto> ReturnReasons { get; set; } = [];
    public List<ConfigSyncDocumentTemplateDto> DocumentTemplates { get; set; } = [];
    public List<ConfigSyncEmailTemplateDto> EmailTemplates { get; set; } = [];
    public List<ConfigSyncProviderMetadataDto> ProviderMetadata { get; set; } = [];
}
