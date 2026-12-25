using System.Collections.Frozen;
using System.Globalization;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Shared.Services;

public class CurrencyService(IOptions<MerchelloSettings> settings) : ICurrencyService
{
    private readonly record struct CurrencyLookupEntry(CultureInfo Culture, string Symbol, string EnglishName);

    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "ISK", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
    };

    private static readonly HashSet<string> ThreeDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BHD", "IQD", "JOD", "KWD", "LYD", "OMR", "TND"
    };

    // Fixed one-time startup lookup table — avoids unbounded cache growth and repeated culture scans on untrusted input.
    private static readonly FrozenDictionary<string, CurrencyLookupEntry> CurrencyLookup = BuildCurrencyLookup();
    private static readonly IReadOnlyList<CurrencyDto> SupportedCurrencies = BuildSupportedCurrencies();

    public CurrencyInfo GetCurrency(string currencyCode)
    {
        var code = NormalizeCurrencyCode(currencyCode);
        var decimals = GetDecimalPlaces(code);
        var hasEntry = CurrencyLookup.TryGetValue(code, out var entry);
        var culture = hasEntry ? entry.Culture : null;
        var symbol = hasEntry ? entry.Symbol : code;
        var symbolBefore = culture?.NumberFormat.CurrencyPositivePattern is 0 or 2;

        return new CurrencyInfo(
            Code: code,
            Symbol: symbol,
            DecimalPlaces: decimals,
            SymbolBefore: symbolBefore);
    }

    public IReadOnlyList<CurrencyDto> GetSupportedCurrencies() => SupportedCurrencies;

    public string FormatAmount(decimal amount, string currencyCode)
    {
        var currency = GetCurrency(currencyCode);
        var rounded = Round(amount, currency.Code);

        var culture = GetCulture(currency.Code);
        if (culture == null)
        {
            var isNegative = rounded < 0m;
            var formattedNumber = Math.Abs(rounded).ToString($"N{currency.DecimalPlaces}", CultureInfo.InvariantCulture);
            var sign = isNegative ? "-" : string.Empty;
            return currency.SymbolBefore
                ? $"{sign}{currency.Symbol}{formattedNumber}"
                : $"{sign}{formattedNumber}{currency.Symbol}";
        }

        var clone = (CultureInfo)culture.Clone();
        clone.NumberFormat.CurrencySymbol = currency.Symbol;
        clone.NumberFormat.CurrencyDecimalDigits = currency.DecimalPlaces;
        return rounded.ToString("C", clone);
    }

    /// <inheritdoc />
    public string FormatWithSymbol(decimal amount, string currencySymbol, int decimalPlaces = 2)
    {
        var rounded = Math.Round(amount, decimalPlaces, settings.Value.DefaultRounding);
        var isNegative = rounded < 0m;
        var formattedNumber = Math.Abs(rounded).ToString($"N{decimalPlaces}", CultureInfo.InvariantCulture);
        return isNegative
            ? $"-{currencySymbol}{formattedNumber}"
            : $"{currencySymbol}{formattedNumber}";
    }

    public decimal Round(decimal amount, string currencyCode)
    {
        var decimals = GetDecimalPlaces(currencyCode);
        return Math.Round(amount, decimals, settings.Value.DefaultRounding);
    }

    public int GetDecimalPlaces(string currencyCode)
    {
        var code = NormalizeCurrencyCode(currencyCode);
        if (ZeroDecimalCurrencies.Contains(code)) return 0;
        if (ThreeDecimalCurrencies.Contains(code)) return 3;
        return 2;
    }

    public long ToMinorUnits(decimal amount, string currencyCode)
    {
        var decimals = GetDecimalPlaces(currencyCode);
        var factor = Pow10(decimals);
        var rounded = Math.Round(amount, decimals, settings.Value.DefaultRounding);

        var scaled = rounded * factor;
        scaled = Math.Round(scaled, 0, settings.Value.DefaultRounding);
        return decimal.ToInt64(scaled);
    }

    public decimal FromMinorUnits(long minorUnits, string currencyCode)
    {
        var decimals = GetDecimalPlaces(currencyCode);
        var factor = Pow10(decimals);
        return minorUnits / factor;
    }

    /// <inheritdoc />
    public decimal ConvertToPresentmentCurrency(decimal storeCurrencyAmount, decimal exchangeRate, string presentmentCurrency)
    {
        if (exchangeRate <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(exchangeRate), exchangeRate, "Exchange rate must be greater than zero.");
        }

        // Rate is presentment → store, so divide to convert store → presentment
        // Example: $100 USD with rate 1.36 (GBP→USD) = £73.53 GBP
        // The rate is often 1 / the display rate, which decimal cannot hold exactly. Without the first rounding, exactly
        // half a yen becomes 0.4999… here while the product page, which multiplies, rounds it up.
        return Round(Math.Round(storeCurrencyAmount / exchangeRate, 12), presentmentCurrency);
    }

    private static string NormalizeCurrencyCode(string currencyCode)
        => string.IsNullOrWhiteSpace(currencyCode) ? "USD" : currencyCode.Trim().ToUpperInvariant();

    private static decimal Pow10(int decimals) => decimals switch
    {
        0 => 1m,
        1 => 10m,
        2 => 100m,
        3 => 1000m,
        4 => 10000m,
        5 => 100000m,
        6 => 1000000m,
        _ => throw new ArgumentOutOfRangeException(nameof(decimals), decimals, "Unsupported currency decimal places")
    };

    private static CultureInfo? GetCulture(string currencyCode)
        => CurrencyLookup.TryGetValue(currencyCode, out var entry) ? entry.Culture : null;

    private static FrozenDictionary<string, CurrencyLookupEntry> BuildCurrencyLookup()
    {
        var map = new Dictionary<string, CurrencyLookupEntry>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
            {
                try
                {
                    var region = new RegionInfo(culture.Name);
                    var isoCode = region.ISOCurrencySymbol;
                    if (string.IsNullOrWhiteSpace(isoCode))
                    {
                        continue;
                    }

                    if (!map.ContainsKey(isoCode))
                    {
                        var preferredCulture = CurrencySymbolHelper.GetPreferredCulture(isoCode);
                        var resolvedCulture = preferredCulture ?? culture;
                        var symbol = resolvedCulture.NumberFormat.CurrencySymbol;
                        if (string.IsNullOrWhiteSpace(symbol))
                        {
                            symbol = region.CurrencySymbol;
                        }

                        var englishName = string.IsNullOrWhiteSpace(region.CurrencyEnglishName)
                            ? isoCode
                            : region.CurrencyEnglishName;

                        map[isoCode] = new CurrencyLookupEntry(
                            resolvedCulture,
                            string.IsNullOrWhiteSpace(symbol) ? isoCode : symbol,
                            englishName);
                    }
                }
                catch
                {
                    // RegionInfo throws for some culture names - expected behavior
                }
            }
        }
        catch
        {
            // Best-effort startup table build
        }

        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<CurrencyDto> BuildSupportedCurrencies()
    {
        return CurrencyLookup
            .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kvp => new CurrencyDto
            {
                Code = kvp.Key.ToUpperInvariant(),
                Name = kvp.Value.EnglishName,
                Symbol = kvp.Value.Symbol,
                DecimalPlaces = ZeroDecimalCurrencies.Contains(kvp.Key)
                    ? 0
                    : ThreeDecimalCurrencies.Contains(kvp.Key)
                        ? 3
                        : 2
            })
            .ToList();
    }
}

