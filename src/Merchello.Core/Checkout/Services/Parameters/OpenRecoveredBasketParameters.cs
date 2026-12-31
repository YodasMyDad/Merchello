using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for opening the basket of a recovery link.
/// </summary>
public class OpenRecoveredBasketParameters
{
    /// <summary>
    /// The basket the recovery link stands for.
    /// </summary>
    public required Basket Basket { get; init; }

    /// <summary>
    /// Whether the visitor may use the basket itself: it belongs to no customer, or to the one who is signed in.
    /// Otherwise they get a copy of the items.
    /// </summary>
    public required bool IsOwnBasket { get; init; }
}
