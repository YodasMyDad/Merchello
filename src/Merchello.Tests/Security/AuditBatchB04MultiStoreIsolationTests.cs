using Merchello.Controllers;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Upgrade.Dtos;
using Merchello.Core.Upgrade.Services.Interfaces;
using Merchello.Core.Warehouses.Services;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Security;

[Collection("Integration Tests")]
public class AuditBatchB04MultiStoreIsolationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB04MultiStoreIsolationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private static (IUser User, IBackOfficeSecurityAccessor SecurityAccessor) CreateMockBackOfficeUser(string name = "store-b-manager")
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns(name);
        user.SetupGet(u => u.Name).Returns(name);

        var backOfficeSecurity = new Mock<IBackOfficeSecurity>();
        backOfficeSecurity.SetupGet(s => s.CurrentUser).Returns(user.Object);

        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(backOfficeSecurity.Object);
        return (user.Object, accessor.Object);
    }

    [Fact]
    public async Task S02_01_NonAdminRestrictedUser_ForbiddenOnTenantBoundaryMutations_AndWildcardDomainConflictsBlocked()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var productA = dataBuilder.CreateProduct("Store A Secret", dataBuilder.CreateProductRoot("Store A Secret Root"), price: 25m);
        var warehouseA = dataBuilder.CreateWarehouse("Warehouse A");
        await dataBuilder.SaveChangesAsync();

        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b",
            StoreCurrencyCode = "USD",
            Hostname = "store-b.example.com"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;

        var defaultStore = await multiStoreService.GetDefaultStoreAsync();
        defaultStore.ShouldNotBeNull();

        // Restrict Store B catalog & warehouses (assigning nothing to Store B, assigning productA to default store)
        (await multiStoreService.SetStoreProductsAsync(defaultStore.Id, true, [productA.ProductRootId])).Success.ShouldBeTrue();
        (await multiStoreService.SetStoreProductsAsync(storeB.Id, true, [])).Success.ShouldBeTrue();
        (await multiStoreService.SetStoreWarehousesAsync(storeB.Id, true, [])).Success.ShouldBeTrue();

        var (nonAdminUser, accessor) = CreateMockBackOfficeUser("store-b-only");
        var perms = new Mock<IMerchelloPermissionEvaluator>();
        perms.Setup(p => p.IsAdministrator(nonAdminUser)).Returns(false);
        perms.Setup(p => p.HasStoreAccess(nonAdminUser, It.IsAny<MerchelloStore>()))
            .Returns((IUser _, MerchelloStore s) => s.Id == storeB.Id);

        var controller = new StoresApiController(
            multiStoreService,
            perms.Object,
            accessor,
            _fixture.GetService<ICurrencyService>());

        // Non-admin CANNOT create a shadow store, archive a store, hijack domains, or lift catalog/warehouse isolation
        (await controller.CreateStore(new CreateStoreDto
        {
            DisplayName = "Shadow",
            StoreKey = "shadow",
            StoreCurrencyCode = "USD",
            Hostname = "store-a.example.com",
            PathPrefix = "/checkout"
        })).ShouldBeOfType<ForbidResult>();

        (await controller.ArchiveStore(storeB.Id)).ShouldBeOfType<ForbidResult>();

        (await controller.SetStoreDomains(storeB.Id,
        [
            new StoreDomainInputDto { Hostname = "", PathPrefix = "/checkout", IsPrimary = true }
        ])).ShouldBeOfType<ForbidResult>();

        (await controller.SetStoreCatalog(storeB.Id, new UpdateStoreCatalogDto
        {
            RestrictCatalogToAssignedProducts = false,
            ProductRootIds = []
        })).ShouldBeOfType<ForbidResult>();

        (await controller.SetStoreWarehouses(storeB.Id, new UpdateStoreWarehousesDto
        {
            RestrictWarehousesToAssigned = false,
            WarehouseIds = []
        })).ShouldBeOfType<ForbidResult>();

        // Non-admin CANNOT attach Store A's exclusive product to Store B via UpdateProductStores
        (await controller.UpdateProductStores(productA.ProductRootId, new UpdateProductStoresDto
        {
            StoreIds = [storeB.Id]
        })).ShouldBeOfType<ForbidResult>();

        // Wildcard '*' and blank hostname with same path prefix MUST conflict in HasDomainConflict
        var eu1 = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "EU One",
            StoreKey = "eu-one",
            StoreCurrencyCode = "EUR",
            Hostname = "*",
            PathPrefix = "/eu/"
        });
        eu1.Success.ShouldBeTrue();

        var eu2 = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "EU Two",
            StoreKey = "eu-two",
            StoreCurrencyCode = "EUR",
            Hostname = "",
            PathPrefix = "eu"
        });
        eu2.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task S02_03_RestrictedAllStoresScope_ComputesUnionOfAllowedStores_AndExcludesUnauthorizedStore()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var productService = _fixture.GetService<IProductService>();
        var collectionService = _fixture.GetService<IProductCollectionService>();
        var warehouseService = _fixture.GetService<IWarehouseService>();
        var shippingOptionService = _fixture.GetService<IShippingOptionService>();
        var capturedCacheKeys = new List<string>();
        var locationsCacheMock = new Mock<ICacheService>();
        locationsCacheMock
            .Setup(c => c.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<IReadOnlyCollection<Core.Warehouses.Models.CountryAvailability>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((
                string key,
                Func<CancellationToken, Task<IReadOnlyCollection<Core.Warehouses.Models.CountryAvailability>>> factory,
                TimeSpan? _,
                IEnumerable<string>? _,
                CancellationToken ct) =>
            {
                capturedCacheKeys.Add(key);
                return factory(ct);
            });
        var locationsService = new LocationsService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ILocalityCatalog>(),
            locationsCacheMock.Object,
            storeContext,
            multiStoreService);

        var dataBuilder = _fixture.CreateDataBuilder();
        var collection = dataBuilder.CreateProductCollection("Shared Collection");
        var rootA = dataBuilder.CreateProductRoot("Alpha Exclusive");
        rootA.Collections.Add(collection);
        var prodA = dataBuilder.CreateProduct("Alpha Variant", rootA, price: 10m);

        var rootB = dataBuilder.CreateProductRoot("Beta Exclusive");
        rootB.Collections.Add(collection);
        var prodB = dataBuilder.CreateProduct("Beta Variant", rootB, price: 20m);

        var rootC = dataBuilder.CreateProductRoot("Gamma Exclusive");
        rootC.Collections.Add(collection);
        var prodC = dataBuilder.CreateProduct("Gamma Variant", rootC, price: 30m);

        var whA = dataBuilder.CreateWarehouse("Warehouse Alpha");
        whA.SetServiceRegions([new Core.Warehouses.Models.WarehouseServiceRegion { CountryCode = "JP", IsExcluded = false }]);
        var whB = dataBuilder.CreateWarehouse("Warehouse Beta");
        whB.SetServiceRegions([new Core.Warehouses.Models.WarehouseServiceRegion { CountryCode = "GB", IsExcluded = false }]);
        var whC = dataBuilder.CreateWarehouse("Warehouse Gamma");
        whC.SetServiceRegions([new Core.Warehouses.Models.WarehouseServiceRegion { CountryCode = "DE", IsExcluded = false }]);

        var optA = dataBuilder.CreateShippingOption("Alpha Ship", whA, fixedCost: 5m);
        var optB = dataBuilder.CreateShippingOption("Beta Ship", whB, fixedCost: 6m);
        var optC = dataBuilder.CreateShippingOption("Gamma Ship", whC, fixedCost: 7m);
        await dataBuilder.SaveChangesAsync();

        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters { DisplayName = "Store B", StoreKey = "b04-b", StoreCurrencyCode = "GBP" })).ResultObject!;
        var storeC = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters { DisplayName = "Store C", StoreKey = "b04-c", StoreCurrencyCode = "EUR" })).ResultObject!;
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;

        await multiStoreService.SetStoreProductsAsync(storeA.Id, true, [rootA.Id]);
        await multiStoreService.SetStoreProductsAsync(storeB.Id, true, [rootB.Id]);
        await multiStoreService.SetStoreProductsAsync(storeC.Id, true, [rootC.Id]);

        await multiStoreService.SetStoreWarehousesAsync(storeA.Id, true, [whA.Id]);
        await multiStoreService.SetStoreWarehousesAsync(storeB.Id, true, [whB.Id]);
        await multiStoreService.SetStoreWarehousesAsync(storeC.Id, true, [whC.Id]);

        // Enter restricted All Stores mode (access to Store B + Store C only; Store A excluded)
        storeContext.SetStore(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true, isAllStoresScope: true);
        storeContext.SetAllowedStores([storeB.Id, storeC.Id], includesDefaultStore: false);

        try
        {
            var products = await productService.QueryProducts(new ProductQueryParameters { AmountPerPage = 50 });
            products.Items.Select(p => p.Id).ShouldContain(prodB.Id);
            products.Items.Select(p => p.Id).ShouldContain(prodC.Id);
            products.Items.Select(p => p.Id).ShouldNotContain(prodA.Id);

            var summary = await productService.QueryProductsSummary(new ProductQueryParameters { AmountPerPage = 50 });
            summary.Items.Select(p => p.ProductRootId).ShouldContain(rootB.Id);
            summary.Items.Select(p => p.ProductRootId).ShouldContain(rootC.Id);
            summary.Items.Select(p => p.ProductRootId).ShouldNotContain(rootA.Id);

            (await productService.GetProductRootWithDetails(rootA.Id)).ShouldBeNull();
            (await productService.GetProductRootWithDetails(rootB.Id)).ShouldNotBeNull();
            (await productService.GetProductRootWithDetails(rootC.Id)).ShouldNotBeNull();

            var collections = await collectionService.GetProductCollectionsWithCounts();
            collections.Single(c => c.Id == collection.Id).ProductCount.ShouldBe(2);

            var warehouses = await warehouseService.GetWarehouses();
            warehouses.Select(w => w.Id).ShouldContain(whB.Id);
            warehouses.Select(w => w.Id).ShouldContain(whC.Id);
            warehouses.Select(w => w.Id).ShouldNotContain(whA.Id);

            var options = await shippingOptionService.GetAllAsync();
            options.Select(o => o.Id).ShouldContain(optB.Id);
            options.Select(o => o.Id).ShouldContain(optC.Id);
            options.Select(o => o.Id).ShouldNotContain(optA.Id);

            var countries = await locationsService.GetAvailableCountriesAsync(new GetAvailableCountriesParameters());
            countries.Select(c => c.Code).ShouldContain("GB");
            countries.Select(c => c.Code).ShouldContain("DE");
            countries.Select(c => c.Code).ShouldNotContain("JP");
            capturedCacheKeys.ShouldContain(k => k.StartsWith("merchello:AvailableCountries:subset:", StringComparison.Ordinal));
            capturedCacheKeys.ShouldNotContain("merchello:AvailableCountries");
        }
        finally
        {
            storeContext.SetStore(storeA.Id, storeA.StoreKey, isDefaultStore: true, isMultiStoreActive: false, isAllStoresScope: false);
            storeContext.SetAllowedStores(null);
        }
    }

    [Fact]
    public async Task S02_05_NonAdmin_CannotBypassStoreCatalogIsolationViaIgnoreStoreCatalogFilter()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var productService = _fixture.GetService<IProductService>();

        var dataBuilder = _fixture.CreateDataBuilder();
        var rootA = dataBuilder.CreateProductRoot("Store A Only");
        dataBuilder.CreateProduct("Store A Variant", rootA, price: 15m);
        var rootB = dataBuilder.CreateProductRoot("Store B Only");
        dataBuilder.CreateProduct("Store B Variant", rootB, price: 25m);
        await dataBuilder.SaveChangesAsync();

        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "b05-store-b",
            StoreCurrencyCode = "USD"
        })).ResultObject!;
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;

        await multiStoreService.SetStoreProductsAsync(storeA.Id, true, [rootA.Id]);
        await multiStoreService.SetStoreProductsAsync(storeB.Id, true, [rootB.Id]);

        var (nonAdminUser, nonAdminAccessor) = CreateMockBackOfficeUser("catalog-reader");
        var (adminUser, adminAccessor) = CreateMockBackOfficeUser("admin");

        var perms = new Mock<IMerchelloPermissionEvaluator>();
        perms.Setup(p => p.IsAdministrator(nonAdminUser)).Returns(false);
        perms.Setup(p => p.IsAdministrator(adminUser)).Returns(true);

        ProductsApiController BuildController(IBackOfficeSecurityAccessor accessor) => new(
            productService,
            _fixture.GetService<IProductTypeService>(),
            _fixture.GetService<IProductCollectionService>(),
            Mock.Of<IGoogleShoppingCategoryService>(),
            _fixture.GetService<IShippingService>(),
            Mock.Of<IContentTypeService>(),
            Mock.Of<IDataTypeService>(),
            Options.Create(new MerchelloSettings()),
            permissionEvaluator: perms.Object,
            backOfficeSecurityAccessor: accessor);

        storeContext.SetStore(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true);
        try
        {
            // Non-admin passing ignoreStoreCatalogFilter=true MUST still be confined to Store B
            var nonAdminResult = await BuildController(nonAdminAccessor).GetProducts(
                new ProductQueryDto { IgnoreStoreCatalogFilter = true, PageSize = 50 },
                CancellationToken.None);
            nonAdminResult.Items.Select(i => i.ProductRootId).ShouldBe([rootB.Id]);

            // Administrator passing ignoreStoreCatalogFilter=true CAN see all products
            var adminResult = await BuildController(adminAccessor).GetProducts(
                new ProductQueryDto { IgnoreStoreCatalogFilter = true, PageSize = 50 },
                CancellationToken.None);
            adminResult.Items.Select(i => i.ProductRootId).ShouldContain(rootA.Id);
            adminResult.Items.Select(i => i.ProductRootId).ShouldContain(rootB.Id);
        }
        finally
        {
            storeContext.SetStore(storeA.Id, storeA.StoreKey, isDefaultStore: true, isMultiStoreActive: false);
        }
    }

    [Fact]
    public async Task S02_06_RestrictedSingleStoreUser_ForbiddenFromGlobalSearchTaxAndUpgradeMutations()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "b06-store-b",
            StoreCurrencyCode = "USD"
        })).ResultObject!;
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;

        var (nonAdminUser, nonAdminAccessor) = CreateMockBackOfficeUser("store-b-manager");
        var perms = new Mock<IMerchelloPermissionEvaluator>();
        perms.Setup(p => p.IsAdministrator(nonAdminUser)).Returns(false);
        perms.Setup(p => p.FilterAccessibleStores(nonAdminUser, It.IsAny<IReadOnlyList<MerchelloStore>>()))
            .Returns((IUser _, IReadOnlyList<MerchelloStore> stores) => stores.Where(s => s.Id == storeB.Id).ToList());

        var searchProviderManager = new Mock<ISearchProviderManager>();
        var productSearchService = new Mock<IProductSearchService>();
        var searchController = new SearchProvidersApiController(
            searchProviderManager.Object,
            productSearchService.Object,
            perms.Object,
            nonAdminAccessor,
            multiStoreService);

        (await searchController.ActivateSearchProvider("database")).ShouldBeOfType<ForbidResult>();
        (await searchController.SaveSearchProviderSettings("database", new SaveSearchProviderSettingsDto())).ShouldBeOfType<ForbidResult>();
        (await searchController.RebuildSearchIndex()).ShouldBeOfType<ForbidResult>();
        searchProviderManager.Verify(m => m.SetActiveProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        var taxServiceMock = new Mock<ITaxService>();
        var taxController = new TaxApiController(
            taxServiceMock.Object,
            _fixture.GetService<ITaxCalculationService>(),
            _fixture.GetService<ILocalityCatalog>(),
            Options.Create(new MerchelloSettings()),
            permissionEvaluator: perms.Object,
            backOfficeSecurityAccessor: nonAdminAccessor,
            multiStoreService: multiStoreService);

        (await taxController.CreateTaxGroup(new CreateTaxGroupDto { Name = "Zero", TaxPercentage = 0m }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await taxController.UpdateTaxGroup(Guid.NewGuid(), new UpdateTaxGroupDto { Name = "Zero", TaxPercentage = 0m }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await taxController.DeleteTaxGroup(Guid.NewGuid(), CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await taxController.CreateTaxGroupRate(Guid.NewGuid(), new CreateTaxGroupRateDto { CountryCode = "US", TaxPercentage = 0m }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await taxController.UpdateTaxGroupRate(Guid.NewGuid(), new UpdateTaxGroupRateDto { TaxPercentage = 0m }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await taxController.DeleteTaxGroupRate(Guid.NewGuid(), CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        taxServiceMock.Verify(t => t.CreateTaxGroup(It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>()), Times.Never);

        var upgradeServiceMock = new Mock<IUpgradeAssistantService>();
        var upgradeController = new UpgradeApiController(
            upgradeServiceMock.Object,
            perms.Object,
            nonAdminAccessor,
            multiStoreService);

        (await upgradeController.HandleLegacyUnpaidInvoices(new HandleLegacyUnpaidInvoicesDto { Action = "exempt" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await upgradeController.FixWorldPayWebhookSecret(new FixWorldPayWebhookSecretDto { WebhookSecret = "secret" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await upgradeController.CompleteUpgrade(CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await upgradeController.SetDismissed(new DismissUpgradeDto { Dismissed = true }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        upgradeServiceMock.Verify(u => u.FixWorldPayWebhookSecretAsync(It.IsAny<FixWorldPayWebhookSecretDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task S02_13_SwitchStoreModeAsync_ScopesWarehousesAndAutoLinkedProductsToActiveStore()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();

        var dataBuilder = _fixture.CreateDataBuilder();
        var whA = dataBuilder.CreateWarehouse("Store A Warehouse");
        var whB = dataBuilder.CreateWarehouse("Store B Warehouse");
        var unlinkedRootA = dataBuilder.CreateProductRoot("Store A Unlinked Product");
        dataBuilder.CreateProduct("Store A Unlinked Variant", unlinkedRootA, price: 10m);
        var unlinkedRootB = dataBuilder.CreateProductRoot("Store B Unlinked Product");
        dataBuilder.CreateProduct("Store B Unlinked Variant", unlinkedRootB, price: 20m);
        await dataBuilder.SaveChangesAsync();

        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "b13-store-b",
            StoreCurrencyCode = "USD",
            StoreMode = StoreMode.Advanced
        })).ResultObject!;
        var storeA = (await multiStoreService.GetDefaultStoreAsync())!;

        // Each store owns 1 warehouse and 1 unlinked physical product
        await multiStoreService.SetStoreWarehousesAsync(storeA.Id, true, [whA.Id]);
        await multiStoreService.SetStoreWarehousesAsync(storeB.Id, true, [whB.Id]);
        await multiStoreService.SetStoreProductsAsync(storeA.Id, true, [unlinkedRootA.Id]);
        await multiStoreService.SetStoreProductsAsync(storeB.Id, true, [unlinkedRootB.Id]);

        var realSettingsService = new MerchelloStoreSettingsService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ICacheService>(),
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(m => m.CurrentValue == new MerchelloSettings()),
            Mock.Of<IOptionsMonitor<CheckoutSettings>>(m => m.CurrentValue == new CheckoutSettings()),
            Mock.Of<IOptionsMonitor<AbandonedCheckoutSettings>>(m => m.CurrentValue == new AbandonedCheckoutSettings()),
            Mock.Of<IOptionsMonitor<InvoiceReminderSettings>>(m => m.CurrentValue == new InvoiceReminderSettings()),
            Mock.Of<IOptionsMonitor<EmailSettings>>(m => m.CurrentValue == new EmailSettings()),
            _fixture.GetService<IHttpContextAccessor>(),
            Mock.Of<IMediaUrlResolver>(),
            NullLogger<MerchelloStoreSettingsService>.Instance,
            storeContext: storeContext);

        storeContext.SetStore(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true);
        try
        {
            var switchResult = await realSettingsService.SwitchStoreModeAsync(StoreMode.Simple);
            switchResult.Success.ShouldBeTrue();
            switchResult.ResultObject!.Store.StoreMode.ShouldBe("simple");

            _fixture.DbContext.ChangeTracker.Clear();
            var linksForB = await _fixture.DbContext.ProductRootWarehouses
                .Where(l => l.ProductRootId == unlinkedRootB.Id)
                .ToListAsync();
            linksForB.Count.ShouldBe(1);
            linksForB[0].WarehouseId.ShouldBe(whB.Id);

            // Store A's unlinked physical product MUST NOT have been linked to Store B's warehouse!
            var linksForA = await _fixture.DbContext.ProductRootWarehouses
                .Where(l => l.ProductRootId == unlinkedRootA.Id)
                .ToListAsync();
            linksForA.ShouldBeEmpty();
        }
        finally
        {
            storeContext.SetStore(storeA.Id, storeA.StoreKey, isDefaultStore: true, isMultiStoreActive: false);
        }
    }
}
