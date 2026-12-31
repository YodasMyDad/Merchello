using System.Data;
using System.Globalization;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Every column of every row in the database, except the import/export run history. Two equal snapshots prove that an
/// import changed nothing at all, including fields no test author thought of.
/// </summary>
internal sealed class DatabaseSnapshot
{
    private readonly SortedDictionary<string, string> _rows = new(StringComparer.Ordinal);

    public static async Task<DatabaseSnapshot> CaptureAsync(ServiceTestFixture fixture)
    {
        var snapshot = new DatabaseSnapshot();
        await using var db = fixture.CreateDbContext();
        var tables = db.Model.GetEntityTypes()
            .Select(t => (Name: t.GetTableName(), Key: t.FindPrimaryKey()?.Properties.Select(p => p.GetColumnName()).ToList()))
            .Where(t => t.Name != null && !t.Name.Contains("DataSync", StringComparison.OrdinalIgnoreCase) && !t.Name.Contains("ProductSync", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(t => t.Name)
            .ToList();

        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        foreach (var (table, key) in tables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\"";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var columns = Enumerable.Range(0, reader.FieldCount)
                    .ToDictionary(reader.GetName, i => reader.IsDBNull(i) ? "NULL" : Format(reader.GetValue(i)));
                var id = string.Join("/", (key ?? [.. columns.Keys]).Select(k => columns.GetValueOrDefault(k)));
                foreach (var (column, value) in columns)
                {
                    snapshot._rows[$"{table}[{id}].{column}"] = value;
                }
            }
        }

        return snapshot;
    }

    public List<string> DifferencesTo(DatabaseSnapshot after) =>
        _rows.Keys.Union(after._rows.Keys)
            .Where(k => _rows.GetValueOrDefault(k) != after._rows.GetValueOrDefault(k))
            .Select(k => $"{k}: {_rows.GetValueOrDefault(k) ?? "(no row)"} -> {after._rows.GetValueOrDefault(k) ?? "(no row)"}")
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The database row of a line from <see cref="DifferencesTo"/>, such as "merchelloProducts[id]".
    /// </summary>
    public static string RowOf(string difference) => difference[..(difference.IndexOf("].", StringComparison.Ordinal) + 1)];

    /// <summary>
    /// All values of a database row, or nothing when it does not exist.
    /// </summary>
    public string TextOf(string row) => TextOfRows(r => r == row);

    /// <summary>
    /// All values of the rows, in any table, that have this primary key.
    /// </summary>
    public string TextOfRowsWithId(string id) => TextOfRows(r => r.EndsWith($"[{id}]", StringComparison.OrdinalIgnoreCase));

    private string TextOfRows(Func<string, bool> isWanted) =>
        string.Join('\n', _rows.Where(r => isWanted(RowOf(r.Key))).Select(r => r.Value));

    public void ShouldEqual(DatabaseSnapshot after, string? because = null) =>
        DifferencesTo(after).ShouldBeEmpty(because);

    private static string Format(object value) => value switch
    {
        byte[] bytes => Convert.ToHexString(bytes),
        DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };
}
