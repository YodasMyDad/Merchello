using System.Globalization;
using System.Text.RegularExpressions;
using Merchello.Core.ProductFeeds.Services;

namespace Merchello.Core.DataSync.Services;

/// <summary>
/// Finds text that cannot be right, usually because a spreadsheet changed it. The import takes such a cell over as it is,
/// so this only gives a warning in the preview.
/// </summary>
internal static partial class DataSyncTextCellCheck
{
    // The number of digits of postal codes that can start with a 0
    private static readonly Dictionary<string, int> PostalCodeDigits = new(
        new (int Digits, string[] Countries)[]
        {
            (4, ["AU", "DK", "NO", "NZ", "ZA"]),
            (5, ["DE", "DZ", "EE", "ES", "FI", "FR", "GT", "HR", "IT", "KE", "KR", "LT", "MX", "MY", "PE", "PR", "SK", "TR", "UA", "US", "VA"]),
            (6, ["CN", "KZ", "RO", "SG"]),
            (7, ["JP"]),
            (8, ["BR"])
        }.SelectMany(group => group.Countries.Select(country => KeyValuePair.Create(country, group.Digits))),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What is wrong with a barcode, or null.
    /// </summary>
    public static string? FindBarcodeProblem(string barcode)
    {
        if (SpreadsheetNumberRegex().IsMatch(barcode))
        {
            return "is a number that a spreadsheet has shortened, so digits are lost. Format the column as text and enter the barcode again";
        }

        if (!barcode.All(char.IsAsciiDigit))
        {
            return null;
        }

        return barcode.Length switch
        {
            8 or 12 or 13 or 14 when !ProductFeedValueHelpers.IsValidGtin(barcode) =>
                "has a wrong check digit, so it is not a valid GTIN. Product feeds need a valid one",
            7 or 11 when ProductFeedValueHelpers.IsValidGtin($"0{barcode}") =>
                $"is a valid GTIN with a 0 in front of it, so a spreadsheet may have removed the 0 at the start. Enter 0{barcode} if that is the barcode",
            _ => null
        };
    }

    /// <summary>
    /// What is wrong with an HS code, or null. The first 6 digits are the same everywhere, and countries add up to 4 more.
    /// </summary>
    public static string? FindHsCodeProblem(string hsCode)
    {
        var digits = hsCode.Replace(".", string.Empty).Replace(" ", string.Empty).Replace("-", string.Empty);
        if (!digits.All(char.IsAsciiDigit) || digits.Length is < 4 or > 10)
        {
            return "is not an HS code. It has 6 to 10 digits, such as 6109.10";
        }

        if (digits.Length is not (5 or 7))
        {
            return null;
        }

        // 6109.10 is a number to a spreadsheet, and becomes 6109.1
        var isEndCut = hsCode.LastIndexOf('.') is >= 0 and var dot && (hsCode.Length - dot - 1) % 2 == 1;
        return $"has an odd number of digits, so a spreadsheet may have removed the 0 at the {(isEndCut ? "end" : "start")}";
    }

    /// <summary>
    /// What is wrong with a postal code, or null.
    /// </summary>
    public static string? FindPostalCodeProblem(string postalCode, string? countryCode)
    {
        // Brazil also writes 01.310-100
        var canHaveDot = string.Equals(countryCode, "BR", StringComparison.OrdinalIgnoreCase);
        if (!postalCode.Any(char.IsLetterOrDigit) ||
            !postalCode.All(c => char.IsLetterOrDigit(c) || char.IsWhiteSpace(c) || c == '〒' || (c == '.' && canHaveDot) ||
                                 char.GetUnicodeCategory(c) == UnicodeCategory.DashPunctuation))
        {
            return "is not a postal code";
        }

        return postalCode.All(char.IsAsciiDigit) &&
               PostalCodeDigits.TryGetValue(countryCode ?? string.Empty, out var digits) &&
               postalCode.Length < digits
            ? $"is too short for {countryCode!.ToUpperInvariant()}, so a spreadsheet may have removed the 0 at the start"
            : null;
    }

    [GeneratedRegex(@"^\d([.,]\d+)?E\+\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpreadsheetNumberRegex();
}
