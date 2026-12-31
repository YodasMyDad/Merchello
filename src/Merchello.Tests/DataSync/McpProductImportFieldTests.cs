using System.Text;
using System.Text.Json;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Tools.Stage;
using Merchello.Core.Products.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Products that an AI assistant sends as JSON: a field it did not send is not in the file, also when another product in
/// the same request has it. Null and "" are blanks.
/// </summary>
[Collection("Integration Tests")]
public class McpProductImportFieldTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public McpProductImportFieldTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData("""{"handle":"one","sku":"ONE-S","price":12}""")]
    [InlineData("""{"handle":"one","title":"Product one","variants":[{"sku":"ONE-S","price":12}]}""")]
    [InlineData("""{"handle":"one","variants":[{"sku":"ONE-S","option1Value":"S","optionNames":["Size"],"price":12}]}""")]
    public async Task APriceUpdate_ChangesThePriceAndNothingElse_AlsoWithConfirmation(string product)
    {
        await SeedAsync();
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        // The second product has every column that the first one leaves out
        var csv = Build($$"""[{{product}},{"handle":"two","title":"Product two","vendor":"Acme","description":"<p>Text</p>","seoTitle":"Seo","seoDescription":"Meta","barcode":"5012345678900","hsCode":"6109.10","cost":4,"tags":["soft"],"productType":"Shirts","published":true,"status":"active","sku":"TWO","stock":5,"grams":120}]""");
        DataSyncTestRunner.ValuesToClear(await _runner.PreviewAsync(DataSyncEntityType.Products, csv)).ShouldBe("");
        await _runner.ImportAsync(DataSyncEntityType.Products, csv, clearBlankValues: true);

        var changes = before.DifferencesTo(await DatabaseSnapshot.CaptureAsync(_fixture))
            .Where(d => !d.StartsWith("merchelloAuditTrailEntries", StringComparison.OrdinalIgnoreCase))
            .Select(d => d[(d.LastIndexOf("].", StringComparison.Ordinal) + 2)..])
            .Where(d => !d.StartsWith("DateUpdated", StringComparison.Ordinal))
            .ToList();
        changes.ShouldHaveSingleItem().ShouldStartWith("Price: ");
    }

    [Fact]
    public async Task ExplicitBlanks_AreOnlyClearedForTheProductThatHasThem_AndOnlyAfterConfirmation()
    {
        await SeedAsync();
        var csv = Build("""
            [{"handle":"one","variants":[{"sku":"ONE-S","barcode":null}],"vendor":null,"seoTitle":"","tags":[]},
             {"handle":"two","sku":"TWO","price":10}]
            """);

        var session = await _runner.PreviewAsync(DataSyncEntityType.Products, csv);
        DataSyncTestRunner.ValuesToClear(session).ShouldBe("SEO Title (1), Tags (1), Variant Barcode (1), Vendor (1)");

        await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        (await DescribeAsync("one")).ShouldBe("Acme, Seo, 1 tag, 5012345678900");

        await _runner.ImportAsync(DataSyncEntityType.Products, csv, clearBlankValues: true);
        (await DescribeAsync("one")).ShouldBe(", , 0 tag, ");
        (await DescribeAsync("two")).ShouldBe("Acme, Seo, 1 tag, 5012345678900");
    }

    [Fact]
    public async Task ACellThatIsFilledInLater_IsUsed()
    {
        await SeedAsync();
        var csv = Build("""[{"handle":"one","variants":[{"sku":"ONE-S","price":12}]},{"handle":"two","sku":"TWO","vendor":"Other"}]""");

        await _runner.ImportAsync(DataSyncEntityType.Products, CsvTestEditor.Edit(csv, "Handle", "one", "Vendor", "Fixed by hand"));

        (await DescribeAsync("one")).ShouldStartWith("Fixed by hand, Seo");
    }

    [Fact]
    public async Task ANewProduct_StillGetsTheDefaults()
    {
        await SeedAsync();

        var run = await _runner.ImportAsync(DataSyncEntityType.Products, Build("""[{"title":"Brand new","price":9.5,"stock":3},{"title":"Named","handle":"named","sku":"N-1"}]"""));
        await using (var issues = _fixture.CreateDbContext())
        {
            run.ItemsCreated.ShouldBe(2, string.Join("; ", await issues.DataSyncIssues.Where(i => i.RunId == run.Id).Select(i => i.Message).ToListAsync()));
        }

        await using var db = _fixture.CreateDbContext();
        var products = await db.Products.AsNoTracking().Include(p => p.ProductRoot).ThenInclude(r => r.ProductType).Include(p => p.ProductWarehouses)
            .Where(p => p.ProductRoot.RootUrl!.EndsWith("brand-new") || p.ProductRoot.RootUrl!.EndsWith("named")).OrderBy(p => p.ProductRoot.RootUrl).ToListAsync();
        products.Count.ShouldBe(2);
        products.ShouldAllBe(p => p.AvailableForPurchase && p.ProductRoot.Status == ProductStatus.Active && !p.ProductRoot.IsDigitalProduct && p.ProductRoot.ProductType.Name == "General");
        (products[0].Sku, products[0].Price, products[0].ProductWarehouses.Single().Stock).ShouldBe(("BRAND-NEW-01", 9.5m, 3));
        (products[1].Sku, products[1].Price).ShouldBe(("N-1", 0m));
    }

    [Fact]
    public async Task TheReply_SaysWhatWillBeCleared_AndDoesNotPromiseThatRevertRestoresIt()
    {
        await SeedAsync();
        var withClears = await ReplyAsync("""[{"handle":"one","vendor":null,"variants":[{"sku":"ONE-S","price":12}]}]""");
        withClears.GetProperty("valuesToClear").EnumerateArray().Select(v => $"{v.GetProperty("column")} {v.GetProperty("count")}").ShouldBe(["Vendor 1"]);
        var nextStep = withClears.GetProperty("nextStep").GetString()!;
        nextStep.ShouldContain("Vendor (1)");
        nextStep.ShouldContain("confirm");
        nextStep.ShouldContain("Revert cannot");

        var withoutClears = await ReplyAsync("""[{"handle":"one","variants":[{"sku":"ONE-S","price":12}]}]""");
        withoutClears.GetProperty("valuesToClear").GetArrayLength().ShouldBe(0);
        withoutClears.GetProperty("nextStep").GetString()!.ShouldNotContain("Revert is available");
    }

    private async Task<JsonElement> ReplyAsync(string products)
    {
        var session = await _runner.PreviewAsync(DataSyncEntityType.Products, Build(products));
        return JsonSerializer.SerializeToElement(
            StageProductImportMcpTool.BuildSessionSummaryResult(session, "https://shop.example").Data,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static string Build(string products)
    {
        using var json = JsonDocument.Parse(products);
        var (success, csv, _, error) = McpDataSyncCsvBuilder.BuildProductsCsv(json.RootElement);
        success.ShouldBeTrue(error);
        return Encoding.UTF8.GetString(csv);
    }

    private async Task<string> DescribeAsync(string handle)
    {
        await using var db = _fixture.CreateDbContext();
        var product = await db.Products.AsNoTracking().Include(p => p.ProductRoot).ThenInclude(r => r.ProductRootTags)
            .FirstAsync(p => p.ProductRoot.RootUrl == handle && p.Default);
        return $"{product.ProductRoot.Vendor}, {product.ProductRoot.PageTitle}, {product.ProductRoot.ProductRootTags.Count} tag, {product.Gtin}";
    }

    /// <summary>
    /// "one" has two sizes, "two" has one variant.
    /// </summary>
    private async Task SeedAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var main = builder.CreateWarehouse("Main");
        var taxGroup = builder.CreateTaxGroup();
        var type = builder.CreateProductType("Shirts", "shirts");
        List<ProductRoot> roots = [];
        foreach (var (handle, sizes) in new[] { ("one", new[] { "S", "M" }), ("two", []) })
        {
            var root = builder.CreateProductRoot($"Product {handle}", taxGroup, type);
            (root.RootUrl, root.Vendor, root.PageTitle, root.MetaDescription, root.Description) = (handle, "Acme", "Seo", "Meta", "<p>Text</p>");
            root.RootImages = [Guid.NewGuid().ToString()];
            var values = sizes.Select((s, i) => new ProductOptionValue { Id = Guid.NewGuid(), Name = s, SortOrder = i }).ToList();
            if (values.Count > 0)
            {
                root.ProductOptions = [new ProductOption { Id = Guid.NewGuid(), Name = "Size", Alias = "size", IsVariant = true, ProductOptionValues = values }];
            }

            builder.AddWarehouseToProductRoot(root, main, 1);
            for (var i = 0; i < Math.Max(1, sizes.Length); i++)
            {
                var product = builder.CreateProduct($"{handle} {i}", root, 10m, i == 0);
                product.Sku = sizes.Length == 0 ? handle.ToUpperInvariant() : $"{handle.ToUpperInvariant()}-{sizes[i]}";
                product.VariantOptionsKey = sizes.Length == 0 ? null : values[i].Id.ToString();
                (product.Gtin, product.HsCode, product.CostOfGoods) = ("5012345678900", "6109.10", 4m);
                product.PackageConfigurations = [new ProductPackage { Weight = 0.12m }];
                builder.CreateProductWarehouse(product, main, stock: 5, trackStock: i == 0);
            }

            roots.Add(root);
        }

        await builder.SaveChangesAsync();
        await using var db = _fixture.CreateDbContext();
        var tag = new ProductTag { Name = "soft", NormalizedName = "soft" };
        db.Set<ProductTag>().Add(tag);
        db.Set<ProductRootTag>().AddRange(roots.Select(r => new ProductRootTag { ProductRootId = r.Id, ProductTagId = tag.Id }));
        await db.SaveChangesAsync();
    }
}
