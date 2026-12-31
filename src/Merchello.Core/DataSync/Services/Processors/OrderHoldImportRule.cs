using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Decides if a file may end the hold of an order. Only the store that an order came from may, because it records what
/// really happened. An order that was made in this shop, and an export of our own, never end a hold.
/// </summary>
internal static class OrderHoldImportRule
{
    /// <summary>
    /// The status in the file that would end a hold, or null when the file reports none.
    /// </summary>
    public static OrderStatus? ReadEndingStatus(IReadOnlyList<DataSyncMappedRow> rows)
    {
        var isCancelled = rows[0].GetDateTimeUtc("CancelledAt").HasValue;
        return OrderDataSyncResyncHelper.ReadTargetStatus(rows, isCancelled) is var reported and
            (OrderStatus.PartiallyShipped or OrderStatus.Shipped or OrderStatus.Completed or OrderStatus.Cancelled)
            ? reported
            : null;
    }

    public static bool MayEndHold(Invoice invoice, IReadOnlyList<DataSyncMappedRow> rows) =>
        CameFromAnotherStore(invoice) && IsFileOfItsStore(invoice, rows);

    public static OrderRowProblem Kept(Invoice invoice, OrderStatus reported) => new("order_hold_kept", "FulfillmentStatus",
        $"the order is on hold and the file says {reported}. The hold was kept, because " +
        (CameFromAnotherStore(invoice)
            ? "nothing in the file shows that it is from the store the order came from."
            : "the order was not imported from another store.") +
        " Release or cancel it in the backoffice.");

    public static OrderRowProblem Ended(OrderStatus reported) => new("order_hold_ended", "FulfillmentStatus",
        $"the order was on hold, and the store it came from says {reported}, so the hold ends.");

    /// <summary>
    /// The import writes the adapter it used as the name of the source. Files of our own always get the Merchello one.
    /// </summary>
    private static bool CameFromAnotherStore(Invoice invoice) =>
        OrderDataSyncResyncHelper.IsImportedInvoice(invoice) &&
        !string.IsNullOrWhiteSpace(invoice.Source?.SourceName) &&
        !string.Equals(invoice.Source.SourceName, MerchelloExtendedCsvSourceAdapter.AdapterAlias, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Our exports never have the dates of payment and fulfillment, also when their other columns were removed.
    /// </summary>
    private static bool IsFileOfItsStore(Invoice invoice, IReadOnlyList<DataSyncMappedRow> rows) =>
        !OrderExportComparer.IsOwnExport(rows) &&
        (rows[0].HasColumn("PaidAt") || rows[0].HasColumn("FulfilledAt")) &&
        (ReadId(rows[0].Get("ExternalOrderId")) is not { } fileId ||
         ReadId(invoice.Source?.SourceId) is not { } orderId ||
         string.Equals(fileId, orderId, StringComparison.OrdinalIgnoreCase));

    // Shopify writes the same ID as a number or as gid://shopify/Order/number, and spreadsheets add an apostrophe
    private static string? ReadId(string? id) =>
        id?.Trim().TrimStart('\'').Split('/')[^1] is { Length: > 0 } value ? value : null;
}
