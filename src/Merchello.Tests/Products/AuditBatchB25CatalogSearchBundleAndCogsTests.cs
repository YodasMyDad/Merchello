using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Caching.Handlers;
using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Factories;
using Merchello.Core.Localization.Services;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Product;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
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
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Products;

[Collection("Integration Tests")]
public class AuditBatchB25CatalogSearchBundleAndCogsTests(ServiceTestFixture fixture)
{
    private readonly ServiceTestFixture _fixture = fixture;

    [Fact]
    public async Task S09_02_SaveProductOptions_DuplicateSkuFailure_RollsBackOptionsAtomicallyAndReturnsFailure()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();

        // The existing variant goes on as "Red" with its own SKU, so the collision is on the new "Blue" variant
        var otherRoot = dataBuilder.CreateProductRoot("Other Product");
        var otherVariant = dataBuilder.CreateProduct("Other Variant", otherRoot, price: 50m);
        otherVariant.Sku = "JACKET-BLUE";

        var targetRoot = dataBuilder.CreateProductRoot("Jacket");
        var originalVariant = dataBuilder.CreateProduct("Jacket Default", targetRoot, price: 80m);
        originalVariant.Sku = "JKT-ORIG";
        await dataBuilder.SaveChangesAsync();

        var productService = _fixture.GetService<IProductService>();
        var saveResult = await productService.SaveProductOptions(targetRoot.Id,
        [
            new SaveProductOptionDto
            {
                Name = "Colour",
                SortOrder = 0,
                IsVariant = true,
                Values =
                [
                    new SaveOptionValueDto { Name = "Red", SortOrder = 0 },
                    new SaveOptionValueDto { Name = "Blue", SortOrder = 1 }
                ]
            }
        ]);

        saveResult.Success.ShouldBeFalse();
        saveResult.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("Duplicate SKUs", StringComparison.OrdinalIgnoreCase));

        // Verify full atomic rollback: no orphaned ProductOptions and original variant untouched
        var reloaded = await productService.GetProductRoot(targetRoot.Id, includeProducts: true);
        reloaded.ShouldNotBeNull();
        reloaded!.ProductOptions.ShouldBeEmpty();
        reloaded.Products.Count.ShouldBe(1);
        reloaded.Products.Single().Id.ShouldBe(originalVariant.Id);
    }

    [Fact]
    public async Task S09_05_ProductService_EnforcesStoreWarehouseAllowListAndAtomicStoreProductAssignment()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouseA = dataBuilder.CreateWarehouse("Warehouse A");
        var warehouseB = dataBuilder.CreateWarehouse("Warehouse B");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productType = dataBuilder.CreateProductType("Apparel", "apparel");

        var existingRoot = dataBuilder.CreateProductRoot("Shared Shirt", taxGroup, productType);
        dataBuilder.AddWarehouseToProductRoot(existingRoot, warehouseA, priorityOrder: 1);
        dataBuilder.AddWarehouseToProductRoot(existingRoot, warehouseB, priorityOrder: 2);
        var existingVariant = dataBuilder.CreateProduct("Shared Shirt Default", existingRoot, price: 40m);
        existingVariant.Sku = "SHIRT-1";
        dataBuilder.CreateProductWarehouse(existingVariant, warehouseA, stock: 25, trackStock: true);
        dataBuilder.CreateProductWarehouse(existingVariant, warehouseB, stock: 10, trackStock: true);
        await dataBuilder.SaveChangesAsync();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var productService = _fixture.GetService<IProductService>();

        var createStoreRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b",
            DisplayName = "Store B"
        });
        createStoreRes.Success.ShouldBeTrue();
        var storeB = createStoreRes.ResultObject!;

        (await multiStoreService.SetStoreProductsAsync(storeB.Id, restrictCatalogToAssignedProducts: true, [existingRoot.Id])).Success.ShouldBeTrue();
        (await multiStoreService.SetStoreWarehousesAsync(storeB.Id, restrictWarehousesToAssigned: true, [warehouseB.Id])).Success.ShouldBeTrue();

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            // 1. UpdateVariantStock on disallowed Warehouse A must fail
            var stockRes = await productService.UpdateVariantStock(new UpdateVariantStockParameters
            {
                VariantId = existingVariant.Id,
                WarehouseId = warehouseA.Id,
                Stock = 999,
                TrackStock = true
            });
            stockRes.Success.ShouldBeFalse();

            // 2. UpdateVariant with WarehouseStock referencing disallowed Warehouse A must fail
            var updateVariantRes = await productService.UpdateVariant(existingRoot.Id, existingVariant.Id, new UpdateVariantDto
            {
                WarehouseStock =
                [
                    new UpdateWarehouseStockDto { WarehouseId = warehouseA.Id, Stock = 50, TrackStock = true }
                ]
            });
            updateVariantRes.Success.ShouldBeFalse();

            // 3. CreateProductRoot with disallowed Warehouse A must fail
            var badCreateRes = await productService.CreateProductRoot(new CreateProductRootDto
            {
                RootName = "Disallowed Warehouse Product",
                TaxGroupId = taxGroup.Id,
                ProductTypeId = productType.Id,
                WarehouseIds = [warehouseA.Id],
                DefaultVariant = new CreateVariantDto { Name = "Default", Price = 10m, Sku = "BAD-WH-1" }
            });
            badCreateRes.Success.ShouldBeFalse();

            // 4. UpdateProductRoot with disallowed Warehouse A must fail
            var badUpdateRes = await productService.UpdateProductRoot(existingRoot.Id, new UpdateProductRootDto
            {
                WarehouseIds = [warehouseA.Id, warehouseB.Id]
            });
            badUpdateRes.Success.ShouldBeFalse();

            // 5. UpdateProductRoot with allowed Warehouse B must succeed AND preserve existing Warehouse A link
            var goodUpdateRes = await productService.UpdateProductRoot(existingRoot.Id, new UpdateProductRootDto
            {
                WarehouseIds = [warehouseB.Id]
            });
            goodUpdateRes.Success.ShouldBeTrue();

            // 6. QueryProductsSummary filtered to disallowed Warehouse A must return empty
            var summaryPage = await productService.QueryProductsSummary(new ProductQueryParameters
            {
                WarehouseId = warehouseA.Id,
                CurrentPage = 1,
                AmountPerPage = 20
            });
            summaryPage.TotalItems.ShouldBe(0);

            // 7. Creating two products atomically in restricted Store B assigns BOTH without clobbering
            var create1 = await productService.CreateProductRoot(new CreateProductRootDto
            {
                RootName = "Store B Product 1",
                TaxGroupId = taxGroup.Id,
                ProductTypeId = productType.Id,
                WarehouseIds = [warehouseB.Id],
                DefaultVariant = new CreateVariantDto { Name = "P1", Price = 15m, Sku = "SB-P1" }
            });
            create1.Success.ShouldBeTrue();

            var create2 = await productService.CreateProductRoot(new CreateProductRootDto
            {
                RootName = "Store B Product 2",
                TaxGroupId = taxGroup.Id,
                ProductTypeId = productType.Id,
                WarehouseIds = [warehouseB.Id],
                DefaultVariant = new CreateVariantDto { Name = "P2", Price = 25m, Sku = "SB-P2" }
            });
            create2.Success.ShouldBeTrue();

            // Calling AssignProductToStoreAsync again is idempotent
            (await multiStoreService.AssignProductToStoreAsync(storeB.Id, create1.ResultObject!.Id)).Success.ShouldBeTrue();

            var allowedRoots = await multiStoreService.GetAllowedProductRootIdsAsync(storeB.Id);
            allowedRoots.ShouldNotBeNull();
            allowedRoots!.ShouldContain(existingRoot.Id);
            allowedRoots.ShouldContain(create1.ResultObject.Id);
            allowedRoots.ShouldContain(create2.ResultObject!.Id);
        }

        // Verify Warehouse A link on existingRoot was NOT deleted when Store B updated its warehouses
        var reloadedRoot = await productService.GetProductRoot(existingRoot.Id, includeWarehouses: true);
        reloadedRoot.ShouldNotBeNull();
        reloadedRoot!.ProductRootWarehouses.Select(w => w.WarehouseId).ShouldContain(warehouseA.Id);
        reloadedRoot.ProductRootWarehouses.Select(w => w.WarehouseId).ShouldContain(warehouseB.Id);
    }

    [Fact]
    public async Task S09_05_FeedHelpersAndProductDataSyncExport_HonorStoreWarehouseAllowList()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouseA = dataBuilder.CreateWarehouse("Warehouse A");
        var warehouseB = dataBuilder.CreateWarehouse("Warehouse B");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productType = dataBuilder.CreateProductType("Goods", "goods");

        var root = dataBuilder.CreateProductRoot("Multi-WH Mug", taxGroup, productType);
        dataBuilder.AddWarehouseToProductRoot(root, warehouseA, priorityOrder: 1);
        dataBuilder.AddWarehouseToProductRoot(root, warehouseB, priorityOrder: 2);
        var variant = dataBuilder.CreateProduct("Mug Default", root, price: 12m);
        variant.Sku = "MUG-1";
        dataBuilder.CreateProductWarehouse(variant, warehouseA, stock: 10, trackStock: true);
        dataBuilder.CreateProductWarehouse(variant, warehouseB, stock: 3, trackStock: true);
        await dataBuilder.SaveChangesAsync();

        // Feed helpers with AllowedWarehouseIds = { warehouseB } where warehouseB has 0 stock -> out_of_stock
        var inMemoryRoot = new ProductRoot
        {
            Id = root.Id,
            RootName = root.RootName,
            ProductRootWarehouses =
            [
                new ProductRootWarehouse { ProductRootId = root.Id, WarehouseId = warehouseA.Id, Warehouse = warehouseA },
                new ProductRootWarehouse { ProductRootId = root.Id, WarehouseId = warehouseB.Id, Warehouse = warehouseB }
            ]
        };
        var inMemoryVariant = new Product
        {
            Id = variant.Id,
            ProductRootId = root.Id,
            AvailableForPurchase = true,
            CanPurchase = true,
            ProductWarehouses =
            [
                new ProductWarehouse { ProductId = variant.Id, WarehouseId = warehouseA.Id, Stock = 10, TrackStock = true }
            ]
        };
        var runContext = new ProductFeedRunContext
        {
            Feed = new ProductFeed { Name = "Store B Feed", CountryCode = "US", CurrencyCode = "USD" },
            Options = new ProductFeedOptions(),
            StoreSettings = new MerchelloSettings(),
            StoreCurrencyCode = "USD",
            FeedCurrencyCode = "USD",
            ConversionRate = 1m,
            TaxInclusive = false,
            LowStockThreshold = 5,
            GeneratedAtUtc = DateTime.UtcNow
        };
        runContext.SetState(ProductFeedValueHelpers.AllowedWarehouseIdsStateKey, new HashSet<Guid> { warehouseB.Id });

        ProductFeedValueHelpers.ResolveAvailability(inMemoryVariant, inMemoryRoot, "US", false, runContext).ShouldBe("out_of_stock");
        ProductFeedValueHelpers.ResolveSellableStock(inMemoryVariant, inMemoryRoot, "US", false, runContext).ShouldBe(0);

        // ProductDataSyncProcessor export scoped to Store B (only Warehouse B) exports stock = 3 (not 13)
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters { StoreKey = "export-b", DisplayName = "Export B" });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;
        (await multiStoreService.SetStoreWarehousesAsync(storeB.Id, true, [warehouseB.Id])).Success.ShouldBeTrue();

        var processors = _fixture.GetService<IEnumerable<IDataSyncEntityProcessor>>();
        var productProcessor = processors.OfType<ProductDataSyncProcessor>().Single();

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var (_, _, rows) = await productProcessor.ExportAsync(new StartDataSyncExportDto
            {
                EntityType = DataSyncEntityType.Products,
                SourceAdapterAlias = "shopify-csv"
            });

            var mugRow = rows.Single(r => r["Variant SKU"] == "MUG-1");
            mugRow["Variant Inventory Qty"].ShouldBe("3");
        }
    }

    [Fact]
    public async Task S09_06_OrderDataSyncProcessor_ForeignCurrencyImport_PreservesStoreCogsAndDividesPresentmentCogs()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);
        var productType = dataBuilder.CreateProductType("General", "general");
        var root = dataBuilder.CreateProductRoot("Leather Bag", taxGroup, productType);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        var variant = dataBuilder.CreateProduct("Leather Bag", root, price: 100m);
        variant.Sku = "BAG-USD-COGS";
        variant.CostOfGoods = 25m; // 25.00 USD in store currency
        await dataBuilder.SaveChangesAsync();

        _fixture.SetExchangeRate("EUR", "USD", 1.25m);

        var processors = _fixture.GetService<IEnumerable<IDataSyncEntityProcessor>>();
        var orderProcessor = processors.OfType<OrderDataSyncProcessor>().Single();

        var csvRow = new DataSyncTableRow(
            2,
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Name"] = "#EUR-1001",
                ["Email"] = "buyer@example.com",
                ["Currency"] = "EUR",
                ["Financial Status"] = "paid",
                ["Fulfillment Status"] = "unfulfilled",
                ["Subtotal"] = "80.00",
                ["Shipping"] = "0.00",
                ["Taxes"] = "0.00",
                ["Total"] = "80.00",
                ["Lineitem quantity"] = "1",
                ["Lineitem name"] = "Leather Bag",
                ["Lineitem price"] = "80.00",
                ["Lineitem sku"] = "BAG-USD-COGS",
                ["Billing Name"] = "Test Buyer",
                ["Billing Address1"] = "1 Main St",
                ["Billing City"] = "Berlin",
                ["Billing Zip"] = "10115",
                ["Billing Country"] = "DE"
            });

        var targetMap = csvRow.Values.Keys.ToDictionary(k => k switch
        {
            "Name" => "OrderNumber",
            "Email" => "Email",
            "Currency" => "Currency",
            "Financial Status" => "FinancialStatus",
            "Fulfillment Status" => "FulfillmentStatus",
            "Subtotal" => "Subtotal",
            "Shipping" => "Shipping",
            "Taxes" => "Taxes",
            "Total" => "Total",
            "Lineitem quantity" => "LineitemQuantity",
            "Lineitem name" => "LineitemName",
            "Lineitem price" => "LineitemPrice",
            "Lineitem sku" => "LineitemSku",
            "Billing Name" => "BillingName",
            "Billing Address1" => "BillingAddress1",
            "Billing City" => "BillingCity",
            "Billing Zip" => "BillingZip",
            "Billing Country" => "BillingCountry",
            _ => k
        }, k => k, StringComparer.OrdinalIgnoreCase);

        var run = new DataSyncRun
        {
            Id = Guid.NewGuid(),
            EntityType = DataSyncEntityType.Orders,
            Direction = DataSyncDirection.Import,
            Status = DataSyncRunStatus.Running
        };

        var context = new DataSyncProcessingContext
        {
            Run = run,
            Document = new DataSyncTableDocument
            {
                Headers = csvRow.Values.Keys.ToList(),
                Rows = [csvRow]
            },
            TargetToSourceMap = targetMap,
            Options = new DataSyncImportOptionsDto
            {
                DefaultWarehouseId = warehouse.Id,
                BackfillLineItemCostFromProduct = true
            }
        };

        var importResult = await orderProcessor.ImportAsync(context);
        importResult.ItemsCreated.ShouldBe(1);

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using var scope = scopeProvider.CreateScope();
        var lineItem = await scope.ExecuteWithContextAsync(async db =>
            await db.LineItems.AsNoTracking().SingleAsync(li => li.Sku == "BAG-USD-COGS"));
        scope.Complete();

        // Store-currency COGS must stay 25.00 USD (NOT 25 * 1.25 = 31.25)
        // Presentment-currency COGS must be 25.00 / 1.25 = 20.00 EUR
        lineItem.CostInStoreCurrency.ShouldBe(25.00m);
        lineItem.Cost.ShouldBe(20.00m);
    }

    [Fact]
    public async Task S09_05_And_S09_07_SearchProviders_ScopeWarehouseAllowLists_EvaluateExplodedBundles_AndReindexOnStockChange()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouseA = dataBuilder.CreateWarehouse("Warehouse A");
        var warehouseB = dataBuilder.CreateWarehouse("Warehouse B");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var productType = dataBuilder.CreateProductType("Kits", "kits");

        // Regular product stocked only in Warehouse A
        var regularRoot = dataBuilder.CreateProductRoot("Alpine Compass", taxGroup, productType);
        dataBuilder.AddWarehouseToProductRoot(regularRoot, warehouseA);
        dataBuilder.AddWarehouseToProductRoot(regularRoot, warehouseB);
        var regularVariant = dataBuilder.CreateProduct("Alpine Compass", regularRoot, price: 30m);
        regularVariant.Sku = "COMP-1";
        dataBuilder.CreateProductWarehouse(regularVariant, warehouseA, stock: 5, trackStock: true);
        dataBuilder.CreateProductWarehouse(regularVariant, warehouseB, stock: 0, trackStock: true);

        // Component product (needs 2 per bundle; starts at Stock = 1 so bundle is OUT OF STOCK!)
        var compRoot = dataBuilder.CreateProductRoot("Trail Lantern", taxGroup, productType);
        dataBuilder.AddWarehouseToProductRoot(compRoot, warehouseA);
        var compVariant = dataBuilder.CreateProduct("Trail Lantern", compRoot, price: 20m);
        compVariant.Sku = "LANT-1";
        dataBuilder.CreateProductWarehouse(compVariant, warehouseA, stock: 1, trackStock: true);

        // ExplodeComponents bundle requiring 2x Trail Lantern
        var bundleRoot = dataBuilder.CreateProductRoot("Camping Starter Bundle", taxGroup, productType);
        dataBuilder.AddWarehouseToProductRoot(bundleRoot, warehouseA);
        var bundleVariant = dataBuilder.CreateProduct("Camping Starter Bundle", bundleRoot, price: 35m);
        bundleVariant.Sku = "BND-CAMP";
        bundleVariant.IsBundle = true;
        bundleVariant.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        await dataBuilder.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.ProductBundleComponents.Add(new ProductBundleComponent
                {
                    Id = Guid.NewGuid(),
                    BundleProductId = bundleVariant.Id,
                    ComponentProductId = compVariant.Id,
                    Quantity = 2,
                    IsOptional = false,
                    SortOrder = 0
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters { StoreKey = "search-b", DisplayName = "Search B" });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;
        (await multiStoreService.SetStoreWarehousesAsync(storeB.Id, true, [warehouseB.Id])).Success.ShouldBeTrue();

        var dbProvider = new DatabaseSearchProvider(scopeProvider, multiStoreService);
        using var luceneProvider = new LuceneSearchProvider(scopeProvider, multiStoreService);

        // 1. Warehouse allow-list scoping: Compass is stocked only in Warehouse A -> OUT OF STOCK for Store B (Warehouse B only)
        var dbStoreBInStock = await dbProvider.SearchAsync(new SearchQuery { Query = "Compass", StoreId = storeB.Id, InStockOnly = true });
        dbStoreBInStock.TotalCount.ShouldBe(0);

        var luceneStoreBInStock = await luceneProvider.SearchAsync(new SearchQuery { Query = "Compass", StoreId = storeB.Id, InStockOnly = true });
        luceneStoreBInStock.TotalCount.ShouldBe(0);

        var luceneStoreBAll = await luceneProvider.SearchAsync(new SearchQuery { Query = "Compass", StoreId = storeB.Id });
        luceneStoreBAll.Hits.Single().InStock.ShouldBeFalse();

        // 2. ExplodeComponents bundle with insufficient component stock (1 < required 2) MUST be excluded by InStockOnly = true
        var dbBundleBefore = await dbProvider.SearchAsync(new SearchQuery { Query = "Camping", InStockOnly = true });
        dbBundleBefore.TotalCount.ShouldBe(0);

        var luceneBundleBefore = await luceneProvider.SearchAsync(new SearchQuery { Query = "Camping", InStockOnly = true });
        luceneBundleBefore.TotalCount.ShouldBe(0);

        // 3. Replenish component stock to 4 and trigger StockAdjustedNotification -> SearchIndexNotificationHandler re-indexes parent bundle
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var pw = await db.ProductWarehouses.SingleAsync(x => x.ProductId == compVariant.Id && x.WarehouseId == warehouseA.Id);
                pw.Stock = 4;
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var searchServiceMock = new Mock<IProductSearchService>();
        searchServiceMock
            .Setup(s => s.IndexProductAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid rootId, CancellationToken ct) => luceneProvider.IndexProductAsync(rootId, ct));

        var handler = new SearchIndexNotificationHandler(
            searchServiceMock.Object,
            NullLogger<SearchIndexNotificationHandler>.Instance,
            scopeProvider);

        await handler.HandleAsync(new StockAdjustedNotification(compVariant.Id, warehouseA.Id, 1, 4, "Restock"), CancellationToken.None);

        var luceneBundleAfter = await luceneProvider.SearchAsync(new SearchQuery { Query = "Camping", InStockOnly = true });
        luceneBundleAfter.TotalCount.ShouldBe(1);
        luceneBundleAfter.Hits.Single().ProductRootId.ShouldBe(bundleRoot.Id);
        luceneBundleAfter.Hits.Single().InStock.ShouldBeTrue();

        var dbBundleAfter = await dbProvider.SearchAsync(new SearchQuery { Query = "Camping", InStockOnly = true });
        dbBundleAfter.TotalCount.ShouldBe(1);
        dbBundleAfter.Hits.Single().InStock.ShouldBeTrue();
    }

    [Fact]
    public async Task S09_07_LocalizationAndBundleMutationsPublishSavedNotification_AndDistributedSyncReindexesRemoteNode()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var root = dataBuilder.CreateProductRoot("Solar Charger");
        var variant = dataBuilder.CreateProduct("Solar Charger", root, price: 50m);
        variant.Sku = "SOL-1";
        var compRoot = dataBuilder.CreateProductRoot("USB Cable");
        var comp = dataBuilder.CreateProduct("USB Cable", compRoot, price: 5m);
        comp.Sku = "USB-1";
        await dataBuilder.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var cacheMock = new Mock<ICacheService>();
        var notifierMock = new Mock<IMerchelloNotificationPublisher>();

        // 1. CatalogLocalizationService publishes ProductSavedNotification after saving translation
        var locService = new CatalogLocalizationService(
            scopeProvider,
            new LocalizationTranslationFactory(),
            cacheMock.Object,
            languageService: null,
            notificationPublisher: notifierMock.Object);

        var trRes = await locService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = root.Id,
            Culture = "fr-FR",
            RootName = "Chargeur Solaire"
        });
        trRes.Success.ShouldBeTrue();
        notifierMock.Verify(
            n => n.PublishAsync(It.Is<ProductSavedNotification>(p => p.Product.Id == root.Id), It.IsAny<CancellationToken>()),
            Times.Once);

        // 2. ProductBundleService publishes ProductSavedNotification and invalidates Catalog + Search caches
        var bundleService = new ProductBundleService(
            scopeProvider,
            new ProductBundleFactory(),
            notificationPublisher: notifierMock.Object,
            cacheService: cacheMock.Object);

        var bundleRes = await bundleService.SaveBundleConfigAsync(variant.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = comp.Id, Quantity = 1 }]
        });
        bundleRes.Success.ShouldBeTrue();
        notifierMock.Verify(
            n => n.PublishAsync(It.Is<ProductSavedNotification>(p => p.Product.Id == root.Id), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        cacheMock.Verify(c => c.RemoveByTagAsync(Constants.CacheTags.Search, It.IsAny<CancellationToken>()), Times.Once);
        cacheMock.Verify(c => c.RemoveByTagAsync(Constants.CacheTags.Catalog, It.IsAny<CancellationToken>()), Times.Once);

        // 3. Distributed incremental search sync broadcasts doc tag and applies on remote node without tearing down provider
        var providerMock = new Mock<ISearchProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new SearchProviderMetadata(
            Key: "lucene", DisplayName: "Lucene", Description: "", Icon: "",
            SupportsFacets: true, SupportsSuggestions: true, SupportsIncrementalIndexing: true));

        var managerMock = new Mock<ISearchProviderManager>();
        managerMock
            .Setup(m => m.AcquireActiveProviderLeaseAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SearchProviderLease(providerMock.Object, static () => { }));

        var distributedCacheMock = new Mock<ICacheService>();
        var productSearchService = new ProductSearchService(managerMock.Object, distributedCacheMock.Object);

        await productSearchService.IndexProductAsync(root.Id);
        distributedCacheMock.Verify(
            c => c.RemoveByTagAsync(
                $"{ProductSearchService.SearchDocIndexTagPrefix}{root.Id:N}:{ProductSearchService.CurrentNodeId}",
                It.IsAny<CancellationToken>()),
            Times.Once);

        var invalidationHandler = new MerchelloProviderCacheInvalidationHandler(managerMock.Object);

        // Local origin echo is ignored (no duplicate local re-index)
        providerMock.Invocations.Clear();
        await invalidationHandler.ProcessSearchSyncPayloadsAsync(
        [
            new MerchelloCachePayload { Tag = $"{ProductSearchService.SearchDocIndexTagPrefix}{root.Id:N}:{ProductSearchService.CurrentNodeId}" }
        ]);
        providerMock.Verify(p => p.IndexProductAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

        // Remote node payload invokes IndexProductAsync directly and NEVER tears down SearchProviderManager
        await invalidationHandler.ProcessSearchSyncPayloadsAsync(
        [
            new MerchelloCachePayload { Tag = $"{ProductSearchService.SearchDocIndexTagPrefix}{root.Id:N}:remote-node-02" }
        ]);
        providerMock.Verify(p => p.IndexProductAsync(root.Id, It.IsAny<CancellationToken>()), Times.Once);
        managerMock.Verify(m => m.RefreshCache(), Times.Never);
    }

    [Fact]
    public async Task S09_03_LuceneSearchProvider_DeduplicatesAndCapsRepeatedLongTokenQueries()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var root = dataBuilder.CreateProductRoot("Ultra Titanium Bottle");
        var variant = dataBuilder.CreateProduct("Ultra Titanium Bottle", root, price: 45m);
        variant.Sku = "TIT-1";
        await dataBuilder.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using var lucene = new LuceneSearchProvider(scopeProvider);

        var repeatedQuery = string.Join(' ', Enumerable.Repeat("titanium", 200));
        var result = await lucene.SearchAsync(new SearchQuery { Query = repeatedQuery });

        result.TotalCount.ShouldBe(1);
        result.Hits.Single().ProductRootId.ShouldBe(root.Id);
    }

    [Fact]
    public async Task S09_11_RejectsViewAliasTraversal_CartesianExplosion_AndBundleDiamondOrOverflow()
    {
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var root = dataBuilder.CreateProductRoot("Custom Tee");
        var variant = dataBuilder.CreateProduct("Custom Tee", root, price: 20m);
        variant.Sku = "TEE-1";
        await dataBuilder.SaveChangesAsync();

        var productService = _fixture.GetService<IProductService>();

        // 1. ViewAlias traversal rejected by both controller validator and ProductService
        ProductInputValidation.IsValidViewAlias("../../Views/Shared/_Layout").ShouldBeFalse();
        ProductInputValidation.IsValidViewAlias("foo/bar").ShouldBeFalse();
        ProductInputValidation.IsValidViewAlias("Custom_Product-01").ShouldBeTrue();
        MerchelloProductController.IsValidViewAlias("../../Views/Shared/_Layout").ShouldBeFalse();
        MerchelloProductController.IsValidViewAlias("Custom_Product-01").ShouldBeTrue();

        var badViewRes = await productService.UpdateProductRoot(root.Id, new UpdateProductRootDto
        {
            ViewAlias = "../../Views/Shared/_Layout"
        });
        badViewRes.Success.ShouldBeFalse();

        // 2. Cartesian explosion above 500 variants rejected before allocation
        var tenValues = Enumerable.Range(1, 10)
            .Select(i => new SaveOptionValueDto { Name = $"V{i}", SortOrder = i })
            .ToList();
        var explosionRes = await productService.SaveProductOptions(root.Id,
        [
            new SaveProductOptionDto { Name = "Opt1", IsVariant = true, Values = tenValues },
            new SaveProductOptionDto { Name = "Opt2", IsVariant = true, Values = tenValues },
            new SaveProductOptionDto { Name = "Opt3", IsVariant = true, Values = tenValues }
        ]);
        explosionRes.Success.ShouldBeFalse();
        explosionRes.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("500", StringComparison.Ordinal));

        // 3. Bundle diamond DAG resolves exact leaf quantities without 256-path truncation, and overflow is rejected
        var leafRoot = dataBuilder.CreateProductRoot("Bolt");
        var leaf = dataBuilder.CreateProduct("Bolt", leafRoot, price: 1m);
        leaf.Sku = "BOLT-1";
        var midARoot = dataBuilder.CreateProductRoot("SubKit A");
        var midA = dataBuilder.CreateProduct("SubKit A", midARoot, price: 5m);
        midA.Sku = "SUB-A";
        midA.IsBundle = true;
        midA.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        var midBRoot = dataBuilder.CreateProductRoot("SubKit B");
        var midB = dataBuilder.CreateProduct("SubKit B", midBRoot, price: 5m);
        midB.Sku = "SUB-B";
        midB.IsBundle = true;
        midB.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        var topRoot = dataBuilder.CreateProductRoot("MegaKit");
        var top = dataBuilder.CreateProduct("MegaKit", topRoot, price: 20m);
        top.Sku = "MEGA-1";
        top.IsBundle = true;
        top.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        await dataBuilder.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var bundleService = new ProductBundleService(scopeProvider, new ProductBundleFactory());

        (await bundleService.SaveBundleConfigAsync(midA.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = leaf.Id, Quantity = 3 }]
        })).Success.ShouldBeTrue();

        (await bundleService.SaveBundleConfigAsync(midB.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = leaf.Id, Quantity = 4 }]
        })).Success.ShouldBeTrue();

        // Top = 2 * midA (6 bolts) + 3 * midB (12 bolts) = 18 bolts total
        (await bundleService.SaveBundleConfigAsync(top.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components =
            [
                new ProductBundleComponentInputDto { ComponentProductId = midA.Id, Quantity = 2 },
                new ProductBundleComponentInputDto { ComponentProductId = midB.Id, Quantity = 3 }
            ]
        })).Success.ShouldBeTrue();

        var exploded = await bundleService.ExplodeBundleAsync(top.Id, bundleQuantity: 2);
        exploded.Single(e => e.ComponentProductId == leaf.Id).TotalQuantity.ShouldBe(36);

        // Overflowing quantity rejected cleanly
        await Should.ThrowAsync<OverflowException>(() => bundleService.ExplodeBundleAsync(top.Id, bundleQuantity: int.MaxValue));
    }
}
