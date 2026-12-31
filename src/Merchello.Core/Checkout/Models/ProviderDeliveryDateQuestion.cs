using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Checkout.Models;

/// <summary>
/// A delivery date that a shopper wants for one order group, with what is needed to ask the shipping provider about it.
/// </summary>
internal sealed record ProviderDeliveryDateQuestion
{
    public required Basket Basket { get; init; }
    public required CheckoutSession Session { get; init; }
    public required Guid GroupId { get; init; }
    public required ShippingOptionInfo Option { get; init; }
    public required DateTime Date { get; init; }
    public required string StoreCurrencyCode { get; init; }

    /// <summary><see cref="QuotedShippingCost.ComputeBasketFingerprint"/> of the basket and address.</summary>
    public required string BasketFingerprint { get; init; }
}
