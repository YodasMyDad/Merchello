using System.Data;
using System.Globalization;
using Merchello.Core.Data;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// Every row of every Merchello table, with values as text, to find out what an action really changed.
/// </summary>
internal sealed class DatabaseSnapshot
{
    private readonly Dictionary<(string Table, string Key), Dictionary<string, DatabaseValue>> _rows = [];

    public static async Task<DatabaseSnapshot> TakeAsync(IServiceProvider services, IReadOnlySet<string> ignoredTables)
    {
        var snapshot = new DatabaseSnapshot();
        await using var serviceScope = services.CreateAsyncScope();
        var protector = serviceScope.ServiceProvider.GetRequiredService<IProviderSettingsProtector>();
        using var scope = serviceScope.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        await scope.ExecuteWithContextAsync<Task>(async db =>
        {
            var connection = db.Database.GetDbConnection();
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync();
            }

            foreach (var table in db.Model.GetRelationalModel().Tables.Where(t => !ignoredTables.Contains(t.Name)))
            {
                await using var command = connection.CreateCommand();
                command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
                command.CommandText = $"SELECT * FROM \"{table.Name}\"";
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var row = table.Columns.ToDictionary(c => c.Name, c => ToValue(reader[c.Name], c, protector));
                    var key = string.Join('|', table.PrimaryKey!.Columns.Select(c => row[c.Name].Text));
                    snapshot._rows[(table.Name, key)] = row;
                }
            }
        });
        scope.Complete();
        return snapshot;
    }

    /// <summary>
    /// The values that differ. A row that was deleted and written again with the same values does not count.
    /// </summary>
    public List<DatabaseChange> CompareTo(DatabaseSnapshot after, Func<string, string, bool> isTechnical)
    {
        var changes = new List<DatabaseChange>();
        var removed = _rows.Where(r => !after._rows.ContainsKey(r.Key)).ToList();
        var added = after._rows.Where(r => !_rows.ContainsKey(r.Key)).ToList();
        foreach (var row in removed.ToList())
        {
            var same = added.FindIndex(a => a.Key.Table == row.Key.Table && row.Value.All(v =>
                isTechnical(row.Key.Table, v.Key) || IsKey(v.Value) || a.Value[v.Key].Text == v.Value.Text));
            if (same >= 0)
            {
                added.RemoveAt(same);
                removed.Remove(row);
            }
        }

        foreach (var (key, row) in after._rows.Where(r => _rows.ContainsKey(r.Key)))
        {
            Add(key.Table, "update", _rows[key], row);
        }

        // Between two records there is nothing but the link itself to report
        changes.AddRange(added.Where(r => r.Key.Key.Contains('|')).Select(r => new DatabaseChange(r.Key.Table, DatabaseChange.Link, "insert", null, r.Key.Key, typeof(string))));
        changes.AddRange(removed.Where(r => r.Key.Key.Contains('|')).Select(r => new DatabaseChange(r.Key.Table, DatabaseChange.Link, "delete", r.Key.Key, null, typeof(string))));

        foreach (var (key, row) in added)
        {
            Add(key.Table, "insert", null, row);
        }

        foreach (var (key, row) in removed)
        {
            Add(key.Table, "delete", row, null);
        }

        return changes;

        void Add(string table, string kind, Dictionary<string, DatabaseValue>? before, Dictionary<string, DatabaseValue>? now)
        {
            foreach (var (column, value) in now ?? before!)
            {
                var oldText = before?[column].Text;
                var newText = now?[column].Text;
                if (oldText != newText && !isTechnical(table, column) && !(kind != "update" && value.IsKey))
                {
                    changes.Add(new DatabaseChange(table, column, kind, oldText, newText, value.Type, value.IsOptionalReference));
                }
            }
        }
    }

    /// <summary>
    /// Keys of the records that <paramref name="after"/> has and this snapshot has not. A row that only links two records
    /// has a key of two parts, and does not make those records known.
    /// </summary>
    public HashSet<string> NewKeys(DatabaseSnapshot after) =>
        after._rows.Keys.Where(k => !_rows.ContainsKey(k) && !k.Key.Contains('|')).Select(k => k.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool IsKey(DatabaseValue value) => value.IsKey;

    private static DatabaseValue ToValue(object raw, IColumn column, IProviderSettingsProtector protector)
    {
        var property = column.PropertyMappings[0].Property;
        var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        var isKey = property.IsPrimaryKey();
        var isOptionalReference = property is { IsNullable: true } && property.IsForeignKey();
        if (raw is DBNull)
        {
            return new DatabaseValue(null, type, isKey);
        }

        var text = type switch
        {
            _ when type == typeof(bool) => Convert.ToInt64(raw, CultureInfo.InvariantCulture) != 0 ? "true" : "false",
            _ when type.IsEnum => long.TryParse(raw.ToString(), out var number) ? Enum.ToObject(type, number).ToString() : raw.ToString(),
            _ when type == typeof(decimal) || type == typeof(double) || type == typeof(float) =>
                decimal.Parse(Convert.ToString(raw, CultureInfo.InvariantCulture)!, NumberStyles.Float, CultureInfo.InvariantCulture)
                    .ToString("0.############", CultureInfo.InvariantCulture),
            _ when type == typeof(Guid) => Guid.Parse(raw.ToString()!).ToString("D"),
            _ when type == typeof(DateTime) =>
                (raw is DateTime date ? date : DateTime.Parse(raw.ToString()!, CultureInfo.InvariantCulture)).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
            _ => Convert.ToString(raw, CultureInfo.InvariantCulture)
        };
        text = text != null && protector.IsProtected(text) ? protector.Unprotect(text) : text;
        return new DatabaseValue(text, type, isKey, isOptionalReference);
    }
}
