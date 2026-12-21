using Merchello.Core.Data;
using Merchello.Core.Shared.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Data;

/// <summary>
/// Regression tests for AuditSchemaHardening migration safety and optimistic concurrency on SQLite.
/// </summary>
[Collection("Integration Tests")]
public class AuditSchemaHardeningTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Fact]
    public async Task ProductWarehouse_ConcurrentUpdates_ThrowsDbUpdateConcurrencyExceptionOnSqlite()
    {
        fixture.ResetDatabase();
        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Concurrency Warehouse", "GB");
        var product = builder.CreateProduct("Concurrency Product", price: 10m);
        var productWarehouse = builder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        await using var ctx1 = fixture.CreateDbContext();
        await using var ctx2 = fixture.CreateDbContext();

        var pw1 = await ctx1.ProductWarehouses.FirstAsync(
            pw => pw.ProductId == productWarehouse.ProductId && pw.WarehouseId == productWarehouse.WarehouseId);
        var pw2 = await ctx2.ProductWarehouses.FirstAsync(
            pw => pw.ProductId == productWarehouse.ProductId && pw.WarehouseId == productWarehouse.WarehouseId);

        pw1.ReservedStock += 5;
        await ctx1.SaveChangesAsync();

        pw2.ReservedStock += 3;
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => ctx2.SaveChangesAsync());
    }

    [Fact]
    public async Task AuditSchemaHardeningMigration_DeduplicatesProviderConfigsAndRepointsForeignKeys()
    {
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"merchello_mig_audit_{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={tempDbPath};Pooling=False";

        try
        {
            var options = new DbContextOptionsBuilder<MerchelloDbContext>()
                .UseSqlite(connectionString, b => b.MigrationsAssembly("Merchello.Core.Sqlite"))
                .Options;

            // 1. Migrate to the schema state immediately BEFORE AuditSchemaHardening
            await using (var db = new MerchelloDbContext(options))
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync("20260310073228_AddAutoDiscountConfigToProductFeed");

                var keepId = Guid.NewGuid();
                var dupId = Guid.NewGuid();
                var warehouseId = Guid.NewGuid();
                var supplierId = Guid.NewGuid();
                var syncLogId = Guid.NewGuid();
                var keepWebhookId = Guid.NewGuid();
                var dupCollidingWebhookId = Guid.NewGuid();
                var dupUniqueWebhookId = Guid.NewGuid();
                var now = DateTime.UtcNow.ToString("O");
                var earlier = DateTime.UtcNow.AddDays(-1).ToString("O");

                // Insert two duplicate Fulfilment rows (keepId is enabled + newer; dupId is disabled + older, mixed case)
                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT INTO merchelloProviderConfigurations
                        (Id, ProviderKey, DisplayName, IsEnabled, SortOrder, CreateDate, UpdateDate, ProviderType, InventorySyncMode)
                    VALUES
                        ({0}, 'shipbob', 'ShipBob Canonical', 1, 0, {2}, {2}, {4}, 0),
                        ({1}, 'ShipBob', 'ShipBob Duplicate', 0, 1, {3}, {3}, {4}, 0);
                    """,
                    keepId, dupId, now, earlier, ProviderConfigurationTypes.Fulfilment);

                // Point a supplier, warehouse, sync log, and webhook logs (one colliding, one unique) at dupId
                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT INTO merchelloSuppliers
                        (Id, Name, Address, DateCreated, DateUpdated, DefaultFulfilmentProviderConfigurationId, ExtendedData)
                    VALUES
                        ({0}, 'Dup Supplier', '{{}}', {2}, {2}, {1}, '{{}}');
                    """,
                    supplierId, dupId, now);

                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT INTO merchelloWarehouses
                        (Id, Name, SupplierId, Address, ServiceRegionsJson, DateCreated, DateUpdated, FulfilmentProviderConfigurationId, ExtendedData)
                    VALUES
                        ({0}, 'Dup Warehouse', {1}, '{{}}', '[]', {3}, {3}, {2}, '{{}}');
                    """,
                    warehouseId, supplierId, dupId, now);

                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT INTO merchelloFulfilmentSyncLogs
                        (Id, ProviderConfigurationId, SyncType, Status, ItemsProcessed, ItemsSucceeded, ItemsFailed)
                    VALUES
                        ({0}, {1}, 0, 1, 1, 1, 0);
                    """,
                    syncLogId, dupId);

                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT INTO merchelloFulfilmentWebhookLogs
                        (Id, ProviderConfigurationId, MessageId, EventType, ProcessedAt, ExpiresAt)
                    VALUES
                        ({0}, {3}, 'msg-shared', 'order.shipped', {5}, {5}),
                        ({1}, {4}, 'msg-shared', 'order.shipped', {5}, {5}),
                        ({2}, {4}, 'msg-unique', 'order.shipped', {5}, {5});
                    """,
                    keepWebhookId, dupCollidingWebhookId, dupUniqueWebhookId, keepId, dupId, now);

                // 2. Apply AuditSchemaHardening migration
                await migrator.MigrateAsync("20261205092420_AuditSchemaHardening");

                // 3. Verify deduplication, FK repointing, and unique index enforcement
                // Project only pre-P3 columns because the DB is pinned at AuditSchemaHardening here
                var remainingConfigIds = await db.ProviderConfigurations
                    .AsNoTracking()
                    .Select(c => c.Id)
                    .ToListAsync();
                remainingConfigIds.Count.ShouldBe(1);
                remainingConfigIds[0].ShouldBe(keepId);

                var supplier = await db.Suppliers.AsNoTracking().FirstAsync(s => s.Id == supplierId);
                supplier.DefaultFulfilmentProviderConfigurationId.ShouldBe(keepId);

                // Project only pre-Phase-15 columns because the DB is pinned at AuditSchemaHardening here
                var warehouseFulfilmentConfigId = await db.Warehouses
                    .AsNoTracking()
                    .Where(w => w.Id == warehouseId)
                    .Select(w => w.FulfilmentProviderConfigurationId)
                    .FirstAsync();
                warehouseFulfilmentConfigId.ShouldBe(keepId);

                var syncLog = await db.FulfilmentSyncLogs.AsNoTracking().FirstAsync(l => l.Id == syncLogId);
                syncLog.ProviderConfigurationId.ShouldBe(keepId);

                var webhookLogs = await db.FulfilmentWebhookLogs.AsNoTracking().OrderBy(w => w.MessageId).ToListAsync();
                webhookLogs.Count.ShouldBe(2);
                webhookLogs.ShouldAllBe(w => w.ProviderConfigurationId == keepId);
                webhookLogs.Select(w => w.MessageId).ShouldBe(["msg-shared", "msg-unique"]);

                // 4. Verify the unique index now rejects new duplicate inserts
                await Should.ThrowAsync<SqliteException>(() =>
                    db.Database.ExecuteSqlRawAsync(
                        """
                        INSERT INTO merchelloProviderConfigurations
                            (Id, ProviderKey, DisplayName, IsEnabled, SortOrder, CreateDate, UpdateDate, ProviderType, InventorySyncMode)
                        VALUES
                            ({0}, 'shipbob', 'Another ShipBob', 1, 2, {1}, {1}, {2}, 0);
                        """,
                        Guid.NewGuid(), now, ProviderConfigurationTypes.Fulfilment));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempDbPath))
            {
                try { File.Delete(tempDbPath); } catch { /* best-effort cleanup */ }
            }
        }
    }
}
