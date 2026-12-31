using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.Products.Models;
using Merchello.Tests.DataSync.Release2142;
using Merchello.Tests.ProductSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Imports the files that release 2.14.2 wrote, without an edit. Merchants still have these files.
/// </summary>
[Collection("Integration Tests")]
public class Release2142FileTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public Release2142FileTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(DataSyncEntityType.Orders, DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncEntityType.Orders, DataSyncUpdateMode.PatchNonEmpty)]
    [InlineData(DataSyncEntityType.Customers, DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncEntityType.Customers, DataSyncUpdateMode.PatchNonEmpty)]
    [InlineData(DataSyncEntityType.Reviews, DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncEntityType.Reviews, DataSyncUpdateMode.PatchNonEmpty)]
    [InlineData(DataSyncEntityType.Shipping, DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncEntityType.Shipping, DataSyncUpdateMode.PatchNonEmpty)]
    [InlineData(DataSyncEntityType.Inventory, DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncEntityType.Inventory, DataSyncUpdateMode.PatchNonEmpty)]
    public async Task AFileOfDataSync_Unedited_ChangesNothing(DataSyncEntityType type, DataSyncUpdateMode mode)
    {
        var csv = await SeedAndExportAsync(type);

        await ShouldChangeNothingAsync(type, csv, mode);
    }

    [Theory]
    [InlineData(false, false, DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(false, true, DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(false, false, DataSyncUpdateMode.PatchNonEmpty)]
    [InlineData(false, true, DataSyncUpdateMode.PatchNonEmpty)]
    [InlineData(true, false, DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(true, true, DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(true, false, DataSyncUpdateMode.PatchNonEmpty)]
    [InlineData(true, true, DataSyncUpdateMode.PatchNonEmpty)]
    public async Task AProductFile_ImportedWithDataSync_ChangesNothing(bool isOfProductSync, bool extended, DataSyncUpdateMode mode)
    {
        await SeedProductsAsync();
        // DataSync resolves pictures the same way when it reads the file
        var media = _fixture.GetService<IDataSyncMediaService>();
        var csv = await ExportProductsAsync(isOfProductSync, extended, image => media.ResolveMediaPublicUrl(image, null));

        await ShouldChangeNothingAsync(DataSyncEntityType.Products, csv, mode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AProductFile_ImportedWithProductSync_ChangesNothing(bool isOfProductSync, bool extended)
    {
        await SeedProductsAsync();
        var csv = await ExportProductsAsync(isOfProductSync, extended, image => $"{ProductSyncTestRunner.WebsiteUrl}/media/{Guid.Parse(image):N}/picture.png");
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        var runner = new ProductSyncTestRunner(_fixture);

        var (_, issues) = await runner.ImportAsync(csv, extended ? ProductSyncProfile.MerchelloExtended : ProductSyncProfile.ShopifyStrict);

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture), string.Join("; ", issues.Select(i => $"{i.Code}: {i.Message}")));
        runner.Downloads.ShouldBeEmpty();
    }

    /// <summary>
    /// The current files of one exporter in the importer of the other, which have the same columns.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACurrentProductSyncFile_ImportedWithDataSync_ChangesNothing(bool extended)
    {
        await SeedProductsAsync();
        // The two test runners resolve pictures differently
        await _fixture.DbContext.RootProducts.ExecuteUpdateAsync(s => s.SetProperty(r => r.RootImages, new List<string>()));
        await _fixture.DbContext.Products.ExecuteUpdateAsync(s => s.SetProperty(p => p.Images, new List<string>()));
        var csv = await new ProductSyncTestRunner(_fixture).ExportAsync(extended ? ProductSyncProfile.MerchelloExtended : ProductSyncProfile.ShopifyStrict);

        await ShouldChangeNothingAsync(DataSyncEntityType.Products, CsvTestEditor.WithoutRows(csv, "Handle", ""), DataSyncUpdateMode.CreateAndUpdate);
    }

    [Theory]
    [InlineData("active", "FALSE", ProductStatus.Active)] // edited, because the release wrote "draft" for a variant that cannot be bought
    [InlineData("archived", "TRUE", ProductStatus.Archived)]
    [InlineData("active", "TRUE", ProductStatus.Draft)] // the status of the variant, not of the product
    public async Task TheStatusInAnOldProductSyncFile_CountsOnlyWhenItWasEdited(string cell, string published, ProductStatus expected)
    {
        await SeedProductsAsync();
        var csv = await ExportProductsAsync(isOfProductSync: true, extended: false, _ => null);
        csv = CsvTestEditor.Edit(CsvTestEditor.Edit(csv, "Variant SKU", "'=DRAFT", "Status", cell), "Variant SKU", "'=DRAFT", "Published", published);

        var run = await new DataSyncTestRunner(_fixture).ImportAsync(DataSyncEntityType.Products, csv);

        await using var db = _fixture.CreateDbContext();
        (await db.RootProducts.SingleAsync(r => r.RootUrl == "draft")).Status.ShouldBe(expected);
        var told = await db.DataSyncIssues.CountAsync(i => i.RunId == run.Id && i.Code == "product_status_not_used" && i.Message.Contains("'draft'"));
        told.ShouldBe(expected == ProductStatus.Draft ? 1 : 0);
    }

    [Fact]
    public async Task AnAddOnOfAnOldProductSyncFile_InAnotherShop_IsToldToBeChecked()
    {
        await SeedProductsAsync();
        var csv = await ExportProductsAsync(isOfProductSync: true, extended: true, _ => null);
        _fixture.ResetDatabase();
        var builder = _fixture.CreateDataBuilder();
        builder.CreateTaxGroup("VAT 20%, standard", 20m);
        builder.CreateTaxGroup("Zero-rated food", 0m);
        await builder.SaveChangesAsync();

        var (_, issues) = await new ProductSyncTestRunner(_fixture).ImportAsync(csv, ProductSyncProfile.MerchelloExtended);

        issues.ShouldContain(i => i.Code == "product_addon_type_unknown" && i.Message.Contains("'Engraving'"));
        await using var db = _fixture.CreateDbContext();
        var options = (await db.RootProducts.AsNoTracking().ToListAsync()).SelectMany(r => r.ProductOptions).ToList();
        options.ShouldContain(o => o.Name == "Engraving" && !o.IsVariant);
        options.First(o => o.Name == "Option 0").OptionTypeAlias.ShouldBe("dropdown"); // not the "option-0" that the release guessed
    }

    private async Task ShouldChangeNothingAsync(DataSyncEntityType type, string csv, DataSyncUpdateMode mode)
    {
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        var runner = new DataSyncTestRunner(_fixture);

        var preview = await runner.PreviewAsync(type, csv, o => o.UpdateMode = mode);
        var run = await runner.RunAsync(preview);

        await using var db = _fixture.CreateDbContext();
        var issues = string.Join("; ", await db.DataSyncIssues.Where(i => i.RunId == run.Id).Select(i => i.Message).ToListAsync());
        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture), issues);
        preview.DryRunPreview!.WillCreateCount.ShouldBe(0, issues);
        DataSyncTestRunner.ValuesToClear(preview).ShouldBeEmpty();
    }

    private async Task<string> SeedAndExportAsync(DataSyncEntityType type)
    {
        switch (type)
        {
            case DataSyncEntityType.Orders:
                await new OrderImportSafetyTests(_fixture).SeedAsync();
                return await Release2142Orders.ExportAsync(_fixture);
            case DataSyncEntityType.Customers:
                await new CustomerImportSafetyTests(_fixture).SeedAsync();
                return await Release2142Customers.ExportAsync(_fixture);
            case DataSyncEntityType.Reviews:
                await new ReviewImportSafetyTests(_fixture).SeedReviewsAsync();
                return await Release2142Reviews.ExportAsync(_fixture);
            case DataSyncEntityType.Shipping:
                await new ShippingImportSafetyTests(_fixture).SeedAsync();
                return await Release2142Shipping.ExportAsync(_fixture, "USD");
            default:
                await new InventoryImportSafetyTests(_fixture).SeedAwkwardStockAsync();
                return await Release2142Inventory.ExportAsync(_fixture);
        }
    }

    /// <summary>
    /// The awkward catalog, and products whose status differs from what their variants can do.
    /// </summary>
    private async Task SeedProductsAsync()
    {
        await new ProductImportSafetyTests(_fixture).SeedAwkwardCatalogAsync();
        await using var db = _fixture.CreateDbContext();
        var roots = await db.RootProducts.Include(r => r.Products).ToListAsync();
        var full = roots.First(r => r.Products.Any(p => p.Sku == "FULL-RED-S"));
        full.Status = ProductStatus.Draft;
        var hat = roots.SelectMany(r => r.Products).First(p => p.Sku == "HAT-1");
        hat.AvailableForPurchase = false;
        await db.SaveChangesAsync();
    }

    private async Task<string> ExportProductsAsync(bool isOfProductSync, bool extended, Func<string, string?> resolveMediaUrl) => isOfProductSync
        // It wrote no handle for a product without a URL, and such a row was always an error
        ? CsvTestEditor.WithoutRows(await Release2142ProductSync.ExportAsync(_fixture, extended, resolveMediaUrl), "Handle", "")
        : await Release2142Products.ExportAsync(_fixture, extended, resolveMediaUrl);
}
