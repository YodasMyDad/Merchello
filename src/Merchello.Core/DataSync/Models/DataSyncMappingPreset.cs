using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DataSync.Models;

public class DataSyncMappingPreset
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public string Name { get; set; } = string.Empty;
    public DataSyncEntityType EntityType { get; set; }
    public string SourceAdapterAlias { get; set; } = "generic-csv";
    public string ColumnMappingsJson { get; set; } = "[]";
    public string? OptionsJson { get; set; }
    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;
}
