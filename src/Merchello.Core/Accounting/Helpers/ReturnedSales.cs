using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// How much of every refund takes back a sale. When staff lower an order that was paid, the invoice total goes down, and
/// the refund that follows only gives back money above that total. Such money is no sale any more, so a report that starts
/// from the invoice total must not subtract it again. For an invoice, all refunds together take back:
/// <code>refunded - (paid - invoice total, when more was paid than the total)</code>
/// The money above the total is used up in this order, oldest first within each group:
/// <list type="number">
/// <item>refunds that staff or the gateway made: how a lowered order is paid back;</item>
/// <item>refunds and store credit of a return: goods came back, so these are only used when money is left;</item>
/// <item>lost disputes.</item>
/// </list>
/// Every refund keeps its own date, so it still counts in the period in which it was made.
/// </summary>
internal sealed class ReturnedSales
{
    private const int SqlInClauseChunkSize = 500;

    // The number of decimals of a currency does not depend on any setting.
    private static readonly CurrencyService Currencies = new(Options.Create(new MerchelloSettings()));

    private readonly Dictionary<Guid, Part> _parts = [];
    private readonly Dictionary<Guid, Part> _partsByReturn = [];

    /// <param name="Id">The refund payment, or the return when it was settled with store credit.</param>
    /// <param name="ReturnId">The return that this refund belongs to.</param>
    private readonly record struct Refund(Guid Id, decimal Amount, DateTime Date, Guid? ReturnId = null, bool IsDispute = false);

    /// <param name="Refunded">What was refunded, in the currency of the invoice.</param>
    /// <param name="Returned">The part of it that takes back a sale.</param>
    private readonly record struct Part(decimal Refunded, decimal Returned);

    /// <summary>
    /// Works out the refunds of these invoices, from all payments that they have, also those outside the period of a report.
    /// </summary>
    public static async Task<ReturnedSales> LoadAsync(MerchelloDbContext db, IEnumerable<Guid> invoiceIds, CancellationToken ct)
    {
        var result = new ReturnedSales();
        foreach (var chunk in invoiceIds.Distinct().Chunk(SqlInClauseChunkSize))
        {
            var ids = chunk.ToList();
            var payments = await db.Payments
                .AsNoTracking()
                .Where(p => ids.Contains(p.InvoiceId) && p.PaymentSuccess)
                .Select(p => new { p.Id, p.InvoiceId, p.PaymentType, p.CaptureStatus, p.Amount, p.DateCreated, p.IdempotencyKey, InvoiceTotal = p.Invoice.Total })
                .ToListAsync(ct);

            // Without money above the total there is nothing to work out
            var overpaid = payments
                .GroupBy(p => p.InvoiceId)
                .Select(g => new
                {
                    InvoiceId = g.Key,
                    Excess = g.Where(p => p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Captured).Sum(p => p.Amount) - g.First().InvoiceTotal,
                    Refunds = g.Where(p => p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund or PaymentType.Chargeback).ToList()
                })
                .Where(i => i.Excess > 0m)
                .ToList();
            if (overpaid.Count == 0)
            {
                continue;
            }

            var overpaidIds = overpaid.Select(i => i.InvoiceId).ToList();
            var returns = (await db.Returns
                    .AsNoTracking()
                    .Where(r => overpaidIds.Contains(r.InvoiceId))
                    .Select(r => new { r.Id, r.InvoiceId, r.Status, r.RefundPaymentId, r.GiftCardId, r.RefundAmount, r.DateCompleted })
                    .ToListAsync(ct))
                .ToLookup(r => r.InvoiceId);
            foreach (var invoice in overpaid)
            {
                var refunds = invoice.Refunds.Select(p =>
                {
                    var returnId = returns[invoice.InvoiceId]
                        .FirstOrDefault(r => r.RefundPaymentId == p.Id ||
                                             p.IdempotencyKey?.StartsWith(ReturnRefundPlans.GetIdempotencyKey(r.Id, 1), StringComparison.OrdinalIgnoreCase) == true)?.Id;
                    return new Refund(p.Id, Math.Abs(p.Amount), p.DateCreated, returnId, p.PaymentType == PaymentType.Chargeback);
                });
                var storeCredits = returns[invoice.InvoiceId]
                    .Where(r => r is { Status: ReturnStatus.Completed, GiftCardId: not null, RefundPaymentId: null, DateCompleted: not null, RefundAmount: > 0m })
                    .Select(r => new Refund(r.Id, r.RefundAmount, r.DateCompleted!.Value, r.Id));
                result.Add(invoice.Excess, refunds.Concat(storeCredits));
            }
        }

        return result;
    }

    /// <summary>
    /// The part of a refund that takes back a sale, with the sign of the refund.
    /// </summary>
    /// <param name="refundId">The refund payment, or the return when it was settled with store credit.</param>
    /// <param name="amount">The refund in the currency of the invoice.</param>
    /// <param name="amountInStoreCurrency">The same refund in the store currency, when it was stored.</param>
    /// <param name="storeCurrencyCode">The currency to round that amount in.</param>
    public (decimal Amount, decimal? AmountInStoreCurrency) Get(Guid refundId, decimal amount, decimal? amountInStoreCurrency, string? storeCurrencyCode)
    {
        if (!_parts.TryGetValue(refundId, out var part) || part.Returned == part.Refunded)
        {
            return (amount, amountInStoreCurrency);
        }

        return (
            Math.Sign(amount) * part.Returned,
            amountInStoreCurrency is { } stored ? Scale(stored, part, storeCurrencyCode) : null);
    }

    /// <summary>
    /// The part of an amount of a return that takes back a sale, for example what one of its lines refunded.
    /// </summary>
    public decimal GetForReturn(Guid returnId, decimal amount, string? currencyCode) =>
        _partsByReturn.TryGetValue(returnId, out var part) && part.Returned != part.Refunded
            ? Scale(amount, part, currencyCode)
            : amount;

    private static decimal Scale(decimal amount, Part part, string? currencyCode) =>
        Currencies.Round(amount * part.Returned / part.Refunded, currencyCode ?? string.Empty);

    /// <param name="excess">What was paid above the invoice total, before refunds.</param>
    /// <param name="refunds">All refunds of the invoice.</param>
    private void Add(decimal excess, IEnumerable<Refund> refunds)
    {
        var left = excess;
        foreach (var refund in refunds
                     .Where(r => r.Amount > 0m)
                     .OrderBy(r => r.IsDispute ? 2 : r.ReturnId.HasValue ? 1 : 0)
                     .ThenBy(r => r.Date)
                     .ThenBy(r => r.Id))
        {
            var aboveTotal = Math.Min(left, refund.Amount);
            left -= aboveTotal;
            var part = new Part(refund.Amount, refund.Amount - aboveTotal);
            _parts[refund.Id] = part;
            if (refund.ReturnId is { } returnId)
            {
                var sum = _partsByReturn.GetValueOrDefault(returnId);
                _partsByReturn[returnId] = new Part(sum.Refunded + part.Refunded, sum.Returned + part.Returned);
            }
        }
    }
}
