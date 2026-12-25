using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>What the products list of the Backoffice finds, and in which order.</summary>
public class ProductListQueryTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ProductListQueryTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private IProductService ProductService => _fixture.GetService<IProductService>();

    [Fact]
    public async Task StockFilterAndSkuSearch_AlsoFindAProductByAnotherVariantThanTheDefault()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main");
        var shirt = data.CreateProductRoot("Shirt");
        var small = data.CreateProduct("Small", shirt);
        var large = data.CreateProduct("Large", shirt, isDefault: false);
        large.Sku = "ONLY-LARGE";
        data.AddWarehouseToProductRoot(shirt, warehouse);
        data.CreateProductWarehouse(small, warehouse, stock: 100);
        data.CreateProductWarehouse(large, warehouse, stock: 0);
        var mug = data.CreateProduct("Mug", data.CreateProductRoot("Mug"));
        data.AddWarehouseToProductRoot(mug.ProductRoot, warehouse);
        data.CreateProductWarehouse(mug, warehouse, stock: 100);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await NamesAsync(p => p.StockStatusFilter = ProductStockStatusFilter.OutOfStock)).ShouldBe(["Shirt"]);
        (await NamesAsync(p => p.StockStatusFilter = ProductStockStatusFilter.InStock)).ShouldBe(["Mug", "Shirt"]);
        (await NamesAsync(p => p.Search = "only-large")).ShouldBe(["Shirt"]);
        (await NamesAsync(p =>
        {
            p.Search = "only-large";
            p.StockStatusFilter = ProductStockStatusFilter.InStock;
        })).ShouldBeEmpty("Large itself is sold out.");
    }

    [Fact]
    public async Task AvailabilityFilter_AlsoFindsAProductByAnotherVariantThanTheDefault()
    {
        var data = _fixture.CreateDataBuilder();
        var shirt = data.CreateProductRoot("Shirt");
        data.CreateProduct("Small", shirt);
        data.CreateProduct("Large", shirt, isDefault: false).AvailableForPurchase = false;
        data.CreateProduct("Mug", data.CreateProductRoot("Mug"));
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await NamesAsync(p => p.AvailabilityFilter = ProductAvailabilityFilter.Unavailable)).ShouldBe(["Shirt"]);
        (await NamesAsync(p => p.AvailabilityFilter = ProductAvailabilityFilter.Available)).ShouldBe(["Mug", "Shirt"]);
    }

    /// <summary>Checkout sells a product only from the warehouses it is linked to.</summary>
    [Theory]
    [InlineData(100, true, false)]
    [InlineData(2, true, false)]
    [InlineData(0, false, false)]
    [InlineData(0, true, true)]
    public async Task ProductWithoutALinkedWarehouse_IsOutOfStock_UnlessItIsDigital(int stock, bool trackStock, bool isDigital)
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Mug");
        root.IsDigitalProduct = isDigital;
        data.CreateProductWarehouse(data.CreateProduct("Mug", root), data.CreateWarehouse("Main"), stock: stock, trackStock: trackStock);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await NamesAsync(p => p.StockStatusFilter = ProductStockStatusFilter.InStock)).ShouldBe(isDigital ? ["Mug"] : []);
        (await NamesAsync(p => p.StockStatusFilter = ProductStockStatusFilter.LowStock)).ShouldBeEmpty();
        (await NamesAsync(p => p.StockStatusFilter = ProductStockStatusFilter.OutOfStock)).ShouldBe(isDigital ? [] : ["Mug"]);
        var shown = (await ProductService.GetProductRootWithDetails(root.Id))!;
        shown.Variants.Single().StockStatus.ShouldBe(isDigital ? StockStatus.Untracked : StockStatus.OutOfStock);
    }

    [Theory]
    [InlineData(ProductOrderBy.PriceAsc)]
    [InlineData(ProductOrderBy.PriceDesc)]
    [InlineData(ProductOrderBy.DateCreated)]
    [InlineData(ProductOrderBy.DateUpdated)]
    [InlineData(ProductOrderBy.ProductRoot)]
    [InlineData(ProductOrderBy.ProductRootDesc)]
    [InlineData(ProductOrderBy.WarehousePriority)]
    public async Task Pages_WithEqualValues_ListEveryProductOnce(ProductOrderBy orderBy)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main");
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        List<Product> products = [];
        for (var i = 0; i < 30; i++)
        {
            var root = data.CreateProductRoot("Same name");
            data.AddWarehouseToProductRoot(root, warehouse);
            var product = data.CreateProduct("Same name", root, price: 10m);
            product.Id = Guid.NewGuid();
            product.DateCreated = now;
            product.DateUpdated = now;
            products.Add(product);
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        List<Guid> ids = [];
        List<Guid> summaryIds = [];
        for (var page = 1; page <= 10; page++)
        {
            var parameters = new ProductQueryParameters { OrderBy = orderBy, CurrentPage = page, AmountPerPage = 3, WarehouseId = warehouse.Id };
            ids.AddRange((await ProductService.QueryProducts(parameters)).Items.Select(p => p.Id));
            summaryIds.AddRange((await ProductService.QueryProductsSummary(parameters)).Items.Select(p => p.Id));
        }

        // The database gives equal rows in any order it likes, so only a fixed order is safe.
        var inOrder = await InDatabaseOrderAsync(products);
        ids.ShouldBe(inOrder);
        summaryIds.ShouldBe(inOrder);
    }

    private async Task<List<Guid>> InDatabaseOrderAsync(List<Product> products)
    {
        await using var db = _fixture.CreateDbContext();
        var ids = products.Select(p => p.Id).ToList();
        return db.Products.Where(p => ids.Contains(p.Id)).OrderBy(p => p.Id).Select(p => p.Id).ToList();
    }

    private async Task<List<string>> NamesAsync(Action<ProductQueryParameters> filter)
    {
        var parameters = new ProductQueryParameters { OrderBy = ProductOrderBy.ProductRoot, LowStockThreshold = 5 };
        filter(parameters);
        return (await ProductService.QueryProductsSummary(parameters)).Items.Select(p => p.RootName).ToList();
    }
}
