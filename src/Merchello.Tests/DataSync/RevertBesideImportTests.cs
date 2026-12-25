using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.ProductSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// A revert compares the stock with what the import left and then writes it back. An import that saves in between would be
/// overwritten, so a revert and an import never run at the same time.
/// </summary>
[Collection("Integration Tests")]
public class RevertBesideImportTests : IClassFixture<ServiceTestFixture>
{
    private const string Csv = "Email,First Name\none@example.com,One\n";

    private readonly ServiceTestFixture _fixture;

    public RevertBesideImportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(false, "This run cannot be reverted now, because another import is running. Try again when it has finished.")]
    [InlineData(true, "This run cannot be reverted now, because the product sync import that started at 2026-05-04 03:02 UTC is running. Try again when it has finished.")]
    public async Task Revert_IsRefusedWhileAnImportRuns(bool isProductSync, string expected)
    {
        var server = CreateServer();
        var imported = await AddImportAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            var startedAtUtc = new DateTime(2026, 5, 4, 3, 2, 1, DateTimeKind.Utc);
            if (isProductSync)
            {
                db.ProductSyncRuns.Add(new ProductSyncRun
                {
                    Direction = ProductSyncDirection.Import, Status = ProductSyncRunStatus.Running,
                    StartedAtUtc = startedAtUtc, CompletedAtUtc = DateTime.UtcNow
                });
            }
            else
            {
                db.DataSyncRuns.Add(new DataSyncRun
                {
                    Direction = DataSyncDirection.Import, EntityType = DataSyncEntityType.Products, Status = DataSyncRunStatus.Running,
                    StartedAtUtc = startedAtUtc, CompletedAtUtc = DateTime.UtcNow
                });
            }

            await db.SaveChangesAsync();
        }

        var refused = await server.RevertRunAsync(imported);

        refused.Success.ShouldBeFalse();
        refused.Messages.Single().Message.ShouldBe(expected);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.DataSyncRuns.SingleAsync(r => r.Id == imported)).RevertedAtUtc.ShouldBeNull("it can be reverted later");
            await db.DataSyncRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, DataSyncRunStatus.Completed));
            await db.ProductSyncRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ProductSyncRunStatus.Completed));
        }

        (await server.RevertRunAsync(imported)).Success.ShouldBeTrue();
    }

    [Theory]
    [InlineData(DataSyncRunStatus.Completed, 1, true)]
    [InlineData(DataSyncRunStatus.Failed, 9, true)]
    [InlineData(DataSyncRunStatus.Completed, 11, false)] // its server is gone
    [InlineData(DataSyncRunStatus.Reverted, 1, false)] // it has finished
    public async Task Imports_WaitForALiveRevert(DataSyncRunStatus status, int lastSignMinutesAgo, bool isWaiting)
    {
        var server = CreateServer();
        var productSync = new ProductSyncTestRunner(_fixture);
        await AddImportAsync(status, DateTime.UtcNow.AddMinutes(-lastSignMinutesAgo));
        var queued = await DataSyncTestServices.QueueImportAsync(server, Csv);
        await productSync.QueueImportAsync("Handle,Title\nshirt,Shirt\n");

        (await server.TryProcessNextQueuedRunAsync()).ShouldBe(!isWaiting);
        (await productSync.CreateService().TryProcessNextQueuedRunAsync()).ShouldBe(!isWaiting);

        if (isWaiting)
        {
            await using var db = _fixture.CreateDbContext();
            (await db.DataSyncRuns.SingleAsync(r => r.Id == queued)).StageMessage
                .ShouldBe("Waiting for the revert of an earlier import to finish.");
        }
    }

    [Fact]
    public async Task LongRevert_ShowsThatItIsAlive_BetweenTwoStockRows()
    {
        var restored = 0;
        DateTime? signBeforeTheSecondRow = null;
        var imported = await AddInventoryImportAsync();
        var server = CreateServer(OnRestoreAsync);

        (await server.RevertRunAsync(imported)).Success.ShouldBeTrue();

        restored.ShouldBe(2);
        signBeforeTheSecondRow!.Value.ShouldBeGreaterThan(DateTime.UtcNow.AddMinutes(-2));

        async Task OnRestoreAsync()
        {
            if (++restored == 1)
            {
                await SetLastSignAsync(imported, minutesAgo: 6);
                return;
            }

            await using var db = _fixture.CreateDbContext();
            signBeforeTheSecondRow = (await db.DataSyncRuns.AsNoTracking().SingleAsync(r => r.Id == imported)).RevertedAtUtc;
        }
    }

    /// <summary>An import may have started while the server was paused.</summary>
    [Fact]
    public async Task RevertOfAServerThatWasPausedForTooLong_StopsBeforeTheNextStockRow_AndCanBeStartedAgain()
    {
        var restored = 0;
        var imported = await AddInventoryImportAsync();
        var server = CreateServer(async () =>
        {
            if (++restored == 1)
            {
                await SetLastSignAsync(imported, minutesAgo: 11);
            }
        });

        var stopped = await server.RevertRunAsync(imported);

        stopped.Success.ShouldBeFalse();
        stopped.Messages.Single().Message.ShouldStartWith("The revert was stopped");
        restored.ShouldBe(1);

        (await server.RevertRunAsync(imported)).Success.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        (await db.DataSyncRuns.SingleAsync(r => r.Id == imported)).Status.ShouldBe(DataSyncRunStatus.Reverted);
    }

    private DataSyncService CreateServer(Func<Task>? onRestoreStock = null)
    {
        var products = new Mock<IProductService>();
        products
            .Setup(p => p.UpdateVariant(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<UpdateVariantDto>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await (onRestoreStock?.Invoke() ?? Task.CompletedTask);
                return new CrudResult<Product>();
            });
        return DataSyncTestServices.CreateServer(_fixture, new FakeDataSyncProcessor(), productService: products.Object);
    }

    private async Task<Guid> AddImportAsync(DataSyncRunStatus status = DataSyncRunStatus.Completed, DateTime? revertedAtUtc = null)
    {
        var run = new DataSyncRun
        {
            Direction = DataSyncDirection.Import, EntityType = DataSyncEntityType.Inventory, Status = status,
            StartedAtUtc = DateTime.UtcNow.AddHours(-2), CompletedAtUtc = DateTime.UtcNow.AddHours(-1), RevertedAtUtc = revertedAtUtc
        };
        await using var db = _fixture.CreateDbContext();
        db.DataSyncRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    /// <summary>An import that raised the stock of two products from 5 to 9.</summary>
    private async Task<Guid> AddInventoryImportAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main");
        var root = builder.CreateProductRoot("Revert");
        var products = new[] { builder.CreateProduct("One", root, 10m), builder.CreateProduct("Two", root, 10m) };
        builder.AddWarehouseToProductRoot(root, warehouse, 1);
        foreach (var product in products)
        {
            builder.CreateProductWarehouse(product, warehouse, stock: 9, trackStock: true);
        }

        await builder.SaveChangesAsync();
        var run = await AddImportAsync();
        await using var db = _fixture.CreateDbContext();
        db.DataSyncRunRecords.AddRange(products.Select(p => new DataSyncRunRecord
        {
            RunId = run, EntityKind = "InventoryStock", EntityId = p.Id, Action = DataSyncRecordAction.Updated,
            ExternalKey = $"stock:{root.Id}:{warehouse.Id}:5:1:::9:1"
        }));
        await db.SaveChangesAsync();
        return run;
    }

    private async Task SetLastSignAsync(Guid runId, int minutesAgo)
    {
        await using var db = _fixture.CreateDbContext();
        await db.DataSyncRuns.Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.RevertedAtUtc, _ => DateTime.UtcNow.AddMinutes(-minutesAgo)));
    }
}
