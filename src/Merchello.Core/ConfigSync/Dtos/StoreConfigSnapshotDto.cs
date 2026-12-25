using System.Text.Json.Serialization;
using Merchello.Core.ConfigSync.Services;

namespace Merchello.Core.ConfigSync.Dtos;

/// <summary>
/// Deterministic, zero-PII, zero-secret JSON snapshot of a Merchello store's configuration for Git/CI/CD/uSync/Deploy (P6.1).
/// </summary>
public class StoreConfigSnapshotDto : IJsonOnDeserializing
{
    public string SchemaVersion { get; set; } = "1.0";
    public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
    public string StoreKey { get; set; } = "default";

    /// <summary>The store settings. A file without them leaves the settings alone: the property is then <c>null</c>.</summary>
    [JsonConverter(typeof(ConfigSyncSectionConverter<StoreConfigSettingsSnapshotDto>))]
    public StoreConfigSettingsSnapshotDto? StoreSettings { get; set; } = new();

    [JsonConverter(typeof(ConfigSyncSectionConverter<List<ConfigSyncTaxGroupDto>>))]
    public List<ConfigSyncTaxGroupDto> TaxGroups { get; set; } = [];

    [JsonConverter(typeof(ConfigSyncSectionConverter<List<ConfigSyncMarketDto>>))]
    public List<ConfigSyncMarketDto> Markets { get; set; } = [];

    [JsonConverter(typeof(ConfigSyncSectionConverter<List<ConfigSyncCustomOrderStatusDto>>))]
    public List<ConfigSyncCustomOrderStatusDto> CustomOrderStatuses { get; set; } = [];

    [JsonConverter(typeof(ConfigSyncSectionConverter<List<ConfigSyncReturnReasonDto>>))]
    public List<ConfigSyncReturnReasonDto> ReturnReasons { get; set; } = [];

    [JsonConverter(typeof(ConfigSyncSectionConverter<List<ConfigSyncDocumentTemplateDto>>))]
    public List<ConfigSyncDocumentTemplateDto> DocumentTemplates { get; set; } = [];

    [JsonConverter(typeof(ConfigSyncSectionConverter<List<ConfigSyncEmailTemplateDto>>))]
    public List<ConfigSyncEmailTemplateDto> EmailTemplates { get; set; } = [];

    public List<ConfigSyncProviderMetadataDto> ProviderMetadata { get; set; } = [];

    /// <summary>
    /// Sections that the person who exported the file may not see, such as <c>markets</c>. <c>null</c> when it is complete.
    /// </summary>
    public List<string>? LeftOut { get; set; }

    void IJsonOnDeserializing.OnDeserializing() => StoreSettings = null;
}
