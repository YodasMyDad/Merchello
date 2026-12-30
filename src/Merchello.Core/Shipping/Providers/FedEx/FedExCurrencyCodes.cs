using System.Collections.Frozen;

namespace Merchello.Core.Shipping.Providers.FedEx;

/// <summary>
/// FedEx has its own codes for some currencies, for example <c>UKL</c> for <c>GBP</c>. It can use either in an answer. In a
/// request the ISO code is only right for the currency of the rates; amounts need the code of FedEx.
/// </summary>
internal static class FedExCurrencyCodes
{
    private static readonly FrozenDictionary<string, string> FromIso = new Dictionary<string, string>
    {
        ["AED"] = "DHS",
        ["ARS"] = "ARN",
        ["CHF"] = "SFR",
        ["CLP"] = "CHP",
        ["DOP"] = "RDD",
        ["GBP"] = "UKL",
        ["JMD"] = "JAD",
        ["JPY"] = "JYE",
        ["KRW"] = "WON",
        ["KWD"] = "KUD",
        ["KYD"] = "CID",
        ["MXN"] = "NMP",
        ["SGD"] = "SID",
        ["TWD"] = "NTD",
        ["UYU"] = "UYP",
        ["XCD"] = "ECD"
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> ToIsoCodes =
        FromIso.ToFrozenDictionary(x => x.Value, x => x.Key, StringComparer.OrdinalIgnoreCase);

    internal static string ToFedEx(string isoCode) => FromIso.GetValueOrDefault(isoCode, isoCode);

    internal static string ToIso(string code)
    {
        var normalized = code.Trim().ToUpperInvariant();
        return ToIsoCodes.GetValueOrDefault(normalized, normalized);
    }
}
