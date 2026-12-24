using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.BuiltIn;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Providers.UPS;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Shipping;

[Collection("Integration Tests")]
public class AuditBatchB24ShippingPricingCarriersAndManagersTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB24ShippingPricingCarriersAndManagersTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task S08_09_ShippingOptionService_PreservesNullFixedCost_SoUnlistedDestinationsAreIneligible()
    {
        _fixture.ResetDatabase();

        var optionService = _fixture.GetService<IShippingOptionService>();
        var costResolver = _fixture.GetService<IShippingCostResolver>();
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Global WH", "GB");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. Flat-rate option with null FixedCost + explicit US ShippingCost -> AU returns null (NOT free shipping!)
        var created = await optionService.CreateAsync(new CreateShippingOptionDto
        {
            Name = "US Destination Only",
            WarehouseId = warehouse.Id,
            ProviderKey = "flat-rate",
            FixedCost = null,
            DaysFrom = 2,
            DaysTo = 4
        });
        created.Success.ShouldBeTrue();
        created.ResultObject!.FixedCost.ShouldBeNull();

        await optionService.AddCostAsync(created.ResultObject.Id, new CreateShippingCostDto
        {
            CountryCode = "US",
            Cost = 10m
        });

        _fixture.DbContext.ChangeTracker.Clear();
        var persistedWithCost = await _fixture.DbContext.ShippingOptions
            .AsNoTracking()
            .FirstAsync(o => o.Id == created.ResultObject.Id);
        persistedWithCost.FixedCost.ShouldBeNull();

        costResolver.GetTotalShippingCost(persistedWithCost, "US", null).ShouldBe(10m);
        costResolver.GetTotalShippingCost(persistedWithCost, "AU", null).ShouldBeNull();

        // 2. Flat-rate option with null FixedCost and ZERO costs/tiers still resolves to 0m in ShippingCostResolver
        var emptyCreated = await optionService.CreateAsync(new CreateShippingOptionDto
        {
            Name = "Empty Free Option",
            WarehouseId = warehouse.Id,
            ProviderKey = "flat-rate",
            FixedCost = null,
            DaysFrom = 2,
            DaysTo = 4
        });
        emptyCreated.Success.ShouldBeTrue();
        costResolver.GetTotalShippingCost(emptyCreated.ResultObject!, "AU", null).ShouldBe(0m);
    }

    [Fact]
    public async Task S08_10_ShippingQuoteService_EnforcesAllowExternalCarrierShipping_WarehouseAllowList_AndWarehouseProviderConfig()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var costResolver = _fixture.GetService<IShippingCostResolver>();
        var currencyService = _fixture.GetService<ICurrencyService>();

        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        })).ResultObject!;

        await _fixture.DbContext.MerchelloStores
            .Where(s => s.Id == storeB.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RestrictWarehousesToAssigned, true));

        var builder = _fixture.CreateDataBuilder();
        var whAOnly = builder.CreateWarehouse("Store A WH", "GB");
        var whB = builder.CreateWarehouse("Store B WH", "GB");
        var optA = builder.CreateShippingOption("Store A Cheap Flat", whAOnly, fixedCost: 1m);
        var optB = builder.CreateShippingOption("Store B Standard Flat", whB, fixedCost: 9m);

        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Simple", "simple");

        // Product 1: AllowExternalCarrierShipping = false, assigned to both whAOnly and whB
        var fragileRoot = builder.CreateProductRoot("Fragile Root", taxGroup, productType);
        fragileRoot.AllowExternalCarrierShipping = false;
        var fragileProd = builder.CreateProduct("Fragile", fragileRoot, 50m);
        builder.AddWarehouseToProductRoot(fragileRoot, whAOnly);
        builder.AddWarehouseToProductRoot(fragileRoot, whB);
        builder.CreateProductWarehouse(fragileProd, whAOnly, stock: 10);
        builder.CreateProductWarehouse(fragileProd, whB, stock: 10);

        // Product 2: AllowExternalCarrierShipping = true, assigned to whB (where live carrier is disabled via WarehouseProviderConfig)
        var normalRoot = builder.CreateProductRoot("Normal Root", taxGroup, productType);
        normalRoot.AllowExternalCarrierShipping = true;
        var normalProd = builder.CreateProduct("Normal", normalRoot, 50m);
        builder.AddWarehouseToProductRoot(normalRoot, whB);
        builder.CreateProductWarehouse(normalProd, whB, stock: 10);

        await builder.SaveChangesAsync();

        _fixture.DbContext.MerchelloStoreWarehouses.Add(new MerchelloStoreWarehouse { StoreId = storeB.Id, WarehouseId = whB.Id });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var liveProviderMock = new Mock<IShippingProvider>();
        liveProviderMock.Setup(p => p.Metadata).Returns(new ShippingProviderMetadata
        {
            Key = "ups",
            DisplayName = "UPS",
            ConfigCapabilities = new ProviderConfigCapabilities { UsesLiveRates = true }
        });
        liveProviderMock.Setup(p => p.IsAvailableFor(It.IsAny<ShippingQuoteRequest>())).Returns(true);
        liveProviderMock.Setup(p => p.GetRatesAsync(It.IsAny<ShippingQuoteRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShippingRateQuote
            {
                ProviderKey = "ups",
                ProviderName = "UPS",
                ServiceLevels = [new ShippingServiceLevel { ServiceCode = "03", ServiceName = "UPS Ground", TotalCost = 5m, CurrencyCode = "GBP" }]
            });
        liveProviderMock.Setup(p => p.GetRatesForAllServicesAsync(It.IsAny<ShippingQuoteRequest>(), It.IsAny<WarehouseProviderConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShippingRateQuote
            {
                ProviderKey = "ups",
                ProviderName = "UPS",
                ServiceLevels = [new ShippingServiceLevel { ServiceCode = "03", ServiceName = "UPS Ground", TotalCost = 5m, CurrencyCode = "GBP" }]
            });

        var flatProvider = new FlatRateShippingProvider(
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }),
            Mock.Of<IExchangeRateCache>(),
            currencyService,
            new PostcodeMatcher(),
            costResolver);
        var flatConfig = new ShippingProviderConfiguration { Id = Guid.NewGuid(), ProviderKey = "flat-rate", IsEnabled = true };
        var upsConfig = new ShippingProviderConfiguration { Id = Guid.NewGuid(), ProviderKey = "ups", IsEnabled = true };

        var providerManagerMock = new Mock<IShippingProviderManager>();
        providerManagerMock.Setup(m => m.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new RegisteredShippingProvider(flatProvider, flatConfig),
                new RegisteredShippingProvider(liveProviderMock.Object, upsConfig)
            ]);

        var whConfigServiceMock = new Mock<IWarehouseProviderConfigService>();
        whConfigServiceMock.Setup(s => s.GetByProviderAsync("ups", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new WarehouseProviderConfig { WarehouseId = whB.Id, ProviderKey = "ups", IsEnabled = false }]);
        whConfigServiceMock.Setup(s => s.GetByProviderAsync("flat-rate", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var cacheMock = new Mock<ICacheService>();
        cacheMock.Setup(c => c.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<List<ShippingRateQuote>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, Func<CancellationToken, Task<List<ShippingRateQuote>>>, TimeSpan?, IEnumerable<string>?, CancellationToken>(
                (_, factory, _, _, ct) => factory(ct));

        var quoteService = new ShippingQuoteService(
            scopeProvider,
            providerManagerMock.Object,
            costResolver,
            whConfigServiceMock.Object,
            cacheMock.Object,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }),
            currencyService,
            NullLogger<ShippingQuoteService>.Instance,
            storeContext: storeContext,
            multiStoreService: multiStoreService);

        var basketFactory = new BasketFactory();
        var lineFactory = new LineItemFactory(currencyService);

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey))
        {
            // Case 1: Fragile product (AllowExternalCarrierShipping = false) under Store B ->
            //         excludes Store A warehouse option (optA) AND never calls live UPS provider!
            var fragileBasket = basketFactory.Create(null, "GBP", "£");
            fragileBasket.LineItems.Add(lineFactory.CreateFromProduct(fragileProd, 1));
            var fragileQuotes = await quoteService.GetQuotesAsync(fragileBasket, "GB");

            fragileQuotes.ShouldNotContain(q => q.ProviderKey == "ups");
            var flatQuote = fragileQuotes.Single(q => q.ProviderKey == "flat-rate");
            flatQuote.ServiceLevels.Select(sl => sl.ServiceName).ShouldBe(["Store B Standard Flat"]);
            flatQuote.ServiceLevels.ShouldNotContain(sl => sl.ServiceName == "Store A Cheap Flat");

            // Case 2: Normal product at whB where WarehouseProviderConfig disables UPS ->
            //         never falls through to raw GetRatesAsync(request), never calls UPS!
            var normalBasket = basketFactory.Create(null, "GBP", "£");
            normalBasket.LineItems.Add(lineFactory.CreateFromProduct(normalProd, 1));
            var normalQuotes = await quoteService.GetQuotesAsync(normalBasket, "GB");

            normalQuotes.ShouldNotContain(q => q.ProviderKey == "ups");
            liveProviderMock.Verify(p => p.GetRatesAsync(It.IsAny<ShippingQuoteRequest>(), It.IsAny<CancellationToken>()), Times.Never);
            liveProviderMock.Verify(p => p.GetRatesForAllServicesAsync(It.IsAny<ShippingQuoteRequest>(), It.IsAny<WarehouseProviderConfig>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Fact]
    public async Task S08_10_ShippingService_GetFulfillmentOptionsForProductAsync_ComputesFloorStockForExplodedBundle()
    {
        _fixture.ResetDatabase();

        var shippingService = _fixture.GetService<IShippingService>();
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Bundle WH", "GB");
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Bundle", "bundle");

        var compARoot = builder.CreateProductRoot("Comp A Root", taxGroup, productType);
        var compA = builder.CreateProduct("Comp A", compARoot, 10m);
        builder.AddWarehouseToProductRoot(compARoot, warehouse);
        builder.CreateProductWarehouse(compA, warehouse, stock: 10, trackStock: true, reservedStock: 0);

        var compBRoot = builder.CreateProductRoot("Comp B Root", taxGroup, productType);
        var compB = builder.CreateProduct("Comp B", compBRoot, 15m);
        builder.AddWarehouseToProductRoot(compBRoot, warehouse);
        builder.CreateProductWarehouse(compB, warehouse, stock: 6, trackStock: true, reservedStock: 0);

        var bundleRoot = builder.CreateProductRoot("Exploded Bundle Root", taxGroup, productType);
        var bundle = builder.CreateProduct("Exploded Bundle", bundleRoot, 40m);
        bundle.IsBundle = true;
        bundle.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        builder.AddWarehouseToProductRoot(bundleRoot, warehouse);
        // Deliberately NO ProductWarehouse row on bundle SKU itself!
        await builder.SaveChangesAsync();

        _fixture.DbContext.ProductBundleComponents.AddRange(
            new ProductBundleComponent { BundleProductId = bundle.Id, ComponentProductId = compA.Id, Quantity = 1, SortOrder = 0 },
            new ProductBundleComponent { BundleProductId = bundle.Id, ComponentProductId = compB.Id, Quantity = 2, SortOrder = 1 });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var result = await shippingService.GetFulfillmentOptionsForProductAsync(bundle.Id, "GB");

        result.CanAddToOrder.ShouldBeTrue();
        result.FulfillingWarehouse.ShouldNotBeNull();
        result.FulfillingWarehouse!.Id.ShouldBe(warehouse.Id);
        result.FulfillingWarehouse.AvailableStock.ShouldBe(3); // min(10/1, 6/2) == 3
    }

    [Fact]
    public async Task S08_12_ProviderManagers_SecondaryStoreReordersGlobalProvidersViaStoreOverrides()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        // Changing the order in a store reads the providers' fields, so every provider must be able to start.
        var serviceScopeFactory = new StoreProviderHarness(_fixture, StoreProviderHarness.Shipping).ScopeFactory;
        var extensionManager = new ExtensionManager(serviceScopeFactory);

        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        })).ResultObject!;

        // Seed 2 Global shipping provider configs & 2 Global fulfilment provider configs
        var shipGlobal1 = new ShippingProviderConfiguration { Id = Guid.NewGuid(), StoreId = null, ProviderKey = "flat-rate", DisplayName = "Flat", IsEnabled = true, SortOrder = 0 };
        var shipGlobal2 = new ShippingProviderConfiguration { Id = Guid.NewGuid(), StoreId = null, ProviderKey = "ups", DisplayName = "UPS", IsEnabled = true, SortOrder = 1 };
        var fulfGlobal1 = new FulfilmentProviderConfiguration { Id = Guid.NewGuid(), StoreId = null, ProviderKey = "shipbob", DisplayName = "ShipBob", IsEnabled = true, SortOrder = 0 };
        var fulfGlobal2 = new FulfilmentProviderConfiguration { Id = Guid.NewGuid(), StoreId = null, ProviderKey = "supplier-direct", DisplayName = "Supplier Direct", IsEnabled = true, SortOrder = 1 };

        _fixture.DbContext.ProviderConfigurations.AddRange(shipGlobal1, shipGlobal2, fulfGlobal1, fulfGlobal2);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        using var shippingManager = new ShippingProviderManager(
            extensionManager,
            serviceScopeFactory,
            scopeProvider,
            NullLogger<ShippingProviderManager>.Instance,
            storeContext: storeContext);

        using var fulfilmentManager = new FulfilmentProviderManager(
            extensionManager,
            serviceScopeFactory,
            scopeProvider,
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentProviderManager>.Instance,
            storeContext: storeContext);

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey))
        {
            // Reverse Global order for Store B
            var shipReorder = await shippingManager.UpdateSortOrderAsync([shipGlobal2.Id, shipGlobal1.Id]);
            shipReorder.Success.ShouldBeTrue();

            await fulfilmentManager.UpdateSortOrderAsync([fulfGlobal2.Id, fulfGlobal1.Id]);
        }

        _fixture.DbContext.ChangeTracker.Clear();

        // Global SortOrders MUST remain unchanged
        (await _fixture.DbContext.ProviderConfigurations.OfType<ShippingProviderConfiguration>().FirstAsync(c => c.Id == shipGlobal1.Id)).SortOrder.ShouldBe(0);
        (await _fixture.DbContext.ProviderConfigurations.OfType<ShippingProviderConfiguration>().FirstAsync(c => c.Id == shipGlobal2.Id)).SortOrder.ShouldBe(1);
        (await _fixture.DbContext.ProviderConfigurations.OfType<FulfilmentProviderConfiguration>().FirstAsync(c => c.Id == fulfGlobal1.Id)).SortOrder.ShouldBe(0);
        (await _fixture.DbContext.ProviderConfigurations.OfType<FulfilmentProviderConfiguration>().FirstAsync(c => c.Id == fulfGlobal2.Id)).SortOrder.ShouldBe(1);

        // Store B overrides MUST exist with reversed SortOrders
        var storeBShipOverrides = await _fixture.DbContext.ProviderConfigurations
            .OfType<ShippingProviderConfiguration>()
            .Where(c => c.StoreId == storeB.Id)
            .ToListAsync();
        storeBShipOverrides.Single(c => c.ProviderKey == "ups").SortOrder.ShouldBe(0);
        storeBShipOverrides.Single(c => c.ProviderKey == "flat-rate").SortOrder.ShouldBe(1);

        var storeBFulfOverrides = await _fixture.DbContext.ProviderConfigurations
            .OfType<FulfilmentProviderConfiguration>()
            .Where(c => c.StoreId == storeB.Id)
            .ToListAsync();
        storeBFulfOverrides.Single(c => c.ProviderKey == "supplier-direct").SortOrder.ShouldBe(0);
        storeBFulfOverrides.Single(c => c.ProviderKey == "shipbob").SortOrder.ShouldBe(1);
    }

    [Fact]
    public async Task S08_13_UpsShippingProvider_IgnoresNegativeRates_AndShippingCostResolver_UsesExplicitCurrencyWithoutHttpContext()
    {
        // 1. UpsShippingProvider ignores negative MonetaryValue (-5.00) and returns only positive rate (12.50)
        var currencyService = new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }));
        var exchangeRateCacheMock = new Mock<IExchangeRateCache>();

        var upsJson = """
            {
              "RateResponse": {
                "Response": { "ResponseStatus": { "Code": "1", "Description": "Success" } },
                "RatedShipment": [
                  {
                    "Service": { "Code": "03", "Description": "UPS Ground" },
                    "TotalCharges": { "CurrencyCode": "USD", "MonetaryValue": "-5.00" }
                  },
                  {
                    "Service": { "Code": "01", "Description": "UPS Next Day Air" },
                    "TotalCharges": { "CurrencyCode": "USD", "MonetaryValue": "12.50" }
                  }
                ]
              }
            }
            """;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("oauth", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"tok","expires_in":"3600"}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(upsJson, Encoding.UTF8, "application/json")
            });
        });

        var client = new HttpClient(handler);
        var httpFactoryMock = new Mock<IHttpClientFactory>();
        httpFactoryMock.Setup(f => f.CreateClient("UPS")).Returns(client);

        using var ups = new UpsShippingProvider(
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            exchangeRateCacheMock.Object,
            currencyService,
            httpFactoryMock.Object);

        await ups.ConfigureAsync(new ShippingProviderConfiguration
        {
            ProviderKey = "ups",
            IsEnabled = true,
            SettingsJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["clientId"] = $"ups-neg-{Guid.NewGuid():N}",
                ["clientSecret"] = "secret",
                ["accountNumber"] = "A1B2C3",
                ["environment"] = "sandbox"
            })
        });

        var quote = await ups.GetRatesAsync(new ShippingQuoteRequest
        {
            CountryCode = "US",
            RegionCode = "NY",
            PostalCode = "10001",
            City = "New York",
            CurrencyCode = "USD",
            ItemsSubtotal = 50m,
            OriginAddress = new Address
            {
                Name = "WH",
                AddressOne = "55 Glenlake Pkwy",
                TownCity = "Atlanta",
                CountyState = new CountyState { RegionCode = "GA" },
                PostalCode = "30328",
                CountryCode = "US"
            },
            DestinationAddress = new Address
            {
                Name = "Buyer",
                AddressOne = "350 5th Ave",
                TownCity = "New York",
                CountyState = new CountyState { RegionCode = "NY" },
                PostalCode = "10001",
                CountryCode = "US"
            },
            Packages = [new ShipmentPackage(1m, 20m, 20m, 10m)]
        });

        quote.ShouldNotBeNull();
        quote!.ServiceLevels.Count.ShouldBe(1);
        quote.ServiceLevels.Single().ServiceCode.ShouldBe("01");
        quote.ServiceLevels.Single().TotalCost.ShouldBe(12.50m);

        // 2. ShippingCostResolver uses explicit CurrencyCode ("JPY", 0dp) even when HttpContext is null & MerchelloSettings is "USD"
        var resolver = new ShippingCostResolver(
            currencyService: currencyService,
            settings: Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }),
            httpContextAccessor: null);

        var jpyOption = new ShippingOption { Name = "Percent Tier", ProviderKey = "flat-rate" };
        jpyOption.SetPriceTiers(
        [
            new ShippingPriceTier
            {
                CountryCode = "*",
                MinOrderTotal = 0m,
                RateMode = ShippingPriceTierRateMode.PercentageOfSubtotal,
                Rate = 7.5m
            }
        ]);

        var resolvedJpy = resolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = jpyOption,
            CountryCode = "JP",
            OrderSubTotal = 12345m,
            CurrencyCode = "JPY"
        });

        // 7.5% of 12345 = 925.875 -> 0dp JPY rounding = 926m (whereas USD 2dp fallback would be 925.88m!)
        resolvedJpy.ShouldBe(926m);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request, cancellationToken);
    }
}
