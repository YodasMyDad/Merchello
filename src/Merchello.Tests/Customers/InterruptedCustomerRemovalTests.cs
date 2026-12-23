using System.Data.Common;
using System.Text;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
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
/// Imports and exports are cleaned after the removal of the customer is saved. If that is interrupted, it is finished
/// later, and an import that starts in the meantime still sees that the customer was removed.
/// </summary>
[Collection("Integration Tests")]
public class InterruptedCustomerRemovalTests
{
    private const string Email = "jo@example.com";
    private const string Csv = $"Email,First Name,Phone\n{Email},Jo,+44 20 7946 0999\n";

    private readonly ServiceTestFixture _fixture;
    private readonly IDataSyncService _sync;

    public InterruptedCustomerRemovalTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _sync = _fixture.GetService<IDataSyncService>();
    }

    [Fact]
    public async Task RemovalThatIsInterrupted_TellsStaff_AndIsFinishedByTheCleanUp()
    {
        var customer = await CreateCustomerAsync();
        var file = await AddFinishedImportAsync(customer.Id);

        var warnings = await EraseWithBrokenCleanUpAsync(customer);

        warnings.ShouldContain(w => w.StartsWith("Not everything about this customer could be removed") && w.Contains("within 6 hours"));
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Customers.SingleAsync()).IsAnonymized.ShouldBeTrue();
            var pending = await db.DataSyncSessions.SingleAsync();
            pending.SourceAdapterAlias.ShouldBe(DataSyncPendingErasures.Alias);
            $"{pending.OptionsJson}{pending.TransformsJson}".ShouldNotContain("example", Case.Insensitive, "the address is encrypted");
        }

        // It can still be busy on another server.
        await _sync.DeleteUnusedLocalFilesAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            var pending = await db.DataSyncSessions.SingleAsync();
            pending.DateCreatedUtc = DateTime.UtcNow.AddHours(-1);
            await db.SaveChangesAsync();
        }

        await _sync.DeleteUnusedLocalFilesAsync();

        File.Exists(file).ShouldBeFalse();
        await using var verify = _fixture.CreateDbContext();
        (await verify.DataSyncSessions.CountAsync()).ShouldBe(0);
        var run = await verify.DataSyncRuns.Include(r => r.Records).Include(r => r.Issues).SingleAsync();
        run.InputFilePath.ShouldBeNull();
        run.ErrorMessage!.ShouldNotContain(Email);
        run.Records.Single().ExternalKey!.ShouldEndWith("@deleted.invalid");
        run.Issues.Single().RawValue.ShouldBeNull();
    }

    [Fact]
    public async Task ImportThatStartsAfterAnInterruptedRemoval_FindsTheCustomerItself()
    {
        var customer = await CreateCustomerAsync();
        var runId = await DataSyncTestServices.QueueImportAsync(_sync, Csv);
        await EraseWithBrokenCleanUpAsync(customer);
        (await GetRunAsync(runId)).InputFilePath.ShouldNotBeNull("nothing was cleaned yet");

        await _sync.TryProcessNextQueuedRunAsync();

        var run = await GetRunAsync(runId);
        (run.Status, run.InputFilePath).ShouldBe((DataSyncRunStatus.Failed, null));
        await using var db = _fixture.CreateDbContext();
        (await db.Customers.CountAsync(c => c.Email == Email)).ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovalThatIsFinished_LeavesNoTrace(bool isHardDelete)
    {
        var customer = await CreateCustomerAsync();
        await AddFinishedImportAsync(customer.Id);

        if (isHardDelete)
        {
            (await _fixture.GetService<ICustomerService>().DeleteAsync(customer.Id)).Success.ShouldBeTrue();
        }
        else
        {
            (await EraseAsync(customer)).ShouldBeEmpty();
        }

        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncSessions.CountAsync()).ShouldBe(0);
        (await db.DataSyncRuns.SingleAsync()).OptionsJson.ShouldBeNull();
    }

    /// <summary>
    /// For example after the keys were lost. The row then goes with the other old rows.
    /// </summary>
    [Fact]
    public async Task InterruptedRemovalThatNobodyCanRead_IsRemovedWithOldRuns()
    {
        await using (var db = _fixture.CreateDbContext())
        {
            var pending = DataSyncPendingErasures.Create(
                new EphemeralDataProtectionProvider(),
                new DataSyncErasureSubject { CustomerIds = [Guid.NewGuid()], Emails = [Email], FullName = "Jo Bloggs" },
                mark: null)!;
            pending.DateCreatedUtc = pending.DateUpdatedUtc = DateTime.UtcNow.AddDays(-400);
            db.DataSyncSessions.Add(pending);
            await db.SaveChangesAsync();
        }

        await _sync.DeleteUnusedLocalFilesAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.DataSyncSessions.CountAsync()).ShouldBe(1, "another server may be able to read it");
        }

        await _sync.CleanupExpiredAsync();
        await using var verify = _fixture.CreateDbContext();
        (await verify.DataSyncSessions.CountAsync()).ShouldBe(0);
    }

    /// <summary>
    /// In the customer's own records too: an address that can be someone else's stays, and staff are told where.
    /// </summary>
    [Fact]
    public async Task TextWithAnAddressThatCanBeSomeoneElses_IsKept_AndStaffAreTold()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(Email, "Jo", "Bloggs");
        var invoice = builder.CreateInvoice(total: 10m, customer: customer);
        invoice.CancellationReason = $"Asked by _{Email}, confirmed to {Email}";
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var warnings = await EraseAsync(customer);

        warnings.ShouldHaveSingleItem().ShouldContain($"Invoice {invoice.Id}");
        warnings[0].ShouldNotContain(Email);
        await using var db = _fixture.CreateDbContext();
        var reason = (await db.Invoices.SingleAsync()).CancellationReason!;
        reason.ShouldStartWith($"Asked by _{Email}, confirmed to ");
        reason.ShouldNotEndWith(Email);
    }

    private async Task<List<string>> EraseWithBrokenCleanUpAsync(Customer customer)
    {
        using var scope = _fixture.CreateScope();
        var privacy = ActivatorUtilities.CreateInstance<CustomerPrivacyService>(
            scope.ServiceProvider, InterceptedScopeProviderFactory.Create(_fixture, new FailingRunWrites()));
        var erased = await privacy.EraseCustomerAsync(new EraseCustomerParameters { CustomerId = customer.Id, Reason = "GDPR" });
        erased.Success.ShouldBeTrue(string.Join("; ", erased.Messages.Select(m => m.Message)));
        return [.. erased.ResultObject!.Warnings];
    }

    private async Task<List<string>> EraseAsync(Customer customer)
    {
        var erased = await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(
            new EraseCustomerParameters { CustomerId = customer.Id, Reason = "GDPR", AllowEraseWithOpenOrders = true });
        erased.Success.ShouldBeTrue(string.Join("; ", erased.Messages.Select(m => m.Message)));
        return [.. erased.ResultObject!.Warnings];
    }

    private async Task<Customer> CreateCustomerAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer(Email, "Jo", "Bloggs");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return customer;
    }

    private async Task<string> AddFinishedImportAsync(Guid customerId)
    {
        var (_, path, stream) = await _fixture.GetService<IDataSyncArtifactService>().CreateArtifactAsync("sessions", "customers.csv");
        await using (stream)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(Csv));
        }

        await using var db = _fixture.CreateDbContext();
        db.DataSyncRuns.Add(new DataSyncRun
        {
            Direction = DataSyncDirection.Import,
            EntityType = DataSyncEntityType.Customers,
            Status = DataSyncRunStatus.CompletedWithErrors,
            InputFilePath = path,
            ErrorMessage = $"Could not save {Email}",
            Records = [new DataSyncRunRecord { EntityKind = "Customer", EntityId = customerId, ExternalKey = Email }],
            Issues = [new DataSyncIssue { Code = "phone", EntityKey = Email, Message = "Odd phone", RawValue = "+44 20 7946 0999" }]
        });
        await db.SaveChangesAsync();
        return path;
    }

    private async Task<DataSyncRun> GetRunAsync(Guid runId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
    }

    /// <summary>
    /// The database goes away after the removal is saved.
    /// </summary>
    private sealed class FailingRunWrites : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            IsRunWrite(command) ? throw new IOException("connection lost") : ValueTask.FromResult(result);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            IsRunWrite(command) ? throw new IOException("connection lost") : ValueTask.FromResult(result);

        private static bool IsRunWrite(DbCommand command) =>
            command.CommandText.Contains("UPDATE", StringComparison.Ordinal) &&
            (command.CommandText.Contains("merchelloDataSyncRun", StringComparison.Ordinal) ||
             command.CommandText.Contains("merchelloDataSyncIssues", StringComparison.Ordinal));
    }
}
