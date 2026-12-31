using Merchello.Core.ProductSync.Models;
using Merchello.Core.ProductSync.Services;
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

    [Theory]
    [InlineData("/media/abc123/picture.png", "https://shop.example.com", "https://shop.example.com/media/abc123/picture.png")]
    [InlineData("/media/abc123/picture.png", "https://shop.example.com/eu", "https://shop.example.com/media/abc123/picture.png")]
    [InlineData("/images/banner.png", "https://shop.example.com/eu", "https://shop.example.com/eu/images/banner.png")]
    [InlineData("https://cdn.example.com/picture.png", "https://shop.example.com", "https://cdn.example.com/picture.png")]
    public void BuildAbsoluteUrl_ResolvesRootRelativePathsAgainstWebsiteUrl(string input, string websiteUrl, string expected)
    {
        ProductSyncService.BuildAbsoluteUrl(input, websiteUrl).ShouldBe(expected);
    }
}
