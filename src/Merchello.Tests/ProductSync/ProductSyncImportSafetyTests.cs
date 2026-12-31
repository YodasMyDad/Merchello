using Merchello.Core.Accounting.Models;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.Products.Models;
using Merchello.Tests.DataSync;
using Merchello.Tests.DataSync.Release2142;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ProductSync;

/// <summary>
/// The product sync has no step where a person confirms what is lost, so an import may only change what a cell says.
/// </summary>
[Collection("Integration Tests")]
public class ProductSyncImportSafetyTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ProductSyncTestRunner _runner;

    public ProductSyncImportSafetyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new ProductSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData(ProductSyncProfile.ShopifyStrict)]
    [InlineData(ProductSyncProfile.MerchelloExtended)]
    public async Task ExportThenImport_ChangesNothing(ProductSyncProfile profile)
    {
        var csv = await ExportAwkwardCatalogAsync(profile);
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var (run, issues) = await _runner.ImportAsync(csv, profile);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture), Describe(issues));
        issues.ShouldBeEmpty(Describe(issues));
        run.Status.ShouldBe(ProductSyncRunStatus.Completed);
        _runner.Downloads.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AColumnThatIsMissingOrBlank_ChangesNothing(bool isMissing)
    {
        var csv = await ExportAwkwardCatalogAsync(ProductSyncProfile.MerchelloExtended);
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        string[][] columns =
        [
            ["Title"], ["Body (HTML)"], ["Vendor"], ["Product Category"], ["Type"], ["Tags"], ["Published"],
            ["Option1 Name", "Option1 Value"], ["Option2 Name", "Option2 Value"], ["Option3 Name", "Option3 Value"],
            ["Variant SKU"], ["Variant Price"], ["Variant Compare At Price"], ["Variant Barcode"], ["Image Src"], ["Variant Image"],
            ["Variant Tax Code"], ["Cost per item"], ["Status"],
            ["Merchello:AddonOptionsJson"], ["Merchello:OptionTypeMapJson"], ["Merchello:RootExtendedDataJson"]
        ];

        foreach (var group in columns)
        {
            var edited = isMissing
                ? CsvTestEditor.WithoutColumns(csv, group)
                : group.Aggregate(csv, CsvTestEditor.Blank);
            var (_, issues) = await _runner.ImportAsync(edited, ProductSyncProfile.MerchelloExtended);
            before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture), $"{group[0]}: {Describe(issues)}");
        }
    }

    [Theory]
    [InlineData(ProductSyncProfile.ShopifyStrict)]
    [InlineData(ProductSyncProfile.MerchelloExtended)]
    public async Task AnEditedCell_ChangesOnlyThatValue(ProductSyncProfile profile)
    {
        var csv = await ExportAwkwardCatalogAsync(profile);
        csv = CsvTestEditor.Edit(csv, "Variant SKU", "HAT-1", "Variant Price", "13");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var (_, issues) = await _runner.ImportAsync(csv, profile);

        issues.ShouldBeEmpty(Describe(issues));
        var changes = before.DifferencesTo(await DatabaseSnapshot.CaptureAsync(_fixture));
        changes.Where(c => !c.StartsWith("merchelloAuditTrailEntries", StringComparison.Ordinal)).Select(c => c[(c.IndexOf("].", StringComparison.Ordinal) + 2)..c.IndexOf(':')])
            .Except(["DateUpdated"])
            .ShouldBe(["Price"], string.Join("\n", changes));
    }

    [Fact]
    public async Task AFileFromBeforeTheOptionsChangedPlaces_StillUpdatesTheSameVariants()
    {
        var (rootId, variantIds) = await SeedShirtAsync();
        var csv = await _runner.ExportAsync(ProductSyncProfile.ShopifyStrict);
        await using (var db = _fixture.CreateDbContext())
        {
            var root = await db.RootProducts.SingleAsync(r => r.Id == rootId);
            root.ProductOptions.Single(o => o.Name == "Colour").SortOrder = 1;
            root.ProductOptions.Single(o => o.Name == "Size").SortOrder = 0;
            db.Entry(root).Property(r => r.ProductOptions).IsModified = true;
            await db.SaveChangesAsync();
        }

        foreach (var file in new[] { csv, await _runner.ExportAsync(ProductSyncProfile.ShopifyStrict) })
        {
            CsvTestEditor.Cell(file, "Variant SKU", "RED-S", file == csv ? "Option1 Value" : "Option2 Value").ShouldBe("Red");
            var (_, issues) = await _runner.ImportAsync(CsvTestEditor.Edit(file, "Variant SKU", "RED-S", "Variant Price", file == csv ? "21" : "22"));
            issues.ShouldBeEmpty(Describe(issues));

            await using var db = _fixture.CreateDbContext();
            var variants = await db.Products.AsNoTracking().Where(p => p.ProductRootId == rootId).ToListAsync();
            variants.Select(v => v.Id).ShouldBe(variantIds, ignoreOrder: true);
            variants.Single(v => v.Sku == "RED-S").Price.ShouldBe(file == csv ? 21m : 22m);
            variants.Where(v => v.Sku != "RED-S").ShouldAllBe(v => v.Price == 10m);
        }
    }

    [Fact]
    public async Task ANewOptionValue_AddsItsVariant_AndLeavesTheOthersAlone()
    {
        var (rootId, variantIds) = await SeedShirtAsync();
        var csv = await _runner.ExportAsync(ProductSyncProfile.ShopifyStrict);
        csv += "shirt,,,,,,,TRUE,,Green,,S,,,GREEN-S,,,,,,30,40\r\n";

        var (_, issues) = await _runner.ImportAsync(csv);

        issues.ShouldBeEmpty(Describe(issues));
        await using var db = _fixture.CreateDbContext();
        var variants = await db.Products.AsNoTracking().Where(p => p.ProductRootId == rootId).ToListAsync();
        variantIds.ShouldBeSubsetOf(variants.Select(v => v.Id));
        var green = variants.Single(v => v.Sku == "GREEN-S");
        (green.Price, green.PreviousPrice, green.OnSale, green.AvailableForPurchase).ShouldBe((30m, (decimal?)40m, true, true));
        // Green in M is not in the file
        variants.Where(v => !variantIds.Contains(v.Id) && v.Id != green.Id).ShouldAllBe(v => !v.AvailableForPurchase);
        variants.Where(v => variantIds.Contains(v.Id)).ShouldAllBe(v => v.Price == 10m && v.AvailableForPurchase);
    }

    /// <summary>
    /// The new variant is in the shop before the import knows whether another product gives the SKU up.
    /// </summary>
    [Fact]
    public async Task ANewVariant_WithASkuThatNoProductGivesUp_HasThePriceOfTheFile_AndIsReported()
    {
        var (rootId, variantIds) = await SeedShirtAsync(builder => builder.CreateProduct("Other", builder.CreateProductRoot("Other"), 5m).Sku = "TAKEN");
        var csv = await _runner.ExportAsync(ProductSyncProfile.ShopifyStrict);
        csv += "shirt,,,,,,,TRUE,,Green,,S,,,TAKEN,,,,,,30,40\r\n";

        var (_, issues) = await _runner.ImportAsync(csv);

        issues.Select(i => i.Code).ShouldBe(["update_variant_failed"], Describe(issues));
        await using var db = _fixture.CreateDbContext();
        var added = await db.Products.AsNoTracking().Where(p => p.ProductRootId == rootId && !variantIds.Contains(p.Id)).ToListAsync();
        // Green in S and in M. M is not in the file.
        var green = added.Single(v => v.AvailableForPurchase);
        (green.Price, green.PreviousPrice, green.OnSale).ShouldBe((30m, (decimal?)40m, true));
        green.Sku.ShouldNotBe("TAKEN");
    }

    [Fact]
    public async Task AnOptionTheProductDoesNotHave_IsAnError_AndKeepsTheVariants()
    {
        await SeedShirtAsync();
        var csv = await _runner.ExportAsync(ProductSyncProfile.ShopifyStrict);
        csv = CsvTestEditor.Edit(csv, "Handle", "shirt", "Option3 Name", "Material");
        csv = CsvTestEditor.Edit(csv, "Handle", "shirt", "Option3 Value", "Wool");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var (run, issues) = await _runner.ImportAsync(csv);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        issues.ShouldContain(i => i.Code == "product_option_not_added" && i.Severity == ProductSyncIssueSeverity.Error);
        run.Status.ShouldBe(ProductSyncRunStatus.Failed);
    }

    [Theory]
    [InlineData("url", "ambiguous_handle_match")]
    [InlineData("type", "product_name_ambiguous")]
    [InlineData("tax", "product_name_ambiguous")]
    public async Task ARowThatFitsTwoRecords_IsAnError(string what, string code)
    {
        await SeedShirtAsync(builder =>
        {
            builder.CreateProductType("Hats", "hats-1");
            builder.CreateProductType("Hats", "hats-2");
            builder.CreateTaxGroup("Reduced", 5m);
            builder.CreateTaxGroup("Reduced", 7m);
            if (what == "url")
            {
                var twin = builder.CreateProductRoot("Twin");
                twin.RootUrl = "shirt";
                builder.CreateProduct("Twin", twin, 1m).Sku = "TWIN";
            }
        });
        var csv = "Handle,Title,Type,Variant Tax Code,Variant SKU,Variant Price\r\n" +
                  $"shirt,Changed,{(what == "type" ? "Hats" : "")},{(what == "tax" ? "Reduced" : "")},RED-S,99\r\n";
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var (run, issues) = await _runner.ImportAsync(csv);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
        issues.Single().Code.ShouldBe(code);
        run.Status.ShouldBe(ProductSyncRunStatus.Failed);
    }

    [Theory]
    [InlineData("shirt,First,RED-S\r\nother,Second,BLUE-S\r\n")]
    [InlineData("other,Second,BLUE-S\r\nshirt,First,RED-S\r\n")]
    public async Task TwoHandlesWithASkuOfOneProduct_OnlyTheOneThatIsItsUrlUpdatesIt(string rows)
    {
        var (rootId, _) = await SeedShirtAsync();

        var (_, issues) = await _runner.ImportAsync(
            $"Handle,Title,Variant SKU\r\n{rows}");

        issues.Single().Code.ShouldBe("duplicate_product_match");
        await using var db = _fixture.CreateDbContext();
        var root = await db.RootProducts.AsNoTracking().SingleAsync();
        (root.Id, root.RootName, root.RootUrl).ShouldBe((rootId, "First", "shirt"));
    }

    [Fact]
    public async Task AnUnknownTaxCode_KeepsTheTaxGroup()
    {
        var (rootId, _) = await SeedShirtAsync();
        await using var db = _fixture.CreateDbContext();
        var taxGroupId = (await db.RootProducts.AsNoTracking().SingleAsync(r => r.Id == rootId)).TaxGroupId;

        var (_, issues) = await _runner.ImportAsync("Handle,Variant Tax Code,Variant SKU\r\nshirt,P0000000,RED-S\r\n");

        issues.Single().Code.ShouldBe("tax_group_not_found");
        (await db.RootProducts.AsNoTracking().SingleAsync(r => r.Id == rootId)).TaxGroupId.ShouldBe(taxGroupId);
        (await db.TaxGroups.AsNoTracking().CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task PicturesOfAnEarlierImport_AreRecognised_AndNewOnesNeverReplaceThem()
    {
        var (old, manual) = (Guid.NewGuid(), Guid.NewGuid());
        _runner.MediaPaths[old] = "/media/abc/blue-shirt.jpg"; // earlier releases kept the name of the file
        var (rootId, _) = await SeedShirtAsync(configure: root => root.RootImages = [old.ToString(), manual.ToString()]);
        const string source = "https://93.184.216.34/files/";

        await _runner.ImportAsync($"Handle,Title,Variant SKU,Image Src,Image Position\r\nshirt,Shirt,RED-S,{source}Blue%20Shirt.jpg?v=1,1\r\n");
        _runner.Downloads.ShouldBeEmpty();
        await _runner.ImportAsync($"Handle,Title,Variant SKU,Image Src,Image Position\r\nshirt,Shirt,RED-S,{source}new.jpg,1\r\n");
        _runner.Downloads.ShouldBe([$"{source}new.jpg"]);

        await using var db = _fixture.CreateDbContext();
        (await db.RootProducts.AsNoTracking().SingleAsync(r => r.Id == rootId)).RootImages.ShouldBe([old.ToString(), manual.ToString()]);
    }

    [Fact]
    public async Task AnExtendedExport_MakesTheSameProductInAnotherShop()
    {
        var (rootId, _) = await SeedShirtAsync();
        ProductRoot original;
        await using (var db = _fixture.CreateDbContext())
        {
            original = await db.RootProducts.AsNoTracking().SingleAsync(r => r.Id == rootId);
        }

        var csv = await _runner.ExportAsync(ProductSyncProfile.MerchelloExtended);
        _fixture.ResetDatabase();
        var builder = _fixture.CreateDataBuilder();
        builder.CreateTaxGroup("Standard", 20m);
        await builder.SaveChangesAsync();
        var (_, issues) = await _runner.ImportAsync(csv, ProductSyncProfile.MerchelloExtended);

        issues.ShouldBeEmpty(Describe(issues));
        await using var other = _fixture.CreateDbContext();
        var copy = await other.RootProducts.AsNoTracking().Include(r => r.Products).SingleAsync();
        copy.ExtendedData["Custom"].ToString().ShouldBe("keep");
        copy.ProductOptions.Single(o => o.Name == "Colour").OptionTypeAlias.ShouldBe("swatch");
        copy.Products.Select(p => p.Sku).ShouldBe(["RED-S", "RED-M", "BLUE-S", "BLUE-M"], ignoreOrder: true);
        var (expected, engraving) = (original.ProductOptions.Single(o => !o.IsVariant), copy.ProductOptions.Single(o => !o.IsVariant));
        engraving.Name.ShouldBe(expected.Name);
        engraving.InputType.ShouldBe(expected.InputType);
        engraving.MaxLength.ShouldBe(expected.MaxLength);
        engraving.ValidationRegex.ShouldBe(expected.ValidationRegex);
        engraving.IsRequired.ShouldBe(expected.IsRequired);
        engraving.ProductOptionValues.Single().PriceAdjustment.ShouldBe(2.5m);
    }

    [Fact]
    public async Task ColumnNamesOfShopifysCurrentFile_AreRead()
    {
        const string csv =
            "Title,URL handle,Description,Vendor,Type,Published on online store,Status,SKU,Barcodes,Option1 name,Option1 value,Price,Compare-at price," +
            "Cost per item,Charge tax,Inventory tracker,Inventory quantity,Continue selling when out of stock,Weight value (grams),Weight unit for display," +
            "Requires shipping,Fulfillment service,Included / International,Price / International,Compare-at price / International,Product image URL\r\n" +
            "Mug,mug,<p>Blue</p>,Acme,Mugs,true,active,MUG,gtin:5012345678900; upc:012345678905,Title,Default Title,8,10,3,true,shopify,5,deny,250,kg,true,manual,true,9,11,\r\n";

        var (_, issues) = await _runner.ImportAsync(csv);

        issues.Where(i => i.Severity == ProductSyncIssueSeverity.Error).ShouldBeEmpty(Describe(issues));
        await using var db = _fixture.CreateDbContext();
        var mug = await db.Products.AsNoTracking().Include(p => p.ProductRoot).SingleAsync();
        (mug.Sku, mug.Gtin, mug.Price, mug.PreviousPrice, mug.CostOfGoods).ShouldBe(("MUG", "5012345678900", 8m, 10m, 3m));
        (mug.ProductRoot.RootUrl, mug.ProductRoot.Vendor).ShouldBe(("mug", "Acme"));
    }

    private const string ShopifyHeader =
        "Handle,Title,Body (HTML),Vendor,Type,Tags,Published,Option1 Name,Option1 Value,Option2 Name,Option2 Value,Variant SKU,Variant Price,Variant Compare At Price,Variant Barcode,Cost per item,Variant Tax Code\r\n";
    private const string Shirt =
        "shirt,Shirt,<p>Old</p>,Acme,Shirts,\"a, b\",TRUE,Colour,Red,Size,S,RED-S,10,,111,4,\r\n" +
        "shirt,,,,,,,,Red,,M,RED-M,10,,112,4,\r\n" +
        "shirt,,,,,,,,Blue,,S,BLUE-S,10,,113,4,\r\n" +
        "shirt,,,,,,,,Blue,,M,BLUE-M,10,,114,4,\r\n";
    private const string Mug = "mug,Mug,<p>Mug</p>,Acme,Mugs,x,TRUE,Title,Default Title,,,MUG,10,,211,4,\r\n";
    private const string MugOnSale = "mug,Mug,<p>Mug</p>,Acme,Mugs,x,TRUE,Title,Default Title,,,MUG,8,10,211,4,\r\n";

    /// <summary>
    /// A second file of a shop where something was removed. Earlier releases removed it here too, so this has to be told.
    /// </summary>
    [Theory]
    [InlineData("value removed", "3 variant(s)", "Shoppers can still buy")]
    [InlineData("option removed", "2 variant(s)", "Shoppers can still buy")]
    [InlineData("sale ended, low price kept", "Variant Compare At Price (1)", "Fill in 0")]
    [InlineData("sale ended, price between", "Variant Compare At Price (1)", "Fill in 0")]
    [InlineData("tag replaced", "Tags (1)", "never removes")]
    [InlineData("body emptied", "Body (HTML) (1)", "never removes")]
    public async Task WhatTheFileLeavesOut_IsKept_AndTold(string change, string count, string advice)
    {
        var (first, second) = change switch
        {
            "value removed" => (Shirt, string.Join("\r\n", Shirt.Split("\r\n").Take(1)) + "\r\n"),
            "option removed" => (Shirt,
                "shirt,Shirt,<p>Old</p>,Acme,Shirts,\"a, b\",TRUE,Colour,Red,,,RED-S,10,,111,4,\r\nshirt,,,,,,,,Blue,,,BLUE-S,10,,113,4,\r\n"),
            "sale ended, low price kept" => (MugOnSale, MugOnSale.Replace(",8,10,", ",8,,")),
            "sale ended, price between" => (MugOnSale, MugOnSale.Replace(",8,10,", ",9,,")),
            "tag replaced" => (Mug, Mug.Replace(",x,TRUE", ",y,TRUE")),
            _ => (Mug, Mug.Replace("<p>Mug</p>", ""))
        };
        await ImportShopifyAsync(first);

        var (run, issues) = await _runner.ImportAsync(ShopifyHeader + second);

        run.Status.ShouldBe(ProductSyncRunStatus.Completed);
        run.WarningCount.ShouldBeGreaterThan(0);
        var warning = issues.Where(i => i.Code == "values_kept").ShouldHaveSingleItem(Describe(issues));
        warning.Message.ShouldContain(count);
        warning.Message.ShouldContain(advice);
    }

    [Fact]
    public async Task ACompareAtPriceOfZero_EndsTheSale()
    {
        await ImportShopifyAsync(MugOnSale);

        var (_, issues) = await _runner.ImportAsync(ShopifyHeader + MugOnSale.Replace(",8,10,", ",9,0,"));

        await using var db = _fixture.CreateDbContext();
        var mug = await db.Products.AsNoTracking().SingleAsync();
        (mug.Price, mug.OnSale, mug.PreviousPrice).ShouldBe((9m, false, null), Describe(issues));
        issues.ShouldNotContain(i => i.Code == "values_kept");
    }

    [Theory]
    [InlineData(ProductSyncProfile.ShopifyStrict)]
    [InlineData(ProductSyncProfile.MerchelloExtended)]
    public async Task AProductWithoutAUrl_IsExportedWithItsName_AndFoundAgain(ProductSyncProfile profile)
    {
        var (rootId, _) = await SeedShirtAsync(configure: root => root.RootUrl = null);
        var csv = await _runner.ExportAsync(profile);
        CsvTestEditor.Cell(csv, "Variant SKU", "RED-S", "Handle").ShouldBe("Shirt");

        var (run, issues) = await _runner.ImportAsync(CsvTestEditor.Edit(csv, "Variant SKU", "RED-S", "Variant Price", "12"), profile);

        issues.ShouldBeEmpty(Describe(issues));
        run.Status.ShouldBe(ProductSyncRunStatus.Completed);
        await using var db = _fixture.CreateDbContext();
        var root = await db.RootProducts.AsNoTracking().Include(r => r.Products).SingleAsync();
        root.Id.ShouldBe(rootId);
        root.Products.Single(p => p.Sku == "RED-S").Price.ShouldBe(12m);
    }

    /// <summary>
    /// The file still has the old name as the handle, which must not become a URL the next time.
    /// </summary>
    [Fact]
    public async Task ANewNameForAProductWithoutAUrl_CountsOnce()
    {
        await SeedShirtAsync(configure: root => root.RootUrl = null);
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(ProductSyncProfile.ShopifyStrict), "Title", "Shirt", "Title", "Blouse");

        await ImportTwiceAsync(csv, ProductSyncProfile.ShopifyStrict);

        await using var db = _fixture.CreateDbContext();
        var root = await db.RootProducts.AsNoTracking().SingleAsync();
        (root.RootName, root.RootUrl).ShouldBe(("Blouse", null));
    }

    [Fact]
    public async Task ASkuThatMovesToAnEarlierProduct_IsMovedAtOnce()
    {
        Product? cap = null;
        await SeedShirtAsync(builder =>
        {
            var root = builder.CreateProductRoot("Cap");
            root.RootUrl = "cap";
            cap = builder.CreateProduct("Cap", root, 5m);
            cap.Sku = "CAP";
        });
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(ProductSyncProfile.ShopifyStrict));
        rows.Single(r => r["Variant SKU"] == "RED-S")["Variant SKU"] = "RED-XS";
        rows.Single(r => r["Variant SKU"] == "CAP")["Variant SKU"] = "RED-S";

        await ImportTwiceAsync(CsvTestEditor.Write(headers, [.. rows.OrderBy(r => r["Handle"] == "cap" ? 0 : 1)]), ProductSyncProfile.ShopifyStrict);

        await using var db = _fixture.CreateDbContext();
        (await db.Products.AsNoTracking().SingleAsync(p => p.Id == cap!.Id)).Sku.ShouldBe("RED-S");
        (await db.Products.AsNoTracking().CountAsync(p => p.Sku == "RED-XS")).ShouldBe(1);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public async Task SkusThatAllMoveUpOne_AreMovedAtOnce(int length)
    {
        await SeedItemsAsync(length);
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(ProductSyncProfile.ShopifyStrict));
        rows = [.. rows.OrderBy(r => r["Variant SKU"], StringComparer.Ordinal)];
        foreach (var i in Enumerable.Range(1, length))
        {
            rows[i - 1]["Variant SKU"] = $"S-{i + 1}";
        }

        await ImportTwiceAsync(CsvTestEditor.Write(headers, rows), ProductSyncProfile.ShopifyStrict);

        (await SkusByNameAsync()).ShouldBe(Enumerable.Range(1, length).Select(i => $"Item {i} S-{i + 1}"));
    }

    [Fact]
    public async Task ThreeProductsThatPassTheirSkusOnInARing_KeepThem_AndAreReported()
    {
        await SeedItemsAsync(3);
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(ProductSyncProfile.ShopifyStrict));
        foreach (var row in rows)
        {
            row["Variant SKU"] = row["Variant SKU"] switch { "S-1" => "S-2", "S-2" => "S-3", _ => "S-1" };
        }

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        var (_, issues) = await _runner.ImportAsync(CsvTestEditor.Write(headers, rows), ProductSyncProfile.ShopifyStrict);

        issues.Select(i => i.Code).ShouldBe(Enumerable.Repeat("update_variant_failed", 3));
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    /// <summary>
    /// "Another" is new. Its SKU is of "Item 1", which gets another one further on, also when that one has to wait itself.
    /// </summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    public async Task ANewProduct_WithASkuThatAnotherRowFrees_IsImportedAtOnce(int items, bool isNewFirst)
    {
        await SeedItemsAsync(items);
        var (headers, rows) = CsvTestEditor.Read(await _runner.ExportAsync(ProductSyncProfile.ShopifyStrict));
        rows = [.. rows.OrderBy(r => r["Variant SKU"], StringComparer.Ordinal)];
        var added = rows[0].ToDictionary(c => c.Key, c => c.Value);
        (added["Handle"], added["Title"], added["Variant Price"]) = ("another", "Another", "7.00");
        foreach (var i in Enumerable.Range(1, items))
        {
            rows[i - 1]["Variant SKU"] = $"S-{i + 1}";
        }

        await ImportTwiceAsync(CsvTestEditor.Write(headers, isNewFirst ? [added, .. rows] : [.. rows, added]), ProductSyncProfile.ShopifyStrict);

        (await SkusByNameAsync()).ShouldBe(["Another S-1", .. Enumerable.Range(1, items).Select(i => $"Item {i} S-{i + 1}")]);
    }

    private async Task SeedItemsAsync(int count)
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var type = builder.CreateProductType("Items", "items");
        foreach (var i in Enumerable.Range(1, count))
        {
            var root = builder.CreateProductRoot($"Item {i}", taxGroup, type);
            root.RootUrl = $"item-{i}";
            builder.CreateProduct($"Item {i}", root, 5m).Sku = $"S-{i}";
        }

        await builder.SaveChangesAsync();
    }

    private async Task<List<string>> SkusByNameAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Products.AsNoTracking().OrderBy(p => p.Name).Select(p => p.Name + " " + p.Sku).ToListAsync();
    }

    /// <summary>
    /// Release 2.14.2 wrote a guess for an option without a type. Guards that a second import does not take the guess over;
    /// it did not before either.
    /// </summary>
    [Fact]
    public async Task ANewProductFromAnOldFile_KeepsItsOptionTypesWhenTheFileIsImportedAgain()
    {
        await SeedShirtAsync(configure: root => root.ProductOptions.First().Name = "Finish");
        var csv = await Release2142ProductSync.ExportAsync(_fixture, extended: true, _ => null);
        _fixture.ResetDatabase();
        _fixture.CreateDataBuilder().CreateTaxGroup("Standard", 20m);
        await _fixture.DbContext.SaveChangesAsync();

        await ImportTwiceAsync(csv, ProductSyncProfile.MerchelloExtended, isComplete: false);
    }

    private async Task ImportTwiceAsync(string csv, ProductSyncProfile profile, bool isComplete = true)
    {
        var (_, issues) = await _runner.ImportAsync(csv, profile);
        if (isComplete)
        {
            issues.ShouldBeEmpty(Describe(issues));
        }

        var once = await DatabaseSnapshot.CaptureAsync(_fixture);
        await _runner.ImportAsync(csv, profile);
        once.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Fact]
    public async Task ProductsWithoutAUrlThatShareTheirName_AreLeftOutOfTheExport_AndReported()
    {
        await SeedShirtAsync(builder =>
        {
            foreach (var _ in Enumerable.Range(0, 2))
            {
                var twin = builder.CreateProductRoot("Twin");
                twin.RootUrl = null;
                builder.CreateProduct("Twin", twin, 5m);
            }
        });

        var csv = await _runner.ExportAsync(ProductSyncProfile.ShopifyStrict);

        csv.ShouldContain("RED-S");
        csv.ShouldNotContain("Twin");
        await using var db = _fixture.CreateDbContext();
        var issues = await db.ProductSyncIssues.AsNoTracking().Where(i => i.Code == "product_without_handle").ToListAsync();
        issues.Count.ShouldBe(2);
        issues[0].Message.ShouldBe("Product 'Twin' was not exported. It has no URL, and its name does not tell it apart from another product. Give it a URL and export again.");
        (await _runner.ImportAsync(csv)).Issues.ShouldBeEmpty();
    }

    [Fact]
    public async Task ANewProduct_DoesNotSellCombinationsThatHaveNoRow()
    {
        await ImportShopifyAsync(string.Join("\r\n", Shirt.Split("\r\n").Take(3)) + "\r\n");

        await using var db = _fixture.CreateDbContext();
        var variants = await db.Products.AsNoTracking().ToListAsync();
        variants.Count.ShouldBe(4);
        variants.Where(v => v.AvailableForPurchase && v.CanPurchase).Select(v => v.Sku).ShouldBe(["RED-S", "RED-M", "BLUE-S"], ignoreOrder: true);
    }

    /// <summary>
    /// The cost of a bundle that is sent as its parts follows from the parts. Another cell would be stored now and be
    /// overwritten at the next change, so the same file could give two results.
    /// </summary>
    [Fact]
    public async Task TheCostOfABundleThatFollowsItsParts_IsNotImported_AndTold()
    {
        await SeedShirtAsync(builder =>
        {
            var part = builder.CreateProduct("Part", builder.CreateProductRoot("Part"), 5m);
            part.Sku = "PART";
            part.CostOfGoods = 3m;
            var root = builder.CreateProductRoot("Set");
            root.RootUrl = "set";
            var set = builder.CreateProduct("Set", root, 20m);
            set.Sku = "SET";
            set.IsBundle = true;
            set.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
            set.CostOfGoods = 6m;
            set.BundleComponents = [new ProductBundleComponent { ComponentProduct = part, Quantity = 2 }];
        });
        var csv = CsvTestEditor.Edit(await _runner.ExportAsync(ProductSyncProfile.ShopifyStrict), "Variant SKU", "SET", "Cost per item", "9");

        for (var i = 0; i < 2; i++)
        {
            var (_, issues) = await _runner.ImportAsync(csv);

            issues.ShouldHaveSingleItem().Code.ShouldBe("bundle_cost_calculated");
            await using var db = _fixture.CreateDbContext();
            (await db.Products.AsNoTracking().SingleAsync(p => p.Sku == "SET")).CostOfGoods.ShouldBe(6m);
        }
    }

    private async Task ImportShopifyAsync(string rows)
    {
        _fixture.CreateDataBuilder().CreateTaxGroup("Standard", 20m);
        await _fixture.DbContext.SaveChangesAsync();
        var (run, issues) = await _runner.ImportAsync(ShopifyHeader + rows);
        run.ItemsFailed.ShouldBe(0, Describe(issues));
    }

    private async Task<string> ExportAwkwardCatalogAsync(ProductSyncProfile profile)
    {
        await new ProductImportSafetyTests(_fixture).SeedAwkwardCatalogAsync();
        return await _runner.ExportAsync(profile);
    }

    private async Task<(Guid RootId, List<Guid> VariantIds)> SeedShirtAsync(Action<TestDataBuilder>? seedMore = null, Action<ProductRoot>? configure = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Shirt", builder.CreateTaxGroup("Standard", 20m), builder.CreateProductType("Shirts", "shirts"));
        root.RootUrl = "shirt";
        root.ExtendedData["Custom"] = "keep";
        var (red, blue, small, medium) = (Value("Red", 0), Value("Blue", 1), Value("S", 0), Value("M", 1));
        root.ProductOptions =
        [
            new ProductOption { Id = Guid.NewGuid(), Name = "Colour", Alias = "colour", SortOrder = 0, IsVariant = true, OptionTypeAlias = "swatch", ProductOptionValues = [red, blue] },
            new ProductOption { Id = Guid.NewGuid(), Name = "Size", Alias = "size", SortOrder = 1, IsVariant = true, ProductOptionValues = [small, medium] },
            new ProductOption
            {
                Id = Guid.NewGuid(), Name = "Engraving", Alias = "engraving", SortOrder = 2, IsVariant = false, InputType = OptionInputType.Text, MaxLength = 20,
                ValidationRegex = "^[a-z]+$", IsRequired = true, ProductOptionValues = [new ProductOptionValue { Id = Guid.NewGuid(), Name = "Text", PriceAdjustment = 2.5m }]
            }
        ];
        configure?.Invoke(root);
        List<Guid> variantIds = [];
        foreach (var (sku, colour, size) in new[] { ("RED-S", red, small), ("RED-M", red, medium), ("BLUE-S", blue, small), ("BLUE-M", blue, medium) })
        {
            var variant = builder.CreateProduct($"Shirt {sku}", root, 10m, isDefault: sku == "RED-S");
            variant.Sku = sku;
            variant.VariantOptionsKey = $"{colour.Id},{size.Id}";
            variantIds.Add(variant.Id);
        }

        seedMore?.Invoke(builder);
        await builder.SaveChangesAsync();
        return (root.Id, variantIds);

        static ProductOptionValue Value(string name, int order) => new() { Id = Guid.NewGuid(), Name = name, SortOrder = order };
    }

    private static string Describe(IEnumerable<Merchello.Core.ProductSync.Dtos.ProductSyncIssueDto> issues) =>
        string.Join("; ", issues.Select(i => $"{i.Severity} {i.Code} row {i.RowNumber}: {i.Message}"));
}
