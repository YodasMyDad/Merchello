using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Recognises an order in a file of our own that nobody edited. An export has fewer statuses than an order, so reading
/// such an order as an update could move it forward, for example from shipped to completed.
/// </summary>
internal static class OrderExportComparer
{
    // Only our own exports have this column
    private const string OwnExportHeader = "Merchello:FulfillmentsJson";
    private const string LineHeaderPrefix = "Lineitem ";

    public static bool IsOwnExport(IReadOnlyList<DataSyncMappedRow> rows) => rows.Count > 0 && rows[0].HasRawColumn(OwnExportHeader);

    /// <summary>
    /// True when the rows are what an export would write now. Columns that were removed from the file and cells that were
    /// emptied do not count.
    /// </summary>
    public static bool IsUnchanged(Invoice invoice, IReadOnlyList<DataSyncMappedRow> rows)
    {
        if (!IsOwnExport(rows))
        {
            return false;
        }

        var exported = OrderDataSyncProcessor.MapInvoiceExportRows(invoice).ToList();
        if (exported.Count != rows.Count)
        {
            return false;
        }

        // The invoice number found the order, and may have another prefix
        var headers = OrderDataSyncProcessor.BuildExportHeaders().Where(h => h != "Name" && rows[0].HasRawColumn(h)).ToList();
        var lineHeaders = headers.Where(h => h.StartsWith(LineHeaderPrefix, StringComparison.Ordinal)).ToList();
        if (!headers.Except(lineHeaders).All(h => SameCell(rows[0].GetFromColumn(h), exported[0].GetValueOrDefault(h))))
        {
            return false;
        }

        // The database may return the lines in another order. The rows with the most filled cells choose their line first.
        var remaining = exported.ToList();
        return rows.OrderBy(row => lineHeaders.Count(h => row.GetFromColumn(h) == null)).All(row =>
        {
            var index = remaining.FindIndex(e => lineHeaders.All(h => SameCell(row.GetFromColumn(h), e.GetValueOrDefault(h))));
            if (index >= 0)
            {
                remaining.RemoveAt(index);
            }

            return index >= 0;
        });
    }

    private static bool SameCell(string? cell, string? exported) =>
        string.IsNullOrWhiteSpace(cell) ||
        DataSyncCellComparer.SameText(cell, exported) ||
        (DataSyncNumberParser.Parse(cell).Value is { } number && number == DataSyncNumberParser.Parse(exported).Value);
}
