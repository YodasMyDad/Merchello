using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

[Collection("Integration Tests")]
public class CollectionShopCountTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Fact]
    public async Task ShopCount_LeavesOutWhatAShopperCannotSee()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var builder = fixture.CreateDataBuilder();
        var collection = builder.CreateProductCollection("Lamps");
        var tax = builder.CreateTaxGroup();
        void Add(string name, Action<ProductRoot, Product> change)
        {
            var root = builder.CreateProductRoot(name, tax);
            var product = builder.CreateProduct(name, root, 10m);
            root.Collections.Add(collection);
            change(root, product);
        }

        Add("Visible", (_, _) => { });
        Add("Draft", (root, _) => root.Status = ProductStatus.Draft);
        Add("Later", (root, _) => root.PublishAtUtc = DateTime.UtcNow.AddDays(1));
        Add("Over", (root, _) => root.UnpublishAtUtc = DateTime.UtcNow.AddDays(-1));
        Add("Not for sale", (_, product) => product.AvailableForPurchase = false);
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var collections = fixture.GetService<IProductCollectionService>();

        (await collections.GetProductCollectionsWithShopCountsAsync()).Single().ProductCount.ShouldBe(1);
        // The backoffice also counts what is not in the shop
        (await collections.GetProductCollectionsWithCounts()).Single().ProductCount.ShouldBe(5);
    }
}
