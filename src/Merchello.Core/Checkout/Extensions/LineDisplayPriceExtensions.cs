using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;

namespace Merchello.Core.Checkout.Extensions;

/// <summary>
/// The price of a basket line in the shopper's currency, in the rounding steps of the order.
/// </summary>
internal static class LineDisplayPriceExtensions
{
    /// <summary>
    /// The price of some units: convert, round, multiply, then add the tax or take it off and round again.
    /// </summary>
    public static decimal GetDisplayPrice(
        this LineItem lineItem,
        int quantity,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService)
    {
        var price = lineItem.GetPriceInDisplayCurrency(displayContext, currencyService) * quantity;

        // The home tax in this price is replaced by the destination's, as the totals count it
        if (lineItem.GetReplacedHomeTaxRate().HasValue)
        {
            var amount = lineItem.ToDestinationAmount(price, currencyService, displayContext.CurrencyCode);
            return displayContext.CatalogPricesIncludeTax || displayContext.DisplayPricesIncTax
                ? amount
                : currencyService.Round(amount / LineItemTaxBasisExtensions.GetTaxFactor(lineItem.LineItemType, lineItem.IsTaxable, lineItem.TaxRate), displayContext.CurrencyCode);
        }

        // A basket whose prices include tax always shows them that way
        var isShownWithTax = displayContext.DisplayPricesIncTax || displayContext.CatalogPricesIncludeTax;
        var hasTax = lineItem.GetPricesIncludeTax(displayContext.CatalogPricesIncludeTax);
        if (isShownWithTax == hasTax)
        {
            return price;
        }

        var taxFactor = LineItemTaxBasisExtensions.GetTaxFactor(lineItem.LineItemType, lineItem.IsTaxable, lineItem.TaxRate);
        return currencyService.Round(isShownWithTax ? price * taxFactor : price / taxFactor, displayContext.CurrencyCode);
    }

    /// <summary>
    /// The price of one unit in the shopper's currency, with or without tax as the line has it.
    /// </summary>
    public static decimal GetPriceInDisplayCurrency(
        this LineItem lineItem,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService) =>
        currencyService.Round(
            lineItem.HasMatchingPresentmentOverride(displayContext.CurrencyCode)
                ? lineItem.PresentmentUnitPriceOverride!.Value
                : lineItem.Amount * displayContext.ExchangeRate,
            displayContext.CurrencyCode);
}
