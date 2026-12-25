namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// The amounts of one renewal invoice.
/// </summary>
/// <param name="Total">What the shopper paid.</param>
/// <param name="SubTotal">The product, with tax when <paramref name="PricesIncludeTax"/>.</param>
/// <param name="Tax">The tax of product and delivery.</param>
/// <param name="ShippingCost">Delivery, with tax when <paramref name="PricesIncludeTax"/>.</param>
/// <param name="ProductTaxRate">The product's tax rate (percent), or 0 when no tax was charged for it.</param>
/// <param name="PricesIncludeTax">Whether the invoice shows tax inclusive prices.</param>
internal sealed record SubscriptionRenewalAmounts(
    decimal Total,
    decimal SubTotal,
    decimal Tax,
    decimal ShippingCost,
    decimal ProductTaxRate,
    bool PricesIncludeTax);
