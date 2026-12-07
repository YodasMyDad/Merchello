using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DataSync.Models;

public class DataSyncIssue
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid RunId { get; set; }
    public virtual DataSyncRun? Run { get; set; }

    public DataSyncIssueSeverity Severity { get; set; }
    public DataSyncStage Stage { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;

    public int? RowNumber { get; set; }
    public string? EntityKey { get; set; }
    public string? Field { get; set; }
    public string? RawValue { get; set; }
    public string? SuggestedValue { get; set; }
    public string? AutoFixCode { get; set; }
    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
}
