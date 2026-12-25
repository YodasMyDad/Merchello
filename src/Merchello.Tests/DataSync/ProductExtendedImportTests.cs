using System.Text.Json.Nodes;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Products.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// The "Merchello:" columns of the extended product file carry add-on options, option types and extended data.
/// </summary>
[Collection("Integration Tests")]
public class ProductExtendedImportTests : IClassFixture<ServiceTestFixture>
{
    private const string Addons = "Merchello:AddonOptionsJson";
    private const string OptionTypes = "Merchello:OptionTypeMapJson";
    private const string ExtendedData = "Merchello:RootExtendedDataJson";

    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public ProductExtendedImportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty)]
    public async Task ExportThenImport_ChangesNothing(DataSyncUpdateMode mode)
    {
        await new ProductImportSafetyTests(_fixture).SeedAwkwardCatalogAsync();
        var csv = await ExportAsync();
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        (await IssuesAsync(run.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AFileOfAnotherShop_MakesTheSameProduct()
    {
        await SeedShirtAsync();
        var csv = await ExportAsync();
        _fixture.ResetDatabase();
        csv = CsvTestEditor.WithoutColumns(csv, "Merchello Product ID", "Merchello Variant ID");

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        run.ItemsCreated.ShouldBe(1);
        var shirt = await LoadAsync();
        shirt.ExtendedData["Custom"].ToString().ShouldBe("keep");
        shirt.ProductOptions.Single(o => o.IsVariant).OptionTypeAlias.ShouldBe("swatch");
        var engraving = shirt.ProductOptions.Single(o => !o.IsVariant);
        (engraving.Name, engraving.InputType, engraving.MaxLength, engraving.ValidationRegex, engraving.IsRequired)
            .ShouldBe(("Engraving", OptionInputType.Text, 20, "^[a-z]+$", true));
        (engraving.ProductOptionValues.Single().Name, engraving.ProductOptionValues.Single().PriceAdjustment).ShouldBe(("Text", 2.5m));
        shirt.Products.Count.ShouldBe(2);
    }

    [Fact]
    public async Task EditedColumns_ChangeWhatTheySay_AndNothingIsRemoved()
    {
        await SeedShirtAsync();
        var before = await LoadAsync();
        var csv = await ExportAsync();
        var addons = JsonNode.Parse(CsvTestEditor.Cell(csv, "Variant SKU", "RED", Addons))!.AsArray();
        addons[0]!["maxLength"] = 30;
        addons.Add(JsonNode.Parse("""{"name":"Gift wrap","values":[{"name":"Paper","priceAdjustment":3}]}"""));
        csv = CsvTestEditor.Edit(csv, "Variant SKU", "RED", Addons, addons.ToJsonString());
        csv = CsvTestEditor.Edit(csv, "Variant SKU", "RED", OptionTypes, """{"Colour":"button"}""");
        csv = CsvTestEditor.Edit(csv, "Variant SKU", "RED", ExtendedData, """{"Added":"yes"}""");

        await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        var after = await LoadAsync();
        after.ExtendedData.ToDictionary(e => e.Key, e => e.Value.ToString()).ShouldBe(
            new Dictionary<string, string?> { ["Custom"] = "keep", ["Added"] = "yes" }, ignoreOrder: true);
        after.ProductOptions.Single(o => o.IsVariant).OptionTypeAlias.ShouldBe("button");
        after.ProductOptions.Single(o => o.Name == "Gift wrap").ProductOptionValues.Single().PriceAdjustment.ShouldBe(3m);
        var (old, engraving) = (before.ProductOptions.Single(o => !o.IsVariant), after.ProductOptions.Single(o => o.Name == "Engraving"));
        (engraving.Id, engraving.MaxLength, engraving.ValidationRegex, engraving.ProductOptionValues.Single().Id)
            .ShouldBe((old.Id, 30, old.ValidationRegex, old.ProductOptionValues.Single().Id));
        after.Products.Select(p => p.Id).ShouldBe(before.Products.Select(p => p.Id), ignoreOrder: true);
    }

    [Theory]
    [InlineData(Addons, "[]")]
    [InlineData(Addons, "")]
    [InlineData(Addons, """[{"name":"Engraving","maxLength":null,"validationRegex":""}]""")]
    [InlineData(OptionTypes, "{}")]
    [InlineData(ExtendedData, """{"Custom":null}""")]
    [InlineData(ExtendedData, "{}")]
    public async Task WhatTheFileLeavesOut_Stays(string column, string cell)
    {
        await SeedShirtAsync();
        var csv = CsvTestEditor.Edit(await ExportAsync(), "Variant SKU", "RED", column, cell);
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        await _runner.ImportAsync(DataSyncEntityType.Products, csv, clearBlankValues: true);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Theory]
    [InlineData(Addons)]
    [InlineData(OptionTypes)]
    [InlineData(ExtendedData)]
    public async Task ACellThatIsNotJson_IsAnError_AndChangesNothing(string column)
    {
        await SeedShirtAsync();
        var csv = CsvTestEditor.Edit(await ExportAsync(), "Variant SKU", "RED", column, "[{oops");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        (await IssuesAsync(run.Id)).ShouldContain(i => i.Code == "product_extended_column_unreadable" && i.Severity == DataSyncIssueSeverity.Error);
    }

    [Theory]
    [InlineData("Type")]
    [InlineData("Variant Tax Code")]
    [InlineData("Collection")]
    public async Task ANameThatTwoRecordsHave_IsAnError_ForNewAndExistingProducts(string column)
    {
        await SeedShirtAsync(builder =>
        {
            builder.CreateProductType("Twin", "twin-1");
            builder.CreateProductType("Twin", "twin-2");
            builder.CreateTaxGroup("Twin", 5m);
            builder.CreateTaxGroup("Twin", 7m);
            builder.CreateProductCollection("Twin");
            builder.CreateProductCollection("Twin");
        });
        var csv = $"Handle,Title,{column},Variant SKU,Variant Price\r\nshirt,Changed,Twin,RED,99\r\nnew,New,Twin,NEW,5\r\n";
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Products, csv);
        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        (await IssuesAsync(run.Id)).Count(i => i.Code == "product_name_ambiguous").ShouldBe(2);
        (run.ItemsCreated, run.ItemsUpdated, run.ItemsSkipped).ShouldBe((0, 0, 2));
        (preview.DryRunPreview!.WillCreateCount, preview.DryRunPreview.WillUpdateCount, preview.DryRunPreview.WillSkipCount).ShouldBe((0, 0, 2));
        preview.DryRunPreview.Warnings.ShouldContain(w => w.Contains("Twin"));
    }

    [Fact]
    public async Task AMarketPriceThatFitsTwoPriceLists_IsAnError_AndSavesNoPrice()
    {
        await SeedShirtAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            foreach (var alias in new[] { "euro-1", "euro-2" })
            {
                db.PriceLists.Add(new Merchello.Core.Markets.Models.PriceList { Name = "Euro", Alias = alias, CurrencyCode = "EUR", IsActive = true });
            }

            await db.SaveChangesAsync();
        }

        const string csv = "Handle,Title,Variant SKU,Variant Price,Price / Euro\r\nshirt,Shirt,RED,10,12\r\n";
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Products, csv);
        var run = await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        (await IssuesAsync(run.Id)).ShouldContain(i => i.Code == "market_price_list_ambiguous" && i.Severity == DataSyncIssueSeverity.Error);
        preview.DryRunPreview!.Warnings.ShouldContain(w => w.Contains("Euro"));
    }

    [Fact]
    public async Task ColumnNamesOfShopifysCurrentFile_AreRead()
    {
        const string csv =
            "Title,URL handle,Description,Vendor,Type,Tags,Category,Published on online store,Status,SKU,Barcodes,Option1 name,Option1 value,Price,Compare-at price," +
            "Cost per item,Charge tax,Inventory tracker,Inventory quantity,Continue selling when out of stock,Weight value (grams),Weight unit for display," +
            "Packed product length,Packed product width,Packed product height,Packed product dimension unit,Requires shipping,Fulfillment service,SEO title\r\n" +
            "Mug,mug,<p>Blue</p>,Acme,Mugs,\"a, b\",Kitchen,true,active,MUG,gtin:5012345678900; upc:012345678905,Title,Default Title,8,10," +
            "3,true,shopify,5,deny,250,kg,10,11,12,cm,true,manual,Blue mug\r\n";

        var preview = await _runner.PreviewAsync(DataSyncEntityType.Products, csv);
        preview.SourceAdapterAlias.ShouldBe(ShopifyCsvSourceAdapter.AdapterAlias);
        preview.ColumnMappings.Where(m => m.TargetField == null).Select(m => m.SourceHeader)
            .ShouldBe(["Continue selling when out of stock", "Fulfillment service"]);
        await _runner.ImportAsync(DataSyncEntityType.Products, csv);

        var mug = await LoadAsync();
        var variant = mug.Products.Single();
        (mug.RootName, mug.Vendor, mug.PageTitle).ShouldBe(("Mug", "Acme", "Blue mug"));
        mug.Collections.Single().Name.ShouldBe("Kitchen");
        (variant.Sku, variant.Gtin, variant.Price, variant.PreviousPrice, variant.CostOfGoods).ShouldBe(("MUG", "5012345678900", 8m, 10m, 3m));
        var package = variant.PackageConfigurations.Single();
        (package.Weight, package.LengthCm, package.WidthCm, package.HeightCm).ShouldBe((0.25m, 10m, 11m, 12m));
    }

    [Theory]
    [InlineData("gtin:111; upc:222", "222")] // the variant has one of them
    [InlineData("gtin:333;444", "333")]
    [InlineData("", "222")]
    public async Task ABarcodeList_ReplacesTheBarcodeOnlyWhenItIsNotListed(string cell, string expected)
    {
        await SeedShirtAsync();
        await using var db = _fixture.CreateDbContext();
        (await db.Products.SingleAsync(p => p.Sku == "RED")).Gtin = "222";
        await db.SaveChangesAsync();

        await _runner.ImportAsync(DataSyncEntityType.Products, $"Title,URL handle,SKU,Barcodes\r\nShirt,shirt,RED,{cell}\r\n", o => o.UpdateMode = DataSyncUpdateMode.PatchNonEmpty);

        (await db.Products.AsNoTracking().SingleAsync(p => p.Sku == "RED")).Gtin.ShouldBe(expected);
    }

    [Theory]
    [InlineData("Compare At Price / Euro")]
    [InlineData("Compare-at price / Euro")]
    public async Task BothNamesOfAMarketsCompareAtPrice_AreRead(string header)
    {
        await SeedShirtAsync();
        await using var db = _fixture.CreateDbContext();
        db.PriceLists.Add(new Merchello.Core.Markets.Models.PriceList { Name = "Euro", Alias = "euro", CurrencyCode = "EUR", IsActive = true });
        await db.SaveChangesAsync();

        await _runner.ImportAsync(DataSyncEntityType.Products, $"Handle,Title,Variant SKU,Variant Price,Price / Euro,{header}\r\nshirt,Shirt,RED,10,12,15\r\n",
            o => o.UpdateMode = DataSyncUpdateMode.PatchNonEmpty);

        var entry = await db.PriceListEntries.AsNoTracking().SingleAsync();
        (entry.Price, entry.CompareAtPrice).ShouldBe((12m, 15m));
    }

    private Task<string> ExportAsync() => _runner.ExportAsync(DataSyncEntityType.Products, MerchelloExtendedCsvSourceAdapter.AdapterAlias);

    private async Task SeedShirtAsync(Action<TestDataBuilder>? seedMore = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Shirt", builder.CreateTaxGroup("Standard", 20m), builder.CreateProductType("Shirts", "shirts"));
        root.RootUrl = "shirt";
        root.ExtendedData["Custom"] = "keep";
        ProductOptionValue[] colours = [new() { Id = Guid.NewGuid(), Name = "Red" }, new() { Id = Guid.NewGuid(), Name = "Blue", SortOrder = 1 }];
        root.ProductOptions =
        [
            new ProductOption { Id = Guid.NewGuid(), Name = "Colour", Alias = "colour", IsVariant = true, OptionTypeAlias = "swatch", ProductOptionValues = [.. colours] },
            new ProductOption
            {
                Id = Guid.NewGuid(), Name = "Engraving", Alias = "engraving", SortOrder = 1, IsVariant = false, InputType = OptionInputType.Text, MaxLength = 20,
                ValidationRegex = "^[a-z]+$", IsRequired = true, ProductOptionValues = [new ProductOptionValue { Id = Guid.NewGuid(), Name = "Text", PriceAdjustment = 2.5m }]
            }
        ];
        foreach (var colour in colours)
        {
            var variant = builder.CreateProduct($"Shirt {colour.Name}", root, 10m, isDefault: colour == colours[0]);
            variant.Sku = colour.Name!.ToUpperInvariant();
            variant.VariantOptionsKey = colour.Id.ToString();
        }

        seedMore?.Invoke(builder);
        await builder.SaveChangesAsync();
    }

    private async Task<ProductRoot> LoadAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.RootProducts.AsNoTracking().Include(r => r.Products).Include(r => r.Collections).SingleAsync();
    }

    private async Task<List<DataSyncIssue>> IssuesAsync(Guid runId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncIssues.AsNoTracking().Where(i => i.RunId == runId).ToListAsync();
    }
}
