using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class DataSyncIssueDto
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public DataSyncIssueSeverity Severity { get; set; }
    public string SeverityLabel { get; set; } = string.Empty;
    public string SeverityCssClass { get; set; } = string.Empty;
    public DataSyncStage Stage { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public int? RowNumber { get; set; }
    public string? EntityKey { get; set; }
    public string? Field { get; set; }
    public string? RawValue { get; set; }
    public string? SuggestedValue { get; set; }
    public string? AutoFixCode { get; set; }
    public DateTime DateCreatedUtc { get; set; }
}
