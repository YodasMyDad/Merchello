using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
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
            return target is OrderStatus.Completed or OrderStatus.PartiallyShipped;
        }

        return (int)target > (int)current;
    }

    /// <summary>
    /// The balance that is still open on an order that exists. A partially paid order without a balance in the file, such as
    /// one of our own export, keeps the payments it has: the file does not say that the rest was paid.
    /// </summary>
    internal static decimal ReadOutstandingBalance(DataSyncMappedRow row, string financialStatus, decimal invoiceTotal, decimal existingPaid) =>
        row.GetDecimal("OutstandingBalance") ?? (financialStatus == "partially_paid" ? invoiceTotal - existingPaid : 0m);

    internal static (decimal DesiredPaid, decimal DesiredRefund, bool IsPartialRefund) CalculateDesiredPaymentAmounts(
        string financialStatus,
        decimal invoiceTotal,
        decimal refundedAmount,
        decimal outstandingBalance,
        DataSyncPaymentReconciliationMode mode)
    {
        if (financialStatus is "pending" or "authorized" or "voided" or "unpaid")
        {
            return (0m, 0m, false);
        }

        decimal desiredPaid;
        if (mode == DataSyncPaymentReconciliationMode.TrustSourceFinancialStatus)
        {
            desiredPaid = financialStatus switch
            {
                "paid" or "refunded" or "partially_refunded" => invoiceTotal,
                "partially_paid" => Math.Max(0m, invoiceTotal - Math.Max(0m, outstandingBalance)),
                _ => 0m
            };
        }
        else
        {
            desiredPaid = financialStatus switch
            {
                "paid" or "partially_paid" => Math.Max(0m, invoiceTotal - Math.Max(0m, outstandingBalance)),
                "refunded" or "partially_refunded" => invoiceTotal,
                _ => 0m
            };
        }

        if (desiredPaid <= 0m)
        {
            return (0m, 0m, false);
        }

        if (financialStatus is not ("refunded" or "partially_refunded"))
        {
            return (desiredPaid, 0m, false);
        }

        decimal desiredRefund;
        bool isPartial;
        if (mode == DataSyncPaymentReconciliationMode.TrustSourceFinancialStatus)
        {
            if (financialStatus == "refunded")
            {
                desiredRefund = desiredPaid;
                isPartial = false;
            }
            else
            {
                const decimal minStep = 0.01m;
                var maxPartial = Math.Max(minStep, desiredPaid - minStep);
                desiredRefund = refundedAmount > 0m
                    ? Math.Clamp(refundedAmount, minStep, maxPartial)
                    : Math.Round(desiredPaid / 2m, 2);
                isPartial = desiredRefund < desiredPaid;
            }
        }
        else
        {
            desiredRefund = Math.Min(desiredPaid, refundedAmount);
            isPartial = desiredRefund > 0m && desiredRefund < desiredPaid;
        }

        return (desiredPaid, desiredRefund, isPartial);
    }

    internal static bool IsDeliveredFulfillmentStatus(string? status) =>
        !string.IsNullOrWhiteSpace(status) &&
        status.Contains("DELIVERED", StringComparison.OrdinalIgnoreCase);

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
        var rawJson = rows.Select(r => r.GetRaw("FulfillmentsJson"))
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        if (!string.IsNullOrWhiteSpace(rawJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<List<DataSyncFulfillmentEntry>>(rawJson, FulfillmentsJsonOptions);
                if (parsed is { Count: > 0 })
                {
                    foreach (var entry in parsed)
                    {
                        entry.TrackingNumber = DataSyncHelpers.Truncate(entry.TrackingNumber?.Trim(), 200);
                        entry.TrackingCompany = DataSyncHelpers.Truncate(entry.TrackingCompany?.Trim(), 100);
                        entry.TrackingUrl = DataSyncHelpers.Truncate(entry.TrackingUrl?.Trim(), 1000);
                        entry.Items ??= [];
                    }

                    return parsed;
                }
            }
            catch
            {
                // Fall back to flat tracking columns if JSON is malformed
            }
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

    internal static bool HasPendingResyncChanges(
        ExistingOrderSyncSnapshot existing,
        DataSyncMappedRow primary,
        DataSyncImportOptionsDto opts) =>
        HasPendingResyncChanges(existing, [primary], opts);

    internal static bool HasPendingResyncChanges(
        ExistingOrderSyncSnapshot existing,
        IReadOnlyList<DataSyncMappedRow> rows,
        DataSyncImportOptionsDto opts)
    {
        if (rows.Count == 0 || opts.UpdateMode == DataSyncUpdateMode.CreateOnly || !existing.IsImported)
        {
            return false;
        }

        var primary = rows[0];
        var financialStatus = (primary.Get("FinancialStatus") ?? "pending").Trim().ToLowerInvariant();
        var fulfillmentStatus = (primary.Get("FulfillmentStatus") ?? "unfulfilled").Trim().ToLowerInvariant();
        var refundedAmount = Math.Max(0m, primary.GetDecimal("RefundedAmount") ?? 0m);
        var outstandingBalance = ReadOutstandingBalance(primary, financialStatus, existing.Total, existing.ExistingPaidTotal);
        var isCancelled = primary.GetDateTimeUtc("CancelledAt").HasValue;

        // 1. Cancellation change
        if (isCancelled && !existing.IsCancelled)
        {
            return true;
        }

        // 2. Forward order status advancement
        var targetStatus = ResolveOrderStatus(financialStatus, fulfillmentStatus, isCancelled);
        if (existing.HasOrders &&
            existing.PrimaryOrderStatus.HasValue &&
            ShouldAdvanceOrderStatus(existing.PrimaryOrderStatus.Value, targetStatus))
        {
            return true;
        }

        // 3. Shipment creation, delivery upgrade, additional multi-fulfillment shipments, or tracking backfill/update
        if (existing.HasOrders && !isCancelled && !existing.IsCancelled)
        {
            var incomingFulfillments = ExtractIncomingFulfillments(rows);
            var incomingTrackingNumber = DataSyncHelpers.Truncate(primary.Get("TrackingNumber"), 200);
            var incomingTrackingUrl = DataSyncHelpers.Truncate(primary.Get("TrackingUrl"), 1000);
            var incomingCarrier = DataSyncHelpers.Truncate(primary.Get("TrackingCompany"), 100);

            if (!existing.HasShipments)
            {
                if (targetStatus is OrderStatus.Completed or OrderStatus.PartiallyShipped || incomingFulfillments.Count > 0)
                {
                    return true;
                }
            }
            else
            {
                if (targetStatus == OrderStatus.Completed &&
                    (existing.PrimaryShipmentStatus != ShipmentStatus.Delivered || existing.HasUndeliveredShipments))
                {
                    return true;
                }

                var existingTrackingSet = existing.ExistingTrackingNumbers != null
                    ? new HashSet<string>(existing.ExistingTrackingNumbers.Where(t => !string.IsNullOrWhiteSpace(t)), StringComparer.OrdinalIgnoreCase)
                    : !string.IsNullOrWhiteSpace(existing.PrimaryTrackingNumber)
                        ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { existing.PrimaryTrackingNumber }
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var existingExternalIdSet = existing.ExistingExternalFulfillmentIds != null
                    ? new HashSet<string>(existing.ExistingExternalFulfillmentIds.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (incomingFulfillments.Count > 1)
                {
                    var existingCount = existing.ExistingShipmentCount > 0 ? existing.ExistingShipmentCount : 1;
                    if (incomingFulfillments.Count > existingCount)
                    {
                        return true;
                    }

                    foreach (var entry in incomingFulfillments)
                    {
                        if (!string.IsNullOrWhiteSpace(entry.ExternalId) &&
                            existingExternalIdSet.Count > 0 &&
                            !existingExternalIdSet.Contains(entry.ExternalId.Trim()))
                        {
                            return true;
                        }

                        if (!string.IsNullOrWhiteSpace(entry.TrackingNumber) && !existingTrackingSet.Contains(entry.TrackingNumber))
                        {
                            return true;
                        }
                    }
                }
                else
                {
                    var singleEntry = incomingFulfillments.FirstOrDefault();
                    var effTrackingNumber = singleEntry?.TrackingNumber ?? incomingTrackingNumber;
                    var effTrackingUrl = singleEntry?.TrackingUrl ?? incomingTrackingUrl;
                    var effCarrier = singleEntry?.TrackingCompany ?? incomingCarrier;

                    if (singleEntry != null &&
                        (singleEntry.DeliveredAtUtc.HasValue || IsDeliveredFulfillmentStatus(singleEntry.Status)) &&
                        existing.PrimaryShipmentStatus != ShipmentStatus.Delivered)
                    {
                        return true;
                    }

                    if (singleEntry != null &&
                        !string.IsNullOrWhiteSpace(singleEntry.ExternalId) &&
                        existingExternalIdSet.Count == 0)
                    {
                        return true;
                    }

                    if (ShouldUpdateTrackingField(existing.PrimaryTrackingNumber, effTrackingNumber, opts.UpdateMode) ||
                        ShouldUpdateTrackingField(existing.PrimaryTrackingUrl, effTrackingUrl, opts.UpdateMode) ||
                        ShouldUpdateTrackingField(existing.PrimaryCarrier, effCarrier, opts.UpdateMode))
                    {
                        return true;
                    }
                }
            }
        }

        // 4. Payment capture or refund delta
        var (desiredPaid, desiredRefund, _) = CalculateDesiredPaymentAmounts(
            financialStatus,
            existing.Total,
            refundedAmount,
            outstandingBalance,
            opts.PaymentReconciliationMode);

        if (desiredPaid > existing.ExistingPaidTotal + ReconciliationEpsilon)
        {
            return true;
        }

        var effectivePaidAfterSync = Math.Max(existing.ExistingPaidTotal, desiredPaid);
        var willHavePayment = existing.HasSuccessfulPayment || desiredPaid > existing.ExistingPaidTotal + ReconciliationEpsilon;
        if (willHavePayment &&
            desiredRefund > existing.ExistingRefundedTotal + ReconciliationEpsilon &&
            effectivePaidAfterSync > existing.ExistingRefundedTotal + ReconciliationEpsilon)
        {
            return true;
        }

        return false;
    }
}
