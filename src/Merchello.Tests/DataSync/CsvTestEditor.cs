using System.Text;
using Merchello.Core.DataSync.Services;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Edits an exported file the way a merchant does in a spreadsheet.
/// </summary>
internal static class CsvTestEditor
{
    /// <summary>
    /// Changes one column in the rows that have <paramref name="key"/> in <paramref name="keyColumn"/>.
    /// </summary>
    public static string Edit(string csv, string keyColumn, string key, string column, string value)
    {
        var (headers, rows) = Read(csv);
        var edited = 0;
        foreach (var row in rows.Where(r => r[keyColumn] == key))
        {
            row[column] = value;
            edited++;
        }

        return edited > 0 && headers.Contains(column)
            ? Write(headers, rows)
            : throw new InvalidOperationException($"No cell \"{column}\" for \"{key}\".");
    }

    /// <summary>
    /// Empties a column in every row.
    /// </summary>
    public static string Blank(string csv, string column)
    {
        var (headers, rows) = Read(csv);
        rows.ForEach(r => r[column] = string.Empty);
        return Write(headers, rows);
    }

    public static string WithoutColumns(string csv, params string[] columns)
    {
        var (headers, rows) = Read(csv);
        return Write(headers.Except(columns).ToList(), rows);
    }

    public static string OnlyColumns(string csv, params string[] columns)
    {
        var (headers, rows) = Read(csv);
        return Write(headers.Intersect(columns).ToList(), rows);
    }

    public static string WithoutRows(string csv, string keyColumn, string key)
    {
        var (headers, rows) = Read(csv);
        return Write(headers, rows.Where(r => r[keyColumn] != key).ToList());
    }

    public static string Cell(string csv, string keyColumn, string key, string column) =>
        Read(csv).Rows.First(r => r[keyColumn] == key)[column];

    public static (List<string> Headers, List<Dictionary<string, string>> Rows) Read(string csv)
    {
        var document = new DataSyncCsvEngine().ParseAndInspectBytes(Encoding.UTF8.GetBytes(csv));
        return (document.Headers.ToList(), document.Rows
            .Select(r => document.Headers.ToDictionary(h => h, h => r[h] ?? string.Empty))
            .ToList());
    }

    public static string Write(List<string> headers, List<Dictionary<string, string>> rows)
    {
        var builder = new StringBuilder();
        builder.AppendJoin(',', headers.Select(Quote)).Append("\r\n");
        foreach (var row in rows)
        {
            builder.AppendJoin(',', headers.Select(h => Quote(row[h]))).Append("\r\n");
        }

        return builder.ToString();
    }

    private static string Quote(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
}
