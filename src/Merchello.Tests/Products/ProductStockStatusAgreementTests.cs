using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// The products list filter, the product page and checkout give the same answer about what is in stock.
/// </summary>
[Collection("Integration Tests")]
public class ProductStockStatusAgreementTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ProductStockStatusAgreementTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
    }

    private IProductService ProductService => _fixture.GetService<IProductService>();

    [Fact]
    public async Task StockFilter_ListsEachProductUnderTheStatusItsPageShows()
    {
        var expected = await SeedStockShapesAsync(_fixture.CreateDataBuilder(), _fixture.DbContext);
        _fixture.DbContext.ChangeTracker.Clear();

        await AssertFilterMatchesPageAsync(ProductService, expected);
    }

    [Fact]
    public async Task PageStatus_MatchesWhatCheckoutCanSell()
    {
        var expected = await SeedStockShapesAsync(_fixture.CreateDataBuilder(), _fixture.DbContext);
        _fixture.DbContext.ChangeTracker.Clear();

        foreach (var (rootId, (shape, _)) in expected)
        {
            var root = (await ProductService.GetProductRootWithDetails(rootId))!;
            if (root.IsDigitalProduct)
            {
                continue; // checkout chooses no warehouse for these
            }

            var shown = root.Variants.Single();
            var canSell = await CanSupplyAsync(shown.Id);
            (shown.StockStatus != StockStatus.OutOfStock).ShouldBe(canSell, shape);
            shown.CanBeDefault.ShouldBe(canSell, shape);
        }
    }

    [Fact]
    public async Task ExplodedBundleWithoutItsOwnStockRecord_CanBeMadeAndStaysTheDefault()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        var root = builder.CreateProductRoot("Kit");
        builder.AddWarehouseToProductRoot(root, warehouse);
        var single = builder.CreateProduct("Single", root, 5m);
        builder.CreateProductWarehouse(single, warehouse, stock: 10, trackStock: true);
        var kit = builder.CreateProduct("Kit", root, 10m);
        kit.IsBundle = true;
        kit.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        kit.Default = false;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var shown = (await ProductService.GetProductRootWithDetails(root.Id))!.Variants.Single(v => v.Id == kit.Id);
        shown.CanBeDefault.ShouldBeTrue();
        shown.WarehouseStock.Single().StockStatus.ShouldBe(StockStatus.Untracked);

        (await ProductService.SetDefaultVariant(kit.Id)).Success.ShouldBeTrue();
        await ProductService.EnsureDefaultVariantIsAvailableAsync(root.Id);

        await using var db = _fixture.CreateDbContext();
        (await db.Products.SingleAsync(p => p.ProductRootId == root.Id && p.Default)).Id.ShouldBe(kit.Id);
    }

    [Fact]
    public async Task VariantThatCheckoutCannotSell_DoesNotStayTheDefault()
    {
        // Neither variant has a warehouse yet, so there is nothing better to choose.
        var builder = _fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("Mug");
        var small = builder.CreateProduct("Small", root, 5m);
        var kit = builder.CreateProduct("Kit", root, 10m, isDefault: false);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        await ProductService.EnsureDefaultVariantIsAvailableAsync(root.Id);
        (await GetDefaultAsync(root.Id)).ShouldBe(small.Id);
        (await ProductService.GetProductRootWithDetails(root.Id))!.Variants.ShouldAllBe(v => !v.CanBeDefault);

        await using (var db = _fixture.CreateDbContext())
        {
            // A bundle sells from the stock of its components.
            await db.Products.Where(p => p.Id == kit.Id).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.IsBundle, true)
                .SetProperty(p => p.BundleFulfilmentMode, BundleFulfilmentMode.ExplodeComponents));
        }

        await ProductService.EnsureDefaultVariantIsAvailableAsync(root.Id);

        (await GetDefaultAsync(root.Id)).ShouldBe(kit.Id);
    }

    private async Task<Guid> GetDefaultAsync(Guid rootId)
    {
        await using var db = _fixture.CreateDbContext();
        return (await db.Products.SingleAsync(p => p.ProductRootId == rootId && p.Default)).Id;
    }

    /// <summary>
    /// One product per stock situation, with the status that the page must show. The low stock threshold is 5.
    /// </summary>
    internal static async Task<Dictionary<Guid, (string Shape, StockStatus Status)>> SeedStockShapesAsync(
        TestDataBuilder builder,
        MerchelloDbContext db)
    {
        var a = builder.CreateWarehouse("Main", "GB");
        var b = builder.CreateWarehouse("Main", "GB");
        var expected = new Dictionary<Guid, (string, StockStatus)>();

        (ProductRoot Root, Product Variant) Add(string shape, StockStatus status, params Warehouse[] assigned)
        {
            var root = builder.CreateProductRoot(shape);
            var variant = builder.CreateProduct(shape, root, 10m);
            for (var i = 0; i < assigned.Length; i++)
            {
                builder.AddWarehouseToProductRoot(root, assigned[i], i + 1);
            }

            expected[root.Id] = (shape, status);
            return (root, variant);
        }

        void Stock(Product variant, Warehouse warehouse, int stock, int reserved = 0, bool trackStock = true) =>
            builder.CreateProductWarehouse(variant, warehouse, stock: stock, reservedStock: reserved, trackStock: trackStock);

        Stock(Add("in stock", StockStatus.InStock, a).Variant, a, 20);
        Stock(Add("low", StockStatus.LowStock, a).Variant, a, 5);
        Stock(Add("sold out", StockStatus.OutOfStock, a).Variant, a, 0);
        Stock(Add("all reserved", StockStatus.OutOfStock, a).Variant, a, 3, reserved: 4);
        Stock(Add("untracked", StockStatus.Untracked, a).Variant, a, 0, trackStock: false);
        Add("no stock record", StockStatus.OutOfStock, a);
        Add("no warehouse", StockStatus.OutOfStock);
        Stock(Add("stock, but no linked warehouse", StockStatus.OutOfStock).Variant, a, 20);
        Stock(Add("untracked, but no linked warehouse", StockStatus.OutOfStock).Variant, a, 0, trackStock: false);

        var mixed = Add("sold out and untracked", StockStatus.Untracked, a, b).Variant;
        Stock(mixed, a, 0);
        Stock(mixed, b, 0, trackStock: false);
        Stock(Add("in stock and no record", StockStatus.InStock, a, b).Variant, a, 20);
        var lowAndPlenty = Add("low and in stock", StockStatus.LowStock, a, b).Variant;
        Stock(lowAndPlenty, a, 3);
        Stock(lowAndPlenty, b, 100);
        Stock(Add("stock only at an unassigned warehouse", StockStatus.OutOfStock, a).Variant, b, 20);
        Stock(Add("untracked only at an unassigned warehouse", StockStatus.OutOfStock, a).Variant, b, 0, trackStock: false);

        var digital = Add("digital", StockStatus.Untracked, a);
        digital.Root.IsDigitalProduct = true;
        Stock(digital.Variant, a, 0);

        var part = Add("part", StockStatus.InStock, a).Variant;
        Stock(part, a, 50);
        Product Bundle(string shape, StockStatus status, BundleFulfilmentMode mode)
        {
            var bundle = Add(shape, status, a).Variant;
            bundle.IsBundle = true;
            bundle.BundleFulfilmentMode = mode;
            return bundle;
        }

        List<Product> bundles =
        [
            Bundle("exploded bundle", StockStatus.Untracked, BundleFulfilmentMode.ExplodeComponents),
            Bundle("exploded bundle with an empty record", StockStatus.Untracked, BundleFulfilmentMode.ExplodeComponents),
            Bundle("pre-packed bundle", StockStatus.OutOfStock, BundleFulfilmentMode.PrePacked)
        ];
        Stock(bundles[1], a, 0);
        await builder.SaveChangesAsync();

        db.ProductBundleComponents.AddRange(bundles.Select(bundle =>
            new ProductBundleComponent { BundleProductId = bundle.Id, ComponentProductId = part.Id, Quantity = 1 }));
        await db.SaveChangesAsync();
        return expected;
    }

    internal static async Task AssertFilterMatchesPageAsync(
        IProductService productService,
        Dictionary<Guid, (string Shape, StockStatus Status)> expected)
    {
        foreach (var (rootId, (shape, status)) in expected)
        {
            (await productService.GetProductRootWithDetails(rootId))!.Variants.Single().StockStatus.ShouldBe(status, shape);
        }

        foreach (var (filter, statuses) in new (ProductStockStatusFilter, StockStatus[])[]
        {
            (ProductStockStatusFilter.InStock, [StockStatus.InStock, StockStatus.Untracked]),
            (ProductStockStatusFilter.LowStock, [StockStatus.LowStock]),
            (ProductStockStatusFilter.OutOfStock, [StockStatus.OutOfStock])
        })
        {
            var shapes = expected.Values.Where(e => statuses.Contains(e.Status)).Select(e => e.Shape).Order().ToList();
            (await ReadAllPagesAsync(async page =>
            {
                var result = await productService.QueryProductsSummary(Query(filter, page));
                return (result.Items.Select(i => i.RootName), result.TotalItems);
            })).ShouldBe(shapes, $"{filter} in the products list");
            (await ReadAllPagesAsync(async page =>
            {
                var result = await productService.QueryProducts(Query(filter, page));
                return (result.Items.Select(i => i.ProductRoot.RootName!), result.TotalItems);
            })).ShouldBe(shapes, $"{filter} in a product query");
        }
    }

    private static ProductQueryParameters Query(ProductStockStatusFilter filter, int page) => new()
    {
        StockStatusFilter = filter,
        CurrentPage = page,
        AmountPerPage = 2,
        OrderBy = ProductOrderBy.ProductRoot
    };

    private static async Task<List<string>> ReadAllPagesAsync(Func<int, Task<(IEnumerable<string> Names, int Total)>> readPage)
    {
        List<string> names = [];
        for (var page = 1; ; page++)
        {
            var (pageNames, total) = await readPage(page);
            names.AddRange(pageNames);
            if (page * 2 >= total)
            {
                names.Count.ShouldBe(total, "the pages add up to the total");
                return [.. names.Order()];
            }
        }
    }

    private async Task<bool> CanSupplyAsync(Guid variantId)
    {
        await using var db = _fixture.CreateDbContext();
        var product = await db.Products.AsNoTracking()
            .Include(p => p.ProductWarehouses).ThenInclude(w => w.Warehouse)
            .Include(p => p.ProductRoot).ThenInclude(r => r.ProductRootWarehouses).ThenInclude(w => w.Warehouse)
            .SingleAsync(p => p.Id == variantId);
        return (await _fixture.GetService<IWarehouseService>().SelectWarehouseForProduct(new SelectWarehouseForProductParameters
        {
            Product = product,
            ShippingAddress = new Address { CountryCode = "GB" },
            Quantity = 1
        })).Warehouse != null;
    }
}
