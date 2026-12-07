namespace Merchello.Core.DataSync.Dtos;

public class DataSyncColumnMappingDto
{
    public string SourceHeader { get; set; } = string.Empty;
    public string? TargetField { get; set; }
    public string Confidence { get; set; } = "unmapped";
    public List<string> SampleValues { get; set; } = [];
}
