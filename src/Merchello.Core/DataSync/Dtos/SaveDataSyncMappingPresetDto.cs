using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class SaveDataSyncMappingPresetDto
{
    public string Name { get; set; } = string.Empty;
    public DataSyncEntityType EntityType { get; set; }
    public string SourceAdapterAlias { get; set; } = "generic-csv";
    public List<DataSyncColumnMappingDto> ColumnMappings { get; set; } = [];
    public DataSyncImportOptionsDto? Options { get; set; }
}
