namespace Merchello.Core.DataSync.Models;

public class DataSyncProgressUpdate
{
    public Guid RunId { get; init; }
    public DataSyncEntityType EntityType { get; init; }
    public DataSyncDirection Direction { get; init; }
    public DataSyncRunStatus Status { get; init; }
    public string StatusLabel { get; init; } = string.Empty;
    public string StatusCssClass { get; init; } = string.Empty;
    public string Stage { get; init; } = string.Empty;
    public int ProcessedItems { get; init; }
    public int TotalItems { get; init; }
    public int CreatedCount { get; init; }
    public int UpdatedCount { get; init; }
    public int SkippedCount { get; init; }
    public int WarningCount { get; init; }
    public int ErrorCount { get; init; }
    public string? Message { get; init; }
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
}
