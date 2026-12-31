using Merchello.Core;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Handlers;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Xunit;

namespace Merchello.Tests.Products;

[Collection("Integration Tests")]
public class SmartAndRichCollectionIntegrationTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly IProductCollectionService _collectionService;
    private readonly ISmartCollectionService _smartCollectionService;
    private readonly IProductService _productService;
    private readonly IProductCatalogOpsService _catalogOpsService;
    private readonly IStorefrontCatalogService _storefrontCatalogService;
    private readonly IInventoryService _inventoryService;

    public SmartAndRichCollectionIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();

        _collectionService = _fixture.GetService<IProductCollectionService>();
        _smartCollectionService = _fixture.GetService<ISmartCollectionService>();
        _productService = _fixture.GetService<IProductService>();
        _catalogOpsService = _fixture.GetService<IProductCatalogOpsService>();
        _storefrontCatalogService = _fixture.GetService<IStorefrontCatalogService>();
        _inventoryService = _fixture.GetService<IInventoryService>();
    }

    [Fact]
    public async Task CreateUpdateAndGetDetail_RichMetadataSlugUniquenessAndLegacyUpdate_WorksCleanly()
    {
        var imageKey = Guid.NewGuid();
        var created = await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = "Summer Sale 2026",
            Description = "Curated warm-weather essentials",
            ImageMediaKey = imageKey,
            PageTitle = "Summer Sale | Merchello",
            MetaDescription = "Save on summer favourites.",
            NoIndex = true,
            DefaultSortOrder = CollectionSortOrder.PriceDesc,
            CollectionType = CollectionType.Manual
        });

        created.Success.ShouldBeTrue();
        var collection = created.ResultObject!;
        collection.Slug.ShouldBe("summer-sale-2026");
        collection.Description.ShouldBe("Curated warm-weather essentials");
        collection.ImageMediaKey.ShouldBe(imageKey);
        collection.PageTitle.ShouldBe("Summer Sale | Merchello");
        collection.MetaDescription.ShouldBe("Save on summer favourites.");
        collection.NoIndex.ShouldBeTrue();
        collection.DefaultSortOrder.ShouldBe(CollectionSortOrder.PriceDesc);
        collection.DateCreatedUtc.ShouldNotBeNull();
        collection.DateUpdatedUtc.ShouldNotBeNull();

        // Duplicate explicit slug rejected
        var duplicateSlug = await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = "Another Summer Collection",
            Slug = "summer-sale-2026"
        });
        duplicateSlug.Success.ShouldBeFalse();

        // Auto-generated slug resolves collision cleanly
        var autoDisambiguated = await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = "Summer Sale 2026"
        });
        autoDisambiguated.Success.ShouldBeTrue();
        autoDisambiguated.ResultObject!.Slug.ShouldBe("summer-sale-2026-2");

        // Legacy UpdateProductCollection(id, newName) preserves rich metadata & slug
        var legacyRename = await _collectionService.UpdateProductCollection(collection.Id, "Summer Sale Renamed");
        legacyRename.Success.ShouldBeTrue();

        var detail = await _collectionService.GetCollectionDetailAsync(collection.Id);
        detail.ShouldNotBeNull();
        detail.Name.ShouldBe("Summer Sale Renamed");
        detail.Slug.ShouldBe("summer-sale-2026");
        detail.Description.ShouldBe("Curated warm-weather essentials");
        detail.ImageMediaKey.ShouldBe(imageKey);
        detail.PageTitle.ShouldBe("Summer Sale | Merchello");
        detail.NoIndex.ShouldBeTrue();
        detail.DefaultSortOrder.ShouldBe(CollectionSortOrder.PriceDesc);

        var bySlug = await _collectionService.GetCollectionBySlugAsync("SUMMER-SALE-2026");
        bySlug.ShouldNotBeNull();
        bySlug.Id.ShouldBe(collection.Id);
    }

    [Fact]
    public async Task ManualCollection_AddReorderRemove_PersistsFeaturedOrderAcrossBackofficeAndStorefront()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("UK Warehouse", "GB");
        data.AddServiceRegion(warehouse, "GB");
        var taxGroup = data.CreateTaxGroup("Standard", 20m);
        var productType = data.CreateProductType("Apparel", "apparel");

        var rootA = data.CreateProductRoot("Alpha Cap", taxGroup: taxGroup, productType: productType);
        rootA.RootUrl = "alpha-cap";
        var varA = data.CreateProduct("Alpha Cap - OS", rootA, price: 30m);
        data.CreateProductWarehouse(varA, warehouse, stock: 25, trackStock: true);

        var rootB = data.CreateProductRoot("Beta Jacket", taxGroup: taxGroup, productType: productType);
        rootB.RootUrl = "beta-jacket";
        var varB = data.CreateProduct("Beta Jacket - M", rootB, price: 120m);
        data.CreateProductWarehouse(varB, warehouse, stock: 10, trackStock: true);

        var rootC = data.CreateProductRoot("Gamma Scarf", taxGroup: taxGroup, productType: productType);
        rootC.RootUrl = "gamma-scarf";
        var varC = data.CreateProduct("Gamma Scarf - OS", rootC, price: 15m);
        data.CreateProductWarehouse(varC, warehouse, stock: 50, trackStock: true);
        await data.SaveChangesAsync();

        var created = await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = "Curated Lookbook",
            Slug = "curated-lookbook",
            DefaultSortOrder = CollectionSortOrder.Featured,
            CollectionType = CollectionType.Manual
        });
        created.Success.ShouldBeTrue();
        var collectionId = created.ResultObject!.Id;

        var added = await _collectionService.AddProductsToCollectionAsync(collectionId, [rootA.Id, rootB.Id, rootC.Id]);
        added.Success.ShouldBeTrue();
        added.ResultObject!.AffectedCount.ShouldBe(3);
        added.ResultObject.TotalProductCount.ShouldBe(3);

        // Reorder to C, A, B
        var reordered = await _collectionService.ReorderCollectionProductsAsync(collectionId, [rootC.Id, rootA.Id, rootB.Id]);
        reordered.Success.ShouldBeTrue();

        // Backoffice collection products page respects Featured order
        var backofficePage = await _collectionService.GetCollectionProductsAsync(new CollectionProductsQueryParameters
        {
            CollectionId = collectionId,
            SortOrder = CollectionSortOrder.Featured,
            Page = 1,
            PageSize = 10
        });
        backofficePage.ShouldNotBeNull();
        backofficePage.Items.Select(x => x.ProductRootId).ShouldBe([rootC.Id, rootA.Id, rootB.Id]);
        backofficePage.Items.Select(x => x.SortOrder).ShouldBe([0, 1, 2]);

        // IProductService.QueryProducts + QueryProductsSummary support ProductOrderBy.Featured
        var queryPage = await _productService.QueryProducts(new ProductQueryParameters
        {
            CollectionIds = [collectionId],
            OrderBy = ProductOrderBy.Featured,
            CurrentPage = 1,
            AmountPerPage = 10
        });
        queryPage.Items.Select(x => x.ProductRootId).ShouldBe([rootC.Id, rootA.Id, rootB.Id]);

        var summaryPage = await _productService.QueryProductsSummary(new ProductQueryParameters
        {
            CollectionIds = [collectionId],
            OrderBy = ProductOrderBy.Featured,
            CurrentPage = 1,
            AmountPerPage = 10
        });
        summaryPage.Items.Select(x => x.ProductRootId).ShouldBe([rootC.Id, rootA.Id, rootB.Id]);

        // Storefront Catalog honours collection DefaultSortOrder (Featured) when sortBy is omitted/default
        var storefrontMeta = await _storefrontCatalogService.GetCollectionAsync("curated-lookbook");
        storefrontMeta.ShouldNotBeNull();
        storefrontMeta.Slug.ShouldBe("curated-lookbook");
        storefrontMeta.DefaultSortOrder.ShouldBe(CollectionSortOrder.Featured);
        storefrontMeta.ProductCount.ShouldBe(3);

        var storefrontDefault = await _storefrontCatalogService.GetCollectionProductsAsync(
            "curated-lookbook",
            new CatalogQueryParameters { SortBy = "", Page = 1, PageSize = 10 });
        storefrontDefault.ShouldNotBeNull();
        storefrontDefault.Items.Select(x => x.Id).ShouldBe([rootC.Id, rootA.Id, rootB.Id]);

        // Explicit sortBy overrides DefaultSortOrder
        var storefrontPriceDesc = await _storefrontCatalogService.GetCollectionProductsAsync(
            "curated-lookbook",
            new CatalogQueryParameters { SortBy = "price-desc", Page = 1, PageSize = 10 });
        storefrontPriceDesc.ShouldNotBeNull();
        storefrontPriceDesc.Items.Select(x => x.Id).ShouldBe([rootB.Id, rootA.Id, rootC.Id]);

        // Updating product root metadata preserves Featured SortOrder
        var updateRoot = await _productService.UpdateProductRoot(rootA.Id, new UpdateProductRootDto
        {
            RootName = "Alpha Cap Updated",
            CollectionIds = [collectionId]
        });
        updateRoot.Success.ShouldBeTrue();

        var afterRootSave = await _collectionService.GetCollectionProductsAsync(new CollectionProductsQueryParameters
        {
            CollectionId = collectionId,
            SortOrder = CollectionSortOrder.Featured
        });
        afterRootSave!.Items.Select(x => x.ProductRootId).ShouldBe([rootC.Id, rootA.Id, rootB.Id]);

        // Removing a product updates membership count
        var removed = await _collectionService.RemoveProductsFromCollectionAsync(collectionId, [rootA.Id]);
        removed.Success.ShouldBeTrue();
        removed.ResultObject!.AffectedCount.ShouldBe(1);
        removed.ResultObject.TotalProductCount.ShouldBe(2);
    }

    [Fact]
    public async Task AutomatedCollection_MaterializesPreviewsRefreshesHandlesNotificationsAndConvertsToManual()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main Warehouse", "US");
        data.AddServiceRegion(warehouse, "US");
        var taxGroup = data.CreateTaxGroup("Standard", 10m);
        var apparelType = data.CreateProductType("Apparel", "apparel");

        var saleHoodie = data.CreateProductRoot("Winter Sale Hoodie", taxGroup: taxGroup, productType: apparelType);
        saleHoodie.Vendor = "Nordic Co";
        saleHoodie.RootUrl = "winter-sale-hoodie";
        data.AddWarehouseToProductRoot(saleHoodie, warehouse);
        var saleHoodieVar = data.CreateProduct("Winter Sale Hoodie - M", saleHoodie, price: 45m);
        saleHoodieVar.OnSale = true;
        saleHoodieVar.PreviousPrice = 80m;
        data.CreateProductWarehouse(saleHoodieVar, warehouse, stock: 12, trackStock: true);

        var fullPriceCoat = data.CreateProductRoot("Full Price Coat", taxGroup: taxGroup, productType: apparelType);
        fullPriceCoat.Vendor = "Nordic Co";
        fullPriceCoat.RootUrl = "full-price-coat";
        data.AddWarehouseToProductRoot(fullPriceCoat, warehouse);
        var coatVar = data.CreateProduct("Full Price Coat - L", fullPriceCoat, price: 180m);
        data.CreateProductWarehouse(coatVar, warehouse, stock: 5, trackStock: true);
        await data.SaveChangesAsync();

        var rules = new List<CollectionRule>
        {
            new() { Field = CollectionRuleField.OnSale, Operator = CollectionRuleOperator.Equals, Value = "true" },
            new() { Field = CollectionRuleField.InStock, Operator = CollectionRuleOperator.Equals, Value = "true" }
        };

        // Pre-save preview
        var preview = await _smartCollectionService.PreviewRulesAsync(CollectionRuleMatchMode.All, rules);
        preview.ValidationErrors.ShouldBeEmpty();
        preview.MatchingCount.ShouldBe(1);
        preview.SampleProducts.Single().ProductRootId.ShouldBe(saleHoodie.Id);

        // Create automated collection -> immediately materializes matching membership
        var created = await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = "In-Stock Sale",
            Slug = "in-stock-sale",
            CollectionType = CollectionType.Automated,
            RuleMatchMode = CollectionRuleMatchMode.All,
            Rules = rules,
            DefaultSortOrder = CollectionSortOrder.PriceAsc
        });
        created.Success.ShouldBeTrue();
        var smartId = created.ResultObject!.Id;

        var detail = await _collectionService.GetCollectionDetailAsync(smartId);
        detail.ShouldNotBeNull();
        detail.CollectionType.ShouldBe(CollectionType.Automated);
        detail.ProductCount.ShouldBe(1);
        detail.LastEvaluatedAtUtc.ShouldNotBeNull();

        // Manual add/remove are rejected for Automated collections, while Featured reorder is permitted
        (await _collectionService.AddProductsToCollectionAsync(smartId, [fullPriceCoat.Id])).Success.ShouldBeFalse();
        (await _collectionService.RemoveProductsFromCollectionAsync(smartId, [saleHoodie.Id])).Success.ShouldBeFalse();
        (await _collectionService.ReorderCollectionProductsAsync(smartId, [saleHoodie.Id])).Success.ShouldBeTrue();

        // Updating product's manual collections does NOT strip automated memberships
        var saveResult = await _productService.UpdateProductRoot(saleHoodie.Id, new UpdateProductRootDto
        {
            RootName = "Winter Sale Hoodie",
            CollectionIds = [] // no manual collections
        });
        saveResult.Success.ShouldBeTrue();

        var stillMember = await _collectionService.GetCollectionProductsAsync(new CollectionProductsQueryParameters { CollectionId = smartId });
        stillMember!.TotalItems.ShouldBe(1);
        stillMember.Items.Single().IsAutomatic.ShouldBeTrue();

        // Clone copies only Manual collections (not Automated; cloned product starts with ZeroStock = true so InStock rule doesn't match)
        var manualCollection = (await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = "Manual Picks",
            CollectionType = CollectionType.Manual
        })).ResultObject!;
        (await _collectionService.AddProductsToCollectionAsync(manualCollection.Id, [saleHoodie.Id])).Success.ShouldBeTrue();

        var cloneResult = await _catalogOpsService.CloneProductAsync(new CloneProductParameters
        {
            SourceProductRootId = saleHoodie.Id,
            NewRootName = "Cloned Hoodie"
        });
        cloneResult.Success.ShouldBeTrue();
        var clonedRootId = cloneResult.ResultObject!.Id;
        var clonedMemberships = await _fixture.DbContext.ProductRootCollections
            .AsNoTracking()
            .Where(x => x.ProductRootId == clonedRootId)
            .ToListAsync();
        clonedMemberships.Select(x => x.CollectionId).ShouldBe([manualCollection.Id]);

        var bulkResult = await _catalogOpsService.BulkEditProductsAsync(new BulkEditProductsParameters
        {
            Request = new BulkEditProductsDto
            {
                ProductRootIds = [fullPriceCoat.Id],
                AddCollectionIds = [smartId]
            }
        });
        bulkResult.Success.ShouldBeTrue();
        (await _collectionService.GetCollectionDetailAsync(smartId))!.ProductCount.ShouldBe(1);

        // Incremental sync notification handler removes product when stock hits 0
        (await _inventoryService.ReserveStockAsync(saleHoodieVar.Id, warehouse.Id, 12)).Success.ShouldBeTrue();
        var handler = new SmartCollectionSyncNotificationHandler(
            _smartCollectionService,
            _fixture.GetService<Umbraco.Cms.Persistence.EFCore.Scoping.IEFCoreScopeProvider<Merchello.Core.Data.MerchelloDbContext>>(),
            Mock.Of<ILogger<SmartCollectionSyncNotificationHandler>>());

        await handler.HandleAsync(
            new StockAdjustedNotification(saleHoodieVar.Id, warehouse.Id, 12, 0, "Sold out"),
            CancellationToken.None);

        (await _collectionService.GetCollectionDetailAsync(smartId))!.ProductCount.ShouldBe(0);

        // Put coat on sale and publish ProductSavedNotification -> handler adds coat automatically
        _fixture.DbContext.ChangeTracker.Clear();
        var trackedCoatVar = await _fixture.DbContext.Products.SingleAsync(p => p.Id == coatVar.Id);
        trackedCoatVar.OnSale = true;
        trackedCoatVar.PreviousPrice = 220m;
        await _fixture.DbContext.SaveChangesAsync();

        var trackedCoatRoot = await _fixture.DbContext.RootProducts.AsNoTracking().SingleAsync(r => r.Id == fullPriceCoat.Id);
        await handler.HandleAsync(new ProductSavedNotification(trackedCoatRoot), CancellationToken.None);
        (await _collectionService.GetCollectionDetailAsync(smartId))!.ProductCount.ShouldBe(1);

        // Periodic reconciliation job picks up out-of-band DB stock replenishment (bypassing notifications)
        _fixture.DbContext.ChangeTracker.Clear();
        var trackedWarehouseStock = await _fixture.DbContext.ProductWarehouses
            .SingleAsync(pw => pw.ProductId == saleHoodieVar.Id && pw.WarehouseId == warehouse.Id);
        trackedWarehouseStock.ReservedStock = 0;
        trackedWarehouseStock.Stock = 5;
        await _fixture.DbContext.SaveChangesAsync();

        var job = new SmartCollectionReconciliationJob(
            _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IRuntimeState>(r => r.Level == RuntimeLevel.Run),
            Mock.Of<IServerRoleAccessor>(s => s.CurrentServerRole == ServerRole.Single),
            Mock.Of<ISeedDataInstallationState>(s => s.IsInstalling == false),
            Mock.Of<ILogger<SmartCollectionReconciliationJob>>());

        var reconciledChanges = await job.RunReconciliationPassAsync();
        reconciledChanges.ShouldBeGreaterThanOrEqualTo(1);
        (await _collectionService.GetCollectionDetailAsync(smartId))!.ProductCount.ShouldBe(2);

        // Converting Automated -> Manual preserves existing memberships and flips IsAutomatic to false
        var converted = await _collectionService.UpdateCollectionAsync(new UpdateProductCollectionParameters
        {
            Id = smartId,
            Name = "In-Stock Sale (Now Manual)",
            Slug = "in-stock-sale",
            CollectionType = CollectionType.Manual,
            DefaultSortOrder = CollectionSortOrder.Featured
        });
        converted.Success.ShouldBeTrue();

        var manualPage = await _collectionService.GetCollectionProductsAsync(new CollectionProductsQueryParameters { CollectionId = smartId });
        manualPage!.TotalItems.ShouldBe(2);
        manualPage.Items.All(i => !i.IsAutomatic).ShouldBeTrue();
    }

    [Fact]
    public async Task MultiStoreScoping_IsolatesCollectionCountsMembershipMutationsAndPreview()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();

        var storeA = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store Alpha",
            StoreKey = "store-alpha",
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "US"
        })).ResultObject!;
        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store Beta",
            StoreKey = "store-beta",
            StoreCurrencyCode = "GBP",
            DefaultShippingCountry = "GB"
        })).ResultObject!;

        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Global Warehouse", "US");
        var taxGroup = data.CreateTaxGroup("Tax", 10m);
        var productType = data.CreateProductType("Goods", "goods");

        var rootA = data.CreateProductRoot("Alpha Exclusive", taxGroup: taxGroup, productType: productType);
        var varA = data.CreateProduct("Alpha Exclusive - 1", rootA, price: 50m);
        data.CreateProductWarehouse(varA, warehouse, stock: 10, trackStock: true);

        var rootB = data.CreateProductRoot("Beta Exclusive", taxGroup: taxGroup, productType: productType);
        var varB = data.CreateProduct("Beta Exclusive - 1", rootB, price: 50m);
        data.CreateProductWarehouse(varB, warehouse, stock: 10, trackStock: true);
        await data.SaveChangesAsync();

        (await multiStoreService.SetStoreProductsAsync(storeA.Id, true, [rootA.Id])).Success.ShouldBeTrue();
        (await multiStoreService.SetStoreProductsAsync(storeB.Id, true, [rootB.Id])).Success.ShouldBeTrue();

        var collection = (await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = "Shared Collection",
            CollectionType = CollectionType.Manual
        })).ResultObject!;

        // Under Store A scope, adding both rootA and rootB only adds rootA
        using (storeContext.BeginScope(storeA.Id))
        {
            var addResult = await _collectionService.AddProductsToCollectionAsync(collection.Id, [rootA.Id, rootB.Id]);
            addResult.Success.ShouldBeTrue();
            addResult.ResultObject!.AffectedCount.ShouldBe(1);

            var countsA = await _collectionService.GetProductCollectionsWithCounts();
            countsA.Single(c => c.Id == collection.Id).ProductCount.ShouldBe(1);

            var previewA = await _smartCollectionService.PreviewRulesAsync(
                CollectionRuleMatchMode.All,
                [new CollectionRule { Field = CollectionRuleField.Price, Operator = CollectionRuleOperator.Equals, Value = "50" }]);
            previewA.MatchingCount.ShouldBe(1);
            previewA.SampleProducts.Single().ProductRootId.ShouldBe(rootA.Id);
        }

        // Under Store B scope, Store A's product is not visible
        using (storeContext.BeginScope(storeB.Id))
        {
            var pageB = await _collectionService.GetCollectionProductsAsync(new CollectionProductsQueryParameters
            {
                CollectionId = collection.Id
            });
            pageB!.TotalItems.ShouldBe(0);
        }
    }

    [Fact]
    public async Task UpgradeCompatibility_LegacyNullSlugCollectionAndJoinRows_WorkAndBackfillIdempotently()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Legacy Warehouse", "GB");
        data.AddServiceRegion(warehouse, "GB");
        var taxGroup = data.CreateTaxGroup("Standard", 20m);
        var productType = data.CreateProductType("Legacy Type", "legacy-type");

        var root = data.CreateProductRoot("Legacy Widget", taxGroup: taxGroup, productType: productType);
        root.RootUrl = "legacy-widget";
        var variant = data.CreateProduct("Legacy Widget - 1", root, price: 25m);
        data.CreateProductWarehouse(variant, warehouse, stock: 10, trackStock: true);

        // Simulate pre-Phase-9 database row with NULL Slug, NULL timestamps, NULL RulesJson, default Manual/Featured
        var legacyId = Guid.NewGuid();
        var legacyCollection = new ProductCollection
        {
            Id = legacyId,
            Name = "Legacy Classics",
            Slug = null,
            Description = null,
            ImageMediaKey = null,
            PageTitle = null,
            MetaDescription = null,
            NoIndex = false,
            DefaultSortOrder = CollectionSortOrder.Featured,
            CollectionType = CollectionType.Manual,
            RuleMatchMode = CollectionRuleMatchMode.All,
            Rules = null,
            DateCreatedUtc = null,
            DateUpdatedUtc = null
        };
        _fixture.DbContext.ProductCollections.Add(legacyCollection);
        _fixture.DbContext.ProductRootCollections.Add(new ProductRootCollection
        {
            CollectionId = legacyId,
            ProductRootId = root.Id,
            SortOrder = 0,
            IsAutomatic = false
        });
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Pre-backfill reads & storefront lookup by computed slug must still work
        var listBefore = await _collectionService.GetProductCollectionsWithCounts();
        var legacyListItem = listBefore.Single(c => c.Id == legacyId);
        legacyListItem.Slug.ShouldBe("legacy-classics");
        legacyListItem.ProductCount.ShouldBe(1);

        var detailBefore = await _collectionService.GetCollectionDetailAsync(legacyId);
        detailBefore.ShouldNotBeNull();
        detailBefore.Slug.ShouldBe("legacy-classics");
        detailBefore.CollectionType.ShouldBe(CollectionType.Manual);

        var storefrontBefore = await _storefrontCatalogService.GetCollectionAsync("legacy-classics");
        storefrontBefore.ShouldNotBeNull();
        storefrontBefore.Id.ShouldBe(legacyId);

        var storefrontProducts = await _storefrontCatalogService.GetCollectionProductsAsync(
            "legacy-classics",
            new CatalogQueryParameters());
        storefrontProducts.ShouldNotBeNull();
        storefrontProducts.TotalItems.ShouldBe(1);
        storefrontProducts.Items.Single().Id.ShouldBe(root.Id);

        // Idempotent slug backfill populates persisted slugs once and does nothing on second run
        var firstBackfill = await _collectionService.BackfillMissingSlugsAsync();
        firstBackfill.ShouldBe(1);

        var secondBackfill = await _collectionService.BackfillMissingSlugsAsync();
        secondBackfill.ShouldBe(0);

        _fixture.DbContext.ChangeTracker.Clear();
        var persisted = await _fixture.DbContext.ProductCollections.SingleAsync(c => c.Id == legacyId);
        persisted.Slug.ShouldBe("legacy-classics");
    }

    [Fact]
    public async Task ReorderCollectionProducts_Page2Subset_PreservesPage1SlotPositions()
    {
        var data = _fixture.CreateDataBuilder();
        var taxGroup = data.CreateTaxGroup("Standard", 20m);
        var productType = data.CreateProductType("Apparel", "apparel");

        var roots = Enumerable.Range(1, 5)
            .Select(i =>
            {
                var r = data.CreateProductRoot($"Item {i}", taxGroup: taxGroup, productType: productType);
                r.RootUrl = $"item-{i}";
                data.CreateProduct($"Item {i} - Default", r, price: 10m * i);
                return r;
            })
            .ToList();
        await data.SaveChangesAsync();

        var created = await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = "Featured Catalog",
            CollectionType = CollectionType.Manual,
            DefaultSortOrder = CollectionSortOrder.Featured
        });
        created.Success.ShouldBeTrue();
        var colId = created.ResultObject!.Id;

        var added = await _collectionService.AddProductsToCollectionAsync(colId, roots.Select(r => r.Id));
        added.Success.ShouldBeTrue();

        // Simulate Page 2 reordering slots [3, 4] without submitting Page 1 slots [0, 1, 2]
        var reorderResult = await _collectionService.ReorderCollectionProductsAsync(colId, [roots[4].Id, roots[3].Id]);
        reorderResult.Success.ShouldBeTrue();

        var page = await _collectionService.GetCollectionProductsAsync(new CollectionProductsQueryParameters
        {
            CollectionId = colId,
            SortOrder = CollectionSortOrder.Featured,
            Page = 1,
            PageSize = 10
        });
        page.ShouldNotBeNull();
        page.Items.Select(i => i.ProductRootId).ToList().ShouldBe(
        [
            roots[0].Id,
            roots[1].Id,
            roots[2].Id,
            roots[4].Id,
            roots[3].Id
        ]);
    }

    [Fact]
    public async Task CreateAndUpdateCollection_RejectsDotSegmentSlugsAndNullRuleValuesWithoutThrowing()
    {
        foreach (var badSlug in new[] { ".", "..", "---", "_" })
        {
            var res = await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
            {
                Name = "Bad Slug Test",
                Slug = badSlug
            });
            res.Success.ShouldBeFalse($"Slug '{badSlug}' must be rejected.");
        }

        var nullRuleCreate = await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = "Null Rule Create",
            CollectionType = CollectionType.Automated,
            Rules = [null!, new CollectionRule { Field = CollectionRuleField.Tag, Operator = CollectionRuleOperator.Equals, Value = null! }]
        });
        nullRuleCreate.Success.ShouldBeFalse();

        var validManual = await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = "Manual To Invalid Auto",
            CollectionType = CollectionType.Manual
        });
        validManual.Success.ShouldBeTrue();

        var nullRuleUpdate = await _collectionService.UpdateCollectionAsync(new UpdateProductCollectionParameters
        {
            Id = validManual.ResultObject!.Id,
            Name = "Manual To Invalid Auto",
            CollectionType = CollectionType.Automated,
            Rules = [new CollectionRule { Field = CollectionRuleField.Tag, Operator = CollectionRuleOperator.Equals, Value = null! }]
        });
        nullRuleUpdate.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task SmartCollection_MixedTrackedZeroAndUntrackedWarehouse_EvaluatesInStockTrue()
    {
        var data = _fixture.CreateDataBuilder();
        var whTracked = data.CreateWarehouse("Tracked Warehouse", "GB");
        var whUnlimited = data.CreateWarehouse("Unlimited Warehouse", "GB");
        var taxGroup = data.CreateTaxGroup("Standard", 20m);
        var productType = data.CreateProductType("Goods", "goods");

        var root = data.CreateProductRoot("Always Available Item", taxGroup: taxGroup, productType: productType);
        root.RootUrl = "always-available";
        var variant = data.CreateProduct("Always Available - Default", root, price: 20m);
        data.AddWarehouseToProductRoot(root, whTracked, priorityOrder: 1);
        data.AddWarehouseToProductRoot(root, whUnlimited, priorityOrder: 2);
        data.CreateProductWarehouse(variant, whTracked, stock: 0, trackStock: true);
        data.CreateProductWarehouse(variant, whUnlimited, stock: 0, trackStock: false);
        await data.SaveChangesAsync();

        var preview = await _smartCollectionService.PreviewRulesAsync(
            CollectionRuleMatchMode.All,
            [new CollectionRule { Field = CollectionRuleField.InStock, Operator = CollectionRuleOperator.Equals, Value = "true" }]);

        preview.SampleProducts.Any(p => p.ProductRootId == root.Id).ShouldBeTrue();
    }

    [Fact]
    public async Task StorefrontCatalog_GetCollectionAsync_PrefersExactSlugOverName()
    {
        var first = await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = "Sale",
            Slug = "winter-sale"
        });
        first.Success.ShouldBeTrue();

        var second = await _collectionService.CreateCollectionAsync(new CreateProductCollectionParameters
        {
            Name = "Summer Deals",
            Slug = "sale"
        });
        second.Success.ShouldBeTrue();

        var matched = await _storefrontCatalogService.GetCollectionAsync("sale");
        matched.ShouldNotBeNull();
        matched.Id.ShouldBe(second.ResultObject!.Id);
    }
}
