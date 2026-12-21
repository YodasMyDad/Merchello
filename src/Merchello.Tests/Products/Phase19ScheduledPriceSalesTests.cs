using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

[Collection("Integration Tests")]
public class Phase19ScheduledPriceSalesTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IProductService _productService;
    private readonly ICheckoutService _checkoutService;

    public Phase19ScheduledPriceSalesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _productService = fixture.GetService<IProductService>();
        _checkoutService = fixture.GetService<ICheckoutService>();
    }

    [Fact]
    public void GetEffectiveSalePricing_HandlesLegacyScheduledActiveAndEndedWindows()
    {
        var now = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);

        // 1. Legacy upgrade compatibility: OnSale = true, SaleStartUtc = null, SaleEndUtc = null
        var legacy = ProductSalePricingExtensions.GetEffectiveSalePricing(
            price: 40m, onSale: true, previousPrice: 50m, saleStartUtc: null, saleEndUtc: null, utcNow: now);
        legacy.IsOnSale.ShouldBeTrue();
        legacy.EffectivePrice.ShouldBe(40m);
        legacy.CompareAtPrice.ShouldBe(50m);
        legacy.Status.ShouldBe(ProductSaleScheduleStatus.Active);

        // 2. Scheduled future sale: charges PreviousPrice ($50), IsOnSale = false
        var scheduled = ProductSalePricingExtensions.GetEffectiveSalePricing(
            price: 40m, onSale: true, previousPrice: 50m, saleStartUtc: now.AddHours(2), saleEndUtc: now.AddDays(2), utcNow: now);
        scheduled.IsOnSale.ShouldBeFalse();
        scheduled.EffectivePrice.ShouldBe(50m);
        scheduled.CompareAtPrice.ShouldBeNull();
        scheduled.Status.ShouldBe(ProductSaleScheduleStatus.Scheduled);

        // 3. Active scheduled sale: charges sale Price ($40), CompareAtPrice = $50
        var active = ProductSalePricingExtensions.GetEffectiveSalePricing(
            price: 40m, onSale: true, previousPrice: 50m, saleStartUtc: now.AddHours(-2), saleEndUtc: now.AddHours(2), utcNow: now);
        active.IsOnSale.ShouldBeTrue();
        active.EffectivePrice.ShouldBe(40m);
        active.CompareAtPrice.ShouldBe(50m);
        active.Status.ShouldBe(ProductSaleScheduleStatus.Active);

        // 4. Ended scheduled sale: automatically reverts to PreviousPrice ($50) with zero delay
        var ended = ProductSalePricingExtensions.GetEffectiveSalePricing(
            price: 40m, onSale: true, previousPrice: 50m, saleStartUtc: now.AddDays(-2), saleEndUtc: now.AddMinutes(-1), utcNow: now);
        ended.IsOnSale.ShouldBeFalse();
        ended.EffectivePrice.ShouldBe(50m);
        ended.CompareAtPrice.ShouldBeNull();
        ended.Status.ShouldBe(ProductSaleScheduleStatus.Ended);

        // 5. Feed sale_price_effective_date formatting
        var formatted = ProductSalePricingExtensions.FormatSalePriceEffectiveDate(
            onSale: true,
            price: 40m,
            previousPrice: 50m,
            saleStartUtc: new DateTime(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc),
            saleEndUtc: new DateTime(2026, 11, 30, 23, 59, 0, DateTimeKind.Utc),
            utcNow: new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));
        formatted.ShouldBe("2026-11-27T00:00:00Z/2026-11-30T23:59:00Z");
    }

    [Fact]
    public async Task UpdateVariant_ValidatesAndPersistsSaleWindow_AndSupportsClearing()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse", "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);
        var productType = builder.CreateProductType("Apparel", "apparel");
        var root = builder.CreateProductRoot("Winter Coat", taxGroup, productType);
        var variant = builder.CreateProduct("Winter Coat - M", root, price: 80m);
        variant.Sku = "COAT-M";
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(variant, warehouse, stock: 10);
        await builder.SaveChangesAsync();

        var start = DateTime.UtcNow.AddDays(1);
        var end = DateTime.UtcNow.AddDays(3);

        // Invalid: end before start
        var badDates = await _productService.UpdateVariant(root.Id, variant.Id, new UpdateVariantDto
        {
            OnSale = true,
            Price = 60m,
            PreviousPrice = 80m,
            SaleStartUtc = end,
            SaleEndUtc = start
        });
        badDates.Success.ShouldBeFalse();

        // Invalid: scheduled sale without PreviousPrice > Price
        var badRegularPrice = await _productService.UpdateVariant(root.Id, variant.Id, new UpdateVariantDto
        {
            OnSale = true,
            Price = 80m,
            PreviousPrice = 80m,
            SaleStartUtc = start,
            SaleEndUtc = end
        });
        badRegularPrice.Success.ShouldBeFalse();

        // Valid scheduled sale
        var valid = await _productService.UpdateVariant(root.Id, variant.Id, new UpdateVariantDto
        {
            OnSale = true,
            Price = 60m,
            PreviousPrice = 80m,
            SaleStartUtc = start,
            SaleEndUtc = end
        });
        valid.Success.ShouldBeTrue();
        valid.ResultObject!.SaleStartUtc.ShouldNotBeNull();
        valid.ResultObject.SaleEndUtc.ShouldNotBeNull();

        // Clear sale dates
        var cleared = await _productService.UpdateVariant(root.Id, variant.Id, new UpdateVariantDto
        {
            ClearSaleStartUtc = true,
            ClearSaleEndUtc = true
        });
        cleared.Success.ShouldBeTrue();
        cleared.ResultObject!.SaleStartUtc.ShouldBeNull();
        cleared.ResultObject.SaleEndUtc.ShouldBeNull();
    }

    [Fact]
    public async Task CheckoutBasket_RespectsScheduledSaleWindowImmediatelyAtUtcBoundary()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Warehouse", "US");
        var taxGroup = builder.CreateTaxGroup("Zero Tax", 0m);
        var productType = builder.CreateProductType("Goods", "goods");
        var root = builder.CreateProductRoot("Flash Gadget", taxGroup, productType);

        var futureVariant = builder.CreateProduct("Future Sale Variant", root, price: 70m);
        futureVariant.Sku = "FLASH-FUTURE";
        futureVariant.OnSale = true;
        futureVariant.PreviousPrice = 100m;
        futureVariant.SaleStartUtc = DateTime.UtcNow.AddHours(6);
        futureVariant.SaleEndUtc = DateTime.UtcNow.AddDays(2);

        var activeVariant = builder.CreateProduct("Active Sale Variant", root, price: 70m);
        activeVariant.Sku = "FLASH-ACTIVE";
        activeVariant.OnSale = true;
        activeVariant.PreviousPrice = 100m;
        activeVariant.SaleStartUtc = DateTime.UtcNow.AddHours(-2);
        activeVariant.SaleEndUtc = DateTime.UtcNow.AddHours(6);

        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(futureVariant, warehouse, stock: 10);
        builder.CreateProductWarehouse(activeVariant, warehouse, stock: 10);
        await builder.SaveChangesAsync();

        // Adding future-scheduled sale variant charges regular PreviousPrice ($100)
        var basket1 = _checkoutService.CreateBasket("USD", "$");
        var liFuture = _checkoutService.CreateLineItem(futureVariant, 1);
        await _checkoutService.AddToBasketAsync(basket1, liFuture, "US");
        basket1.SubTotal.ShouldBe(100m);

        // Adding active-window sale variant charges sale Price ($70)
        var basket2 = _checkoutService.CreateBasket("USD", "$");
        var liActive = _checkoutService.CreateLineItem(activeVariant, 1);
        await _checkoutService.AddToBasketAsync(basket2, liActive, "US");
        basket2.SubTotal.ShouldBe(70m);
    }
}
