using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.Markets.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Prices of markets, prices with tax, options, tags, collections and tax groups of products that already exist.
/// </summary>
[Collection("Integration Tests")]
public class ProductImportCatalogFieldTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public ProductImportCatalogFieldTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Fact]
    public async Task AMarketPriceColumn_ChangesOnlyThatPrice()
    {
        var variant = await SeedAsync("MKT");
        var list = new PriceList { Name = "Euro", Alias = "euro", CurrencyCode = "EUR", IsActive = true };
        await using (var db = _fixture.CreateDbContext())
        {
            db.PriceLists.Add(list);
            db.PriceListEntries.AddRange(
                new PriceListEntry { PriceListId = list.Id, ProductId = variant.Id, CurrencyCode = "EUR", Price = 9m, CompareAtPrice = 12m, PricesIncludeTax = true },
                new PriceListEntry { PriceListId = list.Id, ProductId = variant.Id, CurrencyCode = "EUR", Price = 7m, MinQuantity = 10 });
            await db.SaveChangesAsync();
        }

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        await ImportAsync("Handle,Variant SKU,Price / Euro,Compare At Price / Euro\nmkt,MKT,9.00,12.00\n");
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));

        await ImportAsync("Handle,Variant SKU,Price / Euro\nmkt,MKT,8.50\n");
        await EntryShouldBeAsync(8.5m, 12m);

        const string blank = "Handle,Variant SKU,Price / Euro,Compare At Price / Euro\nmkt,MKT,8.50,\n";
        await ImportAsync(blank, DataSyncUpdateMode.PatchNonEmpty);
        await EntryShouldBeAsync(8.5m, 12m);

        DataSyncTestRunner.ValuesToClear(await _runner.PreviewAsync(DataSyncEntityType.Products, blank)).ShouldBe("Compare At Price / Euro (1)");
        await ImportAsync(blank);
        await EntryShouldBeAsync(8.5m, 12m);
        await ImportAsync(blank, clearBlankValues: true);
        await EntryShouldBeAsync(8.5m, null);

        async Task EntryShouldBeAsync(decimal price, decimal? compareAt)
        {
            await using var db = _fixture.CreateDbContext();
            var entries = await db.PriceListEntries.AsNoTracking().OrderBy(e => e.MinQuantity).ToListAsync();
            (entries[0].Price, entries[0].CompareAtPrice, entries[0].PricesIncludeTax).ShouldBe((price, compareAt, true));
            entries[1].Price.ShouldBe(7m);
        }
    }

    [Fact]
    public async Task PricesWithTax_AreComparedWithoutTax()
    {
        var variant = await SeedAsync("GROSS", configure: p => (p.Price, p.PreviousPrice, p.OnSale) = (8.33m, 16.67m, true));
        void Gross(DataSyncImportOptionsDto o) => o.TaxPriceMode = DataSyncTaxPriceMode.GrossIncludingTax;
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Products, "Handle,Variant SKU,Variant Price,Variant Compare At Price\ngross,GROSS,10.00,20.00\n", Gross);
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));

        await _runner.ImportAsync(DataSyncEntityType.Products, "Handle,Variant SKU,Variant Price\ngross,GROSS,\"12,00\"\n", Gross);
        var after = await VariantAsync("GROSS");
        (after.Id, after.Price, after.PreviousPrice, after.OnSale).ShouldBe((variant.Id, 10m, 16.67m, true));
    }

    [Theory]
    [InlineData("20.00", "15.00")] // Shops write a lower compare-at price, the price itself or 0 for "no sale"
    [InlineData("20.00", "20.00")]
    [InlineData("20.00", "0.00")]
    public async Task ACompareAtPriceThatIsNotHigher_MeansNoSale(string price, string compareAt)
    {
        await SeedAsync("NOSALE", configure: p => (p.Price, p.PreviousPrice, p.OnSale) = (18m, 25m, true));

        await ImportAsync($"Handle,Variant SKU,Variant Price,Variant Compare At Price\nnosale,NOSALE,{price},{compareAt}\n");

        var after = await VariantAsync("NOSALE");
        (after.Price, after.PreviousPrice, after.OnSale).ShouldBe((20m, null, false));
    }

    [Fact]
    public async Task TagsAndCollections_KeepNamesWithCommas_AndClearOnlyInFullModeAfterConfirmation()
    {
        var variant = await SeedAsync("TAGS");
        await using (var db = _fixture.CreateDbContext())
        {
            var tag = new ProductTag { Name = "soft, warm", NormalizedName = "soft, warm" };
            db.Set<ProductTag>().Add(tag);
            db.Set<ProductRootTag>().Add(new ProductRootTag { ProductRootId = variant.ProductRootId, ProductTagId = tag.Id });
            db.ProductCollections.Add(new ProductCollection { Name = "Summer, 2026" });
            await db.SaveChangesAsync();
        }

        await ImportAsync("Handle,Variant SKU,Tags,Collection\ntags,TAGS,\"new, soft, warm\",\"Summer, 2026, Sale\"\n");
        await ShouldHaveAsync(["new", "soft, warm"], ["Sale", "Summer, 2026"]);

        const string blank = "Handle,Variant SKU,Tags,Collection\ntags,TAGS,,\n";
        await ImportAsync(blank, DataSyncUpdateMode.PatchNonEmpty);
        await ShouldHaveAsync(["new", "soft, warm"], ["Sale", "Summer, 2026"]);

        await ImportAsync(blank);
        await ShouldHaveAsync(["new", "soft, warm"], ["Sale", "Summer, 2026"]);

        await ImportAsync(blank, clearBlankValues: true);
        await ShouldHaveAsync([], []);

        async Task ShouldHaveAsync(string[] tags, string[] collections)
        {
            await using var db = _fixture.CreateDbContext();
            var root = await db.RootProducts.AsNoTracking().Include(r => r.Collections).Include(r => r.ProductRootTags).ThenInclude(t => t.ProductTag)
                .SingleAsync(r => r.Id == variant.ProductRootId);
            root.ProductRootTags.Select(t => t.ProductTag.Name).ShouldBe(tags, ignoreOrder: true);
            root.Collections.Select(c => c.Name).ShouldBe(collections, ignoreOrder: true);
        }
    }

    [Theory]
    [InlineData("Variant Tax Code", "Reduced", "Reduced")]
    [InlineData("Variant Tax Code", "PC040100", "Standard VAT")] // a tax code of another system
    [InlineData("Variant Tax Code", "", "Standard VAT")]
    [InlineData("Variant Taxable", "true", "Standard VAT")]
    [InlineData("Variant Taxable", "false", "No Tax")]
    public async Task TheTaxGroup_ChangesOnlyToOneTheShopKnows(string column, string cell, string expected)
    {
        var variant = await SeedAsync("TAX");
        var builder = _fixture.CreateDataBuilder();
        builder.CreateTaxGroup("Reduced", 5m);
        await builder.SaveChangesAsync();

        await ImportAsync($"Handle,Variant SKU,{column}\ntax,TAX,{cell}\n");

        await using var db = _fixture.CreateDbContext();
        (await db.RootProducts.Where(r => r.Id == variant.ProductRootId).Select(r => r.TaxGroup!.Name).SingleAsync()).ShouldBe(expected);
    }

    [Fact]
    public async Task TheVariantId_FindsAVariantWhoseSkuIsEdited()
    {
        var variant = await SeedAsync("OLD-SKU");
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(DataSyncEntityType.Products), "Variant SKU", "OLD-SKU", "Variant SKU", "NEW-SKU");

        await ImportAsync(csv);

        (await VariantAsync("NEW-SKU")).Id.ShouldBe(variant.Id);
    }

    [Fact]
    public async Task ANewOption_ReplacesTheVariantsOnlyInFullModeAfterConfirmation_AndKeepsWhatTheFileLeavesOut()
    {
        var old = await SeedAsync("OPT-S", configure: p => (p.Gtin, p.CostOfGoods) = ("4006381333931", 3m));
        const string csv =
            "Handle,Option1 Name,Option1 Value,Variant SKU,Variant Price\nopt-s,Size,S,OPT-S,11.00\nopt-s,Size,M,OPT-M,12.00\n";

        var patch = await ImportAsync(csv, DataSyncUpdateMode.PatchNonEmpty);
        (await IssuesAsync(patch.Id)).ShouldContain(i => i.Code == "product_option_not_added");
        (await VariantAsync("OPT-S")).Id.ShouldBe(old.Id);

        DataSyncTestRunner.Losses(await _runner.PreviewAsync(DataSyncEntityType.Products, csv)).ShouldBe("1 variant(s)");
        (await IssuesAsync((await ImportAsync(csv)).Id)).ShouldContain(i => i.Code == "product_option_not_added" && i.Message.Contains("confirm"));
        (await VariantAsync("OPT-S")).Id.ShouldBe(old.Id);

        await ImportAsync(csv, clearBlankValues: true);
        var small = await VariantAsync("OPT-S");
        (small.Price, small.Gtin, small.CostOfGoods, small.AvailableForPurchase).ShouldBe((11m, "4006381333931", 3m, true));
        (await StockAsync(small.Id)).Stock.ShouldBe(5);
        (await VariantAsync("OPT-M")).Price.ShouldBe(12m);
    }

    [Fact]
    public async Task ANewOption_IsRefusedWhileStockIsReserved()
    {
        var old = await SeedAsync("RES-S", reserved: 1);

        var run = await ImportAsync("Handle,Option1 Name,Option1 Value,Variant SKU,Variant Price\nres-s,Size,S,RES-S,11.00\n");

        (await IssuesAsync(run.Id)).ShouldContain(i => i.Code == "product_option_not_added" && i.Message.Contains("reserved"));
        var after = await VariantAsync("RES-S");
        (after.Id, after.Price).ShouldBe((old.Id, 11m));
        (await StockAsync(old.Id)).ReservedStock.ShouldBe(1);
    }

    [Fact]
    public async Task APictureThatCannotBeDownloaded_DoesNotRemoveTheOldOnes()
    {
        var picture = Guid.NewGuid().ToString();
        var variant = await SeedAsync("PIC", configure: p =>
        {
            p.ProductRoot.RootImages = [picture];
            p.Images = [picture];
        });

        await ImportAsync("Handle,Variant SKU,Image Src,Variant Image\npic,PIC,https://cdn.example.com/not-found.jpg,https://cdn.example.com/not-found.jpg\n");

        (await VariantAsync("PIC")).Images.ShouldBe([picture]);
        await using var db = _fixture.CreateDbContext();
        (await db.RootProducts.AsNoTracking().SingleAsync(r => r.Id == variant.ProductRootId)).RootImages.ShouldBe([picture]);
    }

    [Fact]
    public async Task AChangedWeight_KeepsTheDimensionsAndTheOtherPackages()
    {
        await SeedAsync("BOX", configure: p => p.PackageConfigurations = [new ProductPackage { Weight = 1m, LengthCm = 10m, WidthCm = 5m, HeightCm = 2m }, new ProductPackage { Weight = 3m }]);

        await ImportAsync("Handle,Variant SKU,Variant Grams,Variant Weight Unit\nbox,BOX,1500,g\n");

        var packages = (await VariantAsync("BOX")).PackageConfigurations;
        packages.Select(p => (p.Weight, p.LengthCm, p.WidthCm, p.HeightCm)).ShouldBe([(1.5m, 10m, 5m, 2m), (3m, null, null, null)]);
    }

    /// <summary>
    /// Shopify always writes this column in grams; its unit column only says how the shop shows the weight.
    /// </summary>
    [Theory]
    [InlineData("kg")]
    [InlineData("lb")]
    [InlineData("oz")]
    public async Task AShopifyWeight_IsReadInGrams_WhateverTheDisplayUnit(string displayUnit)
    {
        await SeedAsync("BOX", configure: p => p.PackageConfigurations = [new ProductPackage { Weight = 1m }]);

        await ImportAsync($"Handle,Title,Variant SKU,Variant Price,Variant Grams,Variant Weight Unit\nbox,,BOX,,5125,{displayUnit}\nnew,New,NEW,5.00,250,{displayUnit}\n");

        (await VariantAsync("BOX")).PackageConfigurations.ShouldHaveSingleItem().Weight.ShouldBe(5.125m);
        (await VariantAsync("NEW")).PackageConfigurations.ShouldHaveSingleItem().Weight.ShouldBe(0.25m);
    }

    [Theory]
    [InlineData("Weight", "kg")]
    [InlineData("Weight (kilograms)", "kg")]
    [InlineData("Variant Grams", "g")]
    [InlineData("Weight value (grams)", "g")]
    public void TheUnitColumnCounts_OnlyWhenTheWeightColumnDoesNotSayGrams(string header, string expected)
    {
        var rawRow = new DataSyncTableRow(1, new() { [header] = "2", ["Unit"] = "kg" });
        var row = new DataSyncMappedRow(rawRow, new Dictionary<string, string> { ["VariantGrams"] = header, ["VariantWeightUnit"] = "Unit" });

        ProductImportReader.WeightUnit(row).ShouldBe(expected);
    }

    /// <summary>
    /// A missing column never changes anything and a blank cell needs a confirmation, so the compare-at price stays even
    /// when it is not higher than the new price.
    /// </summary>
    [Theory]
    [InlineData("Handle,Variant SKU,Price / Euro\neuro,EURO,13\n", DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData("Handle,Variant SKU,Price / Euro\neuro,EURO,13\n", DataSyncUpdateMode.PatchNonEmpty)]
    [InlineData("Handle,Variant SKU,Price / Euro,Compare At Price / Euro\neuro,EURO,13,\n", DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData("Handle,Variant SKU,Price / Euro,Compare At Price / Euro\neuro,EURO,13,\n", DataSyncUpdateMode.PatchNonEmpty)]
    public async Task AMarketPriceAboveTheCompareAtPrice_KeepsTheCompareAtPrice_AndTheResultSaysSo(string csv, DataSyncUpdateMode mode)
    {
        var product = await SeedAsync("EURO");
        await using (var db = _fixture.CreateDbContext())
        {
            var list = new PriceList { Name = "Euro", Alias = "euro", CurrencyCode = "EUR", IsActive = true };
            db.PriceLists.Add(list);
            db.PriceListEntries.Add(new PriceListEntry { PriceListId = list.Id, ProductId = product.Id, CurrencyCode = "EUR", Price = 9m, CompareAtPrice = 12m });
            await db.SaveChangesAsync();
        }

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode);
        var run = await ImportAsync(csv, mode);

        preview.DryRunPreview!.Warnings.ShouldContain(w => w.Contains("compare-at", StringComparison.OrdinalIgnoreCase));
        await using var after = _fixture.CreateDbContext();
        var entry = await after.PriceListEntries.AsNoTracking().SingleAsync();
        (entry.Price, entry.CompareAtPrice).ShouldBe((13m, 12m));
        (await IssuesAsync(run.Id)).ShouldContain(i => i.Code == "market_compare_at_price_not_higher" && i.Severity == DataSyncIssueSeverity.Warning);
    }

    [Theory]
    [InlineData("", "", "Zero")]
    [InlineData("false", "", "Zero")]
    [InlineData("", "true", "Standard")] // a filled cell still counts
    public async Task ABlankTaxableCell_DoesNotChangeTheTaxGroup(string red, string blue, string expected)
    {
        foreach (var mode in new[] { DataSyncUpdateMode.PatchNonEmpty, DataSyncUpdateMode.CreateAndUpdate })
        {
            _fixture.ResetDatabase();
            var builder = _fixture.CreateDataBuilder();
            List<TaxGroup> groups = [builder.CreateTaxGroup("Zero", 0m), builder.CreateTaxGroup("Standard", 20m)];
            var root = builder.CreateProductRoot("Book", groups[0]);
            root.RootUrl = "book";
            List<ProductOptionValue> values = [new() { Id = Guid.NewGuid(), Name = "Red" }, new() { Id = Guid.NewGuid(), Name = "Blue" }];
            root.ProductOptions = [new ProductOption { Id = Guid.NewGuid(), Name = "Colour", IsVariant = true, ProductOptionValues = values }];
            foreach (var value in values)
            {
                var variant = builder.CreateProduct(value.Name!, root, 10m, isDefault: value == values[0]);
                (variant.Sku, variant.VariantOptionsKey) = (value.Name!.ToUpperInvariant(), value.Id.ToString());
            }

            await builder.SaveChangesAsync();

            await _runner.ImportAsync(DataSyncEntityType.Products,
                $"Handle,Option1 Name,Option1 Value,Variant SKU,Variant Taxable\nbook,Colour,Red,RED,{red}\nbook,Colour,Blue,BLUE,{blue}\n",
                o => (o.UpdateMode, o.DefaultTaxGroupId) = (mode, groups[1].Id));

            await using var db = _fixture.CreateDbContext();
            (await db.RootProducts.AsNoTracking().SingleAsync()).TaxGroupId.ShouldBe(groups.Single(g => g.Name == expected).Id, mode.ToString());
        }
    }

    /// <summary>
    /// One of the old variants was added after the confirmation, so none of them may go.
    /// </summary>
    [Fact]
    public async Task ANewOption_KeepsAllVariants_WhenOneOfThemWasNotConfirmed()
    {
        var old = await SeedAsync("OPT-S");
        var session = await _runner.PreviewAsync(DataSyncEntityType.Products,
            "Handle,Option1 Name,Option1 Value,Variant SKU,Variant Price\nopt-s,Size,S,OPT-S,11.00\nopt-s,Size,M,OPT-M,12.00\n");
        var service = _fixture.GetService<IDataSyncService>();
        var run = (await service.CommitSessionAsync(new CommitDataSyncSessionParameters
        {
            SessionId = session.Id,
            ClearBlankValues = true,
            ClearFingerprint = session.DryRunPreview!.ClearFingerprint
        })).ResultObject!;
        await using (var db = _fixture.CreateDbContext())
        {
            db.Products.Add(new Product { ProductRootId = old.ProductRootId, Name = "Added later", Sku = "LATER", Price = 1m, VariantOptionsKey = "later" });
            await db.SaveChangesAsync();
        }

        await service.TryProcessNextQueuedRunAsync();

        (await VariantAsync("OPT-S")).Id.ShouldBe(old.Id);
        (await VariantAsync("LATER")).Price.ShouldBe(1m);
        var message = (await service.GetRunAsync(run.Id))!.Summary!.VerificationMessage!;
        message.ShouldContain("not confirmed: 2 variant(s)");
        message.ShouldNotContain("as confirmed: ");
    }

    private Task<DataSyncRunDto> ImportAsync(string csv, DataSyncUpdateMode mode = DataSyncUpdateMode.CreateAndUpdate, bool clearBlankValues = false) =>
        _runner.ImportAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode, clearBlankValues: clearBlankValues);

    private Warehouse? _main;
    private TaxGroup? _taxGroup;

    private async Task<Product> SeedAsync(string sku, int reserved = 0, Action<Product>? configure = null)
    {
        var builder = _fixture.CreateDataBuilder();
        _main ??= builder.CreateWarehouse("Main");
        _taxGroup ??= builder.CreateTaxGroup();
        var root = builder.CreateProductRoot($"Widget {sku}", _taxGroup);
        root.RootUrl = sku.ToLowerInvariant();
        var product = builder.CreateProduct($"Widget {sku}", root, 10m);
        product.Sku = sku;
        configure?.Invoke(product);
        builder.AddWarehouseToProductRoot(root, _main);
        builder.CreateProductWarehouse(product, _main, stock: 5, reservedStock: reserved);
        await builder.SaveChangesAsync();
        return product;
    }

    private async Task<List<DataSyncIssue>> IssuesAsync(Guid runId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncIssues.AsNoTracking().Where(i => i.RunId == runId).ToListAsync();
    }

    private async Task<Product> VariantAsync(string sku)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Products.AsNoTracking().SingleAsync(p => p.Sku == sku);
    }

    private async Task<ProductWarehouse> StockAsync(Guid productId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductWarehouses.AsNoTracking().SingleAsync(p => p.ProductId == productId);
    }
}
