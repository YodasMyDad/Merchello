using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;

namespace Merchello.Widgets;

/// <summary>
/// Works out what a product page shows for a Google automatic discount. The basket uses the same rule: the shopper pays
/// the price Google signed, or the shop's own price when that is lower.
/// </summary>
public static class GoogleAutoDiscountDisplay
{
    /// <summary>
    /// The signed price in the currency of the page. Null when there is none, or no exchange rate: use the percentage then.
    /// </summary>
    public static async Task<decimal?> GetSignedPriceAsync(
        GoogleAutoDiscountActiveDto discount,
        ProductDisplayPrice productPrice,
        StorefrontDisplayContext displayContext,
        IExchangeRateCache exchangeRateCache,
        ICurrencyService currencyService,
        CancellationToken ct = default)
    {
        if (discount.DiscountedPrice <= 0m)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(discount.CurrencyCode) ||
            string.Equals(discount.CurrencyCode, productPrice.CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return discount.DiscountedPrice;
        }

        var presentmentToStoreRate = string.Equals(discount.CurrencyCode, displayContext.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase)
            ? 1m
            : await exchangeRateCache.GetRateAsync(discount.CurrencyCode, displayContext.StoreCurrencyCode, ct);
        if (presentmentToStoreRate is not > 0m)
        {
            return null;
        }

        var signedInStoreCurrency = discount.DiscountedPrice * presentmentToStoreRate.Value;
        var displayPrice = signedInStoreCurrency * displayContext.ExchangeRate;
        return currencyService.Round(displayPrice, productPrice.CurrencyCode);
    }

    /// <summary>
    /// The price to show. Equal to <paramref name="price"/> when the discount does not make the product cheaper.
    /// </summary>
    public static decimal GetPrice(decimal price, decimal? signedPrice, int discountPercentage, string currencyCode, ICurrencyService currencyService) =>
        signedPrice.HasValue
            ? Math.Min(price, signedPrice.Value)
            : currencyService.Round(price * (1m - (Math.Clamp(discountPercentage, 0, 100) / 100m)), currencyCode);

    /// <summary>
    /// The whole percentage to show next to a lowered price.
    /// </summary>
    public static int GetPercentage(decimal price, decimal loweredPrice) =>
        price > loweredPrice && price > 0m
            ? Math.Max(1, (int)Math.Round((1m - (loweredPrice / price)) * 100m, MidpointRounding.AwayFromZero))
            : 0;
}
