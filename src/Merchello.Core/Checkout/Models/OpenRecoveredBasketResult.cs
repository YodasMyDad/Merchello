namespace Merchello.Core.Checkout.Models;

/// <summary>
/// The basket a visitor goes on with after a recovery link.
/// </summary>
public class OpenRecoveredBasketResult
{
    public required Basket Basket { get; init; }

    /// <summary>
    /// The visitor already had this basket, and got the recovered items in it. Its addresses are the visitor's own.
    /// </summary>
    public bool IsVisitorsBasket { get; init; }

    /// <summary>
    /// The visitor also had a basket of their own, and it was kept separate because one of the two is being paid. They get
    /// it back once the basket they go on with is ordered.
    /// </summary>
    public bool HasSetAsideBasket { get; init; }
}
