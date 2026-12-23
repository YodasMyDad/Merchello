using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// The line prices, subtotal and discount to show for an invoice or basket. When some prices include tax and others do not, every
/// line is shown the way the totals are, so the lines add up: with tax, or without tax for a tax-exempt buyer. An
/// invoice whose prices are all of one kind is shown exactly as it is stored.
/// </summary>
internal sealed class ShownLinePrices
{
    // The number of decimals of a currency does not depend on any setting.
    private static readonly CurrencyService DefaultCurrencies = new(Options.Create(new MerchelloSettings()));

    private readonly List<LineItem> _lines;
    private readonly Dictionary<Guid, decimal> _lineTotals = [];
    private readonly bool _containerPricesIncludeTax;
    private readonly bool _shownPricesIncludeTax;
    private readonly decimal _discountRatio = 1m;
    private readonly string _currencyCode;
    private readonly ICurrencyService _currencyService;

    private ShownLinePrices(
        IEnumerable<LineItem> lineItems,
        bool containerPricesIncludeTax,
        bool isTaxExempt,
        decimal subTotal,
        decimal discount,
        decimal adjustedSubTotal,
        decimal totalShipping,
        string currencyCode,
        ICurrencyService? currencyService)
    {
        var allLines = lineItems.ToList();
        _lines = allLines
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
            .ToList();
        _containerPricesIncludeTax = containerPricesIncludeTax;
        _currencyCode = currencyCode;
        _currencyService = currencyService ?? DefaultCurrencies;
        SubTotal = subTotal;
        Discount = discount;
        IsMixed = _lines.HasMixedTaxBasis(containerPricesIncludeTax);
        _shownPricesIncludeTax = IsMixed && isTaxExempt ? false : containerPricesIncludeTax;
        if (!IsMixed)
        {
            return;
        }

        foreach (var line in _lines)
        {
            _lineTotals[line.Id] = Convert(line, line.Amount * line.Quantity);
        }

        if (!isTaxExempt)
        {
            MatchSubTotal(subTotal);
            return;
        }

        var nonProductDiscount = InvoiceTaxShippingHelper.ResolveNonProductDiscount(allLines, discount, totalShipping);
        var productDiscount = Math.Max(0m, discount - nonProductDiscount);
        if (productDiscount == 0m)
        {
            MatchSubTotal(adjustedSubTotal);
        }

        SubTotal = _lineTotals.Values.Sum();
        var shownProductDiscount = productDiscount == 0m ? 0m : Math.Max(0m, SubTotal - adjustedSubTotal);
        Discount = shownProductDiscount + nonProductDiscount;
        _discountRatio = productDiscount == 0m ? 1m : shownProductDiscount / productDiscount;
    }

    /// <summary>
    /// True when the invoice holds prices with and without tax. When false, everything is shown as it is stored.
    /// </summary>
    public bool IsMixed { get; }

    public decimal SubTotal { get; }

    public decimal Discount { get; }

    /// <param name="invoice">The invoice, with its orders and their lines.</param>
    /// <param name="currencyService">Used for rounding. Null rounds with the default settings.</param>
    /// <param name="defaultCurrencyCode">The currency when the invoice does not name one.</param>
    /// <param name="knownLines">The lines at hand when the invoice was loaded without its orders.</param>
    public static ShownLinePrices For(
        Invoice invoice,
        ICurrencyService? currencyService,
        string? defaultCurrencyCode = null,
        IEnumerable<LineItem>? knownLines = null) =>
        new(
            invoice.Orders is { Count: > 0 } ? invoice.Orders.SelectMany(o => o.LineItems ?? []) : knownLines ?? [],
            invoice.PricesIncludeTax,
            InvoiceTaxShippingHelper.IsInvoiceTaxExempt(invoice),
            invoice.SubTotal,
            invoice.Discount,
            invoice.AdjustedSubTotal,
            (invoice.Orders ?? []).Sum(o => o.ShippingCost),
            string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? defaultCurrencyCode ?? string.Empty : invoice.CurrencyCode,
            currencyService);

    /// <summary>
    /// The same for a basket, in the store's currency.
    /// </summary>
    public static ShownLinePrices For(
        Basket basket,
        bool pricesIncludeTax,
        bool isTaxExempt,
        string currencyCode,
        ICurrencyService currencyService) =>
        new(
            basket.LineItems,
            pricesIncludeTax,
            isTaxExempt,
            basket.SubTotal,
            basket.Discount,
            basket.AdjustedSubTotal,
            basket.Shipping,
            currencyCode,
            currencyService);

    /// <summary>
    /// The price of one unit.
    /// </summary>
    public decimal UnitPrice(LineItem line) => IsShownAsStored(line) ? line.Amount : Convert(line, line.Amount);

    /// <summary>
    /// The price of the whole line. Also takes a line of a shipment, which can hold part of the quantity.
    /// </summary>
    public decimal LineTotal(LineItem line) =>
        _lineTotals.TryGetValue(line.Id, out var total) && _lines.Any(li => li.Id == line.Id && li.Quantity == line.Quantity)
            ? total
            : IsShownAsStored(line) ? line.Amount * line.Quantity : Convert(line, line.Amount * line.Quantity);

    /// <summary>
    /// The amount of a discount line. Keeps its sign.
    /// </summary>
    public decimal DiscountAmount(LineItem discount, decimal amount)
    {
        if (!IsMixed || discount.IsShippingDiscount() || discount.IsPaymentFeeDiscount())
        {
            return amount;
        }

        var linkedLine = LineItemTaxCalculationExtensions.FindLinkedItem(discount, _lines);
        var shown = discount.ToContainerDiscountAmount(amount, linkedLine, _containerPricesIncludeTax) * _discountRatio;
        return shown == amount ? amount : _currencyService.Round(shown, _currencyCode);
    }

    private bool IsShownAsStored(LineItem line) =>
        line.GetPricesIncludeTax(_containerPricesIncludeTax) == _shownPricesIncludeTax;

    private decimal Convert(LineItem line, decimal amount)
    {
        if (IsShownAsStored(line))
        {
            return amount;
        }

        var taxFactor = LineItemTaxBasisExtensions.GetTaxFactor(line.LineItemType, line.IsTaxable, line.TaxRate);
        return _currencyService.Round(_shownPricesIncludeTax ? amount * taxFactor : amount / taxFactor, _currencyCode);
    }

    /// <summary>
    /// Stores can round tax per unit, per line or once per order. The lines follow whichever the subtotal used.
    /// </summary>
    private void MatchSubTotal(decimal subTotal)
    {
        var converted = _lines.Where(li => !IsShownAsStored(li)).ToList();
        var gap = subTotal - _lineTotals.Values.Sum();
        if (gap == 0m || converted.Count == 0)
        {
            return;
        }

        var perUnit = converted.ToDictionary(li => li.Id, li => Convert(li, li.Amount) * li.Quantity);
        if (perUnit.Sum(li => li.Value - _lineTotals[li.Key]) == gap)
        {
            foreach (var (lineId, total) in perUnit)
            {
                _lineTotals[lineId] = total;
            }

            return;
        }

        if (Math.Abs(gap) <= converted.Count * _currencyService.FromMinorUnits(1, _currencyCode))
        {
            var largest = converted.OrderByDescending(li => _lineTotals[li.Id]).ThenBy(li => li.Sku, StringComparer.Ordinal).First();
            _lineTotals[largest.Id] += gap;
        }
    }
}
