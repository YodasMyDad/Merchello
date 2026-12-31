using System.Data.Common;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// A customer is erased while an import runs, and the import ends before the erasure has told it. Also: an erasure that no
/// server can finish does not stand in the way of everything else.
/// </summary>
[Collection("Integration Tests")]
public class UnfinishedErasureTests
{
    private const string Email = "jo@example.com";
    private const string CreatedAgain = "may have created them again";

    private static readonly string Csv =
        "Email,First Name,Phone\n" +
        string.Concat(Enumerable.Range(1, 60).Select(i => $"person{i}@example.org,Someone,\n")) +
        $"{Email},Jo,+44 20 7946 0999\n";

    private readonly ServiceTestFixture _fixture;
    private readonly IDataSyncService _sync;

    public UnfinishedErasureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _sync = _fixture.GetService<IDataSyncService>();
    }

    [Fact]
    public async Task ImportThatEndsRightAfterTheErasureIsSaved_TellsStaff()
    {
        var customer = await CreateCustomerAsync(Email);
        var started = new TaskCompletionSource();
        var erased = new TaskCompletionSource();
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            started.SetResult();
            await erased.Task;
            return await GetCustomerProcessor().ImportAsync(context);
        }));
        var runId = await DataSyncTestServices.QueueImportAsync(server, Csv);
        var import = Task.Run(() => server.TryProcessNextQueuedRunAsync());
        await started.Task;

        // The first thing the erasure asks about runs, after it is saved, is which imports are running.
        await EraseAsync(customer, new BeforeFirstRunQuery(async () =>
        {
            erased.SetResult();
            await import;
        }));

        (await CountCustomersAsync()).ShouldBe(1, "the import has to create the customer again, or this proves nothing");
        (await GetRunAsync(runId)).StageMessage!.ShouldContain(CreatedAgain);
    }

    [Fact]
    public async Task ErasureThatStopsRightAfterItIsSaved_StillReachesARunningImport()
    {
        var customer = await CreateCustomerAsync(Email);
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            await EraseAsync(customer, new BeforeFirstRunQuery(() => throw new IOException("The server stops."), isEveryQuery: true));
            return await GetCustomerProcessor().ImportAsync(context);
        }));
        var runId = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await server.TryProcessNextQueuedRunAsync();

        (await CountCustomersAsync()).ShouldBe(1, "the import has to create the customer again, or this proves nothing");
        (await GetRunAsync(runId)).StageMessage!.ShouldContain(CreatedAgain);
    }

    [Theory]
    [InlineData(1, true)] // Another server may still be busy with it.
    [InlineData(11, false)]
    public async Task ErasureThatThisServerCannotRead_CountsOnlyWhileItCanBeGoingOn(int minutesAgo, bool counts)
    {
        await using (var db = _fixture.CreateDbContext())
        {
            var otherKeys = new EphemeralDataProtectionProvider();
            var pending = DataSyncPendingErasures.Create(
                otherKeys,
                new DataSyncErasureSubject { CustomerIds = [Guid.NewGuid()], Emails = ["old@example.com"], FullName = "Old" },
                DataSyncErasureMarks.Create(otherKeys, ["old@example.com"]))!;
            pending.DateCreatedUtc = DateTime.UtcNow.AddMinutes(-minutesAgo);
            db.DataSyncSessions.Add(pending);
            await db.SaveChangesAsync();
        }

        var importId = await DataSyncTestServices.QueueImportAsync(_sync, Csv);
        await _sync.TryProcessNextQueuedRunAsync();
        var export = await _sync.StartExportAsync(new StartDataSyncExportDto { EntityType = DataSyncEntityType.Customers }, null, null);
        await _sync.TryProcessNextQueuedRunAsync();

        ((await GetRunAsync(importId)).StageMessage!.Contains(CreatedAgain)).ShouldBe(counts);
        var file = await _sync.OpenRunArtifactAsync(export.ResultObject!.Id, "export");
        file?.Stream.Dispose();
        (file == null).ShouldBe(counts);
    }

    [Fact]
    public async Task CustomerWhoIsErasedBetweenTwoBatches_DoesNotGetTheirDetailsBack()
    {
        var builder = _fixture.CreateDataBuilder();
        for (var i = 0; i < 600; i++)
        {
            builder.CreateCustomer($"c{i}@example.com");
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var ids = Enumerable.Range(0, 600).Select(i => $"c{i}@example.com").ToList();
        Customer last;
        await using (var db = _fixture.CreateDbContext())
        {
            last = await db.Customers.AsNoTracking().SingleAsync(c => c.Email == "c599@example.com");
        }

        var isErased = false;
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
            await GetCustomerProcessor().ImportAsync(new DataSyncProcessingContext
            {
                Run = context.Run,
                Document = context.Document,
                Options = context.Options,
                Plan = context.Plan,
                TargetToSourceMap = context.TargetToSourceMap,
                ReportProgressAsync = async (progress, _) =>
                {
                    if (!isErased && progress.ProcessedItems < progress.TotalItems)
                    {
                        isErased = true;
                        await EraseAsync(last);
                    }
                }
            })));
        await DataSyncTestServices.QueueImportAsync(server, "Email,Phone\n" + string.Concat(ids.Select(email => $"{email},+44 7700 900123\n")));

        await server.TryProcessNextQueuedRunAsync();

        isErased.ShouldBeTrue();
        await using var verify = _fixture.CreateDbContext();
        (await verify.Customers.SingleAsync(c => c.Id == last.Id)).Phone.ShouldBeNull();
        (await verify.Customers.CountAsync(c => c.Phone == "+44 7700 900123")).ShouldBeGreaterThan(500);
    }

    private IDataSyncEntityProcessor GetCustomerProcessor() =>
        _fixture.GetService<IEnumerable<IDataSyncEntityProcessor>>().Single(p => p.EntityType == DataSyncEntityType.Customers);

    private async Task<Customer> CreateCustomerAsync(string email)
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(email);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return customer;
    }

    private async Task EraseAsync(Customer customer, params IInterceptor[] interceptors)
    {
        using var scope = _fixture.CreateScope();
        object[] arguments = interceptors.Length == 0 ? [] : [_fixture.CreateScopeProvider(interceptors)];
        var erased = await ActivatorUtilities.CreateInstance<CustomerPrivacyService>(scope.ServiceProvider, arguments)
            .EraseCustomerAsync(new EraseCustomerParameters { CustomerId = customer.Id, Reason = "Request" });
        erased.Success.ShouldBeTrue(string.Join("; ", erased.Messages.Select(m => m.Message)));
    }

    private async Task<int> CountCustomersAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Customers.CountAsync(c => c.Email == Email);
    }

    private async Task<DataSyncRun> GetRunAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncRuns.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    private sealed class BeforeFirstRunQuery(Func<Task> action, bool isEveryQuery = false) : DbCommandInterceptor
    {
        private int _count;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await RunAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await RunAsync(command);
            return result;
        }

        private async Task RunAsync(DbCommand command)
        {
            if (command.CommandText.Contains("merchelloDataSyncRun") && (Interlocked.Increment(ref _count) == 1 || isEveryQuery))
            {
                await action();
            }
        }
    }
}
