using System.Collections.Concurrent;
using System.Data.Common;
using Merchello.Core.DataSync.Models;
using Merchello.Core.ProductSync.Models;
using Merchello.Tests.DataSync;
using Merchello.Tests.ProductSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Two servers that each pick another waiting import. With row versions, as on Azure SQL, neither sees what the other has
/// not committed yet. So a claim takes a lock that all servers share.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerDataSyncClaimTests
{
    private const string Csv = "Email,First Name\none@example.com,One\n";

    [SqlServerFact]
    public async Task ClaimOfAnotherServerThatIsNotCommittedYet_IsWaitedFor()
    {
        // Its own database, because the setting is for the whole database.
        using var services = new SqlServerServiceTestFixture();
        await using var otherServer = services.CreateDbContext();
        await otherServer.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE");
        var started = 0;
        var server = DataSyncTestServices.CreateServer(services, new FakeDataSyncProcessor(_ =>
        {
            Interlocked.Increment(ref started);
            return Task.FromResult(new DataSyncProcessingResult());
        }));
        var first = await DataSyncTestServices.QueueImportAsync(server, Csv);
        var second = await DataSyncTestServices.QueueImportAsync(server, Csv);

        // The other server read the queue before the first import was in it.
        await using var transaction = await otherServer.Database.BeginTransactionAsync();
        await otherServer.Database.ExecuteSqlRawAsync(
            "EXEC sp_getapplock @Resource = 'merchello:datasync-claim', @LockMode = 'Exclusive', @LockOwner = 'Transaction'");
        await otherServer.DataSyncRuns.Where(r => r.Id == second).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, DataSyncRunStatus.Running)
            .SetProperty(r => r.CompletedAtUtc, _ => DateTime.UtcNow));

        var claim = Task.Run(() => server.TryProcessNextQueuedRunAsync());
        await Task.WhenAny(claim, Task.Delay(TimeSpan.FromSeconds(2)));
        claim.IsCompleted.ShouldBeFalse("it has to wait for the other claim");
        await transaction.CommitAsync();

        (await claim).ShouldBeFalse();
        started.ShouldBe(0, "the other server is running an import");
        await using var db = services.CreateDbContext();
        (await db.DataSyncRuns.SingleAsync(r => r.Id == first)).Status.ShouldBe(DataSyncRunStatus.Queued);
    }

    /// <summary>
    /// The imports of DataSync and of the older product sync change the same products, so their claims share the lock.
    /// </summary>
    [SqlServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClaimOfTheOtherKindOfImportThatIsNotCommittedYet_IsWaitedFor(bool isProductSync)
    {
        using var services = new SqlServerServiceTestFixture();
        await using var otherServer = services.CreateDbContext();
        await otherServer.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE");
        var dataSync = DataSyncTestServices.CreateServer(services, new FakeDataSyncProcessor());
        var productSync = new ProductSyncTestRunner(services);
        await DataSyncTestServices.QueueImportAsync(dataSync, Csv);
        await productSync.QueueImportAsync("Handle,Title\nshirt,Shirt\n");

        await using var transaction = await otherServer.Database.BeginTransactionAsync();
        await otherServer.Database.ExecuteSqlRawAsync(
            "EXEC sp_getapplock @Resource = 'merchello:datasync-claim', @LockMode = 'Exclusive', @LockOwner = 'Transaction'");
        if (isProductSync)
        {
            await otherServer.DataSyncRuns.ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, DataSyncRunStatus.Running)
                .SetProperty(r => r.CompletedAtUtc, _ => DateTime.UtcNow));
        }
        else
        {
            await otherServer.ProductSyncRuns.ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, ProductSyncRunStatus.Running)
                .SetProperty(r => r.CompletedAtUtc, _ => DateTime.UtcNow));
        }

        var claim = Task.Run(() => isProductSync
            ? productSync.CreateService().TryProcessNextQueuedRunAsync()
            : dataSync.TryProcessNextQueuedRunAsync());
        await Task.WhenAny(claim, Task.Delay(TimeSpan.FromSeconds(2)));
        claim.IsCompleted.ShouldBeFalse("it has to wait for the other claim");
        await transaction.CommitAsync();

        (await claim).ShouldBeFalse("the other server is running an import");
    }

    [SqlServerFact]
    public async Task RevertThatStartsDuringTheClaimOfAnImport_WaitsForIt_AndIsRefused()
    {
        using var services = new SqlServerServiceTestFixture();
        await using var otherServer = services.CreateDbContext();
        await otherServer.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE");
        var server = DataSyncTestServices.CreateServer(services, new FakeDataSyncProcessor());
        var imported = await DataSyncTestServices.QueueImportAsync(server, Csv);
        (await server.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        var next = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await using var transaction = await otherServer.Database.BeginTransactionAsync();
        await otherServer.Database.ExecuteSqlRawAsync(
            "EXEC sp_getapplock @Resource = 'merchello:datasync-claim', @LockMode = 'Exclusive', @LockOwner = 'Transaction'");
        await otherServer.DataSyncRuns.Where(r => r.Id == next).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, DataSyncRunStatus.Running)
            .SetProperty(r => r.CompletedAtUtc, _ => DateTime.UtcNow));

        var revert = Task.Run(() => server.RevertRunAsync(imported));
        await Task.WhenAny(revert, Task.Delay(TimeSpan.FromSeconds(2)));
        revert.IsCompleted.ShouldBeFalse("it has to wait for the claim");
        await transaction.CommitAsync();

        (await revert).Success.ShouldBeFalse("the other server is running an import");
    }

    /// <summary>
    /// A server that reads the queue while another one changes it can end in a deadlock (1205). That needs bad luck, so this
    /// looks at the order of the commands instead.
    /// </summary>
    [SqlServerFact]
    public async Task TheClaim_TakesItsLockBeforeItReadsTheQueue()
    {
        using var services = new SqlServerServiceTestFixture();
        var commands = new CommandRecorder();
        var scopeProvider = InterceptedScopeProviderFactory.Create(services, commands);
        var server = DataSyncTestServices.CreateServer(services, new FakeDataSyncProcessor(), scopeProvider: scopeProvider);
        var imported = await DataSyncTestServices.QueueImportAsync(server, Csv);

        (await server.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        commands.TextsBefore("merchello:datasync-claim").ShouldBeEmpty();

        commands.Clear();
        (await server.RevertRunAsync(imported)).Success.ShouldBeTrue();
        commands.TextsBefore("merchello:datasync-claim").ShouldBeEmpty();

        commands.Clear();
        await new ProductSyncTestRunner(services, scopeProvider).ExportAsync(ProductSyncProfile.ShopifyStrict);
        commands.TextsBefore("merchello:datasync-claim").ShouldBeEmpty();
    }

    private sealed class CommandRecorder : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<(DbTransaction? Transaction, string Text)> _commands = [];

        public void Clear() => _commands.Clear();

        /// <summary>The commands that ran in the same transaction before the one with this text.</summary>
        public List<string> TextsBefore(string text)
        {
            var commands = _commands.ToList();
            var index = commands.FindIndex(c => c.Text.Contains(text));
            index.ShouldBeGreaterThanOrEqualTo(0);
            commands[index].Transaction.ShouldNotBeNull();
            return [.. commands.Take(index).Where(c => c.Transaction == commands[index].Transaction).Select(c => c.Text)];
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue((command.Transaction, command.CommandText));
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _commands.Enqueue((command.Transaction, command.CommandText));
            return ValueTask.FromResult(result);
        }
    }
}
