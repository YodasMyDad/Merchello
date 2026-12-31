using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Merchello.Core;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Caching.Models;
using Merchello.Core.Caching.Services;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Data;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Services;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Dtos;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Shipping;

/// <summary>
/// End-to-end verification tests for the shipping, country/currency, locality, DataSync,
/// express checkout, and product feed shipping/VAT audit fixes.
/// </summary>
[Collection("Integration Tests")]
public class ShippingAuditAndMigrationTests : IClassFixture<ServiceTestFixture>
{
    private static readonly XNamespace GoogleNs = "http://base.google.com/ns/1.0";
    private static readonly JsonSerializerOptions CamelJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ServiceTestFixture _fixture;

    public ShippingAuditAndMigrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
    }

    #region Part 1 #1: FixedCost null vs 0 preservation & destination-only eligibility

    [Fact]
    public async Task FlatRateOption_NullFixedCost_RemainsDestinationOnly_WhileZeroIsFreeFallback()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("UK Hub", "GB");
        dataBuilder.AddServiceRegion(warehouse, "GB");
        dataBuilder.AddServiceRegion(warehouse, "DE");
        dataBuilder.AddServiceRegion(warehouse, "US");
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var optionService = _fixture.GetService<IShippingOptionService>();
        var costResolver = _fixture.GetService<IShippingCostResolver>();
        var eligibility = _fixture.GetService<IShippingOptionEligibilityService>();

        // Create destination-only option with FixedCost = null
        var createRes = await optionService.CreateAsync(new CreateShippingOptionDto
        {
            Name = "Standard International",
            WarehouseId = warehouse.Id,
            FixedCost = null,
            DaysFrom = 2,
            DaysTo = 11,
            IsEnabled = true,
            ProviderKey = "flat-rate"
        });
        createRes.Success.ShouldBeTrue();
        var created = createRes.ResultObject!;
        created.FixedCost.ShouldBeNull();

        // Assign destination costs only to DE (and NOT US or GB) via batch endpoint
        var batchRes = await optionService.BatchUpsertCostsAsync(created.Id, new BatchShippingCostsDto
        {
            CountryCodes = ["DE"],
            Cost = 14.50m,
            UpdateExisting = false
        });
        batchRes.Success.ShouldBeTrue();
        batchRes.ResultObject!.CreatedCount.ShouldBe(1);

        // Re-save option with FixedCost = null (simulating Backoffice edit & save)
        var updateRes = await optionService.UpdateAsync(created.Id, new CreateShippingOptionDto
        {
            Name = "Standard International",
            WarehouseId = warehouse.Id,
            FixedCost = null,
            DaysFrom = 2,
            DaysTo = 11,
            IsEnabled = true,
            ProviderKey = "flat-rate"
        });
        updateRes.Success.ShouldBeTrue();
        updateRes.ResultObject!.FixedCost.ShouldBeNull();

        var reloaded = await optionService.GetByIdAsync(created.Id);
        reloaded.ShouldNotBeNull();
        reloaded!.FixedCost.ShouldBeNull();
        reloaded.DestinationSummary.ShouldBe("DE");

        await using var db = _fixture.CreateDbContext();
        var entity = await db.ShippingOptions.SingleAsync(o => o.Id == created.Id);

        // Listed destination DE resolves 14.50; unlisted US and GB MUST return null (ineligible, NOT $0 free!)
        costResolver.GetTotalShippingCost(entity, "DE", null).ShouldBe(14.50m);
        costResolver.GetTotalShippingCost(entity, "US", null).ShouldBeNull();
        costResolver.GetTotalShippingCost(entity, "GB", null).ShouldBeNull();
        eligibility.GetEligibleOptions([entity], "DE", null).ShouldNotBeEmpty();
        eligibility.GetEligibleOptions([entity], "US", null).ShouldBeEmpty();

        // Now explicitly set FixedCost = 0 (Free shipping fallback) -> unlisted US becomes eligible at 0.00
        var freeUpdate = await optionService.UpdateAsync(created.Id, new CreateShippingOptionDto
        {
            Name = "Standard International",
            WarehouseId = warehouse.Id,
            FixedCost = 0m,
            DaysFrom = 2,
            DaysTo = 11,
            IsEnabled = true,
            ProviderKey = "flat-rate"
        });
        freeUpdate.Success.ShouldBeTrue();
        freeUpdate.ResultObject!.FixedCost.ShouldBe(0m);

        await using var db2 = _fixture.CreateDbContext();
        var freeEntity = await db2.ShippingOptions.SingleAsync(o => o.Id == created.Id);
        costResolver.GetTotalShippingCost(freeEntity, "DE", null).ShouldBe(14.50m);
        costResolver.GetTotalShippingCost(freeEntity, "US", null).ShouldBe(0m);
        eligibility.GetEligibleOptions([freeEntity], "US", null).ShouldNotBeEmpty();
    }

    #endregion

    #region Part 1 #2: Country-to-currency mappings, Frankfurter list, and basket currency sync

    [Fact]
    public void CountryCurrencyMapping_MapsEurozoneBgHr_CrownDependencies_AndFrankfurterCurrencies()
    {
        var mapper = new CountryCurrencyMappingService();

        // Confirmed bugs: Bulgaria (Eurozone Jan 2026) and Croatia (Eurozone Jan 2023)
        mapper.GetCurrencyForCountry("BG").ShouldBe("EUR");
        mapper.GetCurrencyForCountry("HR").ShouldBe("EUR");
        mapper.GetCurrencyForCountry(" hr ").ShouldBe("EUR");

        // Crown dependencies & European non-EU
        mapper.GetCurrencyForCountry("GG").ShouldBe("GBP");
        mapper.GetCurrencyForCountry("JE").ShouldBe("GBP");
        mapper.GetCurrencyForCountry("IM").ShouldBe("GBP");
        mapper.GetCurrencyForCountry("IS").ShouldBe("ISK");
        mapper.GetCurrencyForCountry("TR").ShouldBe("TRY");
        mapper.GetCurrencyForCountry("CH").ShouldBe("CHF");
        mapper.GetCurrencyForCountry("NO").ShouldBe("NOK");
        mapper.GetCurrencyForCountry("AD").ShouldBe("EUR");
        mapper.GetCurrencyForCountry("MC").ShouldBe("EUR");
        mapper.GetCurrencyForCountry("ME").ShouldBe("EUR");

        // Frankfurter metadata advertises current 30 ECB currencies and excludes retired BGN/HRK
        var frankfurter = new FrankfurterExchangeRateProvider(Mock.Of<IHttpClientFactory>(), NullLogger<FrankfurterExchangeRateProvider>.Instance);
        frankfurter.Metadata.SupportedCurrencies.ShouldContain("EUR");
        frankfurter.Metadata.SupportedCurrencies.ShouldContain("GBP");
        frankfurter.Metadata.SupportedCurrencies.ShouldContain("USD");
        frankfurter.Metadata.SupportedCurrencies.ShouldContain("ISK");
        frankfurter.Metadata.SupportedCurrencies.ShouldNotContain("BGN");
        frankfurter.Metadata.SupportedCurrencies.ShouldNotContain("HRK");
    }

    [Fact]
    public async Task BasketCurrencySync_SwitchesToEurForBgAndHr_AndFallsBackToStoreCurrencyWhenFxMissing()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("UK Hub", "GB");
        dataBuilder.AddServiceRegion(warehouse, "GB");
        dataBuilder.AddServiceRegion(warehouse, "BG");
        dataBuilder.AddServiceRegion(warehouse, "HR");
        dataBuilder.AddServiceRegion(warehouse, "UA");
        dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 10m);
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 0m);
        var root = dataBuilder.CreateProductRoot("Gi", taxGroup);
        var product = dataBuilder.CreateProduct("Gi A2", root, price: 100m);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Configure FX rates for GBP and EUR, intentionally leaving UAH (Ukraine) WITHOUT an FX rate!
        _fixture.SetExchangeRate("GBP", "USD", 1.25m);
        _fixture.SetExchangeRate("EUR", "USD", 1.10m);
        _fixture.SetExchangeRateUnavailable("USD", "UAH");
        _fixture.SetExchangeRateUnavailable("UAH", "USD");

        var basketCalc = new BasketCalculationService(
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<IShippingQuoteService>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", DefaultShippingCountry = "GB" }),
            NullLogger<BasketCalculationService>.Instance,
            countryCurrencyMappingService: new CountryCurrencyMappingService(),
            marketService: _fixture.GetService<IMarketService>());

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var basket = checkoutService.CreateBasket("USD", "$");
        var lineItem = checkoutService.CreateLineItem(product, 1);
        await checkoutService.AddToBasketAsync(basket, lineItem, "GB");

        // 1. Start in GB -> GBP
        await basketCalc.SyncBasketCurrencyToCountryAsync(basket, "GB");
        basket.Currency.ShouldBe("GBP");

        // 2. Switch to Bulgaria (BG) -> EUR (NOT stuck on GBP!)
        await basketCalc.SyncBasketCurrencyToCountryAsync(basket, "BG");
        basket.Currency.ShouldBe("EUR");

        // 3. Switch to Croatia (HR) -> EUR
        await basketCalc.SyncBasketCurrencyToCountryAsync(basket, "HR");
        basket.Currency.ShouldBe("EUR");

        // 4. Switch to Ukraine (UA -> UAH has no FX rate) -> MUST fall back to store currency USD, NOT stay stuck in EUR!
        await basketCalc.SyncBasketCurrencyToCountryAsync(basket, "UA");
        basket.Currency.ShouldBe("USD");

        // 5. Market currency override takes precedence over country default mapping
        var marketService = _fixture.GetService<IMarketService>();
        var marketRes = await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "Bulgaria GBP Market",
            CurrencyCode = "GBP",
            CountryCodes = ["BG"],
            IsActive = true
        });
        marketRes.Success.ShouldBeTrue();

        await basketCalc.SyncBasketCurrencyToCountryAsync(basket, "BG");
        basket.Currency.ShouldBe("GBP");
    }

    #endregion

    #region Part 1 #3 & Part 3: Product Feeds VAT alignment & shipping/stock scoping

    [Fact]
    public async Task GoogleProductFeed_GrossPricingStore_RespectsEnableCrossBorderDynamicVat_AndScopesStockAndShipping()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("UK 20%", 20m);
        var warehouse = dataBuilder.CreateWarehouse("UK Hub", "GB");
        dataBuilder.AddServiceRegion(warehouse, "GB");
        dataBuilder.AddServiceRegion(warehouse, "DE");
        dataBuilder.AddServiceRegion(warehouse, "US");

        // Two options with same name & destination DE: cheaper one should win deduplication
        var fastDe = dataBuilder.CreateShippingOption("Standard International", warehouse, fixedCost: 0m, daysFrom: 2, daysTo: 11);
        fastDe.FixedCost = null;
        fastDe.SetShippingCosts(
        [
            new ShippingCost { ShippingOptionId = fastDe.Id, CountryCode = "DE", Cost = 15m },
            new ShippingCost { ShippingOptionId = fastDe.Id, CountryCode = "GB", Cost = 6m },
            new ShippingCost { ShippingOptionId = fastDe.Id, CountryCode = "US", Cost = 20m }
        ]);

        var expensiveDe = dataBuilder.CreateShippingOption("Standard International", warehouse, fixedCost: 0m, daysFrom: 5, daysTo: 14);
        expensiveDe.FixedCost = null;
        expensiveDe.SetShippingCosts(
        [
            new ShippingCost { ShippingOptionId = expensiveDe.Id, CountryCode = "DE", Cost = 25m }
        ]);

        var nextDayUk = dataBuilder.CreateShippingOption("Next Day UK", warehouse, fixedCost: 0m, daysFrom: 3, daysTo: 5, isNextDay: true);
        nextDayUk.FixedCost = null;
        nextDayUk.SetShippingCosts(
        [
            new ShippingCost { ShippingOptionId = nextDayUk.Id, CountryCode = "GB", Cost = 12m }
        ]);

        var productType = dataBuilder.CreateProductType("Apparel", "apparel");
        var root = dataBuilder.CreateProductRoot("BJJ Gi", taxGroup, productType);
        root.RootUrl = "/products/bjj-gi";
        var product = dataBuilder.CreateProduct("BJJ Gi A2", root, price: 120m);
        product.Sku = "GI-A2";
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 8);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(x => x.GetApplicableRateAsync(taxGroup.Id, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string country, string? _, CancellationToken _) =>
                country.ToUpperInvariant() switch
                {
                    "GB" => 20m,
                    "DE" => 19m,
                    _ => 0m
                });

        var taxProviderManagerMock = new Mock<ITaxProviderManager>();
        taxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string country, string? _, CancellationToken _) =>
                country.ToUpperInvariant() switch
                {
                    "GB" => ShippingTaxConfigurationResult.FixedRate(20m),
                    "DE" => ShippingTaxConfigurationResult.FixedRate(19m),
                    _ => ShippingTaxConfigurationResult.NotTaxed()
                });

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredShippingProvider>());

        // Jitsunami-style store: USD store currency, PricesIncludeTax = true, ShippingPricesIncludeTax = true,
        // HomeTaxCountryCode = GB, EnableCrossBorderDynamicVat = false
        var settings = new MerchelloSettings
        {
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "GB",
            HomeTaxCountryCode = "GB",
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            EnableCrossBorderDynamicVat = false,
            Store = new StoreSettings { Name = "Jitsunami", WebsiteUrl = "https://jitsunami.example" }
        };

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings { Merchello = settings });

        var mediaMock = new Mock<IProductFeedMediaUrlResolver>();
        mediaMock.Setup(x => x.ResolveMediaUrl(It.IsAny<string>())).Returns<string>(v => v);

        var resolverRegistryMock = new Mock<IProductFeedResolverRegistry>();
        resolverRegistryMock.Setup(r => r.GetResolvers()).Returns([]);

        var generator = new GoogleProductFeedGenerator(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IExchangeRateCache>(),
            taxServiceMock.Object,
            resolverRegistryMock.Object,
            mediaMock.Object,
            _fixture.GetService<IShippingOptionEligibilityService>(),
            shippingProviderManagerMock.Object,
            _fixture.GetService<IHttpContextAccessor>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(settings),
            NullLogger<GoogleProductFeedGenerator>.Instance,
            storeSettingsMock.Object,
            taxProviderManager: taxProviderManagerMock.Object);

        var shippingOpts = JsonSerializer.Serialize(new ProductFeedOptions
        {
            IncludeShippingRates = true,
            ScopeStockToTargetCountry = true
        }, CamelJson);

        // 1. DE feed with EnableCrossBorderDynamicVat = false -> NO home VAT strip: exact 120.00 USD & 15.00 USD (deduped to cheapest!)
        var deFeed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "DE Feed",
            Slug = "de-feed",
            CountryCode = "DE",
            CurrencyCode = "USD",
            LanguageCode = "de",
            IncludeTaxInPrice = true,
            OptionsJson = shippingOpts
        };
        var deXml = XDocument.Parse((await generator.GenerateAsync(deFeed)).Xml);
        var deItem = deXml.Descendants("item").Single();
        deItem.Element(GoogleNs + "price")!.Value.ShouldBe("120.00 USD");
        deItem.Element(GoogleNs + "availability")!.Value.ShouldBe("in_stock");
        var deShippingElements = deItem.Elements(GoogleNs + "shipping").ToList();
        deShippingElements.Count.ShouldBe(1); // Duplicate "Standard International" deduped to cheaper $15 option
        deShippingElements[0].Element(GoogleNs + "price")!.Value.ShouldBe("15.00 USD");

        // 2. GB feed -> Next Day UK option gets min/max transit time = 1/1
        var gbFeed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "GB Feed",
            Slug = "gb-feed",
            CountryCode = "GB",
            CurrencyCode = "USD",
            LanguageCode = "en",
            IncludeTaxInPrice = true,
            OptionsJson = shippingOpts
        };
        var gbXml = XDocument.Parse((await generator.GenerateAsync(gbFeed)).Xml);
        var gbItem = gbXml.Descendants("item").Single();
        var nextDayEl = gbItem.Elements(GoogleNs + "shipping")
            .Single(s => s.Element(GoogleNs + "service")?.Value == "Next Day UK");
        nextDayEl.Element(GoogleNs + "min_transit_time")!.Value.ShouldBe("1");
        nextDayEl.Element(GoogleNs + "max_transit_time")!.Value.ShouldBe("1");

        // 3. Unserviceable JP feed with ScopeStockToTargetCountry = true -> out_of_stock (NOT in_stock!)
        var jpFeed = new ProductFeed
        {
            Id = Guid.NewGuid(),
            Name = "JP Feed",
            Slug = "jp-feed",
            CountryCode = "JP",
            CurrencyCode = "USD",
            LanguageCode = "ja",
            IncludeTaxInPrice = true,
            OptionsJson = shippingOpts
        };
        var jpXml = XDocument.Parse((await generator.GenerateAsync(jpFeed)).Xml);
        var jpItem = jpXml.Descendants("item").Single();
        jpItem.Element(GoogleNs + "availability")!.Value.ShouldBe("out_of_stock");

        // 4. EnableCrossBorderDynamicVat = true -> DE strips UK 20% VAT & applies DE 19% VAT (120 / 1.20 * 1.19 = 119.00)
        settings.EnableCrossBorderDynamicVat = true;
        var deDynXml = XDocument.Parse((await generator.GenerateAsync(deFeed)).Xml);
        var deDynItem = deDynXml.Descendants("item").Single();
        deDynItem.Element(GoogleNs + "price")!.Value.ShouldBe("119.00 USD");
        deDynItem.Element(GoogleNs + "shipping")!.Element(GoogleNs + "price")!.Value.ShouldBe("14.88 USD");
    }

    #endregion

    #region Part 2: Batch multi-country APIs, cache invalidation, tier overlap, DataSync duplicate names

    [Fact]
    public async Task WarehouseAndShippingBatchApis_PersistAtomically_InvalidateLocationsCache_AndRejectOverlappingTiers()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("UK Hub", "GB");
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var cacheService = CreateRealCacheService();
        var locationsService = new LocationsService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new DefaultLocalityCatalog(cacheService),
            cacheService);
        using var scope = _fixture.CreateScope();
        var warehouseService = ActivatorUtilities.CreateInstance<WarehouseService>(scope.ServiceProvider, cacheService);
        var optionService = _fixture.GetService<IShippingOptionService>();

        // Warm the real locations cache with our unrestricted warehouse
        var initialCountries = await locationsService.GetAvailableCountriesAsync(new GetAvailableCountriesParameters());
        initialCountries.Count.ShouldBeGreaterThan(50); // No regions = ships everywhere

        // Batch-add 4 countries atomically
        var batchRegions = await warehouseService.AddServiceRegionsBatchAsync(warehouse.Id, new CreateServiceRegionsBatchDto
        {
            CountryCodes = ["GB", "DE", "BG", "HR"],
            IsExcluded = false,
            UpdateExisting = false
        });
        batchRegions.Success.ShouldBeTrue();
        batchRegions.ResultObject!.CreatedCount.ShouldBe(4);
        batchRegions.ResultObject.SkippedCount.ShouldBe(0);

        // Cache MUST be invalidated immediately so LocationsService returns only those 4 countries
        var restrictedCountries = await locationsService.GetAvailableCountriesAsync(new GetAvailableCountriesParameters());
        restrictedCountries.Select(c => c.Code).OrderBy(c => c).ShouldBe(["BG", "DE", "GB", "HR"]);

        // Re-adding overlapping codes with UpdateExisting = false skips duplicates; UpdateExisting = true updates IsExcluded
        var skipResult = await warehouseService.AddServiceRegionsBatchAsync(warehouse.Id, new CreateServiceRegionsBatchDto
        {
            CountryCodes = ["DE", "US"],
            IsExcluded = false,
            UpdateExisting = false
        });
        skipResult.Success.ShouldBeTrue();
        skipResult.ResultObject!.CreatedCount.ShouldBe(1);
        skipResult.ResultObject.SkippedCount.ShouldBe(1);

        var updateModeResult = await warehouseService.AddServiceRegionsBatchAsync(warehouse.Id, new CreateServiceRegionsBatchDto
        {
            CountryCodes = ["US"],
            IsExcluded = true,
            UpdateExisting = true
        });
        updateModeResult.Success.ShouldBeTrue();
        updateModeResult.ResultObject!.UpdatedCount.ShouldBe(1);

        // Create flat-rate option and batch-upsert destination costs
        var optRes = await optionService.CreateAsync(new CreateShippingOptionDto
        {
            Name = "EU Tracked",
            WarehouseId = warehouse.Id,
            FixedCost = null,
            DaysFrom = 2,
            DaysTo = 11,
            ProviderKey = "flat-rate"
        });
        var optionId = optRes.ResultObject!.Id;

        var costAdd = await optionService.BatchUpsertCostsAsync(optionId, new BatchShippingCostsDto
        {
            CountryCodes = ["DE", "BG", "HR"],
            Cost = 12.99m,
            UpdateExisting = false
        });
        costAdd.Success.ShouldBeTrue();
        costAdd.ResultObject!.CreatedCount.ShouldBe(3);

        // Bulk update existing rates to 14.99
        var costUpdate = await optionService.BatchUpsertCostsAsync(optionId, new BatchShippingCostsDto
        {
            CountryCodes = ["DE", "BG", "HR"],
            Cost = 14.99m,
            UpdateExisting = true
        });
        costUpdate.Success.ShouldBeTrue();
        costUpdate.ResultObject!.UpdatedCount.ShouldBe(3);

        // Price tier & quantity tier overlap validation
        var pt1 = await optionService.AddPriceTierAsync(optionId, new CreateShippingPriceTierDto
        {
            CountryCode = "GB",
            MinOrderTotal = 0m,
            MaxOrderTotal = 50m,
            RateMode = ShippingPriceTierRateMode.FixedPerOrder,
            Rate = 4.99m
        });
        pt1.Success.ShouldBeTrue();

        var ptOverlap = await optionService.AddPriceTierAsync(optionId, new CreateShippingPriceTierDto
        {
            CountryCode = "GB",
            MinOrderTotal = 40m,
            MaxOrderTotal = 100m,
            RateMode = ShippingPriceTierRateMode.FixedPerOrder,
            Rate = 0m
        });
        ptOverlap.Success.ShouldBeFalse();

        var qt1 = await optionService.AddQuantityTierAsync(optionId, new CreateShippingQuantityTierDto
        {
            CountryCode = "GB",
            MinQuantity = 1,
            MaxQuantity = 3,
            RateMode = ShippingQuantityTierRateMode.FixedPerOrder,
            Rate = 4.99m
        });
        qt1.Success.ShouldBeTrue();

        var qtOverlap = await optionService.AddQuantityTierAsync(optionId, new CreateShippingQuantityTierDto
        {
            CountryCode = "GB",
            MinQuantity = 2,
            MaxQuantity = 5,
            RateMode = ShippingQuantityTierRateMode.FixedPerOrder,
            Rate = 2.99m
        });
        qtOverlap.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ShippingDataSync_PreservesDuplicateNamedOptionsWithDistinctTransitWindows_AndRoundTripsIdempotently()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("UK Hub", "GB");
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        const string csv =
            "Shipping Option,Warehouse / Location,Country Code,Rate Type,Rate,Currency,Min Delivery Days,Max Delivery Days,Enabled\n" +
            "Standard International,UK Hub,DE,flat,12.00,USD,2,11,true\n" +
            "Standard International,UK Hub,BG,flat,12.00,USD,2,11,true\n" +
            "Standard International,UK Hub,US,flat,18.00,USD,3,17,true\n" +
            "Standard International,UK Hub,CA,flat,18.00,USD,3,17,true\n";

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var importRun = await ImportShippingCsvAsync(dataSyncService, "jitsunami-rates.csv", csv);
        importRun.Status.ShouldBe(DataSyncRunStatus.Completed);
        importRun.ItemsCreated.ShouldBe(2);

        await using (var db = _fixture.CreateDbContext())
        {
            var options = await db.ShippingOptions
                .Where(o => o.WarehouseId == warehouse.Id && o.Name == "Standard International")
                .OrderBy(o => o.DaysFrom)
                .ToListAsync();
            options.Count.ShouldBe(2);

            options[0].DaysFrom.ShouldBe(2);
            options[0].DaysTo.ShouldBe(11);
            options[0].FixedCost.ShouldBeNull();
            options[0].ShippingCosts.Select(c => c.CountryCode).OrderBy(c => c).ShouldBe(["BG", "DE"]);

            options[1].DaysFrom.ShouldBe(3);
            options[1].DaysTo.ShouldBe(17);
            options[1].FixedCost.ShouldBeNull();
            options[1].ShippingCosts.Select(c => c.CountryCode).OrderBy(c => c).ShouldBe(["CA", "US"]);
        }

        // Export and re-import: Option Key ensures lossless idempotent update (0 new options created, 2 updated)
        var exportStart = await dataSyncService.StartExportAsync(new StartDataSyncExportDto
        {
            EntityType = DataSyncEntityType.Shipping,
            SourceAdapterAlias = "shopify-csv"
        }, "test", "Test");
        exportStart.Success.ShouldBeTrue();
        (await dataSyncService.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
        var artifact = await dataSyncService.OpenRunArtifactAsync(exportStart.ResultObject!.Id, "export");
        artifact.ShouldNotBeNull();
        string exportedCsv;
        using (var reader = new StreamReader(artifact!.Value.Stream, Encoding.UTF8))
        {
            exportedCsv = await reader.ReadToEndAsync();
        }
        exportedCsv.ShouldContain("Option Key");
        exportedCsv.ShouldContain("Fixed Cost");

        var reimportRun = await ImportShippingCsvAsync(dataSyncService, "reimport-rates.csv", exportedCsv);
        reimportRun.Status.ShouldBe(DataSyncRunStatus.Completed);
        reimportRun.ItemsCreated.ShouldBe(0);
        reimportRun.ItemsUpdated.ShouldBe(2);
    }

    #endregion

    #region Part 3: Locality data, Checkout validation & Storefront stale cookies

    [Fact]
    public void LocalityData_SpainCanariesAndHkAndUsTerritories_AreCleanAndUnambiguous()
    {
        var es = LocalityData.GetSubdivisions("ES").Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        es.ShouldContain("GC"); // Las Palmas (Canary Islands)
        es.ShouldContain("TF"); // Santa Cruz de Tenerife (Canary Islands)
        es.ShouldContain("PM"); // Balearic Islands
        es.ShouldContain("CE"); // Ceuta
        es.ShouldContain("ML"); // Melilla
        es.ShouldNotContain("AN"); // Stray autonomous community removed
        es.ShouldNotContain("AR");
        es.ShouldNotContain("CN");

        LocalityData.GetSubdivisions("HK").ShouldBeEmpty();
        LocalityData.GetSubdivisions("GB").ShouldBeEmpty();

        var us = LocalityData.GetSubdivisions("US");
        us.ShouldContainKey("CA");
        us.ShouldContainKey("DC");
        us.ShouldContainKey("AA");
        us.ShouldContainKey("AE");
        us.ShouldContainKey("AP");
        us.ShouldContainKey("PR");
        us["VI"].ShouldBe("U.S. Virgin Islands");
    }

    [Fact]
    public async Task CheckoutValidator_AndSaveAddresses_EnforceValidSubdivisionsAndServiceableDestinations()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("UK Hub", "GB");
        dataBuilder.AddServiceRegion(warehouse, "GB");
        dataBuilder.AddServiceRegion(warehouse, "US");
        dataBuilder.AddServiceRegion(warehouse, "US", "HI", isExcluded: true);
        dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 10m);
        var taxGroup = dataBuilder.CreateTaxGroup("No Tax", 0m);
        var root = dataBuilder.CreateProductRoot("Rashguard", taxGroup);
        var product = dataBuilder.CreateProduct("Rashguard L", root, price: 45m);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 5);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var cacheService = CreateRealCacheService();
        var realCatalog = new DefaultLocalityCatalog(cacheService);
        var realLocationsService = new LocationsService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            realCatalog,
            cacheService);
        var validator = new CheckoutValidator(
            Options.Create(new CheckoutSettings()),
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            realCatalog);
        using var scope = _fixture.CreateScope();
        var checkoutService = ActivatorUtilities.CreateInstance<CheckoutService>(scope.ServiceProvider, realLocationsService, realCatalog);

        // 1. Bogus US subdivision rejected
        var bogusErrors = await validator.ValidateAddressRequestAsync(new SaveAddressesRequestDto
        {
            Email = "buyer@example.com",
            BillingAddress = new AddressDto
            {
                Name = "Test Buyer",
                AddressOne = "123 Main St",
                TownCity = "Los Angeles",
                CountryCode = "US",
                RegionCode = "BOGUS",
                PostalCode = "90001"
            },
            ShippingSameAsBilling = true
        });
        bogusErrors.ShouldContainKey("billing.regionCode");

        // 2. Full state name normalizes to canonical RegionCode ("CA")
        var caDto = new AddressDto
        {
            Name = "Test Buyer",
            AddressOne = "123 Main St",
            TownCity = "Los Angeles",
            CountryCode = "US",
            CountyState = "California",
            PostalCode = "90001",
            Phone = "+15551234567"
        };
        var caErrors = await validator.ValidateAddressRequestAsync(new SaveAddressesRequestDto
        {
            Email = "buyer@example.com",
            BillingAddress = caDto,
            ShippingSameAsBilling = true
        });
        caErrors.ShouldBeEmpty();
        caDto.RegionCode.ShouldBe("CA");

        // 3. SaveAddressesAsync rejects unserviceable country (JP) and excluded region (US/HI)
        var basket = checkoutService.CreateBasket("USD", "$");
        await checkoutService.AddToBasketAsync(basket, checkoutService.CreateLineItem(product, 1), "GB");
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });

        var jpResult = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = "buyer@example.com",
            BillingAddress = new AddressDto
            {
                Name = "Test Buyer",
                AddressOne = "1 Shibuya",
                TownCity = "Tokyo",
                CountryCode = "JP",
                PostalCode = "150-0001"
            },
            ShippingSameAsBilling = true
        });
        jpResult.Success.ShouldBeFalse();

        var hiResult = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = "buyer@example.com",
            BillingAddress = new AddressDto
            {
                Name = "Test Buyer",
                AddressOne = "1 Beach Rd",
                TownCity = "Honolulu",
                CountryCode = "US",
                RegionCode = "HI",
                PostalCode = "96815"
            },
            ShippingSameAsBilling = true
        });
        hiResult.Success.ShouldBeFalse();

        // 4. Serviceable US/CA succeeds
        var okResult = await checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = "buyer@example.com",
            BillingAddress = caDto,
            ShippingSameAsBilling = true
        });
        okResult.Success.ShouldBeTrue();
    }

    [Fact]
    public async Task StorefrontContextService_ClearsStaleCountryAndRegionCookies_WhenRemovedFromServiceRegions()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Cookie = $"{Constants.Cookies.ShippingCountry}=JP; {Constants.Cookies.ShippingRegion}=13";
        var accessor = new HttpContextAccessor { HttpContext = httpContext };

        var locationsMock = new Mock<ILocationsService>();
        locationsMock
            .Setup(x => x.GetAvailableCountriesAsync(It.IsAny<GetAvailableCountriesParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CountryAvailability("GB", "United Kingdom")]);
        locationsMock
            .Setup(x => x.GetAvailableRegionsAsync(It.IsAny<GetAvailableRegionsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var localityCatalog = _fixture.GetService<ILocalityCatalog>();
        var service = new StorefrontContextService(
            accessor,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", DefaultShippingCountry = "GB" }),
            locationsMock.Object,
            localityCatalog,
            _fixture.GetService<ICurrencyService>(),
            new CountryCurrencyMappingService(),
            _fixture.GetService<IExchangeRateCache>(),
            Mock.Of<ICheckoutService>(),
            Mock.Of<IProductService>(),
            _fixture.TaxProviderManagerMock.Object,
            _fixture.GetService<IShippingOptionEligibilityService>());

        var loc = await service.GetShippingLocationAsync();
        loc.CountryCode.ShouldBe("GB");
        loc.RegionCode.ShouldBeNull();

        var setCookieHeader = httpContext.Response.Headers.SetCookie.ToString();
        setCookieHeader.ShouldContain(Constants.Cookies.ShippingCountry);
        setCookieHeader.ShouldContain(Constants.Cookies.ShippingRegion);
    }

    #endregion

    private static CacheService CreateRealCacheService() => new(
        new AppCaches(
            new ObjectCacheAppCache(),
            NoAppCache.Instance,
            new IsolatedCaches(_ => new ObjectCacheAppCache())),
        Options.Create(new CacheOptions { DefaultTtlSeconds = 300 }));

    private static async Task<DataSyncRunDto> ImportShippingCsvAsync(
        IDataSyncService dataSyncService,
        string fileName,
        string csv)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream,
            FileName = fileName
        });
        sessionRes.Success.ShouldBeTrue(string.Join("; ", sessionRes.Messages.Select(m => m.Message)));

        var commitRes = await dataSyncService.CommitSessionAsync(sessionRes.ResultObject!.Id, "test-user", "Test Admin");
        commitRes.Success.ShouldBeTrue(string.Join("; ", commitRes.Messages.Select(m => m.Message)));

        var processed = await dataSyncService.TryProcessNextQueuedRunAsync();
        processed.ShouldBeTrue();

        var finalRun = await dataSyncService.GetRunAsync(commitRes.ResultObject!.Id);
        finalRun.ShouldNotBeNull();
        return finalRun!;
    }
}
