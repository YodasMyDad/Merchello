using System.Text;

namespace Merchello.Core.DataSync.Models;

/// <summary>
/// Decides whether a cell still holds the value an export wrote, ignoring what files and spreadsheets do to text:
/// spaces at the ends, line ending style, non-breaking spaces, invisible characters and the formula apostrophe.
/// </summary>
public static class DataSyncCellComparer
{
    public static bool SameText(string? cell, string? current)
    {
        var left = Normalize(cell);
        var right = Normalize(current);
        return string.Equals(left, right, StringComparison.Ordinal) ||
               // Files of earlier releases do not mark an apostrophe the merchant typed
               string.Equals(left, Normalize(DataSyncCellEscaping.Unescape(right)), StringComparison.Ordinal);
    }

    /// <summary>
    /// True when the cell holds the current number, also when the export had to round it to the given decimals.
    /// </summary>
    public static bool SameNumber(decimal? cell, decimal? current, int? exportedDecimals = null) =>
        cell == current ||
        (exportedDecimals.HasValue && cell.HasValue && current.HasValue &&
         cell.Value == Math.Round(current.Value, exportedDecimals.Value, MidpointRounding.AwayFromZero));

    public static string Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            switch (value[i])
            {
                case '\r':
                    builder.Append('\n');
                    if (i + 1 < value.Length && value[i + 1] == '\n')
                    {
                        i++;
                    }

                    break;
                case '\u2028' or '\u2029':
                    builder.Append('\n');
                    break;
                case '\u00A0':
                    builder.Append(' ');
                    break;
                case '\u200B' or '\u200C' or '\uFEFF' or '\u00AD' or '\0':
                    break;
                default:
                    builder.Append(value[i]);
                    break;
            }
        }

        return builder.ToString().Trim();
    }
}
