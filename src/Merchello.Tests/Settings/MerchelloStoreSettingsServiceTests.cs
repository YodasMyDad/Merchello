using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Models;
using Merchello.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Settings;

public class MerchelloStoreSettingsServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly MerchelloDbContext _db;
    private readonly Mock<ICacheService> _cacheServiceMock;
    private readonly MerchelloStoreSettingsService _service;

    public MerchelloStoreSettingsServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var dbOptions = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(_connection)
            .Options;

        _db = new MerchelloDbContext(dbOptions);
        _db.Database.EnsureCreated();

        _cacheServiceMock = new Mock<ICacheService>();
        _cacheServiceMock
            .Setup(x => x.RemoveByTagAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _cacheServiceMock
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
        mediaUrlResolverMock
            .Setup(x => x.ResolveMediaUrl(It.IsAny<Guid?>()))
            .Returns((Guid? _) => null);
        mediaUrlResolverMock
            .Setup(x => x.ResolveMediaUrl(It.IsAny<string?>()))
            .Returns((string? _) => null);

        _service = new MerchelloStoreSettingsService(
            CreateScopeProvider(_db),
            _cacheServiceMock.Object,
            CreateOptionsMonitor(new MerchelloSettings()),
            CreateOptionsMonitor(new CheckoutSettings()),
            CreateOptionsMonitor(new AbandonedCheckoutSettings()),
            CreateOptionsMonitor(new InvoiceReminderSettings()),
            CreateOptionsMonitor(new EmailSettings()),
            new Mock<IHttpContextAccessor>().Object,
            mediaUrlResolverMock.Object,
            new Mock<ILogger<MerchelloStoreSettingsService>>().Object);
    }

    [Fact]
    public async Task SaveStoreConfiguration_WhenOverdueReminderIntervalDaysIsZero_ClampsToOne()
    {
        var configuration = new StoreConfigurationDto
        {
            InvoiceReminders = new StoreConfigurationInvoiceRemindersDto
            {
                ReminderDaysBeforeDue = 7,
                OverdueReminderIntervalDays = 0,
                MaxOverdueReminders = 3,
                CheckIntervalHours = 24
            }
        };

        var result = await _service.SaveStoreConfigurationAsync(configuration, CancellationToken.None);

        result.Success.ShouldBeTrue();
        result.ResultObject.ShouldNotBeNull();
        result.ResultObject.InvoiceReminders.OverdueReminderIntervalDays.ShouldBe(1);

        _db.ChangeTracker.Clear();
        var persistedStore = await _db.MerchelloStores.AsNoTracking().SingleAsync();
        persistedStore.InvoiceReminders.OverdueReminderIntervalDays.ShouldBe(1);

        _cacheServiceMock.Verify(
            x => x.RemoveByTagAsync(Constants.CacheTags.StoreSettings, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task SaveStoreConfiguration_WhenAbandonedCheckoutIntervalsBelowRuntimeMinimums_ClampsToExpectedValues()
    {
        var configuration = new StoreConfigurationDto
        {
            AbandonedCheckout = new StoreConfigurationAbandonedCheckoutDto
            {
                AbandonmentThresholdHours = 0.1,
                RecoveryExpiryDays = 30,
                CheckIntervalMinutes = 1,
                FirstEmailDelayHours = 1,
                ReminderEmailDelayHours = 24,
                FinalEmailDelayHours = 48,
                MaxRecoveryEmails = 3
            }
        };

        var result = await _service.SaveStoreConfigurationAsync(configuration, CancellationToken.None);

        result.Success.ShouldBeTrue();
        result.ResultObject.ShouldNotBeNull();
        result.ResultObject.AbandonedCheckout.AbandonmentThresholdHours.ShouldBe(0.5);
        result.ResultObject.AbandonedCheckout.CheckIntervalMinutes.ShouldBe(5);

        _db.ChangeTracker.Clear();
        var persistedStore = await _db.MerchelloStores.AsNoTracking().SingleAsync();
        persistedStore.AbandonedCheckout.AbandonmentThresholdHours.ShouldBe(0.5);
        persistedStore.AbandonedCheckout.CheckIntervalMinutes.ShouldBe(5);
    }

    [Fact]
    public async Task SaveStoreConfiguration_AllowsCurrencyAndCountryChange_WhenNoInvoicesExist()
    {
        var configuration = new StoreConfigurationDto
        {
            Store = new StoreConfigurationStorePanelDto
            {
                Name = "UK Boutique",
                StoreCurrencyCode = "gbp",
                DefaultShippingCountry = "gb"
            }
        };

        var result = await _service.SaveStoreConfigurationAsync(configuration, CancellationToken.None);

        result.Success.ShouldBeTrue();
        result.ResultObject.ShouldNotBeNull();
        result.ResultObject.Store.StoreCurrencyCode.ShouldBe("GBP");
        result.ResultObject.Store.DefaultShippingCountry.ShouldBe("GB");
        result.ResultObject.Store.IsCurrencyLocked.ShouldBeFalse();

        var runtime = await _service.GetRuntimeSettingsAsync(CancellationToken.None);
        runtime.Merchello.StoreCurrencyCode.ShouldBe("GBP");
        runtime.Merchello.CurrencySymbol.ShouldBe("£");
        runtime.Merchello.DefaultShippingCountry.ShouldBe("GB");
    }

    [Fact]
    public async Task SaveStoreConfiguration_RejectsCurrencyChange_WhenInvoicesExist()
    {
        // Seed initial currency as USD, then add an invoice to lock currency
        var initialSave = await _service.SaveStoreConfigurationAsync(new StoreConfigurationDto
        {
            Store = new StoreConfigurationStorePanelDto
            {
                Name = "Locked Store",
                StoreCurrencyCode = "USD",
                DefaultShippingCountry = "US"
            }
        }, CancellationToken.None);
        initialSave.Success.ShouldBeTrue();

        var customer = new Customer
        {
            Email = "buyer@example.com",
            FirstName = "Alex",
            LastName = "Buyer"
        };
        _db.Customers.Add(customer);
        _db.Invoices.Add(new Invoice
        {
            InvoiceNumber = "INV-1001",
            CustomerId = customer.Id,
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            StoreCurrencyCode = "USD",
            BillingAddress = new Address { Name = "Alex Buyer", CountryCode = "US" },
            ShippingAddress = new Address { Name = "Alex Buyer", CountryCode = "US" }
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var configBefore = await _service.GetStoreConfigurationAsync(CancellationToken.None);
        configBefore.Store.IsCurrencyLocked.ShouldBeTrue();

        var changeResult = await _service.SaveStoreConfigurationAsync(new StoreConfigurationDto
        {
            Store = new StoreConfigurationStorePanelDto
            {
                Name = "Locked Store",
                StoreCurrencyCode = "EUR",
                DefaultShippingCountry = "US"
            }
        }, CancellationToken.None);

        changeResult.Success.ShouldBeFalse();
        changeResult.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("currency", StringComparison.OrdinalIgnoreCase));

        var runtime = await _service.GetRuntimeSettingsAsync(CancellationToken.None);
        runtime.Merchello.StoreCurrencyCode.ShouldBe("USD");
    }

    [Fact]
    public async Task SwitchStoreMode_SimpleToAdvanced_SucceedsAndUpdatesRuntimeSettings()
    {
        var result = await _service.SwitchStoreModeAsync(StoreMode.Advanced, CancellationToken.None);

        result.Success.ShouldBeTrue();
        result.ResultObject.ShouldNotBeNull();
        result.ResultObject.Store.StoreMode.ShouldBe("advanced");

        var runtime = await _service.GetRuntimeSettingsAsync(CancellationToken.None);
        runtime.StoreMode.ShouldBe(StoreMode.Advanced);
        runtime.IsSimpleMode.ShouldBeFalse();
    }

    [Fact]
    public async Task SwitchStoreMode_AdvancedToSimple_RejectsWhenMultipleWarehousesExist()
    {
        _db.Warehouses.AddRange(
            new Warehouse { Name = "West Coast", Code = "WEST", DateCreated = DateTime.UtcNow.AddMinutes(-2) },
            new Warehouse { Name = "East Coast", Code = "EAST", DateCreated = DateTime.UtcNow.AddMinutes(-1) });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var result = await _service.SwitchStoreModeAsync(StoreMode.Simple, CancellationToken.None);

        result.Success.ShouldBeFalse();
        result.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("2 warehouses", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SwitchStoreMode_AdvancedToSimple_WithSingleWarehouse_LinksUnlinkedPhysicalProducts()
    {
        var warehouse = new Warehouse { Name = "Main Location", Code = "MAIN" };
        var taxGroup = new TaxGroup { Name = "Standard", TaxPercentage = 20m };
        var productType = new ProductType { Name = "Physical", Alias = "physical" };
        var physicalRoot = new ProductRoot
        {
            RootName = "Unlinked Lamp",
            RootUrl = "unlinked-lamp",
            TaxGroup = taxGroup,
            ProductType = productType,
            IsDigitalProduct = false
        };
        var physicalVariant = new Product
        {
            ProductRoot = physicalRoot,
            Name = "Unlinked Lamp",
            Sku = "LAMP-001",
            Price = 49.99m,
            Default = true
        };
        var digitalRoot = new ProductRoot
        {
            RootName = "E-Book",
            RootUrl = "e-book",
            TaxGroup = taxGroup,
            ProductType = productType,
            IsDigitalProduct = true
        };

        _db.Warehouses.Add(warehouse);
        _db.TaxGroups.Add(taxGroup);
        _db.ProductTypes.Add(productType);
        _db.RootProducts.AddRange(physicalRoot, digitalRoot);
        _db.Products.Add(physicalVariant);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var switchResult = await _service.SwitchStoreModeAsync(StoreMode.Simple, CancellationToken.None);

        switchResult.Success.ShouldBeTrue();
        switchResult.ResultObject.ShouldNotBeNull();
        switchResult.ResultObject.Store.StoreMode.ShouldBe("simple");
        switchResult.ResultObject.Store.DefaultWarehouseId.ShouldBe(warehouse.Id);

        _db.ChangeTracker.Clear();
        var rootLinks = await _db.ProductRootWarehouses.AsNoTracking().ToListAsync();
        rootLinks.Count.ShouldBe(1);
        rootLinks[0].ProductRootId.ShouldBe(physicalRoot.Id);
        rootLinks[0].WarehouseId.ShouldBe(warehouse.Id);

        var variantLinks = await _db.ProductWarehouses.AsNoTracking().ToListAsync();
        variantLinks.Count.ShouldBe(1);
        variantLinks[0].ProductId.ShouldBe(physicalVariant.Id);
        variantLinks[0].WarehouseId.ShouldBe(warehouse.Id);
        variantLinks[0].TrackStock.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // Control: passes on the old code too
    public async Task SwitchStoreMode_ToSimple_KeepsTheTrackingAVariantHasAtAnotherWarehouse(bool trackedElsewhere)
    {
        (await _service.SwitchStoreModeAsync(StoreMode.Advanced, CancellationToken.None)).Success.ShouldBeTrue();
        _db.ChangeTracker.Clear();
        var store = await _db.MerchelloStores.SingleAsync();
        store.RestrictWarehousesToAssigned = true;
        var main = new Warehouse { Name = "Main", Code = "MAIN" };
        var other = new Warehouse { Name = "Other store", Code = "OTHER" };
        var variant = new Product
        {
            ProductRoot = new ProductRoot
            {
                RootName = "Lamp",
                RootUrl = "lamp",
                TaxGroup = new TaxGroup { Name = "Standard", TaxPercentage = 20m },
                ProductType = new ProductType { Name = "Physical", Alias = "physical" }
            },
            Name = "Lamp",
            Sku = "LAMP-001",
            Price = 49.99m,
            Default = true
        };
        _db.Warehouses.AddRange(main, other);
        _db.Products.Add(variant);
        _db.ProductWarehouses.Add(new ProductWarehouse { Product = variant, Warehouse = other, TrackStock = trackedElsewhere });
        _db.MerchelloStoreWarehouses.Add(new MerchelloStoreWarehouse { StoreId = store.Id, WarehouseId = main.Id });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var result = await _service.SwitchStoreModeAsync(StoreMode.Simple, CancellationToken.None);

        result.Success.ShouldBeTrue();
        var added = await _db.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.WarehouseId == main.Id);
        added.TrackStock.ShouldBe(trackedElsewhere);
        added.Stock.ShouldBe(0);
    }

    [Fact]
    public async Task GetRuntimeSettings_AutoDetectsExistingMultiWarehouseStore_AsAdvancedAndSetupCompleted()
    {
        var first = new Warehouse { Name = "WH 1", Code = "WH1", DateCreated = DateTime.UtcNow.AddDays(-2) };
        var second = new Warehouse { Name = "WH 2", Code = "WH2", DateCreated = DateTime.UtcNow.AddDays(-1) };
        _db.Warehouses.AddRange(first, second);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var runtime = await _service.GetRuntimeSettingsAsync(CancellationToken.None);

        runtime.StoreMode.ShouldBe(StoreMode.Advanced);
        runtime.IsSimpleMode.ShouldBeFalse();
        runtime.SetupCompleted.ShouldBeTrue();
        runtime.DefaultWarehouseId.ShouldBe(first.Id);
    }

    [Fact]
    public async Task GetRuntimeSettings_AutoDetectsUpgradedSingleWarehouseStoreWithProducts_AsAdvancedAndSetupCompleted()
    {
        var warehouse = new Warehouse { Name = "Main Warehouse", Code = "MAIN" };
        var taxGroup = new TaxGroup { Name = "Standard", TaxPercentage = 20m };
        var productType = new ProductType { Name = "Physical", Alias = "physical" };
        var productRoot = new ProductRoot
        {
            RootName = "Legacy Chair",
            RootUrl = "legacy-chair",
            TaxGroup = taxGroup,
            ProductType = productType
        };

        // Simulate a v1.0.1 MerchelloStore row migrated with default StoreMode=0 (Simple) and SetupCompleted=false
        _db.MerchelloStores.Add(new MerchelloStore
        {
            StoreKey = "default",
            StoreName = "Existing Store",
            StoreMode = StoreMode.Simple,
            SetupCompleted = false
        });
        _db.Warehouses.Add(warehouse);
        _db.TaxGroups.Add(taxGroup);
        _db.ProductTypes.Add(productType);
        _db.RootProducts.Add(productRoot);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var runtime = await _service.GetRuntimeSettingsAsync(CancellationToken.None);

        runtime.StoreMode.ShouldBe(StoreMode.Advanced);
        runtime.IsSimpleMode.ShouldBeFalse();
        runtime.SetupCompleted.ShouldBeTrue();
        runtime.DefaultWarehouseId.ShouldBe(warehouse.Id);

        // Saving store settings should preserve Advanced mode and persist SetupCompleted=true
        var saveResult = await _service.SaveStoreConfigurationAsync(new StoreConfigurationDto
        {
            Store = new StoreConfigurationStorePanelDto { Name = "Existing Store Updated" }
        }, CancellationToken.None);
        saveResult.Success.ShouldBeTrue();
        saveResult.ResultObject!.Store.StoreMode.ShouldBe("advanced");
        saveResult.ResultObject.Store.SetupCompleted.ShouldBeTrue();

        // Explicit switch to Simple Mode should remain sticky on subsequent reads
        var switchResult = await _service.SwitchStoreModeAsync(StoreMode.Simple, CancellationToken.None);
        switchResult.Success.ShouldBeTrue();

        var afterSwitch = await _service.GetRuntimeSettingsAsync(CancellationToken.None);
        afterSwitch.StoreMode.ShouldBe(StoreMode.Simple);
        afterSwitch.IsSimpleMode.ShouldBeTrue();
        afterSwitch.SetupCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task ApplySetupState_PersistsStoreModeCurrencyWarehouseAndCompletionTimestamp()
    {
        var warehouseId = Guid.NewGuid();
        var result = await _service.ApplySetupStateAsync(new ApplyStoreSetupParameters
        {
            StoreMode = StoreMode.Simple,
            DefaultWarehouseId = warehouseId,
            StoreName = "Coffee Roasters",
            StoreEmail = "hello@roasters.example",
            StoreCurrencyCode = "GBP",
            DefaultShippingCountry = "GB",
            DisplayPricesIncTax = true
        }, CancellationToken.None);

        result.Success.ShouldBeTrue();
        var runtime = await _service.GetRuntimeSettingsAsync(CancellationToken.None);
        runtime.StoreMode.ShouldBe(StoreMode.Simple);
        runtime.DefaultWarehouseId.ShouldBe(warehouseId);
        runtime.SetupCompleted.ShouldBeTrue();
        runtime.SetupCompletedUtc.ShouldNotBeNull();
        runtime.Merchello.Store.Name.ShouldBe("Coffee Roasters");
        runtime.Merchello.StoreCurrencyCode.ShouldBe("GBP");
        runtime.Merchello.DefaultShippingCountry.ShouldBe("GB");
        runtime.Merchello.DisplayPricesIncTax.ShouldBeTrue();
    }

    [Fact]
    public void UnifiedDefaults_MatchAcrossOptionsEntityAndDtos()
    {
        var merchelloSettings = new MerchelloSettings();
        var storeEntity = new MerchelloStore();
        var checkoutOptions = new CheckoutSettings();
        var storeCheckout = new MerchelloStoreCheckoutSettings();
        var configDto = new StoreConfigurationDto();
        var storeSettingsDto = new StoreSettingsDto();
        var queryParams = new ProductQueryParameters();

        merchelloSettings.DisplayPricesIncTax.ShouldBeFalse();
        storeEntity.DisplayPricesIncTax.ShouldBeFalse();
        configDto.Store.DisplayPricesIncTax.ShouldBeFalse();

        merchelloSettings.ShowStockLevels.ShouldBeFalse();
        storeEntity.ShowStockLevels.ShouldBeFalse();
        configDto.Store.ShowStockLevels.ShouldBeFalse();

        merchelloSettings.LowStockThreshold.ShouldBe(5);
        storeEntity.LowStockThreshold.ShouldBe(5);
        configDto.Store.LowStockThreshold.ShouldBe(5);
        storeSettingsDto.LowStockThreshold.ShouldBe(5);
        queryParams.LowStockThreshold.ShouldBe(5);

        (checkoutOptions.OrderTerms?.ShowCheckbox ?? false).ShouldBeFalse();
        (checkoutOptions.OrderTerms?.CheckboxRequired ?? false).ShouldBeFalse();
        storeCheckout.OrderTerms.ShowCheckbox.ShouldBeFalse();
        storeCheckout.OrderTerms.CheckboxRequired.ShouldBeFalse();
        configDto.Checkout.OrderTerms.ShouldNotBeNull();
        configDto.Checkout.OrderTerms!.ShowCheckbox.ShouldBeFalse();
        configDto.Checkout.OrderTerms.CheckboxRequired.ShouldBeFalse();

        storeEntity.StoreName.ShouldBeEmpty();
        storeEntity.StoreAddress.ShouldBeEmpty();
        (configDto.Store.Name ?? string.Empty).ShouldBeEmpty();
        (configDto.Store.Address ?? string.Empty).ShouldBeEmpty();
    }

    [Fact]
    public async Task GetRuntimeSettings_WhenNoDbRowExists_BootstrapsFromAppSettings_AndDbTakesPrecedenceOnceSaved()
    {
        var mediaUrlResolverMock = new Mock<IMediaUrlResolver>();
        var customMerchelloOptions = new MerchelloSettings
        {
            StoreCurrencyCode = "EUR",
            DefaultShippingCountry = "DE",
            DisplayPricesIncTax = true,
            ShowStockLevels = true,
            LowStockThreshold = 12,
            Store = new StoreSettings { Name = "Legacy Config Store", Email = "legacy@example.com" }
        };
        var serviceWithLegacyOptions = new MerchelloStoreSettingsService(
            CreateScopeProvider(_db),
            _cacheServiceMock.Object,
            CreateOptionsMonitor(customMerchelloOptions),
            CreateOptionsMonitor(new CheckoutSettings()),
            CreateOptionsMonitor(new AbandonedCheckoutSettings()),
            CreateOptionsMonitor(new InvoiceReminderSettings()),
            CreateOptionsMonitor(new EmailSettings()),
            new Mock<IHttpContextAccessor>().Object,
            mediaUrlResolverMock.Object,
            new Mock<ILogger<MerchelloStoreSettingsService>>().Object,
            CreateOptionsMonitor(new ProtocolSettings()));

        // Before DB row exists, appsettings values bootstrap runtime settings
        var beforeSave = await serviceWithLegacyOptions.GetRuntimeSettingsAsync(CancellationToken.None);
        beforeSave.Merchello.StoreCurrencyCode.ShouldBe("EUR");
        beforeSave.Merchello.DefaultShippingCountry.ShouldBe("DE");
        beforeSave.Merchello.DisplayPricesIncTax.ShouldBeTrue();
        beforeSave.Merchello.ShowStockLevels.ShouldBeTrue();
        beforeSave.Merchello.LowStockThreshold.ShouldBe(12);
        beforeSave.Merchello.Store.Name.ShouldBe("Legacy Config Store");

        // Once saved in Backoffice (DB), DB values are authoritative over appsettings
        var saveResult = await serviceWithLegacyOptions.SaveStoreConfigurationAsync(new StoreConfigurationDto
        {
            Store = new StoreConfigurationStorePanelDto
            {
                Name = "Backoffice Store",
                StoreCurrencyCode = "GBP",
                DefaultShippingCountry = "GB",
                DisplayPricesIncTax = false,
                ShowStockLevels = false,
                LowStockThreshold = 3
            }
        }, CancellationToken.None);

        saveResult.Success.ShouldBeTrue();
        var afterSave = await serviceWithLegacyOptions.GetRuntimeSettingsAsync(CancellationToken.None);
        afterSave.Merchello.StoreCurrencyCode.ShouldBe("GBP");
        afterSave.Merchello.DefaultShippingCountry.ShouldBe("GB");
        afterSave.Merchello.DisplayPricesIncTax.ShouldBeFalse();
        afterSave.Merchello.ShowStockLevels.ShouldBeFalse();
        afterSave.Merchello.LowStockThreshold.ShouldBe(3);
        afterSave.Merchello.Store.Name.ShouldBe("Backoffice Store");
    }

    [Fact]
    public async Task GetStoreConfiguration_DoesNotBakeHttpContextHostIntoWebsiteUrl_WhileRuntimeFallsBack()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("localhost", 44321);
        var httpContextAccessorMock = new Mock<IHttpContextAccessor>();
        httpContextAccessorMock.Setup(x => x.HttpContext).Returns(httpContext);

        var serviceWithHttp = new MerchelloStoreSettingsService(
            CreateScopeProvider(_db),
            _cacheServiceMock.Object,
            CreateOptionsMonitor(new MerchelloSettings()),
            CreateOptionsMonitor(new CheckoutSettings()),
            CreateOptionsMonitor(new AbandonedCheckoutSettings()),
            CreateOptionsMonitor(new InvoiceReminderSettings()),
            CreateOptionsMonitor(new EmailSettings()),
            httpContextAccessorMock.Object,
            new Mock<IMediaUrlResolver>().Object,
            new Mock<ILogger<MerchelloStoreSettingsService>>().Object,
            CreateOptionsMonitor(new ProtocolSettings()));

        var editableDto = await serviceWithHttp.GetStoreConfigurationAsync(CancellationToken.None);
        editableDto.Store.WebsiteUrl.ShouldBeNullOrEmpty();

        var runtime = await serviceWithHttp.GetRuntimeSettingsAsync(CancellationToken.None);
        runtime.Merchello.Store.WebsiteUrl.ShouldBe("https://localhost:44321");
    }

    [Fact]
    public async Task SaveStoreConfiguration_PreservesCheckoutInfraOptions_AndAllowsClearingCountryNameAndAddress()
    {
        var serviceWithZeroExpiration = new MerchelloStoreSettingsService(
            CreateScopeProvider(_db),
            _cacheServiceMock.Object,
            CreateOptionsMonitor(new MerchelloSettings()),
            CreateOptionsMonitor(new CheckoutSettings
            {
                UnpaidInvoiceExpirationHours = 0,
                UnpaidInvoiceExpirationIntervalMinutes = 15
            }),
            CreateOptionsMonitor(new AbandonedCheckoutSettings()),
            CreateOptionsMonitor(new InvoiceReminderSettings()),
            CreateOptionsMonitor(new EmailSettings()),
            new Mock<IHttpContextAccessor>().Object,
            new Mock<IMediaUrlResolver>().Object,
            new Mock<ILogger<MerchelloStoreSettingsService>>().Object,
            CreateOptionsMonitor(new ProtocolSettings()));

        // Save non-empty values first
        await serviceWithZeroExpiration.SaveStoreConfigurationAsync(new StoreConfigurationDto
        {
            Store = new StoreConfigurationStorePanelDto
            {
                Name = "Initial Name",
                Address = "10 Main St",
                DefaultShippingCountry = "GB"
            }
        }, CancellationToken.None);

        // Now explicitly clear Name, Address, DefaultShippingCountry
        var cleared = await serviceWithZeroExpiration.SaveStoreConfigurationAsync(new StoreConfigurationDto
        {
            Store = new StoreConfigurationStorePanelDto
            {
                Name = "",
                Address = "",
                DefaultShippingCountry = ""
            }
        }, CancellationToken.None);

        cleared.Success.ShouldBeTrue();
        cleared.ResultObject!.Store.Name.ShouldBeEmpty();
        cleared.ResultObject.Store.Address.ShouldBeEmpty();
        cleared.ResultObject.Store.DefaultShippingCountry.ShouldBeNull();

        var runtime = await serviceWithZeroExpiration.GetRuntimeSettingsAsync(CancellationToken.None);
        runtime.Merchello.Store.Name.ShouldBeEmpty();
        runtime.Merchello.Store.Address.ShouldBeEmpty();
        runtime.Merchello.DefaultShippingCountry.ShouldBeNull();
        runtime.Checkout.UnpaidInvoiceExpirationHours.ShouldBe(0);
        runtime.Checkout.UnpaidInvoiceExpirationIntervalMinutes.ShouldBe(15);
    }

    [Fact]
    public async Task SaveStoreConfiguration_SyncsPolicyUrlsWithUcp_AndPopulatesRuntimeProtocols()
    {
        var result = await _service.SaveStoreConfigurationAsync(new StoreConfigurationDto
        {
            Policies = new StoreConfigurationPoliciesDto
            {
                TermsUrl = "https://shop.example/terms",
                PrivacyUrl = "https://shop.example/privacy"
            },
            Ucp = new StoreConfigurationUcpDto
            {
                WebhookTimeoutSeconds = 45,
                CapabilityCart = true,
                CapabilityCatalogSearch = true,
                ExtensionBuyerConsent = true
            }
        }, CancellationToken.None);

        result.Success.ShouldBeTrue();
        result.ResultObject!.Policies.TermsUrl.ShouldBe("https://shop.example/terms");
        result.ResultObject.Policies.PrivacyUrl.ShouldBe("https://shop.example/privacy");
        result.ResultObject.Ucp.TermsUrl.ShouldBe("https://shop.example/terms");
        result.ResultObject.Ucp.PrivacyUrl.ShouldBe("https://shop.example/privacy");
        result.ResultObject.Ucp.CapabilityCart.ShouldBe(true);
        result.ResultObject.Ucp.CapabilityCatalogSearch.ShouldBe(true);
        result.ResultObject.Ucp.ExtensionBuyerConsent.ShouldBe(true);

        var runtime = await _service.GetRuntimeSettingsAsync(CancellationToken.None);
        runtime.Merchello.Store.TermsUrl.ShouldBe("https://shop.example/terms");
        runtime.Merchello.Store.PrivacyUrl.ShouldBe("https://shop.example/privacy");
        runtime.Protocols.Ucp.WebhookTimeoutSeconds.ShouldBe(45);
        runtime.Protocols.Ucp.Capabilities.Cart.ShouldBeTrue();
        runtime.Protocols.Ucp.Capabilities.CatalogSearch.ShouldBeTrue();
        runtime.Protocols.Ucp.Extensions.BuyerConsent.ShouldBeTrue();
    }

    [Fact]
    public async Task SwitchStoreMode_ToSimpleWithZeroWarehouses_ClearsStaleDefaultWarehouseId()
    {
        var staleWarehouseId = Guid.NewGuid();
        await _service.ApplySetupStateAsync(new ApplyStoreSetupParameters
        {
            StoreMode = StoreMode.Advanced,
            DefaultWarehouseId = staleWarehouseId,
            StoreName = "Warehouse Shop",
            StoreCurrencyCode = "USD"
        }, CancellationToken.None);

        var switchResult = await _service.SwitchStoreModeAsync(StoreMode.Simple, CancellationToken.None);
        switchResult.Success.ShouldBeTrue();
        switchResult.ResultObject!.Store.DefaultWarehouseId.ShouldBeNull();
    }

    [Fact]
    public async Task SetGettingStartedDismissed_PreservesAutoDetectedAdvancedMode_ForExistingMultiWarehouseStore()
    {
        _db.Warehouses.AddRange(
            new Warehouse { Name = "WH A", Code = "WHA", DateCreated = DateTime.UtcNow.AddMinutes(-2) },
            new Warehouse { Name = "WH B", Code = "WHB", DateCreated = DateTime.UtcNow.AddMinutes(-1) });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var dismissResult = await _service.SetGettingStartedDismissedAsync(true, CancellationToken.None);
        dismissResult.Success.ShouldBeTrue();

        var runtime = await _service.GetRuntimeSettingsAsync(CancellationToken.None);
        runtime.GettingStartedDismissed.ShouldBeTrue();
        runtime.StoreMode.ShouldBe(StoreMode.Advanced);
        runtime.SetupCompleted.ShouldBeTrue();
    }

    [Fact]
    public async Task CheckoutPolicies_FallbackUrlsAndStandaloneController_RenderDbContentAndRespectEnableCheckout()
    {
        var current = await _service.GetStoreConfigurationAsync(CancellationToken.None);

        // 1. Empty TipTap markup does NOT activate fallback URLs
        current.Policies.RefundPolicyUrl = null;
        current.Policies.ShippingPolicyUrl = null;
        current.Policies.RefundPolicyContent = """{"markup":"<p></p>","blocks":{}}""";
        current.Policies.ShippingPolicyContent = null;
        var saveEmpty = await _service.SaveStoreConfigurationAsync(current, CancellationToken.None);
        saveEmpty.Success.ShouldBeTrue();

        var emptyRuntime = await _service.GetRuntimeSettingsAsync(CancellationToken.None);
        emptyRuntime.Merchello.Store.RefundPolicyUrl.ShouldBeNull();
        emptyRuntime.Merchello.Store.ShippingPolicyUrl.ShouldBeNull();

        // 2. Populated TipTap content with blank URLs resolves to built-in checkout policy routes
        current.Policies.RefundPolicyContent = """{"markup":"<p>30-day refunds accepted.</p>","blocks":{}}""";
        current.Policies.ShippingPolicyContent = """{"markup":"<p>Ships within 2 business days.</p>","blocks":{}}""";
        var savePopulated = await _service.SaveStoreConfigurationAsync(current, CancellationToken.None);
        savePopulated.Success.ShouldBeTrue();

        var populatedRuntime = await _service.GetRuntimeSettingsAsync(CancellationToken.None);
        populatedRuntime.Merchello.Store.RefundPolicyUrl.ShouldBe("/checkout/refund-policy");
        populatedRuntime.Merchello.Store.ShippingPolicyUrl.ShouldBe("/checkout/shipping-policy");

        // Backoffice DTO preserves blank custom URL fields (does not overwrite with built-in route)
        var backofficeConfig = await _service.GetStoreConfigurationAsync(CancellationToken.None);
        backofficeConfig.Policies.RefundPolicyUrl.ShouldBeNull();
        backofficeConfig.Policies.ShippingPolicyUrl.ShouldBeNull();

        // 3. CheckoutPoliciesController renders DB-backed rich text content
        var richTextRendererMock = new Mock<IRichTextRenderer>();
        richTextRendererMock
            .Setup(r => r.RenderAsync(It.IsAny<string?>()))
            .ReturnsAsync((string? json) => new HtmlEncodedString(
                json?.Contains("30-day", StringComparison.Ordinal) == true
                    ? "<p>30-day refunds accepted.</p>"
                    : "<p>Ships within 2 business days.</p>"));

        var controller = new CheckoutPoliciesController(
            _service,
            richTextRendererMock.Object,
            NullLogger<CheckoutPoliciesController>.Instance,
            Options.Create(new MerchelloSettings { EnableCheckout = true }));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var refundResult = await controller.RefundPolicy(CancellationToken.None);
        var refundView = refundResult.ShouldBeOfType<ViewResult>();
        refundView.ViewName.ShouldBe("Checkout/PolicyPage");
        var refundVm = refundView.Model.ShouldBeOfType<CheckoutPolicyPageViewModel>();
        refundVm.RenderedHtml.ShouldBe("<p>30-day refunds accepted.</p>");

        var shippingResult = await controller.ShippingPolicy(CancellationToken.None);
        var shippingView = shippingResult.ShouldBeOfType<ViewResult>();
        var shippingVm = shippingView.Model.ShouldBeOfType<CheckoutPolicyPageViewModel>();
        shippingVm.RenderedHtml.ShouldBe("<p>Ships within 2 business days.</p>");

        // 4. Disabled checkout returns 404 NotFound
        var disabledController = new CheckoutPoliciesController(
            _service,
            richTextRendererMock.Object,
            NullLogger<CheckoutPoliciesController>.Instance,
            Options.Create(new MerchelloSettings { EnableCheckout = false }));
        (await disabledController.RefundPolicy(CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
        (await disabledController.ShippingPolicy(CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task GetRuntimeSettingsAsync_WhenDatabaseLookupThrows_DoesNotCacheErrorFallbackSnapshot()
    {
        var storeKey = $"fallback-test-{Guid.NewGuid():N}";
        MerchelloStoreSettingsService.ClearRuntimeSnapshotCache(storeKey);

        try
        {
            var storeContextMock = new Mock<Merchello.Core.Settings.Services.Interfaces.IStoreContext>();
            storeContextMock.SetupGet(x => x.CurrentStoreKey).Returns(storeKey);

            var failReads = true;
            var cacheMock = new Mock<ICacheService>();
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
                    CancellationToken ct) =>
                {
                    if (failReads)
                    {
                        throw new SqliteException("SQLite Error 1: 'no such table: merchelloStores'.", 1);
                    }

                    return factory(ct);
                });

            var mediaUrlResolverMock = new Mock<IMediaUrlResolver>();
            var service = new MerchelloStoreSettingsService(
                CreateScopeProvider(_db),
                cacheMock.Object,
                CreateOptionsMonitor(new MerchelloSettings { StoreCurrencyCode = "USD" }),
                CreateOptionsMonitor(new CheckoutSettings()),
                CreateOptionsMonitor(new AbandonedCheckoutSettings()),
                CreateOptionsMonitor(new InvoiceReminderSettings()),
                CreateOptionsMonitor(new EmailSettings()),
                new Mock<IHttpContextAccessor>().Object,
                mediaUrlResolverMock.Object,
                new Mock<ILogger<MerchelloStoreSettingsService>>().Object,
                storeContext: storeContextMock.Object);

            // While DB fails (e.g., mid-migration), GetRuntimeSettingsAsync falls back to in-memory defaults
            // WITHOUT poisoning RuntimeSnapshotCache for 5 minutes.
            var fallback = await service.GetRuntimeSettingsAsync(CancellationToken.None);
            fallback.Merchello.StoreCurrencyCode.ShouldBe("USD");
            service.TryGetCachedRuntimeSettings().ShouldBeNull();

            // Persist a real store row with GBP and re-enable DB reads.
            _db.MerchelloStores.Add(new MerchelloStore
            {
                StoreKey = storeKey,
                DisplayName = "Recovered UK Store",
                StoreName = "Recovered UK Store",
                StoreCurrencyCode = "GBP",
                DefaultShippingCountry = "GB",
                SetupCompleted = true
            });
            await _db.SaveChangesAsync();
            _db.ChangeTracker.Clear();

            failReads = false;

            var recovered = await service.GetRuntimeSettingsAsync(CancellationToken.None);
            recovered.Merchello.StoreCurrencyCode.ShouldBe("GBP");
            recovered.Merchello.Store.Name.ShouldBe("Recovered UK Store");
            recovered.SetupCompleted.ShouldBeTrue();

            var cachedSnapshot = service.TryGetCachedRuntimeSettings();
            cachedSnapshot.ShouldNotBeNull();
            cachedSnapshot.Merchello.StoreCurrencyCode.ShouldBe("GBP");

            // A subsequent transient DB error must not overwrite the previously valid cached snapshot either.
            failReads = true;
            var transientFallback = await service.GetRuntimeSettingsAsync(CancellationToken.None);
            transientFallback.Merchello.StoreCurrencyCode.ShouldBe("USD");
            service.TryGetCachedRuntimeSettings()!.Merchello.StoreCurrencyCode.ShouldBe("GBP");
        }
        finally
        {
            MerchelloStoreSettingsService.ClearRuntimeSnapshotCache(storeKey);
        }
    }

    [Fact]
    public async Task SaveStoreConfiguration_PersistsExpressCheckoutLayout_AndRejectsInvalidValues()
    {
        var singleColumnResult = await _service.SaveStoreConfigurationAsync(new StoreConfigurationDto
        {
            Checkout = new StoreConfigurationCheckoutDto
            {
                ExpressCheckoutLayout = "SingleColumn"
            }
        }, CancellationToken.None);

        singleColumnResult.Success.ShouldBeTrue();
        singleColumnResult.ResultObject.ShouldNotBeNull();
        singleColumnResult.ResultObject.Checkout.ExpressCheckoutLayout.ShouldBe("SingleColumn");

        var runtimeSingle = await _service.GetRuntimeSettingsAsync(CancellationToken.None);
        runtimeSingle.Checkout.ExpressCheckoutLayout.ShouldBe(ExpressCheckoutLayout.SingleColumn);

        var twoColumnsResult = await _service.SaveStoreConfigurationAsync(new StoreConfigurationDto
        {
            Checkout = new StoreConfigurationCheckoutDto
            {
                ExpressCheckoutLayout = "TwoColumns"
            }
        }, CancellationToken.None);

        twoColumnsResult.Success.ShouldBeTrue();
        twoColumnsResult.ResultObject!.Checkout.ExpressCheckoutLayout.ShouldBe("TwoColumns");

        var runtimeTwo = await _service.GetRuntimeSettingsAsync(CancellationToken.None);
        runtimeTwo.Checkout.ExpressCheckoutLayout.ShouldBe(ExpressCheckoutLayout.TwoColumns);

        var invalidResult = await _service.SaveStoreConfigurationAsync(new StoreConfigurationDto
        {
            Checkout = new StoreConfigurationCheckoutDto
            {
                ExpressCheckoutLayout = "ThreeColumns"
            }
        }, CancellationToken.None);

        invalidResult.Success.ShouldBeFalse();
        invalidResult.Messages.ShouldContain(m =>
            m.Message != null && m.Message.Contains("Express Checkout Layout", StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private static IOptionsMonitor<T> CreateOptionsMonitor<T>(T value) where T : class
    {
        var monitor = new Mock<IOptionsMonitor<T>>();
        monitor.Setup(x => x.CurrentValue).Returns(value);
        monitor.Setup(x => x.Get(It.IsAny<string>())).Returns(value);
        return monitor.Object;
    }

    private static IEFCoreScopeProvider<MerchelloDbContext> CreateScopeProvider(MerchelloDbContext db)
    {
        var scopeProviderMock = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        scopeProviderMock
            .Setup(p => p.CreateScope(It.IsAny<RepositoryCacheMode>(), It.IsAny<bool?>()))
            .Returns(() =>
            {
                var scopeMock = new Mock<IEfCoreScope<MerchelloDbContext>>();
                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<MerchelloStore>>>()))
                    .Returns((Func<MerchelloDbContext, Task<MerchelloStore>> func) => func(db));
                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<MerchelloStore?>>>()))
                    .Returns((Func<MerchelloDbContext, Task<MerchelloStore?>> func) => func(db));
                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<bool>>>()))
                    .Returns((Func<MerchelloDbContext, Task<bool>> func) => func(db));
                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<(MerchelloStore? Store, bool HasInvoices)>>>()))
                    .Returns((Func<MerchelloDbContext, Task<(MerchelloStore? Store, bool HasInvoices)>> func) => func(db));
                scopeMock.Setup(s => s.Complete()).Returns(true);
                return scopeMock.Object;
            });

        return scopeProviderMock.Object;
    }
}
