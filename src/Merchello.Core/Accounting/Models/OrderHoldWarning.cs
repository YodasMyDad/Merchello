namespace Merchello.Core.Accounting.Models;

/// <summary>
/// Something staff should check before they release a hold.
/// </summary>
public enum OrderHoldWarning
{
    /// <summary>
    /// A payment on the order is still disputed.
    /// </summary>
    OpenDispute,

    /// <summary>
    /// The order is not paid, or only in part.
    /// </summary>
    NotFullyPaid,

    /// <summary>
    /// Some or all of the money was refunded or charged back.
    /// </summary>
    Refunded,

    /// <summary>
    /// Some items have no stock reserved, or there is not enough stock for them.
    /// </summary>
    MissingStock,

    /// <summary>
    /// The shopper accepted a post-purchase offer and the payment for it has not settled yet.
    /// </summary>
    PendingPostPurchaseCharge,

    /// <summary>
    /// The shopper paid for a post-purchase offer, but the item is not on the order.
    /// </summary>
    PostPurchaseItemMissing
}
