using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Tax.Services;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MilestoneP4;

[Collection("Integration Tests")]
public class GrossPricingAndTaxTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ITaxCalculationService _taxCalc;
    private readonly ILineItemService _lineItemService;
    private readonly ICurrencyService _currencyService;

    public GrossPricingAndTaxTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _taxCalc = _fixture.GetService<ITaxCalculationService>();
        _lineItemService = _fixture.GetService<ILineItemService>();
        _currencyService = _fixture.GetService<ICurrencyService>();
    }

    [Fact]
    public void GrossBackOut_19_99_At20PercentVat_SplitsToPennyAccurateNetAndTax()
    {
        // £19.99 gross @ 20% VAT -> Net = 16.66, Tax = 3.33, Total stays exact £19.99
        var input = new OrderTaxInput
        {
            TaxableItems =
            [
                new TaxableItemWithDiscounts
                {
                    ItemTotal = 19.99m,
                    Quantity = 1,
                    TaxRate = 20m,
                    IsTaxable = true
                }
            ],
            TotalTaxableAmount = 19.99m,
            ShippingAmount = 0m,
            IsShippingTaxable = false,
            PricesIncludeTax = true
        };

        var result = _taxCalc.CalculateOrderTax(input, "GBP");

        result.PricesIncludedTax.ShouldBeTrue();
        result.LineItemTax.ShouldBe(3.33m);
        result.TotalTax.ShouldBe(3.33m);
        result.GrossSubtotalAdjustment.ShouldBe(0m);
        // Gross total = 19.99; net = 19.99 - 3.33 = 16.66
        (19.99m - result.LineItemTax).ShouldBe(16.66m);

        var preview = _taxCalc.PreviewTax(19.99m, 1, 20m, "GBP", pricesIncludeTax: true);
        preview.Subtotal.ShouldBe(16.66m);
        preview.TaxAmount.ShouldBe(3.33m);
        preview.Total.ShouldBe(19.99m);
    }

    [Fact]
    public void GrossBackOut_DiscountAppliedBeforeVatBackOut_ComputesExactTax()
    {
        // £20.00 gross - 10% (£2.00 discount) = £18.00 gross -> Net £15.00 + Tax £3.00, Total £18.00
        var productLine = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "GROSS-1",
            Name = "Gross Tee",
            LineItemType = LineItemType.Product,
            Amount = 20.00m,
            Quantity = 1,
            IsTaxable = true,
            TaxRate = 20m
        };
        var discountLine = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "DISC-10",
            Name = "10% Off",
            LineItemType = LineItemType.Discount,
            Amount = -2.00m,
            Quantity = 1,
            IsTaxable = false
        };

        var calc = _lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [productLine, discountLine],
            ShippingAmount = 0m,
            CurrencyCode = "GBP",
            IsShippingTaxable = false,
            PricesIncludeTax = true
        });

        calc.SubTotal.ShouldBe(20.00m);
        calc.Discount.ShouldBe(2.00m);
        calc.AdjustedSubTotal.ShouldBe(18.00m);
        calc.Tax.ShouldBe(3.00m);
        calc.Total.ShouldBe(18.00m);
    }

    [Fact]
    public void GrossPricing_B2BTaxExemptCustomer_StripsEmbeddedHomeVatFromTotal()
    {
        // £20.00 gross @ 20% embedded UK VAT -> B2B Tax-Exempt pays £16.67 net, Tax = £0.00!
        var productLine = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "B2B-GROSS",
            Name = "Wholesale Unit",
            LineItemType = LineItemType.Product,
            Amount = 20.00m,
            Quantity = 1,
            IsTaxable = true,
            TaxRate = 20m
        };

        var calc = _lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [productLine],
            ShippingAmount = 0m,
            CurrencyCode = "GBP",
            IsShippingTaxable = false,
            IsTaxExempt = true,
            PricesIncludeTax = true,
            HomeTaxRate = 20m
        });

        calc.Tax.ShouldBe(0m);
        calc.Total.ShouldBe(16.67m);

        var preview = _taxCalc.PreviewTax(20.00m, 1, 20m, "GBP", pricesIncludeTax: true, isTaxExempt: true);
        preview.Subtotal.ShouldBe(16.67m);
        preview.TaxAmount.ShouldBe(0m);
        preview.Total.ShouldBe(16.67m);
    }

    [Fact]
    public void GrossPricing_CrossBorderDynamicVat_StripsHomeVatAndAppliesDestinationVat()
    {
        // £24.00 UK gross (20% embedded home VAT -> £20.00 net base) sold to DE (19% VAT):
        // Net base = £20.00, DE VAT = £3.80 -> Customer total = £23.80!
        var productLine = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "XB-GROSS",
            Name = "Cross-Border Coat",
            LineItemType = LineItemType.Product,
            Amount = 24.00m,
            Quantity = 1,
            IsTaxable = true,
            TaxRate = 19m
        };

        var calc = _lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [productLine],
            ShippingAmount = 0m,
            CurrencyCode = "EUR",
            IsShippingTaxable = false,
            PricesIncludeTax = true,
            EnableCrossBorderDynamicVat = true,
            HomeTaxRate = 20m
        });

        calc.Tax.ShouldBe(3.80m);
        calc.Total.ShouldBe(23.80m);
    }

    [Fact]
    public void GrossShipping_FixedAndProportionalModes_BackOutVatWithoutInflatingShippingTotal()
    {
        // Product £24.00 gross @ 20% VAT (£4.00 product VAT) + Shipping £12.00 gross @ 20% VAT (£2.00 shipping VAT)
        // Total stays £36.00 (never £38.40!), total tax = £6.00.
        var productLine = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "SHIP-GROSS",
            Name = "Chair",
            LineItemType = LineItemType.Product,
            Amount = 24.00m,
            Quantity = 1,
            IsTaxable = true,
            TaxRate = 20m
        };

        var fixedResult = _lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [productLine],
            ShippingAmount = 12.00m,
            CurrencyCode = "GBP",
            IsShippingTaxable = true,
            ShippingTaxRate = 20m,
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true
        });

        fixedResult.Tax.ShouldBe(6.00m);
        fixedResult.Total.ShouldBe(36.00m);

        var proportionalResult = _lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [productLine],
            ShippingAmount = 12.00m,
            CurrencyCode = "GBP",
            IsShippingTaxable = true,
            ShippingTaxRate = null, // proportional
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = true
        });

        proportionalResult.Tax.ShouldBe(6.00m);
        proportionalResult.Total.ShouldBe(36.00m);
    }

    [Fact]
    public async Task DisplayExtensions_WhenCatalogPricesIncludeTax_NeverDoubleTaxDisplayPrices()
    {
        var taxGroupId = Guid.NewGuid();
        var taxServiceMock = new Mock<ITaxService>();
        taxServiceMock
            .Setup(t => t.GetApplicableRateAsync(taxGroupId, "GB", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(20m);

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Price = 19.99m,
            ProductRoot = new ProductRoot
            {
                Id = Guid.NewGuid(),
                TaxGroupId = taxGroupId
            }
        };

        var grossContext = new StorefrontDisplayContext(
            CurrencyCode: "GBP",
            CurrencySymbol: "£",
            DecimalPlaces: 2,
            ExchangeRate: 1m,
            StoreCurrencyCode: "GBP",
            DisplayPricesIncTax: true,
            TaxCountryCode: "GB",
            TaxRegionCode: null,
            IsShippingTaxable: true,
            ShippingTaxRate: 20m)
        {
            CatalogPricesIncludeTax = true,
            ShippingPricesIncludeTax = true
        };

        var displayPrice = await product.GetDisplayPriceAsync(grossContext, taxServiceMock.Object, _currencyService);

        // Must stay £19.99 (NOT £19.99 * 1.20 = £23.99!)
        displayPrice.Amount.ShouldBe(19.99m);
        displayPrice.IncludesTax.ShouldBeTrue();
        displayPrice.TaxRate.ShouldBe(20m);

        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            PricesIncludeTax = true,
            SubTotal = 19.99m,
            Discount = 0m,
            Shipping = 6.00m,
            Tax = 4.33m,
            Total = 25.99m
        };

        var amounts = basket.GetDisplayAmounts(grossContext, _currencyService);
        amounts.TaxInclusiveSubTotal.ShouldBe(19.99m);
        amounts.TaxInclusiveShipping.ShouldBe(6.00m);
        amounts.Total.ShouldBe(25.99m);
    }

    [Fact]
    public void LegacyNetPricing_WhenPricesIncludeTaxIsFalse_PreservesIdenticalNetTotals()
    {
        var productLine = new LineItem
        {
            Id = Guid.NewGuid(),
            Sku = "NET-1",
            Name = "Net Widget",
            LineItemType = LineItemType.Product,
            Amount = 100.00m,
            Quantity = 1,
            IsTaxable = true,
            TaxRate = 20m
        };

        var calc = _lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = [productLine],
            ShippingAmount = 10.00m,
            CurrencyCode = "USD",
            IsShippingTaxable = true,
            ShippingTaxRate = 10m,
            PricesIncludeTax = false,
            ShippingPricesIncludeTax = false
        });

        calc.SubTotal.ShouldBe(100.00m);
        calc.Tax.ShouldBe(21.00m); // 20.00 product + 1.00 shipping
        calc.Total.ShouldBe(131.00m);
    }
}
