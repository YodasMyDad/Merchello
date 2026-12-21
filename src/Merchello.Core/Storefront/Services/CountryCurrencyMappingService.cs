using Merchello.Core.Storefront.Services.Interfaces;

namespace Merchello.Core.Storefront.Services;

/// <summary>
/// Default implementation of country-to-currency mapping.
/// </summary>
public class CountryCurrencyMappingService : ICountryCurrencyMappingService
{
    private static readonly Dictionary<string, string> CountryCurrencyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        // North America
        ["US"] = "USD",
        ["CA"] = "CAD",
        ["MX"] = "MXN",

        // Europe - Eurozone (including Croatia 2023, Bulgaria 2026, microstates & EUR territories)
        ["DE"] = "EUR",
        ["FR"] = "EUR",
        ["IT"] = "EUR",
        ["ES"] = "EUR",
        ["NL"] = "EUR",
        ["BE"] = "EUR",
        ["AT"] = "EUR",
        ["PT"] = "EUR",
        ["IE"] = "EUR",
        ["FI"] = "EUR",
        ["GR"] = "EUR",
        ["LU"] = "EUR",
        ["SK"] = "EUR",
        ["SI"] = "EUR",
        ["EE"] = "EUR",
        ["LV"] = "EUR",
        ["LT"] = "EUR",
        ["CY"] = "EUR",
        ["MT"] = "EUR",
        ["HR"] = "EUR",
        ["BG"] = "EUR",
        ["AD"] = "EUR",
        ["MC"] = "EUR",
        ["SM"] = "EUR",
        ["VA"] = "EUR",
        ["ME"] = "EUR",
        ["XK"] = "EUR",
        ["AX"] = "EUR",
        ["BL"] = "EUR",
        ["GF"] = "EUR",
        ["GP"] = "EUR",
        ["MF"] = "EUR",
        ["MQ"] = "EUR",
        ["PM"] = "EUR",
        ["RE"] = "EUR",
        ["YT"] = "EUR",

        // Europe - Non-Eurozone (including UK Crown Dependencies & European territories)
        ["GB"] = "GBP",
        ["GG"] = "GBP",
        ["JE"] = "GBP",
        ["IM"] = "GBP",
        ["GI"] = "GBP",
        ["FK"] = "GBP",
        ["SH"] = "GBP",
        ["CH"] = "CHF",
        ["LI"] = "CHF",
        ["SE"] = "SEK",
        ["NO"] = "NOK",
        ["DK"] = "DKK",
        ["FO"] = "DKK",
        ["GL"] = "DKK",
        ["IS"] = "ISK",
        ["PL"] = "PLN",
        ["CZ"] = "CZK",
        ["HU"] = "HUF",
        ["RO"] = "RON",
        ["TR"] = "TRY",
        ["UA"] = "UAH",
        ["RS"] = "RSD",
        ["BA"] = "BAM",
        ["MK"] = "MKD",
        ["AL"] = "ALL",
        ["MD"] = "MDL",
        ["GE"] = "GEL",
        ["BY"] = "BYN",
        ["AM"] = "AMD",
        ["AZ"] = "AZN",

        // Asia Pacific
        ["JP"] = "JPY",
        ["CN"] = "CNY",
        ["AU"] = "AUD",
        ["CC"] = "AUD",
        ["CX"] = "AUD",
        ["NF"] = "AUD",
        ["NZ"] = "NZD",
        ["CK"] = "NZD",
        ["NU"] = "NZD",
        ["TK"] = "NZD",
        ["KR"] = "KRW",
        ["IN"] = "INR",
        ["SG"] = "SGD",
        ["HK"] = "HKD",
        ["TW"] = "TWD",
        ["TH"] = "THB",
        ["MY"] = "MYR",
        ["ID"] = "IDR",
        ["PH"] = "PHP",
        ["VN"] = "VND",

        // Middle East
        ["AE"] = "AED",
        ["SA"] = "SAR",
        ["IL"] = "ILS",
        ["QA"] = "QAR",
        ["KW"] = "KWD",
        ["BH"] = "BHD",
        ["OM"] = "OMR",

        // South America
        ["BR"] = "BRL",
        ["AR"] = "ARS",
        ["CL"] = "CLP",
        ["CO"] = "COP",
        ["PE"] = "PEN",

        // Africa
        ["ZA"] = "ZAR",
        ["NG"] = "NGN",
        ["EG"] = "EGP",
        ["KE"] = "KES",
        ["MA"] = "MAD"
    };

    public string GetCurrencyForCountry(string countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
            return "USD";

        return CountryCurrencyMap.TryGetValue(countryCode.Trim().ToUpperInvariant(), out var currency)
            ? currency
            : "USD";
    }
}
