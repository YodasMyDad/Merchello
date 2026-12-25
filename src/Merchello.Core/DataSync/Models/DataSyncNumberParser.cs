using System.Globalization;

namespace Merchello.Core.DataSync.Models;

/// <summary>
/// The one place that decides how a number in an import file is read, whatever culture wrote it.
/// <list type="bullet">
/// <item>Both separators present: the last one is the decimal separator ("1.250,00" and "1,250.00" are 1250).</item>
/// <item>One dot: always the decimal point, because Merchello and Shopify write numbers that way ("1.250" is 1.25).</item>
/// <item>One comma followed by exactly three digits: thousands ("1,250" is 1250). Any other single comma is the decimal separator ("12,50" is 12.5).</item>
/// <item>The same separator more than once, spaces and apostrophes: thousands, and the groups must have the right size.</item>
/// </list>
/// Anything else is not a number. It is reported, never guessed.
/// </summary>
public static class DataSyncNumberParser
{
    public static DataSyncParsedNumber Parse(string? raw)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return default;
        }

        var isNegative = false;
        if (text[0] is '+' or '-')
        {
            isNegative = text[0] == '-';
            text = text[1..].TrimStart();
        }
        else if (text[^1] is '+' or '-')
        {
            isNegative = text[^1] == '-';
            text = text[..^1].TrimEnd();
        }

        if (text.Length == 0 || !text.Any(char.IsAsciiDigit))
        {
            return default;
        }

        var dots = text.Count(c => c == '.');
        var commas = text.Count(c => c == ',');
        var isAmbiguous = false;
        char? decimalSeparator = null;

        if (dots > 0 && commas > 0)
        {
            decimalSeparator = text.LastIndexOf('.') > text.LastIndexOf(',') ? '.' : ',';
        }
        else if (dots == 1)
        {
            decimalSeparator = '.';
            isAmbiguous = LooksLikeThousands(text, '.');
        }
        else if (commas == 1)
        {
            isAmbiguous = LooksLikeThousands(text, ',');
            decimalSeparator = isAmbiguous ? null : ',';
        }

        var integerPart = text;
        var fraction = string.Empty;
        if (decimalSeparator.HasValue)
        {
            var index = text.IndexOf(decimalSeparator.Value);
            integerPart = text[..index];
            fraction = text[(index + 1)..];
        }

        if (!fraction.All(char.IsAsciiDigit) || !TryReadIntegerPart(integerPart, out var digits))
        {
            return default;
        }

        var normalized = $"{(isNegative ? "-" : string.Empty)}{(digits.Length == 0 ? "0" : digits)}{(fraction.Length == 0 ? string.Empty : "." + fraction)}";
        return decimal.TryParse(normalized, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            ? new DataSyncParsedNumber(value, isAmbiguous)
            : default;
    }

    /// <summary>One to three digits that do not start with zero, the separator, then exactly three digits.</summary>
    private static bool LooksLikeThousands(string text, char separator)
    {
        var index = text.IndexOf(separator);
        return index is >= 1 and <= 3 &&
               text[0] != '0' &&
               text.Length - index - 1 == 3 &&
               text.Where((_, i) => i != index).All(char.IsAsciiDigit);
    }

    private static bool TryReadIntegerPart(string text, out string digits)
    {
        digits = text;
        if (text.All(char.IsAsciiDigit))
        {
            return true;
        }

        var separator = text.First(c => !char.IsAsciiDigit(c));
        if (separator is not ('.' or ',' or ' ' or '\u00A0' or '\u202F' or '\u2009' or '\'' or '\u2019'))
        {
            return false;
        }

        var groups = text.Split(separator);
        // Two-digit middle groups are how large numbers are written in India ("12,34,567")
        var isGrouped = groups.All(g => g.All(char.IsAsciiDigit)) &&
                        groups[0].Length is >= 1 and <= 3 &&
                        groups[^1].Length == 3 &&
                        groups[1..^1].All(g => g.Length is 2 or 3);
        digits = string.Concat(groups);
        return isGrouped;
    }
}
