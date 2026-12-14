using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.DataSync.Services;

internal static class OrderDataSyncResyncHelper
{
    internal const decimal ReconciliationEpsilon = 0.005m;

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

    internal static bool HasPendingResyncChanges(
        ExistingOrderSyncSnapshot existing,
        DataSyncMappedRow primary,
        DataSyncImportOptionsDto opts)
    {
        if (opts.UpdateMode == DataSyncUpdateMode.CreateOnly || !existing.IsImported)
        {
            return false;
        }

        var financialStatus = (primary.Get("FinancialStatus") ?? "pending").Trim().ToLowerInvariant();
        var fulfillmentStatus = (primary.Get("FulfillmentStatus") ?? "unfulfilled").Trim().ToLowerInvariant();
        var refundedAmount = Math.Max(0m, primary.GetDecimal("RefundedAmount") ?? 0m);
        var outstandingBalance = primary.GetDecimal("OutstandingBalance") ?? 0m;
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

        // 3. Shipment creation, delivery upgrade, or tracking backfill/update
        if (existing.HasOrders && !isCancelled && !existing.IsCancelled)
        {
            var incomingTrackingNumber = DataSyncHelpers.Truncate(primary.Get("TrackingNumber"), 200);
            var incomingTrackingUrl = DataSyncHelpers.Truncate(primary.Get("TrackingUrl"), 1000);
            var incomingCarrier = DataSyncHelpers.Truncate(primary.Get("TrackingCompany"), 100);

            if (!existing.HasShipments)
            {
                if (targetStatus is OrderStatus.Completed or OrderStatus.PartiallyShipped)
                {
                    return true;
                }
            }
            else
            {
                if (targetStatus == OrderStatus.Completed && existing.PrimaryShipmentStatus != ShipmentStatus.Delivered)
                {
                    return true;
                }

                if (ShouldUpdateTrackingField(existing.PrimaryTrackingNumber, incomingTrackingNumber, opts.UpdateMode) ||
                    ShouldUpdateTrackingField(existing.PrimaryTrackingUrl, incomingTrackingUrl, opts.UpdateMode) ||
                    ShouldUpdateTrackingField(existing.PrimaryCarrier, incomingCarrier, opts.UpdateMode))
                {
                    return true;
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
