using System.Globalization;
using System.Text;

namespace Merchello.Tests.DataSync.Release2142;

/// <summary>
/// Writes a CSV the way release 2.14.2 did, with its protection against formulas. Everything in this folder is a copy of
/// the export code of that release. It shows what the files of merchants contain, so do not bring it up to date.
/// </summary>
internal static class Release2142Csv
{
    public static string Write(IReadOnlyList<string> headers, IEnumerable<IReadOnlyDictionary<string, string?>> rows)
    {
        var builder = new StringBuilder();
        builder.AppendJoin(',', headers.Select(Escape)).Append("\r\n");
        foreach (var row in rows)
        {
            builder.AppendJoin(',', headers.Select(h => Escape(row.GetValueOrDefault(h)))).Append("\r\n");
        }

        return builder.ToString();
    }

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var output = ShouldNeutralizeFormula(value) ? "'" + value : value;
        return output.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? $"\"{output.Replace("\"", "\"\"")}\"" : output;
    }

    private static bool ShouldNeutralizeFormula(string value)
    {
        if (value[0] is '=' or '@' or '\t' or '\r' or '\n')
        {
            return true;
        }

        var trimmed = value.TrimStart();
        return trimmed.Length > 0 && trimmed[0] switch
        {
            '=' or '@' => true,
            '+' or '-' => !decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out _),
            _ => false
        };
    }
}
