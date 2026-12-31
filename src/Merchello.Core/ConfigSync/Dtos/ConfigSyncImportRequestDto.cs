using System.Text.Json.Serialization;
using Merchello.Core.ConfigSync.Models;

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

    /// <summary>
    /// Who asks for the import and what they may change. Set by the calling code, never read from or written to JSON.
    /// </summary>
    [JsonIgnore]
    public ConfigSyncImportContext? Context { get; set; }
}
