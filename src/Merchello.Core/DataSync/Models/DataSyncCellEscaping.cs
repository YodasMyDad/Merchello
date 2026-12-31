using System.Globalization;

namespace Merchello.Core.DataSync.Models;

/// <summary>
/// Exports put an apostrophe in front of text that a spreadsheet would run as a formula, and imports take it off again.
/// Text that already starts with an apostrophe the merchant typed gets an extra one only when an import would
/// otherwise remove the typed one, so both directions always agree.
/// </summary>
public static class DataSyncCellEscaping
{
    public static string Escape(string value) =>
        NeedsEscape(value) ? "'" + value : value;

    public static string Unescape(string value) =>
        value.Length > 1 && value[0] == '\'' && NeedsEscape(value[1..]) ? value[1..] : value;

    private static bool NeedsEscape(string value)
    {
        if (value.Length == 0 || value[0] != '\'')
        {
            return IsFormulaLike(value);
        }

        var typed = value.TrimStart('\'');
        return IsFormulaLike(typed) || (typed.Length > 0 && (char.IsAsciiDigit(typed[0]) || typed[0] is '+' or '('));
    }

    private static bool IsFormulaLike(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        if (value[0] is '=' or '@' or '\t' or '\r' or '\n')
        {
            return true;
        }

        var trimmed = value.TrimStart();
        return trimmed.Length > 0 && trimmed[0] switch
        {
            '=' or '@' => true,
            // Plain signed numbers (e.g. "-12.50") stay numbers in a spreadsheet
            '+' or '-' => !decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out _),
            _ => false
        };
    }
}
