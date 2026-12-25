using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Accounting.Extensions;

/// <summary>
/// Tells whether the price of a line includes tax. Each line keeps this from the place its price came from, so one
/// basket or invoice can hold both kinds. Lines saved before this existed carry no answer of their own and follow
/// <c>PricesIncludeTax</c> on their basket or invoice.
/// <para>
/// A basket or invoice with both kinds counts as tax inclusive: its subtotal, discount and order discounts include tax,
/// while each line, and any discount tied to that line, stays as it was priced.
/// </para>
/// </summary>
public static class LineItemTaxBasisExtensions
{
    /// <summary>
    /// Returns true when the line's price includes tax.
    /// </summary>
    /// <param name="lineItem">The line.</param>
    /// <param name="containerPricesIncludeTax"><c>PricesIncludeTax</c> of the line's basket or invoice.</param>
    public static bool GetPricesIncludeTax(this LineItem lineItem, bool containerPricesIncludeTax) =>
        lineItem.GetOwnPricesIncludeTax() ?? containerPricesIncludeTax;

    /// <summary>
    /// Returns what the line itself records, or null when it follows its basket or invoice.
    /// </summary>
    public static bool? GetOwnPricesIncludeTax(this LineItem lineItem) =>
        ReadPricesIncludeTax(lineItem.ExtendedData);

    /// <summary>
    /// Records on the line whether its price includes tax. Call this wherever a price is set.
    /// </summary>
    public static void SetPricesIncludeTax(this LineItem lineItem, bool pricesIncludeTax) =>
        lineItem.ExtendedData[Constants.ExtendedDataKeys.LinePricesIncludeTax] = pricesIncludeTax;

    /// <summary>
    /// Copies the record from another line that supplied the price.
    /// </summary>
    internal static void CopyPricesIncludeTaxFrom(this LineItem lineItem, LineItem source)
    {
        if (source.GetOwnPricesIncludeTax() is { } pricesIncludeTax)
        {
            lineItem.SetPricesIncludeTax(pricesIncludeTax);
        }
        else
        {
            lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.LinePricesIncludeTax);
        }
    }

    /// <summary>
    /// Copies the record from the draft order line that supplied the price.
    /// </summary>
    internal static void CopyPricesIncludeTaxFrom(this LineItem lineItem, DraftOrderLineItem source)
    {
        if (ReadPricesIncludeTax(source.ExtendedData) is { } pricesIncludeTax)
        {
            lineItem.SetPricesIncludeTax(pricesIncludeTax);
        }
    }

    internal static bool? ReadPricesIncludeTax(IReadOnlyDictionary<string, object>? extendedData)
    {
        if (extendedData == null || !extendedData.TryGetValue(Constants.ExtendedDataKeys.LinePricesIncludeTax, out var raw))
        {
            return null;
        }

        return raw.UnwrapJsonElement() switch
        {
            bool value => value,
            string text when bool.TryParse(text, out var parsed) => parsed,
            _ => null
        };
    }

    /// <summary>
    /// Returns true when the basket's subtotal, discount and total are tax inclusive. Baskets saved before lines carried
    /// their own answer use what their market or price list set, then the store setting.
    /// </summary>
    /// <param name="basket">The basket, with its totals calculated.</param>
    /// <param name="storePricesIncludeTax">The store setting.</param>
    public static bool GetPricesIncludeTax(this Basket basket, bool storePricesIncludeTax) =>
        basket.LineItems.HasOwnTaxBasis()
            ? basket.LineItems.Any(li => IsPricedLine(li) && li.GetPricesIncludeTax(basket.PricesIncludeTax))
            : basket.ReadPricesIncludeTaxOverride() ??
              (basket.PricesIncludeTax || (!basket.MarketId.HasValue && storePricesIncludeTax));

    /// <summary>
    /// True when at least one line records whether its price includes tax.
    /// </summary>
    internal static bool HasOwnTaxBasis(this IEnumerable<LineItem> lineItems) =>
        lineItems.Any(li => IsPricedLine(li) && li.GetOwnPricesIncludeTax().HasValue);

    /// <summary>
    /// Returns what a market or price list set for the whole basket, or null.
    /// </summary>
    internal static bool? ReadPricesIncludeTaxOverride(this Basket basket) =>
        basket.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.PricesIncludeTaxOverride, out var raw) &&
        bool.TryParse(raw, out var pricesIncludeTax)
            ? pricesIncludeTax
            : null;

    /// <summary>
    /// Works out <c>PricesIncludeTax</c> for a basket or invoice from its lines. When that differs from
    /// <paramref name="defaultPricesIncludeTax"/>, lines without a record get the default first, so they never change meaning.
    /// </summary>
    internal static bool AlignPricesIncludeTax(this IEnumerable<LineItem> lineItems, bool defaultPricesIncludeTax)
    {
        var pricedLines = lineItems.Where(IsPricedLine).ToList();
        if (pricedLines.Count == 0)
        {
            return defaultPricesIncludeTax;
        }

        var pricesIncludeTax = pricedLines.Any(li => li.GetPricesIncludeTax(defaultPricesIncludeTax));
        if (pricesIncludeTax != defaultPricesIncludeTax)
        {
            foreach (var lineItem in pricedLines.Where(li => li.GetOwnPricesIncludeTax() == null))
            {
                lineItem.SetPricesIncludeTax(defaultPricesIncludeTax);
            }
        }

        return pricesIncludeTax;
    }

    /// <summary>
    /// True when at least one line is priced differently from its basket or invoice.
    /// </summary>
    internal static bool HasMixedTaxBasis(this IEnumerable<LineItem> lineItems, bool containerPricesIncludeTax) =>
        lineItems.Any(li => IsPricedLine(li) && li.GetPricesIncludeTax(containerPricesIncludeTax) != containerPricesIncludeTax);

    /// <summary>
    /// Works out the invoice's <c>PricesIncludeTax</c> again after lines were added or removed. While that differs from
    /// the terms in which a fixed discount on the whole order was entered, the discount is restated to be worth the same.
    /// The entered amount is kept and every restatement starts from it, so going back gives the entered amount again.
    /// </summary>
    internal static void AlignPricesIncludeTax(
        this Invoice invoice,
        IReadOnlyCollection<LineItem> lineItems,
        ICurrencyService currencyService)
    {
        var before = invoice.PricesIncludeTax;
        var after = lineItems.AlignPricesIncludeTax(before);
        invoice.PricesIncludeTax = after;

        foreach (var discount in lineItems.Where(li => li.IsFixedOrderDiscountBeforeTax()))
        {
            var (enteredAmount, enteredIncludesTax) = discount.ReadEnteredDiscount() ?? (discount.Amount, before);
            if (enteredIncludesTax == after)
            {
                discount.Restate(enteredAmount, invoice, currencyService);
                discount.SettleRestatedDiscount();
                continue;
            }

            var pricedLines = lineItems.Where(IsPricedLine).ToList();
            var totalAsEntered = pricedLines.Sum(li => li.ToContainerAmount(li.Amount * li.Quantity, enteredIncludesTax));
            var totalNow = pricedLines.Sum(li => li.ToContainerAmount(li.Amount * li.Quantity, after));
            discount.ExtendedData[Constants.ExtendedDataKeys.DiscountEnteredAmount] = enteredAmount;
            discount.ExtendedData[Constants.ExtendedDataKeys.DiscountEnteredIncludesTax] = enteredIncludesTax;
            if (totalAsEntered > 0m)
            {
                discount.Restate(enteredAmount * (totalNow / totalAsEntered), invoice, currencyService);
            }
        }
    }

    /// <summary>
    /// Limits the discounts on the whole order to what is left of the lines and gift cards, so that every discount line
    /// holds what is taken off. A fixed amount that staff entered is kept, and counts again when the order grows.
    /// </summary>
    /// <param name="lineItems">All lines of the invoice.</param>
    /// <param name="onlyDiscountIds">The only discounts to change, for an invoice that is opened and was saved before there was a limit.</param>
    internal static void CapOrderDiscounts(
        this IReadOnlyCollection<LineItem> lineItems,
        bool pricesIncludeTax,
        ICurrencyService currencyService,
        string currencyCode,
        IReadOnlySet<Guid>? onlyDiscountIds = null)
    {
        var goods = lineItems.Where(li => IsPricedLine(li) || li.LineItemType == LineItemType.GiftCard).ToList();
        var totals = goods.ToDictionary(
            li => li.Id,
            li => Math.Max(0m, currencyService.Round(li.ToContainerAmount(li.Amount * li.Quantity, pricesIncludeTax), currencyCode)));
        var discounts = lineItems
            .Where(li => li.LineItemType == LineItemType.Discount &&
                         !li.IsShippingDiscount() &&
                         !li.IsPaymentFeeDiscount() &&
                         !li.IsNonTaxReducingDiscount() &&
                         !li.NeedsAfterTaxReverseCalculation())
            .ToLookup(li => !string.IsNullOrEmpty(li.DependantLineItemSku) || li.GetParentLineItemId().HasValue);
        foreach (var discount in discounts[true])
        {
            if (LineItemTaxCalculationExtensions.FindLinkedItem(discount, goods) is { } line)
            {
                var amount = currencyService.Round(discount.ToContainerDiscountAmount(Math.Abs(discount.Amount), line, pricesIncludeTax), currencyCode);
                totals[line.Id] = Math.Max(0m, totals[line.Id] - amount);
            }
        }

        var left = totals.Values.Sum();
        foreach (var discount in discounts[false])
        {
            var amount = Math.Abs(discount.Amount);
            if (amount > left && onlyDiscountIds?.Contains(discount.Id) != false)
            {
                if (discount.IsFixedAmountDiscount() &&
                    !discount.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.DiscountId) &&
                    discount.ReadEnteredDiscount() == null)
                {
                    discount.ExtendedData[Constants.ExtendedDataKeys.DiscountEnteredAmount] = discount.Amount;
                    discount.ExtendedData[Constants.ExtendedDataKeys.DiscountEnteredIncludesTax] = pricesIncludeTax;
                }

                discount.Amount = -left;
                discount.AmountInStoreCurrency = null;
            }

            left = Math.Max(0m, left - Math.Abs(discount.Amount));
        }
    }

    /// <summary>
    /// Copies a restated order discount: its amount, and what was entered.
    /// </summary>
    internal static void CopyRestatedDiscountFrom(this LineItem discount, LineItem source)
    {
        discount.Amount = source.Amount;
        foreach (var key in new[] { Constants.ExtendedDataKeys.DiscountEnteredAmount, Constants.ExtendedDataKeys.DiscountEnteredIncludesTax })
        {
            if (source.ExtendedData.TryGetValue(key, out var value))
            {
                discount.ExtendedData[key] = value;
            }
            else
            {
                discount.ExtendedData.Remove(key);
            }
        }
    }

    /// <summary>
    /// Makes the current amount of an order discount final: it is no longer worked out from the entered amount.
    /// </summary>
    internal static void SettleRestatedDiscount(this LineItem discount)
    {
        discount.ExtendedData.Remove(Constants.ExtendedDataKeys.DiscountEnteredAmount);
        discount.ExtendedData.Remove(Constants.ExtendedDataKeys.DiscountEnteredIncludesTax);
    }

    /// <summary>
    /// True when the amount of an order discount was worked out from another amount that staff or the store entered.
    /// </summary>
    internal static bool HasEnteredDiscount(this LineItem discount) => discount.ReadEnteredDiscount().HasValue;

    private static (decimal Amount, bool IncludesTax)? ReadEnteredDiscount(this LineItem discount)
    {
        if (!discount.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountEnteredAmount, out var rawAmount) ||
            !discount.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountEnteredIncludesTax, out var rawIncludesTax) ||
            !decimal.TryParse(Convert.ToString(rawAmount.UnwrapJsonElement(), CultureInfo.InvariantCulture), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) ||
            !bool.TryParse(rawIncludesTax.UnwrapJsonElement()?.ToString(), out var includesTax))
        {
            return null;
        }

        return (amount, includesTax);
    }

    private static void Restate(this LineItem discount, decimal amount, Invoice invoice, ICurrencyService currencyService)
    {
        var restated = currencyService.Round(amount, invoice.CurrencyCode);
        if (restated == discount.Amount)
        {
            return;
        }

        if (discount.AmountInStoreCurrency.HasValue && discount.Amount != 0m)
        {
            discount.AmountInStoreCurrency = currencyService.Round(
                discount.AmountInStoreCurrency.Value * (restated / discount.Amount), invoice.StoreCurrencyCode);
        }
        else if (discount.Amount == 0m)
        {
            discount.AmountInStoreCurrency = null;
        }

        discount.Amount = restated;
    }

    private static bool IsFixedOrderDiscountBeforeTax(this LineItem lineItem)
    {
        if (lineItem.LineItemType != LineItemType.Discount ||
            !string.IsNullOrEmpty(lineItem.DependantLineItemSku) ||
            lineItem.GetParentLineItemId().HasValue ||
            lineItem.IsShippingDiscount() ||
            lineItem.IsPaymentFeeDiscount() ||
            lineItem.IsNonTaxReducingDiscount() ||
            lineItem.NeedsAfterTaxReverseCalculation())
        {
            return false;
        }

        return lineItem.IsFixedAmountDiscount();
    }

    private static bool IsFixedAmountDiscount(this LineItem lineItem) =>
        !lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var valueType) ||
        string.Equals(valueType.UnwrapJsonElement()?.ToString(), nameof(DiscountValueType.FixedAmount), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Converts an amount in the line's own terms to the terms of its basket or invoice. Not rounded.
    /// </summary>
    internal static decimal ToContainerAmount(this LineItem lineItem, decimal amount, bool containerPricesIncludeTax)
    {
        if (lineItem.GetPricesIncludeTax(containerPricesIncludeTax) == containerPricesIncludeTax)
        {
            return amount;
        }

        return containerPricesIncludeTax ? amount * lineItem.GetTaxFactor() : amount / lineItem.GetTaxFactor();
    }

    /// <summary>
    /// Converts an amount in the line's own terms to the terms of its basket or invoice. Rounded only when converted.
    /// </summary>
    internal static decimal ToContainerAmount(
        this LineItem lineItem,
        decimal amount,
        bool containerPricesIncludeTax,
        ICurrencyService currencyService,
        string currencyCode) =>
        lineItem.GetPricesIncludeTax(containerPricesIncludeTax) == containerPricesIncludeTax
            ? amount
            : currencyService.Round(lineItem.ToContainerAmount(amount, containerPricesIncludeTax), currencyCode);

    /// <summary>
    /// Converts the worth of a discount to the terms of its basket or invoice. A discount tied to a line is in that
    /// line's terms, except a fixed one taken off the price with tax. Not rounded.
    /// </summary>
    internal static decimal ToContainerDiscountAmount(
        this LineItem discount,
        decimal amount,
        LineItem? linkedItem,
        bool containerPricesIncludeTax)
    {
        if (linkedItem == null || discount.IsShippingDiscount() || discount.IsPaymentFeeDiscount())
        {
            return amount;
        }

        return discount.NeedsAfterTaxReverseCalculation() && discount.IsFixedAmountDiscount()
            ? amount
            : linkedItem.ToContainerAmount(amount, containerPricesIncludeTax);
    }

    /// <summary>
    /// Converts an amount in the terms of the basket or invoice to the line's own terms. Rounded only when converted.
    /// </summary>
    internal static decimal FromContainerAmount(
        this LineItem lineItem,
        decimal amount,
        bool containerPricesIncludeTax,
        ICurrencyService currencyService,
        string currencyCode)
    {
        if (lineItem.GetPricesIncludeTax(containerPricesIncludeTax) == containerPricesIncludeTax)
        {
            return amount;
        }

        return currencyService.Round(
            containerPricesIncludeTax ? amount / lineItem.GetTaxFactor() : amount * lineItem.GetTaxFactor(),
            currencyCode);
    }

    private static decimal GetTaxFactor(this LineItem lineItem) =>
        GetTaxFactor(lineItem.LineItemType, lineItem.IsTaxable, lineItem.TaxRate);

    /// <summary>
    /// What a price without tax is multiplied by to include it. 1 when the line has no tax.
    /// </summary>
    internal static decimal GetTaxFactor(LineItemType lineItemType, bool isTaxable, decimal taxRate) =>
        lineItemType != LineItemType.GiftCard && isTaxable && taxRate > 0m
            ? 1m + (taxRate / 100m)
            : 1m;

    internal static bool IsPricedLine(LineItem lineItem) =>
        lineItem.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon;
}
