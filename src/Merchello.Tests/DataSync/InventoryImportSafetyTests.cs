using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.DataSync.Services;
using Merchello.Core.Products.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// "On hand" is the physical stock (ProductWarehouse.Stock) and "Available" is on hand minus reserved, in both directions.
/// </summary>
[Collection("Integration Tests")]
public class InventoryImportSafetyTests : IClassFixture<ServiceTestFixture>
{
    private const string OldHeader = "Handle,Title,SKU,HS Code,Location,Available,On hand,Committed\n";

    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public InventoryImportSafetyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, DataSyncInventoryStockSource.Available)]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, DataSyncInventoryStockSource.OnHand)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty, DataSyncInventoryStockSource.Available)]
    public async Task ExportThenImport_ChangesNothing(DataSyncUpdateMode mode, DataSyncInventoryStockSource source)
    {
        await SeedAwkwardStockAsync();
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var csv = await _runner.ExportAsync(DataSyncEntityType.Inventory);
        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, csv, o =>
        {
            o.UpdateMode = mode;
            o.InventoryStockSource = source;
        });

        run.Status.ShouldBe(DataSyncRunStatus.Completed);
        run.ItemsUpdated.ShouldBe(9);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task ExportOfTheCurrentRelease_ChangesNothing()
    {
        await SeedStockAsync("RT-1", stock: 10, reserved: 4);
        await SeedStockAsync("RT-2", stock: 3, reserved: 5, trackStock: false);
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, OldHeader +
            "widget,Widget RT-1,RT-1,,Main,6,10,4\nwidget,Widget RT-2,RT-2,,Main,0,3,5\n");

        run.ItemsUpdated.ShouldBe(2);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Theory]
    [InlineData("Available", 9, 13)] // 9 free to sell + 4 reserved
    [InlineData("On hand", 9, 9)]
    public async Task AnEditedFigure_IsStoredWithTheMeaningOfItsColumn(string column, int figure, int expectedOnHand)
    {
        var product = await SeedStockAsync("ED-1", stock: 10, reserved: 4);

        // An export of the current release, and the matching stock source
        await _runner.ImportAsync(DataSyncEntityType.Inventory, $"Handle,SKU,Location,{column}\nw,ED-1,Main,{figure}\n");

        var row = await StockAsync(product);
        row.Stock.ShouldBe(expectedOnHand);
        row.ReservedStock.ShouldBe(4);
    }

    [Theory]
    [InlineData("On hand", 25, 25)]
    [InlineData("Available", 25, 29)]
    public async Task EditingOneColumnOfOurExport_UsesThatColumn_WhateverTheStockSourceOptionSays(string column, int figure, int expected)
    {
        var product = await SeedStockAsync("ED-2", stock: 10, reserved: 4);
        var csv = Edit(await _runner.ExportAsync(DataSyncEntityType.Inventory), "ED-2", column, figure.ToString());

        foreach (var source in Enum.GetValues<DataSyncInventoryStockSource>())
        {
            await SetStockAsync(product, 10);
            await _runner.ImportAsync(DataSyncEntityType.Inventory, csv, o => o.InventoryStockSource = source);
            (await StockAsync(product)).Stock.ShouldBe(expected);
        }
    }

    [Fact]
    public async Task StockSoldSinceTheExport_IsNotPutBack_ByAnUneditedRow()
    {
        var product = await SeedStockAsync("SOLD-1", stock: 10, reserved: 0);
        var csv = await _runner.ExportAsync(DataSyncEntityType.Inventory);
        await SetStockAsync(product, 7);

        await _runner.ImportAsync(DataSyncEntityType.Inventory, csv);

        (await StockAsync(product)).Stock.ShouldBe(7);
    }

    [Fact]
    public async Task AnEditedFigureBasedOnStockThatHasMoved_IsRefusedWithBothFigures()
    {
        var product = await SeedStockAsync("SOLD-2", stock: 10, reserved: 0);
        var csv = Edit(await _runner.ExportAsync(DataSyncEntityType.Inventory), "SOLD-2", "On hand", "50");
        await SetStockAsync(product, 7);

        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, csv);

        (await StockAsync(product)).Stock.ShouldBe(7);
        var issue = (await IssuesAsync(run.Id)).Single(i => i.Code == "inventory_stock_moved");
        issue.Severity.ShouldBe(DataSyncIssueSeverity.Warning);
        issue.Message.ShouldContain("10");
        issue.Message.ShouldContain("7");
        issue.Message.ShouldContain("50");
    }

    [Fact]
    public async Task SalesMadeWhileTheImportRuns_AreKept()
    {
        var first = await SeedStockAsync("LIVE-1", stock: 5, reserved: 0);
        var second = await SeedStockAsync("LIVE-2", stock: 10, reserved: 0);
        var processor = _fixture.GetService<IEnumerable<IDataSyncEntityProcessor>>().OfType<InventoryDataSyncProcessor>().Single();
        var document = new DataSyncCsvEngine().ParseAndInspectBytes(
            "SKU,Location,On hand\nLIVE-1,Main,6\nLIVE-2,Main,30\nLIVE-2,Main,40\n"u8.ToArray());
        await using var db = _fixture.CreateDbContext();
        var run = new DataSyncRun { Id = Guid.NewGuid() };

        var sold = false;
        var result = await processor.ImportAsync(new DataSyncProcessingContext
        {
            Run = run,
            Document = document,
            Options = new DataSyncImportOptionsDto(),
            TargetToSourceMap = new Dictionary<string, string> { ["Sku"] = "SKU", ["Location"] = "Location", ["OnHand"] = "On hand" },
            ReportProgressAsync = async (_, _) =>
            {
                if (!sold)
                {
                    sold = true;
                    await SetStockAsync(second, 7); // three sold after the import read the stock
                }
            }
        });

        result.Issues.ShouldBeEmpty();
        (await StockAsync(first)).Stock.ShouldBe(6);
        (await StockAsync(second)).Stock.ShouldBe(37);
    }

    /// <summary>
    /// A row was copied, and the copy lost the ID of its variant, so only the other one can be compared with the stock at export.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARowThatRepeatsAnEditedRow_DoesNotChangeTheStockAgain(bool isCopyFirst)
    {
        var productId = await SeedStockAsync("COPIED", stock: 7, reserved: 1);
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(DataSyncEntityType.Inventory));
        var row = rows.ShouldHaveSingleItem();
        row["On hand"] = "10";
        rows.Insert(isCopyFirst ? 0 : 1, new Dictionary<string, string>(row) { ["Merchello Variant ID"] = Guid.NewGuid().ToString() });
        var csv = CsvTestEditor.Write(headers, rows);

        await _runner.ImportAsync(DataSyncEntityType.Inventory, csv);
        (await StockAsync(productId)).Stock.ShouldBe(10);
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(DataSyncEntityType.Inventory, csv);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    /// <summary>
    /// Two rows for the same stock, and each has a figure that the other leaves blank. Neither may be ignored. The stock at
    /// export is 10 with 4 reserved.
    /// </summary>
    [Theory]
    [InlineData("10", "", "10", "3", 7)] // Only the second row has the edited "Available"
    [InlineData("", "6", "12", "6", 12)] // Only the second row has the edited "On hand"
    [InlineData("10", "3", "10", "", 7)]
    [InlineData("12", "6", "", "6", 12)]
    public async Task AnEditedFigureThatOnlyOneOfTwoRowsHas_IsSaved(string onHand1, string available1, string onHand2, string available2, int expected)
    {
        var productId = await SeedStockAsync("TWO-ROWS", stock: 10, reserved: 4);
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(DataSyncEntityType.Inventory));
        var first = rows.ShouldHaveSingleItem();
        var second = new Dictionary<string, string>(first);
        (first["On hand"], first["Available"], second["On hand"], second["Available"]) = (onHand1, available1, onHand2, available2);
        var csv = CsvTestEditor.Write(headers, [first, second]);

        for (var i = 0; i < 2; i++)
        {
            await _runner.ImportAsync(DataSyncEntityType.Inventory, csv);
            (await StockAsync(productId)).Stock.ShouldBe(expected);
        }
    }

    [Fact]
    public async Task ARowOfOurExportWithoutFiguresAndWarehouse_StillChangesTheVariant()
    {
        var productId = await SeedStockAsync("NO-FIGURE", stock: 7, reserved: 1);
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(DataSyncEntityType.Inventory));
        var row = rows.ShouldHaveSingleItem();
        foreach (var column in new[] { "On hand", "Available", "Tracked", "Location", "Merchello Warehouse ID" })
        {
            row.ContainsKey(column).ShouldBeTrue(column);
            row[column] = "";
        }

        row["HS Code"] = "6217.10";
        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, CsvTestEditor.Write(headers, rows));

        run.Status.ShouldBe(DataSyncRunStatus.Completed);
        (await StockAsync(productId)).Stock.ShouldBe(7);
        using var db = _fixture.CreateDbContext();
        (await db.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).HsCode.ShouldBe("6217.10");
    }

    [Fact]
    public async Task TrackingIsOnlyChangedByTheTrackedColumn()
    {
        var product = await SeedStockAsync("TR-1", stock: 0, reserved: 0, trackStock: false);

        await _runner.ImportAsync(DataSyncEntityType.Inventory, "Handle,SKU,Location,On hand\nw,TR-1,Main,12\n");
        (await StockAsync(product)).ShouldSatisfyAllConditions(s => s.Stock.ShouldBe(12), s => s.TrackStock.ShouldBeFalse());

        await _runner.ImportAsync(DataSyncEntityType.Inventory, "Handle,SKU,Location,On hand,Tracked\nw,TR-1,Main,,TRUE\n");
        (await StockAsync(product)).ShouldSatisfyAllConditions(s => s.Stock.ShouldBe(12), s => s.TrackStock.ShouldBeTrue());

        await _runner.ImportAsync(DataSyncEntityType.Inventory, "Handle,SKU,Location,On hand,Tracked\nw,TR-1,Main,,\n");
        (await StockAsync(product)).ShouldSatisfyAllConditions(s => s.Stock.ShouldBe(12), s => s.TrackStock.ShouldBeTrue());
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, true, "", "HS Code (1)")]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, false, "621710", "HS Code (1)")]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty, true, "621710", "")]
    public async Task ABlankCell_ClearsOnlyInFullMode_AfterConfirmation(DataSyncUpdateMode mode, bool isConfirmed, string expected, string valuesToClear)
    {
        var product = await SeedStockAsync("HS-1", stock: 4, reserved: 1);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Products.SingleAsync(p => p.Id == product)).HsCode = "621710";
            await db.SaveChangesAsync();
        }

        // Two rows for one variant, as in a file with several warehouses, clear one value
        const string csv = "Handle,SKU,Location,HS Code,Available\nw,HS-1,Main,,\nw,HS-1,Main,,\n";
        var preview = await _runner.PreviewAsync(DataSyncEntityType.Inventory, csv, o => o.UpdateMode = mode);
        DataSyncTestRunner.ValuesToClear(preview).ShouldBe(valuesToClear);

        await _runner.ImportAsync(DataSyncEntityType.Inventory, csv, o => o.UpdateMode = mode, clearBlankValues: isConfirmed);

        await using var check = _fixture.CreateDbContext();
        ((await check.Products.SingleAsync(p => p.Id == product)).HsCode ?? "").ShouldBe(expected);
        // Stock is a live figure: a blank never touches it
        (await StockAsync(product)).Stock.ShouldBe(4);
    }

    [Fact]
    public async Task ARowThatFitsTwoVariants_IsSkippedInsteadOfGuessed()
    {
        var first = await SeedStockAsync("DUP", stock: 1, reserved: 0);
        var second = await SeedStockAsync("DUP", stock: 2, reserved: 0);

        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, "Handle,SKU,Location,On hand\nunknown,DUP,Main,50\n");

        run.ItemsSkipped.ShouldBe(1);
        (await IssuesAsync(run.Id)).ShouldContain(i => i.Code == "inventory_sku_ambiguous");
        ((await StockAsync(first)).Stock, (await StockAsync(second)).Stock).ShouldBe((1, 2));
    }

    /// <summary>
    /// Our export names the warehouse by its ID. Without the location the stock must not end up in the default warehouse.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task OurExportWithoutLocations_ChangesTheWarehouseWithTheId(bool removesColumn, bool hasDefault)
    {
        var (north, south) = await SeedTwoWarehousesAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Inventory);
        csv = removesColumn ? CsvTestEditor.WithoutColumns(csv, "Location") : CsvTestEditor.Edit(csv, "SKU", "W", "Location", "");
        csv = CsvTestEditor.Edit(csv, "Merchello Warehouse ID", south.ToString("D"), "On hand", "7");

        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, csv, o => o.DefaultWarehouseId = hasDefault ? north : null);

        (await StocksAsync()).ShouldBe([10, 7]);
        (await IssuesAsync(run.Id)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("SKU,Location,On hand\nW,,50\n")]
    [InlineData("SKU,Location,On hand\nW,Leeds,50\n")]
    [InlineData("SKU,On hand\nW,50\n")] // no column, but two warehouses
    public async Task ARowWhoseWarehouseIsUnknown_IsAnError_UnlessThePersonChoseADefault(string csv)
    {
        var (_, south) = await SeedTwoWarehousesAsync();

        (await _runner.PreviewAsync(DataSyncEntityType.Inventory, csv)).DryRunPreview!.Warnings.ShouldContain(w => w.Contains("warehouse"));
        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, csv);
        (await StocksAsync()).ShouldBe([10, 4]);
        var issue = (await IssuesAsync(run.Id)).ShouldHaveSingleItem();
        (issue.Code, issue.Severity, issue.RowNumber).ShouldBe(("inventory_warehouse_not_identified", DataSyncIssueSeverity.Error, 2));

        await _runner.ImportAsync(DataSyncEntityType.Inventory, csv, o => o.DefaultWarehouseId = south);
        (await StocksAsync()).ShouldBe([10, 50]);
    }

    [Fact]
    public async Task AFileWithoutAWarehouseColumn_ChangesTheOnlyWarehouse()
    {
        var id = await SeedStockAsync("ONE", stock: 5, reserved: 0);

        await _runner.ImportAsync(DataSyncEntityType.Inventory, "SKU,On hand\nONE,9\n");

        (await StockAsync(id)).Stock.ShouldBe(9);
    }

    [Fact]
    public async Task ALocationThatContradictsTheWarehouseId_IsAnError()
    {
        var (_, south) = await SeedTwoWarehousesAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Inventory);
        csv = CsvTestEditor.Edit(CsvTestEditor.Edit(csv, "Merchello Warehouse ID", south.ToString("D"), "On hand", "7"), "Location", "South", "Location", "North");

        var run = await _runner.ImportAsync(DataSyncEntityType.Inventory, csv);

        (await StocksAsync()).ShouldBe([10, 4]);
        (await IssuesAsync(run.Id)).ShouldHaveSingleItem().Severity.ShouldBe(DataSyncIssueSeverity.Error);
    }

    private async Task<(Guid North, Guid South)> SeedTwoWarehousesAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Widget");
        var product = builder.CreateProduct("Widget", root, 10m);
        product.Sku = "W";
        List<Guid> ids = [];
        foreach (var (name, stock) in new[] { ("North", 10), ("South", 4) })
        {
            var warehouse = builder.CreateWarehouse(name);
            builder.AddWarehouseToProductRoot(root, warehouse, 1);
            builder.CreateProductWarehouse(product, warehouse, stock: stock);
            ids.Add(warehouse.Id);
        }

        await builder.SaveChangesAsync();
        return (ids[0], ids[1]);
    }

    private async Task<List<int>> StocksAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductWarehouses.AsNoTracking().OrderBy(p => p.Warehouse.Name).Select(p => p.Stock).ToListAsync();
    }

    private async Task<List<DataSyncIssue>> IssuesAsync(Guid runId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncIssues.AsNoTracking().Where(i => i.RunId == runId).ToListAsync();
    }

    private Warehouse? _main;

    private async Task<Guid> SeedStockAsync(string sku, int stock, int reserved, bool trackStock = true)
    {
        var builder = _fixture.CreateDataBuilder();
        _main ??= builder.CreateWarehouse("Main");
        var root = builder.CreateProductRoot($"Widget {sku}");
        var product = builder.CreateProduct($"Widget {sku}", root, 10m);
        product.Sku = sku;
        builder.AddWarehouseToProductRoot(root, _main, 3);
        builder.CreateProductWarehouse(product, _main, stock: stock, trackStock: trackStock, reservedStock: reserved, reorderPoint: 2, reorderQuantity: 25);
        await builder.SaveChangesAsync();
        return product.Id;
    }

    internal async Task SeedAwkwardStockAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var main = builder.CreateWarehouse("Main, \"London\"");
        var twinA = builder.CreateWarehouse("Overflow");
        var twinB = builder.CreateWarehouse("Overflow");
        var taxGroup = builder.CreateTaxGroup();
        var type = builder.CreateProductType();

        Product Add(string name, string? sku, Warehouse warehouse, int stock, int reserved, bool track, string? hsCode = null)
        {
            var root = builder.CreateProductRoot(name, taxGroup, type);
            root.RootUrl = "shop/things/" + name.Length;
            var product = builder.CreateProduct(name, root, 10m);
            product.Sku = sku;
            product.HsCode = hsCode;
            builder.AddWarehouseToProductRoot(root, warehouse, 5);
            builder.CreateProductWarehouse(product, warehouse, stock: stock, trackStock: track, reservedStock: reserved, reorderPoint: 3, reorderQuantity: 40);
            return product;
        }

        Add("=Formula, with \"quotes\"", "=1+1", main, 10, 4, true, "6217.10");
        Add("Line\r\nbreak", "SKU, \"A\"", main, 7, 0, true);
        Add("Untracked", "UNTRACKED", main, 0, 0, false);
        Add("Oversold", "OVERSOLD", main, 2, 5, true);
        Add("Negative", "'0042", main, -3, 1, true);
        Add("No SKU", null, main, 6, 2, true);
        Add("Twin one", "TWIN", twinA, 11, 1, true);
        var shared = Add("Twin two!", "TWIN", twinB, 12, 2, true);
        builder.CreateProductWarehouse(shared, twinA, stock: 13, trackStock: false, reservedStock: 3);
        await builder.SaveChangesAsync();
    }

    private static string Edit(string csv, string sku, string column, string value)
    {
        var lines = csv.Split(["\r\n", "\n"], StringSplitOptions.None);
        var index = Array.IndexOf(lines[0].TrimStart('\uFEFF').Split(','), column);
        index.ShouldBeGreaterThanOrEqualTo(0);
        for (var i = 1; i < lines.Length; i++)
        {
            var cells = lines[i].Split(',');
            if (cells.Contains(sku))
            {
                cells[index] = value;
                lines[i] = string.Join(',', cells);
            }
        }

        return string.Join("\r\n", lines);
    }

    private async Task SetStockAsync(Guid productId, int stock)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.ProductWarehouses.SingleAsync(p => p.ProductId == productId)).Stock = stock;
        await db.SaveChangesAsync();
    }

    private async Task<ProductWarehouse> StockAsync(Guid productId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductWarehouses.AsNoTracking().SingleAsync(p => p.ProductId == productId);
    }
}
