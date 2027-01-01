using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Seeding;
using Merchello.Core.Email;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Suppliers.Factories;
using Merchello.Core.Suppliers.Models;
using Merchello.Core.Suppliers.Services;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Parameters;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Controllers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Settings;

[Collection("Integration Tests")]
public class StoreSetupServiceTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloStoreSettingsService _storeSettingsService;
    private readonly ProductTypeService _productTypeService;
    private readonly ProductService _productService;
    private readonly SupplierService _supplierService;
    private readonly Mock<ITaxProviderManager> _taxProviderManagerMock;
    private readonly Mock<IPaymentProviderManager> _paymentProviderManagerMock;
    private readonly Mock<ILocalityCatalog> _localityCatalogMock;
    private readonly Mock<ISeedDataInstallationState> _seedStateMock;
    private readonly StoreSetupService _setupService;

    public StoreSetupServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var cacheMock = new Mock<ICacheService>();
        cacheMock
            .Setup(x => x.RemoveByTagAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        cacheMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<MerchelloStore?>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((
                string _,
                Func<CancellationToken, Task<MerchelloStore?>> factory,
                TimeSpan? _,
                IEnumerable<string>? _,
                CancellationToken ct) => factory(ct));

        var mediaUrlResolverMock = new Mock<IMediaUrlResolver>();
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<Guid?>())).Returns((Guid? _) => null);
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<string?>())).Returns((string? _) => null);

        var merchelloSettings = new MerchelloSettings { InstallSeedData = false };

        _storeSettingsService = new MerchelloStoreSettingsService(
            scopeProvider,
            cacheMock.Object,
            CreateOptionsMonitor(merchelloSettings),
            CreateOptionsMonitor(new CheckoutSettings()),
            CreateOptionsMonitor(new AbandonedCheckoutSettings()),
            CreateOptionsMonitor(new InvoiceReminderSettings()),
            CreateOptionsMonitor(new EmailSettings()),
            new Mock<IHttpContextAccessor>().Object,
            mediaUrlResolverMock.Object,
            new Mock<ILogger<MerchelloStoreSettingsService>>().Object);

        _productTypeService = new ProductTypeService(
            scopeProvider,
            _fixture.GetService<ProductTypeFactory>(),
            _fixture.GetService<SlugHelper>(),
            new Mock<ILogger<ProductTypeService>>().Object);

        _productService = new ProductService(
            scopeProvider,
            _fixture.GetService<ProductRootFactory>(),
            _fixture.GetService<ProductFactory>(),
            _fixture.GetService<ProductOptionFactory>(),
            _fixture.GetService<SlugHelper>(),
            _fixture.GetService<IContentTypeService>(),
            _fixture.GetService<ApplicationPartManager>(),
            _fixture.GetService<IWebHostEnvironment>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(merchelloSettings),
            new Mock<ILogger<ProductService>>().Object,
            _storeSettingsService);

        _supplierService = new SupplierService(
            scopeProvider,
            new SupplierFactory(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            new Mock<ILogger<SupplierService>>().Object);

        _taxProviderManagerMock = new Mock<ITaxProviderManager>();
        _taxProviderManagerMock
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((RegisteredTaxProvider?)null);
        _taxProviderManagerMock
            .Setup(x => x.SetActiveProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _taxProviderManagerMock
            .Setup(x => x.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _paymentProviderManagerMock = new Mock<IPaymentProviderManager>();
        _paymentProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredPaymentProvider>());
        _paymentProviderManagerMock
            .Setup(x => x.GetAvailableProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredPaymentProvider>());

        _localityCatalogMock = new Mock<ILocalityCatalog>();
        _localityCatalogMock
            .Setup(x => x.GetStoreCountriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new CountryInfo("GB", "United Kingdom"),
                new CountryInfo("US", "United States")
            ]);

        _seedStateMock = new Mock<ISeedDataInstallationState>();
        _seedStateMock.Setup(x => x.TryBeginInstallation()).Returns(true);

        _setupService = new StoreSetupService(
            _storeSettingsService,
            _fixture.GetService<ITaxService>(),
            _taxProviderManagerMock.Object,
            _productTypeService,
            _productService,
            _fixture.GetService<IWarehouseService>(),
            _supplierService,
            _paymentProviderManagerMock.Object,
            _localityCatalogMock.Object,
            null!,
            _seedStateMock.Object,
            Options.Create(merchelloSettings),
            new Mock<ILogger<StoreSetupService>>().Object);
    }

    [Fact]
    public async Task CompleteSetupAsync_SimpleModeWorldwide_CreatesWarehouseTaxProductTypesAndUpdatesChecklist()
    {
        var result = await _setupService.CompleteSetupAsync(new CompleteStoreSetupDto
        {
            StoreMode = "simple",
            StoreName = "North Shore Goods",
            StoreEmail = "hello@northshore.example",
            StoreCurrencyCode = "gbp",
            DefaultShippingCountry = "gb",
            DisplayPricesIncTax = true,
            ConfigureTax = true,
            TaxGroupName = "UK VAT",
            TaxRate = 20m,
            IsShippingTaxable = true,
            ShippingRegionMode = "worldwide",
            ShipFromAddressOne = "10 High Street",
            ShipFromTownCity = "London",
            ShipFromPostalCode = "SW1A 1AA",
            ShipFromCountryCode = "GB",
            ShippingOptions =
            [
                new SetupShippingOptionDto { Name = "Standard Delivery", Cost = 4.95m, DaysFrom = 3, DaysTo = 5, IsNextDay = false },
                new SetupShippingOptionDto { Name = "Next Day", Cost = 9.95m, DaysFrom = 1, DaysTo = 1, IsNextDay = true }
            ],
            InstallSampleData = false
        }, CancellationToken.None);

        result.Success.ShouldBeTrue();
        result.ResultObject.ShouldNotBeNull();
        result.ResultObject.DefaultWarehouseId.ShouldNotBeNull();
        result.ResultObject.Settings.ShouldNotBeNull();
        result.ResultObject.Settings.IsSimpleMode.ShouldBeTrue();
        result.ResultObject.Settings.CurrencyCode.ShouldBe("GBP");
        result.ResultObject.Settings.CurrencySymbol.ShouldBe("£");
        result.ResultObject.Settings.DefaultShippingCountry.ShouldBe("GB");
        result.ResultObject.Settings.SetupCompleted.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();

        // Managed warehouse created with wildcard worldwide service region and configured shipping options
        var warehouse = await _fixture.DbContext.Warehouses
            .Include(w => w.ShippingOptions)
            .SingleAsync();
        warehouse.Id.ShouldBe(result.ResultObject.DefaultWarehouseId.Value);
        warehouse.ServiceRegions.Count.ShouldBe(1);
        warehouse.ServiceRegions[0].CountryCode.ShouldBe("*");
        warehouse.CanServeRegion("GB").ShouldBeTrue();
        warehouse.CanServeRegion("US").ShouldBeTrue();
        warehouse.ShippingOptions.Count.ShouldBe(2);

        // Starter tax group and manual tax provider configured
        var taxGroups = await _fixture.DbContext.TaxGroups.AsNoTracking().ToListAsync();
        taxGroups.Count.ShouldBe(1);
        taxGroups[0].Name.ShouldBe("UK VAT");
        taxGroups[0].TaxPercentage.ShouldBe(20m);
        _taxProviderManagerMock.Verify(
            x => x.SetActiveProviderAsync("manual", It.IsAny<CancellationToken>()),
            Times.Once);
        _taxProviderManagerMock.Verify(
            x => x.SaveProviderSettingsAsync(
                "manual",
                It.Is<Dictionary<string, string>>(d => d["isShippingTaxable"] == "true"),
                It.IsAny<CancellationToken>()),
            Times.Once);

        // Starter product types created
        var productTypes = await _fixture.DbContext.ProductTypes.AsNoTracking().ToListAsync();
        productTypes.Select(t => t.Name).ShouldContain("General");
        productTypes.Select(t => t.Name).ShouldContain("Digital Product");

        // Setup status & Getting Started checklist reflect completed setup steps
        var status = await _setupService.GetSetupStatusAsync(CancellationToken.None);
        status.SetupCompleted.ShouldBeTrue();
        status.SetupCompletedUtc.ShouldNotBeNull();
        status.IsSimpleMode.ShouldBeTrue();
        status.WarehouseCount.ShouldBe(1);
        status.ShippingOptionCount.ShouldBe(2);
        status.Checklist.Single(c => c.Key == "store-details").IsCompleted.ShouldBeTrue();
        status.Checklist.Single(c => c.Key == "tax").IsCompleted.ShouldBeTrue();
        status.Checklist.Single(c => c.Key == "shipping").IsCompleted.ShouldBeTrue();
        status.Checklist.Single(c => c.Key == "shipping").ActionTarget.ShouldBe("shipping");
        status.Checklist.Single(c => c.Key == "first-product").IsCompleted.ShouldBeFalse();
        status.Checklist.Single(c => c.Key == "payments").IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task SimpleMode_CreateAndConvertProduct_AutoAssignsDefaultWarehouseAndInitialStock()
    {
        var setupResult = await _setupService.CompleteSetupAsync(new CompleteStoreSetupDto
        {
            StoreMode = "simple",
            StoreName = "Mug Studio",
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "US",
            ConfigureTax = true,
            TaxRate = 8m,
            ShippingRegionMode = "domestic"
        }, CancellationToken.None);
        setupResult.Success.ShouldBeTrue();
        var defaultWarehouseId = setupResult.ResultObject!.DefaultWarehouseId!.Value;

        var taxGroup = await _fixture.DbContext.TaxGroups.AsNoTracking().FirstAsync();
        var productType = await _fixture.DbContext.ProductTypes.AsNoTracking().FirstAsync();

        // Create physical product WITHOUT passing WarehouseIds — Simple Mode auto-assigns DefaultWarehouseId & stock
        var createResult = await _productService.CreateProductRoot(new CreateProductRootDto
        {
            RootName = "Ceramic Mug",
            TaxGroupId = taxGroup.Id,
            ProductTypeId = productType.Id,
            IsDigitalProduct = false,
            WarehouseIds = null,
            DefaultVariant = new CreateVariantDto
            {
                Sku = "MUG-001",
                Price = 18.00m,
                TrackStock = true,
                InitialStock = 42
            }
        }, CancellationToken.None);

        createResult.Success.ShouldBeTrue();
        createResult.ResultObject.ShouldNotBeNull();

        _fixture.DbContext.ChangeTracker.Clear();
        var rootLinks = await _fixture.DbContext.ProductRootWarehouses
            .Where(prw => prw.ProductRootId == createResult.ResultObject.Id)
            .ToListAsync();
        rootLinks.Count.ShouldBe(1);
        rootLinks[0].WarehouseId.ShouldBe(defaultWarehouseId);

        var variantStock = await _fixture.DbContext.ProductWarehouses
            .SingleAsync(pw => pw.WarehouseId == defaultWarehouseId);
        variantStock.TrackStock.ShouldBeTrue();
        variantStock.Stock.ShouldBe(42);

        // Create digital product, then flip to physical without WarehouseIds — Simple Mode attaches DefaultWarehouseId
        var digitalResult = await _productService.CreateProductRoot(new CreateProductRootDto
        {
            RootName = "Recipe Guide",
            TaxGroupId = taxGroup.Id,
            ProductTypeId = productType.Id,
            IsDigitalProduct = true,
            DefaultVariant = new CreateVariantDto { Sku = "GUIDE-001", Price = 9.00m }
        }, CancellationToken.None);
        digitalResult.Success.ShouldBeTrue();

        var flipResult = await _productService.UpdateProductRoot(
            digitalResult.ResultObject!.Id,
            new UpdateProductRootDto { IsDigitalProduct = false },
            CancellationToken.None);
        flipResult.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var flippedLinks = await _fixture.DbContext.ProductRootWarehouses
            .Where(prw => prw.ProductRootId == digitalResult.ResultObject.Id)
            .ToListAsync();
        flippedLinks.Count.ShouldBe(1);
        flippedLinks[0].WarehouseId.ShouldBe(defaultWarehouseId);
    }

    [Fact]
    public async Task CompleteSetupAsync_SimpleMode_RejectsWhenMultipleWarehousesExist()
    {
        _fixture.DbContext.Warehouses.AddRange(
            new Warehouse { Name = "Warehouse A", Code = "WHA" },
            new Warehouse { Name = "Warehouse B", Code = "WHB" });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var result = await _setupService.CompleteSetupAsync(new CompleteStoreSetupDto
        {
            StoreMode = "simple",
            StoreName = "Multi Warehouse Store",
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "US"
        }, CancellationToken.None);

        result.Success.ShouldBeFalse();
        result.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("2 warehouses", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CompleteSetupAsync_AdvancedModeWithSupplier_CreatesSupplierAndWarehouse()
    {
        var result = await _setupService.CompleteSetupAsync(new CompleteStoreSetupDto
        {
            StoreMode = "advanced",
            StoreName = "Enterprise Supply",
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "US",
            SupplierName = "Midwest Fulfillment",
            WarehouseName = "Chicago Hub",
            WarehouseCode = "CHI-1",
            ShippingRegionMode = "domestic"
        }, CancellationToken.None);

        result.Success.ShouldBeTrue();
        result.ResultObject!.Settings!.IsSimpleMode.ShouldBeFalse();

        _fixture.DbContext.ChangeTracker.Clear();
        var supplier = await _fixture.DbContext.Suppliers.SingleAsync();
        supplier.Name.ShouldBe("Midwest Fulfillment");

        var warehouse = await _fixture.DbContext.Warehouses.SingleAsync();
        warehouse.Name.ShouldBe("Chicago Hub");
        warehouse.Code.ShouldBe("CHI-1");
        warehouse.SupplierId.ShouldBe(supplier.Id);

        var status = await _setupService.GetSetupStatusAsync(CancellationToken.None);
        status.Checklist.Single(c => c.Key == "shipping").ActionTarget.ShouldBe("warehouses");
    }

    [Fact]
    public async Task SkipSetupAndDismissGettingStarted_UpdateStoreState()
    {
        var skipResult = await _setupService.SkipSetupAsync(CancellationToken.None);
        skipResult.Success.ShouldBeTrue();
        skipResult.ResultObject.ShouldNotBeNull();
        skipResult.ResultObject.SetupCompleted.ShouldBeTrue();

        var dismissResult = await _setupService.SetGettingStartedDismissedAsync(true, CancellationToken.None);
        dismissResult.Success.ShouldBeTrue();
        dismissResult.ResultObject.ShouldBeTrue();

        var status = await _setupService.GetSetupStatusAsync(CancellationToken.None);
        status.SetupCompleted.ShouldBeTrue();
        status.GettingStartedDismissed.ShouldBeTrue();
    }

    [Fact]
    public async Task CompleteSetupAsync_OnRerun_PreservesStockDisplayLowStockThresholdAndManualShippingTaxGroup()
    {
        // Pre-save Backoffice store settings customized by merchant
        await _storeSettingsService.SaveStoreConfigurationAsync(new StoreConfigurationDto
        {
            Store = new StoreConfigurationStorePanelDto
            {
                Name = "Existing Merchant",
                StoreCurrencyCode = "GBP",
                DefaultShippingCountry = "GB",
                DisplayPricesIncTax = true,
                ShowStockLevels = true,
                LowStockThreshold = 14,
                InvoiceNumberPrefix = "ORD-"
            }
        }, CancellationToken.None);

        // Existing manual tax provider has a custom shippingTaxGroupId configured
        var existingManualSettings = new Dictionary<string, string>
        {
            ["isShippingTaxable"] = "true",
            ["shippingTaxGroupId"] = Guid.NewGuid().ToString()
        };
        var settingsJson = System.Text.Json.JsonSerializer.Serialize(existingManualSettings);
        var manualProviderSetting = new Merchello.Core.Tax.Models.TaxProviderSetting
        {
            ProviderKey = "manual",
            DisplayName = "Manual Tax",
            IsEnabled = true,
            SettingsJson = settingsJson
        };
        var mockTaxProvider = new Mock<ITaxProvider>();
        mockTaxProvider.SetupGet(p => p.Metadata).Returns(new TaxProviderMetadata(
            Alias: "manual",
            DisplayName: "Manual Tax",
            Icon: null,
            Description: null,
            SupportsRealTimeCalculation: false,
            RequiresApiCredentials: false));
        _taxProviderManagerMock
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredTaxProvider(
                mockTaxProvider.Object,
                manualProviderSetting,
                new TaxProviderConfiguration(settingsJson)));

        var statusBefore = await _setupService.GetSetupStatusAsync(CancellationToken.None);
        statusBefore.IsShippingTaxable.ShouldBe(true);

        Dictionary<string, string>? savedTaxSettings = null;
        _taxProviderManagerMock
            .Setup(x => x.SaveProviderSettingsAsync("manual", It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Dictionary<string, string>, CancellationToken>((_, d, _) => savedTaxSettings = d)
            .ReturnsAsync(true);

        var rerunResult = await _setupService.CompleteSetupAsync(new CompleteStoreSetupDto
        {
            StoreMode = "simple",
            StoreName = "Updated Merchant",
            StoreCurrencyCode = "GBP",
            DefaultShippingCountry = "GB",
            DisplayPricesIncTax = true,
            ConfigureTax = true,
            TaxGroupName = "Standard VAT",
            TaxRate = 20m,
            IsShippingTaxable = false,
            ShipFromCountryCode = "GB"
        }, CancellationToken.None);

        rerunResult.Success.ShouldBeTrue();

        var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(CancellationToken.None);
        runtime.Merchello.ShowStockLevels.ShouldBeTrue();
        runtime.Merchello.LowStockThreshold.ShouldBe(14);
        runtime.Merchello.InvoiceNumberPrefix.ShouldBe("ORD-");
        // Country-code-only ship-from input must NOT be persisted as a bare StoreAddress ("GB")
        runtime.Merchello.Store.Address.ShouldBeEmpty();

        savedTaxSettings.ShouldNotBeNull();
        savedTaxSettings!["isShippingTaxable"].ShouldBe("false");
        savedTaxSettings["shippingTaxGroupId"].ShouldBe(existingManualSettings["shippingTaxGroupId"]);
    }

    [Fact]
    public async Task GetSetupStatusAsync_WithStarterKitContributor_ExposesStatusAndTailorsChecklist()
    {
        var contributorMock = new Mock<IStarterSiteSetupContributor>();
        contributorMock
            .Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StarterKitSetupStatusDto
            {
                Key = "merchello-starter-site",
                DisplayName = "Merchello Starter Storefront",
                Description = "Imports starter pages via uSync.",
                IsInstalled = false,
                CanInstallAutomatically = true,
                RecommendsSampleData = true,
                StorefrontUrl = "/"
            });

        var service = CreateSetupServiceWithContributor(contributorMock.Object);

        var status = await service.GetSetupStatusAsync(CancellationToken.None);

        status.StarterKit.ShouldNotBeNull();
        status.StarterKit!.Key.ShouldBe("merchello-starter-site");
        status.StarterKit.IsInstalled.ShouldBeFalse();
        status.StarterKit.CanInstallAutomatically.ShouldBeTrue();
        status.Checklist.First().Key.ShouldBe("starter-kit");
        status.Checklist.First().IsCompleted.ShouldBeFalse();
        status.Checklist.First().ActionTarget.ShouldBe("install-starter-kit");

        // Once installed, checklist item flips to completed with storefront action
        contributorMock
            .Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StarterKitSetupStatusDto
            {
                Key = "merchello-starter-site",
                DisplayName = "Merchello Starter Storefront",
                Description = "Imports starter pages via uSync.",
                IsInstalled = true,
                CanInstallAutomatically = true,
                RecommendsSampleData = true,
                StorefrontUrl = "/"
            });

        var installedStatus = await service.GetSetupStatusAsync(CancellationToken.None);
        installedStatus.Checklist.First().Key.ShouldBe("starter-kit");
        installedStatus.Checklist.First().IsCompleted.ShouldBeTrue();
        installedStatus.Checklist.First().ActionTarget.ShouldBe("storefront");
    }

    [Fact]
    public async Task CompleteSetupAsync_WithInstallStarterKit_InvokesContributorAndReturnsStorefrontUrl()
    {
        var contributorMock = new Mock<IStarterSiteSetupContributor>();
        contributorMock
            .Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StarterKitSetupStatusDto
            {
                Key = "merchello-starter-site",
                DisplayName = "Merchello Starter Storefront",
                IsInstalled = false,
                CanInstallAutomatically = true,
                StorefrontUrl = "/"
            });
        contributorMock
            .Setup(x => x.InstallAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InstallStarterKitResultDto
            {
                Success = true,
                ItemsImported = 78,
                Message = "Merchello Starter Storefront has been imported and published.",
                StorefrontUrl = "/"
            });

        var service = CreateSetupServiceWithContributor(contributorMock.Object);

        var result = await service.CompleteSetupAsync(new CompleteStoreSetupDto
        {
            StoreMode = "simple",
            StoreName = "Starter Demo",
            StoreCurrencyCode = "GBP",
            DefaultShippingCountry = "GB",
            DisplayPricesIncTax = true,
            ConfigureTax = true,
            TaxGroupName = "UK VAT",
            TaxRate = 20m,
            ShippingRegionMode = "domestic",
            InstallStarterKit = true
        }, CancellationToken.None);

        result.Success.ShouldBeTrue();
        result.ResultObject.ShouldNotBeNull();
        result.ResultObject!.StarterKitInstalled.ShouldBeTrue();
        result.ResultObject.StarterKitWarning.ShouldBeNull();
        result.ResultObject.StorefrontUrl.ShouldBe("/");

        contributorMock.Verify(x => x.InstallAsync(It.IsAny<CancellationToken>()), Times.Once);
        _seedStateMock.Verify(x => x.TryBeginInstallation(), Times.Once);
        _seedStateMock.Verify(x => x.EndInstallation(), Times.Once);
    }

    [Fact]
    public async Task CompleteSetupAsync_WhenStarterKitThrows_SucceedsWithWarning()
    {
        var contributorMock = new Mock<IStarterSiteSetupContributor>();
        contributorMock
            .Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StarterKitSetupStatusDto
            {
                Key = "merchello-starter-site",
                DisplayName = "Merchello Starter Storefront",
                IsInstalled = false,
                CanInstallAutomatically = true,
                StorefrontUrl = "/"
            });
        contributorMock
            .Setup(x => x.InstallAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("uSync folder locked"));

        var service = CreateSetupServiceWithContributor(contributorMock.Object);

        var result = await service.CompleteSetupAsync(new CompleteStoreSetupDto
        {
            StoreMode = "simple",
            StoreName = "Resilient Shop",
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "US",
            ConfigureTax = false,
            ShippingRegionMode = "domestic",
            InstallStarterKit = true
        }, CancellationToken.None);

        result.Success.ShouldBeTrue();
        result.ResultObject!.StarterKitInstalled.ShouldBeFalse();
        result.ResultObject.StarterKitWarning.ShouldNotBeNullOrWhiteSpace();
        _seedStateMock.Verify(x => x.EndInstallation(), Times.Once);
    }

    [Fact]
    public async Task InstallStarterKitAsync_WithoutContributor_ReturnsError_AndWithContributor_InstallsCleanly()
    {
        var missingResult = await _setupService.InstallStarterKitAsync(CancellationToken.None);
        missingResult.Success.ShouldBeFalse();

        var contributorMock = new Mock<IStarterSiteSetupContributor>();
        contributorMock
            .Setup(x => x.InstallAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InstallStarterKitResultDto
            {
                Success = true,
                ItemsImported = 42,
                Message = "Imported.",
                StorefrontUrl = "/"
            });

        var service = CreateSetupServiceWithContributor(contributorMock.Object);
        var installResult = await service.InstallStarterKitAsync(CancellationToken.None);

        installResult.Success.ShouldBeTrue();
        installResult.ResultObject.ShouldNotBeNull();
        installResult.ResultObject!.ItemsImported.ShouldBe(42);
        installResult.ResultObject.StorefrontUrl.ShouldBe("/");
    }

    /// <summary>
    /// The browser is closed, or a proxy gives up, while the installation runs. It cannot go on later from where it
    /// stopped, so it finishes.
    /// </summary>
    [Theory]
    [InlineData("sample data in setup")]
    [InlineData("sample data on its own")]
    [InlineData("starter kit in setup")]
    [InlineData("starter kit on its own")]
    public async Task Installation_GoesOn_WhenTheBrowserIsClosed(string installation)
    {
        using var browser = new CancellationTokenSource();
        _seedStateMock.Setup(x => x.TryBeginInstallation()).Callback(browser.Cancel).Returns(true);
        var starterKit = new Mock<IStarterSiteSetupContributor>();
        starterKit
            .Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StarterKitSetupStatusDto { CanInstallAutomatically = true });
        starterKit
            .Setup(x => x.InstallAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new InstallStarterKitResultDto { Success = true });
            });
        var settings = Options.Create(new MerchelloSettings { InstallSeedData = true });
        var service = CreateSetupServiceWithContributor(starterKit.Object, settings);

        switch (installation)
        {
            case "sample data in setup":
                var withSampleData = await service.CompleteSetupAsync(SetupRequest(installSampleData: true), browser.Token);
                withSampleData.ResultObject.ShouldNotBeNull().SampleDataWarning.ShouldBeNull();
                withSampleData.ResultObject.SampleDataInstalled.ShouldBeTrue();
                break;
            case "sample data on its own":
                var controller = new SeedDataApiController(
                    settings, _productService, CreateSeeder(), _seedStateMock.Object, NullLogger<SeedDataApiController>.Instance, _storeSettingsService);
                (await controller.Install(browser.Token)).ShouldBeOfType<OkObjectResult>();
                break;
            case "starter kit in setup":
                var withStarterKit = await service.CompleteSetupAsync(SetupRequest(installStarterKit: true), browser.Token);
                withStarterKit.ResultObject.ShouldNotBeNull().StarterKitInstalled.ShouldBeTrue();
                break;
            default:
                (await service.InstallStarterKitAsync(browser.Token)).Success.ShouldBeTrue();
                break;
        }

        browser.IsCancellationRequested.ShouldBeTrue();
        (await _productService.AnyProductsExistAsync()).ShouldBe(installation.StartsWith("sample data", StringComparison.Ordinal));
        _seedStateMock.Verify(x => x.EndInstallation(), Times.Once);
    }

    [Fact]
    public async Task SetupIsSentAgain_WhileSampleDataIsInstalled_DoesNotSayThatItIsReady()
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateProduct("First sample product", builder.CreateProductRoot("First sample product", builder.CreateTaxGroup()), price: 10m);
        await builder.SaveChangesAsync();
        _seedStateMock.Setup(x => x.IsInstalling).Returns(true);
        _seedStateMock.Setup(x => x.TryBeginInstallation()).Returns(false);
        var service = CreateSetupServiceWithContributor(
            Mock.Of<IStarterSiteSetupContributor>(), Options.Create(new MerchelloSettings { InstallSeedData = true }));

        var result = await service.CompleteSetupAsync(SetupRequest(installSampleData: true));

        result.ResultObject.ShouldNotBeNull().SampleDataInstalled.ShouldBeFalse();
        result.ResultObject.SampleDataWarning.ShouldBe("Sample data installation is already running in the background.");
    }

    [Theory]
    [InlineData("tax provider")]
    [InlineData("tax group")]
    [InlineData("tax settings")]
    [InlineData("product type")]
    [InlineData("supplier")]
    [InlineData("warehouse")]
    public async Task CompleteSetupAsync_WhenAStepFails_SaysSoAndASecondTryCompletesWithoutDuplicates(string failingStep)
    {
        const string cause = "The database is busy.";
        var taxService = new Mock<ITaxService>();
        taxService.Setup(x => x.GetTaxGroups(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        taxService
            .Setup(x => x.CreateTaxGroup(It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Failed<TaxGroup>(cause));
        var productTypeService = new Mock<IProductTypeService>();
        productTypeService.Setup(x => x.GetProductTypes(It.IsAny<CancellationToken>())).Returns((CancellationToken ct) => _productTypeService.GetProductTypes(ct));
        productTypeService
            .Setup(x => x.CreateProductType(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string name, CancellationToken ct) => name == "Digital Product"
                ? Task.FromResult(Failed<ProductType>(cause))
                : _productTypeService.CreateProductType(name, ct));
        var supplierService = new Mock<ISupplierService>();
        supplierService.Setup(x => x.GetSuppliersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        supplierService
            .Setup(x => x.CreateSupplierAsync(It.IsAny<CreateSupplierParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Failed<Supplier>(cause));
        var warehouseService = new Mock<IWarehouseService>();
        warehouseService.Setup(x => x.GetWarehouses(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        warehouseService
            .Setup(x => x.CreateWarehouse(It.IsAny<CreateWarehouseParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Failed<Warehouse>(cause));
        _taxProviderManagerMock
            .Setup(x => x.SetActiveProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(failingStep != "tax provider");
        _taxProviderManagerMock
            .Setup(x => x.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(failingStep != "tax settings");
        var failingService = new StoreSetupService(
            _storeSettingsService,
            failingStep == "tax group" ? taxService.Object : _fixture.GetService<ITaxService>(),
            _taxProviderManagerMock.Object,
            failingStep == "product type" ? productTypeService.Object : _productTypeService,
            _productService,
            failingStep == "warehouse" ? warehouseService.Object : _fixture.GetService<IWarehouseService>(),
            failingStep == "supplier" ? supplierService.Object : _supplierService,
            _paymentProviderManagerMock.Object,
            _localityCatalogMock.Object,
            null!,
            _seedStateMock.Object,
            Options.Create(new MerchelloSettings { InstallSeedData = false }),
            new Mock<ILogger<StoreSetupService>>().Object);
        var request = new CompleteStoreSetupDto
        {
            StoreMode = "advanced",
            StoreName = "Enterprise Supply",
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "US",
            ConfigureTax = true,
            TaxGroupName = "Sales tax",
            TaxRate = 8m,
            SupplierName = "Midwest Fulfillment",
            WarehouseName = "Chicago Hub",
            WarehouseCode = "CHI-1",
            ShippingRegionMode = "domestic"
        };

        var failed = await failingService.CompleteSetupAsync(request, CancellationToken.None);

        failed.Success.ShouldBeFalse();
        var messages = failed.Messages.Select(x => x.Message ?? string.Empty).ToList();
        if (failingStep.StartsWith("tax ", StringComparison.Ordinal) && failingStep != "tax group")
        {
            messages.ShouldContain(x => x.Contains("tax") && x.Contains("Please try again"));
        }
        else
        {
            messages.ShouldContain(cause);
        }

        (await _setupService.GetSetupStatusAsync(CancellationToken.None)).SetupCompleted.ShouldBeFalse();

        _taxProviderManagerMock
            .Setup(x => x.SetActiveProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _taxProviderManagerMock
            .Setup(x => x.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var repeated = await _setupService.CompleteSetupAsync(request, CancellationToken.None);

        repeated.Success.ShouldBeTrue(string.Join(" ", repeated.Messages.Select(x => x.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.TaxGroups.Select(x => x.Name).ToListAsync()).ShouldBe(["Sales tax"]);
        (await _fixture.DbContext.ProductTypes.Select(x => x.Name).ToListAsync()).ShouldBe(["General", "Digital Product"], ignoreOrder: true);
        var supplier = await _fixture.DbContext.Suppliers.SingleAsync();
        (await _fixture.DbContext.Warehouses.SingleAsync()).SupplierId.ShouldBe(supplier.Id);
        (await _setupService.GetSetupStatusAsync(CancellationToken.None)).SetupCompleted.ShouldBeTrue();
    }

    private static CrudResult<T> Failed<T>(string cause)
    {
        var result = new CrudResult<T>();
        result.AddErrorMessage(cause);
        return result;
    }

    private static CompleteStoreSetupDto SetupRequest(bool installSampleData = false, bool installStarterKit = false) => new()
    {
        StoreMode = "simple",
        StoreName = "Patient Shop",
        StoreCurrencyCode = "GBP",
        DefaultShippingCountry = "GB",
        ShippingRegionMode = "domestic",
        InstallSampleData = installSampleData,
        InstallStarterKit = installStarterKit
    };

    private DbSeeder CreateSeeder() => ActivatorUtilities.CreateInstance<DbSeeder>(
        _fixture.GetService<IServiceProvider>(),
        _productService,
        new ProductFilterService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ProductFilterGroupFactory(),
            new ProductFilterFactory(),
            NullLogger<ProductFilterService>.Instance),
        _supplierService,
        _productTypeService);

    private StoreSetupService CreateSetupServiceWithContributor(
        IStarterSiteSetupContributor contributor,
        IOptions<MerchelloSettings>? settings = null)
    {
        return new StoreSetupService(
            _storeSettingsService,
            _fixture.GetService<ITaxService>(),
            _taxProviderManagerMock.Object,
            _productTypeService,
            _productService,
            _fixture.GetService<IWarehouseService>(),
            _supplierService,
            _paymentProviderManagerMock.Object,
            _localityCatalogMock.Object,
            CreateSeeder(),
            _seedStateMock.Object,
            settings ?? Options.Create(new MerchelloSettings { InstallSeedData = false }),
            new Mock<ILogger<StoreSetupService>>().Object,
            contributor);
    }

    private static IOptionsMonitor<T> CreateOptionsMonitor<T>(T value) where T : class
    {
        var monitor = new Mock<IOptionsMonitor<T>>();
        monitor.Setup(x => x.CurrentValue).Returns(value);
        monitor.Setup(x => x.Get(It.IsAny<string>())).Returns(value);
        return monitor.Object;
    }
}
