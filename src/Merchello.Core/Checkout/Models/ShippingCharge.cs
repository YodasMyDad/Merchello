namespace Merchello.Core.Checkout.Models;

/// <summary>
/// One delivery charge of a basket, in store currency.
/// </summary>
/// <param name="Cost">What the shopper pays for it, without any discount.</param>
/// <param name="RatesIncludeTax">Whether the carrier's rate already holds the tax, so none is added.</param>
public record ShippingCharge(decimal Cost, bool RatesIncludeTax = false);
