using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Single source of truth for invoice net spend calculation (deducting successful refunds and chargebacks)
/// and invoice spend currency resolution across CustomerService, CustomerSegmentService, and SegmentCriteriaEvaluator.
/// </summary>
internal static class CustomerSpendMathHelper
{
    private const int SqlInClauseChunkSize = 500;

    internal readonly record struct RefundPaymentRow(
        Guid InvoiceId,
        decimal Amount,
        decimal? AmountInStoreCurrency,
        string? CurrencyCode);

    /// <summary>
    /// Resolves the currency of an invoice's effective spend amount (<c>TotalInStoreCurrency ?? Total</c>).
    /// When <c>TotalInStoreCurrency</c> is null, the amount is in <c>CurrencyCode</c> (presentment currency),
    /// NOT <c>StoreCurrencyCode</c>.
    /// </summary>
    internal static string ResolveInvoiceSpendCurrency(
        bool hasStoreTotal,
        string? storeCurrencyCode,
        string? currencyCode)
    {
        var raw = hasStoreTotal && !string.IsNullOrWhiteSpace(storeCurrencyCode)
            ? storeCurrencyCode
            : currencyCode;
        return string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().ToUpperInvariant();
    }

    /// <summary>
    /// Computes net spend for a single invoice in its resolved spend currency,
    /// subtracting successful refunds, partial refunds, and chargebacks, floored at zero.
    /// </summary>
    internal static decimal ComputeNetInvoiceSpend(
        decimal total,
        decimal? totalInStoreCurrency,
        string? storeCurrencyCode,
        string? currencyCode,
        IReadOnlyList<RefundPaymentRow>? refundPayments)
    {
        var gross = totalInStoreCurrency ?? total;
        if (refundPayments == null || refundPayments.Count == 0)
        {
            return Math.Max(0m, gross);
        }

        var hasStoreTotal = totalInStoreCurrency.HasValue;
        decimal refunded = 0m;

        foreach (var p in refundPayments)
        {
            if (hasStoreTotal)
            {
                if (p.AmountInStoreCurrency.HasValue)
                {
                    refunded += Math.Abs(p.AmountInStoreCurrency.Value);
                }
                else if (!string.IsNullOrWhiteSpace(storeCurrencyCode) &&
                         (string.Equals(p.CurrencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase)))
                {
                    refunded += Math.Abs(p.Amount);
                }
                else if (total > 0m)
                {
                    refunded += Math.Abs(p.Amount) * (totalInStoreCurrency!.Value / total);
                }
                else
                {
                    refunded += Math.Abs(p.Amount);
                }
            }
            else
            {
                refunded += Math.Abs(p.Amount);
            }
        }

        return Math.Max(0m, gross - refunded);
    }

    /// <summary>
    /// Batch-loads successful refund/chargeback payments grouped by invoice ID in SQL-safe chunks.
    /// </summary>
    internal static async Task<Dictionary<Guid, List<RefundPaymentRow>>> LoadRefundsByInvoiceIdAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid> invoiceIds,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, List<RefundPaymentRow>>();
        if (invoiceIds.Count == 0)
        {
            return result;
        }

        foreach (var chunk in invoiceIds.Distinct().Chunk(SqlInClauseChunkSize))
        {
            var chunkIds = chunk.ToList();
            var rows = await db.Payments
                .AsNoTracking()
                .Where(p => chunkIds.Contains(p.InvoiceId) &&
                            p.PaymentSuccess &&
                            (p.PaymentType == PaymentType.Refund ||
                             p.PaymentType == PaymentType.PartialRefund ||
                             p.PaymentType == PaymentType.Chargeback))
                .Select(p => new RefundPaymentRow(
                    p.InvoiceId,
                    p.Amount,
                    p.AmountInStoreCurrency,
                    p.CurrencyCode))
                .ToListAsync(ct);

            foreach (var row in rows)
            {
                if (!result.TryGetValue(row.InvoiceId, out var list))
                {
                    list = [];
                    result[row.InvoiceId] = list;
                }

                list.Add(row);
            }
        }

        return result;
    }

    /// <summary>
    /// Fast existence check for whether any active invoice in the scoped query has a successful refund or chargeback.
    /// </summary>
    internal static Task<bool> HasAnyRefundsOnInvoicesAsync(
        MerchelloDbContext db,
        IQueryable<Invoice> activeInvoices,
        CancellationToken ct)
    {
        return (from p in db.Payments.AsNoTracking()
                join i in activeInvoices on p.InvoiceId equals i.Id
                where p.PaymentSuccess &&
                      (p.PaymentType == PaymentType.Refund ||
                       p.PaymentType == PaymentType.PartialRefund ||
                       p.PaymentType == PaymentType.Chargeback)
                select p.Id).AnyAsync(ct);
    }
}
