using System.ComponentModel.DataAnnotations;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Models;
using Merchello.Core.Caching.Services;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Dtos;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Services;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Shipping;

[Collection("Integration Tests")]
public class AuditBatchF1ShippingBoundsAndCacheTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly IProductService _productService;
    private readonly ICurrencyService _currencyService;
    private readonly IStorefrontDtoMapper _storefrontDtoMapper;
    private readonly IOptions<MerchelloSettings> _settings;

    public AuditBatchF1ShippingBoundsAndCacheTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _productService = fixture.GetService<IProductService>();
        _currencyService = fixture.GetService<ICurrencyService>();
        _storefrontDtoMapper = new StorefrontDtoMapper(
            _currencyService,
            fixture.GetService<ICurrencyConversionService>());
        _settings = fixture.GetService<IOptions<MerchelloSettings>>();
    }

    #region MEM-01: DTO validation & StorefrontApiController bounds

    [Fact]
    public void BasketQuantityDtos_RangeAttributes_EnforceMaxLineItemQuantity()
    {
        ValidateDto(new AddToBasketDto { ProductId = Guid.NewGuid(), Quantity = 0 }).ShouldBeFalse();
        ValidateDto(new AddToBasketDto { ProductId = Guid.NewGuid(), Quantity = -5 }).ShouldBeFalse();
        ValidateDto(new AddToBasketDto { ProductId = Guid.NewGuid(), Quantity = 1 }).ShouldBeTrue();
        ValidateDto(new AddToBasketDto { ProductId = Guid.NewGuid(), Quantity = Constants.Basket.MaxLineItemQuantity }).ShouldBeTrue();
        ValidateDto(new AddToBasketDto { ProductId = Guid.NewGuid(), Quantity = Constants.Basket.MaxLineItemQuantity + 1 }).ShouldBeFalse();

        ValidateDto(new UpdateQuantityDto { LineItemId = Guid.NewGuid(), Quantity = -1 }).ShouldBeFalse();
        ValidateDto(new UpdateQuantityDto { LineItemId = Guid.NewGuid(), Quantity = 0 }).ShouldBeTrue();
        ValidateDto(new UpdateQuantityDto { LineItemId = Guid.NewGuid(), Quantity = Constants.Basket.MaxLineItemQuantity }).ShouldBeTrue();
        ValidateDto(new UpdateQuantityDto { LineItemId = Guid.NewGuid(), Quantity = Constants.Basket.MaxLineItemQuantity + 1 }).ShouldBeFalse();
    }

    [Fact]
    public async Task StorefrontApiController_AddToBasket_And_UpdateQuantity_RejectQuantityAboveMax()
    {
        var product = await SeedSimpleProductAsync();
        var controller = CreateStorefrontController();

        // Add above max -> 400 BadRequest
        var addTooManyResult = await controller.AddToBasket(new AddToBasketDto
        {
            ProductId = product.Id,
            Quantity = Constants.Basket.MaxLineItemQuantity + 1
        }, CancellationToken.None);

        var addBadRequest = addTooManyResult.ShouldBeOfType<BadRequestObjectResult>();
        var addErrorDto = addBadRequest.Value.ShouldBeOfType<BasketOperationResultDto>();
        addErrorDto.Success.ShouldBeFalse();
        addErrorDto.Message.ShouldNotBeNull();
        addErrorDto.Message.ShouldContain(Constants.Basket.MaxLineItemQuantity.ToString());

        // Add valid quantity
        var validAddResult = await controller.AddToBasket(new AddToBasketDto
        {
            ProductId = product.Id,
            Quantity = 2
        }, CancellationToken.None);
        validAddResult.ShouldBeOfType<OkObjectResult>();

        var basket = await _checkoutService.GetBasket(new GetBasketParameters(), CancellationToken.None);
        basket.ShouldNotBeNull();
        var lineItem = basket!.LineItems.Single(li => li.LineItemType == LineItemType.Product);

        // Update above max -> 400 BadRequest and basket unchanged
        var updateTooManyResult = await controller.UpdateQuantity(new UpdateQuantityDto
        {
            LineItemId = lineItem.Id,
            Quantity = Constants.Basket.MaxLineItemQuantity + 1
        }, CancellationToken.None);

        var updateBadRequest = updateTooManyResult.ShouldBeOfType<BadRequestObjectResult>();
        var updateErrorDto = updateBadRequest.Value.ShouldBeOfType<BasketOperationResultDto>();
        updateErrorDto.Success.ShouldBeFalse();
        updateErrorDto.Message.ShouldNotBeNull();
        updateErrorDto.Message.ShouldContain(Constants.Basket.MaxLineItemQuantity.ToString());

        // Update negative -> 400 BadRequest
        var updateNegativeResult = await controller.UpdateQuantity(new UpdateQuantityDto
        {
            LineItemId = lineItem.Id,
            Quantity = -1
        }, CancellationToken.None);
        updateNegativeResult.ShouldBeOfType<BadRequestObjectResult>();

        // Persisted basket quantity must remain 2
        using var verifyDb = _fixture.CreateDbContext();
        var persistedBasket = await verifyDb.Baskets.AsNoTracking().SingleAsync(b => b.Id == basket.Id);
        persistedBasket.LineItems.Single(li => li.Id == lineItem.Id).Quantity.ShouldBe(2);
    }

    #endregion

    #region MEM-01: CheckoutService & LineItemService bounds and overflow protection

    [Fact]
    public async Task CheckoutService_AddProductWithAddonsAsync_RejectsExcessiveIncomingAndMergedQuantities()
    {
        var product = await SeedSimpleProductAsync();

        // Single add above cap fails
        var directTooHigh = await _checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            ProductId = product.Id,
            Quantity = Constants.Basket.MaxLineItemQuantity + 1
        });
        directTooHigh.Success.ShouldBeFalse();
        directTooHigh.ErrorMessage.ShouldNotBeNull();
        directTooHigh.ErrorMessage.ShouldContain(Constants.Basket.MaxLineItemQuantity.ToString());

        // int.MaxValue fails immediately
        var intMaxResult = await _checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            ProductId = product.Id,
            Quantity = int.MaxValue
        });
        intMaxResult.Success.ShouldBeFalse();

        // Add 6,000 units -> succeeds
        var firstAdd = await _checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            ProductId = product.Id,
            Quantity = 6_000
        });
        firstAdd.Success.ShouldBeTrue();
        firstAdd.ProductLineItem.ShouldNotBeNull();

        // Add 4,001 more units -> merged total 10,001 exceeds cap and fails without mutating basket
        var overflowingMerge = await _checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            ProductId = product.Id,
            Quantity = 4_001
        });
        overflowingMerge.Success.ShouldBeFalse();
        overflowingMerge.ErrorMessage.ShouldNotBeNull();
        overflowingMerge.ErrorMessage.ShouldContain(Constants.Basket.MaxLineItemQuantity.ToString());

        var basketAfterRejectedMerge = await _checkoutService.GetBasket(new GetBasketParameters());
        basketAfterRejectedMerge.ShouldNotBeNull();
        basketAfterRejectedMerge!.LineItems.Single(li => li.LineItemType == LineItemType.Product).Quantity.ShouldBe(6_000);

        // Add exactly 4,000 more units -> reaches cap 10,000 and succeeds
        var exactCapMerge = await _checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            ProductId = product.Id,
            Quantity = 4_000
        });
        exactCapMerge.Success.ShouldBeTrue();

        var basketAtCap = await _checkoutService.GetBasket(new GetBasketParameters());
        basketAtCap.ShouldNotBeNull();
        basketAtCap!.LineItems.Single(li => li.LineItemType == LineItemType.Product).Quantity.ShouldBe(Constants.Basket.MaxLineItemQuantity);

        // One more unit -> fails and stays at cap
        var oneOverCap = await _checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            ProductId = product.Id,
            Quantity = 1
        });
        oneOverCap.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task CheckoutService_UpdateLineItemQuantity_RejectsAboveMaxWithoutMutatingBasket()
    {
        var product = await SeedSimpleProductAsync();

        var addResult = await _checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
        {
            ProductId = product.Id,
            Quantity = 3
        });
        addResult.Success.ShouldBeTrue();

        var basket = await _checkoutService.GetBasket(new GetBasketParameters());
        basket.ShouldNotBeNull();
        var lineItemId = basket!.LineItems.Single(li => li.LineItemType == LineItemType.Product).Id;

        // Direct service call with huge quantity must be rejected without mutating basket
        await _checkoutService.UpdateLineItemQuantity(lineItemId, Constants.Basket.MaxLineItemQuantity + 1, "GB");
        await _checkoutService.UpdateLineItemQuantity(lineItemId, int.MaxValue, "GB");

        var currentBasket = await _checkoutService.GetBasket(new GetBasketParameters());
        currentBasket.ShouldNotBeNull();
        currentBasket!.LineItems.Single(li => li.Id == lineItemId).Quantity.ShouldBe(3);
        currentBasket.Errors.ShouldContain(e =>
            e.RelatedLineItemId == lineItemId &&
            e.Message != null &&
            e.Message.Contains(Constants.Basket.MaxLineItemQuantity.ToString()));

        using var verifyDb = _fixture.CreateDbContext();
        var persistedBasket = await verifyDb.Baskets.AsNoTracking().SingleAsync(b => b.Id == basket.Id);
        persistedBasket.LineItems.Single(li => li.Id == lineItemId).Quantity.ShouldBe(3);
    }

    [Fact]
    public void LineItemService_AddLineItem_GuardsIntOverflowAndMaxQuantity()
    {
        var settings = Options.Create(new MerchelloSettings
        {
            DefaultRounding = MidpointRounding.AwayFromZero,
            StoreCurrencyCode = "USD"
        });
        var currencyService = new CurrencyService(settings);
        var taxCalculationService = new TaxCalculationService(currencyService);
        var lineItemFactory = new LineItemFactory(currencyService);
        var lineItemService = new LineItemService(currencyService, taxCalculationService, lineItemFactory);

        // Single line exceeding max is rejected without mutating list
        var singleList = new List<LineItem>();
        var oversized = LineItemFactory.CreateCustomLineItem(
            Guid.Empty, "Bulk Widget", "BULK-1", 10m, 5m, Constants.Basket.MaxLineItemQuantity + 1, false, 0m);
        oversized.LineItemType = LineItemType.Product;

        var singleErrors = lineItemService.AddLineItem(singleList, oversized);
        singleErrors.ShouldContain(e => e.Contains(Constants.Basket.MaxLineItemQuantity.ToString()));
        singleList.ShouldBeEmpty();

        // Merging quantities that would overflow int32 is rejected cleanly using long arithmetic
        var existing = LineItemFactory.CreateCustomLineItem(
            Guid.Empty, "Bulk Widget", "BULK-2", 10m, 5m, int.MaxValue - 5, false, 0m);
        existing.LineItemType = LineItemType.Product;
        var mergeList = new List<LineItem> { existing };

        var incoming = LineItemFactory.CreateCustomLineItem(
            Guid.Empty, "Bulk Widget", "BULK-2", 10m, 5m, 10, false, 0m);
        incoming.LineItemType = LineItemType.Product;

        var mergeErrors = lineItemService.AddLineItem(mergeList, incoming);
        mergeErrors.ShouldContain(e => e.Contains(Constants.Basket.MaxLineItemQuantity.ToString()));
        mergeList.Count.ShouldBe(1);
        mergeList[0].Quantity.ShouldBe(int.MaxValue - 5);
        incoming.Quantity.ShouldBe(10);
    }

    #endregion

    #region MEM-01: Bounded package expansion in ShippingQuoteService & DefaultOrderGroupingStrategy

    [Fact]
    public void AddPackagesForLineItem_WithinCap_PreservesExactPerUnitPackages()
    {
        var productPackages = new List<ProductPackage>
        {
            new() { Weight = 2m, LengthCm = 20m, WidthCm = 20m, HeightCm = 10m },
            new() { Weight = 1m, LengthCm = 10m, WidthCm = 10m, HeightCm = 10m }
        };

        var quotePackages = new List<ShipmentPackage>();
        ShippingQuoteService.AddPackagesForLineItem(quotePackages, productPackages, quantity: 3, addonWeightPerUnit: 0.5m);

        var groupingPackages = new List<ShipmentPackage>();
        DefaultOrderGroupingStrategy.AddPackagesForLineItem(groupingPackages, productPackages, quantity: 3, addonWeightPerUnit: 0.5m);

        foreach (var packages in new[] { quotePackages, groupingPackages })
        {
            packages.Count.ShouldBe(6);
            packages.Select(p => p.WeightKg).ShouldBe([2.5m, 1m, 2.5m, 1m, 2.5m, 1m]);
            packages.Sum(p => p.WeightKg).ShouldBe(10.5m);
            packages[0].LengthCm.ShouldBe(20m);
            packages[1].LengthCm.ShouldBe(10m);
        }
    }

    [Theory]
    [InlineData(1_000_000)]
    [InlineData(int.MaxValue)]
    public void AddPackagesForLineItem_HugeQuantity_CompletesWithBoundedPackagesAndExactTotalWeight(int hugeQuantity)
    {
        var productPackages = new List<ProductPackage>
        {
            new() { Weight = 2m, LengthCm = 30m, WidthCm = 20m, HeightCm = 15m },
            new() { Weight = 1m, LengthCm = 15m, WidthCm = 10m, HeightCm = 5m }
        };
        const decimal addonWeight = 0.5m;
        var expectedTotalWeight = (2m + 1m + addonWeight) * hugeQuantity;

        var quotePackages = new List<ShipmentPackage>();
        ShippingQuoteService.AddPackagesForLineItem(quotePackages, productPackages, hugeQuantity, addonWeight);

        var groupingPackages = new List<ShipmentPackage>();
        DefaultOrderGroupingStrategy.AddPackagesForLineItem(groupingPackages, productPackages, hugeQuantity, addonWeight);

        foreach (var packages in new[] { quotePackages, groupingPackages })
        {
            packages.Count.ShouldBe(2);
            packages.Count.ShouldBeLessThanOrEqualTo(ShippingQuoteService.MaxPackagesPerShipment);
            packages.Sum(p => p.WeightKg).ShouldBe(expectedTotalWeight);
            packages[0].WeightKg.ShouldBe((2m + addonWeight) * hugeQuantity);
            packages[0].LengthCm.ShouldBe(30m);
            packages[0].WidthCm.ShouldBe(20m);
            packages[0].HeightCm.ShouldBe(15m);
            packages[1].WeightKg.ShouldBe(1m * hugeQuantity);
            packages[1].LengthCm.ShouldBe(15m);
        }
    }

    [Fact]
    public void AddPackagesForLineItem_EmptyProductPackagesAndShipmentCapAndCancellation_HandledSafely()
    {
        // Empty packages with zero addon weight -> immediate no-op even for int.MaxValue
        var noOpPackages = new List<ShipmentPackage>();
        ShippingQuoteService.AddPackagesForLineItem(noOpPackages, [], int.MaxValue, 0m);
        noOpPackages.ShouldBeEmpty();

        // Empty packages with addon weight -> bounded single consolidated package with exact weight
        var addonOnlyPackages = new List<ShipmentPackage>();
        DefaultOrderGroupingStrategy.AddPackagesForLineItem(addonOnlyPackages, [], 1_000_000, 0.25m);
        addonOnlyPackages.Count.ShouldBe(1);
        addonOnlyPackages[0].WeightKg.ShouldBe(250_000m);

        // Shipment-wide package cap across 600 distinct line items stays bounded <= MaxPackagesPerShipment with exact total weight
        var singleTemplate = new List<ProductPackage> { new() { Weight = 1.5m, LengthCm = 10m, WidthCm = 10m, HeightCm = 10m } };
        var manyLinePackages = new List<ShipmentPackage>();
        for (var i = 0; i < 600; i++)
        {
            ShippingQuoteService.AddPackagesForLineItem(manyLinePackages, singleTemplate, quantity: 1, addonWeightPerUnit: 0m);
        }

        manyLinePackages.Count.ShouldBe(ShippingQuoteService.MaxPackagesPerShipment);
        manyLinePackages.Sum(p => p.WeightKg).ShouldBe(600 * 1.5m);

        // Cancelled token throws immediately
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Should.Throw<OperationCanceledException>(() =>
            ShippingQuoteService.AddPackagesForLineItem([], singleTemplate, 10, 0m, cts.Token));
        Should.Throw<OperationCanceledException>(() =>
            DefaultOrderGroupingStrategy.AddPackagesForLineItem([], singleTemplate, 10, 0m, cts.Token));
    }

    #endregion

    #region MEM-05: ShippingQuoteService checks cache before provider & DB work

    [Fact]
    public async Task GetQuotesAsync_CacheHit_SkipsProviderResolutionAndDatabaseQueries()
    {
        var (product, shippingOption) = await SeedShippableProductAsync();
        var basket = CreateShippableBasket(product, quantity: 1, countryCode: "GB", regionCode: "LDN", postalCode: "SW1A 1AA", city: "London");

        var (sut, counters) = CreateCacheInstrumentedShippingQuoteService(shippingOption.Id);

        // Call 1 (cache miss): resolves providers once, queries DB once, invokes provider once
        var firstQuotes = await sut.GetQuotesAsync(basket, "GB", "LDN");
        firstQuotes.Count.ShouldBe(1);
        firstQuotes.First().ServiceLevels.First().TotalCost.ShouldBe(9.99m);
        counters.ProviderManagerCalls.ShouldBe(1);
        counters.DatabaseScopeCalls.ShouldBe(1);
        counters.ProviderRateCalls.ShouldBe(1);

        // Call 2 (cache hit): MUST NOT call GetEnabledProvidersAsync, DB scope, or provider again
        var secondQuotes = await sut.GetQuotesAsync(basket, "GB", "LDN");
        secondQuotes.Count.ShouldBe(1);
        secondQuotes.First().ServiceLevels.First().TotalCost.ShouldBe(9.99m);
        counters.ProviderManagerCalls.ShouldBe(1);
        counters.DatabaseScopeCalls.ShouldBe(1);
        counters.ProviderRateCalls.ShouldBe(1);
    }

    [Fact]
    public async Task GetQuotesAsync_DifferentDestinationOrQuantity_ProducesDistinctCacheKeyAndRequotes()
    {
        var (product, shippingOption) = await SeedShippableProductAsync();
        var basket = CreateShippableBasket(product, quantity: 1, countryCode: "GB", regionCode: "LDN", postalCode: "SW1A 1AA", city: "London");

        var (sut, counters) = CreateCacheInstrumentedShippingQuoteService(shippingOption.Id);

        // 1. Initial call (miss)
        await sut.GetQuotesAsync(basket, "GB", "LDN");
        counters.ProviderManagerCalls.ShouldBe(1);
        counters.DatabaseScopeCalls.ShouldBe(1);

        // 2. Different region -> distinct key (miss)
        await sut.GetQuotesAsync(basket, "GB", "MAN");
        counters.ProviderManagerCalls.ShouldBe(2);
        counters.DatabaseScopeCalls.ShouldBe(2);

        // 3. Different postal code -> distinct key (miss)
        basket.ShippingAddress.PostalCode = "EC1A 1BB";
        await sut.GetQuotesAsync(basket, "GB", "LDN");
        counters.ProviderManagerCalls.ShouldBe(3);
        counters.DatabaseScopeCalls.ShouldBe(3);

        // 4. Different city -> distinct key (miss)
        basket.ShippingAddress.TownCity = "Manchester";
        await sut.GetQuotesAsync(basket, "GB", "LDN");
        counters.ProviderManagerCalls.ShouldBe(4);
        counters.DatabaseScopeCalls.ShouldBe(4);

        // 5. Different country -> distinct key (miss)
        await sut.GetQuotesAsync(basket, "US", "NY");
        counters.ProviderManagerCalls.ShouldBe(5);
        counters.DatabaseScopeCalls.ShouldBe(5);

        // 6. Modified basket quantity -> distinct key (miss)
        basket.LineItems[0].Quantity = 3;
        await sut.GetQuotesAsync(basket, "US", "NY");
        counters.ProviderManagerCalls.ShouldBe(6);
        counters.DatabaseScopeCalls.ShouldBe(6);

        // 7. Repeat call with same quantity and destination -> cache hit!
        await sut.GetQuotesAsync(basket, "US", "NY");
        counters.ProviderManagerCalls.ShouldBe(6);
        counters.DatabaseScopeCalls.ShouldBe(6);
    }

    [Fact]
    public async Task GetQuotesAsync_DifferentStoreId_UsesIsolatedStoreCacheKeys()
    {
        var (product, shippingOption) = await SeedShippableProductAsync();
        var basket = CreateShippableBasket(product, quantity: 1, countryCode: "GB", regionCode: "LDN", postalCode: "SW1A 1AA", city: "London");

        var storeContext = new StoreContext();
        var storeA = Guid.NewGuid();
        var storeB = Guid.NewGuid();

        var cacheService = CreateRealCacheService();
        var (sut, counters) = CreateCacheInstrumentedShippingQuoteService(
            shippingOption.Id,
            cacheService: cacheService,
            storeContext: storeContext);

        // Store A: first call misses, second call hits
        storeContext.SetStore(storeA, "store-a", isDefaultStore: false, isMultiStoreActive: true);
        await sut.GetQuotesAsync(basket, "GB", "LDN");
        await sut.GetQuotesAsync(basket, "GB", "LDN");
        counters.ProviderManagerCalls.ShouldBe(1);
        counters.DatabaseScopeCalls.ShouldBe(1);

        // Store B with identical basket & destination: must NOT hit Store A's cached quotes
        storeContext.SetStore(storeB, "store-b", isDefaultStore: false, isMultiStoreActive: true);
        await sut.GetQuotesAsync(basket, "GB", "LDN");
        counters.ProviderManagerCalls.ShouldBe(2);
        counters.DatabaseScopeCalls.ShouldBe(2);

        // Repeat under Store B -> cache hit
        await sut.GetQuotesAsync(basket, "GB", "LDN");
        counters.ProviderManagerCalls.ShouldBe(2);
        counters.DatabaseScopeCalls.ShouldBe(2);

        // Invalidate Store A's store tag -> Store A re-quotes, Store B remains cached
        await cacheService.RemoveByTagAsync(StoreCacheKeyHelper.BuildStoreTag(storeA));

        storeContext.SetStore(storeB, "store-b", isDefaultStore: false, isMultiStoreActive: true);
        await sut.GetQuotesAsync(basket, "GB", "LDN");
        counters.ProviderManagerCalls.ShouldBe(2);
        counters.DatabaseScopeCalls.ShouldBe(2);

        storeContext.SetStore(storeA, "store-a", isDefaultStore: false, isMultiStoreActive: true);
        await sut.GetQuotesAsync(basket, "GB", "LDN");
        counters.ProviderManagerCalls.ShouldBe(3);
        counters.DatabaseScopeCalls.ShouldBe(3);
    }

    #endregion

    #region Helpers

    private static bool ValidateDto(object dto)
    {
        var results = new List<ValidationResult>();
        return Validator.TryValidateObject(dto, new ValidationContext(dto), results, validateAllProperties: true);
    }

    private StorefrontApiController CreateStorefrontController()
    {
        return new StorefrontApiController(
            _checkoutService,
            Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<IStorefrontContextService>(),
            _productService,
            Mock.Of<ILocationsService>(),
            _currencyService,
            _storefrontDtoMapper,
            _settings);
    }

    private async Task<Product> SeedSimpleProductAsync()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20m);
        var productRoot = dataBuilder.CreateProductRoot("Bounded Widget", taxGroup);
        var product = dataBuilder.CreateProduct("Bounded Widget - Default", productRoot, price: 15.00m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return product;
    }

    private async Task<(Product Product, ShippingOption ShippingOption)> SeedShippableProductAsync()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20m);
        var warehouse = dataBuilder.CreateWarehouse("Primary Warehouse", "GB");
        dataBuilder.AddServiceRegion(warehouse, "GB");
        dataBuilder.AddServiceRegion(warehouse, "US");

        var shippingOption = dataBuilder.CreateShippingOption("Standard Shipping", warehouse, fixedCost: 9.99m);
        shippingOption.ShippingCosts.Add(new ShippingCost { CountryCode = "GB", Cost = 9.99m });
        shippingOption.ShippingCosts.Add(new ShippingCost { CountryCode = "US", Cost = 14.99m });

        var productRoot = dataBuilder.CreateProductRoot("Shippable Product", taxGroup);
        var product = dataBuilder.CreateProduct("Shippable Product - Standard", productRoot, price: 25.00m);
        product.PackageConfigurations =
        [
            new ProductPackage { Weight = 1.5m, LengthCm = 20m, WidthCm = 15m, HeightCm = 10m }
        ];

        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 100);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (product, shippingOption);
    }

    private Basket CreateShippableBasket(
        Product product,
        int quantity,
        string countryCode,
        string? regionCode,
        string? postalCode,
        string? city)
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var basket = dataBuilder.CreateBasket(currencyCode: "USD", currencySymbol: "$");
        basket.ShippingAddress = new Address
        {
            CountryCode = countryCode,
            CountyState = new CountyState { RegionCode = regionCode },
            PostalCode = postalCode,
            TownCity = city
        };
        var lineItem = dataBuilder.CreateBasketLineItem(product, quantity);
        basket.LineItems.Add(lineItem);
        basket.SubTotal = lineItem.Amount * lineItem.Quantity;
        return basket;
    }

    private static CacheService CreateRealCacheService()
    {
        var appCaches = new AppCaches(
            new ObjectCacheAppCache(),
            NoAppCache.Instance,
            new IsolatedCaches(_ => new ObjectCacheAppCache()));
        return new CacheService(appCaches, Options.Create(new CacheOptions { DefaultTtlSeconds = 300 }));
    }

    private (ShippingQuoteService Service, QuoteCallCounters Counters) CreateCacheInstrumentedShippingQuoteService(
        Guid shippingOptionId,
        CacheService? cacheService = null,
        IStoreContext? storeContext = null)
    {
        var counters = new QuoteCallCounters();
        var innerScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var countingScopeProviderMock = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        countingScopeProviderMock
            .Setup(p => p.CreateScope(It.IsAny<RepositoryCacheMode>(), It.IsAny<bool?>()))
            .Returns((RepositoryCacheMode mode, bool? autoComplete) =>
            {
                counters.IncrementDatabaseScopeCalls();
                return innerScopeProvider.CreateScope(mode, autoComplete);
            });

        var providerMock = new Mock<IShippingProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new ShippingProviderMetadata
        {
            Key = "flat-rate",
            DisplayName = "Flat Rate",
            ConfigCapabilities = new ProviderConfigCapabilities { UsesLiveRates = false }
        });
        providerMock.Setup(p => p.IsAvailableFor(It.IsAny<ShippingQuoteRequest>())).Returns(true);
        providerMock
            .Setup(p => p.GetRatesAsync(It.IsAny<ShippingQuoteRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                counters.IncrementProviderRateCalls();
                return new ShippingRateQuote
                {
                    ProviderKey = "flat-rate",
                    ProviderName = "Flat Rate",
                    ServiceLevels =
                    [
                        new ShippingServiceLevel
                        {
                            ServiceCode = shippingOptionId.ToString(),
                            ServiceName = "Standard Shipping",
                            TotalCost = 9.99m,
                            CurrencyCode = "USD"
                        }
                    ]
                };
            });

        var registeredProvider = new RegisteredShippingProvider(
            providerMock.Object,
            new ShippingProviderConfiguration
            {
                Id = Guid.NewGuid(),
                ProviderKey = "flat-rate",
                IsEnabled = true,
                SortOrder = 1
            });

        var providerManagerMock = new Mock<IShippingProviderManager>();
        providerManagerMock
            .Setup(m => m.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                counters.IncrementProviderManagerCalls();
                return new[] { registeredProvider };
            });

        var warehouseConfigServiceMock = new Mock<IWarehouseProviderConfigService>();
        warehouseConfigServiceMock
            .Setup(m => m.GetByProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<WarehouseProviderConfig>());

        var sut = new ShippingQuoteService(
            countingScopeProviderMock.Object,
            providerManagerMock.Object,
            _fixture.GetService<IShippingCostResolver>(),
            warehouseConfigServiceMock.Object,
            cacheService ?? CreateRealCacheService(),
            _settings,
            _currencyService,
            NullLogger<ShippingQuoteService>.Instance,
            storeSettingsService: null,
            storeContext: storeContext);

        return (sut, counters);
    }

    private sealed class QuoteCallCounters
    {
        private int _providerManagerCalls;
        private int _databaseScopeCalls;
        private int _providerRateCalls;

        public int ProviderManagerCalls => Volatile.Read(ref _providerManagerCalls);
        public int DatabaseScopeCalls => Volatile.Read(ref _databaseScopeCalls);
        public int ProviderRateCalls => Volatile.Read(ref _providerRateCalls);

        public void IncrementProviderManagerCalls() => Interlocked.Increment(ref _providerManagerCalls);
        public void IncrementDatabaseScopeCalls() => Interlocked.Increment(ref _databaseScopeCalls);
        public void IncrementProviderRateCalls() => Interlocked.Increment(ref _providerRateCalls);
    }

    #endregion
}
