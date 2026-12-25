using Merchello.Core.Products.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Storefront;

[Collection("Integration Tests")]
public class StorefrontCatalogPaginationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public StorefrontCatalogPaginationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task GetProductsAsync_PushesPaginationAndSorting_IncludingSqlitePriceSortAndInStockFilter()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main Warehouse", "US");
        var apparel = data.CreateProductType("Apparel", "apparel");

        // Names intentionally mix casing to verify case-insensitive ordering; prices include 9 vs 25 vs 100
        // to verify numeric (not lexicographic SQLite text) price sorting & range filtering.
        var deltaRoot = data.CreateProductRoot("Delta Parka", productType: apparel);
        var deltaVar = data.CreateProduct("Delta Parka M", deltaRoot, price: 100m);
        data.CreateProductWarehouse(deltaVar, warehouse, stock: 5, trackStock: true);

        var alphaRoot = data.CreateProductRoot("alpha Beanie", productType: apparel);
        var alphaVar = data.CreateProduct("alpha Beanie OS", alphaRoot, price: 9m);
        data.CreateProductWarehouse(alphaVar, warehouse, stock: 10, trackStock: true);

        var charlieRoot = data.CreateProductRoot("Charlie Boots", productType: apparel);
        var charlieVar = data.CreateProduct("Charlie Boots 9", charlieRoot, price: 200m);
        data.CreateProductWarehouse(charlieVar, warehouse, stock: 0, trackStock: true); // Out of stock

        var bravoRoot = data.CreateProductRoot("bravo Gloves", productType: apparel);
        var bravoVar = data.CreateProduct("bravo Gloves L", bravoRoot, price: 25m);
        data.CreateProductWarehouse(bravoVar, warehouse, stock: 8, trackStock: true);
        foreach (var root in new[] { deltaRoot, alphaRoot, charlieRoot, bravoRoot })
        {
            data.AddWarehouseToProductRoot(root, warehouse);
        }

        var echoRoot = data.CreateProductRoot("Echo Ebook", productType: apparel);
        echoRoot.IsDigitalProduct = true;
        data.CreateProduct("Echo Ebook PDF", echoRoot, price: 50m);

        // Excluded roots: draft, future scheduled, and zero-variant root
        var draftRoot = data.CreateProductRoot("Draft Item", productType: apparel);
        draftRoot.Status = ProductStatus.Draft;
        data.CreateProduct("Draft Item V1", draftRoot, price: 15m);

        var futureRoot = data.CreateProductRoot("Future Item", productType: apparel);
        futureRoot.PublishAtUtc = DateTime.UtcNow.AddDays(2);
        data.CreateProduct("Future Item V1", futureRoot, price: 15m);

        data.CreateProductRoot("Empty Variantless Root", productType: apparel);

        await data.SaveChangesAsync();

        var catalogService = _fixture.GetService<IStorefrontCatalogService>();

        // 1. Default SQL name-asc pagination
        var namePage1 = await catalogService.GetProductsAsync(new CatalogQueryParameters
        {
            Page = 1,
            PageSize = 2,
            SortBy = "name-asc"
        });
        namePage1.TotalItems.ShouldBe(5);
        namePage1.Items.Select(x => x.Name).ShouldBe(["alpha Beanie", "bravo Gloves"]);

        var namePage2 = await catalogService.GetProductsAsync(new CatalogQueryParameters
        {
            Page = 2,
            PageSize = 2,
            SortBy = "name-asc"
        });
        namePage2.TotalItems.ShouldBe(5);
        namePage2.Items.Select(x => x.Name).ShouldBe(["Charlie Boots", "Delta Parka"]);

        var namePage3 = await catalogService.GetProductsAsync(new CatalogQueryParameters
        {
            Page = 3,
            PageSize = 2,
            SortBy = "name-asc"
        });
        namePage3.TotalItems.ShouldBe(5);
        namePage3.Items.Select(x => x.Name).ShouldBe(["Echo Ebook"]);

        // 2. SQL name-desc pagination
        var descPage1 = await catalogService.GetProductsAsync(new CatalogQueryParameters
        {
            Page = 1,
            PageSize = 2,
            SortBy = "name-desc"
        });
        descPage1.TotalItems.ShouldBe(5);
        descPage1.Items.Select(x => x.Name).ShouldBe(["Echo Ebook", "Delta Parka"]);

        // 3. SQLite-safe price-asc pagination (no ef_min/ef_max)
        var priceAscPage1 = await catalogService.GetProductsAsync(new CatalogQueryParameters
        {
            Page = 1,
            PageSize = 2,
            SortBy = "price-asc"
        });
        priceAscPage1.TotalItems.ShouldBe(5);
        priceAscPage1.Items.Select(x => x.MinPrice).ShouldBe([9m, 25m]);

        var priceAscPage2 = await catalogService.GetProductsAsync(new CatalogQueryParameters
        {
            Page = 2,
            PageSize = 2,
            SortBy = "price-asc"
        });
        priceAscPage2.Items.Select(x => x.MinPrice).ShouldBe([50m, 100m]);

        // 4. SQLite-safe price-desc pagination
        var priceDescPage1 = await catalogService.GetProductsAsync(new CatalogQueryParameters
        {
            Page = 1,
            PageSize = 2,
            SortBy = "price-desc"
        });
        priceDescPage1.Items.Select(x => x.MinPrice).ShouldBe([200m, 100m]);

        // 5. Price range filter (excludes 9, 25, 200; keeps 50 and 100)
        var ranged = await catalogService.GetProductsAsync(new CatalogQueryParameters
        {
            Page = 1,
            PageSize = 10,
            MinPrice = 30m,
            MaxPrice = 150m,
            SortBy = "price-asc"
        });
        ranged.TotalItems.ShouldBe(2);
        ranged.Items.Select(x => x.MinPrice).ShouldBe([50m, 100m]);

        // 6. SQL InStockOnly filter excludes out-of-stock Charlie Boots while keeping digital Echo Ebook
        var inStock = await catalogService.GetProductsAsync(new CatalogQueryParameters
        {
            Page = 1,
            PageSize = 10,
            InStockOnly = true,
            SortBy = "name-asc"
        });
        inStock.TotalItems.ShouldBe(4);
        inStock.Items.Select(x => x.Name).ShouldNotContain("Charlie Boots");
        inStock.Items.Select(x => x.Name).ShouldContain("Echo Ebook");
    }

    [Fact]
    public async Task GetCollectionsAndProductTypesAsync_ReturnExactPublishedCountsViaSqlQueries()
    {
        var data = _fixture.CreateDataBuilder();
        var shoesType = data.CreateProductType("Footwear", "footwear");
        var emptyType = data.CreateProductType("Accessories", "accessories");

        var summerColl = data.CreateProductCollection("Summer");
        var emptyColl = data.CreateProductCollection("Winter");

        var p1 = data.CreateProductRoot("Runner One", productType: shoesType);
        p1.Collections.Add(summerColl);
        data.CreateProduct("Runner One V1", p1, price: 80m);

        var p2 = data.CreateProductRoot("Runner Two", productType: shoesType);
        p2.Collections.Add(summerColl);
        data.CreateProduct("Runner Two V1", p2, price: 90m);

        var draft = data.CreateProductRoot("Runner Draft", productType: shoesType);
        draft.Status = ProductStatus.Draft;
        draft.Collections.Add(summerColl);
        data.CreateProduct("Runner Draft V1", draft, price: 70m);

        var expired = data.CreateProductRoot("Runner Expired", productType: shoesType);
        expired.UnpublishAtUtc = DateTime.UtcNow.AddMinutes(-10);
        expired.Collections.Add(summerColl);
        data.CreateProduct("Runner Expired V1", expired, price: 60m);

        await data.SaveChangesAsync();

        var catalogService = _fixture.GetService<IStorefrontCatalogService>();

        var collections = await catalogService.GetCollectionsAsync();
        collections.Single(c => c.Id == summerColl.Id).ProductCount.ShouldBe(2);
        collections.Single(c => c.Id == emptyColl.Id).ProductCount.ShouldBe(0);

        var types = await catalogService.GetProductTypesAsync();
        types.Single(t => t.Id == shoesType.Id).ProductCount.ShouldBe(2);
        types.Single(t => t.Id == emptyType.Id).ProductCount.ShouldBe(0);
    }

    [Fact]
    public async Task SearchAsync_PopulatesAccurateVariantCountOnEveryHit()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main Warehouse", "US");
        var apparel = data.CreateProductType("Apparel", "apparel");

        var teeRoot = data.CreateProductRoot("Classic Cotton Tee", productType: apparel);
        var teeS = data.CreateProduct("Classic Cotton Tee - S", teeRoot, price: 25m);
        var teeM = data.CreateProduct("Classic Cotton Tee - M", teeRoot, price: 25m);
        var teeL = data.CreateProduct("Classic Cotton Tee - L", teeRoot, price: 27m);
        data.CreateProductWarehouse(teeS, warehouse, stock: 5, trackStock: true);
        data.CreateProductWarehouse(teeM, warehouse, stock: 5, trackStock: true);
        data.CreateProductWarehouse(teeL, warehouse, stock: 5, trackStock: true);

        await data.SaveChangesAsync();

        var catalogService = _fixture.GetService<IStorefrontCatalogService>();
        var result = await catalogService.SearchAsync(new CatalogQueryParameters
        {
            Query = "Cotton Tee",
            Page = 1,
            PageSize = 10
        });

        result.Items.Count.ShouldBe(1);
        result.Items[0].Id.ShouldBe(teeRoot.Id);
        result.Items[0].VariantCount.ShouldBe(3);
    }
}
