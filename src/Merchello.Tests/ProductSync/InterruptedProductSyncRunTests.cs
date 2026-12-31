using Merchello.Core.DataSync.Models;
using Merchello.Core.ProductSync;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.ProductSync.Services;
using Merchello.Core.ProductSync.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.ProductSync;

/// <summary>
/// An import of another server that is still alive must be left alone, and one that is dead must not block the next one.
/// </summary>
[Collection("Integration Tests")]
public class InterruptedProductSyncRunTests
{
    // Only the first product has a picture. Its download is where the tests step in.
    private const string Csv =
        "Handle,Title,Variant SKU,Variant Price,Image Src\n" +
        "first,First,SKU-1,5,https://93.184.216.34/first.png\n" +
        "second,Second,SKU-2,5,\n";

    private readonly ServiceTestFixture _fixture;

    public InterruptedProductSyncRunTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task ServerThatStarts_EndsOnlyTheRunThatIsDead()
    {
        var alive = await AddRunningAsync(startedHoursAgo: 9, lastSignMinutesAgo: 1);
        var dead = await AddRunningAsync(startedHoursAgo: 9, lastSignMinutesAgo: 11, ProductSyncDirection.Export);
        await using var services = new ServiceCollection()
            .AddScoped<IProductSyncService>(_ => new ProductSyncTestRunner(_fixture).CreateService())
            .BuildServiceProvider();
        var job = new ProductSyncWorkerJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ISeedDataInstallationState>(),
            Options.Create(new ProductSyncSettings()),
            Mock.Of<IRuntimeState>(r => r.Level == RuntimeLevel.Run),
            NullLogger<ProductSyncWorkerJob>.Instance) { InitialDelay = TimeSpan.Zero };

        await job.StartAsync(CancellationToken.None);
        await WaitUntilAsync(async () => (await GetAsync(dead)).Status == ProductSyncRunStatus.Failed);
        await job.StopAsync(CancellationToken.None);

        (await GetAsync(alive)).Status.ShouldBe(ProductSyncRunStatus.Running);
    }

    [Fact]
    public async Task DeadImport_IsEndedAndTheNextOneRuns_OnTheNextCycle()
    {
        var runner = new ProductSyncTestRunner(_fixture);
        var dead = await AddRunningAsync(startedHoursAgo: 1, lastSignMinutesAgo: 11);
        var queued = await runner.QueueImportAsync(Csv);

        (await runner.CreateService().TryProcessNextQueuedRunAsync()).ShouldBeTrue();

        var deadRun = await GetAsync(dead);
        deadRun.Status.ShouldBe(ProductSyncRunStatus.Failed);
        deadRun.ErrorMessage.ShouldBe(
            "The import was interrupted because the server that ran it stopped. What was imported until then is saved. " +
            "Import the file again to add the rest.");
        (await IssueCodesAsync(dead)).ShouldBe(["run_interrupted"]);
        (await GetAsync(queued)).Status.ShouldBe(ProductSyncRunStatus.Completed);
    }

    [Theory]
    [InlineData(1, ProductSyncRunStatus.Running)]
    [InlineData(3, ProductSyncRunStatus.Failed)]
    public async Task ImportOfAnOlderVersion_ShowsNoSignOfLife_SoItGetsTwoHours(int startedHoursAgo, ProductSyncRunStatus expected)
    {
        var run = await AddRunningAsync(startedHoursAgo, lastSignMinutesAgo: null);

        await new ProductSyncTestRunner(_fixture).CreateService().TryProcessNextQueuedRunAsync();

        (await GetAsync(run)).Status.ShouldBe(expected);
    }

    [Fact]
    public async Task RunningImport_ShowsSignsOfLife_EvenWhenOneProductTakesLong_ButNoEndTime()
    {
        DateTime? first = null;
        DateTime? later = null;
        DateTime? shownEnd = DateTime.MaxValue;
        var runId = Guid.Empty;
        var runner = new ProductSyncTestRunner(_fixture)
        {
            OnDownload = async _ =>
            {
                first = (await GetAsync(runId)).CompletedAtUtc;
                await WaitUntilAsync(async () => (later = (await GetAsync(runId)).CompletedAtUtc) > first);
                shownEnd = (await new ProductSyncTestRunner(_fixture).CreateService().GetRunAsync(runId))!.CompletedAtUtc;
            }
        };
        runId = await runner.QueueImportAsync(Csv);

        await runner.CreateService().TryProcessNextQueuedRunAsync();

        first.ShouldNotBeNull("the claim is the first sign");
        later!.Value.ShouldBeGreaterThan(first.Value);
        shownEnd.ShouldBeNull();
        (await GetAsync(runId)).Status.ShouldBe(ProductSyncRunStatus.Completed);
    }

    /// <summary>
    /// With a heartbeat the import notices it during the download. A server that was paused notices it before the next product.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportThatAnotherServerEnded_Stops_AndWritesNothingMore(bool wasPaused)
    {
        var runId = Guid.Empty;
        var runner = new ProductSyncTestRunner(_fixture)
        {
            HeartbeatInterval = wasPaused ? TimeSpan.FromHours(1) : TimeSpan.FromMilliseconds(100),
            OnDownload = async ct =>
            {
                await SetAsync(runId, r => (r.Status, r.ErrorMessage) = (ProductSyncRunStatus.Failed, "ended by the other server"));
                if (!wasPaused)
                {
                    await Task.Delay(TimeSpan.FromSeconds(20), ct);
                }
            }
        };
        runId = await runner.QueueImportAsync(Csv);

        (await runner.CreateService().TryProcessNextQueuedRunAsync()).ShouldBeTrue();

        var run = await GetAsync(runId);
        (run.Status, run.ErrorMessage, run.ItemsProcessed).ShouldBe((ProductSyncRunStatus.Failed, "ended by the other server", 0));
        (await IssueCodesAsync(runId)).ShouldBeEmpty();
        await using var db = _fixture.CreateDbContext();
        (await db.Products.AnyAsync(p => p.Sku == "SKU-2")).ShouldBeFalse();
    }

    [Fact]
    public async Task ImportThatWasEndedDuringItsLastProduct_KeepsThatResult()
    {
        var runId = Guid.Empty;
        var runner = new ProductSyncTestRunner(_fixture)
        {
            HeartbeatInterval = TimeSpan.FromHours(1),
            OnDownload = _ => SetAsync(runId, r => r.Status = ProductSyncRunStatus.Failed)
        };
        runId = await runner.QueueImportAsync(Csv[..Csv.IndexOf("second", StringComparison.Ordinal)]);

        await runner.CreateService().TryProcessNextQueuedRunAsync();

        (await GetAsync(runId)).Status.ShouldBe(ProductSyncRunStatus.Failed);
        (await IssueCodesAsync(runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ExportThatAnotherServerEnded_KeepsThatResult_AndLeavesNoFile()
    {
        var runner = new ProductSyncTestRunner(_fixture)
        {
            HeartbeatInterval = TimeSpan.FromHours(1),
            OnExport = async () =>
            {
                await using var db = _fixture.CreateDbContext();
                await db.ProductSyncRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ProductSyncRunStatus.Failed));
            }
        };
        var service = runner.CreateService();
        var start = await service.StartExportAsync(new() { Profile = ProductSyncProfile.ShopifyStrict }, "user", "User");

        await service.TryProcessNextQueuedRunAsync();

        var run = await GetAsync(start.ResultObject!.Id);
        (run.Status, run.OutputFilePath).ShouldBe((ProductSyncRunStatus.Failed, null));
        runner.Files.ShouldBeEmpty();
    }

    [Fact]
    public async Task DataSyncImport_WaitsForAProductSyncImport()
    {
        var imports = 0;
        var server = DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(_ =>
        {
            imports++;
            return Task.FromResult(new DataSyncProcessingResult());
        }));
        var running = await AddRunningAsync(startedHoursAgo: 1, lastSignMinutesAgo: 1);
        var queued = await DataSyncTestServices.QueueImportAsync(server, "Email,First Name\none@example.com,One\n");

        (await server.TryProcessNextQueuedRunAsync()).ShouldBeFalse();
        imports.ShouldBe(0);
        await using (var db = _fixture.CreateDbContext())
        {
            var since = (await db.ProductSyncRuns.SingleAsync(r => r.Id == running)).StartedAtUtc!.Value;
            (await db.DataSyncRuns.SingleAsync(r => r.Id == queued)).StageMessage.ShouldBe(
                $"Waiting for the product sync import that started at {since:yyyy-MM-dd HH:mm} UTC to finish.");
        }

        await SetAsync(running, r => r.Status = ProductSyncRunStatus.Completed);
        (await server.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        imports.ShouldBe(1);
    }

    [Fact]
    public async Task ProductSyncImport_WaitsForADataSyncImport_ButAnExportDoesNot()
    {
        var runner = new ProductSyncTestRunner(_fixture);
        var running = new DataSyncRun
        {
            Direction = DataSyncDirection.Import, EntityType = DataSyncEntityType.Products, Status = DataSyncRunStatus.Running,
            StartedAtUtc = DateTime.UtcNow, CompletedAtUtc = DateTime.UtcNow
        };
        await using (var db = _fixture.CreateDbContext())
        {
            db.DataSyncRuns.Add(running);
            await db.SaveChangesAsync();
        }

        var queued = await runner.QueueImportAsync(Csv);

        (await runner.CreateService().TryProcessNextQueuedRunAsync()).ShouldBeFalse();
        (await GetAsync(queued)).Status.ShouldBe(ProductSyncRunStatus.Queued);
        (await runner.ExportAsync(ProductSyncProfile.ShopifyStrict)).ShouldNotBeEmpty();

        await using (var db = _fixture.CreateDbContext())
        {
            await db.DataSyncRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, DataSyncRunStatus.Completed));
        }

        (await runner.CreateService().TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        (await GetAsync(queued)).Status.ShouldBe(ProductSyncRunStatus.Completed);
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

    private async Task<Guid> AddRunningAsync(
        int startedHoursAgo, int? lastSignMinutesAgo, ProductSyncDirection direction = ProductSyncDirection.Import)
    {
        await using var db = _fixture.CreateDbContext();
        var run = new ProductSyncRun
        {
            Direction = direction,
            Status = ProductSyncRunStatus.Running,
            DateCreatedUtc = DateTime.UtcNow.AddHours(-startedHoursAgo),
            StartedAtUtc = DateTime.UtcNow.AddHours(-startedHoursAgo),
            CompletedAtUtc = lastSignMinutesAgo is { } minutes ? DateTime.UtcNow.AddMinutes(-minutes) : null
        };
        db.ProductSyncRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private async Task<ProductSyncRun> GetAsync(Guid runId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductSyncRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
    }

    private async Task<List<string>> IssueCodesAsync(Guid runId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductSyncIssues.AsNoTracking().Where(i => i.RunId == runId).Select(i => i.Code).ToListAsync();
    }

    private async Task SetAsync(Guid runId, Action<ProductSyncRun> change)
    {
        await using var db = _fixture.CreateDbContext();
        change(await db.ProductSyncRuns.SingleAsync(r => r.Id == runId));
        await db.SaveChangesAsync();
    }
}
