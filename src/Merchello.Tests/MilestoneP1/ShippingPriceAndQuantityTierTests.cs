using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MilestoneP1;

[Collection("Integration Tests")]
public class ShippingPriceAndQuantityTierTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ShippingPriceAndQuantityTierTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public void PriceTiers_FixedPerOrder_PercentageOfSubtotal_And_IncludeTaxInThreshold_WorkAccurately()
    {
        var resolver = new ShippingCostResolver(new PostcodeMatcher());
        var option = new ShippingOption
        {
            Id = Guid.NewGuid(),
            Name = "Standard",
            FixedCost = 7.50m
        };
        option.SetPriceTiers(
        [
            new ShippingPriceTier
            {
                Id = Guid.NewGuid(),
                CountryCode = "*",
                MinOrderTotal = 0m,
                MaxOrderTotal = 50m,
                Rate = 5.00m,
                RateMode = ShippingPriceTierRateMode.FixedPerOrder,
                IncludeTaxInThreshold = false
            },
            new ShippingPriceTier
            {
                Id = Guid.NewGuid(),
                CountryCode = "*",
                MinOrderTotal = 50m,
                MaxOrderTotal = null,
                Rate = 0m,
                RateMode = ShippingPriceTierRateMode.FixedPerOrder,
                IncludeTaxInThreshold = false
            },
            new ShippingPriceTier
            {
                Id = Guid.NewGuid(),
                CountryCode = "GB",
                MinOrderTotal = 45m,
                MaxOrderTotal = null,
                Rate = 0m,
                RateMode = ShippingPriceTierRateMode.FixedPerOrder,
                IncludeTaxInThreshold = true
            },
            new ShippingPriceTier
            {
                Id = Guid.NewGuid(),
                CountryCode = "DE",
                MinOrderTotal = 0m,
                MaxOrderTotal = null,
                Rate = 10m, // 10% of subtotal
                RateMode = ShippingPriceTierRateMode.PercentageOfSubtotal,
                IncludeTaxInThreshold = false
            }
        ]);

        // Under £50 universal -> £5.00 replaces base £7.50
        resolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = option,
            CountryCode = "US",
            OrderSubTotal = 40m,
            OrderTax = 4m
        }).ShouldBe(5.00m);

        // Over £50 universal -> £0.00 Free shipping
        resolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = option,
            CountryCode = "US",
            OrderSubTotal = 55m,
            OrderTax = 5m
        }).ShouldBe(0m);

        // GB specific tier includes tax: subtotal £40 + tax £8 = £48 >= £45 -> Free!
        resolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = option,
            CountryCode = "GB",
            OrderSubTotal = 40m,
            OrderTax = 8m
        }).ShouldBe(0m);

        // DE percentage tier: 10% of 80 = 8.00
        resolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = option,
            CountryCode = "DE",
            OrderSubTotal = 80m,
            OrderTax = 15.20m
        }).ShouldBe(8.00m);
    }

    [Fact]
    public void QuantityTiers_FixedPerOrder_FixedPerItem_And_WeightSurchargeStacking()
    {
        var resolver = new ShippingCostResolver(new PostcodeMatcher());
        var option = new ShippingOption
        {
            Id = Guid.NewGuid(),
            Name = "Per-Item Freight",
            FixedCost = 10.00m
        };
        option.SetQuantityTiers(
        [
            new ShippingQuantityTier
            {
                Id = Guid.NewGuid(),
                CountryCode = "*",
                MinQuantity = 1,
                MaxQuantity = 3,
                Rate = 6.00m,
                RateMode = ShippingQuantityTierRateMode.FixedPerOrder
            },
            new ShippingQuantityTier
            {
                Id = Guid.NewGuid(),
                CountryCode = "*",
                MinQuantity = 3,
                MaxQuantity = null,
                Rate = 2.50m,
                RateMode = ShippingQuantityTierRateMode.FixedPerItem
            }
        ]);
        option.SetShippingWeightTiers(
        [
            new ShippingWeightTier
            {
                Id = Guid.NewGuid(),
                CountryCode = "*",
                MinWeightKg = 5m,
                MaxWeightKg = null,
                Surcharge = 4.00m
            }
        ]);

        // 2 items, 2kg -> FixedPerOrder £6.00 + 0 weight surcharge = £6.00
        resolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = option,
            CountryCode = "US",
            ItemQuantity = 2,
            WeightKg = 2m
        }).ShouldBe(6.00m);

        // 5 items, 6kg -> FixedPerItem (5 * 2.50 = 12.50) + weight surcharge 4.00 = 16.50
        resolver.GetTotalShippingCost(new ShippingCostCalculationParameters
        {
            ShippingOption = option,
            CountryCode = "US",
            ItemQuantity = 5,
            WeightKg = 6m
        }).ShouldBe(16.50m);
    }

    [Fact]
    public async Task ShippingOptionService_PersistsPriceAndQuantityTiers_InSqlite()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Tier WH", "GB");
        var option = dataBuilder.CreateShippingOption("Tiered Option", warehouse, fixedCost: 5.00m);
        await dataBuilder.SaveChangesAsync();

        var shippingOptionService = _fixture.GetService<IShippingOptionService>();

        var priceCreate = await shippingOptionService.AddPriceTierAsync(option.Id, new CreateShippingPriceTierDto
        {
            CountryCode = "GB",
            MinOrderTotal = 50m,
            MaxOrderTotal = null,
            Rate = 0m,
            RateMode = ShippingPriceTierRateMode.FixedPerOrder,
            IncludeTaxInThreshold = false
        });
        priceCreate.Success.ShouldBeTrue();
        priceCreate.ResultObject.ShouldNotBeNull();

        var qtyCreate = await shippingOptionService.AddQuantityTierAsync(option.Id, new CreateShippingQuantityTierDto
        {
            CountryCode = "*",
            MinQuantity = 5,
            MaxQuantity = 10,
            Rate = 3.00m,
            RateMode = ShippingQuantityTierRateMode.FixedPerItem
        });
        qtyCreate.Success.ShouldBeTrue();
        qtyCreate.ResultObject.ShouldNotBeNull();

        var detail = await shippingOptionService.GetByIdAsync(option.Id);
        detail.ShouldNotBeNull();
        detail!.PriceTiers.Count.ShouldBe(1);
        detail.PriceTiers[0].MinOrderTotal.ShouldBe(50m);
        detail.QuantityTiers.Count.ShouldBe(1);
        detail.QuantityTiers[0].MinQuantity.ShouldBe(5);
        detail.QuantityTiers[0].Rate.ShouldBe(3.00m);

        var deletePrice = await shippingOptionService.DeletePriceTierAsync(priceCreate.ResultObject!.Id);
        deletePrice.Success.ShouldBeTrue();

        var deleteQty = await shippingOptionService.DeleteQuantityTierAsync(qtyCreate.ResultObject!.Id);
        deleteQty.Success.ShouldBeTrue();

        var afterDelete = await shippingOptionService.GetByIdAsync(option.Id);
        afterDelete!.PriceTiers.ShouldBeEmpty();
        afterDelete.QuantityTiers.ShouldBeEmpty();
    }
}
