using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class UpdateDataSyncSessionDto
{
    public DataSyncEntityType? EntityType { get; set; }
    public string? SourceAdapterAlias { get; set; }
    public List<DataSyncColumnMappingDto>? ColumnMappings { get; set; }
    public DataSyncImportOptionsDto? Options { get; set; }
}
