using Merchello.Core;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Tax.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// Goods of 120.00 with 20.00 tax in the price, or of 100.00 with the tax added.
/// </summary>
public class ShownInvoiceChargesTests
{
    [Fact]
    public void DeliveryPricedWithoutTax_BesideProductsThatIncludeIt_IsShownWithItsTax()
    {
        var invoice = CreateInvoice(pricesIncludeTax: true, shipping: 10m, fee: 0m, tax: 22m, total: 132m);

        Show(invoice).ShouldBe(new ShownInvoiceCharges(12m, 0m));
        invoice.Orders!.Single().ShippingCost.ShouldBe(10m);
    }

    [Fact]
    public void DeliveryPricedWithTax_BesideASeparateTaxRow_IsShownWithoutTax()
    {
        var invoice = CreateInvoice(pricesIncludeTax: false, shipping: 12m, fee: 0m, tax: 22m, total: 132m);
        invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ShippingPricesIncludeTax] = true; // as the checkout stores it

        Show(invoice).ShouldBe(new ShownInvoiceCharges(10m, 0m));
    }

    [Theory]
    [InlineData(20, 10)]
    [InlineData(5, 12)] // the difference is not the tax on delivery
    public void DeliveryOnAnOlderInvoice_IsShownWithoutTax_OnlyWhenTheRateExplainsTheDifference(int shippingTaxRate, int shownShipping)
    {
        var invoice = CreateInvoice(pricesIncludeTax: false, shipping: 12m, fee: 0m, tax: 22m, total: 132m);
        invoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = shippingTaxRate;

        Show(invoice).ShouldBe(new ShownInvoiceCharges(shownShipping, 0m));
    }

    [Theory]
    [InlineData(10, 20, 110)] // from a shop whose prices include tax: the tax row says how much of the total is tax
    [InlineData(30, 20, 130)]
    [InlineData(30, 20, 120)] // free delivery as a discount that is not in the discount row
    [InlineData(10, 20, 120)]
    public void ImportedInvoiceWhoseRowsDoNotAddUp_ShowsTheDeliveryAsStored(int shipping, int tax, int total)
    {
        Show(CreateInvoice(pricesIncludeTax: false, shipping, fee: 0m, tax, total)).ShouldBe(new ShownInvoiceCharges(shipping, 0m));
    }

    [Fact]
    public void DeliveryAndPaymentFee_EachGetTheirOwnTax()
    {
        // 25% on delivery and 20% on the fee
        var invoice = CreateInvoice(pricesIncludeTax: true, shipping: 10m, fee: 5m, tax: 23.5m, total: 138.5m);
        invoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 25m;

        Show(invoice).ShouldBe(new ShownInvoiceCharges(12.5m, 6m));
    }

    [Theory]
    [InlineData(20, 20.5, 136.5, 10.5, 6)] // 5% on delivery
    [InlineData(0, 22, 137, 12, 5)] // no tax on the fee
    [InlineData(20, 22, 136, 10, 6)] // 20% that is already in the price of delivery
    public void PaymentFee_OnlyGetsItsOwnTax_WhenTheRateOfDeliveryIsNotKnown(int feeTaxRate, decimal otherTax, decimal total, decimal shownShipping, decimal shownFee)
    {
        var invoice = CreateInvoice(pricesIncludeTax: true, shipping: 10m, fee: 5m, tax: otherTax + (5m * feeTaxRate / 100m), total);
        AddFeeLines(invoice, fee: 5m, feeTaxRate, discount: 0m);

        Show(invoice).ShouldBe(new ShownInvoiceCharges(shownShipping, shownFee));
    }

    [Fact]
    public void DeliveryThatIncludesItsTax_DoesNotGetTheTaxOfTheFee()
    {
        var invoice = CreateInvoice(pricesIncludeTax: true, shipping: 10m, fee: 5m, tax: 22.67m, total: 136m);
        invoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = 20m;
        AddFeeLines(invoice, fee: 5m, feeTaxRate: 20, discount: 0m);

        Show(invoice).ShouldBe(new ShownInvoiceCharges(10m, 6m));
    }

    [Theory]
    [InlineData(false, 3, 22.6, 135.6, 10, 5)]
    [InlineData(true, 3, 22.6, 135.6, 12, 5.6)]
    [InlineData(false, 0, 22, 132, 10, 5)] // the whole fee was waived
    [InlineData(true, 0, 22, 132, 12, 5)]
    public void DiscountedPaymentFee_IsShownBeforeTheDiscount(bool pricesIncludeTax, int charged, decimal tax, decimal total, decimal shownShipping, decimal shownFee)
    {
        var invoice = CreateInvoice(pricesIncludeTax, shipping: 10m, fee: charged, tax, total);
        invoice.Discount = 5m - charged;
        AddFeeLines(invoice, fee: 5m, feeTaxRate: 20, discount: invoice.Discount);

        var charges = Show(invoice);

        charges.ShouldBe(new ShownInvoiceCharges(shownShipping, shownFee));
        (invoice.SubTotal - invoice.Discount + charges.Shipping + charges.PaymentFee + (pricesIncludeTax ? 0m : tax)).ShouldBe(total);
    }

    [Theory]
    [InlineData(true, 10, 20, 130)] // delivery without tax
    [InlineData(false, 10, 20, 130)]
    [InlineData(true, 10, 20, 95)] // imported, with a total that does not follow from the rows
    [InlineData(true, 10, 20, 180)]
    [InlineData(false, 10, 20, 135)]
    [InlineData(false, 10, 20, 120)] // the total leaves out the delivery
    public void EverythingElse_IsShownAsStored(bool pricesIncludeTax, int shipping, int tax, int total)
    {
        Show(CreateInvoice(pricesIncludeTax, shipping, fee: 0m, tax, total)).ShouldBe(new ShownInvoiceCharges(shipping, 0m));
    }

    [Fact]
    public void AdjustmentAfterTax_IsNotTakenForTaxOnDelivery()
    {
        // Rounded up by 1.00 for charity
        var invoice = CreateInvoice(pricesIncludeTax: true, shipping: 10m, fee: 0m, tax: 22m, total: 133m);
        invoice.ExtendedData[Constants.ExtendedDataKeys.PostTaxAdjustmentsAmount] = 1m;

        Show(invoice).ShouldBe(new ShownInvoiceCharges(12m, 0m) { AdjustmentsAfterTax = 1m });
    }

    private static void AddFeeLines(Invoice invoice, decimal fee, int feeTaxRate, decimal discount)
    {
        var lines = invoice.Orders!.Single().LineItems!;
        lines.Add(new LineItem { Id = Guid.NewGuid(), LineItemType = LineItemType.PaymentFee, Amount = fee, Quantity = 1, IsTaxable = feeTaxRate > 0, TaxRate = feeTaxRate });
        if (discount > 0m)
        {
            lines.Add(new LineItem
            {
                Id = Guid.NewGuid(),
                LineItemType = LineItemType.Discount,
                Amount = -discount,
                Quantity = 1,
                ExtendedData = new Dictionary<string, object> { ["DiscountRewardType"] = nameof(DiscountRewardType.PaymentFee) }
            });
        }
    }

    private static ShownInvoiceCharges Show(Invoice invoice) =>
        ShownInvoiceCharges.For(invoice, ShownLinePrices.For(invoice, currencyService: null), currencyService: null);

    private static Invoice CreateInvoice(bool pricesIncludeTax, decimal shipping, decimal fee, decimal tax, decimal total)
    {
        var goods = pricesIncludeTax ? 120m : 100m;
        return new Invoice
        {
            CurrencyCode = "GBP",
            PricesIncludeTax = pricesIncludeTax,
            SubTotal = goods,
            AdjustedSubTotal = goods,
            PaymentFee = fee > 0m ? fee : null,
            Tax = tax,
            Total = total,
            Orders =
            [
                new Order
                {
                    ShippingCost = shipping,
                    LineItems = [new LineItem { Id = Guid.NewGuid(), Sku = "A", LineItemType = LineItemType.Product, Amount = goods, Quantity = 1, IsTaxable = true, TaxRate = 20m }]
                }
            ]
        };
    }
}
