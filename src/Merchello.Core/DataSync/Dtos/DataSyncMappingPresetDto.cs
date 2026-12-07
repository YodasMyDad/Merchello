using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class DataSyncMappingPresetDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DataSyncEntityType EntityType { get; set; }
    public string SourceAdapterAlias { get; set; } = string.Empty;
    public List<DataSyncColumnMappingDto> ColumnMappings { get; set; } = [];
    public DataSyncImportOptionsDto? Options { get; set; }
    public DateTime DateUpdatedUtc { get; set; }
}
