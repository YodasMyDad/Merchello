using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// A file that adds an option. The SKU of a row decides which combination an existing variant goes on as; every other row
/// is a new variant with its own figures.
/// </summary>
[Collection("Integration Tests")]
public class ProductImportNewOptionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public ProductImportNewOptionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    /// <summary>5 pieces exist, and the file says nothing about stock.</summary>
    [Theory]
    [InlineData("widget,Size,S,OLD,11.00\nwidget,Size,M,NEW,12.00\n", "S")]
    [InlineData("widget,Size,M,NEW,12.00\nwidget,Size,S,OLD,11.00\n", "S")]
    [InlineData("widget,Size,S,NEW,12.00\nwidget,Size,M,OLD,11.00\n", "M")]
    [InlineData("widget,Size,S,,11.00\nwidget,Size,M,NEW,12.00\n", "S")]
    public async Task ExistingVariant_GoesOnAsTheRowWithItsSku_AndNoStockIsCopied(string rows, string expectedName)
    {
        var old = await SeedAsync("OLD");

        await ImportAsync("Handle,Option1 Name,Option1 Value,Variant SKU,Variant Price\n" + rows);

        var variants = await VariantsAsync(old.ProductRootId);
        variants.Count.ShouldBe(2);
        var kept = variants.Single(v => v.Id == old.Id);
        (kept.Name, kept.Sku, kept.Price, kept.Gtin, kept.CostOfGoods, kept.AvailableForPurchase, Stock(kept))
            .ShouldBe((expectedName, "OLD", 11m, "4006381333931", 3m, true, 5));
        var added = variants.Single(v => v.Id != old.Id);
        (added.Sku, added.Price, added.AvailableForPurchase, Stock(added)).ShouldBe(("NEW", 12m, true, 0));
        added.Gtin.ShouldBeNullOrEmpty();
    }

    [Fact]
    public async Task EveryRow_GetsItsOwnStockFigure()
    {
        var old = await SeedAsync("OLD");

        await ImportAsync("Handle,Option1 Name,Option1 Value,Variant SKU,Variant Inventory Qty\nwidget,Size,M,NEW,7\nwidget,Size,S,OLD,4\n");

        (await VariantsAsync(old.ProductRootId)).Select(v => (v.Name, v.Sku, Stock(v))).ShouldBe([("M", "NEW", 7), ("S", "OLD", 4)]);
    }

    /// <summary>The SKU of one existing variant is on another value than the first.</summary>
    [Theory]
    [InlineData("Option1", "Option2")]
    [InlineData("Option2", "Option1")]
    public async Task SecondOption_SavesEveryRow_WhereverTheOldSkusAre(string size, string finish)
    {
        var old = await SeedWithSizesAsync();

        var run = await ImportAsync(
            $"Handle,{size} Name,{size} Value,{finish} Name,{finish} Value,Variant SKU,Variant Price\n" +
            "widget,Size,Small,Finish,Matt,MY-SMALL,11.00\n" +
            "widget,Size,Small,Finish,Gloss,SMALL-GLOSS,12.00\n" +
            "widget,Size,Large,Finish,Gloss,MY-LARGE,13.00\n" +
            "widget,Size,Large,Finish,Matt,LARGE-MATT,14.00\n");

        (await IssuesAsync(run)).ShouldBeEmpty();
        var after = await VariantsAsync(old[0].ProductRootId);
        after.Select(v => (v.Name, v.Sku, v.Price, v.AvailableForPurchase)).ShouldBe(
        [
            ("Large - Gloss", "MY-LARGE", 13m, true), ("Large - Matt", "LARGE-MATT", 14m, true),
            ("Small - Gloss", "SMALL-GLOSS", 12m, true), ("Small - Matt", "MY-SMALL", 11m, true)
        ]);
        foreach (var variant in old)
        {
            after.Single(v => v.Sku == variant.Sku).Id.ShouldBe(variant.Id);
        }
    }

    /// <summary>The rows can leave out the option that the product has: the variant says its value.</summary>
    [Fact]
    public async Task FileWithOnlyTheNewOption_TakesTheOtherValueFromTheVariant()
    {
        var old = await SeedWithSizesAsync();

        var run = await ImportAsync(
            "Handle,Option2 Name,Option2 Value,Variant SKU,Variant Price\nwidget,Finish,Matt,MY-SMALL,11.00\nwidget,Finish,Matt,MY-LARGE,13.00\n");

        (await IssuesAsync(run)).ShouldBeEmpty();
        (await VariantsAsync(old[0].ProductRootId)).Select(v => (v.Id, v.Name, v.Price)).ShouldBe(
            [(old[1].Id, "Large - Matt", 13m), (old[0].Id, "Small - Matt", 11m)]);
    }

    /// <summary>A row can ask for a SKU that the save has just generated for the variant of another row.</summary>
    [Fact]
    public async Task NewRow_CanHaveTheSkuThatWasGeneratedForAnotherRow()
    {
        var old = await SeedAsync("OLD");
        await using (var db = _fixture.CreateDbContext())
        {
            await db.RootProducts.Where(r => r.Id == old.ProductRootId).ExecuteUpdateAsync(s => s.SetProperty(r => r.RootUrl, "probe"));
        }

        var probe = await SeedAsync("PROBE");
        (await _fixture.GetService<IProductService>().SaveProductOptions(probe.ProductRootId, [Size("S", "M", "L")])).Success.ShouldBeTrue();
        var generated = (await VariantsAsync(probe.ProductRootId)).Single(v => v.Name == "L").Sku!;
        await using (var db = _fixture.CreateDbContext())
        {
            await db.Products.Where(p => p.ProductRootId == probe.ProductRootId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Sku, p => "X-" + p.Sku));
        }

        await ImportAsync($"Handle,Option1 Name,Option1 Value,Variant SKU,Variant Price\nprobe,Size,S,OLD,11.00\nprobe,Size,M,{generated},12.00\nprobe,Size,L,LAST,13.00\n");

        (await VariantsAsync(old.ProductRootId)).Select(v => (v.Name, v.Sku, v.Price)).ShouldBe([("L", "LAST", 13m), ("M", generated, 12m), ("S", "OLD", 11m)]);
    }

    /// <summary>A variant that no row names keeps its data and goes off sale, as with every variant a file leaves out.</summary>
    [Fact]
    public async Task VariantWithoutARow_IsKept_WhenACombinationIsLeft()
    {
        var old = await SeedWithSizesAsync();
        const string csv =
            "Handle,Option1 Name,Option1 Value,Option2 Name,Option2 Value,Variant SKU,Variant Price\n" +
            "widget,Size,Small,Finish,Matt,MY-SMALL,11.00\nwidget,Size,Small,Finish,Gloss,SMALL-GLOSS,12.00\nwidget,Size,Large,Finish,Matt,LARGE-MATT,14.00\n";

        await ImportAsync(csv);

        var after = await VariantsAsync(old[0].ProductRootId);
        var large = after.Single(v => v.Id == old[1].Id);
        (large.Name, large.Sku, large.AvailableForPurchase).ShouldBe(("Large - Gloss", "MY-LARGE", false));
        after.Where(v => v.AvailableForPurchase).Select(v => v.Sku).ShouldBe(["LARGE-MATT", "SMALL-GLOSS", "MY-SMALL"]);
    }

    /// <summary>Every combination has a row with another SKU, so there is no place for the old variant.</summary>
    [Fact]
    public async Task VariantWithoutAPlace_IsOnlyRemovedAfterConfirmation()
    {
        var old = await SeedAsync("OLD");
        const string csv = "Handle,Option1 Name,Option1 Value,Variant SKU,Variant Price\nwidget,Size,S,NEW-S,11.00\nwidget,Size,M,NEW-M,12.00\n";

        DataSyncTestRunner.Losses(await _runner.PreviewAsync(DataSyncEntityType.Products, csv)).ShouldBe("1 variant(s)");
        var unconfirmed = await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        (await IssuesAsync(unconfirmed)).ShouldContain(i =>
            i.Code == "product_option_not_added" && i.Message.Contains("remove 1 variant(s)") && i.Message.Contains("OLD") && i.Message.Contains("confirm"));
        (await VariantsAsync(old.ProductRootId)).ShouldContain(v => v.Id == old.Id);

        await using (var db = _fixture.CreateDbContext())
        {
            await db.Products.Where(p => p.Id == old.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Sku, "OLD"));
        }

        await ImportAsync(csv);
        (await VariantsAsync(old.ProductRootId)).Select(v => (v.Name, v.Sku, Stock(v))).ShouldBe([("M", "NEW-M", 0), ("S", "NEW-S", 0)]);
    }

    [Theory]
    [InlineData("OLD", true)]
    [InlineData("OTHER", false)]
    public async Task ReservedVariant_KeepsItsReservation_AndIsNeverRemoved(string sku, bool isAdded)
    {
        var old = await SeedAsync("OLD", reserved: 1);

        var run = await ImportAsync($"Handle,Option1 Name,Option1 Value,Variant SKU,Variant Price\nwidget,Size,S,{sku},11.00\n");

        (await IssuesAsync(run)).Any(i => i.Code == "product_option_not_added" && i.Message.Contains("reserved")).ShouldBe(!isAdded);
        var after = (await VariantsAsync(old.ProductRootId)).ShouldHaveSingleItem();
        (after.Id, after.Price, after.ProductWarehouses.Single().ReservedStock).ShouldBe((old.Id, 11m, 1));
        string.IsNullOrEmpty(after.VariantOptionsKey).ShouldBe(!isAdded);
    }

    private Task<DataSyncRunDto> ImportAsync(string csv) =>
        _runner.ImportAsync(DataSyncEntityType.Products, csv, clearBlankValues: true);

    private static int Stock(Product variant) => variant.ProductWarehouses.Sum(w => w.Stock);

    private static SaveProductOptionDto Size(params string[] values) => new()
    {
        Name = "Size",
        IsVariant = true,
        Values = values.Select((v, i) => new SaveOptionValueDto { Name = v, SortOrder = i }).ToList()
    };

    private async Task<Product> SeedAsync(string sku, int reserved = 0)
    {
        var builder = _fixture.CreateDataBuilder();
        var main = builder.CreateWarehouse("Main");
        var root = builder.CreateProductRoot("Widget");
        root.RootUrl = "widget";
        var product = builder.CreateProduct("Widget", root, 10m);
        (product.Sku, product.Gtin, product.CostOfGoods) = (sku, "4006381333931", 3m);
        builder.AddWarehouseToProductRoot(root, main);
        builder.CreateProductWarehouse(product, main, stock: 5, reservedStock: reserved);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return product;
    }

    /// <summary>Small (MY-SMALL, 5 pieces) and Large (MY-LARGE).</summary>
    private async Task<List<Product>> SeedWithSizesAsync()
    {
        var small = await SeedAsync("MY-SMALL");
        (await _fixture.GetService<IProductService>().SaveProductOptions(small.ProductRootId, [Size("Small", "Large")])).Success.ShouldBeTrue();
        await using (var db = _fixture.CreateDbContext())
        {
            await db.Products.Where(p => p.ProductRootId == small.ProductRootId && p.Name == "Large").ExecuteUpdateAsync(s => s.SetProperty(p => p.Sku, "MY-LARGE"));
        }

        return (await VariantsAsync(small.ProductRootId)).OrderByDescending(v => v.Name).ToList();
    }

    private async Task<List<DataSyncIssue>> IssuesAsync(DataSyncRunDto run)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.DataSyncIssues.AsNoTracking().Where(i => i.RunId == run.Id).ToListAsync();
    }

    private async Task<List<Product>> VariantsAsync(Guid rootId)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.Products.AsNoTracking().Include(p => p.ProductWarehouses).Where(p => p.ProductRootId == rootId).ToListAsync())
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
    }
}
