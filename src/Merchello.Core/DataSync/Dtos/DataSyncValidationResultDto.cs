namespace Merchello.Core.DataSync.Dtos;

public class DataSyncValidationResultDto
{
    public bool IsValid { get; set; }
    public int TotalRows { get; set; }
    public int DistinctEntityCount { get; set; }
    public int ValidRowCount { get; set; }
    public int ErrorCount { get; set; }
    public int WarningCount { get; set; }
    public int InfoCount { get; set; }
    public List<DataSyncIssueGroupDto> Groups { get; set; } = [];
    public List<DataSyncIssueDto> Issues { get; set; } = [];
}
