using Merchello.Core.DataSync.Models;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.ProductSync;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// What a file can hold must not harm the person who opens it, the other rows, or another shop.
/// </summary>
[Collection("Integration Tests")]
public class ImportFileContentTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly DataSyncTestRunner _runner;

    public ImportFileContentTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _runner = new DataSyncTestRunner(fixture);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ProductSyncProfile.ShopifyStrict)]
    [InlineData(ProductSyncProfile.MerchelloExtended)]
    public async Task FormulasInAProduct_AreEscaped_AndComeBackUnchanged(ProductSyncProfile? profile)
    {
        await new ProductImportSafetyTests(_fixture).SeedAwkwardCatalogAsync();
        await AddFormulasAsync();
        var productSync = new ProductSyncTestRunner(_fixture);

        var csv = profile is { } exported
            ? CsvTestEditor.WithoutRows(await productSync.ExportAsync(exported), "Handle", "")
            : await _runner.ExportAsync(DataSyncEntityType.Products);

        CsvTestEditor.Read(csv).Rows
            .SelectMany(r => r)
            .Where(c => c.Value.Length > 0 && "=+-@\t\r".Contains(c.Value[0]) && !decimal.TryParse(c.Value, out _))
            .Select(c => $"{c.Key}={c.Value}")
            .ShouldBeEmpty();

        var before = await DatabaseSnapshot.CaptureAsync(_fixture);
        if (profile is { } imported)
        {
            await productSync.ImportAsync(csv, imported);
        }
        else
        {
            await _runner.ImportAsync(DataSyncEntityType.Products, csv);
        }

        before.ShouldEqual(await DatabaseSnapshot.CaptureAsync(_fixture));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACellThatIsMuchTooLong_DoesNotStopTheOtherProducts(bool isDataSync)
    {
        const string header = "Handle,Title,Vendor,Type,Tags,Collection,Published,Option1 Name,Option1 Value,Variant SKU,Variant Price,Variant Barcode,SEO Title,SEO Description,HS Code\r\n";
        const int publishedColumn = 6;
        const int priceColumn = 10;
        const int longCells = 12;
        var builder = _fixture.CreateDataBuilder();
        builder.CreateTaxGroup("Standard", 20m);
        await builder.SaveChangesAsync();
        var csv = header;
        for (var i = 0; i < longCells; i++)
        {
            string[] cells = [$"h{i}", $"T{i}", "V", "Ty", "tag", "coll", "TRUE", "Colour", "Red", $"S{i}", "10", "123", "seo", "desc", "61"];
            if (i is not (publishedColumn or priceColumn))
            {
                cells[i] += new string('x', 5000);
            }

            csv += string.Join(',', cells) + "\r\n";
        }

        csv += "good,Good,V,Ty,tag,coll,TRUE,Title,Default Title,GOOD,10,123,seo,desc,61\r\n";

        for (var run = 0; run < 2; run++)
        {
            if (isDataSync)
            {
                await _runner.ImportAsync(DataSyncEntityType.Products, csv);
            }
            else
            {
                await new ProductSyncTestRunner(_fixture).ImportAsync(csv);
            }
        }

        await using var db = _fixture.CreateDbContext();
        (await db.Products.CountAsync(p => p.Sku == "GOOD")).ShouldBe(1);
        (await db.RootProducts.CountAsync()).ShouldBeLessThanOrEqualTo(longCells + 1);
    }

    /// <summary>
    /// The file has the numbers and IDs of the first shop, and somebody imports it in the second one.
    /// </summary>
    [Theory]
    [InlineData(DataSyncEntityType.Orders)]
    [InlineData(DataSyncEntityType.Customers)]
    [InlineData(DataSyncEntityType.Reviews)]
    public async Task AFileOfAnotherShop_NeverChangesThatShop(DataSyncEntityType type)
    {
        await SeedAsync(type);
        var first = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-a", StoreName = "A", IsActive = true, IsDefault = true, SortOrder = 0 };
        var second = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", StoreName = "B", IsActive = true, SortOrder = 1 };
        await MoveToStoreAsync(type, first, second);

        var storeContext = _fixture.GetService<IStoreContext>();
        string csv;
        using (storeContext.BeginScope(first.Id, first.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            csv = await _runner.ExportAsync(type);
        }

        var edited = csv.Replace("Plain note", "EDITED").Replace("TRACK-", "EDITED-").Replace("Published", "Hidden");
        edited.ShouldNotBe(csv);
        var before = await DatabaseSnapshot.CaptureAsync(_fixture);

        using (storeContext.BeginScope(second.Id, second.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            await _runner.ImportAsync(type, edited);
        }

        before.DifferencesTo(await DatabaseSnapshot.CaptureAsync(_fixture))
            .Where(c => !c.StartsWith("merchelloAuditTrail") && !c.Contains(": (no row) ->"))
            .ShouldBeEmpty();
    }

    private async Task SeedAsync(DataSyncEntityType type)
    {
        switch (type)
        {
            case DataSyncEntityType.Customers:
                await new CustomerImportSafetyTests(_fixture).SeedAsync();
                break;
            case DataSyncEntityType.Orders:
                await new OrderImportSafetyTests(_fixture).SeedAsync();
                break;
            default:
                await new ReviewImportSafetyTests(_fixture).SeedReviewsAsync();
                break;
        }
    }

    private async Task MoveToStoreAsync(DataSyncEntityType type, MerchelloStore store, MerchelloStore otherStore)
    {
        await using var db = _fixture.CreateDbContext();
        db.MerchelloStores.AddRange(store, otherStore);
        await db.SaveChangesAsync();
        if (type == DataSyncEntityType.Customers)
        {
            // A customer belongs to the shops where the customer ordered
            var customerIds = await db.Customers.Select(c => c.Id).ToListAsync();
            var builder = _fixture.CreateDataBuilder();
            var invoices = customerIds.Select((id, n) => (CustomerId: id, InvoiceId: builder.CreateInvoice($"other{n}@example.com", 10m, null).Id)).ToList();
            await builder.SaveChangesAsync();
            foreach (var (customerId, invoiceId) in invoices)
            {
                await db.Invoices.Where(i => i.Id == invoiceId).ExecuteUpdateAsync(s => s.SetProperty(i => i.CustomerId, customerId));
            }
        }

        await db.Invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.StoreId, store.Id));
        await db.ProductReviews.ExecuteUpdateAsync(s => s.SetProperty(r => r.StoreId, store.Id));
    }

    private async Task AddFormulasAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var roots = await db.RootProducts.Include(r => r.Products).ToListAsync();
        foreach (var (root, index) in roots.Select((r, i) => (r, i)))
        {
            root.RootName = $"=1+1 {index}";
            root.Vendor = "@SUM(A1)";
            root.PageTitle = "-cmd|x";
            root.MetaDescription = "+cmd|x";
            root.GoogleShoppingFeedCategory = "=cat";
            foreach (var option in root.ProductOptions)
            {
                option.Name = "=" + option.Name;
                foreach (var value in option.ProductOptionValues)
                {
                    value.Name = "+" + value.Name;
                }
            }

            root.ProductOptions = [.. root.ProductOptions];
            foreach (var product in root.Products)
            {
                product.Sku = string.IsNullOrEmpty(product.Sku) ? product.Sku : "=" + product.Sku;
                product.Gtin = string.IsNullOrEmpty(product.Gtin) ? product.Gtin : "@1";
                product.HsCode = "-12";
            }
        }

        (await db.ProductTypes.ToListAsync()).ForEach(t => t.Name = "=" + t.Name);
        (await db.ProductTags.ToListAsync()).ForEach(t => t.Name = "@" + t.Name);
        (await db.ProductCollections.ToListAsync()).ForEach(c => c.Name = "-" + c.Name);
        (await db.TaxGroups.ToListAsync()).ForEach(g => g.Name = "+" + g.Name);
        await db.SaveChangesAsync();
    }
}
