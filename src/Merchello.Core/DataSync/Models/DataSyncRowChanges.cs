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
        return DataSyncCellComparer.SameText(cell, current) || DataSyncCellComparer.SameText(incoming, current)
            ? default
            : new DataSyncCellChange<string>(DataSyncCellChangeKind.Set, incoming);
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
            : new DataSyncCellChange<decimal?>(DataSyncCellChangeKind.Set, incoming);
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
            : new DataSyncCellChange<DateTime?>(DataSyncCellChangeKind.Set, incoming);
    }

    /// <summary>
    /// A flag has no empty state, so a blank cell keeps it.
    /// </summary>
    public DataSyncCellChange<bool?> Flag(string field, bool current) =>
        row.GetBool(field) is { } incoming && incoming != current
            ? new DataSyncCellChange<bool?>(DataSyncCellChangeKind.Set, incoming)
            : default;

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

    private DataSyncCellChange<T> Blank<T>(string field, string? oldValue) =>
        oldValue != null && TryClearBlank(field, oldValue)
            ? new DataSyncCellChange<T>(DataSyncCellChangeKind.Clear, default)
            : default;
}
