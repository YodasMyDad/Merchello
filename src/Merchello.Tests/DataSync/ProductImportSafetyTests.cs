using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.DataSync.Services;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class ProductImportSafetyTests : IClassFixture<ServiceTestFixture>
{
    private static readonly string[] NewColumns =
    [
        "Merchello Product ID", "Merchello Variant ID", "Sale Price", "Sale Start (UTC)", "Sale End (UTC)", "Merchello On Hand At Export"
    ];

    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public ProductImportSafetyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    // ---- Round trip -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, false)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty, false)]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, true)] // a file of the current release does not have the new columns
    [InlineData(DataSyncUpdateMode.PatchNonEmpty, true)]
    public async Task ExportThenImport_ChangesNothing(DataSyncUpdateMode mode, bool currentReleaseFile)
    {
        var products = await SeedAwkwardCatalogAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);
        if (currentReleaseFile)
        {
            csv = CsvTestEditor.WithoutColumns(csv, NewColumns);
        }

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        var preview = await _runner.PreviewAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode);
        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture), string.Join("; ", (await IssuesAsync(run.Id)).Select(i => i.Message)));
        (await IssuesAsync(run.Id)).ShouldBeEmpty();
        run.ItemsUpdated.ShouldBe(products);
        run.ItemsCreated.ShouldBe(0);
        preview.DryRunPreview!.Warnings.ShouldNotContain(w => w.Contains("clear"));
        preview.DryRunPreview.ImagesToDownloadCount.ShouldBe(0);
        preview.DryRunPreview.WillUpdateCount.ShouldBe(products);
    }

    [Fact]
    public async Task ExportThenImport_WithPricesRoundedByTheCurrentRelease_KeepsTheExactPrices()
    {
        await SeedAwkwardCatalogAsync();
        var csv = CsvTestEditor.WithoutColumns(await _runner.ExportAsync(DataSyncEntityType.Products), NewColumns);
        // The current release writes two decimals
        csv = CsvTestEditor.Edit(csv, "Variant SKU", "FRACTION", "Variant Price", "1.23");
        csv = CsvTestEditor.Edit(csv, "Variant SKU", "FRACTION", "Cost per item", "0.46");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task AStoreWithItsOwnWarehouses_ExportsAndImportsOnlyThose()
    {
        var builder = _fixture.CreateDataBuilder();
        var (ours, theirs) = (builder.CreateWarehouse("Ours"), builder.CreateWarehouse("Theirs"));
        var product = builder.CreateProduct("Shared", builder.CreateProductRoot("Shared"), 10m);
        product.Sku = "SHARED";
        product.ProductRoot.RootUrl = "shared";
        builder.CreateProductWarehouse(product, ours, stock: 10, reservedStock: 4);
        builder.CreateProductWarehouse(product, theirs, stock: 50, reservedStock: 5);
        await builder.SaveChangesAsync();
        var store = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-a", StoreName = "Shop A", IsActive = true, SortOrder = 1, RestrictWarehousesToAssigned = true };
        await using (var db = _fixture.CreateDbContext())
        {
            db.MerchelloStores.Add(store);
            await db.SaveChangesAsync();
            db.Set<MerchelloStoreWarehouse>().Add(new MerchelloStoreWarehouse { StoreId = store.Id, WarehouseId = ours.Id });
            await db.SaveChangesAsync();
        }

        using var scope = _fixture.GetService<IStoreContext>().BeginScope(store.Id, store.StoreKey, isDefaultStore: false, isMultiStoreActive: true);
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);
        CsvTestEditor.Cell(csv, "Variant SKU", "SHARED", "Variant Inventory Qty").ShouldBe("10");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));

        await _runner.ImportAsync(DataSyncEntityType.Products, CsvTestEditor.Edit(csv, "Variant SKU", "SHARED", "Variant Inventory Qty", "12"));
        (await StockAsync(product.Id, ours.Id)).Stock.ShouldBe(12);
        (await StockAsync(product.Id, theirs.Id)).Stock.ShouldBe(50);
    }

    // ---- Missing columns and blank cells ----------------------------------------------------------------------------

    [Theory]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty)]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate)]
    public async Task AFileWithOnlyPrices_ChangesOnlyThePrice(DataSyncUpdateMode mode)
    {
        var (root, variant) = await SeedProductAsync("PATCH-1", configure: (r, p) =>
        {
            r.RootName = "Beautiful Widget";
            r.RootUrl = "patch-widget";
            r.Status = ProductStatus.Draft;
            p.OnSale = true;
            p.PreviousPrice = 15m;
        });
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Products, "Handle,Variant SKU,Variant Price\npatch-widget,PATCH-1,12.00\n", o => o.UpdateMode = mode);

        (await ChangesSinceAsync(before)).ShouldHaveSingleItem().ShouldMatch(@"\.Price: 10(\.0+)? -> 12");
        (await RootAsync(root)).RootName.ShouldBe("Beautiful Widget");
        (await VariantAsync(variant)).OnSale.ShouldBeTrue();
    }

    [Fact]
    public async Task PatchMode_WithEveryOptionalCellBlank_ChangesNothing()
    {
        await SeedAwkwardCatalogAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);
        var headers = csv.Split(["\r\n", "\n"], StringSplitOptions.None)[0].TrimStart('\uFEFF').Split(',');
        var blank = string.Join(',', headers) + "\r\n" + string.Join(',', headers.Select(h => h switch
        {
            "Handle" => "full",
            "Variant SKU" => "FULL-RED-S",
            _ => ""
        })) + "\r\n";
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Products, blank, o => o.UpdateMode = DataSyncUpdateMode.PatchNonEmpty);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task FullMode_ABlankCellClears_AfterConfirmation_ExceptRequiredAndLiveValues()
    {
        var (root, variant) = await SeedProductAsync("CLEAR-1", stock: 7, configure: (r, p) =>
        {
            r.RootUrl = "clear-me";
            r.Description = "{\"markup\":\"<p>Text</p>\",\"blocks\":null}";
            r.Vendor = r.ShoppingFeedBrand = "Acme";
            r.PageTitle = "Seo";
            r.MetaDescription = "Meta";
            p.Gtin = "4006381333931";
            p.HsCode = "621710";
            p.CostOfGoods = 4m;
            p.OnSale = true;
            p.PreviousPrice = 20m;
        });
        const string csv =
            "Handle,Title,Body (HTML),Vendor,SEO Title,SEO Description,Variant SKU,Variant Price,Variant Compare At Price,Variant Barcode,HS Code,Cost per item,Variant Inventory Tracker,Variant Inventory Qty,Status,Type,Variant Tax Code\n" +
            "clear-me,,,,,,CLEAR-1,,,,,,,,,,\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Products, csv);
        DataSyncTestRunner.ValuesToClear(preview).ShouldBe(
            "Body (HTML) (1), Cost per item (1), HS Code (1), SEO Description (1), SEO Title (1), Variant Barcode (1), Variant Compare At Price (1), Vendor (1)");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        run.StageMessage!.ShouldContain("8");
        (await IssuesAsync(run.Id)).ShouldHaveSingleItem().Message.ShouldContain("Vendor (1)");

        run = await _runner.ImportAsync(DataSyncEntityType.Products, csv, clearBlankValues: true);
        (await IssuesAsync(run.Id)).ShouldHaveSingleItem().Code.ShouldBe("values_cleared");

        var after = await RootAsync(root);
        after.RootName.ShouldBe("Widget CLEAR-1");
        after.Status.ShouldBe(ProductStatus.Active);
        after.Description!.ShouldNotContain("Text");
        after.Vendor.ShouldBeNull();
        after.ShoppingFeedBrand.ShouldBeNullOrEmpty();
        after.PageTitle.ShouldBeNullOrEmpty();
        after.MetaDescription.ShouldBeNullOrEmpty();
        var p = await VariantAsync(variant);
        p.Sku.ShouldBe("CLEAR-1");
        p.Gtin.ShouldBeNullOrEmpty();
        p.HsCode.ShouldBeNullOrEmpty();
        p.CostOfGoods.ShouldBe(0m);
        p.Price.ShouldBe(10m);
        p.OnSale.ShouldBeFalse();
        p.PreviousPrice.ShouldBeNull();
        (await StockAsync(variant)).ShouldSatisfyAllConditions(s => s.Stock.ShouldBe(7), s => s.TrackStock.ShouldBeTrue());
    }

    // ---- Timed sales ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(-1, 5, "8", "10")]  // running
    [InlineData(2, 5, "10", "")]    // scheduled
    [InlineData(-5, -2, "10", "")]  // ended
    public async Task ATimedSale_ExportsThePriceInForce_AndTheSaleInItsOwnColumns(int startDays, int endDays, string price, string compareAt)
    {
        await SeedTimedSaleAsync("TIMED", startDays, endDays);

        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);

        string Cell(string column) => CsvTestEditor.Cell(csv, "Variant SKU", "TIMED", column);
        Cell("Variant Price").ShouldBe($"{price}.00");
        Cell("Variant Compare At Price").ShouldBe(compareAt == "" ? "" : $"{compareAt}.00");
        Cell("Sale Price").ShouldBe("8.00");
        Cell("Sale Start (UTC)").ShouldEndWith("Z");
        Cell("Sale End (UTC)").ShouldEndWith("Z");
    }

    [Fact]
    public async Task ASaleThatStartsBetweenExportAndImport_IsKept()
    {
        var variant = await SeedTimedSaleAsync("TIMED", 2, 5);
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);
        var oldCsv = CsvTestEditor.WithoutColumns(csv, NewColumns);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Products.SingleAsync(p => p.Id == variant)).SaleStartUtc = DateTime.UtcNow.AddMinutes(-5);
            await db.SaveChangesAsync();
        }

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(DataSyncEntityType.Products, oldCsv);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Theory]
    [InlineData(-1, "9", 9, 10)]  // running: the price in force is the sale price
    [InlineData(2, "12", 8, 12)]  // scheduled: the price in force is the regular price
    public async Task ANewPrice_ChangesThePriceInForce_AndKeepsTheSaleDates(int startDays, string newPrice, int expectedSale, int expectedRegular)
    {
        var variant = await SeedTimedSaleAsync("TIMED", startDays, 5);
        var dates = await VariantAsync(variant);
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Products), "Variant SKU", "TIMED", "Variant Price", newPrice);

        foreach (var file in new[] { csv, CsvTestEditor.WithoutColumns(csv, NewColumns) })
        {
            await _runner.ImportAsync(DataSyncEntityType.Products, file);

            var p = await VariantAsync(variant);
            (p.Price, p.PreviousPrice, p.OnSale).ShouldBe((expectedSale, expectedRegular, true));
            (p.SaleStartUtc, p.SaleEndUtc).ShouldBe((dates.SaleStartUtc, dates.SaleEndUtc));
        }
    }

    [Theory]
    [InlineData(-1, "9", "10.00", "8.00", 9, 10, "sale_price_unclear")] // running: the price in force wins
    [InlineData(-1, "8.00", "10.00", "7", 8, 10, "sale_price_unclear")]
    [InlineData(-1, "7", "10.00", "7", 7, 10, null)]
    [InlineData(-1, "8.00", "12", "8.00", 8, 12, null)]
    [InlineData(-1, "8.00", "0", "8.00", 8, null, null)] // no sale any more
    [InlineData(2, "10.00", "", "7", 7, 10, null)] // scheduled: the price in force is the regular one
    [InlineData(2, "12", "", "7", 7, 12, null)]
    [InlineData(2, "7", "", "8.00", 8, 10, "sale_price_not_lower")]
    public async Task ARowWithASalePrice_IsReadFromItsCellsAlone(
        int startDays, string price, string compareAt, string salePrice, int expected, int? expectedRegular, string? expectedCode)
    {
        var variant = await SeedTimedSaleAsync("TIMED", startDays, 5);
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);
        foreach (var (column, value) in new[] { ("Variant Price", price), ("Variant Compare At Price", compareAt), ("Sale Price", salePrice) })
        {
            csv = CsvTestEditor.Edit(csv, "Variant SKU", "TIMED", column, value);
        }

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        (await IssuesAsync(run.Id)).Where(i => i.Code.StartsWith("sale_")).Select(i => i.Code).ShouldBe(expectedCode == null ? [] : [expectedCode]);
        for (var i = 0; i < 2; i++)
        {
            var after = await VariantAsync(variant);
            (after.Price, after.PreviousPrice, after.OnSale).ShouldBe((expected, expectedRegular, expectedRegular != null));
            await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        }
    }

    /// <summary>
    /// The product that gives a SKU up can come after the one that gets it.
    /// </summary>
    [Fact]
    public async Task ASkuThatMovesToAnEarlierProduct_IsMovedAtOnce()
    {
        var (_, first) = await SeedProductAsync("MOVE-1");
        var (_, second) = await SeedProductAsync("MOVE-2");
        var csv = await ExportWithSkusAsync(("MOVE-1", "MOVE-2"), ("MOVE-2", "MOVE-3"));

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        (await IssuesAsync(run.Id)).Select(i => i.Message).ShouldBeEmpty();
        ((await VariantAsync(first)).Sku, (await VariantAsync(second)).Sku).ShouldBe(("MOVE-2", "MOVE-3"));
        var once = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        once.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task SkusThatAllMoveUpOne_AreMovedAtOnce(int length)
    {
        List<Guid> variants = [];
        foreach (var i in Enumerable.Range(1, length))
        {
            variants.Add((await SeedProductAsync($"UP-{i}")).VariantId);
        }

        var csv = await ExportWithSkusAsync([.. Enumerable.Range(1, length).Select(i => ($"UP-{i}", $"UP-{i + 1}"))]);

        await ImportTwiceWithoutIssuesAsync(csv);

        foreach (var i in Enumerable.Range(1, length))
        {
            (await VariantAsync(variants[i - 1])).Sku.ShouldBe($"UP-{i + 1}");
        }
    }

    [Fact]
    public async Task ANewProduct_WithASkuThatALaterRowFrees_IsImportedAtOnce()
    {
        var (_, existing) = await SeedProductAsync("FREED");
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(DataSyncEntityType.Products));
        var added = rows.Single().ToDictionary(c => c.Key, c => c.Key.StartsWith("Merchello") ? "" : c.Value);
        (added["Handle"], added["Title"], added["Variant Price"]) = ("another", "Another", "7.00");
        rows.Single()["Variant SKU"] = "MOVED";

        await ImportTwiceWithoutIssuesAsync(CsvTestEditor.Write(headers, [added, .. rows]));

        (await VariantAsync(existing)).Sku.ShouldBe("MOVED");
        await using var db = _fixture.CreateDbContext();
        var created = await db.Products.AsNoTracking().SingleAsync(p => p.Sku == "FREED");
        (created.Name, created.Price, created.AvailableForPurchase).ShouldBe(("Another", 7m, true));
    }

    /// <summary>
    /// The new product gets the SKU of the first one, which waits itself for the SKU of the last one.
    /// </summary>
    [Fact]
    public async Task ANewProduct_AtTheEndOfAChain_IsImportedAtOnce()
    {
        await SeedProductAsync("LINK-1");
        await SeedProductAsync("LINK-2");
        var (headers, rows) = CsvTestEditor.Read(await ExportWithSkusAsync(("LINK-1", "LINK-2"), ("LINK-2", "LINK-3")));
        var added = rows[0].ToDictionary(c => c.Key, c => c.Key.StartsWith("Merchello") ? "" : c.Value);
        (added["Handle"], added["Title"], added["Variant SKU"]) = ("another", "Another", "LINK-1");

        await ImportTwiceWithoutIssuesAsync(CsvTestEditor.Write(headers, [added, .. rows]));

        await using var db = _fixture.CreateDbContext();
        (await db.Products.AsNoTracking().OrderBy(p => p.Sku).Select(p => p.Name).ToListAsync()).ShouldBe(["Another", "Widget LINK-1", "Widget LINK-2"]);
    }

    [Fact]
    public async Task ANewProduct_WithASkuThatStaysTaken_IsReported()
    {
        await SeedProductAsync("TAKEN");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, "Handle,Title,Variant SKU,Variant Price\nanother,Another,TAKEN,7\n");

        (await IssuesAsync(run.Id)).ShouldHaveSingleItem().Code.ShouldBe("create_product_failed");
        run.ItemsCreated.ShouldBe(0);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    /// <summary>
    /// The new variant is in the shop before the import knows whether another product gives the SKU up. The import can also be
    /// stopped before that.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewVariant_ThatWaitsForItsSku_HasThePriceAndStockOfTheFile(bool isGivenUp)
    {
        await SeedAwkwardCatalogAsync();
        await SeedProductAsync("TAKEN");
        var csv =
            "Handle,Option1 Name,Option1 Value,Option2 Name,Option2 Value,Variant SKU,Variant Price,Variant Inventory Tracker,Variant Inventory Qty\n" +
            "full,\"Colour, main\",Green,Size,S,TAKEN,13.50,merchello,4\n" +
            $"taken,,,,,{(isGivenUp ? "GIVEN-UP" : "TAKEN")},10,,\n";

        var issues = await ImportDirectlyAsync(csv, async () => (await NewVariantsForSaleAsync()).ShouldBe([(13.5m, 4, false)]));

        issues.Select(i => i.Code).ShouldBe(isGivenUp ? [] : ["update_variant_failed"]);
        (await NewVariantsForSaleAsync()).ShouldBe([(13.5m, 4, isGivenUp)]);

        async Task<List<(decimal, int, bool)>> NewVariantsForSaleAsync()
        {
            await using var db = _fixture.CreateDbContext();
            var variants = await db.Products.AsNoTracking().Include(p => p.ProductWarehouses)
                .Where(p => p.ProductRoot.RootUrl == "shop/men/full" && p.AvailableForPurchase && !p.Sku!.StartsWith("FULL-RED") && !p.Sku.StartsWith("FULL-BLUE"))
                .ToListAsync();
            return variants.Select(v => (v.Price, v.ProductWarehouses.Sum(w => w.Stock), v.Sku == "TAKEN")).ToList();
        }
    }

    private async Task ImportTwiceWithoutIssuesAsync(string csv)
    {
        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        (await IssuesAsync(run.Id)).Select(i => i.Message).ShouldBeEmpty();
        var once = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        once.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task ThreeProductsThatPassTheirSkusOnInARing_KeepThem_AndAreReported()
    {
        foreach (var sku in new[] { "RING-1", "RING-2", "RING-3" })
        {
            await SeedProductAsync(sku);
        }

        var csv = await ExportWithSkusAsync(("RING-1", "RING-2"), ("RING-2", "RING-3"), ("RING-3", "RING-1"));
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        (await IssuesAsync(run.Id)).Select(i => i.Code).ShouldBe(Enumerable.Repeat("update_variant_failed", 3));
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    /// <summary>
    /// Guards the second try of a waiting SKU: it must end, and it must not save one half of a swap. Earlier releases
    /// refused a swap as well.
    /// </summary>
    [Fact]
    public async Task TwoProductsThatSwapTheirSkus_KeepThem_AndAreReported()
    {
        await SeedProductAsync("SWAP-1");
        await SeedProductAsync("SWAP-2");
        var csv = await ExportWithSkusAsync(("SWAP-1", "SWAP-2"), ("SWAP-2", "SWAP-1"));
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        for (var i = 0; i < 2; i++)
        {
            var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);

            (await IssuesAsync(run.Id)).Select(issue => issue.Code).ShouldBe(["update_variant_failed", "update_variant_failed"]);
            before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        }
    }

    private async Task<string> ExportWithSkusAsync(params (string Old, string New)[] skus)
    {
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(DataSyncEntityType.Products));
        var edited = skus.Select(s => rows.Single(r => r["Variant SKU"] == s.Old)).ToList();
        foreach (var (row, sku) in edited.Zip(skus))
        {
            row["Variant SKU"] = sku.New;
        }

        return CsvTestEditor.Write(headers, edited);
    }

    [Theory]
    [InlineData("Google Shopping / Condition", "USED")]
    [InlineData("Cost per item", "2.123456")]
    public async Task ACellThatIsStoredInAnotherForm_IsSavedOnce(string column, string value)
    {
        await SeedProductAsync("FORM");
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Products), "Variant SKU", "FORM", column, value);
        await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        var once = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        once.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Theory]
    [InlineData("Variant Taxable", "false", 0, null)]
    [InlineData("Variant Tax Code", "Zero", 0, "product_tax_unclear")] // "Variant Taxable" is still true
    [InlineData("Variant Tax Code", "Reduced", 5, null)]
    [InlineData("Google Shopping / Condition", "used", 20, null)]
    [InlineData("Google Shopping / Condition", "shiny", 20, "product_condition_unknown")]
    [InlineData("Google Shopping / Condition", "USED", 20, null)]
    public async Task AnEditedTaxOrConditionCell_CountsOnce(string column, string value, int expectedRate, string? expectedCode)
    {
        var (rootId, _) = await SeedProductAsync("TAXED");
        var builder = _fixture.CreateDataBuilder();
        builder.CreateTaxGroup("Zero", 0m);
        builder.CreateTaxGroup("Reduced", 5m);
        await builder.SaveChangesAsync();
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Products), "Variant SKU", "TAXED", column, value);

        for (var i = 0; i < 2; i++)
        {
            var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);

            await using var db = _fixture.CreateDbContext();
            var root = await db.RootProducts.AsNoTracking().Include(r => r.TaxGroup).SingleAsync(r => r.Id == rootId);
            root.TaxGroup!.TaxPercentage.ShouldBe(expectedRate);
            root.ShoppingFeedCondition.ShouldBe(value is "used" or "USED" ? "used" : "new");
            (await IssuesAsync(run.Id)).Select(issue => issue.Code).ShouldBe(expectedCode == null ? [] : [expectedCode]);
        }
    }

    [Theory]
    [InlineData("false", false)] // what the export wrote, because nobody could buy the archived product
    [InlineData("true", true)]
    public async Task AnArchivedProductThatBecomesActive_FollowsThePublishedCell_AtTheFirstImport(string published, bool isAvailable)
    {
        var (rootId, variant) = await SeedProductAsync("ARCHIVED", configure: (root, _) => root.Status = ProductStatus.Archived);
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Products), "Variant SKU", "ARCHIVED", "Status", "active");
        CsvTestEditor.Cell(csv, "Variant SKU", "ARCHIVED", "Published").ShouldBe("false");
        csv = CsvTestEditor.Edit(csv, "Variant SKU", "ARCHIVED", "Published", published);

        for (var i = 0; i < 2; i++)
        {
            var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);

            await using var db = _fixture.CreateDbContext();
            (await db.RootProducts.SingleAsync(r => r.Id == rootId)).Status.ShouldBe(ProductStatus.Active);
            (await VariantAsync(variant)).AvailableForPurchase.ShouldBe(isAvailable);
            (await IssuesAsync(run.Id)).Any(issue => issue.Code == "product_published_unclear").ShouldBe(i == 0 && !isAvailable);
        }
    }

    [Fact]
    public async Task ADigitalProductThatNeedsShippingNow_DoesNotGetItsDownloadsBack_FromTheNextImport()
    {
        var (rootId, _) = await SeedProductAsync("EBOOK", configure: (root, _) =>
        {
            root.IsDigitalProduct = true;
            root.ExtendedData["MaxDownloadsPerLink"] = "3";
            root.ExtendedData["Season"] = "Spring";
        });
        const string csv = "Handle,Variant SKU,Variant Requires Shipping,Merchello:RootExtendedDataJson\n" +
                           "ebook,EBOOK,true,\"{\"\"MaxDownloadsPerLink\"\":\"\"3\"\",\"\"Season\"\":\"\"Autumn\"\"}\"\n";

        for (var i = 0; i < 2; i++)
        {
            await _runner.ImportAsync(DataSyncEntityType.Products, csv);

            await using var db = _fixture.CreateDbContext();
            var root = await db.RootProducts.AsNoTracking().SingleAsync(r => r.Id == rootId);
            root.IsDigitalProduct.ShouldBeFalse();
            root.ExtendedData.ShouldNotContainKey("MaxDownloadsPerLink");
            root.ExtendedData["Season"].UnwrapJsonElement()!.ToString().ShouldBe("Autumn");
        }
    }

    [Fact]
    public async Task ClearingTheSaleColumns_EndsATimedSale_AndNewDatesMoveIt()
    {
        var variant = await SeedTimedSaleAsync("TIMED", 2, 5);
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);

        await _runner.ImportAsync(DataSyncEntityType.Products, CsvTestEditor.Edit(csv, "Variant SKU", "TIMED", "Sale End (UTC)", "2099-01-31T09:00:00+02:00"));
        (await VariantAsync(variant)).SaleEndUtc.ShouldBe(new DateTime(2099, 1, 31, 7, 0, 0));

        foreach (var column in new[] { "Sale Price", "Sale Start (UTC)", "Sale End (UTC)" })
        {
            csv = CsvTestEditor.Edit(csv, "Variant SKU", "TIMED", column, "");
        }

        await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        (await VariantAsync(variant)).ShouldSatisfyAllConditions(v => v.OnSale.ShouldBeTrue(), v => v.SaleEndUtc.ShouldBe(new DateTime(2099, 1, 31, 7, 0, 0)));

        await _runner.ImportAsync(DataSyncEntityType.Products, csv, clearBlankValues: true);
        var p = await VariantAsync(variant);
        (p.Price, p.OnSale, p.PreviousPrice, p.SaleStartUtc, p.SaleEndUtc).ShouldBe((10m, false, null, null, null));
    }

    [Theory]
    [InlineData("8.00", false, 8d, 10d)] // the file does not know about the sale: it goes on
    [InlineData("7.00", false, 7d, 10d)]
    [InlineData("12.00", false, 8d, 10d)] // refused, because the sale price would not be lower
    [InlineData("12.00", true, 12d, null)]
    public async Task ABlankCompareAtPrice_EndsASaleOnlyAfterConfirmation(string price, bool isConfirmed, double expected, double? expectedRegular)
    {
        var (_, variant) = await SeedProductAsync("ONSALE", configure: (_, p) => (p.Price, p.PreviousPrice, p.OnSale) = (8m, 10m, true));

        var run = await _runner.ImportAsync(DataSyncEntityType.Products,
            $"Handle,Variant SKU,Variant Price,Variant Compare At Price\nonsale,ONSALE,{price},\n", clearBlankValues: isConfirmed);

        var after = await VariantAsync(variant);
        (after.Price, after.PreviousPrice, after.OnSale).ShouldBe(((decimal)expected, (decimal?)expectedRegular, expectedRegular != null));
        (await IssuesAsync(run.Id)).Any(i => i.Code == "sale_price_not_lower").ShouldBe(price == "12.00" && !isConfirmed);
    }

    [Fact]
    public async Task ACompareAtPriceOfZero_EndsTheSaleWithoutConfirmation()
    {
        var (_, variant) = await SeedProductAsync("ONSALE", configure: (_, p) => (p.Price, p.PreviousPrice, p.OnSale) = (8m, 10m, true));

        await _runner.ImportAsync(DataSyncEntityType.Products, "Handle,Variant SKU,Variant Price,Variant Compare At Price\nonsale,ONSALE,12,0\n");

        var after = await VariantAsync(variant);
        (after.Price, after.PreviousPrice, after.OnSale).ShouldBe((12m, null, false));
    }

    [Fact]
    public async Task ASalePriceThatIsNotLowerThanTheRegularPrice_IsRefusedWithBothPrices()
    {
        var variant = await SeedTimedSaleAsync("TIMED", -1, 5);

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, "Handle,Variant SKU,Variant Price\ntimed,TIMED,11.00\n");

        var p = await VariantAsync(variant);
        (p.Price, p.PreviousPrice, p.OnSale).ShouldBe((8m, 10m, true));
        var issue = (await IssuesAsync(run.Id)).ShouldHaveSingleItem();
        issue.Code.ShouldBe("sale_price_not_lower");
        issue.Message.ShouldContain("11");
        issue.Message.ShouldContain("10");
    }

    // ---- Stock ------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Variant Inventory Tracker", "shopify", 5, true, 5, true)]           // a tracker and no quantity
    [InlineData("Variant Inventory Qty", "9", 5, true, 9, true)]                      // a quantity and no tracker column
    [InlineData("Variant Inventory Tracker,Variant Inventory Qty", ",9", 5, true, 9, true)] // a quantity and a blank tracker
    [InlineData("Variant Inventory Tracker,Variant Inventory Qty", "shopify,", 5, true, 5, true)]
    [InlineData("Variant Inventory Tracker,Variant Inventory Qty", ",0", 5, true, 5, true)] // Shopify: not tracked there
    [InlineData("Variant Inventory Tracker", "shopify", 5, false, 5, true)]
    [InlineData("Variant Inventory Tracker", "untracked", 5, true, 5, false)]
    [InlineData("Variant Inventory Qty", "9", 5, false, 9, false)]
    public async Task StockAndTrackingAreSeparate(string columns, string cells, int stock, bool tracked, int expectedStock, bool expectedTracked)
    {
        var (_, variant) = await SeedProductAsync("STOCK-1", stock: stock, reserved: 2, tracked: tracked);

        await _runner.ImportAsync(DataSyncEntityType.Products, $"Handle,Variant SKU,{columns}\nstock-1,STOCK-1,{cells}\n");

        var row = await StockAsync(variant);
        (row.Stock, row.TrackStock, row.ReservedStock, row.ReorderPoint, row.ReorderQuantity).ShouldBe((expectedStock, expectedTracked, 2, 3, 40));
    }

    [Fact]
    public async Task StockSoldSinceTheExport_IsNotPutBack()
    {
        var (_, variant) = await SeedProductAsync("SOLD-1", stock: 10);
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);
        await SetStockAsync(variant, 7);

        await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        (await StockAsync(variant)).Stock.ShouldBe(7);

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, CsvTestEditor.Edit(csv, "Variant SKU", "SOLD-1", "Variant Inventory Qty", "50"));
        (await StockAsync(variant)).Stock.ShouldBe(7);
        (await IssuesAsync(run.Id)).ShouldHaveSingleItem().Code.ShouldBe("product_stock_moved");
    }

    [Fact]
    public async Task SalesMadeWhileTheImportRuns_AreKept()
    {
        var (_, first) = await SeedProductAsync("LIVE-1", stock: 5);
        var (_, second) = await SeedProductAsync("LIVE-2", stock: 10);
        var (_, third) = await SeedProductAsync("LIVE-3", stock: 10);
        const string csv = "Handle,Variant SKU,Variant Inventory Qty\nlive-1,LIVE-1,6\nlive-2,LIVE-2,30\nlive-3,LIVE-3,10\n";

        (await ImportDirectlyAsync(csv, async () =>
        {
            await SetStockAsync(second, 7); // three sold after the import started
            await SetStockAsync(third, 9);
        })).ShouldBeEmpty();

        (await StockAsync(first)).Stock.ShouldBe(6);
        (await StockAsync(second)).Stock.ShouldBe(27);
        (await StockAsync(third)).Stock.ShouldBe(9);
    }

    [Fact]
    public async Task AnEditedTotal_OfAVariantInSeveralWarehouses_IsNotGuessed()
    {
        var builder = _fixture.CreateDataBuilder();
        var (a, b) = (builder.CreateWarehouse("A"), builder.CreateWarehouse("B"));
        var product = builder.CreateProduct("Split", builder.CreateProductRoot("Split"), 10m);
        product.Sku = "SPLIT";
        product.ProductRoot.RootUrl = "split";
        builder.CreateProductWarehouse(product, a, stock: 3);
        builder.CreateProductWarehouse(product, b, stock: 4);
        await builder.SaveChangesAsync();
        const string csv = "Handle,Variant SKU,Variant Price,Variant Inventory Qty\nsplit,SPLIT,11,20\n";

        (await _runner.PreviewAsync(DataSyncEntityType.Products, csv)).DryRunPreview!.Warnings.ShouldContain(w => w.Contains("Inventory import"));
        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        ((await StockAsync(product.Id, a.Id)).Stock, (await StockAsync(product.Id, b.Id)).Stock).ShouldBe((3, 4));
        (await VariantAsync(product.Id)).Price.ShouldBe(11m);
        (await IssuesAsync(run.Id)).ShouldHaveSingleItem().Code.ShouldBe("product_stock_in_several_warehouses");
    }

    // ---- Matching, options and pictures -----------------------------------------------------------------------------

    [Fact]
    public async Task ProductsWithTheSameLastUrlSegment_AreToldApart()
    {
        var (first, _) = await SeedProductAsync("TWIN-1", configure: (r, _) => (r.RootUrl, r.RootName) = ("men/shirt", "Men's shirt"));
        var (second, _) = await SeedProductAsync("TWIN-2", configure: (r, _) => (r.RootUrl, r.RootName) = ("women/shirt", "Women's shirt"));
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, CsvTestEditor.Edit(csv, "Variant SKU", "TWIN-2", "Title", "Ladies' shirt"));

        run.ItemsCreated.ShouldBe(0);
        ((await RootAsync(first)).RootName, (await RootAsync(second)).RootName).ShouldBe(("Men's shirt", "Ladies' shirt"));

        // The current release writes both products under one handle: nothing may be mixed up
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(DataSyncEntityType.Products, CsvTestEditor.WithoutColumns(csv, NewColumns));
        (await ChangesSinceAsync(before)).Where(d => !d.Contains(".RootName:") && !d.Contains(".Name:")).ShouldBeEmpty();
    }

    /// <summary>
    /// The file has a handle and a title, but no SKU and no product ID.
    /// </summary>
    /// <param name="expected">The product that gets the new vendor, or null when the file does not say which one it means.</param>
    [Theory]
    [InlineData("men/shirt", "Shirt", "women/shirt", "Shirt", null)]
    [InlineData("men/shirt", "Shirt", "women/shirt", "Blouse", 0)]
    [InlineData("shirt", "Shirt", "women/shirt", "Shirt", 0)]
    [InlineData("shirt", "Renamed", "women/shirt", "Shirt", null)]
    [InlineData("shirt", "Renamed", "women/shirt", "Blouse", 0)]
    public async Task AHandleThatTwoProductsHave_NeverChangesTheWrongOne(string firstUrl, string firstName, string secondUrl, string secondName, int? expected)
    {
        var (first, _) = await SeedProductAsync("TWIN-1", configure: (r, _) => (r.RootUrl, r.RootName) = (firstUrl, firstName));
        var (second, _) = await SeedProductAsync("TWIN-2", configure: (r, _) => (r.RootUrl, r.RootName) = (secondUrl, secondName));
        var before = ((await RootAsync(first)).Vendor, (await RootAsync(second)).Vendor);

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, "Handle,Title,Vendor\nshirt,Shirt,New vendor\n", o => o.UpdateMode = DataSyncUpdateMode.PatchNonEmpty);

        run.ItemsCreated.ShouldBe(0);
        ((await RootAsync(first)).Vendor, (await RootAsync(second)).Vendor).ShouldBe(expected == 0 ? ("New vendor", before.Item2) : before);
        (await IssuesAsync(run.Id)).Any(i => i.Code == "product_handle_ambiguous").ShouldBe(expected == null);
    }

    [Fact]
    public async Task ARowThatIsCopiedToANewHandle_BecomesANewProduct()
    {
        var (original, _) = await SeedProductAsync("COPY-1");
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);
        var copy = CsvTestEditor.Edit(csv, "Variant SKU", "COPY-1", "Handle", "copy-2");
        copy = CsvTestEditor.Edit(copy, "Handle", "copy-2", "Title", "Copy two");
        copy = CsvTestEditor.Edit(copy, "Handle", "copy-2", "Variant SKU", "COPY-2");

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv.TrimEnd() + "\r\n" + copy.TrimEnd().Split(["\r\n", "\n"], StringSplitOptions.None)[^1] + "\r\n");

        (run.ItemsCreated, run.ItemsUpdated).ShouldBe((1, 1));
        (await RootAsync(original)).RootName.ShouldBe("Widget COPY-1");
    }

    [Fact]
    public async Task ANewVariantRow_AddsTheVariant_AndLeavesTheOthersAlone()
    {
        await SeedAwkwardCatalogAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Products,
            "Handle,Option1 Name,Option1 Value,Option2 Name,Option2 Value,Variant SKU,Variant Price,Variant Inventory Tracker,Variant Inventory Qty\n" +
            "full,\"Colour, main\",Green,Size,S,FULL-GREEN-S,13.50,merchello,4\n",
            o => o.UpdateMode = DataSyncUpdateMode.PatchNonEmpty);

        var added = await FindVariantAsync("FULL-GREEN-S");
        added.Price.ShouldBe(13.5m);
        added.AvailableForPurchase.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        (await db.ProductWarehouses.AsNoTracking().Where(w => w.ProductId == added.Id).ToListAsync()).Sum(w => w.Stock).ShouldBe(4);
        var siblings = await db.Products.AsNoTracking().Where(p => p.ProductRootId == added.ProductRootId).ToListAsync();
        siblings.Count.ShouldBe(6); // Green/M was not in the file
        siblings.Single(p => p.Sku != "FULL-GREEN-S" && !csv.Contains(p.Sku!)).AvailableForPurchase.ShouldBeFalse();
        (await ChangesSinceAsync(before)).Where(d => !d.Contains("(no row)") && !d.Contains(".ProductOptions:")).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty, true)]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, false)]
    public async Task VariantsMissingFromAThirdPartyFile_AreOnlyTakenOffSaleInFullModeAfterConfirmation(DataSyncUpdateMode mode, bool available)
    {
        await SeedAwkwardCatalogAsync();
        const string csv =
            "Handle,Option1 Name,Option1 Value,Option2 Name,Option2 Value,Variant SKU,Variant Price\n" +
            "full,\"Colour, main\",Red,Size,S,FULL-RED-S,10\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode);
        DataSyncTestRunner.Losses(preview).ShouldBe(available ? "" : "2 variant(s)");
        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode);
        (await FindVariantAsync("FULL-RED-M")).AvailableForPurchase.ShouldBeTrue();
        run.StageMessage!.Contains("not confirmed: 2 variant(s)").ShouldBe(!available);

        await _runner.ImportAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode, clearBlankValues: true);
        (await FindVariantAsync("FULL-RED-S")).AvailableForPurchase.ShouldBeTrue();
        (await FindVariantAsync("FULL-RED-M")).AvailableForPurchase.ShouldBe(available);
    }

    [Fact]
    public async Task RowsRemovedFromOurOwnExport_ChangeNothing()
    {
        await SeedAwkwardCatalogAsync();
        var csv = CsvTestEditor.WithoutRows(await _runner.ExportAsync(DataSyncEntityType.Products), "Variant SKU", "FULL-RED-M");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task ACorrectedOptionValue_RenamesIt_InsteadOfAddingAVariant()
    {
        await SeedAwkwardCatalogAsync();
        var variant = await FindVariantAsync("FULL-RED-S");
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);
        csv = CsvTestEditor.Edit(csv, "Option1 Value", "Red", "Option1 Value", "Crimson");

        await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        var root = await RootAsync(variant.ProductRootId);
        root.ProductOptions.Single(o => o.Name == "Colour, main").ProductOptionValues.Select(v => v.Name).ShouldBe(["Crimson", "Blue"], ignoreOrder: true);
        (await FindVariantAsync("FULL-RED-S")).Id.ShouldBe(variant.Id);
        (await CountVariantsAsync(variant.ProductRootId)).ShouldBe(4);
    }

    [Fact]
    public async Task PatchMode_AddsPictures_AndFullMode_ReplacesThemAfterConfirmation()
    {
        var (root, _) = await SeedProductAsync("PIC-1", configure: (r, _) => r.RootImages = [Guid.NewGuid().ToString(), Guid.NewGuid().ToString()]);
        var existing = (await RootAsync(root)).RootImages;
        var csv = $"Handle,Variant SKU,Image Src,Image Position\npic-1,PIC-1,{existing[1]},1\npic-1,,https://cdn.example.com/new.jpg,2\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Products, csv);
        preview.DryRunPreview!.ImagesToDownloadCount.ShouldBe(1);

        await _runner.ImportAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = DataSyncUpdateMode.PatchNonEmpty);
        var patched = (await RootAsync(root)).RootImages;
        patched.Take(2).ShouldBe(existing);
        patched.Count.ShouldBe(3);

        // The picture that was downloaded before is in the file, so only the other one is left out
        DataSyncTestRunner.Losses(await _runner.PreviewAsync(DataSyncEntityType.Products, csv)).ShouldBe("1 picture(s)");
        await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        (await RootAsync(root)).RootImages.Order().ShouldBe(patched.Order());

        await _runner.ImportAsync(DataSyncEntityType.Products, csv, clearBlankValues: true);
        var replaced = (await RootAsync(root)).RootImages;
        replaced.Count.ShouldBe(2);
        replaced[0].ShouldBe(existing[1]);
    }

    [Fact]
    public async Task PublishedAndStatus_AreChangedOnlyWhenTheirCellChanges()
    {
        await SeedAwkwardCatalogAsync();
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);
        var hidden = await FindVariantAsync("FULL-BLUE-M");
        hidden.AvailableForPurchase.ShouldBeFalse("setup");

        await _runner.ImportAsync(DataSyncEntityType.Products, CsvTestEditor.Edit(csv, "Variant SKU", "FULL-RED-S", "Status", "draft"));
        (await RootAsync(hidden.ProductRootId)).Status.ShouldBe(ProductStatus.Draft);
        (await FindVariantAsync("FULL-RED-S")).AvailableForPurchase.ShouldBeTrue();
        (await FindVariantAsync("FULL-BLUE-M")).AvailableForPurchase.ShouldBeFalse();

        await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        await _runner.ImportAsync(DataSyncEntityType.Products, CsvTestEditor.Edit(csv, "Variant SKU", "FULL-RED-S", "Published", "false"));
        (await RootAsync(hidden.ProductRootId)).Status.ShouldBe(ProductStatus.Active);
        (await FindVariantAsync("FULL-RED-S")).AvailableForPurchase.ShouldBeFalse();
    }

    [Fact]
    public async Task OurExport_CreatesTheSameSalesInAnEmptyShop()
    {
        var variant = await SeedTimedSaleAsync("TIMED", 2, 5);
        var original = await VariantAsync(variant);
        var csv = await _runner.ExportAsync(DataSyncEntityType.Products);
        _fixture.ResetDatabase();
        var builder = _fixture.CreateDataBuilder();
        builder.CreateWarehouse("Main");
        builder.CreateTaxGroup();
        await builder.SaveChangesAsync();

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        run.ItemsCreated.ShouldBe(1);
        var copy = await FindVariantAsync("TIMED");
        (copy.Price, copy.PreviousPrice, copy.OnSale).ShouldBe((8m, 10m, true));
        copy.SaleStartUtc!.Value.ShouldBe(original.SaleStartUtc!.Value, TimeSpan.FromSeconds(1));
        copy.SaleEndUtc!.Value.ShouldBe(original.SaleEndUtc!.Value, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task AShopifyFile_StillCreatesAndUpdatesProducts()
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateWarehouse("Main");
        builder.CreateTaxGroup();
        await builder.SaveChangesAsync();
        const string header =
            "Handle,Title,Body (HTML),Vendor,Product Category,Type,Tags,Published,Option1 Name,Option1 Value,Option2 Name,Option2 Value,Variant SKU,Variant Grams,Variant Inventory Tracker,Variant Inventory Qty,Variant Inventory Policy,Variant Price,Variant Compare At Price,Variant Requires Shipping,Variant Taxable,Variant Barcode,Image Src,Image Position,SEO Title,Variant Weight Unit,Cost per item,Status\n";
        const string file = header +
            "tee,Tee,<p>Soft</p>,Acme,Apparel,Shirts,\"new, summer\",true,Colour,Red,Size,S,TEE-RS,200,shopify,5,deny,20.00,25.00,true,true,111,https://cdn.shopify.com/a.jpg,1,Tee SEO,g,8.00,active\n" +
            "tee,,,,,,,,,Red,,M,TEE-RM,200,shopify,6,deny,20.00,,true,true,112,https://cdn.shopify.com/b.jpg,2,,g,8.00,\n" +
            "tee,,,,,,,,,Blue,,S,TEE-BS,200,,0,deny,22.00,,true,true,113,,,,g,8.00,\n";

        (await _runner.ImportAsync(DataSyncEntityType.Products, file)).ItemsCreated.ShouldBe(1);
        var red = await FindVariantAsync("TEE-RS");
        (red.Price, red.PreviousPrice, red.OnSale).ShouldBe((20m, 25m, true));
        (await StockAsync(red.Id)).Stock.ShouldBe(5);
        (await StockAsync((await FindVariantAsync("TEE-BS")).Id)).TrackStock.ShouldBeFalse();
        (await CountVariantsAsync(red.ProductRootId)).ShouldBe(4);

        // The same file again, with a new price, title and variant
        var update = file.Replace("tee,Tee,", "tee,Tee two,").Replace("22.00", "23.00") +
                     "tee,,,,,,,,,Blue,,L,TEE-BL,200,shopify,3,deny,22.50,,true,true,114,,,,g,8.00,\n";
        var run = await _runner.ImportAsync(DataSyncEntityType.Products, update);

        (run.ItemsCreated, run.ItemsUpdated).ShouldBe((0, 1));
        (await IssuesAsync(run.Id)).Select(i => i.Message).ShouldBeEmpty();
        (await RootAsync(red.ProductRootId)).RootName.ShouldBe("Tee two");
        (await FindVariantAsync("TEE-RS")).Id.ShouldBe(red.Id);
        (await FindVariantAsync("TEE-BS")).Price.ShouldBe(23m);
        (await FindVariantAsync("TEE-BL")).Price.ShouldBe(22.5m);
        (await RootAsync(red.ProductRootId)).RootImages.Count.ShouldBe(2);
    }

    [Fact]
    public async Task APicture_IsRemovedFromOurExport_ByClearingItsCell()
    {
        var (root, _) = await SeedProductAsync("PIC-2", configure: (r, _) => r.RootImages = [Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString()]);
        var existing = (await RootAsync(root)).RootImages;
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Products), "Image Position", "2", "Image Src", "");

        DataSyncTestRunner.ValuesToClear(await _runner.PreviewAsync(DataSyncEntityType.Products, csv)).ShouldBe("Image Src (1)");
        await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        (await RootAsync(root)).RootImages.ShouldBe(existing);

        await _runner.ImportAsync(DataSyncEntityType.Products, csv, clearBlankValues: true);
        (await RootAsync(root)).RootImages.ShouldBe([existing[0], existing[2]]);
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate, "Image Src (1)")]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty, "")]
    public async Task ABlankPictureCellBesideAFilledOne_RemovesThePictureOnlyAfterConfirmation(DataSyncUpdateMode mode, string valuesToClear)
    {
        var (root, _) = await SeedProductAsync("PIC-3", configure: (r, _) => r.RootImages = [Guid.NewGuid().ToString(), Guid.NewGuid().ToString()]);
        var existing = (await RootAsync(root)).RootImages;
        var csv = $"Handle,Variant SKU,Variant Price,Image Src,Image Position\npic-3,PIC-3,10,{existing[0]},1\npic-3,,,,2\n";

        DataSyncTestRunner.ValuesToClear(await _runner.PreviewAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode)).ShouldBe(valuesToClear);
        await _runner.ImportAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode);
        (await RootAsync(root)).RootImages.ShouldBe(existing);

        await _runner.ImportAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode, clearBlankValues: true);
        (await RootAsync(root)).RootImages.ShouldBe(valuesToClear.Length > 0 ? [existing[0]] : existing);
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty)]
    public async Task ABlankImagePosition_DoesNotMoveThePicture(DataSyncUpdateMode mode)
    {
        var (root, _) = await SeedProductAsync("PIC-4", configure: (r, _) => r.RootImages = [Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString()]);
        var existing = (await RootAsync(root)).RootImages;
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Products), "Image Position", "1", "Image Position", "");

        await _runner.ImportAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode, clearBlankValues: true);

        (await RootAsync(root)).RootImages.ShouldBe(existing);
    }

    // ---- Seeding ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Returns the number of products.
    /// </summary>
    /// <param name="copies">How often to add the two products with many variants. See <see cref="BlankCellMatrix"/>.</param>
    internal async Task<int> SeedAwkwardCatalogAsync(int copies = 1)
    {
        var builder = _fixture.CreateDataBuilder();
        var (main, second) = (builder.CreateWarehouse("Main"), builder.CreateWarehouse("Second, \"B\""));
        var taxGroup = builder.CreateTaxGroup("VAT 20%, standard", 20m);
        var zeroRated = builder.CreateTaxGroup("Zero-rated food", 0m);
        var type = builder.CreateProductType("Shirts, tops & \"more\"", "shirts");
        var (sale, summer) = (builder.CreateProductCollection("Summer, 2026"), builder.CreateProductCollection("Sale"));
        await builder.SaveChangesAsync();

        var count = 0;
        ProductRoot Root(string name, string? url, TaxGroup? tax = null)
        {
            count++;
            var root = builder.CreateProductRoot(name, tax ?? taxGroup, type);
            root.RootUrl = url;
            builder.AddWarehouseToProductRoot(root, main, 3);
            return root;
        }

        Product Variant(ProductRoot root, string? sku, decimal price, bool isDefault = true, string? options = null)
        {
            var product = builder.CreateProduct($"{root.RootName} {sku}", root, price, isDefault);
            product.Sku = sku;
            product.VariantOptionsKey = options;
            return product;
        }

        ProductOptionValue Value(string name, int order) => new() { Id = Guid.NewGuid(), Name = name, FullName = $"custom {name}", SortOrder = order, HexValue = "#ff0000" };

        // Every field, commas, quotes, line breaks, formulas, other scripts
        (Product RedSmall, Product BlueSmall) AddFull(string suffix)
        {
            var full = Root($"=Full \"tee\", größe Ω{suffix}", $"shop/men/full{suffix}", taxGroup);
            full.Description = "{\"markup\":\"<p>Line one,<br>\\r\\nline \\\"two\\\"</p>\\n\",\"blocks\":{\"layout\":{}}}";
            full.Vendor = "Müller, Söhne";
            full.ShoppingFeedBrand = "Another brand";
            full.GoogleShoppingFeedCategory = "Apparel > Shirts, tops";
            full.ShoppingFeedCondition = "used";
            full.PageTitle = "+SEO, \"title\"";
            full.MetaDescription = "'quoted' description\nsecond line";
            full.RootImages = [Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString()];
            full.DefaultPackageConfigurations = [new ProductPackage { Weight = 0.12345m, LengthCm = 10m }, new ProductPackage { Weight = 2m }];
            full.ExtendedData["Shopify:ProductCategory"] = "Some category";
            full.ExtendedData["Custom"] = "keep";
            full.Collections = [sale, summer];
            var (red, blue, small, medium) = (Value("Red", 0), Value("Blue", 1), Value("S", 0), Value("M", 1));
            full.ProductOptions =
            [
                new ProductOption { Id = Guid.NewGuid(), Name = "Colour, main", Alias = "colour", SortOrder = 0, IsVariant = true, OptionTypeAlias = "colour", OptionUiAlias = "image", ProductOptionValues = [red, blue] },
                new ProductOption { Id = Guid.NewGuid(), Name = "Size", Alias = "size", SortOrder = 1, IsVariant = true, ProductOptionValues = [small, medium] },
                new ProductOption
                {
                    Id = Guid.NewGuid(), Name = "Engraving", Alias = "engraving", SortOrder = 2, IsVariant = false, InputType = OptionInputType.Text, MaxLength = 20,
                    ValidationRegex = "^[a-z]+$", IsRequired = true, ProductOptionValues = [new ProductOptionValue { Id = Guid.NewGuid(), Name = "Text", PriceAdjustment = 2.5m }]
                }
            ];
            var redSmall = Variant(full, $"FULL-RED-S{suffix}", 10m, true, $"{red.Id},{small.Id}");
            redSmall.Gtin = "0012345678905";
            redSmall.HsCode = "6109100010";
            redSmall.CostOfGoods = 4.4321m;
            redSmall.Images = [Guid.NewGuid().ToString(), Guid.NewGuid().ToString()];
            redSmall.PackageConfigurations = [new ProductPackage { Weight = 0.45359237m, LengthCm = 1.25m, WidthCm = 2m, HeightCm = 3m }, new ProductPackage { Weight = 9m }];
            var redMedium = Variant(full, $"FULL-RED-M{suffix}", 12m, false, $"{medium.Id},{red.Id}");
            redMedium.OnSale = true;
            redMedium.PreviousPrice = 15.99m;
            var blueSmall = Variant(full, $"FULL-BLUE-S{suffix}", 12m, false, $"{blue.Id},{small.Id}");
            blueSmall.PreviousPrice = 14m; // left over from a sale that was switched off
            var blueMedium = Variant(full, $"FULL-BLUE-M{suffix}", 12m, false, $"{blue.Id},{medium.Id}");
            blueMedium.AvailableForPurchase = blueMedium.CanPurchase = false;
            builder.CreateProductWarehouse(redSmall, main, stock: 10, reservedStock: 4, reorderPoint: 2, reorderQuantity: 9);
            builder.CreateProductWarehouse(redSmall, second, stock: 3, trackStock: false);
            builder.CreateProductWarehouse(redMedium, main, stock: 0, trackStock: false);
            builder.CreateProductWarehouse(blueSmall, main, stock: 1, reservedStock: 5);
            return (redSmall, blueSmall);
        }

        static string Suffix(int copy) => copy == 0 ? "" : $"-copy-{copy}";
        var fulls = Enumerable.Range(0, copies).Select(c => AddFull(Suffix(c))).ToList();
        var (redSmall, blueSmall) = fulls[0];

        // Sale windows
        foreach (var (sku, start, end) in new[] { ("RUNNING", -1, 5), ("SCHEDULED", 2, 5), ("ENDED", -9, -2), ("OPEN-END", -3, 0), ("OPEN-START", 0, 7) })
        {
            var product = Variant(Root($"Timed {sku}", $"timed-{sku.ToLowerInvariant()}"), sku, 7.5m);
            product.OnSale = true;
            product.PreviousPrice = 10.25m;
            product.SaleStartUtc = start == 0 ? null : DateTime.UtcNow.AddDays(start);
            product.SaleEndUtc = end == 0 ? null : DateTime.UtcNow.AddDays(end);
            builder.CreateProductWarehouse(product, main, stock: 5, reservedStock: 5);
        }

        // The same handle in the export, no URL, no SKU, status, tax, fractions
        Variant(Root("Hat one", "men/hat"), "HAT-1", 5m);
        Variant(Root("Hat two", "women/hat"), "HAT-2", 6m);
        Variant(Root("No url at all", null), "NO-URL", 5m);
        Variant(Root("No sku", "no-sku"), null, 5m);
        var fraction = Variant(Root("Fraction", "fraction", zeroRated), "FRACTION", 1.2345m);
        fraction.CostOfGoods = 0.4567m;
        var draft = Root("Draft", "draft");
        draft.Status = ProductStatus.Draft;
        Variant(draft, "=DRAFT", 5m);
        var archived = Root("Archived", "archived");
        archived.Status = ProductStatus.Archived;
        Variant(archived, "'0042", 5m);
        var digital = Root("Digital", "digital");
        digital.IsDigitalProduct = true;
        digital.ExtendedData["DigitalFileIds"] = $"[\"{Guid.NewGuid()}\",\"{Guid.NewGuid()}\"]";
        digital.ExtendedData["DigitalDeliveryMethod"] = "EmailDelivered";
        digital.ExtendedData["DownloadLinkExpiryDays"] = "0";
        digital.ExtendedData["MaxDownloadsPerLink"] = "3";
        Variant(digital, "DIGITAL", 5m);
        var subscription = Root("Coffee every month", "coffee-subscription");
        subscription.IsSubscriptionProduct = true;
        subscription.SubscriptionBillingInterval = BillingInterval.Monthly;
        subscription.SubscriptionBillingIntervalCount = 2;
        subscription.SubscriptionTrialDays = 14;
        Variant(subscription, "COFFEE", 15m);
        foreach (var mode in Enum.GetValues<BundleFulfilmentMode>())
        {
            var bundle = Variant(Root($"Bundle {mode}", $"bundle-{mode}"), $"BUNDLE-{mode}", 30m);
            bundle.IsBundle = true;
            bundle.BundleFulfilmentMode = mode;
            bundle.BundleComponents =
            [
                new ProductBundleComponent { ComponentProduct = redSmall, Quantity = 2, SortOrder = 1 },
                new ProductBundleComponent { ComponentProduct = blueSmall, IsOptional = true, PriceAdjustment = 2.55m, SortOrder = 0 }
            ];
            builder.CreateProductWarehouse(bundle, main, stock: 4, reservedStock: 1);
        }

        // More options than the file has columns for
        foreach (var suffix in Enumerable.Range(0, copies).Select(Suffix))
        {
            var deep = Root($"Deep{suffix}", $"deep{suffix}");
            var values = Enumerable.Range(0, 4).Select(o => new[] { Value($"o{o}a", 0), Value($"o{o}b", 1) }).ToArray();
            deep.ProductOptions = values.Select((v, i) => new ProductOption { Id = Guid.NewGuid(), Name = $"Option {i}", Alias = $"o{i}", SortOrder = i, IsVariant = true, ProductOptionValues = [.. v] }).ToList();
            for (var i = 0; i < 16; i++)
            {
                Variant(deep, i < 14 ? $"DEEP-{i}{suffix}" : null, 5m + i, i == 0, string.Join(',', values.Select((v, o) => v[(i >> o) & 1].Id)));
            }
        }

        // A price list in another currency
        var euro = new Merchello.Core.Markets.Models.PriceList { Name = "Euro", Alias = "euro", CurrencyCode = "EUR", IsActive = true };
        await builder.SaveChangesAsync();
        await using var db = _fixture.CreateDbContext();
        db.PriceLists.Add(euro);
        db.PriceListEntries.AddRange(fulls.Select(f => new Merchello.Core.Markets.Models.PriceListEntry { PriceListId = euro.Id, ProductId = f.RedSmall.Id, CurrencyCode = "EUR", Price = 9.99m, CompareAtPrice = 12m, PricesIncludeTax = true }));
        var tag = new ProductTag { Name = "soft, warm", NormalizedName = "soft, warm" };
        var other = new ProductTag { Name = "new", NormalizedName = "new" };
        db.Set<ProductTag>().AddRange(tag, other);
        db.Set<ProductRootTag>().AddRange(fulls.SelectMany(f => new[] { tag, other }.Select(t => new ProductRootTag { ProductRootId = f.RedSmall.ProductRootId, ProductTagId = t.Id })));
        await db.SaveChangesAsync();
        return count;
    }

    private Warehouse? _main;
    private TaxGroup? _taxGroup;
    private ProductType? _type;

    private async Task<(Guid RootId, Guid VariantId)> SeedProductAsync(
        string sku, int stock = 5, int reserved = 0, bool tracked = true, Action<ProductRoot, Product>? configure = null)
    {
        var builder = _fixture.CreateDataBuilder();
        _main ??= builder.CreateWarehouse("Main");
        _taxGroup ??= builder.CreateTaxGroup();
        _type ??= builder.CreateProductType();
        var root = builder.CreateProductRoot($"Widget {sku}", _taxGroup, _type);
        root.RootUrl = sku.ToLowerInvariant();
        var product = builder.CreateProduct($"Widget {sku}", root, 10m);
        product.Sku = sku;
        configure?.Invoke(root, product);
        builder.AddWarehouseToProductRoot(root, _main, 3);
        builder.CreateProductWarehouse(product, _main, stock: stock, trackStock: tracked, reservedStock: reserved, reorderPoint: 3, reorderQuantity: 40);
        await builder.SaveChangesAsync();
        return (root.Id, product.Id);
    }

    private async Task<Guid> SeedTimedSaleAsync(string sku, int startDays, int endDays) =>
        (await SeedProductAsync(sku, configure: (_, p) =>
        {
            p.Price = 8m;
            p.PreviousPrice = 10m;
            p.OnSale = true;
            p.SaleStartUtc = DateTime.UtcNow.AddDays(startDays);
            p.SaleEndUtc = DateTime.UtcNow.AddDays(endDays);
        })).VariantId;

    /// <summary>
    /// Runs the processor itself, to do something after the first product was imported.
    /// </summary>
    private async Task<List<DataSyncIssue>> ImportDirectlyAsync(string csv, Func<Task> afterFirstProduct)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var processor = _fixture.GetService<IEnumerable<IDataSyncEntityProcessor>>().OfType<ProductDataSyncProcessor>().Single();
        var document = new DataSyncCsvEngine().ParseAndInspectBytes(System.Text.Encoding.UTF8.GetBytes(csv));
        var isDone = false;
        var result = await processor.ImportAsync(new DataSyncProcessingContext
        {
            Run = new DataSyncRun { Id = Guid.NewGuid() },
            Document = document,
            Options = new DataSyncImportOptionsDto(),
            TargetToSourceMap = csv.Split('\n')[0].Split(',').ToDictionary(h => h.Replace(" ", "").Replace("SKU", "Sku")),
            ReportProgressAsync = async (_, _) =>
            {
                if (!isDone)
                {
                    isDone = true;
                    await afterFirstProduct();
                }
            }
        });
        return result.Issues;
    }

    /// <summary>
    /// Every changed value, without the timestamp and the audit entry that belong to a real change.
    /// </summary>
    private async Task<List<string>> ChangesSinceAsync(DatabaseSnapshot before) =>
        before.DifferencesTo(await DatabaseSnapshot.CaptureAsync(_fixture))
            .Where(d => !d.Contains(".DateUpdated:") && !d.StartsWith("merchelloAuditTrailEntries", StringComparison.Ordinal))
            .ToList();

    private async Task<List<DataSyncIssue>> IssuesAsync(Guid runId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncIssues.AsNoTracking().Where(i => i.RunId == runId).ToListAsync();
    }

    private async Task<ProductRoot> RootAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.RootProducts.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    private async Task<Product> VariantAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Products.AsNoTracking().SingleAsync(p => p.Id == id);
    }

    private async Task<Product> FindVariantAsync(string sku)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Products.AsNoTracking().SingleAsync(p => p.Sku == sku);
    }

    private async Task<int> CountVariantsAsync(Guid rootId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Products.CountAsync(p => p.ProductRootId == rootId);
    }

    private async Task<ProductWarehouse> StockAsync(Guid productId, Guid? warehouseId = null)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductWarehouses.AsNoTracking()
            .SingleAsync(p => p.ProductId == productId && (warehouseId == null || p.WarehouseId == warehouseId));
    }

    private async Task SetStockAsync(Guid productId, int stock)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.ProductWarehouses.SingleAsync(p => p.ProductId == productId)).Stock = stock;
        await db.SaveChangesAsync();
    }
}
