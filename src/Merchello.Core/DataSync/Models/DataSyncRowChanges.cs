using System.Globalization;

namespace Merchello.Core.DataSync.Models;

/// <summary>
/// Compares one import row with the record it belongs to, with the same rules for every field:
/// a missing column or an unchanged cell keeps the value, a filled cell sets it, and a blank cell clears it once a person
/// confirmed that. What may be cleared is decided by <see cref="DataSyncImportPlan"/> alone.
/// </summary>
/// <param name="record">The ID of the record that the row belongs to.</param>
/// <param name="rowsOfRecord">
/// All rows of the file for that record, when there can be several. A blank next to a filled cell does not ask to clear.
/// When the rows have different values, nothing tells which one was edited. Taking the one that is new would make a second
/// import of the file take the other one, so the value stays.
/// </param>
public class DataSyncRowChanges(
    DataSyncMappedRow row,
    DataSyncImportPlan plan,
    object record,
    IReadOnlyCollection<DataSyncMappedRow>? rowsOfRecord = null)
{
    public DataSyncMappedRow Row => row;

    public DataSyncCellChange<string> Text(string field, string? current, int? maxLength = null, Func<string, string?>? clean = null)
    {
        var cell = row.Get(field) is { } raw && clean != null ? clean(raw) : row.Get(field);
        if (cell == null)
        {
            return Blank<string>(field, string.IsNullOrWhiteSpace(current) ? null : current);
        }

        var incoming = maxLength.HasValue && cell.Length > maxLength.Value ? cell[..maxLength.Value] : cell;
        return DataSyncCellComparer.SameText(cell, current) || DataSyncCellComparer.SameText(incoming, current) || row.IsWithoutApostropheOf(field, current)
            ? default
            : Set(field, incoming, r => DataSyncCellComparer.Normalize(clean == null ? r.Get(field) : clean(r.Get(field)!)));
    }

    /// <summary>
    /// Compares a number after <paramref name="convert"/> turned the cell into the unit the record uses.
    /// </summary>
    public DataSyncCellChange<decimal?> Number(
        string field,
        decimal? current,
        int? exportedDecimals = null,
        Func<decimal, decimal>? convert = null)
    {
        if (row.Get(field) == null)
        {
            return Blank<decimal?>(field, current?.ToString("0.############################", CultureInfo.InvariantCulture));
        }

        if (row.GetDecimal(field) is not { } cell)
        {
            return default;
        }

        var incoming = convert?.Invoke(cell) ?? cell;
        return DataSyncCellComparer.SameNumber(incoming, current, exportedDecimals)
            ? default
            : Set<decimal?>(field, incoming, r => r.GetDecimal(field));
    }

    public DataSyncCellChange<DateTime?> Date(string field, DateTime? current)
    {
        if (row.Get(field) == null)
        {
            return Blank<DateTime?>(field, current?.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
        }

        // Exports write whole seconds
        return row.GetDateTimeUtc(field) is not { } incoming ||
               (current.HasValue && Math.Abs((incoming - current.Value).TotalSeconds) < 1)
            ? default
            : Set<DateTime?>(field, incoming, r => r.GetDateTimeUtc(field));
    }

    /// <summary>
    /// A flag has no empty state, so a blank cell keeps it.
    /// </summary>
    public DataSyncCellChange<bool?> Flag(string field, bool current) =>
        row.GetBool(field) is { } incoming && incoming != current
            ? Set<bool?>(field, incoming, r => r.GetBool(field))
            : default;

    /// <summary>
    /// True when another row of the record has a different value in this column. The value must then stay, and the plan
    /// tells about it.
    /// </summary>
    /// <param name="read">Reads the value, when cells that are written differently can mean the same.</param>
    public bool IsContradicted(string field, Func<DataSyncMappedRow, object?>? read = null)
    {
        if (rowsOfRecord is not { Count: > 1 })
        {
            return false;
        }

        read ??= r => DataSyncCellComparer.Normalize(r.Get(field));
        // A blank cell, or one that has no value of this kind such as "not stocked", is no other value
        var filled = rowsOfRecord.Where(r => r.Get(field) != null && read(r) is not (null or "")).ToList();
        if (filled.Select(read).Distinct().Count() < 2)
        {
            return false;
        }

        plan.AddContradiction(row.GetSourceColumn(field) ?? field, record, filled.Select(r => r.RowNumber));
        return true;
    }

    /// <summary>
    /// Asks to clear an existing value because its cell is blank. Returns false when the value stays.
    /// </summary>
    /// <param name="oldValue">The value that is lost.</param>
    /// <param name="part">Tells the values of a column with several values for one record apart.</param>
    public bool TryClearBlank(string field, string? oldValue, object? part = null) =>
        row.IsBlank(field) &&
        rowsOfRecord?.Any(r => r.Get(field) != null) != true &&
        TryClear(field, oldValue, part);

    /// <summary>
    /// Asks to clear an existing value that the row does not list any more. Returns false when the value stays.
    /// </summary>
    public bool TryClear(string field, string? oldValue, object? part = null) =>
        plan.TryClear(row.GetSourceColumn(field) ?? field, record, oldValue, part);

    private DataSyncCellChange<T> Set<T>(string field, T value, Func<DataSyncMappedRow, object?> read) =>
        IsContradicted(field, read) ? default : new DataSyncCellChange<T>(DataSyncCellChangeKind.Set, value);

    private DataSyncCellChange<T> Blank<T>(string field, string? oldValue) =>
        oldValue != null && TryClearBlank(field, oldValue)
            ? new DataSyncCellChange<T>(DataSyncCellChangeKind.Clear, default)
            : default;
}
