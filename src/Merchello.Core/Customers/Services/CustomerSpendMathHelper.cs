using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Single source of truth for invoice net spend calculation (deducting successful refunds, chargebacks, store credit for returns
/// and what was paid for gift cards) and invoice spend currency resolution across CustomerService, CustomerSegmentService,
/// CustomerAccountService and SegmentCriteriaEvaluator. A bought gift card is no spend: the order that is paid with it is.
/// </summary>
internal static class CustomerSpendMathHelper
{
    private const int SqlInClauseChunkSize = 500;

    /// <summary>
    /// An amount of an invoice that is not spend.
    /// </summary>
    /// <param name="InvoiceId">The invoice.</param>
    /// <param name="Amount">The amount in the currency of the invoice.</param>
    /// <param name="AmountInStoreCurrency">The same amount in the store currency, when it was stored.</param>
    /// <param name="CurrencyCode">The currency of the amount.</param>
    /// <param name="IsOnlyGiftCards">Whether this is what was paid for gift cards, and the invoice has nothing else.</param>
    internal readonly record struct RefundPaymentRow(
        Guid InvoiceId,
        decimal Amount,
        decimal? AmountInStoreCurrency,
        string? CurrencyCode,
        bool IsOnlyGiftCards = false);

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
    /// Computes net spend for a single invoice in its resolved spend currency, subtracting successful refunds, partial refunds,
    /// chargebacks, store credit for returns, and what was paid for gift cards, floored at zero.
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
    /// Whether an invoice counts for the average order value. An order with only gift cards has no spend, so it does not,
    /// just as in the sales reports.
    /// </summary>
    internal static bool IsOrderWithSpend(IReadOnlyList<RefundPaymentRow>? refundPayments) =>
        refundPayments?.Any(p => p.IsOnlyGiftCards) != true;

    /// <summary>
    /// Batch-loads successful refund/chargeback payments, store credit for returns and what was paid for gift cards, grouped
    /// by invoice ID in SQL-safe chunks. The refunds are only the part that takes back a sale: see <see cref="ReturnedSales"/>.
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
                .Select(p => new
                {
                    p.Id,
                    p.InvoiceId,
                    p.Amount,
                    p.AmountInStoreCurrency,
                    p.CurrencyCode,
                    p.Invoice.StoreCurrencyCode
                })
                .ToListAsync(ct);

            // Store credit has no refund payment
            rows.AddRange(await QueryStoreCredits(db)
                .Where(r => chunkIds.Contains(r.InvoiceId))
                .Select(r => new
                {
                    r.Id,
                    r.InvoiceId,
                    Amount = r.RefundAmount,
                    AmountInStoreCurrency = r.RefundAmountInStoreCurrency,
                    r.CurrencyCode,
                    r.Invoice!.StoreCurrencyCode
                })
                .ToListAsync(ct));

            var returnedSales = await ReturnedSales.LoadAsync(db, rows.Select(r => r.InvoiceId), ct, separateGiftCards: true);
            foreach (var refund in rows)
            {
                var (amount, inStoreCurrency) = returnedSales.Get(refund.Id, refund.Amount, refund.AmountInStoreCurrency, refund.StoreCurrencyCode);
                Add(new RefundPaymentRow(refund.InvoiceId, amount, inStoreCurrency, refund.CurrencyCode));
            }

            await AddGiftCardsAsync(chunkIds);
        }

        return result;

        void Add(RefundPaymentRow row)
        {
            if (!result.TryGetValue(row.InvoiceId, out var list))
            {
                list = [];
                result[row.InvoiceId] = list;
            }

            list.Add(row);
        }

        async Task AddGiftCardsAsync(List<Guid> ids)
        {
            var giftCards = await SoldGiftCards.LoadAsync(db, db.Invoices.Where(i => ids.Contains(i.Id)), ct);
            var idsWithGiftCards = ids.Where(giftCards.HasCards).ToList();
            if (idsWithGiftCards.Count == 0)
            {
                return;
            }

            var invoices = await db.Invoices
                .AsNoTracking()
                .Where(i => idsWithGiftCards.Contains(i.Id))
                .Select(i => new { i.Id, i.SubTotal, i.SubTotalInStoreCurrency, i.StoreCurrencyCode, i.CurrencyCode })
                .ToListAsync(ct);
            foreach (var invoice in invoices)
            {
                var amounts = giftCards.Get(invoice.Id, invoice.SubTotal, invoice.SubTotalInStoreCurrency, invoice.StoreCurrencyCode);
                Add(new RefundPaymentRow(
                    invoice.Id,
                    amounts.Paid,
                    amounts.PaidInStoreCurrency,
                    invoice.CurrencyCode,
                    giftCards.IsOnlyCards(invoice.Id, invoice.SubTotal)));
            }
        }
    }

    /// <summary>
    /// Fast existence check for whether any active invoice in the scoped query has an amount that is not spend: a successful
    /// refund or chargeback, store credit for a return, or a gift card.
    /// </summary>
    internal static async Task<bool> HasAnyRefundsOnInvoicesAsync(
        MerchelloDbContext db,
        IQueryable<Invoice> activeInvoices,
        CancellationToken ct)
    {
        return await (from p in db.Payments.AsNoTracking()
                join i in activeInvoices on p.InvoiceId equals i.Id
                where p.PaymentSuccess &&
                      (p.PaymentType == PaymentType.Refund ||
                       p.PaymentType == PaymentType.PartialRefund ||
                       p.PaymentType == PaymentType.Chargeback)
                select p.Id).AnyAsync(ct) ||
            await (from r in QueryStoreCredits(db)
                join i in activeInvoices on r.InvoiceId equals i.Id
                select r.Id).AnyAsync(ct) ||
            await (from line in db.LineItems.AsNoTracking()
                join o in db.Orders on line.OrderId equals o.Id
                join i in activeInvoices on o.InvoiceId equals i.Id
                where line.LineItemType == LineItemType.GiftCard && line.Quantity > 0
                select line.Id).AnyAsync(ct);
    }

    private static IQueryable<Return> QueryStoreCredits(MerchelloDbContext db) =>
        db.Returns
            .AsNoTracking()
            .Where(r => r.Status == ReturnStatus.Completed &&
                        r.DateCompleted.HasValue &&
                        r.GiftCardId.HasValue &&
                        !r.RefundPaymentId.HasValue);
}
