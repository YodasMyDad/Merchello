namespace Merchello.Core.Checkout.Models;

/// <summary>
/// The delivery of one order of a basket, in the store currency.
/// </summary>
public readonly record struct OrderShippingAmount(decimal Cost, bool IsTaxable);
