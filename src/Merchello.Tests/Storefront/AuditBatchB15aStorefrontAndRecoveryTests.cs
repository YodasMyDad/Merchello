using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Dtos;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Storefront;

[Collection("Integration Tests")]
public class AuditBatchB15aStorefrontAndRecoveryTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB15aStorefrontAndRecoveryTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task S03_03_SetCurrentCountry_RefreshesMarketPricingAndTaxForSameCurrencyCountrySwitch()
    {
        _fixture.ResetDatabase();

        var checkoutService = _fixture.GetService<ICheckoutService>();
        var checkoutDiscountService = _fixture.GetService<ICheckoutDiscountService>();
        var productService = _fixture.GetService<IProductService>();
        var currencyService = _fixture.GetService<ICurrencyService>();
        var marketService = _fixture.GetService<IMarketService>();
        var priceListService = _fixture.GetService<IPriceListService>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("EU WH", "FR");
        builder.AddServiceRegion(warehouse, "FR");
        builder.AddServiceRegion(warehouse, "DE");
        var taxGroup = builder.CreateTaxGroup("EU VAT", 20m);
        taxGroup.Rates.Add(new Core.Accounting.Models.TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "FR", TaxPercentage = 20m });
        taxGroup.Rates.Add(new Core.Accounting.Models.TaxGroupRate { TaxGroupId = taxGroup.Id, CountryCode = "DE", TaxPercentage = 19m });
        var productRoot = builder.CreateProductRoot("Jacket", taxGroup);
        var product = builder.CreateProduct("Jacket M", productRoot, 100m);
        builder.AddWarehouseToProductRoot(productRoot, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        await builder.SaveChangesAsync();

        var marketFr = (await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "France",
            Alias = "fr",
            CurrencyCode = "EUR",
            CountryCodes = ["FR"],
            PricesIncludeTax = false,
            IsActive = true
        })).ResultObject!;

        var marketDe = (await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "Germany",
            Alias = "de",
            CurrencyCode = "EUR",
            CountryCodes = ["DE"],
            PricesIncludeTax = false,
            IsActive = true
        })).ResultObject!;

        var priceListFr = (await priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "FR EUR",
            CurrencyCode = "EUR",
            IsActive = true,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = marketFr.Id }]
        })).ResultObject!;
        await priceListService.UpsertEntriesAsync(priceListFr.Id, [new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 80m }]);

        var priceListDe = (await priceListService.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "DE EUR",
            CurrencyCode = "EUR",
            IsActive = true,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = marketDe.Id }]
        })).ResultObject!;
        await priceListService.UpsertEntriesAsync(priceListDe.Id, [new UpsertPriceListEntryDto { ProductId = product.Id, CurrencyCode = "EUR", Price = 90m }]);

        // Create basket initially in FR / EUR
        var basket = checkoutService.CreateBasket("EUR", "€");
        var lineItem = checkoutService.CreateLineItem(product, 1);
        await checkoutService.AddToBasketAsync(basket, lineItem, "FR");
        await checkoutService.RefreshBasketMarketPricingAsync(basket, "FR", "EUR");
        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "FR" });
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        basket.MarketId.ShouldBe(marketFr.Id);

        // Wire StorefrontApiController with mocks for HTTP context / cookie / locations
        var locationsMock = new Mock<ILocationsService>();
        locationsMock
            .Setup(l => l.GetAvailableCountriesAsync(It.IsAny<GetAvailableCountriesParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CountryAvailability("FR", "France"), new CountryAvailability("DE", "Germany")]);

        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(s => s.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext("EUR", "€", 2, 1m, "USD"));
        storefrontContextMock
            .Setup(s => s.GetCurrencyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrency("EUR", "€", 2));

        var mapperMock = new Mock<IStorefrontDtoMapper>();
        mapperMock
            .Setup(m => m.MapSetCountryResult(It.IsAny<CountryAvailability>(), It.IsAny<StorefrontCurrency>()))
            .Returns(new SetCountryResultDto { CountryCode = "DE", CountryName = "Germany", CurrencyCode = "EUR", CurrencySymbol = "€" });

        // Bind HTTP cookie so CheckoutService.GetBasket finds our saved basket
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers.Cookie = $"{Core.Constants.Cookies.BasketId}={basket.Id}";
        _fixture.GetService<IHttpContextAccessor>().HttpContext = httpContext;

        var controller = new StorefrontApiController(
            checkoutService,
            checkoutDiscountService,
            storefrontContextMock.Object,
            productService,
            locationsMock.Object,
            currencyService,
            mapperMock.Object,
            Options.Create(new MerchelloSettings()))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };

        var actionResult = await controller.SetCurrentCountry(new SetCountryDto { CountryCode = "DE" }, CancellationToken.None);
        actionResult.ShouldBeOfType<OkObjectResult>();

        _fixture.DbContext.ChangeTracker.Clear();
        var reloaded = await _fixture.DbContext.Baskets.FindAsync(basket.Id);
        reloaded.ShouldNotBeNull();
        reloaded.ShippingAddress.CountryCode.ShouldBe("DE");
        reloaded.MarketId.ShouldBe(marketDe.Id);
        reloaded.LineItems.Single().PresentmentUnitPriceOverride.ShouldBe(90m);
        reloaded.Tax.ShouldBeGreaterThan(0m);
        // 19% VAT on store-currency converted/base price vs FR 20%
        reloaded.LineItems.Single().TaxRate.ShouldBe(19m);
    }

    [Fact]
    public async Task S03_06_StorefrontCatalogService_FallsBackCurrencyMetadataWhenFxRateUnavailable()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var currencyService = _fixture.GetService<ICurrencyService>();
        var marketService = _fixture.GetService<IMarketService>();
        var priceListService = _fixture.GetService<IPriceListService>();

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods", "goods");
        var root = builder.CreateProductRoot("Studio Monitor", taxGroup, productType);
        root.RootUrl = "studio-monitor";
        var variant = builder.CreateProduct("Studio Monitor Standard", root, 100m);
        variant.Sku = "MON-100";
        await builder.SaveChangesAsync();

        // Exchange rate cache returns null for USD -> JPY (unconvertible)
        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock
            .Setup(c => c.GetRateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);

        var priceResolution = new PriceResolutionService(
            marketService,
            priceListService,
            fxCacheMock.Object,
            _fixture.GetService<ICurrencyConversionService>(),
            currencyService);

        var catalogService = new StorefrontCatalogService(
            scopeProvider,
            _fixture.GetService<IProductSearchService>(),
            currencyService,
            new SlugHelper(),
            priceResolutionService: priceResolution,
            exchangeRateCache: fxCacheMock.Object);

        // Request ?currency=JPY with no FX rate and no JPY price list -> MUST fall back to USD ($100.00), NOT ¥100!
        var products = await catalogService.GetProductsAsync(new CatalogQueryParameters
        {
            CurrencyCode = "JPY"
        });
        var productItems = products.Items.ToList();
        productItems.Count.ShouldBe(1);
        productItems[0].CurrencyCode.ShouldBe("USD");
        productItems[0].CurrencySymbol.ShouldBe("$");
        productItems[0].FormattedMinPrice.ShouldBe("$100.00");

        var detail = await catalogService.GetProductAsync("studio-monitor", currencyCode: "JPY");
        detail.ShouldNotBeNull();
        detail.CurrencyCode.ShouldBe("USD");
        detail.CurrencySymbol.ShouldBe("$");
        detail.Variants[0].FormattedPrice.ShouldBe("$100.00");
    }

    [Fact]
    public async Task S03_07_StorefrontContextServiceGetDisplayContext_HonorsMarketPricesIncludeTaxAndShipping()
    {
        _fixture.ResetDatabase();

        var marketService = _fixture.GetService<IMarketService>();
        var createdMarket = await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "UK Retail",
            Alias = "uk-retail",
            CurrencyCode = "GBP",
            CountryCodes = ["GB"],
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            IsActive = true
        });
        createdMarket.Success.ShouldBeTrue();

        var httpContext = new DefaultHttpContext();
        var accessor = new HttpContextAccessor { HttpContext = httpContext };

        var locationsMock = new Mock<ILocationsService>();
        locationsMock
            .Setup(l => l.GetAvailableCountriesAsync(It.IsAny<GetAvailableCountriesParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CountryAvailability("GB", "United Kingdom")]);

        var localityMock = new Mock<ILocalityCatalog>();
        localityMock
            .Setup(l => l.GetCountriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CountryInfo("GB", "United Kingdom")]);
        var countryCurrencyMock = new Mock<ICountryCurrencyMappingService>();
        countryCurrencyMock.Setup(m => m.GetCurrencyForCountry("GB")).Returns("GBP");

        var fxCacheMock = new Mock<IExchangeRateCache>();
        fxCacheMock.Setup(c => c.GetRateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(0.8m);

        var taxProviderManagerMock = new Mock<ITaxProviderManager>();
        taxProviderManagerMock
            .Setup(t => t.GetShippingTaxConfigurationAsync("GB", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());

        var service = new StorefrontContextService(
            accessor,
            Options.Create(new MerchelloSettings
            {
                StoreCurrencyCode = "USD",
                DefaultShippingCountry = "GB",
                PricesIncludeTax = false,
                ShippingPricesIncludeTax = false,
                DisplayPricesIncTax = false
            }),
            locationsMock.Object,
            localityMock.Object,
            _fixture.GetService<ICurrencyService>(),
            countryCurrencyMock.Object,
            fxCacheMock.Object,
            _fixture.GetService<ICheckoutService>(),
            _fixture.GetService<IProductService>(),
            taxProviderManagerMock.Object,
            _fixture.GetService<IShippingOptionEligibilityService>(),
            marketService: marketService);

        var displayCtx = await service.GetDisplayContextAsync();
        displayCtx.CatalogPricesIncludeTax.ShouldBeTrue();
        displayCtx.ShippingPricesIncludeTax.ShouldBeTrue();
        displayCtx.DisplayPricesIncTax.ShouldBeTrue();
    }

    [Fact]
    public async Task XB_05_And_S04_09_InitializeCheckoutUsesStoreSuffixedCurrencyCookie_AndRateLimiterDoesNotBypassNullIp()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();

        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        })).ResultObject!;

        // 1. XB-05: Non-default Store B has suffixed cookie merchello_currency_store-b=EUR; InitializeCheckout MUST recognize it as explicit
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            var storeBCurrencyCookie = StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.Currency, storeContext);
            storeBCurrencyCookie.ShouldBe($"{Core.Constants.Cookies.Currency}_store-b");

            var basket = new Basket { Id = Guid.NewGuid(), Currency = "GBP", CurrencySymbol = "£" };
            basket.LineItems.Add(new Core.Accounting.Models.LineItem { Name = "Item", Quantity = 1, Amount = 10m });

            var checkoutServiceMock = new Mock<ICheckoutService>();
            checkoutServiceMock
                .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(basket);
            checkoutServiceMock
                .Setup(c => c.EnsureBasketCurrencyAsync(It.IsAny<EnsureBasketCurrencyParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((EnsureBasketCurrencyParameters p, CancellationToken _) =>
                {
                    p.Basket.Currency = p.CurrencyCode;
                    p.Basket.CurrencySymbol = p.CurrencySymbol;
                    return p.Basket;
                });
            checkoutServiceMock
                .Setup(c => c.InitializeCheckoutAsync(It.IsAny<InitializeCheckoutParameters>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CrudResult<InitializeCheckoutResult>
                {
                    ResultObject = new InitializeCheckoutResult
                    {
                        Basket = basket,
                        GroupingResult = new Core.Checkout.Strategies.Models.OrderGroupingResult { Groups = [] }
                    }
                });

            var storefrontContextMock = new Mock<IStorefrontContextService>();
            storefrontContextMock
                .Setup(s => s.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StorefrontCurrencyContext("EUR", "€", 2, 1.1m, "GBP"));
            storefrontContextMock
                .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StorefrontDisplayContext("EUR", "€", 2, 1.1m, "GBP", false, "GB", null));

            var rateLimiterMock = new Mock<IRateLimiter>();
            rateLimiterMock
                .Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
                .Returns(RateLimitResult.Allowed(1, 30));

            var dtoMapperMock = new Mock<ICheckoutDtoMapper>();
            dtoMapperMock
                .Setup(m => m.MapBasketToDto(It.IsAny<Basket>(), It.IsAny<StorefrontDisplayContext>()))
                .Returns(new CheckoutBasketDto());

            var httpContext = new DefaultHttpContext();
            httpContext.Request.Headers.Cookie = $"{storeBCurrencyCookie}=EUR";

            var controller = new CheckoutApiController(
                checkoutServiceMock.Object,
                new Mock<ICheckoutSessionService>().Object,
                new Mock<ICheckoutValidator>().Object,
                new Mock<ICheckoutMemberService>().Object,
                new Mock<ICheckoutDiscountService>().Object,
                new Mock<IAddressLookupService>().Object,
                rateLimiterMock.Object,
                storefrontContextMock.Object,
                dtoMapperMock.Object,
                _fixture.GetService<ICurrencyConversionService>(),
                _fixture.GetService<ICurrencyService>(),
                Options.Create(new MerchelloSettings()),
                NullLogger<CheckoutApiController>.Instance,
                storeContext: storeContext)
            {
                ControllerContext = new ControllerContext { HttpContext = httpContext }
            };

            var initResult = await controller.InitializeCheckout(
                new InitializeCheckoutRequestDto { CountryCode = "GB" },
                CancellationToken.None);
            initResult.ShouldBeOfType<OkObjectResult>();

            // Because store-b's suffixed currency cookie was recognized as explicit:
            // EnsureBasketCurrencyAsync MUST have been called with EUR, and SetCurrency MUST NOT overwrite it!
            checkoutServiceMock.Verify(
                c => c.EnsureBasketCurrencyAsync(
                    It.Is<EnsureBasketCurrencyParameters>(p => p.CurrencyCode == "EUR"),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            storefrontContextMock.Verify(s => s.SetCurrency(It.IsAny<string>()), Times.Never);

            // 2. S04-09: Null RemoteIpAddress MUST fall back to "unknown" and return HTTP 429 when rate limit is exceeded
            var denyRateLimiterMock = new Mock<IRateLimiter>();
            string? capturedRateLimitKey = null;
            denyRateLimiterMock
                .Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
                .Callback<string, int, TimeSpan>((k, _, _) => capturedRateLimitKey = k)
                .Returns(RateLimitResult.RateLimited(31, 30, TimeSpan.FromSeconds(60)));

            var rateLimitedController = new CheckoutApiController(
                checkoutServiceMock.Object,
                new Mock<ICheckoutSessionService>().Object,
                new Mock<ICheckoutValidator>().Object,
                new Mock<ICheckoutMemberService>().Object,
                new Mock<ICheckoutDiscountService>().Object,
                new Mock<IAddressLookupService>().Object,
                denyRateLimiterMock.Object,
                storefrontContextMock.Object,
                dtoMapperMock.Object,
                _fixture.GetService<ICurrencyConversionService>(),
                _fixture.GetService<ICurrencyService>(),
                Options.Create(new MerchelloSettings()),
                NullLogger<CheckoutApiController>.Instance,
                storeContext: storeContext)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } // RemoteIpAddress is null!
            };

            var throttledResult = await rateLimitedController.InitializeCheckout(
                new InitializeCheckoutRequestDto { CountryCode = "GB" },
                CancellationToken.None);
            var statusResult = throttledResult.ShouldBeOfType<ObjectResult>();
            statusResult.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
            capturedRateLimitKey.ShouldNotBeNull();
            capturedRateLimitKey.ShouldEndWith(":unknown");
        }
    }

    [Fact]
    public async Task S04_03_And_S02_09_UnauthenticatedRecoveryDoesNotMutateMemberBasketOrStatus_AndGenerateRecoveryLinkIsStoreScoped()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var abandonedService = _fixture.GetService<IAbandonedCheckoutService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var checkoutSessionService = _fixture.GetService<ICheckoutSessionService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;

        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        })).ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("member@example.com");
        var product = builder.CreateProduct("Luxury Bag", price: 250m);
        await builder.SaveChangesAsync();

        var memberBasket = checkoutService.CreateBasket("USD", "$");
        memberBasket.CustomerId = customer.Id;
        memberBasket.StoreId = defaultStore.Id;
        memberBasket.ShippingAddress = new Address
        {
            Name = "Live Updated Name",
            AddressOne = "99 Live Street",
            TownCity = "London",
            CountryCode = "GB"
        };
        memberBasket.LineItems.Add(checkoutService.CreateLineItem(product, 1));
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = memberBasket });

        var abandoned = new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            BasketId = memberBasket.Id,
            CustomerId = customer.Id,
            StoreId = defaultStore.Id,
            Email = "member@example.com",
            CurrencyCode = "USD",
            BasketTotal = 250m,
            Status = AbandonedCheckoutStatus.Abandoned,
            RecoveryToken = "unowned-scanner-token",
            RecoveryTokenExpiresUtc = DateTime.UtcNow.AddDays(7),
            DateAbandoned = DateTime.UtcNow.AddHours(-2)
        };
        abandoned.ExtendedData["ShippingAddress"] = System.Text.Json.JsonSerializer.Serialize(new Address
        {
            Name = "Old Snapshot Name",
            AddressOne = "1 Old Street",
            TownCity = "Bristol",
            CountryCode = "GB"
        });
        _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. S02-09: GenerateRecoveryLinkAsync under Store B MUST NOT resolve Store A's abandoned checkout
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            await Should.ThrowAsync<InvalidOperationException>(() =>
                abandonedService.GenerateRecoveryLinkAsync(abandoned.Id));
        }

        // 2. S04-03: Unauthenticated caller hitting RecoverBasket MUST NOT overwrite live member basket or flip status to Recovered
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            var rateLimiterMock = new Mock<IRateLimiter>();
            rateLimiterMock
                .Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
                .Returns(RateLimitResult.Allowed(1, 10));

            var storefrontContextMock = new Mock<IStorefrontContextService>();
            storefrontContextMock
                .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StorefrontDisplayContext("USD", "$", 2, 1m, "USD", false, "GB", null));
            storefrontContextMock
                .Setup(s => s.GetBasketAvailabilityAsync(
                    It.IsAny<IReadOnlyList<Core.Accounting.Models.LineItem>>(),
                    It.IsAny<string?>(),
                    It.IsAny<string?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BasketLocationAvailability(true, []));

            var dtoMapperMock = new Mock<ICheckoutDtoMapper>();
            dtoMapperMock
                .Setup(m => m.MapBasketToDto(It.IsAny<Basket>(), It.IsAny<StorefrontDisplayContext>()))
                .Returns(new CheckoutBasketDto());

            var httpContext = new DefaultHttpContext();
            var controller = new CheckoutApiController(
                checkoutService,
                checkoutSessionService,
                new Mock<ICheckoutValidator>().Object,
                new Mock<ICheckoutMemberService>().Object,
                _fixture.GetService<ICheckoutDiscountService>(),
                new Mock<IAddressLookupService>().Object,
                rateLimiterMock.Object,
                storefrontContextMock.Object,
                dtoMapperMock.Object,
                _fixture.GetService<ICurrencyConversionService>(),
                _fixture.GetService<ICurrencyService>(),
                Options.Create(new MerchelloSettings()),
                NullLogger<CheckoutApiController>.Instance,
                abandonedCheckoutService: abandonedService,
                customerService: null, // Also verifies fail-closed when customerService == null!
                storeContext: storeContext)
            {
                ControllerContext = new ControllerContext { HttpContext = httpContext }
            };

            var recoverResult = await controller.RecoverBasket("unowned-scanner-token", CancellationToken.None);
            recoverResult.ShouldBeOfType<OkObjectResult>();

            _fixture.DbContext.ChangeTracker.Clear();
            var persistedAbandoned = await _fixture.DbContext.AbandonedCheckouts.FindAsync(abandoned.Id);
            persistedAbandoned!.Status.ShouldBe(AbandonedCheckoutStatus.Abandoned);
            persistedAbandoned.DateRecovered.ShouldBeNull();

            var persistedMemberBasket = await _fixture.DbContext.Baskets.FindAsync(memberBasket.Id);
            persistedMemberBasket!.ShippingAddress.AddressOne.ShouldBe("99 Live Street");
            persistedMemberBasket.ShippingAddress.Name.ShouldBe("Live Updated Name");
        }
    }
}
