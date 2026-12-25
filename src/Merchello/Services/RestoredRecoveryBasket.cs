using Merchello.Core.Checkout.Models;

namespace Merchello.Services;

/// <summary>
/// What a recovery link gave the shopper: a basket, or the reason why not.
/// </summary>
internal sealed record RestoredRecoveryBasket
{
    public const string SetAsideBasketWarning =
        "One of your baskets has a payment that isn't finished yet, so we kept your other items in a separate basket.";

    public Basket? Basket { get; init; }
    public string? ErrorMessage { get; init; }
    public List<string> Warnings { get; init; } = [];

    /// <summary>
    /// The basket the shopper already had was kept separate, because one of the two is being paid.
    /// </summary>
    public bool HasSetAsideBasket { get; init; }
}
