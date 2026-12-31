using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Reverting an inventory import puts stock and tracking back, unless somebody changed them after the import.
/// </summary>
[Collection("Integration Tests")]
public class InventoryImportRevertTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public InventoryImportRevertTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData(true, "9,9,0,FALSE", 9, false)]
    [InlineData(false, "9,9,0,", 9, false)] // stays untracked
    [InlineData(false, "9,9,0,TRUE", 9, true)]
    [InlineData(true, "5,5,0,FALSE", 5, false)] // only the tracking changes
    [InlineData(false, "5,5,0,TRUE", 5, true)]
    [InlineData(true, ",,,FALSE", 5, false)]
    public async Task Revert_RestoresStockAndTracking(bool wasTracked, string cells, int importedStock, bool importedTracking)
    {
        await SeedAsync(wasTracked);
        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, $"SKU,Location,Available,On hand,Committed,Tracked\nREVERT,Main,{cells}\n");
        (await StockAsync()).ShouldBe((importedStock, importedTracking));

        var revert = await _fixture.GetService<IDataSyncService>().RevertRunAsync(run.Id);

        revert.Success.ShouldBeTrue();
        (await StockAsync()).ShouldBe((5, wasTracked), string.Join("; ", revert.Messages.Select(m => m.Message)));
    }

    [Theory]
    [InlineData(8, false)] // sold since
    [InlineData(9, true)] // tracking switched on again since
    public async Task Revert_LeavesWhatChangedAfterTheImport(int stockNow, bool trackedNow)
    {
        await SeedAsync(tracked: true);
        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, "SKU,Location,On hand,Tracked\nREVERT,Main,9,FALSE\n");
        await using (var db = _fixture.CreateDbContext())
        {
            var row = await db.ProductWarehouses.SingleAsync();
            (row.Stock, row.TrackStock) = (stockNow, trackedNow);
            await db.SaveChangesAsync();
        }

        await _fixture.GetService<IDataSyncService>().RevertRunAsync(run.Id);

        (await StockAsync()).ShouldBe((stockNow, trackedNow));
    }

    [Fact]
    public async Task Revert_ReadsTheRecordsOfTheReleaseBefore()
    {
        await SeedAsync(tracked: true);
        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, "SKU,Location,On hand\nREVERT,Main,9\n");
        await using (var db = _fixture.CreateDbContext())
        {
            var record = await db.DataSyncRunRecords.SingleAsync(r => r.RunId == run.Id);
            record.ExternalKey = string.Join(':', record.ExternalKey!.Split(':').Take(8));
            await db.SaveChangesAsync();
        }

        await _fixture.GetService<IDataSyncService>().RevertRunAsync(run.Id);

        (await StockAsync()).ShouldBe((5, true));
    }

    [Fact]
    public async Task Revert_RestoresTheStock_AndTheImportHasSaidWhatItCannotRestore()
    {
        await SeedAsync(tracked: true);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Products.SingleAsync()).HsCode = "621710";
            await db.SaveChangesAsync();
        }

        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, "SKU,Location,On hand,HS Code\nREVERT,Main,9,\n", clearBlankValues: true);
        run.StageMessage!.ShouldContain("Cleared or removed as confirmed: 1 value(s) (HS Code (1))");

        await _fixture.GetService<IDataSyncService>().RevertRunAsync(run.Id);

        (await StockAsync()).ShouldBe((5, true));
        await using var after = _fixture.CreateDbContext();
        (await after.Products.AsNoTracking().SingleAsync()).HsCode.ShouldBeNullOrEmpty();
        (await after.DataSyncIssues.AsNoTracking().Where(i => i.RunId == run.Id).Select(i => i.Message).ToListAsync())
            .ShouldContain(m => m.Contains("Revert cannot restore them"));
    }

    private async Task SeedAsync(bool tracked)
    {
        var builder = _fixture.CreateDataBuilder();
        var main = builder.CreateWarehouse("Main");
        var root = builder.CreateProductRoot("Revert");
        var product = builder.CreateProduct("Revert", root, 10m);
        product.Sku = "REVERT";
        builder.AddWarehouseToProductRoot(root, main, 1);
        builder.CreateProductWarehouse(product, main, stock: 5, trackStock: tracked);
        await builder.SaveChangesAsync();
    }

    private async Task<(int Stock, bool TrackStock)> StockAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var row = await db.ProductWarehouses.AsNoTracking().SingleAsync();
        return (row.Stock, row.TrackStock);
    }
}
