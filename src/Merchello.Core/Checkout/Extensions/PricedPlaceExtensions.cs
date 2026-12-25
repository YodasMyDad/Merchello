using Merchello.Core.Shared.Models;

namespace Merchello.Core.Checkout.Extensions;

/// <summary>
/// Tells whether a basket is still priced for the same place. A basket without a country is priced for the default
/// country, and one without a currency in the store's currency, so naming those changes nothing.
/// </summary>
internal static class PricedPlaceExtensions
{
    public static bool IsSameCountry(this MerchelloSettings settings, string? countryCode, string? otherCountryCode)
    {
        var defaultCountry = OrDefault(settings.DefaultShippingCountry, Constants.FallbackCountryCode);
        return IsSame(OrDefault(countryCode, defaultCountry), OrDefault(otherCountryCode, defaultCountry));
    }

    public static bool IsSameCurrency(this MerchelloSettings settings, string? currencyCode, string? otherCurrencyCode) =>
        IsSame(OrDefault(currencyCode, settings.StoreCurrencyCode), OrDefault(otherCurrencyCode, settings.StoreCurrencyCode));

    private static string OrDefault(string? code, string defaultCode) => string.IsNullOrWhiteSpace(code) ? defaultCode : code.Trim();

    private static bool IsSame(string code, string otherCode) => string.Equals(code, otherCode, StringComparison.OrdinalIgnoreCase);
}
