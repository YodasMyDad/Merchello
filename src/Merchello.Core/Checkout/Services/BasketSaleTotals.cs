using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// The totals of a <see cref="BasketSale"/>, whether our own rates or a tax provider gave the tax.
/// </summary>
internal sealed record BasketSaleTotals
{
    public required decimal SubTotal { get; init; }
    public required decimal Discount { get; init; }
    public required decimal AdjustedSubTotal { get; init; }
    public required decimal Shipping { get; init; }
    public required decimal Tax { get; init; }
    public required decimal PaymentFee { get; init; }
    public required decimal PaymentFeeTax { get; init; }
    public required decimal Total { get; init; }
    public required decimal? ShippingTaxRate { get; init; }

    /// <summary>
    /// The totals with our own tax rates.
    /// </summary>
    public static BasketSaleTotals Create(BasketSale sale, CalculateLineItemsResult result, decimal paymentFeeTax, bool isTaxExempt) => new()
    {
        SubTotal = result.SubTotal - sale.AddedCharges,
        Discount = result.Discount,
        AdjustedSubTotal = result.AdjustedSubTotal,
        Shipping = result.Shipping,
        Tax = isTaxExempt ? 0m : result.Tax,
        PaymentFee = result.PaymentFee,
        PaymentFeeTax = paymentFeeTax,
        Total = result.Total,
        ShippingTaxRate = isTaxExempt ? null : result.EffectiveShippingTaxRate
    };

    /// <summary>
    /// The totals with the tax of a provider.
    /// </summary>
    public static BasketSaleTotals Create(BasketSale sale, ProviderTaxedTotals totals, decimal? shippingTaxRate) => new()
    {
        SubTotal = totals.SubTotal - sale.AddedCharges,
        Discount = totals.Discount,
        AdjustedSubTotal = totals.AdjustedSubTotal,
        Shipping = totals.Shipping,
        Tax = totals.Tax,
        PaymentFee = totals.PaymentFee,
        PaymentFeeTax = totals.PaymentFeeTax,
        Total = totals.Total,
        ShippingTaxRate = shippingTaxRate
    };

    /// <summary>
    /// Sets the totals of the basket.
    /// </summary>
    public void ApplyTo(Basket basket)
    {
        basket.SubTotal = SubTotal;
        basket.Discount = Discount;
        basket.AdjustedSubTotal = AdjustedSubTotal;
        basket.Tax = Tax;
        basket.Shipping = Shipping;
        basket.PaymentFee = PaymentFee > 0m ? PaymentFee : null;
        basket.PaymentFeeTax = PaymentFeeTax;
        basket.Total = Total;
        basket.EffectiveShippingTaxRate = ShippingTaxRate;
    }

    /// <summary>
    /// These totals as the shopper sees them. <paramref name="basket"/> must have its final amounts.
    /// </summary>
    public OrderCurrencyTotals ToOrderCurrencyTotals(BasketSale sale, Basket basket, decimal total) => new()
    {
        CurrencyCode = sale.CurrencyCode,
        PricingRate = sale.ToStoreRate,
        SubTotal = SubTotal,
        Discount = Discount,
        AdjustedSubTotal = AdjustedSubTotal,
        Shipping = Shipping,
        Tax = Tax,
        PaymentFee = PaymentFee,
        PaymentFeeTax = PaymentFeeTax,
        Total = total,
        ShippingTaxRate = ShippingTaxRate,
        IsTaxExempt = basket.IsTaxExempt,
        StoreAmounts = OrderCurrencyTotals.DescribeStoreAmounts(basket)
    };
}
