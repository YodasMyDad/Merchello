using Merchello.Core;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Storefront.Services;

public class StorefrontContextServiceTests
{
    [Fact]
    public async Task SetShippingCountry_ThenGetCurrencyAsync_UsesMappedCurrencyInSameRequest()
    {
        var httpContextAccessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        SetRequestCookies(httpContextAccessor.HttpContext!, (Constants.Cookies.Currency, "USD"));

        var countryCurrencyMapping = new Mock<ICountryCurrencyMappingService>();
        countryCurrencyMapping
            .Setup(x => x.GetCurrencyForCountry(It.IsAny<string>()))
            .Returns((string countryCode) =>
                countryCode.Equals("GB", StringComparison.OrdinalIgnoreCase) ? "GBP" : "USD");

        var service = CreateService(httpContextAccessor, countryCurrencyMapping: countryCurrencyMapping);

        service.SetShippingCountry("GB");

        var currency = await service.GetCurrencyAsync();
        currency.CurrencyCode.ShouldBe("GBP");
    }

    [Fact]
    public async Task SetShippingCountry_ThenGetShippingLocationAsync_UsesUpdatedLocationInSameRequest()
    {
        var httpContextAccessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        SetRequestCookies(
            httpContextAccessor.HttpContext!,
            (Constants.Cookies.ShippingCountry, "US"),
            (Constants.Cookies.ShippingRegion, "CA"));

        var service = CreateService(httpContextAccessor);

        service.SetShippingCountry("GB", "ENG");

        var location = await service.GetShippingLocationAsync();
        location.CountryCode.ShouldBe("GB");
        location.RegionCode.ShouldBe("ENG");
        location.CountryName.ShouldBe("United Kingdom");
        location.RegionName.ShouldBe("England");
    }

    [Fact]
    public async Task SetCurrency_InvalidatesDisplayContextCache_ForSameRequestRead()
    {
        var httpContextAccessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        SetRequestCookies(
            httpContextAccessor.HttpContext!,
            (Constants.Cookies.Currency, "USD"),
            (Constants.Cookies.ShippingCountry, "US"));

        var service = CreateService(httpContextAccessor);

        var initialContext = await service.GetDisplayContextAsync();
        initialContext.CurrencyCode.ShouldBe("USD");
        initialContext.ExchangeRate.ShouldBe(1m);

        service.SetCurrency("GBP");

        var updatedContext = await service.GetDisplayContextAsync();
        updatedContext.CurrencyCode.ShouldBe("GBP");
        updatedContext.ExchangeRate.ShouldBe(0.8m);
    }

    [Fact]
    public async Task GetProductAvailabilityForLocationAsync_WarehouseWithLiveRateCarrier_ReturnsCanShipTrue()
    {
        var httpContextAccessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };

        var liveProvider = new Mock<IShippingProvider>();
        liveProvider.SetupGet(p => p.Metadata).Returns(new ShippingProviderMetadata
        {
            Key = "fedex",
            DisplayName = "FedEx",
            ConfigCapabilities = new ProviderConfigCapabilities { UsesLiveRates = true }
        });

        var providerManager = new Mock<IShippingProviderManager>();
        providerManager
            .Setup(m => m.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredShippingProvider(liveProvider.Object, null)]);

        var eligibilityService = new ShippingOptionEligibilityService(new ShippingCostResolver());
        var service = CreateService(
            httpContextAccessor,
            shippingOptionEligibilityService: eligibilityService,
            shippingProviderManager: providerManager.Object);

        var warehouse = new Warehouse { Id = Guid.NewGuid(), Name = "US Carrier WH" };
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "US", IsExcluded = false }]);
        // Live-rate ShippingOption has FixedCost = null and no ShippingCosts rows
        var fedexOption = new ShippingOption
        {
            Id = Guid.NewGuid(),
            WarehouseId = warehouse.Id,
            ProviderKey = "fedex",
            Name = "FedEx Ground",
            IsEnabled = true,
            FixedCost = null
        };
        warehouse.ShippingOptions.Add(fedexOption);

        var root = new ProductRoot
        {
            Id = Guid.NewGuid(),
            RootName = "Heavy Item",
            AllowExternalCarrierShipping = true
        };
        root.ProductRootWarehouses.Add(new ProductRootWarehouse
        {
            ProductRootId = root.Id,
            WarehouseId = warehouse.Id,
            Warehouse = warehouse,
            PriorityOrder = 1
        });
        var product = new Product
        {
            Id = Guid.NewGuid(),
            ProductRootId = root.Id,
            ProductRoot = root,
            Name = "Heavy Item - Default"
        };
        product.ProductWarehouses.Add(new ProductWarehouse
        {
            ProductId = product.Id,
            WarehouseId = warehouse.Id,
            Warehouse = warehouse,
            Stock = 5,
            TrackStock = true
        });

        var availability = await service.GetProductAvailabilityForLocationAsync(new ProductAvailabilityParameters
        {
            Product = product,
            CountryCode = "US",
            Quantity = 2
        });

        availability.CanShipToLocation.ShouldBeTrue();
        availability.HasStock.ShouldBeTrue();
        availability.AvailableStock.ShouldBe(5);
    }

    private static StorefrontContextService CreateService(
        IHttpContextAccessor httpContextAccessor,
        Mock<ICountryCurrencyMappingService>? countryCurrencyMapping = null,
        IShippingOptionEligibilityService? shippingOptionEligibilityService = null,
        IShippingProviderManager? shippingProviderManager = null)
    {
        var settings = Options.Create(new MerchelloSettings
        {
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "US",
            DisplayPricesIncTax = false
        });

        var locationsService = new Mock<ILocationsService>();
        locationsService
            .Setup(x => x.GetAvailableCountriesAsync(
                It.IsAny<GetAvailableCountriesParameters>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new CountryAvailability("US", "United States"),
                new CountryAvailability("GB", "United Kingdom")
            ]);

        var localityCatalog = new Mock<ILocalityCatalog>();
        localityCatalog
            .Setup(x => x.GetCountriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new CountryInfo("US", "United States"),
                new CountryInfo("GB", "United Kingdom")
            ]);
        localityCatalog
            .Setup(x => x.GetRegionsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string countryCode, CancellationToken _) =>
            {
                IReadOnlyCollection<SubdivisionInfo> regions = countryCode.Equals("GB", StringComparison.OrdinalIgnoreCase)
                    ? [new SubdivisionInfo("GB", "ENG", "England")]
                    : [];
                return Task.FromResult(regions);
            });

        var currencyService = new Mock<ICurrencyService>();
        currencyService
            .Setup(x => x.GetCurrency(It.IsAny<string>()))
            .Returns((string currencyCode) =>
                new CurrencyInfo(currencyCode.ToUpperInvariant(), currencyCode.ToUpperInvariant(), 2, true));
        currencyService
            .Setup(x => x.GetCurrency(It.Is<string>(c => c.Equals("USD", StringComparison.OrdinalIgnoreCase))))
            .Returns(new CurrencyInfo("USD", "$", 2, true));
        currencyService
            .Setup(x => x.GetCurrency(It.Is<string>(c => c.Equals("GBP", StringComparison.OrdinalIgnoreCase))))
            .Returns(new CurrencyInfo("GBP", "GBP", 2, true));

        var exchangeRateCache = new Mock<IExchangeRateCache>();
        exchangeRateCache
            .Setup(x => x.GetRateAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string fromCurrency, string toCurrency, CancellationToken _) =>
                fromCurrency.Equals(toCurrency, StringComparison.OrdinalIgnoreCase) ? 1m : 0.8m);

        var taxProviderManager = new Mock<ITaxProviderManager>();
        taxProviderManager
            .Setup(x => x.GetShippingTaxConfigurationAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.NotTaxed());

        countryCurrencyMapping ??= new Mock<ICountryCurrencyMappingService>();
        countryCurrencyMapping
            .Setup(x => x.GetCurrencyForCountry(It.IsAny<string>()))
            .Returns((string countryCode) =>
                countryCode.Equals("GB", StringComparison.OrdinalIgnoreCase) ? "GBP" : "USD");

        return new StorefrontContextService(
            httpContextAccessor,
            settings,
            locationsService.Object,
            localityCatalog.Object,
            currencyService.Object,
            countryCurrencyMapping.Object,
            exchangeRateCache.Object,
            Mock.Of<ICheckoutService>(),
            Mock.Of<IProductService>(),
            taxProviderManager.Object,
            shippingOptionEligibilityService ?? Mock.Of<IShippingOptionEligibilityService>(),
            shippingProviderManager: shippingProviderManager);
    }

    private static void SetRequestCookies(HttpContext httpContext, params (string Name, string Value)[] cookies)
    {
        httpContext.Request.Headers.Cookie = string.Join("; ", cookies.Select(x => $"{x.Name}={x.Value}"));
    }
}
