namespace Merchello.Core.Checkout.Models;

/// <summary>
/// The amounts of a basket in the currency of the shopper, as its invoice will have them.
/// </summary>
/// <param name="SubTotal">The products, with tax when prices include it.</param>
/// <param name="Discount">All discounts.</param>
/// <param name="Shipping">Delivery before its discount, with tax when delivery prices include it.</param>
/// <param name="NetShippingExTax">Delivery after its discount, without tax.</param>
/// <param name="ShippingDiscount">The part of the discount that is for delivery.</param>
/// <param name="Tax">All tax, also what is in the prices.</param>
/// <param name="Total">What the shopper pays.</param>
/// <param name="AdjustmentAfterTax">The part of the total that the shop added after tax. Below zero when it was taken off.</param>
public record PresentmentTotals(
    decimal SubTotal,
    decimal Discount,
    decimal Shipping,
    decimal NetShippingExTax,
    decimal ShippingDiscount,
    decimal Tax,
    decimal Total,
    decimal AdjustmentAfterTax = 0m);
