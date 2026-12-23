using Merchello.Core.DataSync.Models;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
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
}
