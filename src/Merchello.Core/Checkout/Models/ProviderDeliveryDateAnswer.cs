namespace Merchello.Core.Checkout.Models;

/// <summary>
/// What a shipping provider says about a requested delivery date. The surcharge is in the store currency.
/// </summary>
internal sealed record ProviderDeliveryDateAnswer(bool IsKnown, bool IsAvailable, decimal Surcharge)
{
    /// <summary>For a shopper, when the provider gave no answer and no earlier one can be used.</summary>
    public const string UnknownMessage =
        "We could not check the delivery date just now. Please try again, or choose another delivery date or method.";

    public static readonly ProviderDeliveryDateAnswer Unknown = new(IsKnown: false, IsAvailable: false, 0m);
}
