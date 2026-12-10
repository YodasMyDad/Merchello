using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shipping.Services;

public class ShippingCostResolverTests
{
    private readonly ShippingCostResolver _resolver = new();

    #region ResolveBaseCost - Priority Chain

    [Fact]
    public void ResolveBaseCost_StateMatch_TakesPriority()
    {
        // Arrange
        List<ShippingCost> costs =
        [
            CreateCost("*", 20m),
            CreateCost("US", 15m),
            CreateCost("US", 10m, "CA")
        ];

        // Act
        var result = _resolver.ResolveBaseCost(costs, "US", "CA", fixedCostFallback: 25m);

        // Assert
        result.ShouldBe(10m);
    }

    [Fact]
    public void ResolveBaseCost_CountryMatch_WhenNoStateMatch()
    {
        // Arrange
        List<ShippingCost> costs =
        [
            CreateCost("*", 20m),
            CreateCost("US", 15m),
            CreateCost("US", 10m, "CA")
        ];

        // Act
        var result = _resolver.ResolveBaseCost(costs, "US", "NY", fixedCostFallback: 25m);

        // Assert
        result.ShouldBe(15m);
    }

    [Fact]
    public void ResolveBaseCost_UniversalWildcard_WhenNoCountryMatch()
    {
        // Arrange
        List<ShippingCost> costs =
        [
            CreateCost("*", 20m),
            CreateCost("US", 15m)
        ];

        // Act
        var result = _resolver.ResolveBaseCost(costs, "GB", null, fixedCostFallback: 25m);

        // Assert
        result.ShouldBe(20m);
    }

    [Fact]
    public void ResolveBaseCost_FixedCostFallback_WhenNoCostsMatch()
    {
        // Arrange
        List<ShippingCost> costs =
        [
            CreateCost("US", 15m)
        ];

        // Act
        var result = _resolver.ResolveBaseCost(costs, "GB", null, fixedCostFallback: 25m);

        // Assert
        result.ShouldBe(25m);
    }

    [Fact]
    public void ResolveBaseCost_FixedCostFallback_WhenCostsEmpty()
    {
        // Act
        var result = _resolver.ResolveBaseCost([], "GB", null, fixedCostFallback: 9.99m);

        // Assert
        result.ShouldBe(9.99m);
    }

    [Fact]
    public void ResolveBaseCost_ReturnsNull_WhenNoCostsAndNoFallback()
    {
        // Act
        var result = _resolver.ResolveBaseCost([], "GB", null);

        // Assert
        result.ShouldBeNull();
    }

    [Fact]
    public void ResolveBaseCost_ReturnsNull_WhenNoMatchAndNoFallback()
    {
        // Arrange
        List<ShippingCost> costs =
        [
            CreateCost("US", 15m)
        ];

        // Act
        var result = _resolver.ResolveBaseCost(costs, "GB", null);

        // Assert
        result.ShouldBeNull();
    }

    #endregion

    #region ResolveBaseCost - Case Insensitivity

    [Fact]
    public void ResolveBaseCost_CaseInsensitive_CountryCode()
    {
        // Arrange
        List<ShippingCost> costs =
        [
            CreateCost("US", 15m)
        ];

        // Act
        var result = _resolver.ResolveBaseCost(costs, "us", null);

        // Assert
        result.ShouldBe(15m);
    }

    [Fact]
    public void ResolveBaseCost_CaseInsensitive_StateCode()
    {
        // Arrange
        List<ShippingCost> costs =
        [
            CreateCost("US", 10m, "CA")
        ];

        // Act
        var result = _resolver.ResolveBaseCost(costs, "us", "ca");

        // Assert
        result.ShouldBe(10m);
    }

    #endregion

    #region ResolveBaseCost - Edge Cases

    [Fact]
    public void ResolveBaseCost_CountryMatchIgnoresStateCosts()
    {
        // Arrange - only a state-specific cost, no country-level cost
        List<ShippingCost> costs =
        [
            CreateCost("US", 10m, "CA")
        ];

        // Act - requesting US with no state
        var result = _resolver.ResolveBaseCost(costs, "US", null, fixedCostFallback: 20m);

        // Assert - should fall back to fixed cost since no country-level or wildcard match
        result.ShouldBe(20m);
    }

    [Fact]
    public void ResolveBaseCost_NullState_SkipsStatePriority()
    {
        // Arrange
        List<ShippingCost> costs =
        [
            CreateCost("US", 15m),
            CreateCost("US", 10m, "CA")
        ];

        // Act
        var result = _resolver.ResolveBaseCost(costs, "US", null);

        // Assert
        result.ShouldBe(15m);
    }

    [Fact]
    public void ResolveBaseCost_ZeroCost_ReturnsZero()
    {
        // Arrange
        List<ShippingCost> costs =
        [
            CreateCost("GB", 0m)
        ];

        // Act
        var result = _resolver.ResolveBaseCost(costs, "GB", null);

        // Assert
        result.ShouldBe(0m);
    }

    #endregion

    #region ResolveWeightTierSurcharge - Priority Chain

    [Fact]
    public void ResolveWeightTierSurcharge_StateTier_TakesPriority()
    {
        // Arrange
        List<ShippingWeightTier> tiers =
        [
            CreateTier("*", null, 0, null, 5m),
            CreateTier("US", null, 0, null, 10m),
            CreateTier("US", "CA", 0, null, 15m)
        ];

        // Act
        var result = _resolver.ResolveWeightTierSurcharge(tiers, 2m, "US", "CA");

        // Assert
        result.ShouldBe(15m);
    }

    [Fact]
    public void ResolveWeightTierSurcharge_CountryTier_WhenNoStateMatch()
    {
        // Arrange
        List<ShippingWeightTier> tiers =
        [
            CreateTier("*", null, 0, null, 5m),
            CreateTier("US", null, 0, null, 10m)
        ];

        // Act
        var result = _resolver.ResolveWeightTierSurcharge(tiers, 2m, "US", "NY");

        // Assert
        result.ShouldBe(10m);
    }

    [Fact]
    public void ResolveWeightTierSurcharge_UniversalTier_WhenNoCountryMatch()
    {
        // Arrange
        List<ShippingWeightTier> tiers =
        [
            CreateTier("*", null, 0, null, 5m),
            CreateTier("US", null, 0, null, 10m)
        ];

        // Act
        var result = _resolver.ResolveWeightTierSurcharge(tiers, 2m, "GB", null);

        // Assert
        result.ShouldBe(5m);
    }

    [Fact]
    public void ResolveWeightTierSurcharge_ReturnsZero_WhenNoTiers()
    {
        // Act
        var result = _resolver.ResolveWeightTierSurcharge([], 2m, "US", null);

        // Assert
        result.ShouldBe(0m);
    }

    [Fact]
    public void ResolveWeightTierSurcharge_ReturnsZero_WhenZeroWeight()
    {
        // Arrange
        List<ShippingWeightTier> tiers =
        [
            CreateTier("*", null, 0, null, 5m)
        ];

        // Act
        var result = _resolver.ResolveWeightTierSurcharge(tiers, 0m, "US", null);

        // Assert
        result.ShouldBe(0m);
    }

    #endregion

    #region ResolveWeightTierSurcharge - Weight Range Boundaries

    [Fact]
    public void ResolveWeightTierSurcharge_MinWeightInclusive()
    {
        // Arrange - tier from 5kg
        List<ShippingWeightTier> tiers =
        [
            CreateTier("*", null, 5m, 10m, 8m)
        ];

        // Act - exactly at min boundary
        var result = _resolver.ResolveWeightTierSurcharge(tiers, 5m, "US", null);

        // Assert
        result.ShouldBe(8m);
    }

    [Fact]
    public void ResolveWeightTierSurcharge_BelowMinWeight_NoSurcharge()
    {
        // Arrange
        List<ShippingWeightTier> tiers =
        [
            CreateTier("*", null, 5m, 10m, 8m)
        ];

        // Act
        var result = _resolver.ResolveWeightTierSurcharge(tiers, 4.99m, "US", null);

        // Assert
        result.ShouldBe(0m);
    }

    [Fact]
    public void ResolveWeightTierSurcharge_MaxWeightExclusive()
    {
        // Arrange - tier up to 10kg (exclusive)
        List<ShippingWeightTier> tiers =
        [
            CreateTier("*", null, 5m, 10m, 8m)
        ];

        // Act - exactly at max boundary
        var result = _resolver.ResolveWeightTierSurcharge(tiers, 10m, "US", null);

        // Assert
        result.ShouldBe(0m);
    }

    [Fact]
    public void ResolveWeightTierSurcharge_NullMaxWeight_Unlimited()
    {
        // Arrange - open-ended tier (no max)
        List<ShippingWeightTier> tiers =
        [
            CreateTier("*", null, 10m, null, 20m)
        ];

        // Act
        var result = _resolver.ResolveWeightTierSurcharge(tiers, 100m, "US", null);

        // Assert
        result.ShouldBe(20m);
    }

    #endregion

    #region GetTotalShippingCost

    [Fact]
    public void GetTotalShippingCost_BaseCostOnly_WhenNoWeight()
    {
        // Arrange
        var option = CreateShippingOption(fixedCost: 5.99m);

        // Act
        var result = _resolver.GetTotalShippingCost(option, "GB", null);

        // Assert
        result.ShouldBe(5.99m);
    }

    [Fact]
    public void GetTotalShippingCost_BasePlusWeightSurcharge()
    {
        // Arrange
        var option = CreateShippingOption(fixedCost: 5.99m);
        option.SetShippingWeightTiers(
        [
            CreateTier("*", null, 0, null, 3m)
        ]);

        // Act
        var result = _resolver.GetTotalShippingCost(option, "GB", null, weightKg: 2m);

        // Assert
        result.ShouldBe(8.99m);
    }

    [Fact]
    public void GetTotalShippingCost_DestinationCostOverridesFixedCost()
    {
        // Arrange
        var option = CreateShippingOption(fixedCost: 5.99m);
        option.SetShippingCosts(
        [
            CreateCost("US", 14.99m)
        ]);

        // Act
        var result = _resolver.GetTotalShippingCost(option, "US", null);

        // Assert
        result.ShouldBe(14.99m);
    }

    [Fact]
    public void GetTotalShippingCost_ReturnsNull_WhenCountryIsExcluded()
    {
        // Arrange
        var option = CreateShippingOption(fixedCost: 5.99m);
        option.SetExcludedRegions(
        [
            CreateExcludedRegion("GB")
        ]);

        // Act
        var result = _resolver.GetTotalShippingCost(option, "GB", null);

        // Assert
        result.ShouldBeNull();
    }

    [Fact]
    public void GetTotalShippingCost_ReturnsNull_WhenRegionIsExcluded()
    {
        // Arrange
        var option = CreateShippingOption(fixedCost: 5.99m);
        option.SetExcludedRegions(
        [
            CreateExcludedRegion("US", "CA")
        ]);

        // Act
        var result = _resolver.GetTotalShippingCost(option, "US", "CA");

        // Assert
        result.ShouldBeNull();
    }

    [Fact]
    public void GetTotalShippingCost_DoesNotExcludeDifferentRegion()
    {
        // Arrange
        var option = CreateShippingOption(fixedCost: 5.99m);
        option.SetExcludedRegions(
        [
            CreateExcludedRegion("US", "CA")
        ]);

        // Act
        var result = _resolver.GetTotalShippingCost(option, "US", "NY");

        // Assert
        result.ShouldBe(5.99m);
    }

    [Fact]
    public void GetTotalShippingCost_FallsBackToFixedCost_WhenNoDestinationMatch()
    {
        // Arrange - this is the path exercised after our seed data fix
        var option = CreateShippingOption(fixedCost: 5.99m);
        // No ShippingCosts at all — relies entirely on FixedCost

        // Act
        var result = _resolver.GetTotalShippingCost(option, "GB", null);

        // Assert
        result.ShouldBe(5.99m);
    }

    [Fact]
    public void GetTotalShippingCost_FlatRateDefaultsToZero_WhenFixedCostIsNull()
    {
        // Arrange
        var option = CreateShippingOption(fixedCost: null);

        // Act
        var result = _resolver.GetTotalShippingCost(option, "GB", null);

        // Assert
        result.ShouldBe(0m);
    }

    [Fact]
    public void GetTotalShippingCost_ReturnsNull_WhenNonFlatRateHasNoBaseCostResolvable()
    {
        // Arrange
        var option = CreateShippingOption(fixedCost: null, providerKey: "ups");

        // Act
        var result = _resolver.GetTotalShippingCost(option, "GB", null);

        // Assert
        result.ShouldBeNull();
    }

    #endregion

    #region ResolvePriceTierCost - Currency-Aware Percentage Rounding (BUG-10)

    [Fact]
    public void ResolvePriceTierCost_PercentageOfSubtotal_ZeroDecimalCurrencyJpy_RoundsToZeroDecimals()
    {
        // Arrange - JPY has 0 decimal places: 7.5% of ¥12,345 = 925.875 -> ¥926 (not 925.88)
        var jpySettings = Options.Create(new MerchelloSettings { StoreCurrencyCode = "JPY" });
        var resolver = new ShippingCostResolver(
            currencyService: new CurrencyService(jpySettings),
            settings: jpySettings);

        List<ShippingPriceTier> tiers =
        [
            new()
            {
                CountryCode = "JP",
                MinOrderTotal = 0m,
                MaxOrderTotal = null,
                Rate = 7.5m,
                RateMode = ShippingPriceTierRateMode.PercentageOfSubtotal
            }
        ];

        // Act
        var result = resolver.ResolvePriceTierCost(tiers, orderSubTotal: 12345m, orderTax: 0m, countryCode: "JP", regionCode: null);

        // Assert
        result.ShouldBe(926m);
    }

    [Fact]
    public void ResolvePriceTierCost_PercentageOfSubtotal_ThreeDecimalCurrencyKwd_RoundsToThreeDecimals()
    {
        // Arrange - KWD has 3 decimal places: 7.5% of 123.450 = 9.25875 -> 9.259 (not 9.26)
        var kwdSettings = Options.Create(new MerchelloSettings { StoreCurrencyCode = "KWD" });
        var resolver = new ShippingCostResolver(
            currencyService: new CurrencyService(kwdSettings),
            settings: kwdSettings);

        List<ShippingPriceTier> tiers =
        [
            new()
            {
                CountryCode = "KW",
                MinOrderTotal = 0m,
                MaxOrderTotal = null,
                Rate = 7.5m,
                RateMode = ShippingPriceTierRateMode.PercentageOfSubtotal
            }
        ];

        // Act
        var result = resolver.ResolvePriceTierCost(tiers, orderSubTotal: 123.45m, orderTax: 0m, countryCode: "KW", regionCode: null);

        // Assert
        result.ShouldBe(9.259m);
    }

    [Fact]
    public void ResolvePriceTierCost_PercentageOfSubtotal_UsesActiveStoreRuntimeCurrencyFromHttpContext()
    {
        // Arrange - appsettings defaults to USD, but backoffice store runtime settings specify JPY
        var usdSettings = Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" });
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.TryGetCachedRuntimeSettings())
            .Returns(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { StoreCurrencyCode = "JPY" }
            });

        var serviceProviderMock = new Mock<IServiceProvider>();
        serviceProviderMock
            .Setup(sp => sp.GetService(typeof(IMerchelloStoreSettingsService)))
            .Returns(storeSettingsMock.Object);

        var httpContext = new DefaultHttpContext { RequestServices = serviceProviderMock.Object };
        var httpContextAccessorMock = new Mock<IHttpContextAccessor>();
        httpContextAccessorMock.Setup(a => a.HttpContext).Returns(httpContext);

        var resolver = new ShippingCostResolver(
            currencyService: new CurrencyService(usdSettings),
            settings: usdSettings,
            httpContextAccessor: httpContextAccessorMock.Object);

        List<ShippingPriceTier> tiers =
        [
            new()
            {
                CountryCode = "*",
                MinOrderTotal = 0m,
                MaxOrderTotal = null,
                Rate = 7.5m,
                RateMode = ShippingPriceTierRateMode.PercentageOfSubtotal
            }
        ];

        // Act
        var result = resolver.ResolvePriceTierCost(tiers, orderSubTotal: 12345m, orderTax: 0m, countryCode: "JP", regionCode: null);

        // Assert
        result.ShouldBe(926m);
    }

    #endregion

    #region Helpers

    private static ShippingCost CreateCost(string countryCode, decimal cost, string? stateCode = null) => new()
    {
        CountryCode = countryCode,
        RegionCode = stateCode,
        Cost = cost
    };

    private static ShippingWeightTier CreateTier(
        string countryCode, string? stateCode,
        decimal minKg, decimal? maxKg, decimal surcharge) => new()
    {
        CountryCode = countryCode,
        RegionCode = stateCode,
        MinWeightKg = minKg,
        MaxWeightKg = maxKg,
        Surcharge = surcharge
    };

    private static ShippingOption CreateShippingOption(decimal? fixedCost, string providerKey = "flat-rate") => new()
    {
        Name = "Test Option",
        FixedCost = fixedCost,
        ProviderKey = providerKey
    };

    private static ShippingOptionExcludedRegion CreateExcludedRegion(string countryCode, string? regionCode = null) => new()
    {
        CountryCode = countryCode,
        RegionCode = regionCode
    };

    #endregion
}
