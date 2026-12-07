using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class DataSyncAutoFixSuggestionDto
{
    public string Code { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int AffectedCount { get; set; }
    public bool Applied { get; set; }
    public DataSyncIssueSeverity Severity { get; set; } = DataSyncIssueSeverity.Warning;
}
