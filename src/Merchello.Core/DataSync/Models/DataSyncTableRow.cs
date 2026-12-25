namespace Merchello.Core.DataSync.Models;

public class DataSyncTableRow(int rowNumber, Dictionary<string, string?> values)
{
    private HashSet<string>? _withoutApostrophe;

    public int RowNumber { get; } = rowNumber;
    public Dictionary<string, string?> Values { get; } = new(values, StringComparer.OrdinalIgnoreCase);

    public string? this[string column]
    {
        get => Values.TryGetValue(column, out var value) ? value : null;
        set
        {
            Values[column] = value;
            _withoutApostrophe?.Remove(column);
        }
    }

    /// <summary>
    /// Notes that the cell started with an apostrophe in the file and that the automatic correction took it off.
    /// </summary>
    internal void MarkWithoutApostrophe(string column) =>
        (_withoutApostrophe ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(column);

    internal bool IsWithoutApostrophe(string column) => _withoutApostrophe?.Contains(column) == true;
}
