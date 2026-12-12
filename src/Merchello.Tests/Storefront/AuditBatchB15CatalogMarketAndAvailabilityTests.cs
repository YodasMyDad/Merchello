using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Dtos;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Storefront;

[Collection("Integration Tests")]
public class AuditBatchB15CatalogMarketAndAvailabilityTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB15CatalogMarketAndAvailabilityTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S03_05_ExplicitUsCountryWithGbCookieContext_DoesNotLeakGbGrossPricingOrDisplayPricesIncTax()
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;
        var prevDisplayInc = runtime.Merchello.DisplayPricesIncTax;
        var prevCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            runtime.Merchello.PricesIncludeTax = false;
            runtime.Merchello.DisplayPricesIncTax = false;
            runtime.Merchello.StoreCurrencyCode = "USD";

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("Standard", 10m);
            var productType = builder.CreateProductType("Goods", "goods");
            var root = builder.CreateProductRoot("Studio Headphones", taxGroup, productType);
            root.RootUrl = "studio-headphones";
            var variant = builder.CreateProduct("Studio Headphones Black", root, price: 100m);
            variant.Sku = "HP-BLK";
            await builder.SaveChangesAsync();

            var marketService = _fixture.GetService<IMarketService>();
            await marketService.CreateMarketAsync(new CreateMarketDto
            {
                Name = "United States",
                CountryCodes = ["US"],
                CurrencyCode = "USD",
                PricesIncludeTax = false,
                IsActive = true
            });

            // Visitor has a GB cookie context where GB gross Market flipped CatalogPricesIncludeTax & DisplayPricesIncTax = true
            var gbCookieCtx = new StorefrontDisplayContext(
                CurrencyCode: "GBP",
                CurrencySymbol: "£",
                DecimalPlaces: 2,
                ExchangeRate: 0.8m,
                StoreCurrencyCode: "USD",
                DisplayPricesIncTax: true,
                TaxCountryCode: "GB",
                TaxRegionCode: null)
            {
                CatalogPricesIncludeTax = true
            };

            var contextMock = new Mock<IStorefrontContextService>();
            contextMock.Setup(c => c.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(gbCookieCtx);

            var taxMock = new Mock<ITaxService>();
            taxMock.Setup(t => t.GetApplicableRateAsync(taxGroup.Id, "US", null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(8.25m);

            var catalogService = new StorefrontCatalogService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                _fixture.GetService<IProductSearchService>(),
                _fixture.GetService<ICurrencyService>(),
                _fixture.GetService<SlugHelper>(),
                storeSettingsService: storeSettings,
                storefrontContextService: contextMock.Object,
                priceResolutionService: _fixture.GetService<IPriceResolutionService>(),
                taxService: taxMock.Object,
                exchangeRateCache: _fixture.GetService<IExchangeRateCache>(),
                marketService: marketService);

            var page = await catalogService.GetProductsAsync(new CatalogQueryParameters
            {
                CountryCode = "US",
                CurrencyCode = "USD"
            });

            page.Items.Count().ShouldBe(1);
            var item = page.Items.Single();
            item.CurrencyCode.ShouldBe("USD");
            item.PricesIncludeTax.ShouldBeFalse();
            // Must stay $100.00 net — NOT $108.25 poisoned by GB cookie DisplayPricesIncTax=true
            item.MinPrice.ShouldBe(100.00m);
        }
        finally
        {
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
            runtime.Merchello.DisplayPricesIncTax = prevDisplayInc;
            runtime.Merchello.StoreCurrencyCode = prevCurrency;
        }
    }

    [Fact]
    public async Task S03_05_GetProductAndSearch_ConvertOptionPriceAdjustmentAndSearchMinMaxPricesToTargetCurrency()
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevCurrency = runtime.Merchello.StoreCurrencyCode;
        var prevDisplayInc = runtime.Merchello.DisplayPricesIncTax;
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;

        try
        {
            runtime.Merchello.StoreCurrencyCode = "USD";
            runtime.Merchello.DisplayPricesIncTax = false;
            runtime.Merchello.PricesIncludeTax = false;

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("Standard", 0m);
            var productType = builder.CreateProductType("Goods", "goods");
            var root = builder.CreateProductRoot("Gift Box", taxGroup, productType);
            root.RootUrl = "gift-box";
            root.ProductOptions =
            [
                new ProductOption
                {
                    Id = Guid.NewGuid(),
                    Name = "Gift Wrap",
                    Alias = "gift-wrap",
                    IsVariant = false,
                    ProductOptionValues =
                    [
                        new ProductOptionValue
                        {
                            Id = Guid.NewGuid(),
                            Name = "Premium Ribbon",
                            PriceAdjustment = 10m
                        }
                    ]
                }
            ];
            var variant = builder.CreateProduct("Gift Box Std", root, price: 50m);
            variant.Sku = "GIFT-STD";
            await builder.SaveChangesAsync();

            var fxMock = new Mock<IExchangeRateCache>();
            fxMock.Setup(f => f.GetRateAsync("USD", "JPY", It.IsAny<CancellationToken>())).ReturnsAsync(150m);
            fxMock.Setup(f => f.GetRateAsync("JPY", "USD", It.IsAny<CancellationToken>())).ReturnsAsync(1m / 150m);

            SearchQuery? capturedQuery = null;
            var searchMock = new Mock<IProductSearchService>();
            searchMock
                .Setup(s => s.SearchAsync(It.IsAny<SearchQuery>(), It.IsAny<CancellationToken>()))
                .Callback<SearchQuery, CancellationToken>((q, _) => capturedQuery = q)
                .ReturnsAsync(new SearchResult { Hits = [], TotalCount = 0, Page = 1, PageSize = 20 });

            var priceRes = new PriceResolutionService(
                _fixture.GetService<IMarketService>(),
                _fixture.GetService<IPriceListService>(),
                fxMock.Object,
                _fixture.GetService<ICurrencyConversionService>(),
                _fixture.GetService<ICurrencyService>());

            var catalogService = new StorefrontCatalogService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                searchMock.Object,
                _fixture.GetService<ICurrencyService>(),
                _fixture.GetService<SlugHelper>(),
                storeSettingsService: storeSettings,
                priceResolutionService: priceRes,
                exchangeRateCache: fxMock.Object);

            // 1. GetProductAsync converts $10 USD option adjustment to ¥1,500 JPY
            var detail = await catalogService.GetProductAsync("gift-box", currencyCode: "JPY", countryCode: "JP");
            detail.ShouldNotBeNull();
            detail.CurrencyCode.ShouldBe("JPY");
            detail.Options.Single().Values.Single().PriceAdjustment.ShouldBe(1500m);

            // 2. SearchAsync converts JPY MinPrice=3000, MaxPrice=15000 into USD $20-$100 before querying provider
            await catalogService.SearchAsync(new CatalogQueryParameters
            {
                CurrencyCode = "JPY",
                CountryCode = "JP",
                MinPrice = 3000m,
                MaxPrice = 15000m
            });

            capturedQuery.ShouldNotBeNull();
            capturedQuery.MinPrice.ShouldBe(20.00m);
            capturedQuery.MaxPrice.ShouldBe(100.00m);
        }
        finally
        {
            runtime.Merchello.StoreCurrencyCode = prevCurrency;
            runtime.Merchello.DisplayPricesIncTax = prevDisplayInc;
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
        }
    }

    [Fact]
    public async Task S03_06_CatalogStockAndProductAvailability_EnforceStoreWarehousesPurchaseabilityAndStoreAssignment()
    {
        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 0m);
        var productType = builder.CreateProductType("Goods", "goods");
        var euWarehouse = builder.CreateWarehouse("EU WH", "GB");
        var usWarehouse = builder.CreateWarehouse("US WH", "US");
        var root = builder.CreateProductRoot("Shared Camera", taxGroup, productType);
        root.RootUrl = "shared-camera";
        builder.AddWarehouseToProductRoot(root, euWarehouse);
        builder.AddWarehouseToProductRoot(root, usWarehouse);
        var variant = builder.CreateProduct("Shared Camera Body", root, price: 200m);
        variant.Sku = "CAM-01";
        builder.CreateProductWarehouse(variant, euWarehouse, stock: 0, trackStock: true);
        builder.CreateProductWarehouse(variant, usWarehouse, stock: 50, trackStock: true);

        var disabledRoot = builder.CreateProductRoot("Disabled Lens", taxGroup, productType);
        disabledRoot.RootUrl = "disabled-lens";
        var disabledVariant = builder.CreateProduct("Disabled Lens 50mm", disabledRoot, price: 100m);
        disabledVariant.AvailableForPurchase = false;
        disabledVariant.Sku = "LENS-OFF";
        await builder.SaveChangesAsync();

        var storeAId = Guid.NewGuid();
        var storeContextMock = new Mock<IStoreContext>();
        storeContextMock.Setup(s => s.CurrentStoreId).Returns(storeAId);

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetAllowedProductRootIdsAsync(storeAId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([root.Id]);
        multiStoreMock.Setup(m => m.GetAllowedWarehouseIdsAsync(storeAId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([euWarehouse.Id]);

        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevShowStock = runtime.Merchello.ShowStockLevels;
        runtime.Merchello.ShowStockLevels = true;

        try
        {
            var catalogService = new StorefrontCatalogService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                _fixture.GetService<IProductSearchService>(),
                _fixture.GetService<ICurrencyService>(),
                _fixture.GetService<SlugHelper>(),
                storeSettingsService: storeSettings,
                storeContext: storeContextMock.Object,
                multiStoreService: multiStoreMock.Object);

            // 1. InStockOnly under Store A (EU WH stock=0) must exclude Shared Camera despite US WH having 50
            var inStockPage = await catalogService.GetProductsAsync(new CatalogQueryParameters { InStockOnly = true });
            inStockPage.Items.ShouldBeEmpty();

            // 2. GetProductAsync under Store A must report InStock=false, AvailableStock=0 (never leaking US WH's 50)
            var detail = await catalogService.GetProductAsync("shared-camera");
            detail.ShouldNotBeNull();
            detail.Variants.Single().InStock.ShouldBeFalse();
            detail.Variants.Single().AvailableStock.ShouldBe(0);

            // 3. StorefrontApiController.GetProductAvailability returns 404 for disabled product AND unassigned product
            var controller = new StorefrontApiController(
                _fixture.GetService<ICheckoutService>(),
                _fixture.GetService<ICheckoutDiscountService>(),
                Mock.Of<IStorefrontContextService>(),
                _fixture.GetService<IProductService>(),
                _fixture.GetService<ILocationsService>(),
                _fixture.GetService<ICurrencyService>(),
                Mock.Of<IStorefrontDtoMapper>(),
                Options.Create(new MerchelloSettings()),
                storeContext: storeContextMock.Object,
                multiStoreService: multiStoreMock.Object)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var disabledResult = await controller.GetProductAvailability(disabledVariant.Id, "GB", null, 1, CancellationToken.None);
            disabledResult.ShouldBeOfType<NotFoundObjectResult>();

            // Assign disabledRoot to Store B only (not in Store A's allowedProductIds) and re-enable purchaseability
            disabledVariant.AvailableForPurchase = true;
            await _fixture.DbContext.SaveChangesAsync();
            _fixture.DbContext.ChangeTracker.Clear();

            var unassignedResult = await controller.GetProductAvailability(disabledVariant.Id, "GB", null, 1, CancellationToken.None);
            unassignedResult.ShouldBeOfType<NotFoundObjectResult>();
        }
        finally
        {
            runtime.Merchello.ShowStockLevels = prevShowStock;
        }
    }

    [Fact]
    public async Task S03_08_DeactivatedMarket_IsDiscardedByPriceResolutionAndBasketCalculation()
    {
        var marketService = _fixture.GetService<IMarketService>();
        var priceResolution = _fixture.GetService<IPriceResolutionService>();
        var checkoutService = _fixture.GetService<ICheckoutService>();

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Goods", "goods");
        var root = builder.CreateProductRoot("Promo Coat", taxGroup, productType);
        var product = builder.CreateProduct("Promo Coat M", root, price: 100m);
        await builder.SaveChangesAsync();

        var promoMarket = (await marketService.CreateMarketAsync(new CreateMarketDto
        {
            Name = "Flash Sale UK",
            CountryCodes = ["GB"],
            CurrencyCode = "USD",
            PercentageAdjustment = -20m,
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            IsActive = true
        })).ResultObject!;

        // Deactivate the market
        await marketService.UpdateMarketAsync(promoMarket.Id, new UpdateMarketDto
        {
            Name = promoMarket.Name,
            CountryCodes = ["GB"],
            CurrencyCode = "USD",
            PercentageAdjustment = -20m,
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true,
            IsActive = false
        });

        // 1. PriceResolutionService must ignore the inactive bound MarketId (price stays 100m, NOT 80m)
        var resolved = await priceResolution.ResolveProductPriceAsync(new PriceResolutionRequest
        {
            ProductId = product.Id,
            BasePriceInStoreCurrency = 100m,
            StoreCurrencyCode = "USD",
            TargetCurrencyCode = "USD",
            CountryCode = "GB",
            MarketId = promoMarket.Id,
            StorePricesIncludeTax = false
        });

        resolved.UnitPrice.ShouldBe(100m);
        resolved.MarketId.ShouldBeNull();

        // 2. BasketCalculationService must discard deactivated basket.MarketId and clear its ShippingPricesIncludeTaxOverride
        var basket = checkoutService.CreateBasket("USD", "$");
        basket.MarketId = promoMarket.Id;
        basket.PricesIncludeTax = true;
        var protectedData = basket.GetProtectedExtendedData();
        protectedData[Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride] = "true";
        protectedData[Constants.ExtendedDataKeys.PricesIncludeTaxOverride] = "true";
        basket.SetProtectedExtendedData(protectedData);

        var lineItem = checkoutService.CreateLineItem(product, 1);
        basket.LineItems.Add(lineItem);

        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB",
            ShippingAmountOverride = 10m
        });

        basket.MarketId.ShouldBeNull();
        basket.GetProtectedExtendedData().ContainsKey(Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride).ShouldBeFalse();
        basket.GetProtectedExtendedData().ContainsKey(Constants.ExtendedDataKeys.PricesIncludeTaxOverride).ShouldBeFalse();
    }

    [Fact]
    public async Task S03_13_SetCurrency_RejectsFictionalCurrencyCodeWhenBasketIsEmpty()
    {
        var storefrontContextMock = new Mock<IStorefrontContextService>();
        var controller = new StorefrontApiController(
            _fixture.GetService<ICheckoutService>(),
            _fixture.GetService<ICheckoutDiscountService>(),
            storefrontContextMock.Object,
            _fixture.GetService<IProductService>(),
            _fixture.GetService<ILocationsService>(),
            _fixture.GetService<ICurrencyService>(),
            Mock.Of<IStorefrontDtoMapper>(),
            Options.Create(new MerchelloSettings()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.SetCurrency(new SetCurrencyDto { CurrencyCode = "ZZZ" }, CancellationToken.None);

        result.ShouldBeOfType<BadRequestObjectResult>();
        storefrontContextMock.Verify(s => s.SetCurrency(It.IsAny<string>()), Times.Never);
    }
}
