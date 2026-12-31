using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout.Extensions;

/// <summary>
/// Tests for DisplayCurrencyExtensions, particularly the GROSS-level reconciliation
/// that ensures tax-inclusive values sum correctly when currency conversion is active.
/// </summary>
public class DisplayCurrencyExtensionsTests
{
    private readonly ICurrencyService _currencyService;

    public DisplayCurrencyExtensionsTests()
    {
        var settings = Options.Create(new MerchelloSettings
        {
            DefaultRounding = MidpointRounding.AwayFromZero,
            StoreCurrencyCode = "USD"
        });
        _currencyService = new CurrencyService(settings);
    }

    #region GROSS Reconciliation Tests

    [Fact]
    public void GetDisplayLineItemTotalWithAddons_LinksByParentLineItemId()
    {
        var parent = CreateLineItem(100m, 1, 20m, LineItemType.Product, "PARENT-001");
        var linkedAddon = CreateLineItem(15m, 1, 20m, LineItemType.Addon, "ADDON-LINKED", parent.Sku);
        linkedAddon.SetParentLineItemId(parent.Id);

        var unlinkedAddon = CreateLineItem(25m, 1, 20m, LineItemType.Addon, "ADDON-OTHER", parent.Sku);
        unlinkedAddon.SetParentLineItemId(Guid.NewGuid());

        var allLineItems = new List<LineItem> { parent, linkedAddon, unlinkedAddon };
        var displayContext = CreateDisplayContext(exchangeRate: 1m, displayPricesIncTax: false);

        var unitPriceWithAddons = parent.GetDisplayLineItemUnitPriceWithAddons(allLineItems, displayContext, _currencyService);
        var lineTotalWithAddons = parent.GetDisplayLineItemTotalWithAddons(allLineItems, displayContext, _currencyService);

        unitPriceWithAddons.ShouldBe(115m);
        lineTotalWithAddons.ShouldBe(115m);
    }

    [Fact]
    public void GetDisplayLineItemTotalWithAddons_UsesSkuFallbackWhenParentIdMissing()
    {
        var parent = CreateLineItem(80m, 1, 20m, LineItemType.Product, "PARENT-SKU");
        var skuFallbackAddon = CreateLineItem(12m, 1, 20m, LineItemType.Addon, "ADDON-SKU", parent.Sku);

        var parentIdWinsAddon = CreateLineItem(9m, 1, 20m, LineItemType.Addon, "ADDON-PARENT-ID", parent.Sku);
        parentIdWinsAddon.SetParentLineItemId(Guid.NewGuid());

        var allLineItems = new List<LineItem> { parent, skuFallbackAddon, parentIdWinsAddon };
        var displayContext = CreateDisplayContext(exchangeRate: 1m, displayPricesIncTax: false);

        var lineTotalWithAddons = parent.GetDisplayLineItemTotalWithAddons(allLineItems, displayContext, _currencyService);

        lineTotalWithAddons.ShouldBe(92m);
    }

    [Fact]
    public void GetDisplayLineItemTotalWithAddons_DisplayIncTaxAndExchangeRate_RoundsPerLineCorrectly()
    {
        var parent = CreateLineItem(48.35m, 2, 20m, LineItemType.Product, "PARENT-ROUND");
        var addon = CreateLineItem(9.99m, 2, 20m, LineItemType.Addon, "ADDON-ROUND", parent.Sku);
        addon.SetParentLineItemId(parent.Id);

        var allLineItems = new List<LineItem> { parent, addon };
        var displayContext = CreateDisplayContext(exchangeRate: 0.79m, displayPricesIncTax: true);

        // As on the order: each unit is 38.20 and 7.89 before tax
        var expectedParentUnit = _currencyService.Round(38.20m * 1.20m, "GBP");
        var expectedAddonUnit = _currencyService.Round(7.89m * 1.20m, "GBP");
        var expectedParentLine = _currencyService.Round(38.20m * 2m * 1.20m, "GBP");
        var expectedAddonLine = _currencyService.Round(7.89m * 2m * 1.20m, "GBP");

        var unitPriceWithAddons = parent.GetDisplayLineItemUnitPriceWithAddons(allLineItems, displayContext, _currencyService);
        var lineTotalWithAddons = parent.GetDisplayLineItemTotalWithAddons(allLineItems, displayContext, _currencyService);

        unitPriceWithAddons.ShouldBe(expectedParentUnit + expectedAddonUnit);
        lineTotalWithAddons.ShouldBe(expectedParentLine + expectedAddonLine);
    }

    [Fact]
    public void GetDisplayAmounts_WithCurrencyAndTaxInclusive_GrossValuesSumToTotal()
    {
        // Arrange - multiple items designed to potentially cause rounding discrepancy
        // GROSS reconciliation only applies when there are 2+ items
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(11.15m, 1, 20m));
        basket.LineItems.Add(CreateLineItem(11.16m, 1, 20m));
        basket.SubTotal = 22.31m;
        basket.Shipping = 22.31m;
        basket.Tax = 8.92m; // approx (22.31 + 22.31) * 0.20
        basket.Total = 53.54m; // SubTotal + Tax + Shipping = 22.31 + 8.92 + 22.31
        basket.Discount = 0m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 0.80m,
            displayPricesIncTax: true,
            shippingTaxRate: 20m);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - CRITICAL: gross values must sum to total when multiple items
        var grossSum = result.TaxInclusiveSubTotal
                     + result.TaxInclusiveShipping
                     - result.TaxInclusiveDiscount;
        grossSum.ShouldBe(result.Total);
    }

    [Fact]
    public void GetDisplayAmounts_WithSingleItem_SubtotalMatchesLineItem()
    {
        // Arrange - single item: subtotal must match line item exactly (no reconciliation)
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(48.35m, 1, 20m)); // £48.35 NET
        basket.SubTotal = 48.35m;
        basket.Shipping = 11.15m;
        basket.Tax = 11.90m;
        basket.Total = 71.40m;
        basket.Discount = 0m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 1.0m,
            displayPricesIncTax: true,
            shippingTaxRate: 20m);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - with single item, TaxInclusiveSubTotal should be the raw line item calculation
        // £48.35 * 1.20 = £58.02 (tax-inclusive)
        var expectedLineItemGross = _currencyService.Round(48.35m * 1.20m, "GBP");
        result.TaxInclusiveSubTotal.ShouldBe(expectedLineItemGross);
    }

    [Fact]
    public void GetDisplayAmounts_WithMultipleTaxRates_ReconcilesToTotal()
    {
        // Arrange - items with different tax rates (0%, 5%, 20%)
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(50m, 1, 0m));    // No tax
        basket.LineItems.Add(CreateLineItem(30m, 1, 5m));    // 5% tax
        basket.LineItems.Add(CreateLineItem(20m, 1, 20m));   // 20% tax
        basket.SubTotal = 100m;
        basket.Shipping = 10m;
        basket.Tax = 5.50m; // 0 + 1.50 + 4.00
        basket.Total = 115.50m;
        basket.Discount = 0m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 1.25m,
            displayPricesIncTax: true,
            shippingTaxRate: 10m);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert
        var grossSum = result.TaxInclusiveSubTotal
                     + result.TaxInclusiveShipping
                     - result.TaxInclusiveDiscount;
        grossSum.ShouldBe(result.Total);
    }

    [Fact]
    public void GetDisplayAmounts_WithDiscount_ReconcilesToTotal()
    {
        // Arrange - multiple items for GROSS reconciliation to apply
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(60m, 1, 20m));
        basket.LineItems.Add(CreateLineItem(40m, 1, 20m));
        basket.SubTotal = 100m;
        basket.Shipping = 10m;
        basket.Discount = 20m;
        basket.Tax = 18m; // (100 - 20 + 10) * 0.20
        basket.Total = 108m; // 100 - 20 + 18 + 10

        var displayContext = CreateDisplayContext(
            exchangeRate: 0.85m,
            displayPricesIncTax: true,
            shippingTaxRate: 20m);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - with multiple items, GROSS reconciliation ensures values sum to total
        var grossSum = result.TaxInclusiveSubTotal
                     + result.TaxInclusiveShipping
                     - result.TaxInclusiveDiscount;
        grossSum.ShouldBe(result.Total);
    }

    [Fact]
    public void GetDisplayAmounts_WithZeroTaxShipping_ReconcilesToTotal()
    {
        // Arrange - shipping is not taxable
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(50m, 2, 20m));
        basket.SubTotal = 100m;
        basket.Shipping = 15m;
        basket.Tax = 20m; // 100 * 0.20
        basket.Total = 135m;
        basket.Discount = 0m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 1.10m,
            displayPricesIncTax: true,
            isShippingTaxable: false);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert
        var grossSum = result.TaxInclusiveSubTotal
                     + result.TaxInclusiveShipping
                     - result.TaxInclusiveDiscount;
        grossSum.ShouldBe(result.Total);
    }

    [Fact]
    public void GetDisplayAmounts_WithDisplayPricesIncTaxFalse_DoesNotApplyGrossReconciliation()
    {
        // Arrange
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(100m, 1, 20m));
        basket.SubTotal = 100m;
        basket.Shipping = 10m;
        basket.Tax = 22m;
        basket.Total = 132m;
        basket.Discount = 0m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 0.80m,
            displayPricesIncTax: false);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - TaxInclusiveSubTotal should be calculated from NET + Tax (not line items)
        result.TaxInclusiveSubTotal.ShouldBe(result.SubTotal + result.Tax);
        result.DisplayPricesIncTax.ShouldBeFalse();
    }

    [Fact]
    public void GetDisplayAmounts_WithProblematicExchangeRate_ReconcilesToTotal()
    {
        // Arrange - exchange rate that causes many rounding issues
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(33.33m, 1, 20m));
        basket.LineItems.Add(CreateLineItem(16.67m, 2, 20m));
        basket.SubTotal = 66.67m;
        basket.Shipping = 9.99m;
        basket.Tax = 15.33m;
        basket.Total = 91.99m;
        basket.Discount = 0m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 0.7823m, // Problematic rate
            displayPricesIncTax: true,
            shippingTaxRate: 20m);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert
        var grossSum = result.TaxInclusiveSubTotal
                     + result.TaxInclusiveShipping
                     - result.TaxInclusiveDiscount;
        grossSum.ShouldBe(result.Total);
    }

    [Fact]
    public void GetDisplayAmounts_WithJPYCurrency_ReconcilesToTotal()
    {
        // Arrange - JPY has 0 decimal places, more rounding issues
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(100m, 1, 10m));
        basket.SubTotal = 100m;
        basket.Shipping = 10m;
        basket.Tax = 11m;
        basket.Total = 121m;
        basket.Discount = 0m;

        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "JPY",
            CurrencySymbol: "¥",
            DecimalPlaces: 0,
            ExchangeRate: 150m,
            StoreCurrencyCode: "USD",
            DisplayPricesIncTax: true,
            TaxCountryCode: "JP",
            TaxRegionCode: null,
            IsShippingTaxable: true,
            ShippingTaxRate: 10m);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert
        var grossSum = result.TaxInclusiveSubTotal
                     + result.TaxInclusiveShipping
                     - result.TaxInclusiveDiscount;
        grossSum.ShouldBe(result.Total);
    }

    [Fact]
    public void GetDisplayAmounts_WithMultipleLineItems_SumsCorrectly()
    {
        // Arrange - multiple items that when summed independently might cause issues
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(10.50m, 3, 20m));  // 31.50 + 6.30 tax
        basket.LineItems.Add(CreateLineItem(25.75m, 1, 20m));  // 25.75 + 5.15 tax
        basket.LineItems.Add(CreateLineItem(8.99m, 2, 20m));   // 17.98 + 3.60 tax
        basket.SubTotal = 75.23m;
        basket.Shipping = 12.50m;
        basket.Tax = 17.55m;
        basket.Total = 105.28m;
        basket.Discount = 0m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 0.92m,
            displayPricesIncTax: true,
            shippingTaxRate: 20m);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert
        var grossSum = result.TaxInclusiveSubTotal
                     + result.TaxInclusiveShipping
                     - result.TaxInclusiveDiscount;
        grossSum.ShouldBe(result.Total);
    }

    [Fact]
    public void GetDisplayAmounts_WithNullBasket_ReturnsZeros()
    {
        // Arrange
        Basket? basket = null;
        var displayContext = CreateDisplayContext(
            exchangeRate: 1.0m,
            displayPricesIncTax: true);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert
        result.Total.ShouldBe(0);
        result.SubTotal.ShouldBe(0);
        result.TaxInclusiveSubTotal.ShouldBe(0);
    }

    [Fact]
    public void GetDisplayAmounts_WithEmptyLineItems_ReturnsConvertedTotals()
    {
        // Arrange - empty basket (no line items, just shipping)
        // This is an edge case - subtotal is 0, only shipping applies
        var basket = CreateBasket();
        basket.SubTotal = 0m;
        basket.Shipping = 10m;
        basket.Tax = 0m;
        basket.Total = 10m;
        basket.Discount = 0m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 0.80m,
            displayPricesIncTax: true,
            shippingTaxRate: 20m);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - with no line items, TaxInclusiveSubTotal is 0
        // No reconciliation happens (nothing to absorb discrepancy into)
        result.TaxInclusiveSubTotal.ShouldBe(0);
        result.Total.ShouldBe(8m); // 10 * 0.80 = 8
    }

    #endregion

    #region Proportional Shipping Tax Tests (EffectiveShippingTaxRate)

    [Fact]
    public void GetDisplayAmounts_MultiCurrency_ProportionalShipping_ConvertsCorrectly()
    {
        // Arrange - USD store, GBP display, 0.79 rate with proportional shipping tax
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(100m, 1, 20m)); // £100 @ 20%
        basket.LineItems.Add(CreateLineItem(100m, 1, 10m)); // £100 @ 10%
        basket.SubTotal = 200m;
        basket.Tax = 31.50m; // (100*0.20) + (100*0.10) + (10*0.15) = 20 + 10 + 1.50 = 31.50
        basket.Shipping = 10m;
        basket.Discount = 0m;
        basket.Total = 241.50m;
        basket.EffectiveShippingTaxRate = 15m; // Weighted average: (100*20 + 100*10) / 200 = 15%

        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 0.79m, // 1 USD = 0.79 GBP
            StoreCurrencyCode: "USD",
            DisplayPricesIncTax: false,
            TaxCountryCode: "GB",
            TaxRegionCode: null,
            IsShippingTaxable: true,
            ShippingTaxRate: null); // Proportional - uses basket's EffectiveShippingTaxRate

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - All amounts converted at 0.79 rate
        result.SubTotal.ShouldBe(158m); // 200 * 0.79 = 158
        result.Shipping.ShouldBe(7.90m); // 10 * 0.79 = 7.90
        result.Total.ShouldBe(190.79m); // 241.50 * 0.79 = 190.785 → 190.79
    }

    [Fact]
    public void GetDisplayAmounts_DisplayIncTax_ProportionalShipping_ShowsTaxInclusiveShipping()
    {
        // Arrange - Tax-inclusive display with proportional shipping rate from basket
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(100m, 1, 20m));
        basket.LineItems.Add(CreateLineItem(100m, 1, 10m));
        basket.SubTotal = 200m;
        basket.Tax = 31.50m;
        basket.Shipping = 10m;
        basket.Discount = 0m;
        basket.Total = 241.50m;
        basket.EffectiveShippingTaxRate = 15m; // From proportional calculation

        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 0.79m,
            StoreCurrencyCode: "USD",
            DisplayPricesIncTax: true, // Tax-inclusive display
            TaxCountryCode: "GB",
            TaxRegionCode: null,
            IsShippingTaxable: true,
            ShippingTaxRate: null); // Will use basket's EffectiveShippingTaxRate (15%)

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert
        // Tax-inclusive shipping: 10 * 1.15 * 0.79 = 9.085 → 9.09
        result.TaxInclusiveShipping.ShouldBe(9.09m);
    }

    [Fact]
    public void GetDisplayAmounts_NoEffectiveRate_FallsBackToNetShipping()
    {
        // Arrange - No effective rate available (edge case)
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(100m, 1, 20m));
        basket.SubTotal = 100m;
        basket.Tax = 20m;
        basket.Shipping = 10m;
        basket.Discount = 0m;
        basket.Total = 130m;
        basket.EffectiveShippingTaxRate = null; // No rate stored

        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 0.79m,
            StoreCurrencyCode: "USD",
            DisplayPricesIncTax: true,
            TaxCountryCode: "GB",
            TaxRegionCode: null,
            IsShippingTaxable: true,
            ShippingTaxRate: null); // And no rate in context either

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - Falls back to net shipping (no tax applied to shipping display)
        result.TaxInclusiveShipping.ShouldBe(7.90m); // 10 * 0.79 (no tax added)
    }

    [Fact]
    public void GetDisplayAmounts_ProportionalShipping_ContextRateOverridesBasketRate()
    {
        // Arrange - Context has explicit rate that should override basket's effective rate
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(100m, 1, 20m));
        basket.SubTotal = 100m;
        basket.Tax = 22m;
        basket.Shipping = 10m;
        basket.Discount = 0m;
        basket.Total = 132m;
        basket.EffectiveShippingTaxRate = 15m; // Basket has 15%

        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "GBP",
            DisplayPricesIncTax: true,
            TaxCountryCode: "GB",
            TaxRegionCode: null,
            IsShippingTaxable: true,
            ShippingTaxRate: 20m); // Context has explicit 20% - should override

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - Uses context rate (20%), not basket rate (15%)
        // Tax-inclusive shipping: 10 * 1.20 = 12
        result.TaxInclusiveShipping.ShouldBe(12m);
    }

    [Fact]
    public void GetDisplayAmounts_DisplayIncTax_ProportionalShipping_RestoresEffectiveShippingTaxRateFromProtectedExtendedData()
    {
        // Arrange - simulates a basket reloaded from the database where [NotMapped] EffectiveShippingTaxRate is null,
        // while ProtectedExtendedData still holds the persisted proportional shipping tax rate (20%).
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(24.99m, 1, 20m)); // £24.99 net -> £29.99 gross
        basket.SubTotal = 24.99m;
        basket.Shipping = 4.99m; // £4.99 net -> £5.99 gross @ 20%
        basket.Tax = 6.00m;      // £5.00 product tax + £1.00 shipping tax
        basket.Discount = 0m;
        basket.Total = 35.98m;   // £29.99 + £5.99
        basket.EffectiveShippingTaxRate = null;
        basket.SetProtectedExtendedData(new Dictionary<string, string>
        {
            [Core.Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = "20"
        });

        var displayContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "GBP",
            DisplayPricesIncTax: true,
            TaxCountryCode: "GB",
            TaxRegionCode: null,
            IsShippingTaxable: true,
            ShippingTaxRate: null); // Proportional shipping tax mode

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - shipping displays tax-inclusive (£5.99) and sums cleanly to £35.98
        result.TaxInclusiveSubTotal.ShouldBe(29.99m);
        result.TaxInclusiveShipping.ShouldBe(5.99m);
        result.Total.ShouldBe(35.98m);
        (result.TaxInclusiveSubTotal + result.TaxInclusiveShipping).ShouldBe(result.Total);
    }

    #endregion

    #region Tax-Inclusive Discount Tests

    [Fact]
    public void GetDisplayAmounts_LinkedDiscount_UsesProductTaxRateNotEffectiveRate()
    {
        // Arrange - reproduces the exact bug from the issue:
        // Classic Cotton Tee ($19.99, 20% tax) + Knit Beanie ($14.99, 20% tax)
        // 10% discount on Tee = $2.00 off (19.99 * 10% = 1.999 → 2.00)
        // Ex-tax: subtotal=34.98, discount=2.00, adjusted=32.98, tax=6.60, total=39.58
        var basket = CreateBasket();
        var tee = CreateLineItem(19.99m, 1, 20m, sku: "TEE-001");
        var beanie = CreateLineItem(14.99m, 1, 20m, sku: "BEANIE-001");
        // Percentage discount: Amount stores -10 (the percentage), not -2.00 (the monetary amount)
        var discount = CreatePercentageDiscountLineItem(10m,
            sku: "DISC-10PCT-TEE", dependantLineItemSku: "TEE-001");

        basket.LineItems.Add(tee);
        basket.LineItems.Add(beanie);
        basket.LineItems.Add(discount);
        basket.SubTotal = 34.98m;
        basket.Discount = 2.00m;
        basket.Tax = 6.60m;
        basket.Shipping = 0m;
        basket.Total = 39.58m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 1m,
            displayPricesIncTax: true);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - TaxInclusiveDiscount should use linked product's 20% rate, not effective rate
        // $2.00 * 1.20 = $2.40 (correct)
        // NOT $2.00 * (1 + 6.60/34.98) = $2.38 (approximate, wrong)
        result.TaxInclusiveDiscount.ShouldBe(2.40m);

        // Subtotal should reconcile correctly: 23.99 + 17.99 = 41.98
        var expectedTeeGross = _currencyService.Round(19.99m * 1.20m, "GBP");   // 23.99
        var expectedBeanieGross = _currencyService.Round(14.99m * 1.20m, "GBP"); // 17.99
        result.TaxInclusiveSubTotal.ShouldBe(expectedTeeGross + expectedBeanieGross); // 41.98

        // And the formula must hold: subtotal + shipping - discount = total
        var grossSum = result.TaxInclusiveSubTotal
                     + result.TaxInclusiveShipping
                     - result.TaxInclusiveDiscount;
        grossSum.ShouldBe(result.Total);
    }

    [Fact]
    public void GetDisplayAmounts_LinkedDiscount_WithCurrencyConversion_CalculatesCorrectly()
    {
        // Arrange - 10% off a $100 product with USD to GBP at 0.79
        var basket = CreateBasket();
        var product = CreateLineItem(100m, 1, 20m, sku: "PROD-001");
        var discount = CreatePercentageDiscountLineItem(10m,
            sku: "DISC-10", dependantLineItemSku: "PROD-001");

        basket.LineItems.Add(product);
        basket.LineItems.Add(discount);
        basket.SubTotal = 100m;
        basket.Discount = 10m; // 100 * 10% = 10
        basket.Tax = 18m; // (100-10) * 0.20
        basket.Shipping = 0m;
        basket.Total = 108m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 0.79m,
            displayPricesIncTax: true);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - discount should include 20% tax and be converted
        // $10 * 1.20 * 0.79 = £9.48
        var expectedTaxIncDiscount = _currencyService.Round(10m * 1.20m * 0.79m, "GBP");
        result.TaxInclusiveDiscount.ShouldBe(expectedTaxIncDiscount);
    }

    [Fact]
    public void GetDisplayAmounts_UnlinkedDiscount_UsesEffectiveTaxRate()
    {
        // Arrange - order-level fixed $5 discount without a linked product SKU
        var basket = CreateBasket();
        var product = CreateLineItem(100m, 1, 20m, sku: "PROD-001");
        var discount = CreateFixedDiscountLineItem(5m, sku: "DISC-ORDER");
        // No dependantLineItemSku - order-level discount

        basket.LineItems.Add(product);
        basket.LineItems.Add(discount);
        basket.SubTotal = 100m;
        basket.Discount = 5m;
        basket.Tax = 19m; // (100-5) * 0.20
        basket.Shipping = 0m;
        basket.Total = 114m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 1m,
            displayPricesIncTax: true);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - unlinked discount uses weighted effective tax rate from product line items (20%)
        // $5 * (1 + 0.20) = $6
        result.TaxInclusiveDiscount.ShouldBe(6m);
    }

    [Fact]
    public void GetDisplayAmounts_MultipleDiscounts_SumsIndividualTaxInclusiveAmounts()
    {
        // Arrange - two 10% discounts on products with different tax rates
        var basket = CreateBasket();
        var product20 = CreateLineItem(100m, 1, 20m, sku: "PROD-20");
        var product5 = CreateLineItem(100m, 1, 5m, sku: "PROD-5");
        // Both are 10% percentage discounts linked to different products
        var discount20 = CreatePercentageDiscountLineItem(10m,
            sku: "DISC-20", dependantLineItemSku: "PROD-20");
        var discount5 = CreatePercentageDiscountLineItem(10m,
            sku: "DISC-5", dependantLineItemSku: "PROD-5");

        basket.LineItems.Add(product20);
        basket.LineItems.Add(product5);
        basket.LineItems.Add(discount20);
        basket.LineItems.Add(discount5);
        basket.SubTotal = 200m;
        basket.Discount = 20m; // (100 * 10%) + (100 * 10%)
        basket.Tax = 22.50m; // (90*0.20) + (90*0.05) = 18 + 4.50
        basket.Shipping = 0m;
        basket.Total = 202.50m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 1m,
            displayPricesIncTax: true);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - each discount uses its linked product's tax rate
        // $10 * 1.20 = $12.00 (for 20% product)
        // $10 * 1.05 = $10.50 (for 5% product)
        // Total: $22.50
        result.TaxInclusiveDiscount.ShouldBe(22.50m);

        // Formula must hold
        var grossSum = result.TaxInclusiveSubTotal
                     + result.TaxInclusiveShipping
                     - result.TaxInclusiveDiscount;
        grossSum.ShouldBe(result.Total);
    }

    [Fact]
    public void GetDisplayAmounts_NoDiscountLineItems_TaxInclusiveDiscountIsZero()
    {
        // Arrange - basket with discount total but no discount line items
        // (edge case: discount applied differently)
        var basket = CreateBasket();
        basket.LineItems.Add(CreateLineItem(100m, 1, 20m));
        basket.SubTotal = 100m;
        basket.Discount = 0m;
        basket.Tax = 20m;
        basket.Shipping = 0m;
        basket.Total = 120m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 1m,
            displayPricesIncTax: true);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert
        result.TaxInclusiveDiscount.ShouldBe(0m);
    }

    [Fact]
    public void GetDisplayAmounts_DisplayPricesIncTaxFalse_DiscountRemainsExTax()
    {
        // Arrange - 10% off a $100 product, displayed ex-tax
        var basket = CreateBasket();
        var product = CreateLineItem(100m, 1, 20m, sku: "PROD-001");
        var discount = CreatePercentageDiscountLineItem(10m,
            sku: "DISC-10", dependantLineItemSku: "PROD-001");

        basket.LineItems.Add(product);
        basket.LineItems.Add(discount);
        basket.SubTotal = 100m;
        basket.Discount = 10m;
        basket.Tax = 18m;
        basket.Shipping = 0m;
        basket.Total = 108m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 1m,
            displayPricesIncTax: false);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - when not displaying inc tax, discount should be ex-tax
        result.Discount.ShouldBe(10m);
        result.DisplayPricesIncTax.ShouldBeFalse();
    }

    [Fact]
    public void GetDisplayAmounts_DiscountOnNonTaxableProduct_NoTaxApplied()
    {
        // Arrange - 10% discount linked to a non-taxable product
        var basket = CreateBasket();
        var product = CreateLineItem(100m, 1, 0m, sku: "EXEMPT-001"); // 0% tax
        var discount = CreatePercentageDiscountLineItem(10m,
            sku: "DISC-EXEMPT", dependantLineItemSku: "EXEMPT-001");

        basket.LineItems.Add(product);
        basket.LineItems.Add(discount);
        basket.SubTotal = 100m;
        basket.Discount = 10m;
        basket.Tax = 0m;
        basket.Shipping = 0m;
        basket.Total = 90m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 1m,
            displayPricesIncTax: true);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - discount linked to 0% tax product should not include tax
        result.TaxInclusiveDiscount.ShouldBe(10m);
    }

    [Fact]
    public void GetDisplayAmounts_LinkedDiscountWithFreeShipping_ReconcilesToTotal()
    {
        // Arrange - exact seed data scenario: Tee + Beanie + 10% off Tee + free shipping
        var basket = CreateBasket();
        var tee = CreateLineItem(19.99m, 1, 20m, sku: "TEE-001");
        var beanie = CreateLineItem(14.99m, 1, 20m, sku: "BEANIE-001");
        // 10% off Tee: Amount stores -10 (percentage), actual monetary discount = 19.99 * 10% = 2.00
        var discount = CreatePercentageDiscountLineItem(10m,
            sku: "DISC-TEE", dependantLineItemSku: "TEE-001");

        basket.LineItems.Add(tee);
        basket.LineItems.Add(beanie);
        basket.LineItems.Add(discount);
        basket.SubTotal = 34.98m;
        basket.Discount = 2.00m;
        basket.Tax = 6.60m;
        basket.Shipping = 0m;
        basket.Total = 39.58m;

        var displayContext = CreateDisplayContext(
            exchangeRate: 1m,
            displayPricesIncTax: true);

        // Act
        var result = basket.GetDisplayAmounts(displayContext, _currencyService);

        // Assert - verify exact values the customer should see
        result.TaxInclusiveSubTotal.ShouldBe(41.98m);   // 23.99 + 17.99
        result.TaxInclusiveDiscount.ShouldBe(2.40m);     // 2.00 * 1.20
        result.TaxInclusiveShipping.ShouldBe(0m);         // FREE
        result.Total.ShouldBe(39.58m);                    // Correct total

        // Customer sees: 41.98 - 2.40 + 0 = 39.58 ✓
        (result.TaxInclusiveSubTotal - result.TaxInclusiveDiscount + result.TaxInclusiveShipping)
            .ShouldBe(result.Total);
    }

    #endregion

    #region Helper Methods

    private static Basket CreateBasket()
    {
        var basket = new BasketFactory().Create(null, "USD", "$");
        basket.LineItems = [];
        return basket;
    }

    private static LineItem CreateLineItem(
        decimal amount,
        int quantity,
        decimal taxRate,
        LineItemType lineItemType = LineItemType.Product,
        string? sku = null,
        string? dependantLineItemSku = null)
    {
        var lineItem = LineItemFactory.CreateCustomLineItem(
            Guid.NewGuid(),
            "Test Product",
            sku ?? $"SKU-{Guid.NewGuid():N}",
            amount,
            cost: 0m,
            quantity: quantity,
            isTaxable: taxRate > 0,
            taxRate: taxRate);
        lineItem.LineItemType = lineItemType;
        lineItem.DependantLineItemSku = dependantLineItemSku;
        return lineItem;
    }

    /// <summary>
    /// Creates a percentage discount line item matching real system behavior.
    /// Amount stores the negative percentage value (e.g., -10 for 10% off).
    /// ExtendedData stores DiscountValueType and DiscountValue.
    /// </summary>
    private static LineItem CreatePercentageDiscountLineItem(
        decimal percentage,
        string? sku = null,
        string? dependantLineItemSku = null)
    {
        var extendedData = new Dictionary<string, object>
        {
            [Core.Constants.ExtendedDataKeys.DiscountValueType] = "Percentage",
            [Core.Constants.ExtendedDataKeys.DiscountValue] = percentage
        };
        var lineItem = LineItemFactory.CreateCustomLineItem(
            Guid.NewGuid(),
            $"{percentage}% discount",
            sku ?? $"DISC-{Guid.NewGuid():N}",
            -percentage, // Amount stores negative percentage
            cost: 0m,
            quantity: 1,
            isTaxable: false,
            taxRate: 0m,
            extendedData: extendedData);
        lineItem.LineItemType = LineItemType.Discount;
        lineItem.DependantLineItemSku = dependantLineItemSku;
        return lineItem;
    }

    /// <summary>
    /// Creates a fixed amount discount line item.
    /// Amount stores the negative monetary value (e.g., -5 for $5 off).
    /// </summary>
    private static LineItem CreateFixedDiscountLineItem(
        decimal amount,
        string? sku = null,
        string? dependantLineItemSku = null)
    {
        var extendedData = new Dictionary<string, object>
        {
            [Core.Constants.ExtendedDataKeys.DiscountValueType] = "FixedAmount",
            [Core.Constants.ExtendedDataKeys.DiscountValue] = amount
        };
        var lineItem = LineItemFactory.CreateCustomLineItem(
            Guid.NewGuid(),
            "Fixed discount",
            sku ?? $"DISC-{Guid.NewGuid():N}",
            -amount, // Amount stores negative monetary value
            cost: 0m,
            quantity: 1,
            isTaxable: false,
            taxRate: 0m,
            extendedData: extendedData);
        lineItem.LineItemType = LineItemType.Discount;
        lineItem.DependantLineItemSku = dependantLineItemSku;
        return lineItem;
    }

    private static StorefrontDisplayContext CreateDisplayContext(
        decimal exchangeRate,
        bool displayPricesIncTax,
        decimal? shippingTaxRate = null,
        bool isShippingTaxable = true)
    {
        return new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: exchangeRate,
            StoreCurrencyCode: "USD",
            DisplayPricesIncTax: displayPricesIncTax,
            TaxCountryCode: "GB",
            TaxRegionCode: null,
            IsShippingTaxable: isShippingTaxable,
            ShippingTaxRate: shippingTaxRate);
    }

    #endregion
}
