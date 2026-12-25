using Microsoft.EntityFrameworkCore;

namespace Merchello.Tests.TestInfrastructure.Databases;

/// <summary>
/// Empties the tables of a SQL Server test database without changing its schema. Switching the foreign keys off and on
/// (<c>ALTER TABLE ... NOCHECK CONSTRAINT</c>) is a schema change: SQL Server then throws away every query plan that
/// uses the tables, and the next test compiles all its queries again. So this deletes child rows before parent rows, with
/// the foreign keys on.
/// </summary>
internal sealed class SqlServerRowCleaner
{
    private readonly string _findUsedTables;
    private readonly string[] _childrenFirst;
    private readonly string[] _inCycle;

    /// <param name="db">A database with the schema to clean. Every other database this instance cleans must have the same one.</param>
    /// <param name="tables">The tables to empty.</param>
    public SqlServerRowCleaner(DbContext db, IReadOnlyCollection<string> tables)
    {
        // The text is always the same, so SQL Server compiles it once for each database.
        _findUsedTables = string.Join(" UNION ALL ", tables.Select(t => $"SELECT N'{t}' AS [Value] WHERE EXISTS (SELECT 1 FROM [{t}])"));
        (_childrenFirst, _inCycle) = Order(tables, ReadForeignKeys(db));
    }

    /// <summary>Deletes all rows, and throws when a row is still there afterwards.</summary>
    public void DeleteAllRows(DbContext db)
    {
        db.Database.OpenConnection();
        try
        {
            var used = FindUsedTables(db);
            if (used.Count == 0)
            {
                return;
            }

            // Tables that refer to each other have no order that works. The last statement checks the rows and makes SQL
            // Server trust the constraints again.
            var cycle = _inCycle.Any(used.Contains) ? _inCycle : [];
            IEnumerable<string> statements =
            [
                .. cycle.Select(t => $"ALTER TABLE [{t}] NOCHECK CONSTRAINT ALL;"),
                .. _childrenFirst.Where(used.Contains).Concat(cycle).Select(t => $"DELETE FROM [{t}];"),
                .. cycle.Select(t => $"ALTER TABLE [{t}] WITH CHECK CHECK CONSTRAINT ALL;")
            ];
            foreach (var statement in statements)
            {
                // One by one: a batch would have another text, and so a new plan, for each set of tables.
                db.Database.ExecuteSqlRaw(statement);
            }

            var left = FindUsedTables(db);
            if (left.Count > 0)
            {
                throw new InvalidOperationException(
                    $"The reset of the test database left rows in {string.Join(", ", left)}. Something still writes to it, for example a task that a test did not wait for.");
            }
        }
        finally
        {
            db.Database.CloseConnection();
        }
    }

    private HashSet<string> FindUsedTables(DbContext db) =>
        db.Database.SqlQueryRaw<string>(_findUsedTables).AsEnumerable().ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static List<(string Child, string Parent)> ReadForeignKeys(DbContext db) =>
        [.. db.Database.SqlQueryRaw<string>(
                "SELECT CONCAT(OBJECT_NAME(parent_object_id), '|', OBJECT_NAME(referenced_object_id)) AS [Value] FROM sys.foreign_keys")
            .AsEnumerable()
            .Select(x => x.Split('|'))
            .Select(x => (x[0], x[1]))];

    private static (string[] ChildrenFirst, string[] InCycle) Order(
        IReadOnlyCollection<string> tables,
        List<(string Child, string Parent)> foreignKeys)
    {
        List<string> ordered = [];
        var remaining = tables.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // One DELETE of all rows satisfies a foreign key from a table to itself.
        var references = foreignKeys.Where(x => !string.Equals(x.Child, x.Parent, StringComparison.OrdinalIgnoreCase)).ToList();
        while (true)
        {
            var next = remaining.Where(t => !references.Any(x => Same(x.Parent, t) && remaining.Contains(x.Child))).ToList();
            if (next.Count == 0)
            {
                // Empty, unless tables refer to each other in a circle. Their parents are in it too.
                return ([.. ordered], [.. remaining]);
            }

            ordered.AddRange(next);
            remaining.ExceptWith(next);
        }

        static bool Same(string x, string y) => string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
    }
}
