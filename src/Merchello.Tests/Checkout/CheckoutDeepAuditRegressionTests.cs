using System.Globalization;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Checkout.Strategies;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Warehouses.Factories;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Extensions;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Web.Common.Security;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Deep-audit regression tests covering Waves 1-3 backend fixes across multi-currency,
/// tax/gross pricing, shipping, delivery dates, discounts, payments, auth, validation, and CSS security.
/// </summary>
[Collection("Integration Tests")]
public class CheckoutDeepAuditRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkoutService;
    private readonly ICurrencyService _currencyService;

    public CheckoutDeepAuditRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();

        _checkoutService = fixture.GetService<ICheckoutService>();
        _currencyService = fixture.GetService<ICurrencyService>();
    }

    #region Wave 1 — Currency, Tax, Gift Cards & Payment Fees

    [Fact]
    public async Task C2_GiftCardPurchaseLineItem_IsAlwaysNonTaxable_InCalculateBasketAsync()
    {
        var basket = _checkoutService.CreateBasket("USD");
        var giftCardLine = LineItemFactory.CreateCustomLineItem(
            orderId: Guid.Empty,
            name: "$100 E-Gift Card",
            sku: "GC-100",
            amount: 100m,
            cost: 0m,
            quantity: 1,
            isTaxable: true,
            taxRate: 20m);
        giftCardLine.LineItemType = LineItemType.GiftCard;
        basket.LineItems.Add(giftCardLine);

        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "GB"
        });

        basket.SubTotal.ShouldBe(100m);
        basket.Tax.ShouldBe(0m);
        basket.Total.ShouldBe(100m);
    }

    [Theory]
    [InlineData("USD", "12.34", 1234)]
    [InlineData("JPY", "1500", 1500)]
    [InlineData("KRW", "25000", 25000)]
    [InlineData("KWD", "12.345", 12345)]
    [InlineData("BHD", "1.250", 1250)]
    public void C6_CurrencyService_ToMinorUnits_HandlesZeroAndThreeDecimalCurrencies(
        string currencyCode,
        string majorAmountText,
        long expectedMinor)
    {
        var majorAmount = decimal.Parse(majorAmountText, CultureInfo.InvariantCulture);
        _currencyService.ToMinorUnits(majorAmount, currencyCode).ShouldBe(expectedMinor);
    }

    [Fact]
    public void H6_HasMatchingPresentmentOverride_ValidatesCurrencyMatch()
    {
        var lineItem = LineItemFactory.CreateCustomLineItem(
            orderId: Guid.Empty,
            name: "Fixed-Price Jacket",
            sku: "JKT-01",
            amount: 100m,
            cost: 40m,
            quantity: 1,
            isTaxable: true,
            taxRate: 0m);
        lineItem.PresentmentUnitPriceOverride = 89.99m;
        lineItem.ExtendedData[Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = "EUR";

        lineItem.HasMatchingPresentmentOverride("EUR").ShouldBeTrue();
        lineItem.HasMatchingPresentmentOverride("eur").ShouldBeTrue();
        lineItem.HasMatchingPresentmentOverride("GBP").ShouldBeFalse();
        lineItem.HasMatchingPresentmentOverride(null).ShouldBeTrue();
    }

    [Fact]
    public async Task H13_PaymentFeeAndPaymentFeeDiscount_ReconcileNetTotalInCalculateBasketAsync()
    {
        var basket = _checkoutService.CreateBasket("USD");
        basket.LineItems.Add(LineItemFactory.CreateCustomLineItem(
            orderId: Guid.Empty,
            name: "Desk Lamp",
            sku: "LAMP-1",
            amount: 100m,
            cost: 50m,
            quantity: 1,
            isTaxable: false,
            taxRate: 0m));

        var feeLine = LineItemFactory.CreateCustomLineItem(
            orderId: Guid.Empty,
            name: "Card Surcharge",
            sku: "PAYMENT-FEE",
            amount: 5m,
            cost: 0m,
            quantity: 1,
            isTaxable: false,
            taxRate: 0m);
        feeLine.LineItemType = LineItemType.PaymentFee;
        basket.LineItems.Add(feeLine);

        var feeDiscount = LineItemFactory.CreateCustomLineItem(
            orderId: Guid.Empty,
            name: "Waived Fee Promo",
            sku: "DISC-FEE",
            amount: -5m,
            cost: 0m,
            quantity: 1,
            isTaxable: false,
            taxRate: 0m);
        feeDiscount.LineItemType = LineItemType.Discount;
        feeDiscount.ExtendedData["DiscountRewardType"] = nameof(DiscountRewardType.PaymentFee);
        basket.LineItems.Add(feeDiscount);

        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = "US"
        });

        // Net payment fee should be offset by payment fee discount rather than double-subtracting from product subtotal
        basket.SubTotal.ShouldBe(100m);
        basket.Total.ShouldBe(100m);
    }

    [Fact]
    public void H14_TaxExemptCustomer_StripsEmbeddedHomeVat_UnderGrossPricing()
    {
        var lineItemService = _fixture.GetService<ILineItemService>();
        var productLine = LineItemFactory.CreateCustomLineItem(
            orderId: Guid.Empty,
            name: "Gross Priced Shirt",
            sku: "SHIRT-GROSS",
            amount: 120m,
            cost: 50m,
            quantity: 1,
            isTaxable: true,
            taxRate: 20m);
        productLine.LineItemType = LineItemType.Product;

        var calc = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [productLine],
            ShippingAmount = 0m,
            CurrencyCode = "GBP",
            IsShippingTaxable = false,
            PricesIncludeTax = true,
            IsTaxExempt = true,
            HomeTaxRate = 20m
        });

        // 120 GBP gross at 20% VAT -> 100 GBP net, 0 tax for TaxExempt customer
        calc.Tax.ShouldBe(0m);
        calc.Total.ShouldBe(100m);
    }

    #endregion

    #region Wave 2 — Delivery Dates, Grouping, Eligibility, Discounts & Session-less Auth

    [Fact]
    public void H22_ShippingOptionInfo_ComputesUtcBoundsWithCutoff_AndValidatesDates()
    {
        var option = new ShippingOptionInfo
        {
            AllowsDeliveryDateSelection = true,
            IsNextDay = true,
            MinDeliveryDays = 1,
            MaxDeliveryDays = 5,
            NextDayCutOffTime = new TimeSpan(15, 0, 0),
            AllowedDaysOfWeek = "1,2,3,4,5" // Mon-Fri
        };

        // Wednesday 2026-12-09 at 14:00 UTC (before 15:00 cutoff) -> earliest is Thursday 2026-12-10
        var beforeCutoff = new DateTime(2026, 12, 9, 14, 0, 0, DateTimeKind.Utc);
        var (minBefore, maxBefore) = ShippingOptionInfo.ComputeDeliveryDateBoundsUtc(option, beforeCutoff);
        minBefore.ShouldBe(new DateTime(2026, 12, 10));
        maxBefore.ShouldBe(new DateTime(2026, 12, 14));

        // Wednesday 2026-12-09 at 16:00 UTC (after 15:00 cutoff) -> shifts +1 day to Friday 2026-12-11
        var afterCutoff = new DateTime(2026, 12, 9, 16, 0, 0, DateTimeKind.Utc);
        var (minAfter, _) = ShippingOptionInfo.ComputeDeliveryDateBoundsUtc(option, afterCutoff);
        minAfter.ShouldBe(new DateTime(2026, 12, 11));

        // Requesting Thursday after cutoff is rejected
        ShippingOptionInfo.ValidateDeliveryDate(option, new DateTime(2026, 12, 10), afterCutoff)
            .ShouldNotBeNull();

        // Requesting Saturday (day 6, not in AllowedDaysOfWeek) is rejected
        var saturdayError = ShippingOptionInfo.ValidateDeliveryDate(option, new DateTime(2026, 12, 12), beforeCutoff);
        saturdayError.ShouldNotBeNull();
        saturdayError.ShouldContain("day of the week");

        // Requesting Friday is valid
        ShippingOptionInfo.ValidateDeliveryDate(option, new DateTime(2026, 12, 11), afterCutoff)
            .ShouldBeNull();
    }

    [Fact]
    public async Task H23_DefaultOrderGroupingStrategy_SeparatesExternalCarrierEligibility_AndClearsStaleSelection()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Hub", "GB");
        dataBuilder.AddServiceRegion(warehouse, "GB");
        var flatOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        flatOption.IsEnabled = true;

        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);
        var rootExt = dataBuilder.CreateProductRoot("External OK", taxGroup);
        rootExt.AllowExternalCarrierShipping = true;
        dataBuilder.AddWarehouseToProductRoot(rootExt, warehouse);
        var prodExt = dataBuilder.CreateProduct("EXT-1", rootExt, price: 50m);
        dataBuilder.CreateProductWarehouse(prodExt, warehouse, stock: 10, trackStock: false);

        var rootNoExt = dataBuilder.CreateProductRoot("Flat Only", taxGroup);
        rootNoExt.AllowExternalCarrierShipping = false;
        dataBuilder.AddWarehouseToProductRoot(rootNoExt, warehouse);
        var prodNoExt = dataBuilder.CreateProduct("NOEXT-1", rootNoExt, price: 30m);
        dataBuilder.CreateProductWarehouse(prodNoExt, warehouse, stock: 10, trackStock: false);

        var li1 = LineItemFactory.CreateCustomLineItem(Guid.Empty, "EXT-1", "EXT-1", 50m, 20m, 1, false, 0m);
        li1.LineItemType = LineItemType.Product;
        li1.ProductId = prodExt.Id;

        var li2 = LineItemFactory.CreateCustomLineItem(Guid.Empty, "NOEXT-1", "NOEXT-1", 30m, 10m, 1, false, 0m);
        li2.LineItemType = LineItemType.Product;
        li2.ProductId = prodNoExt.Id;

        var costResolver = new Mock<IShippingCostResolver>();
        costResolver.Setup(x => x.GetTotalShippingCost(
                It.IsAny<ShippingOption>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<decimal?>(), It.IsAny<string?>()))
            .Returns(5m);
        var eligibility = new ShippingOptionEligibilityService(costResolver.Object);
        var providerManager = new Mock<IShippingProviderManager>();
        providerManager.Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredShippingProvider>());

        var warehouseServiceMock = new Mock<IWarehouseService>();
        warehouseServiceMock
            .Setup(x => x.SelectWarehouseForProduct(
                It.IsAny<SelectWarehouseForProductParameters>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WarehouseSelectionResult { Warehouse = warehouse });

        var strategy = new DefaultOrderGroupingStrategy(
            warehouseServiceMock.Object,
            eligibility,
            costResolver.Object,
            new Mock<IShippingQuoteService>().Object,
            providerManager.Object,
            new Mock<IWarehouseProviderConfigService>().Object,
            Options.Create(new MerchelloSettings()),
            NullLogger<DefaultOrderGroupingStrategy>.Instance);

        var basket = _checkoutService.CreateBasket("GBP");
        basket.LineItems = [li1, li2];

        var address = new Address { CountryCode = "GB", PostalCode = "EC1A 1BB" };
        var context = new OrderGroupingContext
        {
            Basket = basket,
            BillingAddress = address,
            ShippingAddress = address,
            Products = new Dictionary<Guid, Product> { [prodExt.Id] = prodExt, [prodNoExt.Id] = prodNoExt },
            Warehouses = new Dictionary<Guid, Warehouse> { [warehouse.Id] = warehouse },
            SelectedShippingOptions = new Dictionary<Guid, string>
            {
                // Stale dynamic selection key that is not present in available options
                [warehouse.Id] = "dyn:fedex:STALE_SERVICE"
            }
        };

        var result = await strategy.GroupItemsAsync(context);
        result.Success.ShouldBeTrue();
        result.Groups.Count.ShouldBe(2);
        result.Groups.Select(g => g.GroupId).Distinct().Count().ShouldBe(2);
        result.Groups.ShouldAllBe(g => g.SelectedShippingOptionId != "dyn:fedex:STALE_SERVICE");
    }

    [Fact]
    public void H24_ShippingOptionEligibility_BlocksPostcodeRule_EvenWhenPriceTiersMatchDestination()
    {
        var warehouse = new WarehouseFactory().Create("UK Hub", new Address());
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "GB", IsExcluded = false }]);

        var option = new ShippingOptionFactory().Create("Tiered Courier", warehouse.Id, fixedCost: null, daysFrom: 2, daysTo: 3);
        option.Warehouse = warehouse;
        option.IsEnabled = true;
        option.SetPriceTiers(
        [
            new ShippingPriceTier
            {
                CountryCode = "GB",
                MinOrderTotal = 0m,
                MaxOrderTotal = null,
                Rate = 4.99m
            }
        ]);
        option.SetPostcodeRules(
        [
            new ShippingPostcodeRule
            {
                CountryCode = "GB",
                Pattern = "IV",
                MatchType = PostcodeMatchType.Prefix,
                Action = PostcodeRuleAction.Block
            }
        ]);

        var costResolver = new Mock<IShippingCostResolver>();
        costResolver.Setup(x => x.GetTotalShippingCost(
                It.IsAny<ShippingOption>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<decimal?>(), It.IsAny<string?>()))
            .Returns((decimal?)null);

        var eligibility = new ShippingOptionEligibilityService(costResolver.Object, new PostcodeMatcher());

        var blocked = eligibility.GetEligibleOptions([option], "GB", postalCode: "IV1 1AA");
        blocked.ShouldBeEmpty();

        var allowed = eligibility.GetEligibleOptions([option], "GB", postalCode: "SW1A 1AA");
        allowed.Count.ShouldBe(1);
    }

    [Fact]
    public async Task H26_DiscountEngine_ApplyAfterTax_DoesNotStripTax_ForTaxExemptCustomer()
    {
        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "$10 Off After Tax",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.FixedAmount,
            Value = 10m,
            ApplyAfterTax = true,
            Status = DiscountStatus.Active
        };

        var engine = new DiscountEngine(
            new Mock<IDiscountService>().Object,
            new Mock<ICustomerSegmentService>().Object,
            new Mock<IBuyXGetYCalculator>().Object,
            _currencyService,
            NullLogger<DiscountEngine>.Instance);

        var baseItems = new List<DiscountContextLineItem>
        {
            new()
            {
                LineItemId = Guid.NewGuid(),
                ProductId = Guid.NewGuid(),
                Quantity = 1,
                UnitPrice = 100m,
                LineTotal = 100m,
                IsTaxable = true,
                TaxRate = 25m
            }
        };

        // Taxable customer: $10 after-tax discount -> $10 / 1.25 = $8 net discount
        var taxableResult = await engine.CalculateAsync(discount, new DiscountContext
        {
            SubTotal = 100m,
            CurrencyCode = "USD",
            LineItems = baseItems,
            PricesIncludeTax = false,
            IsTaxExempt = false
        });
        taxableResult.Success.ShouldBeTrue();
        taxableResult.TotalDiscountAmount.ShouldBe(8m);

        // Tax-exempt customer: no tax is charged, so full $10 discount applies without / 1.25 reduction
        var exemptResult = await engine.CalculateAsync(discount, new DiscountContext
        {
            SubTotal = 100m,
            CurrencyCode = "USD",
            LineItems = baseItems,
            PricesIncludeTax = false,
            IsTaxExempt = true
        });
        exemptResult.Success.ShouldBeTrue();
        exemptResult.TotalDiscountAmount.ShouldBe(10m);
    }

    [Fact]
    public async Task L9_CheckoutMemberService_WithoutSessionFeature_DoesNotThrowOnFailedSignIn()
    {
        var memberManager = new Mock<IMemberManager>();
        memberManager.Setup(m => m.FindByEmailAsync(It.IsAny<string>()))
            .ReturnsAsync((MemberIdentityUser?)null);

        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        // Plain DefaultHttpContext has no ISessionFeature registered
        httpContextAccessor.Setup(a => a.HttpContext).Returns(new DefaultHttpContext());

        var service = new CheckoutMemberService(
            memberManager.Object,
            new Mock<IMemberSignInManager>().Object,
            new Mock<IMemberGroupService>().Object,
            new Mock<ICustomerService>().Object,
            new CustomerFactory(),
            new Mock<IMerchelloNotificationPublisher>().Object,
            Options.Create(new MerchelloSettings()),
            Options.Create(new IdentityOptions()),
            httpContextAccessor.Object,
            NullLogger<CheckoutMemberService>.Instance);

        var result = await service.SignInAsync("missing@example.com", "WrongPass123!");
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("Invalid email or password");
    }

    #endregion

    #region Wave 3 — Validation Parity, Async Store Settings & CSS Security

    [Fact]
    public async Task H28_M32_CheckoutValidator_ValidateAddressRequestAsync_EnforcesOptionalPostcodes_Regions_AndPhoneRegex()
    {
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Checkout = new CheckoutSettings { BillingPhoneRequired = false }
            });

        var localityMock = new Mock<ILocalityCatalog>();
        localityMock.Setup(l => l.GetRegionsAsync("US", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SubdivisionInfo("US", "TX", "Texas")]);
        localityMock.Setup(l => l.GetRegionsAsync("HK", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SubdivisionInfo>());

        var validator = new CheckoutValidator(
            Options.Create(new CheckoutSettings { BillingPhoneRequired = false }),
            storeSettingsMock.Object,
            localityMock.Object);

        // 1. Hong Kong without postal code is valid
        var hkErrors = await validator.ValidateAddressRequestAsync(new SaveAddressesRequestDto
        {
            Email = "hk@example.com",
            ShippingSameAsBilling = true,
            BillingAddress = new AddressDto
            {
                Name = "Mei Ling",
                AddressOne = "88 Queensway",
                TownCity = "Central",
                CountryCode = "HK",
                PostalCode = ""
            }
        });
        hkErrors.ShouldBeEmpty();

        // 2. US without region or postal code fails both checks, and invalid phone fails regex
        var usErrors = await validator.ValidateAddressRequestAsync(new SaveAddressesRequestDto
        {
            Email = "us@example.com",
            ShippingSameAsBilling = true,
            BillingAddress = new AddressDto
            {
                Name = "Alex Buyer",
                AddressOne = "123 Main St",
                TownCity = "Austin",
                CountryCode = "US",
                PostalCode = "",
                Phone = "not-a-phone"
            }
        });
        usErrors.ShouldContainKey("billing.postalCode");
        usErrors.ShouldContainKey("billing.regionCode");
        usErrors.ShouldContainKey("billing.phone");
    }

    [Fact]
    public void H32_CheckoutCssHelper_BlocksInjection_MapsNamedColors_AndSanitizesUpsellStyles()
    {
        // Background URL injection attempts are rejected
        CheckoutCssHelper.SanitizeBackgroundUrl("https://cdn.example.com/bg.jpg; background:red").ShouldBeNull();
        CheckoutCssHelper.SanitizeBackgroundUrl("/media/bg.jpg\\29 ; body{display:none}").ShouldBeNull();
        CheckoutCssHelper.SanitizeBackgroundUrl("/media/bg.jpg\n}").ShouldBeNull();
        CheckoutCssHelper.SanitizeBackgroundUrl("javascript:alert(1)").ShouldBeNull();
        CheckoutCssHelper.SanitizeBackgroundUrl("//evil.example.com/x.png").ShouldBeNull();
        CheckoutCssHelper.SanitizeBackgroundUrl("https://cdn.example.com/header.png")
            .ShouldBe("https://cdn.example.com/header.png");
        CheckoutCssHelper.SanitizeBackgroundUrl("/media/header.png")
            .ShouldBe("/media/header.png");

        // Named CSS colors resolve cleanly to RGB triplets
        CheckoutCssHelper.ToRgbTriplet("white", "0 0 0").ShouldBe("255 255 255");
        CheckoutCssHelper.ToRgbTriplet("navy", "0 0 0").ShouldBe("0 0 128");
        CheckoutCssHelper.ToRgbTriplet("#0f0", "0 0 0").ShouldBe("0 255 0");

        // Upsell style builder strips malicious values and preserves safe ones
        var style = CheckoutCssHelper.BuildSanitizedUpsellStyle(new UpsellElementStyle
        {
            TextColor = "#111827",
            BackgroundColor = "red; background-image: url(evil)",
            BorderColor = "navy",
            BorderStyle = "solid; expression(alert(1))",
            BorderWidth = 2,
            BorderRadius = 8
        });
        style.ShouldContain("color: #111827");
        style.ShouldContain("border-color: navy");
        style.ShouldContain("border-width: 2px");
        style.ShouldContain("border-radius: 8px");
        style.ShouldNotContain("evil");
        style.ShouldNotContain("expression");
    }

    #endregion
}
