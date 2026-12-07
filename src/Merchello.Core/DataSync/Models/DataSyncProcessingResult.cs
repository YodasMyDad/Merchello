namespace Merchello.Core.DataSync.Models;

public class DataSyncProcessingResult
{
    public int ItemsProcessed { get; set; }
    public int ItemsCreated { get; set; }
    public int ItemsUpdated { get; set; }
    public int ItemsSkipped { get; set; }
    public List<DataSyncIssue> Issues { get; } = [];
    public List<DataSyncRunRecord> Records { get; } = [];
    public List<Dictionary<string, string?>> RedirectRows { get; } = [];
    public Dictionary<string, object> SummaryMetrics { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int ErrorCount => Issues.Count(i => i.Severity == DataSyncIssueSeverity.Error);
    public int WarningCount => Issues.Count(i => i.Severity == DataSyncIssueSeverity.Warning);
}
