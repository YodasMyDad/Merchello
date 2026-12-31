using Merchello.Core.Checkout.Models;
using Merchello.Core.Storefront.Services.Interfaces;

namespace Merchello.Core.Storefront.Helpers;

internal static class BasketStorefrontExtensions
{
    /// <summary>
    /// Shows the storefront in the delivery country and the currency of a basket, which is the currency of the charge.
    /// Setting only the country also sets the usual currency of that country, and a market can sell in another one.
    /// </summary>
    public static void ShowInCountryAndCurrencyOf(this IStorefrontContextService storefrontContext, Basket basket)
    {
        var address = basket.ShippingAddress;
        if (!string.IsNullOrWhiteSpace(address?.CountryCode))
        {
            storefrontContext.SetShippingCountry(address.CountryCode, address.CountyState?.RegionCode, basket.Currency);
        }
        else if (!string.IsNullOrWhiteSpace(basket.Currency))
        {
            storefrontContext.SetCurrency(basket.Currency);
        }
    }
}
