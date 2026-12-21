using System.Text;
using Merchello.Core;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.BackInStock.Services;
using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.BackInStock.Services.Parameters;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Email.Models;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Factories;
using Merchello.Core.Localization.Services;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Search;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Cms.Core.Search;
using Umbraco.Cms.Core.Search.Querying;
using Umbraco.Cms.Core.Search.Querying.Faceting;
using Umbraco.Cms.Core.Search.Querying.Filtering;
using Umbraco.Cms.Core.Search.Querying.Sorting;
using Xunit;
using UmbracoSearchResult = Umbraco.Cms.Core.Search.Querying.SearchResult;

namespace Merchello.Tests.DataSync;

[Collection("Integration Tests")]
public class AuditBatchB20DataSyncSearchAndLocalizationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IDataSyncService _dataSyncService;
    private readonly IMerchelloMultiStoreService _multiStoreService;
    private readonly IStoreContext _storeContext;
    private readonly IShippingService _shippingService;
    private readonly ICatalogLocalizationService _localizationService;

    public AuditBatchB20DataSyncSearchAndLocalizationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _dataSyncService = _fixture.GetService<IDataSyncService>();
        _multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        _storeContext = _fixture.GetService<IStoreContext>();
        _shippingService = _fixture.GetService<IShippingService>();
        _localizationService = _fixture.GetService<ICatalogLocalizationService>();
    }

    [Fact]
    public async Task S09_05_CommittedSession_RejectsFurtherEdits_AndImportUsesCommittedSnapshot()
    {
        var csv = "First Name,Last Name,Email\nAlice,Smith,alice-b20@example.com\n";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var sessionRes = await _dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream,
            FileName = "customers.csv",
            EntityType = DataSyncEntityType.Customers,
            RequestedByUserId = "user-1",
            RequestedByUserName = "Admin"
        });
        sessionRes.Success.ShouldBeTrue();
        var sessionId = sessionRes.ResultObject!.Id;

        var commitRes = await _dataSyncService.CommitSessionAsync(sessionId, "user-1", "Admin");
        commitRes.Success.ShouldBeTrue();

        // All post-commit session mutation endpoints must reject edits
        var updateRes = await _dataSyncService.UpdateSessionAsync(sessionId, new UpdateDataSyncSessionDto
        {
            EntityType = DataSyncEntityType.Products
        });
        updateRes.Success.ShouldBeFalse();
        updateRes.Messages.ShouldContain(m => m.Message!.Contains("committed", StringComparison.OrdinalIgnoreCase));

        var patchRes = await _dataSyncService.PatchSessionCellsAsync(sessionId, new PatchDataSyncCellsDto
        {
            Overrides = [new DataSyncCellOverrideDto { RowNumber = 2, ColumnName = "Email", Value = "tampered@example.com" }]
        });
        patchRes.Success.ShouldBeFalse();
        patchRes.Messages.ShouldContain(m => m.Message!.Contains("committed", StringComparison.OrdinalIgnoreCase));

        var autoFixRes = await _dataSyncService.ApplyAutoFixAsync(sessionId, DataSyncAutoFixCodes.SynthesizeMissingEmails);
        autoFixRes.Success.ShouldBeFalse();
        autoFixRes.Messages.ShouldContain(m => m.Message!.Contains("committed", StringComparison.OrdinalIgnoreCase));

        // Session must still be Committed (never reverted to Validated)
        var reloadedSession = await _dataSyncService.GetSessionAsync(sessionId);
        reloadedSession.ShouldNotBeNull();
        reloadedSession.Status.ShouldBe(DataSyncSessionStatus.Committed);

        // Even if someone tampers with the session's CellOverridesJson in DB directly after commit,
        // the queued run must execute using the snapshot captured at commit time.
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var dbSession = await db.DataSyncSessions.FirstAsync(s => s.Id == sessionId);
                dbSession.CellOverridesJson = """[{"rowNumber":2,"columnName":"Email","value":"poisoned@example.com"}]""";
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var processed = await _dataSyncService.TryProcessNextQueuedRunAsync();
        processed.ShouldBeTrue();

        using (var scope = scopeProvider.CreateScope())
        {
            var emails = await scope.ExecuteWithContextAsync(async db =>
                await db.Customers.AsNoTracking().Select(c => c.Email).ToListAsync());
            scope.Complete();

            emails.ShouldContain("alice-b20@example.com");
            emails.ShouldNotContain("poisoned@example.com");
        }
    }

    [Fact]
    public async Task S09_06_MappingPresets_RejectForgedStorePrefix_AndEnforceRestrictedAllStoresFilter()
    {
        await _multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await _multiStoreService.GetDefaultStoreAsync())!;
        var storeB = (await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-presets",
            DisplayName = "Store B"
        })).ResultObject!;
        var storeC = (await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-c-presets",
            DisplayName = "Store C"
        })).ResultObject!;

        // Save legitimate presets in Default, Store B, and Store C
        using (_storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            var defaultSave = await _dataSyncService.SaveMappingPresetAsync(new SaveDataSyncMappingPresetDto
            {
                Name = "Default Preset",
                EntityType = DataSyncEntityType.Products,
                SourceAdapterAlias = "generic-csv",
                ColumnMappings = []
            });
            defaultSave.Success.ShouldBeTrue();

            // Forged store prefix name must be rejected
            var forgedSave = await _dataSyncService.SaveMappingPresetAsync(new SaveDataSyncMappingPresetDto
            {
                Name = $"s:{storeB.Id:N}|ForgedPreset",
                EntityType = DataSyncEntityType.Products,
                SourceAdapterAlias = "generic-csv",
                ColumnMappings = []
            });
            forgedSave.Success.ShouldBeFalse();
            forgedSave.Messages.ShouldContain(m => m.Message!.Contains("reserved store prefix", StringComparison.OrdinalIgnoreCase));
        }

        using (_storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            (await _dataSyncService.SaveMappingPresetAsync(new SaveDataSyncMappingPresetDto
            {
                Name = "Store B Preset",
                EntityType = DataSyncEntityType.Products,
                SourceAdapterAlias = "generic-csv",
                ColumnMappings = []
            })).Success.ShouldBeTrue();
        }

        using (_storeContext.BeginScope(storeC.Id, storeC.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            (await _dataSyncService.SaveMappingPresetAsync(new SaveDataSyncMappingPresetDto
            {
                Name = "Store C Preset",
                EntityType = DataSyncEntityType.Products,
                SourceAdapterAlias = "generic-csv",
                ColumnMappings = []
            })).Success.ShouldBeTrue();
        }

        // Restricted All-Stores user allowed ONLY Store B must not see Default or Store C presets
        using (_storeContext.BeginAllStoresScope())
        {
            _storeContext.SetAllowedStores([storeB.Id], includesDefaultStore: false);
            var restrictedPresets = await _dataSyncService.GetMappingPresetsAsync(DataSyncEntityType.Products);
            restrictedPresets.Select(p => p.Name).ShouldBe(["Store B Preset"]);
        }

        // Unrestricted All-Stores admin sees all three
        using (_storeContext.BeginAllStoresScope())
        {
            var allPresets = await _dataSyncService.GetMappingPresetsAsync(DataSyncEntityType.Products);
            allPresets.Select(p => p.Name).ShouldContain("Default Preset");
            allPresets.Select(p => p.Name).ShouldContain("Store B Preset");
            allPresets.Select(p => p.Name).ShouldContain("Store C Preset");
        }
    }

    [Fact]
    public async Task S09_07_ShippingService_HidesUnassignedStoreProducts_EvenWhenWarehouseIsShared()
    {
        var storeB = (await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-ship",
            DisplayName = "Store B Shipping"
        })).ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Shared Warehouse", "US");
        builder.AddServiceRegion(warehouse, "US");
        builder.CreateShippingOption("Standard US", warehouse, fixedCost: 9.99m);
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);

        var rootA = builder.CreateProductRoot("Store A Exclusive Widget", taxGroup);
        var variantA = builder.CreateProduct("Store A Exclusive Variant", rootA, 50m);
        builder.AddWarehouseToProductRoot(rootA, warehouse);
        builder.CreateProductWarehouse(variantA, warehouse, stock: 25, trackStock: true);

        var rootB = builder.CreateProductRoot("Store B Allowed Widget", taxGroup);
        var variantB = builder.CreateProduct("Store B Allowed Variant", rootB, 40m);
        builder.AddWarehouseToProductRoot(rootB, warehouse);
        builder.CreateProductWarehouse(variantB, warehouse, stock: 12, trackStock: true);
        await builder.SaveChangesAsync();

        // Store B shares the same warehouse, but its catalog is restricted to rootB only
        (await _multiStoreService.SetStoreProductsAsync(storeB.Id, restrictCatalogToAssignedProducts: true, [rootB.Id])).Success.ShouldBeTrue();
        (await _multiStoreService.SetStoreWarehousesAsync(storeB.Id, restrictWarehousesToAssigned: true, [warehouse.Id])).Success.ShouldBeTrue();

        using (_storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var fulfillmentA = await _shippingService.GetFulfillmentOptionsForProductAsync(variantA.Id, "US");
            fulfillmentA.CanAddToOrder.ShouldBeFalse();
            fulfillmentA.BlockedReason.ShouldBe("Product not found");
            fulfillmentA.AvailableStock.ShouldBe(0);

            var defaultWhA = await _shippingService.GetDefaultFulfillingWarehouseAsync(variantA.Id);
            defaultWhA.CanAddToOrder.ShouldBeFalse();
            defaultWhA.BlockedReason.ShouldBe("Product not found");
            defaultWhA.FulfillingWarehouse.ShouldBeNull();

            var shippingOptsA = await _shippingService.GetShippingOptionsForProductAsync(variantA.Id, "US");
            shippingOptsA.CanShipToLocation.ShouldBeFalse();
            shippingOptsA.Message.ShouldBe("Product not found");

            // Store B's own product still works normally
            var fulfillmentB = await _shippingService.GetFulfillmentOptionsForProductAsync(variantB.Id, "US");
            fulfillmentB.CanAddToOrder.ShouldBeTrue();
            fulfillmentB.AvailableStock.ShouldBe(12);
        }
    }

    [Fact]
    public async Task S09_08_BackInStockProcessRestock_RespectsAllowedStoreIdsInAllStoresScope()
    {
        await _multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await _multiStoreService.GetDefaultStoreAsync())!;
        var storeB = (await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-bis",
            DisplayName = "Store B BIS"
        })).ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);
        var root = builder.CreateProductRoot("Restocked Jacket", taxGroup);
        var variant = builder.CreateProduct("Restocked Jacket - M", root, 80m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(variant, warehouse, stock: 10, trackStock: true);
        await builder.SaveChangesAsync();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var storeSettingsService = _fixture.GetService<IMerchelloStoreSettingsService>();

        // Seed active waitlist subscriptions in both stores (BackInStock is enabled by default in ServiceTestFixture)
        var subStoreA = new BackInStockSubscription
        {
            Id = Guid.NewGuid(),
            StoreId = defaultStore.Id,
            ProductRootId = root.Id,
            ProductId = variant.Id,
            Email = "store-a@example.com",
            NormalizedEmail = "store-a@example.com",
            Status = BackInStockSubscriptionStatus.Active,
            UnsubscribeNonce = "nonce-a",
            DateCreatedUtc = DateTime.UtcNow.AddHours(-1)
        };
        var subStoreB = new BackInStockSubscription
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            ProductRootId = root.Id,
            ProductId = variant.Id,
            Email = "store-b@example.com",
            NormalizedEmail = "store-b@example.com",
            Status = BackInStockSubscriptionStatus.Active,
            UnsubscribeNonce = "nonce-b",
            DateCreatedUtc = DateTime.UtcNow.AddHours(-1)
        };
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.BackInStockSubscriptions.AddRange(subStoreA, subStoreB);
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var notifiedEmails = new List<string>();
        var notifierMock = new Mock<IMerchelloNotificationPublisher>();
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<BackInStockNotification>(), It.IsAny<CancellationToken>()))
            .Callback<BackInStockNotification, CancellationToken>((n, _) =>
            {
                notifiedEmails.Add(n.CustomerEmail);
                n.State["BackInStockHandled"] = true;
            })
            .Returns(Task.CompletedTask);

        var bisService = new BackInStockService(
            scopeProvider,
            _fixture.GetService<Core.BackInStock.Factories.BackInStockSubscriptionFactory>(),
            storeSettingsService,
            notifierMock.Object,
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IDataProtectionProvider>(),
            NullLogger<BackInStockService>.Instance,
            storeContext: _storeContext,
            multiStoreService: _multiStoreService);

        // Restricted All-Stores scope allowing ONLY Store B
        using (_storeContext.BeginAllStoresScope())
        {
            _storeContext.SetAllowedStores([storeB.Id], includesDefaultStore: false);
            var notifiedCount = await bisService.ProcessRestockNotificationsAsync();
            notifiedCount.ShouldBe(1);
        }

        notifiedEmails.ShouldBe(["store-b@example.com"]);

        // Store A subscription must remain untouched (Active)
        using (var scope = scopeProvider.CreateScope())
        {
            var statuses = await scope.ExecuteWithContextAsync(async db =>
                await db.BackInStockSubscriptions.AsNoTracking()
                    .ToDictionaryAsync(s => s.Id, s => s.Status));
            scope.Complete();

            statuses[subStoreA.Id].ShouldBe(BackInStockSubscriptionStatus.Active);
            statuses[subStoreB.Id].ShouldBe(BackInStockSubscriptionStatus.Notified);
        }
    }

    [Fact]
    public async Task S09_09_UmbracoSearch_ExcludesSupplierSku_PostFiltersStaleStoreHits_AndCapsQueryLength()
    {
        var storeB = (await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-search",
            DisplayName = "Store B Search"
        })).ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);

        var rootAllowed = builder.CreateProductRoot("Allowed Kayak", taxGroup);
        var varAllowed = builder.CreateProduct("Allowed Kayak - Blue", rootAllowed, 499m);
        varAllowed.Sku = "PUB-SKU-01";
        varAllowed.Gtin = "0123456789012";
        varAllowed.SupplierSku = "SECRET-VENDOR-COST-CODE-999";
        builder.AddWarehouseToProductRoot(rootAllowed, warehouse);
        builder.CreateProductWarehouse(varAllowed, warehouse, stock: 5, trackStock: true);

        var rootDisallowed = builder.CreateProductRoot("Unassigned Kayak", taxGroup);
        var varDisallowed = builder.CreateProduct("Unassigned Kayak - Red", rootDisallowed, 599m);
        varDisallowed.Sku = "OTHER-SKU-02";
        builder.AddWarehouseToProductRoot(rootDisallowed, warehouse);
        builder.CreateProductWarehouse(varDisallowed, warehouse, stock: 5, trackStock: true);
        await builder.SaveChangesAsync();

        // 1. Document builder must NEVER index SupplierSku
        var docBuilder = new MerchelloProductIndexDocumentBuilder();
        var (_, fields) = docBuilder.Build(
            rootAllowed,
            translations: null,
            explodedBundleInStockWarehouses: new Dictionary<Guid, HashSet<Guid>>(),
            salesCount: 0,
            averageRating: null,
            reviewCount: 0,
            featuredSortOrder: 0);
        var skuField = fields.Single(f => f.FieldName == MerchelloSearchFieldNames.Sku);
        skuField.Value.Keywords!.ShouldContain("PUB-SKU-01");
        skuField.Value.Keywords!.ShouldContain("0123456789012");
        skuField.Value.Keywords!.ShouldNotContain("SECRET-VENDOR-COST-CODE-999");
        skuField.Value.TextsR1!.ShouldNotContain("SECRET-VENDOR-COST-CODE-999");

        // 2. Restrict Store B catalog to rootAllowed only, but simulate stale index returning BOTH roots
        (await _multiStoreService.SetStoreProductsAsync(storeB.Id, restrictCatalogToAssignedProducts: true, [rootAllowed.Id])).Success.ShouldBeTrue();

        string? capturedSearchQuery = null;
        string? capturedSuggestPrefix = null;
        var searcherMock = new Mock<ISearcher>();
        searcherMock
            .Setup(s => s.SearchAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<IEnumerable<Filter>?>(),
                It.IsAny<IEnumerable<Facet>?>(),
                It.IsAny<IEnumerable<Sorter>?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<AccessContext?>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string? q, IEnumerable<Filter>? _, IEnumerable<Facet>? _, IEnumerable<Sorter>? _, string? _, string? _, AccessContext? _, int _, int _, int maxSuggestions, CancellationToken _) =>
            {
                if (maxSuggestions == 0 && capturedSearchQuery == null)
                {
                    capturedSearchQuery = q;
                }
                else if (q != null)
                {
                    capturedSuggestPrefix = q;
                }

                return new UmbracoSearchResult(
                    Total: 2,
                    Documents:
                    [
                        new Document(rootDisallowed.Id, UmbracoObjectTypes.Unknown),
                        new Document(rootAllowed.Id, UmbracoObjectTypes.Unknown)
                    ],
                    Facets: []);
            });

        var provider = new UmbracoSearchProvider(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            NullLogger<UmbracoSearchProvider>.Instance,
            docBuilder,
            fallbackSearcher: searcherMock.Object,
            multiStoreService: _multiStoreService);

        var longQuery = new string('k', 500);
        var searchResult = await provider.SearchAsync(new SearchQuery
        {
            Query = longQuery,
            StoreId = storeB.Id,
            Page = 1,
            PageSize = 10
        });

        capturedSearchQuery.ShouldNotBeNull();
        capturedSearchQuery!.Length.ShouldBe(256);
        searchResult.Hits.Select(h => h.ProductRootId).ShouldBe([rootAllowed.Id]);
        searchResult.TotalCount.ShouldBe(1);

        // Also test custom metric ordering path (BestSelling in multi-store mode)
        var bestSellingResult = await provider.SearchAsync(new SearchQuery
        {
            Query = "kayak",
            StoreId = storeB.Id,
            SortBy = SearchSortOptions.BestSelling,
            Page = 1,
            PageSize = 10
        });
        bestSellingResult.Hits.Select(h => h.ProductRootId).ShouldBe([rootAllowed.Id]);
        bestSellingResult.TotalCount.ShouldBe(1);

        // SuggestAsync must also cap prefix length at 256 chars
        var longPrefix = new string('a', 400);
        var suggestions = await provider.SuggestAsync(longPrefix, maxResults: 5, storeId: storeB.Id);
        capturedSuggestPrefix.ShouldNotBeNull();
        capturedSuggestPrefix!.Length.ShouldBe(256);
        suggestions.ShouldBe(["Allowed Kayak"]);
    }

    [Fact]
    public async Task S03_07_CatalogLocalization_BlocksCrossProductOptions_ValidatesParents_CanonicalizesCulture_AndBatchCaches()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var collection1 = builder.CreateProductCollection("Apparel");
        var collection2 = builder.CreateProductCollection("Footwear");

        var optionAId = Guid.NewGuid();
        var optionAValueId = Guid.NewGuid();
        var rootA = builder.CreateProductRoot("Product A", taxGroup);
        rootA.ProductOptions.Add(new ProductOption
        {
            Id = optionAId,
            Name = "Color",
            ProductOptionValues = [new ProductOptionValue { Id = optionAValueId, Name = "Red" }]
        });

        var optionBId = Guid.NewGuid();
        var optionBValueId = Guid.NewGuid();
        var rootB = builder.CreateProductRoot("Product B", taxGroup);
        rootB.ProductOptions.Add(new ProductOption
        {
            Id = optionBId,
            Name = "Size",
            ProductOptionValues = [new ProductOptionValue { Id = optionBValueId, Name = "Large" }]
        });
        await builder.SaveChangesAsync();

        // 1. Cross-product option ID squatting must be rejected
        var squatOption = await _localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = rootB.Id,
            Culture = "fr-FR",
            RootName = "Produit B",
            OptionTranslations = [new OptionTranslationItemDto { ProductOptionId = optionAId, Name = "Poisoned" }]
        });
        squatOption.Success.ShouldBeFalse();
        squatOption.Messages.ShouldContain(m => m.Message!.Contains("do not belong", StringComparison.OrdinalIgnoreCase));

        var squatValue = await _localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = rootB.Id,
            Culture = "fr-FR",
            RootName = "Produit B",
            OptionValueTranslations = [new OptionValueTranslationItemDto { ProductOptionValueId = optionAValueId, Name = "Poisoned" }]
        });
        squatValue.Success.ShouldBeFalse();
        squatValue.Messages.ShouldContain(m => m.Message!.Contains("do not belong", StringComparison.OrdinalIgnoreCase));

        // Legitimate save for Product A succeeds cleanly, even with duplicate option ID entries deduplicated
        var legitSave = await _localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = rootA.Id,
            Culture = "da_dk", // underscore + lowercase -> canonicalized to "da-DK"
            RootName = "Produkt A",
            OptionTranslations =
            [
                new OptionTranslationItemDto { ProductOptionId = optionAId, Name = "Farve 1" },
                new OptionTranslationItemDto { ProductOptionId = optionAId, Name = "Farve" }
            ],
            OptionValueTranslations =
            [
                new OptionValueTranslationItemDto { ProductOptionValueId = optionAValueId, Name = "Rød" }
            ]
        });
        legitSave.Success.ShouldBeTrue();
        legitSave.ResultObject!.Culture.ShouldBe("da-DK");
        legitSave.ResultObject.OptionTranslations.ShouldHaveSingleItem().Name.ShouldBe("Farve");

        // Saving again with different casing updates the same canonical "da-DK" row (no duplicate on SQLite)
        var caseUpdate = await _localizationService.SaveProductRootTranslationAsync(new ProductRootTranslationDto
        {
            ProductRootId = rootA.Id,
            Culture = "DA-dk",
            RootName = "Produkt A Opdateret"
        });
        caseUpdate.Success.ShouldBeTrue();
        (await _localizationService.GetTranslatedCulturesForProductRootAsync(rootA.Id)).ShouldBe(["da-DK"]);
        (await _localizationService.GetProductRootTranslationAsync(rootA.Id, "da-dk"))!.RootName.ShouldBe("Produkt A Opdateret");

        // 2. Non-existent parent entities must return clean CrudResult errors (not FK exceptions)
        (await _localizationService.SaveCollectionTranslationAsync(new SimpleEntityTranslationDto
        {
            EntityId = Guid.NewGuid(),
            Culture = "fr-FR",
            Name = "Ghost"
        })).Success.ShouldBeFalse();

        (await _localizationService.SaveFilterTranslationAsync(new SimpleEntityTranslationDto
        {
            EntityId = Guid.NewGuid(),
            Culture = "fr-FR",
            Name = "Ghost"
        })).Success.ShouldBeFalse();

        (await _localizationService.SaveShippingOptionTranslationAsync(new SimpleEntityTranslationDto
        {
            EntityId = Guid.NewGuid(),
            Culture = "fr-FR",
            Name = "Ghost"
        })).Success.ShouldBeFalse();

        (await _localizationService.SaveEmailTranslationAsync(new EmailConfigurationTranslationDto
        {
            EmailConfigurationId = Guid.NewGuid(),
            Culture = "fr-FR",
            SubjectExpression = "Ghost"
        })).Success.ShouldBeFalse();

        // 3. Deterministic neutral fallback: exact "en" wins over "en-GB" / "en-US" when requesting "en-AU"
        (await _localizationService.SaveCollectionTranslationAsync(new SimpleEntityTranslationDto
        {
            EntityId = collection1.Id,
            Culture = "en-US",
            Name = "Apparel US"
        })).Success.ShouldBeTrue();
        (await _localizationService.SaveCollectionTranslationAsync(new SimpleEntityTranslationDto
        {
            EntityId = collection1.Id,
            Culture = "en-GB",
            Name = "Apparel GB"
        })).Success.ShouldBeTrue();
        (await _localizationService.SaveCollectionTranslationAsync(new SimpleEntityTranslationDto
        {
            EntityId = collection1.Id,
            Culture = "en",
            Name = "Apparel Neutral"
        })).Success.ShouldBeTrue();
        (await _localizationService.SaveCollectionTranslationAsync(new SimpleEntityTranslationDto
        {
            EntityId = collection2.Id,
            Culture = "en-GB",
            Name = "Footwear GB"
        })).Success.ShouldBeTrue();

        var fallbackSingle = await _localizationService.GetCollectionTranslationAsync(collection1.Id, "en-AU");
        fallbackSingle.ShouldNotBeNull();
        fallbackSingle.Culture.ShouldBe("en");
        fallbackSingle.Name.ShouldBe("Apparel Neutral");

        // 4. Batch collection lookup + cache population & invalidation
        var batch = await _localizationService.GetCollectionTranslationsAsync([collection1.Id, collection2.Id], "en-AU");
        batch.Count.ShouldBe(2);
        batch[collection1.Id].Name.ShouldBe("Apparel Neutral");
        batch[collection2.Id].Name.ShouldBe("Footwear GB");

        // Verify cache invalidates cleanly when updated
        (await _localizationService.SaveCollectionTranslationAsync(new SimpleEntityTranslationDto
        {
            EntityId = collection1.Id,
            Culture = "en",
            Name = "Apparel Neutral Updated"
        })).Success.ShouldBeTrue();

        var batchAfterUpdate = await _localizationService.GetCollectionTranslationsAsync([collection1.Id, collection2.Id], "en-AU");
        batchAfterUpdate[collection1.Id].Name.ShouldBe("Apparel Neutral Updated");
    }
}
