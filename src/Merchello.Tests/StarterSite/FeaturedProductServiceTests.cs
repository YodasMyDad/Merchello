using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Site.Home.Models;
using Merchello.Site.Home.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.StarterSite;

/// <summary>
/// The home page of the starter site may only feature products that a shopper can open and buy.
/// </summary>
[Collection("Integration Tests")]
public class FeaturedProductServiceTests
{
    private readonly ServiceTestFixture _fixture;

    public FeaturedProductServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Featured_LeavesOutProductsThatAreNotOnSale(bool soldBefore)
    {
        var data = _fixture.CreateDataBuilder();
        var taxGroup = data.CreateTaxGroup();
        var type = data.CreateProductType();
        List<Product> all = [];
        Product Add(string name, Action<Product> change)
        {
            var root = data.CreateProductRoot(name, taxGroup, type);
            var product = data.CreateProduct(name, root, 10m);
            change(product);
            all.Add(product);
            return product;
        }

        Add("Draft", p => p.ProductRoot.Status = ProductStatus.Draft);
        Add("Archived", p => p.ProductRoot.Status = ProductStatus.Archived);
        Add("Not yet", p => p.ProductRoot.PublishAtUtc = DateTime.UtcNow.AddDays(1));
        Add("No longer", p => p.ProductRoot.UnpublishAtUtc = DateTime.UtcNow.AddDays(-1));
        Add("Unavailable", p => p.AvailableForPurchase = false);
        Add("Cannot be bought", p => p.CanPurchase = false);
        var expected = Add("For sale", _ => { });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var featured = await GetAsync(soldBefore ? all : []);

        featured.Products.ShouldHaveSingleItem().Id.ShouldBe(expected.Id);
        featured.HasBestSellers.ShouldBe(soldBefore);
    }

    private async Task<FeaturedProducts> GetAsync(List<Product> bestSellers)
    {
        using var scope = _fixture.CreateScope();
        var reporting = new Mock<IReportingService>();
        reporting
            .Setup(r => r.GetBestSellersAsync(It.IsAny<int>(), null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(bestSellers);
        return await new FeaturedProductService(
            reporting.Object, scope.ServiceProvider.GetRequiredService<IProductService>()).GetAsync(8);
    }
}
