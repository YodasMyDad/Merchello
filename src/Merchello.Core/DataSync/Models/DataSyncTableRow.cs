namespace Merchello.Core.DataSync.Models;

public class DataSyncTableRow(int rowNumber, Dictionary<string, string?> values)
{
    public int RowNumber { get; } = rowNumber;
    public Dictionary<string, string?> Values { get; } = new(values, StringComparer.OrdinalIgnoreCase);

    public string? this[string column]
    {
        get => Values.TryGetValue(column, out var value) ? value : null;
        set => Values[column] = value;
    }
}
