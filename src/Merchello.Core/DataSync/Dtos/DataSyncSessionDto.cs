using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class DataSyncSessionDto
{
    public Guid Id { get; set; }
    public Guid? StoreId { get; set; }
    public DataSyncEntityType EntityType { get; set; }
    public string EntityTypeLabel { get; set; } = string.Empty;
    public string SourceAdapterAlias { get; set; } = string.Empty;
    public DataSyncSessionStatus Status { get; set; }
    public string? OriginalFileName { get; set; }
    public long FileSizeBytes { get; set; }
    public int TotalRows { get; set; }
    public int DistinctEntityCount { get; set; }
    public List<string> Headers { get; set; } = [];
    public List<DataSyncTargetFieldDto> TargetFields { get; set; } = [];
    public List<DataSyncColumnMappingDto> ColumnMappings { get; set; } = [];
    public List<DataSyncCellOverrideDto> CellOverrides { get; set; } = [];
    public DataSyncImportOptionsDto Options { get; set; } = new();
    public DataSyncFileHealthDto FileHealth { get; set; } = new();
    public DataSyncValidationResultDto? Validation { get; set; }
    public DataSyncDryRunPreviewDto? DryRunPreview { get; set; }
    public DateTime DateCreatedUtc { get; set; }
    public DateTime DateUpdatedUtc { get; set; }
}
