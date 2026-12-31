using System.Text.Json;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.UCP.Dtos.Catalog;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Dtos.Catalog;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Search;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Storefront;

/// <summary>
/// The product page, category pages, search, the search index, the feeds and the catalogue for agents call a product in stock exactly when
/// checkout sells it.
/// </summary>
[Collection("Integration Tests")]
public class AvailabilityAcrossTheShopTests : IClassFixture<ServiceTestFixture>
{
    private static readonly string[] SellableInAnyWarehouse = ["Digital", "In other warehouse", "In stock", "In stock in both", "Untracked"];
    private static readonly string[] SellableFromMain = ["Digital", "In stock", "In stock in both", "Untracked"];

    private readonly ServiceTestFixture _fixture;

    public AvailabilityAcrossTheShopTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The store may only use the main warehouse
    public async Task EveryPartOfTheShop_AgreesWithCheckout(bool isRestrictedStore)
    {
        var variants = await SeedAsync();
        var expected = isRestrictedStore ? SellableFromMain : SellableInAnyWarehouse;
        var store = isRestrictedStore ? await CreateStoreWithMainWarehouseOnlyAsync(variants) : null;
        using var active = store == null
            ? null
            : _fixture.GetService<IStoreContext>().BeginScope(store.Id, store.StoreKey, isDefaultStore: false, isMultiStoreActive: true);
        var problems = new List<string>();

        // Checkout. Digital products need no warehouse, so it never asks for one.
        var sellable = new List<string>();
        foreach (var variant in variants)
        {
            if (variant.ProductRoot.IsDigitalProduct || (await SelectWarehouseAsync(variant)).Success)
            {
                sellable.Add(variant.Name!);
            }
        }

        sellable.Order().ShouldBe(expected);

        // Product page
        var page = await CreateStorefront().GetProductsAvailabilityAsync(variants);
        ShouldAgree(variants.Where(v => page[v.Id].HasStock).Select(v => v.Name!), "product page");

        // Category pages: the filter in the database, the filter used with a price sort, and the label on each product
        foreach (var sort in new[] { "name-asc", "price-asc" })
        {
            ShouldAgree((await GetCategoryAsync(sort, inStockOnly: true)).Select(p => p.Name), $"category {sort}");
            ShouldAgree((await GetCategoryAsync(sort, inStockOnly: false)).Where(p => p.InStock).Select(p => p.Name), $"category {sort}");
        }

        // Search
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        using var lucene = new LuceneSearchProvider(ScopeProvider, multiStore);
        foreach (ISearchProvider provider in new ISearchProvider[] { new DatabaseSearchProvider(ScopeProvider, multiStore), lucene })
        {
            var found = await provider.SearchAsync(new SearchQuery { StoreId = store?.Id, PageSize = 50, InStockOnly = true });
            ShouldAgree(found.Hits.Select(h => h.Name), $"filter of {provider.GetType().Name}");
            var all = await provider.SearchAsync(new SearchQuery { StoreId = store?.Id, PageSize = 50 });
            all.Hits.Count().ShouldBe(variants.Count);
            ShouldAgree(all.Hits.Where(h => h.InStock).Select(h => h.Name), $"label of {provider.GetType().Name}");
        }

        // The catalogue for agents
        ShouldAgree(await GetAvailableToAgentsAsync(), "agent catalogue");

        if (!isRestrictedStore)
        {
            // The document in the index of the Merchello.Search package, and the feeds
            ShouldAgree(await GetIndexedAsInStockAsync(), "Merchello.Search index");
            ShouldAgree(
                variants
                    .Where(v => ProductFeedValueHelpers.ResolveAvailability(v, v.ProductRoot, "US", scopeToTargetCountry: true) == "in_stock")
                    .Select(v => v.Name!),
                "feeds");
        }

        problems.ShouldBeEmpty();

        void ShouldAgree(IEnumerable<string> inStock, string place)
        {
            var names = inStock.Order().ToList();
            if (!names.SequenceEqual(expected))
            {
                problems.Add($"{place}: {string.Join(", ", names)}");
            }
        }
    }

    [Fact]
    public async Task ProductDetail_ShowsTheStockThatCheckoutSells()
    {
        var variants = await SeedAsync();
        var catalog = _fixture.GetService<IStorefrontCatalogService>();
        var inStock = new List<string>();

        foreach (var variant in variants)
        {
            var detail = await catalog.GetProductAsync(variant.ProductRootId.ToString());
            if (detail!.Variants.Single().InStock)
            {
                inStock.Add(variant.Name!);
            }
        }

        inStock.Order().ShouldBe(SellableInAnyWarehouse);
    }

    [Fact]
    public async Task BundleOnlyLinkedToAWarehouseOfAnotherStore_IsOutOfStock()
    {
        var component = (await SeedAsync()).Single(v => v.Name == "In stock");
        var main = component.ProductWarehouses.Single().WarehouseId;
        await using (var db = _fixture.CreateDbContext())
        {
            // The bundle has a stock record in the warehouse of this store, but its product is linked to the other one.
            var other = await db.Warehouses.SingleAsync(w => w.Name == "Other");
            var bundle = await db.Products.Include(p => p.ProductRoot).SingleAsync(p => p.Name == "Without warehouse or record");
            db.ProductRootWarehouses.Add(new ProductRootWarehouse { ProductRootId = bundle.ProductRootId, WarehouseId = other.Id });
            db.ProductWarehouses.Add(new ProductWarehouse { ProductId = bundle.Id, WarehouseId = main, Stock = 5, TrackStock = true });
            await db.SaveChangesAsync();
            await new BundleTestCatalog(_fixture).SaveBundleAsync(bundle, (component, 1));
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var variant = (await _fixture.GetService<IProductService>().GetVariantsByIds(
            [await _fixture.DbContext.Products.Where(p => p.IsBundle).Select(p => p.Id).SingleAsync()])).Single();
        var store = await CreateStoreWithMainWarehouseOnlyAsync([component]);
        using var active = _fixture.GetService<IStoreContext>().BeginScope(store.Id, store.StoreKey, isDefaultStore: false, isMultiStoreActive: true);

        (await SelectWarehouseAsync(variant)).Success.ShouldBeFalse();
        (await CreateStorefront().GetProductsAvailabilityAsync([variant]))[variant.Id].HasStock.ShouldBeFalse();
        (await GetCategoryAsync("name-asc", inStockOnly: true)).Select(p => p.Name).Order().ShouldBe(SellableFromMain);
        (await GetCategoryAsync("name-asc", inStockOnly: false)).Where(p => p.InStock).Select(p => p.Name).Order().ShouldBe(SellableFromMain);
        (await GetAvailableToAgentsAsync()).Order().ShouldBe(SellableFromMain);
    }

    [Fact]
    public async Task CategoryPageAndSearch_UseTheSameNumberOfQueries_ForMoreProducts()
    {
        await SeedAsync();
        var few = await CountQueriesAsync();

        await SeedAsync();
        await SeedAsync();

        (await CountQueriesAsync()).ShouldBe(few);
    }

    private async Task<(int Category, int PriceSort, int Search)> CountQueriesAsync()
    {
        var counter = new QueryCountingInterceptor();
        var scopes = _fixture.CreateScopeProvider(counter);
        var catalog = ActivatorUtilities.CreateInstance<StorefrontCatalogService>(_fixture.GetService<IServiceProvider>(), scopes);
        await catalog.GetProductsAsync(new CatalogQueryParameters { Page = 1, PageSize = 50, InStockOnly = true, SortBy = "name-asc" });
        var category = counter.Count;
        counter.Reset();
        await catalog.GetProductsAsync(new CatalogQueryParameters { Page = 1, PageSize = 50, InStockOnly = true, SortBy = "price-asc" });
        var priceSort = counter.Count;
        counter.Reset();
        await new DatabaseSearchProvider(scopes).SearchAsync(new SearchQuery { PageSize = 50, InStockOnly = true });
        return (category, priceSort, counter.Count);
    }

    private IEFCoreScopeProvider<MerchelloDbContext> ScopeProvider => _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

    private async Task<List<CatalogProductSummaryDto>> GetCategoryAsync(string sort, bool inStockOnly) =>
        (await _fixture.GetService<IStorefrontCatalogService>().GetProductsAsync(
            new CatalogQueryParameters { Page = 1, PageSize = 50, InStockOnly = inStockOnly, SortBy = sort })).Items.ToList();

    private async Task<List<string>> GetAvailableToAgentsAsync()
    {
        var response = await _fixture.GetService<ICommerceProtocolAdapter>().SearchCatalogAsync(
            new UcpCatalogSearchRequestDto { Pagination = new UcpCatalogPaginationRequestDto { Limit = 50 } },
            new AgentIdentity
            {
                AgentId = "https://agent.example.com/profile",
                Protocol = ProtocolAliases.Ucp,
                ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
                Capabilities = [UcpCapabilityNames.CatalogSearch]
            });
        response.Success.ShouldBeTrue(response.Error?.Message);
        return JsonSerializer.SerializeToElement(response.Data).GetProperty("products").EnumerateArray()
            .Where(p => p.GetProperty("variants")[0].GetProperty("availability").GetProperty("available").GetBoolean())
            .Select(p => p.GetProperty("title").GetString()!)
            .ToList();
    }

    private async Task<List<string>> GetIndexedAsInStockAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var roots = await db.RootProducts.AsNoTracking()
            .Include(r => r.ProductRootWarehouses)
            .Include(r => r.Products).ThenInclude(p => p.ProductWarehouses)
            .AsSplitQuery()
            .ToListAsync();
        var builder = new MerchelloProductIndexDocumentBuilder();
        return roots
            .Where(r => builder.Build(r, null, new Dictionary<Guid, HashSet<Guid>>(), 0, null, 0, 0).Fields
                .Any(f => f.FieldName == MerchelloSearchFieldNames.InStockWarehouses &&
                          f.Value.Keywords!.Contains(MerchelloSearchConstants.InStockAnySentinel)))
            .Select(r => r.RootName!)
            .Order()
            .ToList();
    }

    private Task<WarehouseSelectionResult> SelectWarehouseAsync(Product variant) =>
        _fixture.GetService<IWarehouseService>().SelectWarehouseForProduct(new SelectWarehouseForProductParameters
        {
            Product = variant,
            ShippingAddress = new Address { CountryCode = "US" },
            Quantity = 1
        });

    private async Task<MerchelloStore> CreateStoreWithMainWarehouseOnlyAsync(List<Product> variants)
    {
        var stores = _fixture.GetService<IMerchelloMultiStoreService>();
        await stores.EnsureDefaultStoreExistsAsync();
        var store = (await stores.CreateStoreAsync(new CreateStoreParameters { StoreKey = "store-b", DisplayName = "Store B" })).ResultObject!;
        var main = variants.Single(v => v.Name == "In stock").ProductWarehouses.Single().WarehouseId;
        (await stores.SetStoreWarehousesAsync(store.Id, restrictWarehousesToAssigned: true, [main])).Success.ShouldBeTrue();
        return store;
    }

    private async Task<List<Product>> SeedAsync()
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var builder = _fixture.CreateDataBuilder();
        var main = CreateWarehouse("Main");
        var other = CreateWarehouse("Other");
        var tax = builder.CreateTaxGroup($"VAT {Guid.NewGuid():N}", 20m);
        var type = builder.CreateProductType("Type", Guid.NewGuid().ToString("N"));
        var ids = new List<Guid>();

        Create("In stock", [main], (main, 5));
        Create("In stock in both", [main, other], (main, 5), (other, 5));
        Create("In other warehouse", [main, other], (main, 0), (other, 5));
        Create("Sold out", [main], (main, 0));
        Create("Untracked", [main], (main, null));
        Create("Without record", [main]);
        Create("Second warehouse without record", [main, other], (main, 0));
        Create("Stock in a warehouse that is not linked", [main], (other, 5));
        Create("Without warehouse or record", []);
        Create("Digital", []).ProductRoot.IsDigitalProduct = true;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (await _fixture.GetService<IProductService>().GetVariantsByIds(ids)).ToList();

        Warehouse CreateWarehouse(string name)
        {
            var warehouse = builder.CreateWarehouse(name, "US");
            warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US" }]);
            return warehouse;
        }

        Product Create(string name, Warehouse[] linked, params (Warehouse Warehouse, int? Stock)[] records)
        {
            var root = builder.CreateProductRoot(name, tax, type);
            foreach (var warehouse in linked)
            {
                builder.AddWarehouseToProductRoot(root, warehouse);
            }

            var variant = builder.CreateProduct(name, root, 20m);
            foreach (var (warehouse, stock) in records)
            {
                builder.CreateProductWarehouse(variant, warehouse, stock ?? 0, trackStock: stock.HasValue);
            }

            ids.Add(variant.Id);
            return variant;
        }
    }

    private StorefrontContextService CreateStorefront() =>
        ActivatorUtilities.CreateInstance<StorefrontContextService>(_fixture.ServiceProvider, Mock.Of<ICountryCurrencyMappingService>());
}
