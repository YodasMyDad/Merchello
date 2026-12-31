using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// The gift cards that customers bought. The totals of an invoice include them, but a sold card is no sale: the order that is
/// paid with the card is. A report takes them out of the totals and shows them on their own, at what was paid for them: a
/// discount on a card is a discount on the card, not on the sales.
/// </summary>
internal sealed class SoldGiftCards
{
    private const int SqlInClauseChunkSize = 500;

    // The number of decimals of a currency does not depend on any setting.
    private static readonly CurrencyService Currencies = new(Options.Create(new MerchelloSettings()));

    private readonly Dictionary<Guid, List<Line>> _lines = [];

    /// <param name="Price">What the cards of this line cost before discounts. A card has no tax.</param>
    /// <param name="Paid">What was paid for them.</param>
    /// <param name="Quantity">The number of cards.</param>
    /// <param name="CurrencyCode">The currency of the invoice.</param>
    private readonly record struct Line(decimal Price, decimal Paid, int Quantity, string CurrencyCode)
    {
        public bool IsPaidPriceOfSome(decimal amount)
        {
            var cards = Paid > 0m ? Math.Round(amount * Quantity / Paid) : 0m;
            return cards >= 1m && cards <= Quantity && Currencies.Round(Paid * cards / Quantity, CurrencyCode) == amount;
        }
    }

    private SoldGiftCards()
    {
    }

    public static SoldGiftCards None { get; } = new();

    public static async Task<SoldGiftCards> LoadAsync(MerchelloDbContext db, IQueryable<Invoice> invoices, CancellationToken ct)
    {
        var lines = await (
                from line in db.LineItems.AsNoTracking()
                join order in db.Orders on line.OrderId equals order.Id
                join invoice in invoices on order.InvoiceId equals invoice.Id
                where line.LineItemType == LineItemType.GiftCard && line.Quantity > 0
                select new { order.InvoiceId, invoice.SubTotal, invoice.Discount, invoice.CurrencyCode, invoice.PricesIncludeTax, line.Id, line.Amount, line.Quantity })
            .ToListAsync(ct);

        var result = new SoldGiftCards();
        foreach (var chunk in lines.Where(l => l.Amount > 0m).GroupBy(l => l.InvoiceId).Chunk(SqlInClauseChunkSize))
        {
            var discountedIds = chunk.Where(i => i.First().Discount > 0m).Select(i => i.Key).ToList();
            var linesOfDiscounted = (discountedIds.Count == 0
                    ? []
                    : await (
                            from line in db.LineItems.AsNoTracking()
                            join order in db.Orders on line.OrderId equals order.Id
                            where discountedIds.Contains(order.InvoiceId)
                            select new { order.InvoiceId, Line = line })
                        .ToListAsync(ct))
                .ToLookup(l => l.InvoiceId, l => l.Line);
            foreach (var invoice in chunk)
            {
                var (subTotal, discount) = (invoice.First().SubTotal, invoice.First().Discount);
                var goods = linesOfDiscounted[invoice.Key]
                    .Where(l => LineItemTaxBasisExtensions.IsPricedLine(l) || l.LineItemType == LineItemType.GiftCard)
                    .ToList();
                var discounts = linesOfDiscounted[invoice.Key].Where(l => l.LineItemType == LineItemType.Discount).ToList();
                var goodsDiscounts = discounts.Where(d => !d.IsShippingDiscount() && !d.IsPaymentFeeDiscount()).ToList();
                var otherDiscount = discounts.Except(goodsDiscounts).Sum(GetAmount);

                // A discount of one line is in the terms of that line, which may be without tax when the invoice is with tax.
                var ofOneLine = goodsDiscounts
                    .Where(d => d.GetParentLineItemId().HasValue || !string.IsNullOrEmpty(d.DependantLineItemSku))
                    .Select(d => (Discount: d, Line: LineItemTaxCalculationExtensions.FindLinkedItem(d, goods)))
                    .Select(d => (LineId: d.Line?.Id, Amount: Currencies.Round(
                        d.Discount.ToContainerDiscountAmount(GetAmount(d.Discount), d.Line, invoice.First().PricesIncludeTax),
                        invoice.First().CurrencyCode)))
                    .ToList();
                var discountOfLines = ofOneLine.Sum(d => d.Amount);

                // What is left is a discount on the whole order. The cards take their share of it.
                var share = subTotal > discountOfLines
                    ? Math.Clamp((discount - otherDiscount - discountOfLines) / (subTotal - discountOfLines), 0m, 1m)
                    : 0m;
                result._lines[invoice.Key] = invoice
                    .Select(l =>
                    {
                        var price = l.Amount * l.Quantity;
                        var ownDiscount = ofOneLine.Where(d => d.LineId == l.Id).Sum(d => d.Amount);
                        return new Line(price, Currencies.Round(Math.Max(0m, price - ownDiscount) * (1m - share), l.CurrencyCode), l.Quantity, l.CurrencyCode);
                    })
                    .ToList();
            }
        }

        return result;

        static decimal GetAmount(LineItem discount) => Math.Abs(discount.Amount * Math.Max(1, discount.Quantity));
    }

    /// <summary>
    /// What the cards of an invoice are of its totals.
    /// </summary>
    /// <param name="invoiceId">The invoice.</param>
    /// <param name="subTotal">The subtotal of the invoice, before discounts. The cards are a part of it.</param>
    /// <param name="subTotalInStoreCurrency">The same subtotal in the store currency, when it was stored.</param>
    /// <param name="storeCurrencyCode">The currency to round that amount in.</param>
    public Amounts Get(
        Guid invoiceId,
        decimal subTotal,
        decimal? subTotalInStoreCurrency,
        string? storeCurrencyCode)
    {
        var price = _lines.TryGetValue(invoiceId, out var lines) ? Math.Min(lines.Sum(l => l.Price), Math.Max(0m, subTotal)) : 0m;
        if (price == 0m)
        {
            return new Amounts(0m, 0m, 0m, 0m);
        }

        // As a share of the subtotal, so that nothing is left of an invoice with only cards
        var paid = Math.Min(price, GetTotal(invoiceId));
        return subTotalInStoreCurrency.HasValue
            ? new Amounts(price, paid, ToStoreCurrency(price), ToStoreCurrency(paid))
            : new Amounts(price, paid, null, null);

        decimal ToStoreCurrency(decimal amount) =>
            Currencies.Round(subTotalInStoreCurrency.GetValueOrDefault() * amount / subTotal, storeCurrencyCode ?? string.Empty);
    }

    /// <summary>
    /// What was paid for the cards of an invoice.
    /// </summary>
    public decimal GetTotal(Guid invoiceId) =>
        _lines.TryGetValue(invoiceId, out var lines) ? lines.Sum(l => l.Paid) : 0m;

    /// <summary>
    /// Whether an invoice has gift cards that cost something.
    /// </summary>
    public bool HasCards(Guid invoiceId) => _lines.ContainsKey(invoiceId);

    /// <summary>
    /// Whether an invoice has nothing but gift cards.
    /// </summary>
    public bool IsOnlyCards(Guid invoiceId, decimal subTotal) =>
        _lines.TryGetValue(invoiceId, out var lines) && lines.Sum(l => l.Price) >= subTotal;

    /// <summary>
    /// Whether an amount is what was paid for some or all cards of an invoice: a number of cards of one line, or all cards.
    /// </summary>
    public bool IsPriceOfCards(Guid invoiceId, decimal amount) =>
        _lines.TryGetValue(invoiceId, out var lines) &&
        (amount == GetTotal(invoiceId) || lines.Any(l => l.IsPaidPriceOfSome(amount)));

    /// <param name="Price">The part of the subtotal, before discounts.</param>
    /// <param name="Paid">The part of the total.</param>
    /// <param name="PriceInStoreCurrency">The same price in the store currency, when the invoice has it.</param>
    /// <param name="PaidInStoreCurrency">The same payment in the store currency, when the invoice has it.</param>
    public readonly record struct Amounts(decimal Price, decimal Paid, decimal? PriceInStoreCurrency, decimal? PaidInStoreCurrency)
    {
        /// <summary>The part of the discount.</summary>
        public decimal Discount => Price - Paid;

        /// <summary>The same discount in the store currency, when the invoice has it.</summary>
        public decimal? DiscountInStoreCurrency => PriceInStoreCurrency - PaidInStoreCurrency;
    }
}
