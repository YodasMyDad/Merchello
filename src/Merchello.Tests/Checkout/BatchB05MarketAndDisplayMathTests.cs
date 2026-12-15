using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Regression tests for Audit Batch B05 covering Market/PriceList tax-inclusivity precedence,
/// missing-FX PresentmentUnitPriceOverride cleanup, free-basket display rounding, and deterministic
/// mixed-PriceList basket state (S03-01, S03-03, S03-05, S03-06).
/// </summary>
[Collection("Integration Tests")]
public class BatchB05MarketAndDisplayMathTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public BatchB05MarketAndDisplayMathTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S03_01_StorefrontCatalogService_MarketPricesIncludeTaxFalse_OverridesStoreTrueForOptionsAndFallbackPrices()
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;
        var prevDisplayInc = runtime.Merchello.DisplayPricesIncTax;
        var prevCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            // Store default is gross (PricesIncludeTax = true), DisplayPricesIncTax = false
            runtime.Merchello.PricesIncludeTax = true;
            runtime.Merchello.DisplayPricesIncTax = false;
            runtime.Merchello.StoreCurrencyCode = "GBP";

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("Standard 20%", 20m);
            var productType = builder.CreateProductType("Goods", "goods");
            var root = builder.CreateProductRoot("Custom Mug", taxGroup, productType);
            root.RootUrl = "custom-mug";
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
                            Name = "Premium Box",
                            PriceAdjustment = 12.00m
                        }
                    ]
                }
            ];
            var variant = builder.CreateProduct("Custom Mug Standard", root, price: 24.00m);
            variant.Sku = "MUG-STD";
            await builder.SaveChangesAsync();

            // Active Market explicitly overrides PricesIncludeTax = false, so StorefrontDisplayContext resolves both to false
            var netMarketCtx = new StorefrontDisplayContext(
                CurrencyCode: "GBP",
                CurrencySymbol: "£",
                DecimalPlaces: 2,
                ExchangeRate: 1m,
                StoreCurrencyCode: "GBP",
                DisplayPricesIncTax: false,
                TaxCountryCode: "US",
                TaxRegionCode: null)
            {
                CatalogPricesIncludeTax = false
            };

            var contextMock = new Mock<IStorefrontContextService>();
            contextMock.Setup(c => c.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(netMarketCtx);

            var taxMock = new Mock<ITaxService>();
            taxMock.Setup(t => t.GetApplicableRateAsync(taxGroup.Id, "US", null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(20m);

            // Null priceResolutionService exercises both option PriceAdjustment conversion AND fallback unit pricing
            var catalogService = new StorefrontCatalogService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                _fixture.GetService<IProductSearchService>(),
                _fixture.GetService<ICurrencyService>(),
                _fixture.GetService<SlugHelper>(),
                storeSettingsService: storeSettings,
                storefrontContextService: contextMock.Object,
                priceResolutionService: null,
                taxService: taxMock.Object,
                exchangeRateCache: _fixture.GetService<IExchangeRateCache>(),
                marketService: _fixture.GetService<IMarketService>());

            var productDto = await catalogService.GetProductAsync(
                "custom-mug",
                currencyCode: "GBP",
                countryCode: "US");

            productDto.ShouldNotBeNull();
            // Must NOT divide by 1.20 (which would wrongly yield 20.00m and 10.00m)
            productDto.Variants.Single().Price.ShouldBe(24.00m);
            var optionValue = productDto.Options.Single().Values.Single();
            optionValue.PriceAdjustment.ShouldBe(12.00m);
        }
        finally
        {
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
            runtime.Merchello.DisplayPricesIncTax = prevDisplayInc;
            runtime.Merchello.StoreCurrencyCode = prevCurrency;
        }
    }

    [Fact]
    public async Task S03_03_CheckoutService_MissingFxRate_ClearsForeignPresentmentOverrideInsteadOfPairingWithStoreAmount()
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            runtime.Merchello.StoreCurrencyCode = "GBP";

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("Standard", 20m);
            var productType = builder.CreateProductType("Goods", "goods");
            var root = builder.CreateProductRoot("Jacket", taxGroup, productType);
            var product = builder.CreateProduct("Jacket Large", root, price: 100.00m);
            product.Sku = "JKT-L";
            await builder.SaveChangesAsync();

            var priceListId = Guid.NewGuid();
            var priceResolutionMock = new Mock<IPriceResolutionService>();
            priceResolutionMock
                .Setup(p => p.ResolveProductPriceAsync(It.IsAny<PriceResolutionRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResolvedProductPrice
                {
                    UnitPrice = 15.00m,
                    CurrencyCode = "EUR",
                    IsFixedPresentmentOverride = true,
                    PriceListId = priceListId,
                    PricesIncludeTax = false,
                    Source = "MarketPriceList"
                });

            // Simulate missing FX rate for EUR -> GBP
            var missingFxCache = new Mock<IExchangeRateCache>();
            missingFxCache
                .Setup(c => c.GetRateAsync("EUR", "GBP", It.IsAny<CancellationToken>()))
                .ReturnsAsync((decimal?)null);

            var checkoutService = new CheckoutService(
                _fixture.GetService<ILineItemService>(),
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                _fixture.GetService<IHttpContextAccessor>(),
                _fixture.GetService<IBasketCalculationService>(),
                _fixture.GetService<IOrderConfirmationService>(),
                _fixture.GetService<ICheckoutProtocolStateService>(),
                _fixture.GetService<IShippingCostResolver>(),
                _fixture.GetService<BasketFactory>(),
                _fixture.GetService<LineItemFactory>(),
                _fixture.GetService<AddressFactory>(),
                _fixture.GetService<IMerchelloNotificationPublisher>(),
                Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }),
                _fixture.GetService<IOrderGroupingStrategyResolver>(),
                _fixture.GetService<IProductService>(),
                _fixture.GetService<IWarehouseService>(),
                _fixture.GetService<IInvoiceService>(),
                _fixture.GetService<ILocalityCatalog>(),
                _fixture.GetService<ICheckoutSessionService>(),
                missingFxCache.Object,
                _fixture.GetService<ICurrencyService>(),
                NullLogger<CheckoutService>.Instance,
                storeSettingsService: storeSettings,
                priceResolutionService: priceResolutionMock.Object);

            var basket = checkoutService.CreateBasket("EUR", "€");
            var lineItem = checkoutService.CreateLineItem(product, 1)!;
            // Pre-populate stale values to also prove they get cleared when FX fails
            lineItem.PresentmentUnitPriceOverride = 15.00m;
            lineItem.PriceListId = priceListId;
            lineItem.ExtendedData[Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = "EUR";
            basket.LineItems.Add(lineItem);

            await checkoutService.ResolveLineItemPriceAsync(basket, lineItem, product, "DE", CancellationToken.None);

            lineItem.PresentmentUnitPriceOverride.ShouldBeNull();
            lineItem.PriceListId.ShouldBeNull();
            lineItem.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency).ShouldBeFalse();
            lineItem.Amount.ShouldBe(100.00m);
        }
        finally
        {
            runtime.Merchello.StoreCurrencyCode = prevCurrency;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void S03_05_DisplayCurrencyExtensions_FreeBasketWithPresentmentOverride_PreservesZeroTotal(bool displayPricesIncTax)
    {
        var currencyService = _fixture.GetService<ICurrencyService>();
        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "GBP",
            SubTotal = 12.60m,
            Discount = 12.60m,
            AdjustedSubTotal = 0m,
            Shipping = 0m,
            Tax = 0m,
            Total = 0m,
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    LineItemType = LineItemType.Product,
                    Name = "Fixed Override Product",
                    Sku = "FIX-1",
                    Quantity = 1,
                    Amount = 12.60m, // 12.60 * 0.7931 = 9.993 -> rounds to 9.99 (subTotalDelta = +0.01)
                    PresentmentUnitPriceOverride = 10.00m,
                    IsTaxable = true,
                    TaxRate = 20m,
                    ExtendedData = new Dictionary<string, object>
                    {
                        [Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = "GBP"
                    }
                },
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    LineItemType = LineItemType.Discount,
                    Name = "100% Off",
                    Sku = "DISC-100",
                    Quantity = 1,
                    Amount = -12.60m
                }
            ]
        };

        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 0.7931m,
            StoreCurrencyCode: "USD",
            DisplayPricesIncTax: displayPricesIncTax,
            TaxCountryCode: "GB",
            TaxRegionCode: null);

        var amounts = basket.GetDisplayAmounts(displayContext, currencyService);

        amounts.SubTotal.ShouldBe(10.00m);
        amounts.Discount.ShouldBe(10.00m);
        amounts.Total.ShouldBe(0.00m);
    }

    [Fact]
    public async Task S03_06_MixedPriceListTaxInclusivity_IsDeterministicRegardlessOfLineItemOrder()
    {
        var storeSettings = _fixture.GetService<IMerchelloStoreSettingsService>();
        var runtime = await storeSettings.GetRuntimeSettingsAsync();
        var prevPricesInc = runtime.Merchello.PricesIncludeTax;
        var prevCurrency = runtime.Merchello.StoreCurrencyCode;

        try
        {
            runtime.Merchello.PricesIncludeTax = false;
            runtime.Merchello.StoreCurrencyCode = "USD";

            var builder = _fixture.CreateDataBuilder();
            var taxGroup = builder.CreateTaxGroup("Standard", 20m);
            var productType = builder.CreateProductType("Goods", "goods");
            var root = builder.CreateProductRoot("Mixed Widget", taxGroup, productType);
            var prodA = builder.CreateProduct("Widget A", root, price: 50m);
            var prodB = builder.CreateProduct("Widget B", root, price: 60m);
            await builder.SaveChangesAsync();

            var plA = Guid.NewGuid();
            var plB = Guid.NewGuid();

            // Case 1: Two same-tier MarketPriceLists with conflicting PricesIncludeTax (true vs. false)
            var conflictingResolutionMock = new Mock<IPriceResolutionService>();
            conflictingResolutionMock
                .Setup(p => p.ResolveProductPriceAsync(
                    It.Is<PriceResolutionRequest>(r => r.ProductId == prodA.Id),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResolvedProductPrice
                {
                    UnitPrice = 50m,
                    CurrencyCode = "USD",
                    IsFixedPresentmentOverride = true,
                    PriceListId = plA,
                    PricesIncludeTax = true,
                    Source = "MarketPriceList"
                });
            conflictingResolutionMock
                .Setup(p => p.ResolveProductPriceAsync(
                    It.Is<PriceResolutionRequest>(r => r.ProductId == prodB.Id),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResolvedProductPrice
                {
                    UnitPrice = 60m,
                    CurrencyCode = "USD",
                    IsFixedPresentmentOverride = true,
                    PriceListId = plB,
                    PricesIncludeTax = false,
                    Source = "MarketPriceList"
                });

            var freezer = new PriceFreezerService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                conflictingResolutionMock.Object,
                storeSettings,
                _fixture.GetService<IExchangeRateCache>(),
                _fixture.GetService<ICurrencyService>());

            var basketAB = CreateFrozenBasket(prodA, prodB);
            var basketBA = CreateFrozenBasket(prodB, prodA);

            await freezer.ThawPricesAsync(new ThawPricesParameters { Basket = basketAB, Force = true, RefreshFromCatalog = true });
            await freezer.ThawPricesAsync(new ThawPricesParameters { Basket = basketBA, Force = true, RefreshFromCatalog = true });

            // Must be identical regardless of line-item order (tie-breaks deterministically to store baseline: false)
            basketAB.PricesIncludeTax.ShouldBeFalse();
            basketBA.PricesIncludeTax.ShouldBe(basketAB.PricesIncludeTax);

            // Case 2: MemberTierPriceList (higher precedence, true) vs. MarketPriceList (lower precedence, false)
            var tieredResolutionMock = new Mock<IPriceResolutionService>();
            tieredResolutionMock
                .Setup(p => p.ResolveProductPriceAsync(
                    It.Is<PriceResolutionRequest>(r => r.ProductId == prodA.Id),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResolvedProductPrice
                {
                    UnitPrice = 45m,
                    CurrencyCode = "USD",
                    IsFixedPresentmentOverride = true,
                    PriceListId = plA,
                    PricesIncludeTax = true,
                    Source = "MemberTierPriceList"
                });
            tieredResolutionMock
                .Setup(p => p.ResolveProductPriceAsync(
                    It.Is<PriceResolutionRequest>(r => r.ProductId == prodB.Id),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResolvedProductPrice
                {
                    UnitPrice = 60m,
                    CurrencyCode = "USD",
                    IsFixedPresentmentOverride = true,
                    PriceListId = plB,
                    PricesIncludeTax = false,
                    Source = "MarketPriceList"
                });

            var tieredFreezer = new PriceFreezerService(
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                tieredResolutionMock.Object,
                storeSettings,
                _fixture.GetService<IExchangeRateCache>(),
                _fixture.GetService<ICurrencyService>());

            var tieredAB = CreateFrozenBasket(prodA, prodB);
            var tieredBA = CreateFrozenBasket(prodB, prodA);

            await tieredFreezer.ThawPricesAsync(new ThawPricesParameters { Basket = tieredAB, Force = true, RefreshFromCatalog = true });
            await tieredFreezer.ThawPricesAsync(new ThawPricesParameters { Basket = tieredBA, Force = true, RefreshFromCatalog = true });

            // MemberTierPriceList wins deterministically in both item orders
            tieredAB.PricesIncludeTax.ShouldBeTrue();
            tieredBA.PricesIncludeTax.ShouldBeTrue();
        }
        finally
        {
            runtime.Merchello.PricesIncludeTax = prevPricesInc;
            runtime.Merchello.StoreCurrencyCode = prevCurrency;
        }
    }

    private static Basket CreateFrozenBasket(Product first, Product second) =>
        new()
        {
            Id = Guid.NewGuid(),
            Currency = "USD",
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = first.Id,
                    Sku = first.Sku,
                    Name = first.Name,
                    LineItemType = LineItemType.Product,
                    Quantity = 1,
                    Amount = first.Price,
                    FrozenUnitPrice = first.Price,
                    PriceFrozenAtUtc = DateTime.UtcNow.AddHours(-2)
                },
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = second.Id,
                    Sku = second.Sku,
                    Name = second.Name,
                    LineItemType = LineItemType.Product,
                    Quantity = 1,
                    Amount = second.Price,
                    FrozenUnitPrice = second.Price,
                    PriceFrozenAtUtc = DateTime.UtcNow.AddHours(-2)
                }
            ]
        };
}
