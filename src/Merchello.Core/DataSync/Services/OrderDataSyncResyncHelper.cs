using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.DataSync.Services;

internal static class OrderDataSyncResyncHelper
{
    internal const decimal ReconciliationEpsilon = 0.005m;

    private static readonly JsonSerializerOptions FulfillmentsJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    internal static bool IsImportedInvoice(Invoice invoice) =>
        string.Equals(invoice.Source?.Type, Constants.InvoiceSources.Import, StringComparison.OrdinalIgnoreCase);

    internal static string ResolveInvoiceNumber(string rawOrderNumber, DataSyncImportOptionsDto opts)
    {
        if (!string.IsNullOrWhiteSpace(opts.InvoiceNumberPrefixOverride))
        {
            var trimmedNum = rawOrderNumber.TrimStart('#');
            return DataSyncHelpers.Truncate($"{opts.InvoiceNumberPrefixOverride.Trim()}{trimmedNum}", 50)!;
        }

        return DataSyncHelpers.Truncate(rawOrderNumber, 50)!;
    }

    /// <summary>
    /// Reads the status an order should get. A file of our own names it. For an order that exists, such a file may be older
    /// than its status, so it can only tell that the order was shipped. It never ends a hold or a failure, and never
    /// releases an order to be sent.
    /// </summary>
    /// <param name="current">The status of an order that exists.</param>
    internal static OrderStatus ReadTargetStatus(IReadOnlyList<DataSyncMappedRow> rows, bool isCancelled, OrderStatus? current = null)
    {
        var target = ResolveOrderStatus(FinancialStatus(rows[0]), FulfillmentStatus(rows[0]), isCancelled);
        if (isCancelled || !OrderExportComparer.IsOwnExport(rows))
        {
            return target;
        }

        var named = ReadNamedStatus(rows[0]) ?? ReadShippedStatus(rows, target, current);
        if (current is not { } existing)
        {
            return named;
        }

        return existing is OrderStatus.OnHold or OrderStatus.FulfilmentFailed ||
               named is not (OrderStatus.PartiallyShipped or OrderStatus.Shipped or OrderStatus.Completed)
            ? existing
            : named;
    }

    /// <summary>
    /// The status that a file of our own names. Files of release 2.14.2 and before have no column for it. An edited
    /// fulfillment status is easier to see, so then the name next to it does not count.
    /// </summary>
    internal static OrderStatus? ReadNamedStatus(DataSyncMappedRow row) =>
        Enum.TryParse<OrderStatus>(row.GetFromColumn(OrderExportComparer.OrderStatusHeader), ignoreCase: true, out var named) &&
        Enum.IsDefined(named) &&
        (row.Get("FulfillmentStatus") == null || FulfillmentStatus(row) == ExportedFulfillmentStatus(named))
            ? named
            : null;

    /// <summary>
    /// True for a paid order that was not shipped in a file of our own without its status. It may have been on hold.
    /// </summary>
    internal static bool IsReleaseUncertain(IReadOnlyList<DataSyncMappedRow> rows, bool isCancelled) =>
        OrderExportComparer.IsOwnExport(rows) &&
        ReadNamedStatus(rows[0]) == null &&
        ReadTargetStatus(rows, isCancelled) == OrderStatus.ReadyToFulfill;

    internal static string ExportedFulfillmentStatus(OrderStatus? status) => status switch
    {
        OrderStatus.Completed or OrderStatus.Shipped => "fulfilled",
        OrderStatus.PartiallyShipped => "partial",
        _ => "unfulfilled"
    };

    /// <summary>
    /// Exports write "fulfilled" for shipped and for completed orders, so without another sign it does not mean completed.
    /// </summary>
    private static OrderStatus ReadShippedStatus(IReadOnlyList<DataSyncMappedRow> rows, OrderStatus target, OrderStatus? current)
    {
        if (target != OrderStatus.Completed)
        {
            return target;
        }

        var shipments = ExtractIncomingFulfillments(rows).Select(e => ParseOwnShipmentStatus(e.Status)).ToList();
        if (shipments.Count > 0 && shipments.All(s => s.HasValue))
        {
            return shipments.All(s => s is ShipmentStatus.Delivered or ShipmentStatus.PickedUp or ShipmentStatus.Cancelled) &&
                   shipments.Any(s => s != ShipmentStatus.Cancelled)
                ? OrderStatus.Completed
                : OrderStatus.Shipped;
        }

        // Nothing tells the two apart, so an order that exists is not completed
        return current.HasValue ? OrderStatus.Shipped : OrderStatus.Completed;
    }

    private static string FinancialStatus(DataSyncMappedRow row) => (row.Get("FinancialStatus") ?? "pending").Trim().ToLowerInvariant();

    private static string FulfillmentStatus(DataSyncMappedRow row) => (row.Get("FulfillmentStatus") ?? "unfulfilled").Trim().ToLowerInvariant();

    /// <summary>
    /// The status of a shipment in a file of our own. Other systems use other names, such as IN_TRANSIT.
    /// </summary>
    internal static ShipmentStatus? ParseOwnShipmentStatus(string? status) =>
        Enum.TryParse<ShipmentStatus>(status, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : null;

    internal static OrderStatus ResolveOrderStatus(string financialStatus, string fulfillmentStatus, bool isCancelled)
    {
        if (isCancelled)
        {
            return OrderStatus.Cancelled;
        }

        return fulfillmentStatus switch
        {
            "fulfilled" => OrderStatus.Completed,
            "partial" or "partially_fulfilled" => OrderStatus.PartiallyShipped,
            _ => financialStatus == "paid" ? OrderStatus.ReadyToFulfill : OrderStatus.Pending
        };
    }

    /// <summary>
    /// Forward-only monotonic status transition rule for re-importing external store orders.
    /// Prevents older exports from regressing orders that have already progressed in Merchello.
    /// </summary>
    internal static bool ShouldAdvanceOrderStatus(OrderStatus current, OrderStatus target)
    {
        if (current == target || current == OrderStatus.Cancelled)
        {
            return false;
        }

        if (target == OrderStatus.Cancelled)
        {
            return true;
        }

        // Preserve manual operational holds/failures unless the source store has now shipped or completed the order.
        if (current is OrderStatus.OnHold or OrderStatus.FulfilmentFailed)
        {
            return target is OrderStatus.Completed or OrderStatus.Shipped or OrderStatus.PartiallyShipped;
        }

        return (int)target > (int)current;
    }

    /// <summary>
    /// Reads how much the file says was paid and refunded in total. It never reads more than the file tells: when an order
    /// already has payments, a status alone does not say that the rest was paid too.
    /// </summary>
    /// <param name="existingPaid">What was paid on an order that exists.</param>
    internal static OrderImportPayments ReadPayments(
        DataSyncMappedRow row,
        decimal invoiceTotal,
        decimal existingPaid,
        DataSyncPaymentReconciliationMode mode)
    {
        var status = FinancialStatus(row);
        if (status is not ("paid" or "partially_paid" or "refunded" or "partially_refunded"))
        {
            return OrderImportPayments.None;
        }

        // The total of the order may have changed since the file was made, in the shop or in the source store
        var fileTotal = row.GetDecimal("Total");
        var total = Math.Min(fileTotal ?? invoiceTotal, invoiceTotal);
        var refunded = Math.Max(0m, row.GetDecimal("RefundedAmount") ?? 0m);
        var balance = row.GetDecimal("OutstandingBalance") is { } open ? Math.Max(0m, open) : (decimal?)null;
        var exactPaid = DataSyncNumberParser.Parse(row.GetFromColumn(OrderExportComparer.AmountPaidHeader)).Value;
        var isTrustingStatus = mode == DataSyncPaymentReconciliationMode.TrustSourceFinancialStatus;
        var isUnknown = false;

        decimal paid;
        if (exactPaid > 0m && (status != "paid" || exactPaid >= (fileTotal ?? 0m)))
        {
            paid = exactPaid.Value;
        }
        else if (existingPaid > 0m && fileTotal == null)
        {
            paid = existingPaid;
        }
        else
        {
            switch (status)
            {
                case "paid":
                    paid = isTrustingStatus ? total : total - (balance ?? 0m);
                    break;
                case "partially_paid":
                    isUnknown = balance == null && existingPaid <= 0m;
                    paid = balance.HasValue ? Math.Min(invoiceTotal, (fileTotal ?? invoiceTotal) - balance.Value) : existingPaid;
                    break;
                case "partially_refunded" when balance.HasValue && (existingPaid > 0m || balance > 0m):
                    // Shopify does not document whether a refund counts in the balance, so this is the least that was paid
                    paid = Math.Min(invoiceTotal, (fileTotal ?? invoiceTotal) - balance.Value);
                    isUnknown = existingPaid <= 0m;
                    break;
                default:
                    // What was refunded was paid before. For the rest the file has only the status.
                    paid = existingPaid > 0m ? Math.Max(existingPaid, refunded) : total;
                    isUnknown = existingPaid <= 0m && status == "partially_refunded" && OrderExportComparer.IsOwnExport([row]);
                    break;
            }
        }

        paid = Math.Max(0m, paid);
        var refundable = Math.Max(paid, existingPaid);
        var refund = status switch
        {
            "refunded" when isTrustingStatus || refunded >= total => Math.Min(refundable, Math.Max(refunded, total)),
            "refunded" or "partially_refunded" => Math.Min(refundable, refunded),
            _ => 0m
        };
        return new OrderImportPayments(paid, refund, refund > 0m && refund < refundable, isUnknown);
    }

    /// <summary>
    /// What was given back on an order, by a refund or by a chargeback.
    /// </summary>
    internal static decimal SumRefunds(IEnumerable<Payment> payments) =>
        payments.Where(p => p.PaymentSuccess && p.PaymentType != PaymentType.Payment).Sum(p => Math.Abs(p.Amount));

    internal static bool IsDeliveredFulfillmentStatus(string? status) =>
        !string.IsNullOrWhiteSpace(status) &&
        status.Contains("DELIVERED", StringComparison.OrdinalIgnoreCase) &&
        !status.Contains("NOT", StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldUpdateTrackingField(
        string? existingValue,
        string? incomingValue,
        DataSyncUpdateMode updateMode)
    {
        if (string.IsNullOrWhiteSpace(incomingValue))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(existingValue))
        {
            return true;
        }

        return updateMode == DataSyncUpdateMode.CreateAndUpdate &&
               !string.Equals(existingValue.Trim(), incomingValue.Trim(), StringComparison.Ordinal);
    }

    internal static List<DataSyncFulfillmentEntry> ExtractIncomingFulfillments(IReadOnlyList<DataSyncMappedRow> rows)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        // 1. Prefer structured Merchello:FulfillmentsJson (produced by Shopify Admin GraphQL API or extended exports)
        if (ReadFulfillmentsJson(rows) is { } structured)
        {
            return structured;
        }

        // 2. Collect tracking/fulfillment entries across all rows in the order group (supports multi-row & delimited tracking)
        var entries = new List<DataSyncFulfillmentEntry>();
        var byTrackingNumber = new Dictionary<string, DataSyncFulfillmentEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            var rawTrackNum = row.Get("TrackingNumber");
            var rawCarrier = row.Get("TrackingCompany");
            var rawUrl = row.Get("TrackingUrl");
            var rowFulfilledAt = row.GetDateTimeUtc("FulfilledAt");

            if (string.IsNullOrWhiteSpace(rawTrackNum) &&
                string.IsNullOrWhiteSpace(rawCarrier) &&
                string.IsNullOrWhiteSpace(rawUrl))
            {
                continue;
            }

            var rowItem = BuildRowLineItemRef(row);
            var splitNumbers = SplitDelimitedTrackingNumbers(rawTrackNum);

            if (splitNumbers.Count > 1)
            {
                var splitCarriers = SplitDelimitedValues(rawCarrier);
                var splitUrls = SplitDelimitedUrls(rawUrl);

                for (var idx = 0; idx < splitNumbers.Count; idx++)
                {
                    var num = DataSyncHelpers.Truncate(splitNumbers[idx], 200)!;
                    var carrier = DataSyncHelpers.Truncate(
                        idx < splitCarriers.Count ? splitCarriers[idx] : splitCarriers.FirstOrDefault(),
                        100);
                    var url = DataSyncHelpers.Truncate(
                        idx < splitUrls.Count ? splitUrls[idx] : (splitUrls.Count == 1 ? splitUrls[0] : null),
                        1000);

                    AddOrMergeFulfillmentEntry(
                        entries,
                        byTrackingNumber,
                        num,
                        carrier,
                        url,
                        rowFulfilledAt,
                        idx == 0 ? rowItem : null);
                }
            }
            else
            {
                var singleNum = DataSyncHelpers.Truncate(splitNumbers.FirstOrDefault(), 200);
                var singleCarrier = DataSyncHelpers.Truncate(rawCarrier, 100);
                var singleUrl = DataSyncHelpers.Truncate(rawUrl, 1000);
                AddOrMergeFulfillmentEntry(
                    entries,
                    byTrackingNumber,
                    singleNum,
                    singleCarrier,
                    singleUrl,
                    rowFulfilledAt,
                    rowItem);
            }
        }

        return entries;
    }

    private static List<DataSyncFulfillmentEntry>? ReadFulfillmentsJson(IReadOnlyList<DataSyncMappedRow> rows)
    {
        var rawJson = rows.Select(r => r.GetRaw("FulfillmentsJson")).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        if (rawJson == null)
        {
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<DataSyncFulfillmentEntry>>(rawJson, FulfillmentsJsonOptions);
            foreach (var entry in parsed ?? [])
            {
                entry.TrackingNumber = DataSyncHelpers.Truncate(entry.TrackingNumber?.Trim(), 200);
                entry.TrackingCompany = DataSyncHelpers.Truncate(entry.TrackingCompany?.Trim(), 100);
                entry.TrackingUrl = DataSyncHelpers.Truncate(entry.TrackingUrl?.Trim(), 1000);
                entry.Items ??= [];
            }

            return parsed is { Count: > 0 } ? parsed : null;
        }
        catch
        {
            // Fall back to flat tracking columns if JSON is malformed
            return null;
        }
    }

    internal static bool HasFulfillmentsJson(IReadOnlyList<DataSyncMappedRow> rows) => ReadFulfillmentsJson(rows) != null;

    private static void AddOrMergeFulfillmentEntry(
        List<DataSyncFulfillmentEntry> entries,
        Dictionary<string, DataSyncFulfillmentEntry> byTrackingNumber,
        string? trackingNumber,
        string? carrier,
        string? trackingUrl,
        DateTime? fulfilledAtUtc,
        DataSyncFulfillmentLineItem? rowItem)
    {
        if (!string.IsNullOrWhiteSpace(trackingNumber) &&
            byTrackingNumber.TryGetValue(trackingNumber, out var existing))
        {
            if (string.IsNullOrWhiteSpace(existing.TrackingCompany) && !string.IsNullOrWhiteSpace(carrier))
            {
                existing.TrackingCompany = carrier;
            }

            if (string.IsNullOrWhiteSpace(existing.TrackingUrl) && !string.IsNullOrWhiteSpace(trackingUrl))
            {
                existing.TrackingUrl = trackingUrl;
            }

            existing.FulfilledAtUtc ??= fulfilledAtUtc;
            if (rowItem != null)
            {
                existing.Items.Add(rowItem);
            }

            return;
        }

        var created = new DataSyncFulfillmentEntry
        {
            TrackingNumber = trackingNumber,
            TrackingCompany = carrier,
            TrackingUrl = trackingUrl,
            FulfilledAtUtc = fulfilledAtUtc,
            Items = rowItem != null ? [rowItem] : []
        };
        entries.Add(created);
        if (!string.IsNullOrWhiteSpace(trackingNumber))
        {
            byTrackingNumber[trackingNumber] = created;
        }
    }

    private static DataSyncFulfillmentLineItem? BuildRowLineItemRef(DataSyncMappedRow row)
    {
        var name = row.Get("LineitemName");
        var sku = row.Get("LineitemSku");
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(sku))
        {
            return null;
        }

        return new DataSyncFulfillmentLineItem
        {
            Name = name,
            Sku = sku,
            Quantity = Math.Max(1, row.GetInt("LineitemQuantity") ?? 1)
        };
    }

    private static List<string> SplitDelimitedTrackingNumbers(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> SplitDelimitedValues(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    private static List<string> SplitDelimitedUrls(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var parts = raw.Split([';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > 1)
        {
            return parts.ToList();
        }

        // Only split on commas when multiple http(s):// URLs appear in the same cell
        if (raw.Contains(",http", StringComparison.OrdinalIgnoreCase) || raw.Contains(", http", StringComparison.OrdinalIgnoreCase))
        {
            return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
        }

        return [raw.Trim()];
    }
}
