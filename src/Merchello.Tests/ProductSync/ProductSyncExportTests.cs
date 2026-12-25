using Merchello.Core.ProductSync.Models;
using Merchello.Core.Products.Models;
using Merchello.Tests.DataSync;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.ProductSync;

[Collection("Integration Tests")]
public class ProductSyncExportTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ProductSyncExportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(ProductStatus.Active, true, "active", "TRUE")]
    [InlineData(ProductStatus.Active, false, "active", "FALSE")]
    [InlineData(ProductStatus.Draft, true, "draft", "FALSE")]
    [InlineData(ProductStatus.Archived, true, "archived", "FALSE")]
    public async Task StatusAndPublished_AreThoseOfTheProduct(ProductStatus status, bool isAvailable, string expectedStatus, string expectedPublished)
    {
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Mug");
        root.RootUrl = "mug";
        root.Status = status;
        var variant = builder.CreateProduct("Mug", root, 5m);
        variant.Sku = "MUG";
        variant.AvailableForPurchase = isAvailable;
        await builder.SaveChangesAsync();

        var csv = await new ProductSyncTestRunner(_fixture).ExportAsync(ProductSyncProfile.ShopifyStrict);

        CsvTestEditor.Cell(csv, "Variant SKU", "MUG", "Status").ShouldBe(expectedStatus);
        CsvTestEditor.Cell(csv, "Variant SKU", "MUG", "Published").ShouldBe(expectedPublished);
    }
}
