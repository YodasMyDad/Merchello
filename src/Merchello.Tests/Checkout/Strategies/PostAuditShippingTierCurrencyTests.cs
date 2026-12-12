using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Strategies;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Warehouses.Factories;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout.Strategies;

/// <summary>
/// Post-audit M-01: checkout order grouping must round percentage-of-subtotal shipping price tiers in the
/// STORE currency (the currency the group subtotal is held in), never in the shopper's display currency.
/// </summary>
public class PostAuditShippingTierCurrencyTests
{
    [Fact]
    public async Task M01_PercentageTier_StoreGbp_ShopperBrowsingInJpy_RoundsShippingToStoreCurrencyPence()
    {
        // 7.5% of £49.99 = 3.74925 -> £3.75 (rounding with JPY decimals would produce £4.00)
        var cost = await ResolveGroupedFlatRateCostAsync(
            storeCurrencyCode: "GBP",
            displayCurrencyCode: "JPY",
            unitPrice: 49.99m,
            tierPercentage: 7.5m);

        cost.ShouldBe(3.75m);
    }

    [Fact]
    public async Task M01_PercentageTier_StoreJpy_ShopperBrowsingInUsd_RoundsShippingToWholeYen()
    {
        // 7.5% of ¥4,999 = 374.925 -> ¥375 (rounding with USD decimals would produce ¥374.93)
        var cost = await ResolveGroupedFlatRateCostAsync(
            storeCurrencyCode: "JPY",
            displayCurrencyCode: "USD",
            unitPrice: 4999m,
            tierPercentage: 7.5m);

        cost.ShouldBe(375m);
    }

    private static async Task<decimal> ResolveGroupedFlatRateCostAsync(
        string storeCurrencyCode,
        string displayCurrencyCode,
        decimal unitPrice,
        decimal tierPercentage)
    {
        var settings = Options.Create(new MerchelloSettings { StoreCurrencyCode = storeCurrencyCode });
        var shippingCostResolver = new ShippingCostResolver(
            new PostcodeMatcher(),
            new CurrencyService(settings),
            settings);

        var warehouseId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var shippingOptionId = Guid.NewGuid();

        var warehouse = CreateWarehouse(warehouseId, shippingOptionId, tierPercentage);
        var product = CreateProduct(productId, warehouse, unitPrice);

        var warehouseServiceMock = new Mock<IWarehouseService>();
        warehouseServiceMock
            .Setup(x => x.SelectWarehouseForProduct(
                It.IsAny<SelectWarehouseForProductParameters>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WarehouseSelectionResult { Warehouse = warehouse });

        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredShippingProvider>());

        var strategy = new DefaultOrderGroupingStrategy(
            warehouseServiceMock.Object,
            new ShippingOptionEligibilityService(shippingCostResolver),
            shippingCostResolver,
            new Mock<IShippingQuoteService>().Object,
            shippingProviderManagerMock.Object,
            new Mock<IWarehouseProviderConfigService>().Object,
            settings,
            NullLogger<DefaultOrderGroupingStrategy>.Instance);

        var context = CreateContext(displayCurrencyCode, product, warehouse, CreateLineItem(productId, unitPrice));

        var result = await strategy.GroupItemsAsync(context);

        result.Success.ShouldBeTrue(string.Join("; ", result.Errors));
        result.Groups.Count.ShouldBe(1);
        var option = result.Groups[0].AvailableShippingOptions.ShouldHaveSingleItem();
        option.ShippingOptionId.ShouldBe(shippingOptionId);
        return option.Cost;
    }

    private static OrderGroupingContext CreateContext(
        string displayCurrencyCode,
        Product product,
        Warehouse warehouse,
        LineItem lineItem)
    {
        var addressFactory = new AddressFactory();

        // Basket.Currency is the shopper's DISPLAY currency; line amounts stay in store currency.
        var basket = new BasketFactory().Create(null, displayCurrencyCode, displayCurrencyCode);
        basket.LineItems = [lineItem];
        basket.SubTotal = lineItem.Amount;
        basket.Total = lineItem.Amount;

        return new OrderGroupingContext
        {
            Basket = basket,
            BillingAddress = addressFactory.CreateFromFormData(
                firstName: "Test",
                lastName: "User",
                address1: "123 Main St",
                address2: null,
                city: "London",
                postalCode: "SW1A 1AA",
                countryCode: "GB",
                regionCode: null,
                phone: null,
                email: "test@example.com"),
            ShippingAddress = addressFactory.CreateFromFormData(
                firstName: "Test",
                lastName: "User",
                address1: "123 Main St",
                address2: null,
                city: "London",
                postalCode: "SW1A 1AA",
                countryCode: "GB",
                regionCode: null,
                phone: null,
                email: "test@example.com"),
            Products = new Dictionary<Guid, Product> { [product.Id] = product },
            Warehouses = new Dictionary<Guid, Warehouse> { [warehouse.Id] = warehouse }
        };
    }

    private static LineItem CreateLineItem(Guid productId, decimal amount)
    {
        var lineItem = LineItemFactory.CreateCustomLineItem(
            Guid.Empty,
            "Test Product",
            "TEST-SKU",
            amount,
            cost: 0m,
            quantity: 1,
            isTaxable: false,
            taxRate: 0m);
        lineItem.LineItemType = LineItemType.Product;
        lineItem.ProductId = productId;
        lineItem.OrderId = null;
        return lineItem;
    }

    private static Warehouse CreateWarehouse(Guid id, Guid shippingOptionId, decimal tierPercentage)
    {
        var address = new AddressFactory().CreateFromFormData(
            firstName: "Warehouse",
            lastName: "Address",
            address1: "1 Depot Way",
            address2: null,
            city: "London",
            postalCode: "SW1A 1AA",
            countryCode: "GB",
            regionCode: null,
            phone: null,
            email: null);

        var warehouse = new WarehouseFactory().Create("Main Warehouse", address);
        warehouse.Id = id;

        var option = new ShippingOptionFactory().Create(
            "Standard Delivery",
            5.99m,
            warehouse,
            daysFrom: 3,
            daysTo: 5,
            isNextDay: false,
            nextDayCutOffTime: null);
        option.Id = shippingOptionId;
        option.WarehouseId = warehouse.Id;
        option.SetPriceTiers(
        [
            new ShippingPriceTier
            {
                Id = Guid.NewGuid(),
                ShippingOptionId = shippingOptionId,
                CountryCode = "*",
                MinOrderTotal = 0m,
                MaxOrderTotal = null,
                Rate = tierPercentage,
                RateMode = ShippingPriceTierRateMode.PercentageOfSubtotal,
                IncludeTaxInThreshold = false
            }
        ]);

        warehouse.ShippingOptions = [option];
        return warehouse;
    }

    private static Product CreateProduct(Guid id, Warehouse warehouse, decimal price)
    {
        var taxGroup = new TaxGroupFactory().Create("Standard VAT", 20m);
        taxGroup.Id = Guid.NewGuid();
        var productType = new ProductTypeFactory().Create("Default", "default");
        productType.Id = Guid.NewGuid();

        var productRoot = new ProductRootFactory().Create(
            "Test Product",
            taxGroup,
            productType,
            []);
        productRoot.Id = Guid.NewGuid();

        var product = new ProductFactory(new SlugHelper()).Create(
            productRoot,
            "Test Product",
            price,
            costOfGoods: 0m,
            gtin: string.Empty,
            sku: "TEST-SKU",
            isDefault: true);
        product.Id = id;
        product.ProductRootId = productRoot.Id;
        product.ShippingOptions = warehouse.ShippingOptions.ToList();
        return product;
    }
}
