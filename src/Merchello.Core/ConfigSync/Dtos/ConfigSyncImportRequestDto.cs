namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncImportRequestDto
{
    public StoreConfigSnapshotDto Snapshot { get; set; } = new();
    public bool DryRun { get; set; } = true;
    public bool IncludeStoreSettings { get; set; } = true;
    public bool IncludeTaxGroups { get; set; } = true;
    public bool IncludeMarkets { get; set; } = true;
    public bool IncludeCustomOrderStatuses { get; set; } = true;
    public bool IncludeReturnReasons { get; set; } = true;
    public bool IncludeDocumentTemplates { get; set; } = true;
    public bool IncludeEmailTemplates { get; set; } = true;
}
