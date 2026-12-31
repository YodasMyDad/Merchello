using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Recognises an order in a file of our own that nobody edited. An export has fewer statuses than an order, so reading
/// such an order as an update could move it forward, for example from shipped to completed.
/// </summary>
internal static class OrderExportComparer
{
    public const string OrderStatusHeader = "Merchello:OrderStatus";
    public const string AmountPaidHeader = "Merchello:AmountPaid";
    public const string TrackingAtExportHeader = "Merchello:TrackingAtExport";
    private const string LineHeaderPrefix = "Lineitem ";

    private static readonly string[] _ownHeaders = [OrderStatusHeader, AmountPaidHeader, TrackingAtExportHeader];

    // Orders that are read from the Shopify API have these as well, and the ID of the Shopify order
    private static readonly string[] _sharedHeaders = ["Merchello:FulfillmentsJson", "Shop Total"];
    private const string ShopifyIdHeader = "Id";

    /// <summary>
    /// True for a file that this release or an earlier one exported, also when columns were removed from it.
    /// </summary>
    public static bool IsOwnExport(IReadOnlyList<DataSyncMappedRow> rows) =>
        rows.Count > 0 &&
        (_ownHeaders.Any(rows[0].HasRawColumn) ||
         (!rows[0].HasRawColumn(ShopifyIdHeader) && _sharedHeaders.Any(rows[0].HasRawColumn)));

    /// <summary>
    /// True when the rows are what an export would write now. Columns that were removed from the file and cells that were
    /// emptied do not count.
    /// </summary>
    public static bool IsUnchanged(Invoice invoice, IReadOnlyList<DataSyncMappedRow> rows, MerchelloSettings settings, ICurrencyService currencyService)
    {
        if (!IsOwnExport(rows))
        {
            return false;
        }

        var exported = OrderDataSyncProcessor.MapInvoiceExportRows(invoice, settings, currencyService).ToList();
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
