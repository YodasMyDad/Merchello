using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.ProductSync.Models;
using Merchello.Tests.DataSync;
using Merchello.Tests.ProductSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// SQL Server reports a query that is cancelled while it runs as a database error. The run must still end as cancelled.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerSyncCancellationTests(SqlServerFixture fixture)
{
    private const string Csv = "Email,First Name\none@example.com,One\n";

    public enum StoppedBy
    {
        Staff,
        Erasure,
        ErasureAndShutdown,
        Shutdown
    }

    [SqlServerTheory]
    [InlineData(StoppedBy.Staff, DataSyncRunStatus.Cancelled, "Cancelled by user.")]
    [InlineData(StoppedBy.Erasure, DataSyncRunStatus.Cancelled, DataSyncService.ExportStoppedByErasureMessage)]
    [InlineData(StoppedBy.ErasureAndShutdown, DataSyncRunStatus.Cancelled, DataSyncService.ExportStoppedByErasureMessage)]
    [InlineData(StoppedBy.Shutdown, DataSyncRunStatus.Failed,
        "The export was interrupted because the site was stopped or restarted. No file was created. Start the export again.")]
    public async Task ExportThatIsStoppedDuringAQuery_SaysWhatStoppedIt(StoppedBy stoppedBy, DataSyncRunStatus status, string message)
    {
        var services = fixture.ResetServices();
        var builder = services.CreateDataBuilder();
        var customer = builder.CreateCustomer("jo@example.com");
        await builder.SaveChangesAsync();
        using var siteStopping = new CancellationTokenSource();
        Exception? thrown = null;
        DataSyncService server = null!;
        Guid runId = default;
        server = DataSyncTestServices.CreateServer(
            services,
            new FakeDataSyncProcessor(export: async ct =>
            {
                await using var db = services.CreateDbContext();
                var query = db.Database.ExecuteSqlRawAsync("WAITFOR DELAY '00:00:25'", ct);
                await Task.Delay(500, CancellationToken.None);
                if (stoppedBy == StoppedBy.Staff)
                {
                    (await server.CancelRunAsync(runId)).Success.ShouldBeTrue();
                }

                if (stoppedBy is StoppedBy.Erasure or StoppedBy.ErasureAndShutdown)
                {
                    (await services.GetService<ICustomerPrivacyService>().EraseCustomerAsync(
                        new EraseCustomerParameters { CustomerId = customer.Id, Reason = "GDPR" })).Success.ShouldBeTrue();
                }

                if (stoppedBy is StoppedBy.Shutdown or StoppedBy.ErasureAndShutdown)
                {
                    await siteStopping.CancelAsync();
                }

                thrown = await Record.ExceptionAsync(() => query);
                await query;
            }),
            // The heartbeat of this server is what notices the erasure
            heartbeatInterval: stoppedBy == StoppedBy.Erasure ? null : TimeSpan.FromHours(1));
        var start = await server.StartExportAsync(new StartDataSyncExportDto { EntityType = DataSyncEntityType.Customers }, null, null);
        runId = start.ResultObject!.Id;

        await server.TryProcessNextQueuedRunAsync(siteStopping.Token);

        thrown.ShouldBeOfType<SqlException>("otherwise this test proves nothing");
        await using var db = services.CreateDbContext();
        var run = await db.DataSyncRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
        (run.Status, run.StageMessage).ShouldBe((status, message));
        run.OutputFilePath.ShouldBeNull();
    }

    [SqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealDatabaseError_IsAFailure_AlsoWhenTheRunIsCancelledToo(bool isCancelled)
    {
        var services = fixture.ResetServices();
        DataSyncService server = null!;
        server = DataSyncTestServices.CreateServer(services, new FakeDataSyncProcessor(async context =>
        {
            await using var db = services.CreateDbContext();
            var error = await Record.ExceptionAsync(() => db.Database.ExecuteSqlRawAsync("SELECT 1 / 0"));
            if (isCancelled)
            {
                (await server.CancelRunAsync(context.Run.Id)).Success.ShouldBeTrue();
            }

            throw error!;
        }));
        var runId = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await server.TryProcessNextQueuedRunAsync();

        await using var db = services.CreateDbContext();
        var run = await db.DataSyncRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
        run.Status.ShouldBe(DataSyncRunStatus.Failed);
        run.ErrorMessage!.ShouldContain("Divide by zero");
    }

    /// <summary>
    /// Guard: the loops over the rows go on after a row that fails, and the end of the run must still notice the cancellation.
    /// It did before too, from the next progress report.
    /// </summary>
    [SqlServerFact]
    public async Task InventoryImport_CancelledDuringItsLastRow_IsCancelled()
    {
        using var services = await CreateServicesWithRowVersionsAsync();
        var productId = await SeedProductAsync(services);
        var runner = new DataSyncTestRunner(services);
        var (headers, rows) = CsvTestEditor.Read(await runner.ExportAsync(DataSyncEntityType.Inventory));
        rows.Single()["On hand"] = "7";

        await RunBehindALockAsync(
            services,
            db => db.ProductWarehouses.Where(w => w.ProductId == productId).ExecuteUpdateAsync(s => s.SetProperty(w => w.Stock, w => w.Stock)),
            () => runner.ImportAsync(DataSyncEntityType.Inventory, CsvTestEditor.Write(headers, rows)),
            async () =>
            {
                await using var staff = services.CreateDbContext();
                var runId = await staff.DataSyncRuns.Where(r => r.Status == DataSyncRunStatus.Running).Select(r => r.Id).SingleAsync();
                (await services.GetService<IDataSyncService>().CancelRunAsync(runId)).Success.ShouldBeTrue();
            });

        await using var db = services.CreateDbContext();
        var run = await db.DataSyncRuns.AsNoTracking().SingleAsync(r => r.Direction == DataSyncDirection.Import);
        run.Status.ShouldBe(DataSyncRunStatus.Cancelled, run.ErrorMessage);
        (await db.ProductWarehouses.AsNoTracking().SingleAsync(w => w.ProductId == productId)).Stock.ShouldBe(3);
    }

    /// <summary>
    /// Guard: the product sync noticed this before too, when it saved the end of the run.
    /// </summary>
    [SqlServerFact]
    public async Task ProductSyncImport_WhenTheSiteStopsDuringItsLastProduct_SaysSo()
    {
        using var services = await CreateServicesWithRowVersionsAsync();
        var productId = await SeedProductAsync(services);
        var runner = new ProductSyncTestRunner(services);
        var (headers, rows) = CsvTestEditor.Read(await runner.ExportAsync(ProductSyncProfile.ShopifyStrict));
        rows.Single()["Variant Price"] = "8.00";
        using var siteStopping = new CancellationTokenSource();

        await RunBehindALockAsync(
            services,
            db => db.Products.Where(p => p.Id == productId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Price, p => p.Price)),
            () => runner.ImportUntilStoppedAsync(CsvTestEditor.Write(headers, rows), siteStopping.Token),
            siteStopping.CancelAsync);

        await using var db = services.CreateDbContext();
        var run = await db.ProductSyncRuns.AsNoTracking().SingleAsync(r => r.Direction == ProductSyncDirection.Import);
        (run.Status, run.ErrorMessage).ShouldBe((ProductSyncRunStatus.Failed, "Product sync run was interrupted by host shutdown."));
        (await db.ProductSyncIssues.AsNoTracking().Where(i => i.RunId == run.Id).Select(i => i.Code).ToListAsync()).ShouldBe(["run_cancelled"]);
    }

    /// <summary>
    /// Its own database, because the setting is for the whole database. With it, only the write waits for the lock.
    /// </summary>
    private static async Task<SqlServerServiceTestFixture> CreateServicesWithRowVersionsAsync()
    {
        var services = new SqlServerServiceTestFixture();
        await using var db = services.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE");
        return services;
    }

    private static async Task<Guid> SeedProductAsync(ServiceTestFixture services)
    {
        var builder = services.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main");
        var root = builder.CreateProductRoot("Locked");
        root.RootUrl = "locked";
        var product = builder.CreateProduct("Locked", root, 5m);
        product.Sku = "LOCKED";
        builder.AddWarehouseToProductRoot(root, warehouse, 1);
        builder.CreateProductWarehouse(product, warehouse, stock: 3);
        await builder.SaveChangesAsync();
        return product.Id;
    }

    /// <summary>
    /// Starts <paramref name="run"/> while the shop holds a lock, and stops it when it waits for that lock.
    /// </summary>
    private static async Task RunBehindALockAsync(
        ServiceTestFixture services, Func<MerchelloDbContext, Task> takeLock, Func<Task> run, Func<Task> stop)
    {
        await using var shop = services.CreateDbContext();
        await using var transaction = await shop.Database.BeginTransactionAsync();
        await takeLock(shop);
        await using var locks = await SqlServerLockWatcher.StartAsync(shop);
        var running = Task.Run(run);
        await Task.WhenAny(running, locks.WaitForFirstAsync());
        running.IsCompleted.ShouldBeFalse("it has to wait for the lock");
        await stop();
        await running;
        await transaction.RollbackAsync();
    }
}
