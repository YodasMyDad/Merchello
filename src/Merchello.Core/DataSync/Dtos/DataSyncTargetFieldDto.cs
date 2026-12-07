namespace Merchello.Core.DataSync.Dtos;

public class DataSyncTargetFieldDto
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Group { get; set; } = string.Empty;
    public bool Required { get; set; }
    public string DataType { get; set; } = "string";
    public int? MaxLength { get; set; }
    public string? Description { get; set; }
}
