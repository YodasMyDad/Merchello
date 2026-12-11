using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DataSync.Models;

public class DataSyncSession
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid? StoreId { get; set; }
    public DataSyncEntityType EntityType { get; set; }
    public string SourceAdapterAlias { get; set; } = "shopify-csv";
    public DataSyncSessionStatus Status { get; set; } = DataSyncSessionStatus.Uploaded;

    public string? OriginalFileName { get; set; }
    public string? ArtifactFilePath { get; set; }
    public long FileSizeBytes { get; set; }
    public string DetectedEncoding { get; set; } = "UTF-8";
    public bool HasBom { get; set; }
    public string DetectedDelimiter { get; set; } = ",";
    public int TotalRows { get; set; }
    public int DistinctEntityCount { get; set; }

    public string? HeadersJson { get; set; }
    public string? ColumnMappingsJson { get; set; }
    public string? CellOverridesJson { get; set; }
    public string? TransformsJson { get; set; }
    public string? OptionsJson { get; set; }
    public string? FileHealthJson { get; set; }
    public string? LastValidationJson { get; set; }
    public string? DryRunPreviewJson { get; set; }

    public string? RequestedByUserId { get; set; }
    public string? RequestedByUserName { get; set; }
    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;
}
