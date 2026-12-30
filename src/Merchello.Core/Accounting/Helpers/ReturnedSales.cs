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
/// <para>
/// A report that does not count sold gift cards as sales asks for them on their own. Refunds do not say what they were for:
/// a return is always for goods, a refund of exactly what was paid for cards is for these cards, and any other one is for
/// the goods first.
/// </para>
/// </summary>
internal sealed class ReturnedSales
{
    private const int SqlInClauseChunkSize = 500;

    // The number of decimals of a currency does not depend on any setting.
    private static readonly CurrencyService Currencies = new(Options.Create(new MerchelloSettings()));

    private readonly Dictionary<Guid, Part> _parts = [];
    private readonly Dictionary<Guid, Part> _partsByReturn = [];
    private readonly Dictionary<Guid, decimal> _giftCardsByInvoice = [];

    /// <param name="Id">The refund payment, or the return when it was settled with store credit.</param>
    /// <param name="ReturnId">The return that this refund belongs to.</param>
    private readonly record struct Refund(Guid Id, decimal Amount, DateTime Date, Guid? ReturnId = null, bool IsDispute = false);

    /// <param name="Refunded">What was refunded, in the currency of the invoice.</param>
    /// <param name="Returned">The part of it that takes back a sale.</param>
    /// <param name="GiftCards">The part of it that takes back sold gift cards.</param>
    private readonly record struct Part(decimal Refunded, decimal Returned, decimal GiftCards = 0m);

    /// <summary>
    /// Works out the refunds of these invoices, from all payments that they have, also those outside the period of a report.
    /// </summary>
    /// <param name="db">The database.</param>
    /// <param name="invoiceIds">The invoices.</param>
    /// <param name="ct">Cancels the work.</param>
    /// <param name="separateGiftCards">
    /// True when sold gift cards are not in the sales of the report. Refunds of them are then not in <see cref="Get"/> but in
    /// <see cref="GetGiftCards"/>.
    /// </param>
    public static async Task<ReturnedSales> LoadAsync(
        MerchelloDbContext db,
        IEnumerable<Guid> invoiceIds,
        CancellationToken ct,
        bool separateGiftCards = false)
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

            var giftCards = separateGiftCards
                ? await SoldGiftCards.LoadAsync(db, db.Invoices.Where(i => ids.Contains(i.Id)), ct)
                : SoldGiftCards.None;

            // Without money above the total and without gift cards there is nothing to work out
            var changed = payments
                .GroupBy(p => p.InvoiceId)
                .Select(g => new
                {
                    InvoiceId = g.Key,
                    g.First().InvoiceTotal,
                    Excess = g.Where(p => p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Captured).Sum(p => p.Amount) - g.First().InvoiceTotal,
                    Refunds = g.Where(p => p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund or PaymentType.Chargeback).ToList()
                })
                .Where(i => i.Excess > 0m || giftCards.GetTotal(i.InvoiceId) > 0m)
                .ToList();
            if (changed.Count == 0)
            {
                continue;
            }

            var changedIds = changed.Select(i => i.InvoiceId).ToList();
            var returns = (await db.Returns
                    .AsNoTracking()
                    .Where(r => changedIds.Contains(r.InvoiceId))
                    .Select(r => new { r.Id, r.InvoiceId, r.Status, r.RefundPaymentId, r.GiftCardId, r.RefundAmount, r.DateCompleted })
                    .ToListAsync(ct))
                .ToLookup(r => r.InvoiceId);
            foreach (var invoice in changed)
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
                result.Add(invoice.InvoiceId, invoice.InvoiceTotal, Math.Max(0m, invoice.Excess), refunds.Concat(storeCredits), giftCards);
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
    /// The part of a refund that takes back sold gift cards, with the sign of the refund.
    /// </summary>
    public (decimal Amount, decimal? AmountInStoreCurrency) GetGiftCards(Guid refundId, decimal amount, decimal? amountInStoreCurrency, string? storeCurrencyCode)
    {
        if (!_parts.TryGetValue(refundId, out var part) || part.GiftCards == 0m)
        {
            return (0m, 0m);
        }

        // What is not for a sale and not above the total. Rounded this way, both parts add up to the refund.
        var withoutGiftCards = part with { Returned = part.Refunded - part.GiftCards };
        return (
            Math.Sign(amount) * part.GiftCards,
            amountInStoreCurrency is { } stored ? stored - Scale(stored, withoutGiftCards, storeCurrencyCode) : null);
    }

    /// <summary>
    /// The part of the total of an invoice that is for gift cards, before refunds.
    /// </summary>
    public decimal GetGiftCardsOfInvoice(Guid invoiceId) => _giftCardsByInvoice.GetValueOrDefault(invoiceId);

    /// <summary>
    /// The part of an amount of a return that takes back a sale, for example what one of its lines refunded.
    /// </summary>
    public decimal GetForReturn(Guid returnId, decimal amount, string? currencyCode) =>
        _partsByReturn.TryGetValue(returnId, out var part) && part.Returned != part.Refunded
            ? Scale(amount, part, currencyCode)
            : amount;

    private static decimal Scale(decimal amount, Part part, string? currencyCode) =>
        Currencies.Round(amount * part.Returned / part.Refunded, currencyCode ?? string.Empty);

    /// <param name="invoiceId">The invoice.</param>
    /// <param name="total">The invoice total, with the gift cards.</param>
    /// <param name="excess">What was paid above the invoice total, before refunds.</param>
    /// <param name="refunds">All refunds of the invoice.</param>
    /// <param name="giftCards">The gift cards that count on their own.</param>
    private void Add(Guid invoiceId, decimal total, decimal excess, IEnumerable<Refund> refunds, SoldGiftCards giftCards)
    {
        var sorted = refunds
            .Where(r => r.Amount > 0m)
            .OrderBy(r => r.IsDispute ? 2 : r.ReturnId.HasValue ? 1 : 0)
            .ThenBy(r => r.Date)
            .ThenBy(r => r.Id)
            .ToList();
        var left = excess;
        foreach (var refund in sorted)
        {
            var aboveTotal = Math.Min(left, refund.Amount);
            left -= aboveTotal;
            _parts[refund.Id] = new Part(refund.Amount, refund.Amount - aboveTotal);
        }

        SplitOffGiftCards(invoiceId, total, sorted, giftCards);
        foreach (var refund in sorted)
        {
            if (refund.ReturnId is { } returnId)
            {
                var part = _parts[refund.Id];
                var sum = _partsByReturn.GetValueOrDefault(returnId);
                _partsByReturn[returnId] = new Part(sum.Refunded + part.Refunded, sum.Returned + part.Returned);
            }
        }
    }

    private void SplitOffGiftCards(Guid invoiceId, decimal total, List<Refund> refunds, SoldGiftCards giftCards)
    {
        var cardsLeft = Math.Min(giftCards.GetTotal(invoiceId), Math.Max(0m, total));
        if (cardsLeft == 0m)
        {
            return;
        }

        _giftCardsByInvoice[invoiceId] = cardsLeft;

        // A return can only be for goods, so it comes first
        var goodsLeft = total - cardsLeft;
        foreach (var refund in refunds.OrderBy(r => r.ReturnId.HasValue ? 0 : 1).ThenBy(r => r.Date).ThenBy(r => r.Id))
        {
            var part = _parts[refund.Id];
            var isForCards = !refund.ReturnId.HasValue && part.Returned != goodsLeft && giftCards.IsPriceOfCards(invoiceId, part.Returned);
            var cards = Math.Min(cardsLeft, isForCards ? part.Returned : Math.Max(0m, part.Returned - goodsLeft));
            cardsLeft -= cards;
            goodsLeft = Math.Max(0m, goodsLeft - (part.Returned - cards));
            _parts[refund.Id] = part with { Returned = part.Returned - cards, GiftCards = cards };
        }
    }
}
