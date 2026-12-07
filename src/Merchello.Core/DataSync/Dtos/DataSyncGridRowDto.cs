namespace Merchello.Core.DataSync.Dtos;

public class DataSyncGridRowDto
{
    public int RowNumber { get; set; }
    public string? EntityKey { get; set; }
    public string Status { get; set; } = "valid";
    public Dictionary<string, string?> Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<DataSyncIssueDto>> CellIssues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
