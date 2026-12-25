using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// An interrupted import must not block later ones, and one that is still alive must never be taken for interrupted.
/// </summary>
[Collection("Integration Tests")]
public class InterruptedDataSyncRunTests
{
    private const string Csv = "Email,First Name\none@example.com,One\n";

    private readonly ServiceTestFixture _fixture;

    public InterruptedDataSyncRunTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task DeadImport_IsEndedAndTheNextOneRuns_OnTheNextCycle()
    {
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor());
        var dead = await AddRunningAsync(startedHoursAgo: 1, lastSignMinutesAgo: 11);
        var queued = await DataSyncTestServices.QueueImportAsync(server, Csv);

        (await server.TryProcessNextQueuedRunAsync()).ShouldBeTrue();

        var deadRun = await GetAsync(dead);
        deadRun.Status.ShouldBe(DataSyncRunStatus.Failed);
        deadRun.ErrorMessage.ShouldBe(
            "The import was interrupted because the server that ran it stopped. At least 40 of 100 were processed " +
            "(30 created, 8 updated, 2 skipped), and those changes are saved. Import the file again to add the rest, " +
            "or revert this run to remove what it created.");
        deadRun.StageMessage.ShouldBe(deadRun.ErrorMessage);
        (await GetAsync(queued)).Status.ShouldBe(DataSyncRunStatus.Completed);
        (await server.RevertRunAsync(dead)).Success.ShouldBeTrue("what it saved can still be reverted");
    }

    [Fact]
    public async Task LongImportThatIsStillAlive_IsLeftAlone_AndTheNextOneSaysWhatItWaitsFor()
    {
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor());
        var alive = await AddRunningAsync(startedHoursAgo: 9, lastSignMinutesAgo: 1);
        var queued = await DataSyncTestServices.QueueImportAsync(server, Csv);

        (await server.TryProcessNextQueuedRunAsync()).ShouldBeFalse();

        (await GetAsync(alive)).Status.ShouldBe(DataSyncRunStatus.Running);
        var waiting = await GetAsync(queued);
        waiting.Status.ShouldBe(DataSyncRunStatus.Queued);
        waiting.StageMessage.ShouldBe("Waiting for another import to finish.");
        (await server.GetRunAsync(alive))!.CompletedAtUtc.ShouldBeNull("a running import has not finished");
    }

    [Theory]
    [InlineData(1, DataSyncRunStatus.Running)]
    [InlineData(3, DataSyncRunStatus.Failed)]
    public async Task ImportOfAnOlderVersion_ShowsNoSignOfLife_SoItGetsTwoHours(int startedHoursAgo, DataSyncRunStatus expected)
    {
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor());
        var run = await AddRunningAsync(startedHoursAgo, lastSignMinutesAgo: null);

        await server.TryProcessNextQueuedRunAsync();

        (await GetAsync(run)).Status.ShouldBe(expected);
    }

    [Fact]
    public async Task RunningImport_ShowsSignsOfLife_EvenWhenOneItemTakesLong()
    {
        DateTime? first = null;
        DateTime? later = null;
        var runId = Guid.Empty;
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async _ =>
        {
            first = (await GetAsync(runId)).CompletedAtUtc;
            await WaitUntilAsync(async () => (later = (await GetAsync(runId)).CompletedAtUtc) > first);
            return new DataSyncProcessingResult();
        }));
        runId = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await server.TryProcessNextQueuedRunAsync();

        first.ShouldNotBeNull("the claim is the first sign");
        later!.Value.ShouldBeGreaterThan(first.Value);
        (await GetAsync(runId)).Status.ShouldBe(DataSyncRunStatus.Completed);
    }

    [Fact]
    public async Task Cancel_OnAnotherServer_StopsTheImport()
    {
        var runId = Guid.Empty;
        var other = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor());
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            (await other.CancelRunAsync(runId)).Success.ShouldBeTrue();
            await Task.Delay(TimeSpan.FromSeconds(20), context.CancellationToken);
            return new DataSyncProcessingResult();
        }));
        runId = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await server.TryProcessNextQueuedRunAsync();

        (await GetAsync(runId)).Status.ShouldBe(DataSyncRunStatus.Cancelled);
    }

    [Fact]
    public async Task ImportThatAnotherServerEnded_Stops_AndDoesNotOverwriteTheResult()
    {
        var runId = Guid.Empty;
        var isStopped = false;
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            await SetAsync(runId, r => r.Status = DataSyncRunStatus.Reverted);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), context.CancellationToken);
            }
            finally
            {
                isStopped = context.CancellationToken.IsCancellationRequested;
            }

            return new DataSyncProcessingResult();
        }));
        runId = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await server.TryProcessNextQueuedRunAsync();

        isStopped.ShouldBeTrue();
        (await GetAsync(runId)).Status.ShouldBe(DataSyncRunStatus.Reverted);
    }

    [Theory]
    [InlineData(DataSyncRunStatus.Failed)]
    [InlineData(DataSyncRunStatus.Reverted)]
    public async Task ServerThatWasPausedWhileItsRunWasEnded_SavesNoFurtherBatch(DataSyncRunStatus endedAs)
    {
        // No heartbeat comes between, as right after a pause.
        var runId = Guid.Empty;
        var batches = 0;
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            for (var i = 1; i <= 3; i++)
            {
                batches++;
                await context.ReportProgressAsync!(new DataSyncProgressUpdate { RunId = runId, ProcessedItems = i, TotalItems = 3 }, context.CancellationToken);
                if (i == 1)
                {
                    await SetAsync(runId, r => r.Status = endedAs);
                }
            }

            return new DataSyncProcessingResult();
        }), heartbeatInterval: TimeSpan.FromHours(1));
        runId = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await server.TryProcessNextQueuedRunAsync();

        batches.ShouldBe(2, "the batch that was busy during the pause is the last one");
        (await GetAsync(runId)).Status.ShouldBe(endedAs);
    }

    [Fact]
    public async Task DatabaseThatStaysLocked_DoesNotStopTheRun()
    {
        var beats = 0;
        var scopes = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        scopes.Setup(s => s.CreateScope(It.IsAny<RepositoryCacheMode>(), It.IsAny<bool?>()))
            .Callback(() => Interlocked.Increment(ref beats))
            .Throws(new TimeoutException("database is locked"));
        using var run = new CancellationTokenSource();
        await using var heartbeat = new DataSyncRunHeartbeat(
            scopes.Object, Guid.NewGuid(), TimeSpan.FromMilliseconds(5), run, NullLogger.Instance);

        await WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref beats) >= 10));

        run.IsCancellationRequested.ShouldBeFalse();
        heartbeat.IsLost.ShouldBeFalse();

        // Also when an import asks before its next batch.
        await heartbeat.EnsureStillRunningAsync(run.Token);
        run.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task ImportThatIsCancelledWhenEverythingIsImported_IsCompleted_AndKeepsItsRecords()
    {
        var runId = Guid.Empty;
        var customerId = Guid.NewGuid();
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            context.SharedRecords.Add(new DataSyncRunRecord { RunId = runId, EntityKind = "Customer", EntityId = customerId });
            await SetAsync(runId, r => r.CancelRequested = true);
            await Should.ThrowAsync<OperationCanceledException>(Task.Delay(TimeSpan.FromSeconds(30), context.CancellationToken));
            return new DataSyncProcessingResult { ItemsProcessed = 1, ItemsCreated = 1 };
        }));
        runId = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await server.TryProcessNextQueuedRunAsync();

        var run = await GetAsync(runId);
        run.Status.ShouldBe(DataSyncRunStatus.Completed);
        run.ItemsCreated.ShouldBe(1);
        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncRunRecords.SingleAsync()).EntityId.ShouldBe(customerId);
    }

    [Fact]
    public async Task ImportThatFinishesAfterItWasEnded_KeepsItsRecordsForARevert_ButNotItsStatus()
    {
        var runId = Guid.Empty;
        var customerId = Guid.NewGuid();
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            await SetAsync(runId, r => r.Status = DataSyncRunStatus.Failed);
            context.SharedRecords.Add(new DataSyncRunRecord { RunId = runId, EntityKind = "Customer", EntityId = customerId });
            return new DataSyncProcessingResult { ItemsProcessed = 1, ItemsCreated = 1 };
        }));
        runId = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await server.TryProcessNextQueuedRunAsync();

        (await GetAsync(runId)).Status.ShouldBe(DataSyncRunStatus.Failed);
        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncRunRecords.SingleAsync()).EntityId.ShouldBe(customerId);
    }

    [Fact]
    public async Task SiteStopsDuringAnImport_TheImportIsEndedAtOnce_AndSaysWhy()
    {
        using var siteStopping = new CancellationTokenSource();
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            await context.ReportProgressAsync!(new DataSyncProgressUpdate { RunId = context.Run.Id, ProcessedItems = 1, TotalItems = 3, CreatedCount = 1 }, default);
            await siteStopping.CancelAsync();
            context.CancellationToken.ThrowIfCancellationRequested();
            return new DataSyncProcessingResult();
        }));
        var runId = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await server.TryProcessNextQueuedRunAsync(siteStopping.Token);

        var run = await GetAsync(runId);
        run.Status.ShouldBe(DataSyncRunStatus.Failed);
        run.ErrorMessage!.ShouldStartWith("The import was interrupted because the site was stopped or restarted. At least 1 of 3 were processed (1 created,");
    }

    [Fact]
    public async Task Cancel_IsSeenBeforeTheNextBatch_AlsoWithoutAHeartbeat()
    {
        var runId = Guid.Empty;
        var batches = 0;
        var other = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor());
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            for (var i = 1; i <= 3; i++)
            {
                batches++;
                await context.ReportProgressAsync!(new DataSyncProgressUpdate { RunId = runId, ProcessedItems = i, TotalItems = 3 }, context.CancellationToken);
                if (i == 1)
                {
                    (await other.CancelRunAsync(runId)).Success.ShouldBeTrue();
                }
            }

            return new DataSyncProcessingResult();
        }), heartbeatInterval: TimeSpan.FromHours(1));
        runId = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await server.TryProcessNextQueuedRunAsync();

        batches.ShouldBe(2, "the batch that was busy when it was cancelled is the last one");
        var run = await GetAsync(runId);
        run.Status.ShouldBe(DataSyncRunStatus.Cancelled);
        run.StageMessage!.ShouldBe(
            "Cancelled by user. What was imported until then is saved. Import the file again to add the rest, " +
            "or revert this run to remove what it created.");
    }

    [Theory]
    [InlineData(1, DataSyncRunStatus.Running)]
    [InlineData(3, DataSyncRunStatus.Cancelled)]
    public async Task CancelOfAnImportWhoseServerIsGone_EndsItWithinMinutes(int lastSignMinutesAgo, DataSyncRunStatus expected)
    {
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor());
        var run = await AddRunningAsync(startedHoursAgo: 1, lastSignMinutesAgo);
        (await server.CancelRunAsync(run)).Success.ShouldBeTrue();

        await server.TryProcessNextQueuedRunAsync();

        var ended = await GetAsync(run);
        ended.Status.ShouldBe(expected);
        if (expected == DataSyncRunStatus.Cancelled)
        {
            ended.StageMessage!.ShouldStartWith("Cancelled by user.");
            ended.ErrorMessage.ShouldBeNull();
        }
    }

    [Fact]
    public async Task SiteStopsAfterACancel_TheImportEndsAsCancelled()
    {
        using var siteStopping = new CancellationTokenSource();
        var other = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor());
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            (await other.CancelRunAsync(context.Run.Id)).Success.ShouldBeTrue();
            await siteStopping.CancelAsync();
            context.CancellationToken.ThrowIfCancellationRequested();
            return new DataSyncProcessingResult();
        }), heartbeatInterval: TimeSpan.FromHours(1));
        var runId = await DataSyncTestServices.QueueImportAsync(server, Csv);

        await server.TryProcessNextQueuedRunAsync(siteStopping.Token);

        (await GetAsync(runId)).Status.ShouldBe(DataSyncRunStatus.Cancelled);
    }

    /// <summary>
    /// A control for the usual order of events. It also passes without the lock that a claim takes on SQL Server:
    /// SqlServerDataSyncClaimTests proves that one.
    /// </summary>
    [Fact]
    public async Task TwoServers_NeverRunTwoImportsAtOnce_NorOneTwice()
    {
        var running = 0;
        var mostAtOnce = 0;
        var started = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        DataSyncService CreateServer() => DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(async context =>
        {
            started.Add(context.Run.Id);
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref mostAtOnce, now);
            await Task.Delay(50);
            Interlocked.Decrement(ref running);
            return new DataSyncProcessingResult();
        }));

        List<Guid> queued = [];
        for (var i = 0; i < 4; i++)
        {
            queued.Add(await DataSyncTestServices.QueueImportAsync(CreateServer(), Csv));
        }

        await WaitUntilAsync(async () =>
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => CreateServer().TryProcessNextQueuedRunAsync())));
            return started.Count >= queued.Count;
        });

        mostAtOnce.ShouldBe(1);
        started.Order().ShouldBe(queued.Order());
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, "waited too long");
            await Task.Delay(25);
        }
    }

    private async Task<Guid> AddRunningAsync(int startedHoursAgo, int? lastSignMinutesAgo)
    {
        await using var db = _fixture.CreateDbContext();
        var run = new DataSyncRun
        {
            Direction = DataSyncDirection.Import,
            EntityType = DataSyncEntityType.Customers,
            Status = DataSyncRunStatus.Running,
            DateCreatedUtc = DateTime.UtcNow.AddHours(-startedHoursAgo),
            StartedAtUtc = DateTime.UtcNow.AddHours(-startedHoursAgo),
            CompletedAtUtc = lastSignMinutesAgo is { } minutes ? DateTime.UtcNow.AddMinutes(-minutes) : null,
            TotalItems = 100,
            ItemsProcessed = 40,
            ItemsCreated = 30,
            ItemsUpdated = 8,
            ItemsSkipped = 2
        };
        db.DataSyncRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private async Task<DataSyncRun> GetAsync(Guid runId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
    }

    private async Task SetAsync(Guid runId, Action<DataSyncRun> change)
    {
        await using var db = _fixture.CreateDbContext();
        change(await db.DataSyncRuns.SingleAsync(r => r.Id == runId));
        await db.SaveChangesAsync();
    }
}
