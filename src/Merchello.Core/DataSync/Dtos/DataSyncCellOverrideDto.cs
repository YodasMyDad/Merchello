namespace Merchello.Core.DataSync.Dtos;

public class DataSyncCellOverrideDto
{
    public int RowNumber { get; set; }
    public string ColumnName { get; set; } = string.Empty;
    public string? Value { get; set; }
}
