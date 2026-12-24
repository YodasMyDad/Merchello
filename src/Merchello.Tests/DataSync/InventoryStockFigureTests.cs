using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Which stock figure an import takes when a row has several, and what it does with figures it cannot use.
/// </summary>
[Collection("Integration Tests")]
public class InventoryStockFigureTests : IClassFixture<ServiceTestFixture>
{
    private const string Marker = "Merchello On Hand At Export";

    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public InventoryStockFigureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData(DataSyncEntityType.Inventory, "SKU", "On hand", 50)]
    [InlineData(DataSyncEntityType.Inventory, "SKU", "Available", 52)] // 50 free to sell + 2 reserved
    [InlineData(DataSyncEntityType.Products, "Variant SKU", "Variant Inventory Qty", 50)]
    public async Task FollowingTheAdviceOfARefusal_SetsTheEditedFigure(DataSyncEntityType type, string skuColumn, string column, int expected)
    {
        await SeedAsync(stock: 10, reserved: 2);
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(type), skuColumn, "STOCK", column, "50");
        await SetStockAsync(7); // three sold after the export

        var refused = await _runner.ImportAsync(type, csv);
        (await StockAsync()).ShouldBe(7);
        var advice = (await IssuesAsync(refused.Id)).ShouldHaveSingleItem().Message;

        // Clear the cells that the message names
        advice.ShouldContain($"\"{Marker}\"");
        foreach (var cell in new[] { Marker, "On hand", "Available" }.Where(c => advice.Contains($"\"{c}\"")))
        {
            csv = CsvTestEditor.Edit(csv, skuColumn, "STOCK", cell, "");
        }

        await _runner.ImportAsync(type, csv);
        (await StockAsync()).ShouldBe(expected);
    }

    [Theory]
    [InlineData("On hand", 50, 10, 50)] // the other figure still says what the shop has, so this one was edited
    [InlineData("Available", 50, 10, 52)]
    [InlineData("On hand", 50, 7, 7)] // either figure could be the edited one
    [InlineData("Available", 50, 7, 7)]
    public async Task WithoutTheStockAtExport_TheEditedFigureWins_OrTheRowIsRefused(string column, int figure, int stockNow, int expected)
    {
        await SeedAsync(stock: 10, reserved: 2);
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Inventory), "SKU", "STOCK", column, figure.ToString());
        await SetStockAsync(stockNow);

        foreach (var file in new[] { CsvTestEditor.Edit(csv, "SKU", "STOCK", Marker, ""), CsvTestEditor.WithoutColumns(csv, Marker) })
        {
            await SetStockAsync(stockNow);
            var preview = await _runner.PreviewAsync(DataSyncEntityType.Inventory, file);
            var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, file);

            (await StockAsync()).ShouldBe(expected);
            var issues = await IssuesAsync(run.Id);
            if (expected == 7)
            {
                preview.DryRunPreview!.Warnings.ShouldHaveSingleItem().ShouldContain("On hand");
                var issue = issues.ShouldHaveSingleItem();
                (issue.Code, issue.Severity).ShouldBe(("inventory_figures_disagree", DataSyncIssueSeverity.Warning));
                issue.Message.ShouldContain("50");
            }
            else
            {
                issues.ShouldBeEmpty();
            }
        }
    }

    [Fact]
    public async Task TwoEditedFiguresThatDisagree_AreRefused_UnlessThePersonChoseOnHand()
    {
        await SeedAsync(stock: 10, reserved: 2);
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Inventory), "SKU", "STOCK", "On hand", "50");

        // 18 + 2 reserved is not 50
        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, CsvTestEditor.Edit(csv, "SKU", "STOCK", "Available", "18"));
        (await StockAsync()).ShouldBe(10);
        (await IssuesAsync(run.Id)).ShouldHaveSingleItem().Code.ShouldBe("inventory_figures_disagree");

        await _runner.ImportAsync(DataSyncEntityType.Inventory, CsvTestEditor.Edit(csv, "SKU", "STOCK", "Available", "18"),
            o => o.InventoryStockSource = DataSyncInventoryStockSource.OnHand);
        (await StockAsync()).ShouldBe(50);

        // Two edits that agree are one instruction
        await _runner.ImportAsync(DataSyncEntityType.Inventory, CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Inventory), "SKU", "STOCK", "On hand", "30")
            .Replace("\"48\"", "\"28\""));
        (await StockAsync()).ShouldBe(30);
    }

    [Theory]
    [InlineData(DataSyncEntityType.Inventory, "Available", "99999999999")]
    [InlineData(DataSyncEntityType.Inventory, "On hand", "99999999999")]
    [InlineData(DataSyncEntityType.Inventory, "On hand", "-99999999999")]
    [InlineData(DataSyncEntityType.Inventory, "On hand", "2147483648")]
    [InlineData(DataSyncEntityType.Products, "Variant Inventory Qty", "99999999999")]
    public async Task AQuantityOutOfRange_IsARowError(DataSyncEntityType type, string column, string figure)
    {
        await SeedAsync(stock: 10, reserved: 4);
        var csv = type == DataSyncEntityType.Inventory
            ? $"SKU,Location,{column}\nSTOCK,Main,{figure}\n"
            : $"Handle,Variant SKU,{column}\nstock,STOCK,{figure}\n";

        var session = await _runner.PreviewAsync(type, csv);

        session.Validation!.IsValid.ShouldBeFalse();
        var issue = session.Validation.Issues.Single(i => i.Severity == DataSyncIssueSeverity.Error);
        (issue.Code, issue.RowNumber).ShouldBe(("number_out_of_range", 2));
        issue.Message.ShouldContain(figure);
    }

    [Fact]
    public async Task AvailablePlusReserved_AboveTheLimit_IsRefused()
    {
        await SeedAsync(stock: 10, reserved: 4);

        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, "SKU,Location,Available\nSTOCK,Main,2147483647\n");

        (await StockAsync()).ShouldBe(10);
        (await IssuesAsync(run.Id)).ShouldHaveSingleItem().Message.ShouldContain("2147483647");
    }

    private Guid _productId;

    private async Task SeedAsync(int stock, int reserved)
    {
        var builder = _fixture.CreateDataBuilder();
        var main = builder.CreateWarehouse("Main");
        var root = builder.CreateProductRoot("Stock");
        root.RootUrl = "stock";
        var product = builder.CreateProduct("Stock", root, 10m);
        product.Sku = "STOCK";
        builder.AddWarehouseToProductRoot(root, main, 1);
        builder.CreateProductWarehouse(product, main, stock: stock, reservedStock: reserved);
        await builder.SaveChangesAsync();
        _productId = product.Id;
    }

    private async Task SetStockAsync(int stock)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.ProductWarehouses.SingleAsync(p => p.ProductId == _productId)).Stock = stock;
        await db.SaveChangesAsync();
    }

    private async Task<int> StockAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.ProductWarehouses.AsNoTracking().SingleAsync(p => p.ProductId == _productId)).Stock;
    }

    private async Task<List<DataSyncIssue>> IssuesAsync(Guid runId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncIssues.AsNoTracking().Where(i => i.RunId == runId).ToListAsync();
    }
}
