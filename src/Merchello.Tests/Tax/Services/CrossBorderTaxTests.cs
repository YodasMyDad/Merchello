using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shipping.Services;
using Merchello.Tests.Accounting;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Tax.Services;

/// <summary>
/// Prices that include the tax of the home country, sold to a country with another rate.
/// </summary>
public class CrossBorderTaxTests
{
    private static readonly Guid TaxGroupId = Guid.NewGuid();

    private static readonly CurrencyService Currency = new(Options.Create(new MerchelloSettings
    {
        DefaultRounding = MidpointRounding.AwayFromZero,
        StoreCurrencyCode = "GBP"
    }));

    [Theory]
    [MemberData(nameof(RoundingModes))]
    public void GoodsWithoutTaxAtHome_GetTheTaxOfTheDestinationAdded(OrderRoundingMode roundingMode)
    {
        var result = GeneratedTaxBasisBaskets.Calculate(CreateBasket(homeRate: 0m, destinationRate: 20m, roundingMode));

        result.Tax.ShouldBe(42m);
        result.Shipping.ShouldBe(12m);
        result.Total.ShouldBe(252m);
    }

    [Theory]
    [MemberData(nameof(RoundingModes))]
    public void GoodsWithoutTaxAtHomeOrAtTheDestination_KeepTheirPrice(OrderRoundingMode roundingMode)
    {
        var result = GeneratedTaxBasisBaskets.Calculate(CreateBasket(homeRate: 0m, destinationRate: 0m, roundingMode));

        result.Tax.ShouldBe(0m);
        result.Total.ShouldBe(210m);
    }

    [Theory]
    [MemberData(nameof(RoundingModes))]
    public void AnUnknownHomeRate_IsTakenForTheRateOfTheDestination(OrderRoundingMode roundingMode)
    {
        var result = GeneratedTaxBasisBaskets.Calculate(CreateBasket(homeRate: null, destinationRate: 20m, roundingMode));

        // Rounded per unit, the tax on each of the two items is 16.67
        result.Tax.ShouldBe(roundingMode == OrderRoundingMode.Unit ? 35.01m : 35m);
        result.Total.ShouldBe(210m);
    }

    [Theory]
    [MemberData(nameof(RoundingModes))]
    public void WithTheSettingOff_ThePriceStaysTheSameEverywhere(OrderRoundingMode roundingMode)
    {
        var basket = CreateBasket(homeRate: 0m, destinationRate: 20m, roundingMode, enableCrossBorderDynamicVat: false);

        GeneratedTaxBasisBaskets.Calculate(basket).Total.ShouldBe(210m);
    }

    [Theory]
    [InlineData("CA", "GB", "GB", TaxCalculationSource.Destination, true)]
    [InlineData("CA", "GB", "ca ", TaxCalculationSource.Destination, false)]
    [InlineData("CA", "GB", null, TaxCalculationSource.Destination, false)]
    [InlineData("CA", "GB", "GB", TaxCalculationSource.Origin, false)]
    [InlineData(null, "GB", "GB", TaxCalculationSource.Destination, false)]
    [InlineData(null, "GB", "DE", TaxCalculationSource.Destination, true)]
    [InlineData(null, "GB", "DE", TaxCalculationSource.Origin, false)]
    public void WhetherASaleIsConverted_IsOneQuestion(
        string? homeTaxCountry, string defaultCountry, string? destination, TaxCalculationSource source, bool expected)
    {
        var settings = new MerchelloSettings
        {
            HomeTaxCountryCode = homeTaxCountry,
            DefaultShippingCountry = defaultCountry,
            TaxCalculationSource = source,
            EnableCrossBorderDynamicVat = true
        };

        settings.ReplacesHomeTax(destination).ShouldBe(expected);
        settings.EnableCrossBorderDynamicVat = false;
        settings.ReplacesHomeTax(destination).ShouldBeFalse();
    }

    [Theory]
    [InlineData(0, 200, 40)]
    [InlineData(5, 190.48, 38.10)]
    [InlineData(20, 166.67, 33.33)]
    [InlineData(null, 166.67, 33.33)]
    public void DeliveryRates_SeeTheSameTaxAsCheckout(int? homeRate, decimal expectedNet, decimal expectedTax)
    {
        var line = CreateLine(20m);
        var homeRates = homeRate is { } rate ? new Dictionary<Guid, decimal> { [TaxGroupId] = rate } : null;

        var (net, tax) = ShippingGroupMetricsHelper.ComputeBasketLineItemsNetAndTax(
            [line],
            new Basket { PricesIncludeTax = true, LineItems = [line] },
            "GBP",
            Currency,
            enableCrossBorderDynamicVat: true,
            homeRates);

        net.ShouldBe(expectedNet);
        tax.ShouldBe(expectedTax);
    }

    /// <summary>
    /// The hashes were made by running these baskets through the code as it was before a home rate of 0 was known
    /// (commit 85c88df2e). A different hash means that stores with tax in their prices now charge other amounts.
    /// </summary>
    [Theory]
    [InlineData("GBP", "719A9E6FC14BEE2F")]
    [InlineData("JPY", "DCE1BFB4BAFBF806")]
    [InlineData("KWD", "3965197AED4BFF23")]
    public void GeneratedBasketsWithTaxAtHome_HaveTheTotalsOfTheEarlierVersion(string currencyCode, string expectedHash)
    {
        decimal[] homeRates = [5m, 7.7m, 19m, 20m, 25.5m];
        var random = new Random(26);
        var totals = GeneratedTaxBasisBaskets.Create(currencyCode, pricesIncludeTax: true, seed: 26, count: 2000)
            // Delivery of goods without tax holds no tax at home, and that is now known
            .Where(basket => basket.LineItems.Any(li => li.IsTaxable))
            .Select(basket => GeneratedTaxBasisBaskets.Describe(new CalculateLineItemsParameters
            {
                LineItems = basket.LineItems,
                ShippingAmount = basket.ShippingAmount,
                CurrencyCode = basket.CurrencyCode,
                IsShippingTaxable = basket.IsShippingTaxable,
                ShippingTaxRate = basket.ShippingTaxRate,
                IsTaxExempt = basket.IsTaxExempt,
                RoundingMode = basket.RoundingMode,
                PricesIncludeTax = true,
                ShippingPricesIncludeTax = basket.ShippingPricesIncludeTax,
                EnableCrossBorderDynamicVat = true,
                HomeTaxRate = random.Next(2) == 0 ? null : 20m,
                HomeTaxRatesByGroup = basket.LineItems
                    .Where(li => li.TaxGroupId.HasValue)
                    .Select(li => li.TaxGroupId!.Value)
                    .Distinct()
                    .ToDictionary(id => id, _ => homeRates[random.Next(homeRates.Length)])
            }));

        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', totals))))[..16].ShouldBe(expectedHash);
    }

    public static TheoryData<OrderRoundingMode> RoundingModes() => [.. Enum.GetValues<OrderRoundingMode>()];

    private static CalculateLineItemsParameters CreateBasket(
        decimal? homeRate,
        decimal destinationRate,
        OrderRoundingMode roundingMode,
        bool enableCrossBorderDynamicVat = true) => new()
    {
        LineItems = [CreateLine(destinationRate)],
        ShippingAmount = 10m,
        CurrencyCode = "GBP",
        IsShippingTaxable = true,
        RoundingMode = roundingMode,
        PricesIncludeTax = true,
        ShippingPricesIncludeTax = true,
        EnableCrossBorderDynamicVat = enableCrossBorderDynamicVat,
        HomeTaxRatesByGroup = homeRate is { } rate ? new Dictionary<Guid, decimal> { [TaxGroupId] = rate } : null
    };

    private static LineItem CreateLine(decimal taxRate) => new()
    {
        Id = Guid.NewGuid(),
        Sku = "FOOD",
        Name = "Food",
        LineItemType = LineItemType.Product,
        Amount = 100m,
        Quantity = 2,
        IsTaxable = true,
        TaxRate = taxRate,
        TaxGroupId = TaxGroupId
    };
}
