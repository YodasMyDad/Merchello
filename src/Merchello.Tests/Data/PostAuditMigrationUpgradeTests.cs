using Merchello.Core.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Data;

/// <summary>
/// Applies the audit schema-hardening migration to a POPULATED SQLite database (not an empty one): legacy rows in
/// the four touched tables must survive, the new columns must start NULL, the old unique indexes must be replaced by
/// the paired (global / store-scoped) filtered unique indexes, and those indexes must enforce on migrated data.
/// </summary>
public class PostAuditMigrationUpgradeTests
{
    private const string PreviousMigration = "20261210144940_AddProtocolSessionStoreId";
    private const string HardeningMigration = "20261212065652_AuditSchemaHardeningAndMultiStoreConstraints";

    private int _uniqueCounter;

    [Fact]
    public async Task AuditSchemaHardeningMigration_UpgradesPopulatedDatabase_PreservesRowsAndAddsPairedFilteredUniqueIndexes()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(connection, b => b.MigrationsAssembly("Merchello.Core.Sqlite"))
            .Options;

        await using (var previousDb = new MerchelloDbContext(options))
        {
            await previousDb.GetService<IMigrator>().MigrateAsync(PreviousMigration);
            (await previousDb.Database.GetAppliedMigrationsAsync()).Last().ShouldBe(PreviousMigration);
            (await previousDb.Database.GetPendingMigrationsAsync()).ShouldContain(HardeningMigration);
        }

        // Legacy rows in every touched table, including rows that share the parts of the new keys that already
        // existed (same customer + provider, same order, same source invoice line) as real installs have them.
        var customerId = await InsertRowAsync(connection, "merchelloCustomers", new() { ["Email"] = "legacy@example.test" });
        var savedMethodIds = new[]
        {
            await InsertRowAsync(connection, "merchelloSavedPaymentMethods", new()
            {
                ["CustomerId"] = customerId, ["ProviderAlias"] = "stripe", ["ProviderMethodId"] = "pm_legacy_1"
            }),
            await InsertRowAsync(connection, "merchelloSavedPaymentMethods", new()
            {
                ["CustomerId"] = customerId, ["ProviderAlias"] = "stripe", ["ProviderMethodId"] = "pm_legacy_2"
            })
        };
        var idempotencyIds = new[]
        {
            await InsertRowAsync(connection, "merchelloProtocolIdempotencyRecords", new() { ["CompositeKeyHash"] = "legacy-hash-a" }),
            await InsertRowAsync(connection, "merchelloProtocolIdempotencyRecords", new() { ["CompositeKeyHash"] = "legacy-hash-b" })
        };
        var orderId = await InsertRowAsync(connection, "merchelloOrders", []);
        var invoiceId = await ScalarAsync<string>(connection, $"SELECT \"InvoiceId\" FROM \"merchelloOrders\" WHERE \"Id\" = '{orderId}'");
        var lineItemId = await InsertRowAsync(connection, "merchelloLineItems", new() { ["OrderId"] = orderId });
        var shipmentIds = new[]
        {
            await InsertRowAsync(connection, "merchelloShipments", new() { ["OrderId"] = orderId }),
            await InsertRowAsync(connection, "merchelloShipments", new() { ["OrderId"] = orderId })
        };
        var giftCardIds = new[]
        {
            await InsertRowAsync(connection, "merchelloGiftCards", new()
            {
                ["SourceInvoiceId"] = invoiceId, ["SourceLineItemId"] = lineItemId, ["StoreId"] = null
            }),
            await InsertRowAsync(connection, "merchelloGiftCards", new()
            {
                ["SourceInvoiceId"] = invoiceId, ["SourceLineItemId"] = lineItemId, ["StoreId"] = null
            })
        };

        await using (var upgradeDb = new MerchelloDbContext(options))
        {
            await upgradeDb.Database.MigrateAsync();
            (await upgradeDb.Database.GetPendingMigrationsAsync()).ShouldBeEmpty();
            (await upgradeDb.Database.GetAppliedMigrationsAsync()).ShouldContain(HardeningMigration);
        }

        // Rows survive and the new columns start NULL
        await AssertRowsWithNullColumnAsync(connection, "merchelloSavedPaymentMethods", savedMethodIds, "StoreId");
        await AssertRowsWithNullColumnAsync(connection, "merchelloProtocolIdempotencyRecords", idempotencyIds, "StoreId");
        await AssertRowsWithNullColumnAsync(connection, "merchelloShipments", shipmentIds, "ProviderShipmentId");
        await AssertRowsWithNullColumnAsync(connection, "merchelloShipments", shipmentIds, "RowVersion");
        await AssertRowsWithNullColumnAsync(connection, "merchelloGiftCards", giftCardIds, "IssuanceIndex");

        // Old single unique indexes are gone; the paired filtered unique indexes exist
        var savedMethodIndexes = await GetIndexesAsync(connection, "merchelloSavedPaymentMethods");
        savedMethodIndexes.ShouldNotContainKey("IX_merchelloSavedPaymentMethods_CustomerId_ProviderAlias_ProviderMethodId");
        savedMethodIndexes["IX_merchelloSavedPaymentMethods_Customer_Provider_Method_Global"].ShouldBe((true, true));
        savedMethodIndexes["IX_merchelloSavedPaymentMethods_Customer_Store_Provider_Method"].ShouldBe((true, true));

        var idempotencyIndexes = await GetIndexesAsync(connection, "merchelloProtocolIdempotencyRecords");
        idempotencyIndexes.ShouldNotContainKey("IX_merchelloProtocolIdempotencyRecords_CompositeKeyHash");
        idempotencyIndexes["IX_merchelloProtocolIdempotencyRecords_CompositeKeyHash_Global"].ShouldBe((true, true));
        idempotencyIndexes["IX_merchelloProtocolIdempotencyRecords_StoreId_CompositeKeyHash"].ShouldBe((true, true));

        (await GetIndexesAsync(connection, "merchelloShipments"))["IX_merchelloShipments_OrderId_ProviderShipmentId"].ShouldBe((true, true));
        (await GetIndexesAsync(connection, "merchelloGiftCards"))["IX_merchelloGiftCards_SourceInvoice_LineItem_IssuanceIndex"].ShouldBe((true, true));

        // The indexes enforce on migrated data: a global duplicate is rejected, the same key scoped to a store is
        // accepted once, and a store-scoped duplicate is rejected
        var storeId = Guid.NewGuid().ToString().ToUpperInvariant();
        await ShouldViolateUniqueAsync(() => InsertRowAsync(connection, "merchelloSavedPaymentMethods", new()
        {
            ["CustomerId"] = customerId, ["ProviderAlias"] = "stripe", ["ProviderMethodId"] = "pm_legacy_1"
        }));
        await InsertRowAsync(connection, "merchelloSavedPaymentMethods", new()
        {
            ["CustomerId"] = customerId, ["ProviderAlias"] = "stripe", ["ProviderMethodId"] = "pm_legacy_1", ["StoreId"] = storeId
        });
        await ShouldViolateUniqueAsync(() => InsertRowAsync(connection, "merchelloSavedPaymentMethods", new()
        {
            ["CustomerId"] = customerId, ["ProviderAlias"] = "stripe", ["ProviderMethodId"] = "pm_legacy_1", ["StoreId"] = storeId
        }));

        await ShouldViolateUniqueAsync(() => InsertRowAsync(connection, "merchelloProtocolIdempotencyRecords", new()
        {
            ["CompositeKeyHash"] = "legacy-hash-a"
        }));
        await InsertRowAsync(connection, "merchelloProtocolIdempotencyRecords", new() { ["CompositeKeyHash"] = "legacy-hash-a", ["StoreId"] = storeId });

        // Legacy multi-quantity issuance rows (same source line, IssuanceIndex NULL) coexist; numbered slots are unique
        await ExecuteAsync(connection, $"UPDATE \"merchelloGiftCards\" SET \"IssuanceIndex\" = 0 WHERE \"Id\" = '{giftCardIds[0]}'");
        await ShouldViolateUniqueAsync(() => ExecuteAsync(
            connection,
            $"UPDATE \"merchelloGiftCards\" SET \"IssuanceIndex\" = 0 WHERE \"Id\" = '{giftCardIds[1]}'"));

        await ExecuteAsync(connection, $"UPDATE \"merchelloShipments\" SET \"ProviderShipmentId\" = 'SHIP-1' WHERE \"Id\" = '{shipmentIds[0]}'");
        await ShouldViolateUniqueAsync(() => ExecuteAsync(
            connection,
            $"UPDATE \"merchelloShipments\" SET \"ProviderShipmentId\" = 'SHIP-1' WHERE \"Id\" = '{shipmentIds[1]}'"));
    }

    /// <summary>
    /// Inserts a row using the live schema: supplied values win; every other NOT NULL column without a default gets a
    /// unique placeholder, and a NOT NULL foreign key gets a freshly inserted parent row. Returns the new row's Id.
    /// </summary>
    private async Task<string> InsertRowAsync(SqliteConnection connection, string table, Dictionary<string, object?> values, int depth = 0)
    {
        depth.ShouldBeLessThan(8, $"Foreign key chain too deep while seeding {table}.");

        var columns = await GetColumnsAsync(connection, table);
        var foreignKeys = await GetForeignKeysAsync(connection, table);
        var row = new Dictionary<string, object?>(values, StringComparer.OrdinalIgnoreCase);
        var id = Guid.NewGuid().ToString().ToUpperInvariant();
        row.TryAdd("Id", id);

        foreach (var column in columns.Where(c => c.NotNull && c.Default is null && !row.ContainsKey(c.Name)))
        {
            row[column.Name] = foreignKeys.TryGetValue(column.Name, out var parentTable)
                ? await InsertRowAsync(connection, parentTable, [], depth + 1)
                : Placeholder(column.Type, column.Name);
        }

        await using var command = connection.CreateCommand();
        var names = row.Keys.ToList();
        command.CommandText =
            $"INSERT INTO \"{table}\" ({string.Join(", ", names.Select(n => $"\"{n}\""))}) " +
            $"VALUES ({string.Join(", ", names.Select((_, i) => $"$p{i}"))})";
        for (var i = 0; i < names.Count; i++)
        {
            command.Parameters.AddWithValue($"$p{i}", row[names[i]] ?? DBNull.Value);
        }

        await command.ExecuteNonQueryAsync();
        return (string)row["Id"]!;
    }

    private object Placeholder(string type, string columnName)
    {
        var next = Interlocked.Increment(ref _uniqueCounter);
        return type.ToUpperInvariant() switch
        {
            "INTEGER" => next,
            "REAL" or "NUMERIC" => (double)next,
            "BLOB" => BitConverter.GetBytes(next),
            _ when columnName.StartsWith("Date", StringComparison.Ordinal) => "2026-12-01 12:00:00",
            _ => $"{columnName}-{next}"
        };
    }

    private static async Task<List<(string Name, string Type, bool NotNull, string? Default)>> GetColumnsAsync(SqliteConnection connection, string table)
    {
        var columns = new List<(string, string, bool, string?)>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add((reader.GetString(1), reader.GetString(2), reader.GetInt32(3) == 1, reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        columns.ShouldNotBeEmpty($"Table {table} does not exist.");
        return columns;
    }

    private static async Task<Dictionary<string, string>> GetForeignKeysAsync(SqliteConnection connection, string table)
    {
        var foreignKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA foreign_key_list(\"{table}\")";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            foreignKeys[reader.GetString(3)] = reader.GetString(2);
        }

        return foreignKeys;
    }

    private static async Task<Dictionary<string, (bool Unique, bool Partial)>> GetIndexesAsync(SqliteConnection connection, string table)
    {
        var indexes = new Dictionary<string, (bool, bool)>(StringComparer.Ordinal);
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA index_list(\"{table}\")";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            indexes[reader.GetString(1)] = (reader.GetInt32(2) == 1, reader.GetInt32(4) == 1);
        }

        return indexes;
    }

    private static async Task AssertRowsWithNullColumnAsync(SqliteConnection connection, string table, string[] ids, string column)
    {
        var idList = string.Join(", ", ids.Select(id => $"'{id}'"));
        (await ScalarAsync<long>(connection, $"SELECT COUNT(*) FROM \"{table}\" WHERE \"Id\" IN ({idList})"))
            .ShouldBe(ids.Length, $"Legacy rows in {table} did not survive the migration.");
        (await ScalarAsync<long>(connection, $"SELECT COUNT(*) FROM \"{table}\" WHERE \"Id\" IN ({idList}) AND \"{column}\" IS NULL"))
            .ShouldBe(ids.Length, $"{table}.{column} must be NULL on migrated rows.");
    }

    private static async Task ShouldViolateUniqueAsync(Func<Task> action)
    {
        var ex = await Should.ThrowAsync<SqliteException>(action);
        ex.SqliteErrorCode.ShouldBe(19);
        ex.Message.ShouldContain("UNIQUE");
    }

    private static async Task<T> ScalarAsync<T>(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
