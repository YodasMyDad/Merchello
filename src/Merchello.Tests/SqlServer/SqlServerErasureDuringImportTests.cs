using System.Data.Common;
using System.Text;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Customers are erased and deleted while an import saves its batches, on SQL Server without row versions, its default. A
/// batch locks its records first, and then its run through their foreign key. A removal must never hold what the batch
/// needs while it waits for the batch.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerErasureDuringImportTests(SqlServerFixture fixture, ITestOutputHelper output)
{
    private const int RemovedOfEachKind = 12;

    /// <summary>
    /// The batch is started at the worst moment: right before the removal reads the records of imports.
    /// </summary>
    [SqlServerFact]
    public async Task BatchThatIsSavedWhileTheRecordsAreRead_IsNotBlocked()
    {
        var services = fixture.ResetServices();
        var customer = (await CreateCustomersAsync(services, "jo", 1)).Single();
        var runId = Guid.NewGuid();
        await using (var db = services.CreateDbContext())
        {
            db.DataSyncRuns.Add(new DataSyncRun
            {
                Id = runId, Direction = DataSyncDirection.Import, EntityType = DataSyncEntityType.Orders, SourceAdapterAlias = "generic",
                Status = DataSyncRunStatus.Running, StartedAtUtc = DateTime.UtcNow, CompletedAtUtc = DateTime.UtcNow, DateCreatedUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        Task? batch = null;
        async Task StartBatchAsync()
        {
            if (batch == null)
            {
                batch = Task.Run(async () =>
                {
                    await using var db = services.CreateDbContext();
                    db.DataSyncRunRecords.Add(new DataSyncRunRecord
                    {
                        RunId = runId, EntityKind = "Invoice", EntityId = Guid.NewGuid(), Action = DataSyncRecordAction.Created,
                        ExternalKey = "1001", DateCreatedUtc = DateTime.UtcNow
                    });
                    await db.SaveChangesAsync();
                });
                await Task.WhenAny(batch, Task.Delay(1500));
            }
        }

        using var scope = services.CreateScope();
        var privacy = ActivatorUtilities.CreateInstance<CustomerPrivacyService>(
            scope.ServiceProvider, InterceptedScopeProviderFactory.Create(services, new BeforeRecordsAreRead(StartBatchAsync)));

        var erasure = privacy.EraseCustomerAsync(new EraseCustomerParameters { CustomerId = customer.Id, Reason = "GDPR" });
        await Task.WhenAny(erasure);
        await batch!;
        var erased = await erasure;

        erased.Success.ShouldBeTrue(string.Join("; ", erased.Messages.Select(m => m.Message)));
        erased.ResultObject!.Warnings.ShouldNotContain(w => w.Contains("could be removed"));
    }

    [SqlServerFact]
    public async Task OrderImport_AndRemovals_BothSucceed() =>
        await RunTogetherAsync(DataSyncEntityType.Orders, 400, BuildOrdersCsv);

    [SqlServerFact]
    public async Task ReviewImport_AndRemovals_BothSucceed() =>
        await RunTogetherAsync(DataSyncEntityType.Reviews, 2000, BuildReviewsCsv);

    [SqlServerFact]
    public async Task ShippingImport_AndRemovals_BothSucceed() =>
        await RunTogetherAsync(DataSyncEntityType.Shipping, 2000, BuildShippingCsv);

    [SqlServerFact]
    public async Task CustomerImport_AndRemovals_BothSucceed() =>
        await RunTogetherAsync(DataSyncEntityType.Customers, 2000, BuildCustomersCsv);

    /// <summary>
    /// The real import with its real batches, twice, while customers are erased and deleted at random moments. Some of the
    /// erased ones are in the file.
    /// </summary>
    private async Task RunTogetherAsync(DataSyncEntityType entityType, int rows, Func<string, int, string> buildCsv)
    {
        for (var round = 1; round <= 2; round++)
        {
            var seed = Random.Shared.Next();
            output.WriteLine($"{entityType} round {round}, seed {seed}");
            var random = new Random(seed);
            var services = fixture.ResetServices();
            var builder = services.CreateDataBuilder();
            builder.CreateWarehouse("Import Warehouse");
            var product = builder.CreateProductRoot("Mug");
            product.RootUrl = "products/mug";
            await builder.SaveChangesAsync();
            var inFile = await CreateCustomersAsync(services, "infile", RemovedOfEachKind);
            var other = await CreateCustomersAsync(services, "other", RemovedOfEachKind);
            var sync = services.GetService<IDataSyncService>();
            var runId = await QueueAsync(sync, entityType, buildCsv($"r{round}", rows));

            var isImporting = true;
            var import = Task.Run(async () =>
            {
                try
                {
                    await sync.TryProcessNextQueuedRunAsync();
                }
                finally
                {
                    isImporting = false;
                }
            });
            var duringImport = 0;
            try
            {
                foreach (var (customer, isErasure) in inFile.Select(c => (c, true)).Concat(other.Select(c => (c, false))).OrderBy(_ => random.Next()).ToList())
                {
                    await Task.Delay(random.Next(0, 80));
                    duringImport += isImporting ? 1 : 0;
                    using var scope = services.CreateScope();
                    if (isErasure)
                    {
                        var erased = await scope.ServiceProvider.GetRequiredService<ICustomerPrivacyService>().EraseCustomerAsync(
                            new EraseCustomerParameters { CustomerId = customer.Id, Reason = "GDPR", AllowEraseWithOpenOrders = true });
                        erased.Success.ShouldBeTrue(string.Join("; ", erased.Messages.Select(m => m.Message)));
                        erased.ResultObject!.Warnings.ShouldNotContain(w => w.Contains("could be removed"));
                    }
                    else
                    {
                        var deleted = await scope.ServiceProvider.GetRequiredService<ICustomerService>().DeleteAsync(customer.Id);
                        deleted.Success.ShouldBeTrue(string.Join("; ", deleted.Messages.Select(m => m.Message)));
                        deleted.Messages.ShouldNotContain(m => m.Message!.Contains("could be removed"));
                    }
                }
            }
            finally
            {
                // Also after a failure: the next test empties the database.
                await Task.WhenAny(import);
            }

            await import;
            var run = (await sync.GetRunAsync(runId))!;
            output.WriteLine($"{duringImport} removals during the import. {run.Status}: {run.StageMessage}");
            await using var db = services.CreateDbContext();
            var errors = await db.DataSyncIssues.Where(i => i.Severity == DataSyncIssueSeverity.Error).Select(i => i.Code + " " + i.Message).Take(3).ToListAsync();
            run.Status.ShouldBeOneOf([DataSyncRunStatus.Completed, DataSyncRunStatus.CompletedWithErrors], $"{run.ErrorMessage} {string.Join("; ", errors)}");
            run.ErrorCount.ShouldBe(0, string.Join("; ", errors));
            run.ItemsProcessed.ShouldBeGreaterThan(0);
            duringImport.ShouldBeGreaterThan(0, "otherwise this proves nothing");
            (await db.DataSyncRunRecords.CountAsync(r => r.ExternalKey!.Contains("infile"))).ShouldBe(0);
            (await db.DataSyncSessions.CountAsync(s => s.Status == DataSyncSessionStatus.Committed && s.Id != run.SessionId))
                .ShouldBe(0, "every removal was finished");
        }
    }

    private static async Task<List<Customer>> CreateCustomersAsync(ServiceTestFixture services, string name, int count)
    {
        var builder = services.CreateDataBuilder();
        var customers = Enumerable.Range(1, count).Select(i => builder.CreateCustomer($"{name}{i}@example.com", "Jo", $"Bloggs {name}{i}")).ToList();
        await builder.SaveChangesAsync();
        services.DbContext.ChangeTracker.Clear();
        return customers;
    }

    private static async Task<Guid> QueueAsync(IDataSyncService sync, DataSyncEntityType entityType, string csv)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var session = await sync.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream, FileName = "import.csv", EntityType = entityType
        });
        session.Success.ShouldBeTrue(string.Join("; ", session.Messages.Select(m => m.Message)));
        var run = await sync.CommitSessionAsync(session.ResultObject!.Id, "user", "User");
        run.Success.ShouldBeTrue(string.Join("; ", run.Messages.Select(m => m.Message)));
        return run.ResultObject!.Id;
    }

    // Every 30th row is one of the customers who are erased.
    private static string GetEmail(int row) =>
        row % 30 == 0 && row / 30 <= RemovedOfEachKind ? $"infile{row / 30}@example.com" : $"buyer{row}@example.org";

    private static string BuildOrdersCsv(string prefix, int rows) =>
        "Name,Email,Created at,Financial Status,Paid at,Fulfillment Status,Currency,Subtotal,Shipping,Taxes,Total,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku,Billing Name,Billing Address1,Billing City,Billing Zip,Billing Country,Shipping Name,Shipping Address1,Shipping City,Shipping Zip,Shipping Country\n" +
        string.Concat(Enumerable.Range(1, rows).Select(i =>
            $"#{prefix}{i},{GetEmail(i)},2025-01-02 10:00:00 +0000,paid,2025-01-02 10:00:00 +0000,fulfilled,GBP,10,0,0,10,1,Mug,10,MUG,Buyer {i},{i} High Street,Leeds,LS1 1AA,GB,Buyer {i},{i} High Street,Leeds,LS1 1AA,GB\n"));

    private static string BuildReviewsCsv(string prefix, int rows) =>
        "title,body,rating,review_date,reviewer_name,reviewer_email,product_id,product_handle,reply,reply_date,picture_urls,ip_address,location,curated,verified_buyer,source,id\n" +
        string.Concat(Enumerable.Range(1, rows).Select(i =>
            $"Title {i},Body {i},5,2025-11-20 14:30:00 UTC,Buyer {i},{GetEmail(i)},1001,mug,,,,,,ok,false,web,{prefix}-{i}\n"));

    private static string BuildShippingCsv(string prefix, int rows) =>
        "Shipping Option,Warehouse / Location,Profile,Zone,Country Code,State / Province Code,Rate Type,Rate,Currency,Rate Mode,Min Order Value,Max Order Value,Min Weight (kg),Max Weight (kg),Min Quantity,Max Quantity,Min Delivery Days,Max Delivery Days,Next Day,Enabled,Provider,Service Code,Description\n" +
        string.Concat(Enumerable.Range(1, rows).Select(i =>
            $"Option {prefix} {i},Import Warehouse,General,UK,GB,,flat,{i}.50,GBP,fixed,,,,,,,2,4,false,true,,,Asked by {GetEmail(i)}\n"));

    private static string BuildCustomersCsv(string prefix, int rows) =>
        "Email,First Name,Last Name,Phone\n" +
        string.Concat(Enumerable.Range(1, rows).Select(i => $"{GetEmail(i)},Buyer,{prefix} {i},\n"));

    private sealed class BeforeRecordsAreRead(Func<Task> action) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM [merchelloDataSyncRunRecords]", StringComparison.Ordinal))
            {
                await action();
            }

            return result;
        }
    }
}
