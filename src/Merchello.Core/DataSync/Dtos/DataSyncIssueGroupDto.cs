using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class DataSyncIssueGroupDto
{
    public string Code { get; set; } = string.Empty;
    public DataSyncIssueSeverity Severity { get; set; }
    public string SeverityLabel { get; set; } = string.Empty;
    public string SeverityCssClass { get; set; } = string.Empty;
    public DataSyncStage Stage { get; set; }
    public string? Field { get; set; }
    public int Count { get; set; }
    public string SampleMessage { get; set; } = string.Empty;
    public string? AutoFixCode { get; set; }
    public string? AutoFixLabel { get; set; }
    public List<int> SampleRowNumbers { get; set; } = [];
}
