using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Search.Handlers;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Search.Providers.Models;
using Merchello.Core.Search.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Testing.Host;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Search;

[Collection("Integration Tests")]
public class AuditBatchB12SearchAndProductScopingTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB12SearchAndProductScopingTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task S01_01_SearchProviderLease_DefersDisposalUntilActiveOperationsComplete_AndSurvivesConcurrentRefresh()
    {
        using var host = new InMemoryMerchelloTestHost();
        var rootId = Guid.NewGuid();
        await host.SeedAsync(db =>
        {
            var taxGroup = new TaxGroup { Id = Guid.NewGuid(), Name = "Standard", TaxPercentage = 20m };
            var productType = new ProductType { Id = Guid.NewGuid(), Name = "Apparel", Alias = "apparel" };
            db.TaxGroups.Add(taxGroup);
            db.ProductTypes.Add(productType);

            db.RootProducts.Add(new ProductRoot
            {
                Id = rootId,
                RootName = "Alpine Shell Jacket",
                TaxGroupId = taxGroup.Id,
                ProductTypeId = productType.Id,
                Status = ProductStatus.Active
            });
            db.Products.Add(new Product
            {
                Id = Guid.NewGuid(),
                ProductRootId = rootId,
                Name = "Alpine Shell Jacket Standard",
                Sku = "ALP-001",
                Price = 189m,
                Default = true,
                AvailableForPurchase = true,
                CanPurchase = true
            });
            return Task.CompletedTask;
        });

        var services = new ServiceCollection();
        services.AddSingleton(host.ScopeProvider);
        using var serviceProvider = services.BuildServiceProvider();

        var scopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>();
        var extensionManager = new ExtensionManager(scopeFactory);
        var cacheMock = new Mock<ICacheService>();

        using var manager = new SearchProviderManager(
            extensionManager,
            scopeFactory,
            host.ScopeProvider,
            NullLogger<SearchProviderManager>.Instance,
            cacheService: cacheMock.Object);

        (await manager.SetActiveProviderAsync(LuceneSearchProvider.ProviderKey)).ShouldBeTrue();

        // 1. Holding a lease MUST keep the leased LuceneSearchProvider alive across RefreshCache()
        LuceneSearchProvider leasedProvider;
        using (var lease = await manager.AcquireActiveProviderLeaseAsync())
        {
            leasedProvider = lease.Provider.ShouldBeOfType<LuceneSearchProvider>();
            leasedProvider.IsDisposed.ShouldBeFalse();

            // Refresh replaces the snapshot; refcount > 0 MUST defer disposal
            manager.RefreshCache();
            leasedProvider.IsDisposed.ShouldBeFalse();

            // In-flight search using the leased provider MUST still succeed without ObjectDisposedException
            var inFlightResult = await leasedProvider.SearchAsync(new SearchQuery { Query = "Alpine" });
            inFlightResult.TotalCount.ShouldBe(1);
        }

        // Once the lease is released, the superseded provider MUST be disposed
        leasedProvider.IsDisposed.ShouldBeTrue();

        // 2. Concurrent ProductSearchService calls racing against RefreshCache / SetActiveProviderAsync / SaveProviderSettingsAsync
        var productSearchService = new ProductSearchService(manager, cacheMock.Object);
        var searchTasks = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 15; i++)
            {
                var res = await productSearchService.SearchAsync(new SearchQuery { Query = "Alpine" });
                res.TotalCount.ShouldBe(1);
                await productSearchService.IndexProductAsync(rootId);
            }
        }));

        var churnTask = Task.Run(async () =>
        {
            for (var i = 0; i < 12; i++)
            {
                manager.RefreshCache();
                if (i % 3 == 0)
                {
                    await manager.SaveProviderSettingsAsync(
                        LuceneSearchProvider.ProviderKey,
                        new Dictionary<string, string?> { ["run"] = i.ToString() });
                }

                await Task.Delay(2);
            }
        });

        await Task.WhenAll(searchTasks.Append(churnTask));
    }

    [Fact]
    public async Task S02_07_ProductServiceAndController_EnforceStoreCatalogRestrictionOnByIdReadsAndMutations()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var productService = _fixture.GetService<IProductService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods", "goods");
        var warehouse = builder.CreateWarehouse("Main WH", "GB");
        var rootA = builder.CreateProductRoot("Store A Product", taxGroup, productType);
        var variantA = builder.CreateProduct("Store A Variant", rootA, 45m);
        builder.AddWarehouseToProductRoot(rootA, warehouse);
        builder.CreateProductWarehouse(variantA, warehouse, stock: 10, trackStock: true);

        var rootB = builder.CreateProductRoot("Store B Product", taxGroup, productType);
        var variantB = builder.CreateProduct("Store B Variant", rootB, 55m);
        builder.AddWarehouseToProductRoot(rootB, warehouse);
        builder.CreateProductWarehouse(variantB, warehouse, stock: 10, trackStock: true);
        await builder.SaveChangesAsync();

        var storeBResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        await multiStoreService.SetStoreProductsAsync(storeB.Id, true, [rootB.Id]);

        var bundleServiceMock = new Mock<IProductBundleService>();
        var controller = new ProductsApiController(
            productService,
            _fixture.GetService<IProductTypeService>(),
            _fixture.GetService<IProductCollectionService>(),
            new Mock<IGoogleShoppingCategoryService>().Object,
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IContentTypeService>(),
            new Mock<IDataTypeService>().Object,
            Options.Create(new MerchelloSettings()),
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            bundleServiceMock.Object);

        using (storeContext.BeginScope(storeB.Id))
        {
            // Store A product/variant MUST be hidden/denied under Store B's restricted catalog
            (await productService.GetProductRootWithDetails(rootA.Id)).ShouldBeNull();
            (await productService.GetVariant(rootA.Id, variantA.Id)).ShouldBeNull();
            (await productService.GetAvailableShippingOptionsAsync(rootA.Id)).ShouldBeNull();

            var lookups = await productService.GetVariantLookupsAsync([variantA.Id, variantB.Id]);
            lookups.Single(l => l.Id == variantA.Id).Found.ShouldBeFalse();
            lookups.Single(l => l.Id == variantB.Id).Found.ShouldBeTrue();

            var updateRootDenied = await productService.UpdateProductRoot(rootA.Id, new UpdateProductRootDto { RootName = "Hijacked" });
            updateRootDenied.Success.ShouldBeFalse();

            var deleteRootDenied = await productService.DeleteProductRoot(rootA.Id);
            deleteRootDenied.Success.ShouldBeFalse();

            var updateVariantDenied = await productService.UpdateVariant(rootA.Id, variantA.Id, new UpdateVariantDto { Price = 1m });
            updateVariantDenied.Success.ShouldBeFalse();

            var updateStockDenied = await productService.UpdateVariantStock(new UpdateVariantStockParameters
            {
                VariantId = variantA.Id,
                WarehouseId = warehouse.Id,
                Stock = 999
            });
            updateStockDenied.Success.ShouldBeFalse();

            var saveOptionsDenied = await productService.SaveProductOptions(rootA.Id, []);
            saveOptionsDenied.Success.ShouldBeFalse();

            var setDefaultDenied = await productService.SetDefaultVariant(variantA.Id);
            setDefaultDenied.Success.ShouldBeFalse();

            // Controller endpoints return 404 for Store A product/variant (including bundle config)
            (await controller.GetProductDetail(rootA.Id, CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
            (await controller.GetBundleConfig(variantA.Id, warehouseId: null, ct: CancellationToken.None)).ShouldBeOfType<NotFoundResult>();

            // Store B's own product succeeds
            var detailB = await productService.GetProductRootWithDetails(rootB.Id);
            detailB.ShouldNotBeNull();
            detailB.Id.ShouldBe(rootB.Id);

            // Creating a new product under a restricted store auto-assigns it so immediate follow-up read succeeds
            var created = await productService.CreateProductRoot(new CreateProductRootDto
            {
                RootName = "Store B New Item",
                TaxGroupId = taxGroup.Id,
                ProductTypeId = productType.Id,
                WarehouseIds = [warehouse.Id],
                DefaultVariant = new CreateVariantDto
                {
                    Name = "Default",
                    Sku = "STB-NEW-1",
                    Price = 25m,
                    AvailableForPurchase = true,
                    CanPurchase = true
                }
            });
            created.Success.ShouldBeTrue();
            var createdDetail = await productService.GetProductRootWithDetails(created.ResultObject!.Id);
            createdDetail.ShouldNotBeNull();
            createdDetail.RootName.ShouldBe("Store B New Item");
        }
    }

    [Fact]
    public async Task S09_07_VariantStockOptionsAndFilterMutations_PublishProductSavedAndSynchronizeLuceneIndex()
    {
        _fixture.ResetDatabase();

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Gear", "gear");
        var warehouse = builder.CreateWarehouse("Central WH", "GB");
        var root = builder.CreateProductRoot("Expedition Pack", taxGroup, productType);
        var variant = builder.CreateProduct("Expedition Pack Default", root, 100m);
        variant.Sku = "OLD-SKU-100";
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(variant, warehouse, stock: 5, trackStock: true);
        await builder.SaveChangesAsync();

        // Wire LuceneSearchProvider + ProductSearchService + SearchIndexNotificationHandler behind a forwarding publisher
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using var lucene = new LuceneSearchProvider(scopeProvider);
        var searchProviderManagerMock = new Mock<ISearchProviderManager>();
        searchProviderManagerMock
            .Setup(m => m.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(lucene);
        searchProviderManagerMock
            .Setup(m => m.AcquireActiveProviderLeaseAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SearchProviderLease(lucene, release: null));

        var productSearchService = new ProductSearchService(searchProviderManagerMock.Object, new Mock<ICacheService>().Object);
        var indexHandler = new SearchIndexNotificationHandler(productSearchService, NullLogger<SearchIndexNotificationHandler>.Instance);
        var forwardingPublisher = new ProductSavedForwardingPublisher(indexHandler);

        var productService = new ProductService(
            scopeProvider,
            _fixture.GetService<ProductRootFactory>(),
            _fixture.GetService<ProductFactory>(),
            _fixture.GetService<ProductOptionFactory>(),
            new SlugHelper(),
            _fixture.GetService<IContentTypeService>(),
            _fixture.GetService<ApplicationPartManager>(),
            _fixture.GetService<IWebHostEnvironment>(),
            forwardingPublisher,
            Options.Create(new MerchelloSettings()),
            NullLogger<ProductService>.Instance,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            new InventoryMovementFactory(),
            _fixture.GetService<IMerchelloMultiStoreService>(),
            _fixture.GetService<IStoreContext>());

        var filterService = new ProductFilterService(
            scopeProvider,
            new ProductFilterGroupFactory(),
            new ProductFilterFactory(),
            NullLogger<ProductFilterService>.Instance,
            forwardingPublisher);

        var groupResult = await filterService.CreateFilterGroup("Season");
        var filterOld = (await filterService.CreateFilter(new CreateFilterParameters
        {
            FilterGroupId = groupResult.ResultObject!.Id,
            Name = "Winter"
        })).ResultObject!;
        var filterNew = (await filterService.CreateFilter(new CreateFilterParameters
        {
            FilterGroupId = groupResult.ResultObject!.Id,
            Name = "Summer"
        })).ResultObject!;

        // Initial index build
        await lucene.RebuildIndexAsync();
        (await lucene.SearchAsync(new SearchQuery { Query = "OLD-SKU-100" })).TotalCount.ShouldBe(1);

        // 1. UpdateVariant (price + SKU) MUST synchronize Lucene index
        var updateVariantResult = await productService.UpdateVariant(root.Id, variant.Id, new UpdateVariantDto
        {
            Sku = "NEW-SKU-200",
            Price = 175m
        });
        updateVariantResult.Success.ShouldBeTrue();
        (await lucene.SearchAsync(new SearchQuery { Query = "OLD-SKU-100" })).TotalCount.ShouldBe(0);
        var afterVariantUpdate = await lucene.SearchAsync(new SearchQuery { Query = "NEW-SKU-200", MinPrice = 170m, MaxPrice = 180m });
        afterVariantUpdate.TotalCount.ShouldBe(1);

        // 2. AssignFiltersToProduct MUST synchronize Lucene filter index
        (await filterService.AssignFiltersToProduct(variant.Id, [filterOld.Id])).Success.ShouldBeTrue();
        (await lucene.SearchAsync(new SearchQuery { FilterIds = [filterOld.Id] })).TotalCount.ShouldBe(1);
        (await lucene.SearchAsync(new SearchQuery { FilterIds = [filterNew.Id] })).TotalCount.ShouldBe(0);

        (await filterService.AssignFiltersToProduct(variant.Id, [filterNew.Id])).Success.ShouldBeTrue();
        (await lucene.SearchAsync(new SearchQuery { FilterIds = [filterOld.Id] })).TotalCount.ShouldBe(0);
        (await lucene.SearchAsync(new SearchQuery { FilterIds = [filterNew.Id] })).TotalCount.ShouldBe(1);

        // 3. UpdateVariantStock to 0 MUST synchronize InStockOnly search results
        (await lucene.SearchAsync(new SearchQuery { Query = "Expedition", InStockOnly = true })).TotalCount.ShouldBe(1);
        var zeroStockResult = await productService.UpdateVariantStock(new UpdateVariantStockParameters
        {
            VariantId = variant.Id,
            WarehouseId = warehouse.Id,
            Stock = 0,
            TrackStock = true
        });
        zeroStockResult.Success.ShouldBeTrue();
        (await lucene.SearchAsync(new SearchQuery { Query = "Expedition", InStockOnly = true })).TotalCount.ShouldBe(0);

        // 4. SaveProductOptions MUST publish ProductSavedNotification and re-index newly generated variants
        var publishedBeforeOptions = forwardingPublisher.ProductSavedCount;
        var saveOptionsResult = await productService.SaveProductOptions(root.Id,
        [
            new SaveProductOptionDto
            {
                Name = "Color",
                IsVariant = true,
                SortOrder = 0,
                Values =
                [
                    new SaveOptionValueDto { Name = "Cobalt", SkuSuffix = "COB", SortOrder = 0 },
                    new SaveOptionValueDto { Name = "Slate", SkuSuffix = "SLT", SortOrder = 1 }
                ]
            }
        ]);
        saveOptionsResult.Success.ShouldBeTrue();
        forwardingPublisher.ProductSavedCount.ShouldBeGreaterThan(publishedBeforeOptions);
        (await lucene.SearchAsync(new SearchQuery { Query = "Cobalt" })).TotalCount.ShouldBe(1);
    }

    private sealed class ProductSavedForwardingPublisher(SearchIndexNotificationHandler handler)
        : IMerchelloNotificationPublisher
    {
        public int ProductSavedCount { get; private set; }

        public Task<bool> PublishCancelableAsync<TNotification>(
            TNotification notification,
            CancellationToken cancellationToken = default)
            where TNotification : ICancelableNotification =>
            Task.FromResult(false);

        public async Task PublishAsync<TNotification>(
            TNotification notification,
            CancellationToken cancellationToken = default)
            where TNotification : INotification
        {
            if (notification is ProductSavedNotification saved)
            {
                ProductSavedCount++;
                await handler.HandleAsync(saved, cancellationToken);
            }
        }
    }
}
