using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// The gift cards that customers bought. The totals of an invoice include them, but a sold card is no sale: the order that is
/// paid with the card is. A report takes them out of the totals and shows them on their own.
/// </summary>
internal sealed class SoldGiftCards
{
    // The number of decimals of a currency does not depend on any setting.
    private static readonly CurrencyService Currencies = new(Options.Create(new MerchelloSettings()));

    private readonly Dictionary<Guid, List<Line>> _lines = [];

    /// <param name="Price">The price of one card. It has no tax.</param>
    private readonly record struct Line(decimal Price, int Quantity);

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
                select new { order.InvoiceId, line.Amount, line.Quantity })
            .ToListAsync(ct);

        var result = new SoldGiftCards();
        foreach (var invoice in lines.Where(l => l.Amount > 0m).GroupBy(l => l.InvoiceId))
        {
            result._lines[invoice.Key] = invoice.Select(l => new Line(l.Amount, l.Quantity)).ToList();
        }

        return result;
    }

    /// <summary>
    /// What the cards of an invoice cost, in its currency and in the store currency.
    /// </summary>
    /// <param name="invoiceId">The invoice.</param>
    /// <param name="subTotal">The subtotal of the invoice. The cards are a part of it.</param>
    /// <param name="subTotalInStoreCurrency">The same subtotal in the store currency, when it was stored.</param>
    /// <param name="storeCurrencyCode">The currency to round that amount in.</param>
    public (decimal Amount, decimal? AmountInStoreCurrency) Get(
        Guid invoiceId,
        decimal subTotal,
        decimal? subTotalInStoreCurrency,
        string? storeCurrencyCode)
    {
        var amount = Math.Min(GetTotal(invoiceId), Math.Max(0m, subTotal));
        if (amount == 0m)
        {
            return (0m, 0m);
        }

        // As a share of the subtotal, so that nothing is left of an invoice with only cards
        return (amount, subTotalInStoreCurrency is { } stored ? Currencies.Round(stored * amount / subTotal, storeCurrencyCode ?? string.Empty) : null);
    }

    public decimal GetTotal(Guid invoiceId) =>
        _lines.TryGetValue(invoiceId, out var lines) ? lines.Sum(l => l.Price * l.Quantity) : 0m;

    /// <summary>
    /// Whether an amount is the price of some or all cards of an invoice: a number of cards of one price, or all cards.
    /// </summary>
    public bool IsPriceOfCards(Guid invoiceId, decimal amount) =>
        _lines.TryGetValue(invoiceId, out var lines) &&
        (amount == GetTotal(invoiceId) || lines.Any(l => amount % l.Price == 0m && amount <= l.Price * l.Quantity));
}
