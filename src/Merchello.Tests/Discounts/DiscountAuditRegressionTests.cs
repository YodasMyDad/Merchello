using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Calculators;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Discounts;

/// <summary>
/// Regression tests verifying all critical and high findings from the Discounts deep audit.
/// </summary>
[Collection("Integration Tests")]
public class DiscountAuditRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IDiscountService _discountService;
    private readonly IDiscountEngine _discountEngine;
    private readonly ILineItemService _lineItemService;
    private readonly ICheckoutDiscountService _checkoutDiscountService;
    private readonly IProductService _productService;
    private readonly ICurrencyService _currencyService;
    private readonly LineItemFactory _lineItemFactory;

    public DiscountAuditRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _discountService = fixture.GetService<IDiscountService>();
        _discountEngine = fixture.GetService<IDiscountEngine>();
        _lineItemService = fixture.GetService<ILineItemService>();
        _checkoutDiscountService = fixture.GetService<ICheckoutDiscountService>();
        _productService = fixture.GetService<IProductService>();
        _currencyService = fixture.GetService<ICurrencyService>();
        _lineItemFactory = new LineItemFactory(_currencyService);
    }

    [Fact]
    public void StackedLinkedDiscounts_CapPerLineAndNeverSpillOntoOtherLines()
    {
        // Two £70 linked discounts on a £100 line item must cap at £100 total —
        // they must NEVER spill £40 onto an unrelated £50 item.
        var lineA = LineItemFactory.CreateCustomLineItem(Guid.Empty, "Shirt", "SHIRT-1", 100m, 0m, 1, true, 20m);
        var lineB = LineItemFactory.CreateCustomLineItem(Guid.Empty, "Socks", "SOCKS-1", 50m, 0m, 1, true, 20m);

        var disc1 = _lineItemFactory.CreateDiscountLineItem("Promo 1", "DISC-1", 70m, lineA.Sku);
        disc1.ExtendedData[Constants.ExtendedDataKeys.DiscountValueType] = DiscountValueType.FixedAmount.ToString();
        disc1.ExtendedData[Constants.ExtendedDataKeys.DiscountValue] = 70m;
        disc1.ExtendedData[Constants.ExtendedDataKeys.ParentLineItemId] = lineA.Id.ToString();

        var disc2 = _lineItemFactory.CreateDiscountLineItem("Promo 2", "DISC-2", 70m, lineA.Sku);
        disc2.ExtendedData[Constants.ExtendedDataKeys.DiscountValueType] = DiscountValueType.FixedAmount.ToString();
        disc2.ExtendedData[Constants.ExtendedDataKeys.DiscountValue] = 70m;
        disc2.ExtendedData[Constants.ExtendedDataKeys.ParentLineItemId] = lineA.Id.ToString();

        var totals = _lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [lineA, lineB, disc1, disc2],
            ShippingAmount = 0m,
            CurrencyCode = "GBP",
            IsShippingTaxable = false
        });

        totals.SubTotal.ShouldBe(150m);
        totals.Discount.ShouldBe(100m); // Capped at lineA's £100 — zero spillover onto lineB!
        totals.AdjustedSubTotal.ShouldBe(50m);
        totals.Tax.ShouldBe(10m); // 20% VAT on remaining £50 (lineB only)
        totals.Total.ShouldBe(60m);
    }

    [Fact]
    public void DuplicateSkuLines_LinkedByParentLineItemId_DiscountAppliesOnlyToTargetedLine()
    {
        // Two basket lines sharing the exact same variant SKU (e.g. different add-ons)
        var line1 = LineItemFactory.CreateCustomLineItem(Guid.Empty, "Mug (Plain)", "MUG-01", 20m, 0m, 1, true, 20m);
        var line2 = LineItemFactory.CreateCustomLineItem(Guid.Empty, "Mug (Engraved)", "MUG-01", 20m, 0m, 1, true, 20m);

        var discountLine = _lineItemFactory.CreateDiscountLineItem("10% off Mug 1", "DISC-MUG", 2m, "MUG-01");
        discountLine.ExtendedData[Constants.ExtendedDataKeys.DiscountValueType] = DiscountValueType.Percentage.ToString();
        discountLine.ExtendedData[Constants.ExtendedDataKeys.DiscountValue] = 10m;
        discountLine.ExtendedData[Constants.ExtendedDataKeys.ParentLineItemId] = line1.Id.ToString();

        var totals = _lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [line1, line2, discountLine],
            ShippingAmount = 0m,
            CurrencyCode = "GBP",
            IsShippingTaxable = false
        });

        totals.SubTotal.ShouldBe(40m);
        totals.Discount.ShouldBe(2m); // 10% of line1 (£20) ONLY, NOT £4 across both MUG-01 lines
        totals.AdjustedSubTotal.ShouldBe(38m);
    }

    [Fact]
    public void BuyXGetY_ExcludesAddonLinesFromBuyAndGetPools_AndHonorsTargetExclusions()
    {
        var calculator = new BuyXGetYCalculator(_currencyService);
        var shirtId = Guid.NewGuid();
        var excludedProductId = Guid.NewGuid();
        var addonLineId = Guid.NewGuid();

        var context = new DiscountContext
        {
            CurrencyCode = "GBP",
            SubTotal = 55m,
            LineItems =
            [
                // £5 gift-wrap add-on should NOT qualify as "Buy 1" to make the £50 shirt free
                new DiscountContextLineItem
                {
                    LineItemId = addonLineId,
                    ProductId = Guid.NewGuid(),
                    ProductRootId = Guid.NewGuid(),
                    Sku = "WRAP-ADDON",
                    Quantity = 1,
                    UnitPrice = 5m,
                    LineTotal = 5m,
                    IsAddon = true
                },
                new DiscountContextLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    ProductId = shirtId,
                    ProductRootId = shirtId,
                    Sku = "SHIRT-50",
                    Quantity = 1,
                    UnitPrice = 50m,
                    LineTotal = 50m,
                    IsAddon = false
                }
            ]
        };

        var bogo = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Buy 1 Get 1 Free",
            Category = DiscountCategory.BuyXGetY,
            ValueType = DiscountValueType.Free,
            Status = DiscountStatus.Active,
            StartsAt = DateTime.UtcNow.AddDays(-1)
        };
        bogo.SetBuyXGetYConfig(new DiscountBuyXGetYConfig
        {
            BuyTriggerType = BuyXTriggerType.MinimumQuantity,
            BuyTriggerValue = 1,
            BuyTargetType = DiscountTargetType.AllProducts,
            GetQuantity = 1,
            GetTargetType = DiscountTargetType.AllProducts,
            GetValueType = DiscountValueType.Free,
            SelectionMethod = BuyXGetYSelectionMethod.MostExpensive
        });

        var addonExploitResult = calculator.Calculate(bogo, context);
        addonExploitResult.TotalDiscountAmount.ShouldBe(0m);

        // Now verify TargetRules exclusion blocks an excluded product from receiving BOGO
        bogo.SetTargetRules(
        [
            new DiscountTargetRule
            {
                TargetType = DiscountTargetType.SpecificProducts,
                TargetIds = JsonSerializer.Serialize(new[] { excludedProductId }),
                IsExclusion = true
            }
        ]);

        var exclusionContext = new DiscountContext
        {
            CurrencyCode = "GBP",
            SubTotal = 100m,
            LineItems =
            [
                new DiscountContextLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    ProductId = excludedProductId,
                    ProductRootId = excludedProductId,
                    Sku = "EXCL-1",
                    Quantity = 2,
                    UnitPrice = 50m,
                    LineTotal = 100m
                }
            ]
        };

        var exclusionResult = calculator.Calculate(bogo, exclusionContext);
        exclusionResult.TotalDiscountAmount.ShouldBe(0m);
    }

    [Fact]
    public async Task FreeShipping_ExcludedCountries_FailsClosedWhenShippingCountryIsEmpty()
    {
        var create = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "Domestic Free Shipping",
            Category = DiscountCategory.FreeShipping,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Free,
            Value = 0m,
            StartsAt = DateTime.UtcNow.AddDays(-1),
            FreeShippingConfig = new CreateFreeShippingParameters
            {
                CountryScope = FreeShippingCountryScope.ExcludedCountries,
                CountryCodes = ["RU"]
            }
        });
        create.Success.ShouldBeTrue();

        var contextWithoutCountry = new DiscountContext
        {
            CurrencyCode = "GBP",
            SubTotal = 100m,
            ShippingTotal = 10m,
            ShippingAddress = new Address { CountryCode = "" },
            LineItems =
            [
                new DiscountContextLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    ProductId = Guid.NewGuid(),
                    ProductRootId = Guid.NewGuid(),
                    Sku = "SKU-1",
                    Quantity = 1,
                    UnitPrice = 100m,
                    LineTotal = 100m
                }
            ]
        };

        var calcEmpty = await _discountEngine.CalculateAsync(create.ResultObject!, contextWithoutCountry);
        calcEmpty.ShippingDiscountAmount.ShouldBe(0m);
        calcEmpty.TotalDiscountAmount.ShouldBe(0m);

        var contextExcluded = new DiscountContext
        {
            CurrencyCode = "GBP",
            SubTotal = 100m,
            ShippingTotal = 10m,
            ShippingAddress = new Address { CountryCode = "RU" },
            LineItems = contextWithoutCountry.LineItems
        };
        var calcExcluded = await _discountEngine.CalculateAsync(create.ResultObject!, contextExcluded);
        calcExcluded.ShippingDiscountAmount.ShouldBe(0m);

        var contextAllowed = new DiscountContext
        {
            CurrencyCode = "GBP",
            SubTotal = 100m,
            ShippingTotal = 10m,
            ShippingAddress = new Address { CountryCode = "GB" },
            LineItems = contextWithoutCountry.LineItems
        };
        var calcAllowed = await _discountEngine.CalculateAsync(create.ResultObject!, contextAllowed);
        calcAllowed.ShippingDiscountAmount.ShouldBe(10m);
    }

    [Fact]
    public async Task RefreshPromotionalDiscounts_CombinableAfterTaxOrderAfterProduct_DoesNotDoubleDiscount()
    {
        // Product £100 net + 20% VAT = £120 gross.
        // Discount 1 (Priority 100): 50% off product (pre-tax) -> £50 off net -> £50 net remaining (£60 gross).
        // Discount 2 (Priority 200): 10% off order (ApplyAfterTax = true) -> 10% of remaining £60 gross = £6 gross (£5 net), NOT £12 gross!
        var d1 = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "50% Off Products",
            Category = DiscountCategory.AmountOffProducts,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Percentage,
            Value = 50m,
            Priority = 100,
            CanCombineWithProductDiscounts = true,
            CanCombineWithOrderDiscounts = true,
            CanCombineWithShippingDiscounts = true,
            StartsAt = DateTime.UtcNow.AddDays(-1)
        });
        d1.Success.ShouldBeTrue();

        var d2 = await _discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = "10% Off Order After Tax",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            ValueType = DiscountValueType.Percentage,
            Value = 10m,
            Priority = 200,
            ApplyAfterTax = true,
            CanCombineWithProductDiscounts = true,
            CanCombineWithOrderDiscounts = true,
            CanCombineWithShippingDiscounts = true,
            StartsAt = DateTime.UtcNow.AddDays(-1)
        });
        d2.Success.ShouldBeTrue();

        var db = _fixture.CreateDataBuilder();
        var taxGroup = db.CreateTaxGroup("Standard VAT", 20m);
        var root = db.CreateProductRoot("Jacket", taxGroup: taxGroup);
        var jacket = db.CreateProduct("Jacket - M", root, price: 100m);
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var jacketLine = _lineItemFactory.CreateFromProduct(jacket, 1);
        jacketLine.TaxGroupId = null; // Keep explicit 20% VAT rate under ServiceTestFixture's mock scope
        jacketLine.IsTaxable = true;
        jacketLine.TaxRate = 20m;

        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "GBP",
            CurrencySymbol = "£",
            SubTotal = 100m,
            LineItems = [jacketLine]
        };

        var refreshed = await _checkoutDiscountService.RefreshAutomaticDiscountsAsync(basket, "GB");

        // Remaining after 50% product discount is £50 net (£60 gross).
        // 10% off order after tax = £6 gross => £5 net discount.
        // Total net discount = £50 + £5 = £55; adjusted subtotal = £45; tax = £9; total = £54.
        refreshed.Discount.ShouldBe(55m);
        refreshed.AdjustedSubTotal.ShouldBe(45m);
        refreshed.Tax.ShouldBe(9m);
        refreshed.Total.ShouldBe(54m);
    }

    [Fact]
    public async Task ProductService_GetProduct_IncludesCollectionsForCollectionDiscountTargeting()
    {
        var db = _fixture.CreateDataBuilder();
        var collection = db.CreateProductCollection("Summer Sale");
        var root = db.CreateProductRoot("Summer Hat");
        root.Collections.Add(collection);
        var product = db.CreateProduct("Summer Hat - M", root, price: 30m);
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var loaded = await _productService.GetProduct(new Core.Products.Services.Parameters.GetProductParameters
        {
            ProductId = product.Id,
            IncludeProductRoot = true,
            IncludeCollections = true,
            IncludeProductWarehouses = false
        });

        loaded.ShouldNotBeNull();
        loaded!.ProductRoot.ShouldNotBeNull();
        loaded.ProductRoot!.Collections.ShouldContain(c => c.Id == collection.Id);

        var batchLoaded = await _productService.GetVariantsByIds([product.Id]);
        batchLoaded.Count.ShouldBe(1);
        batchLoaded[0].ProductRoot.ShouldNotBeNull();
        batchLoaded[0].ProductRoot!.Collections.ShouldContain(c => c.Id == collection.Id);
    }
}
