namespace Merchello.Core.Accounting.Models;

/// <summary>
/// What put an order on hold, as far as Merchello knows.
/// </summary>
public enum OrderHoldSource
{
    /// <summary>
    /// Nothing was recorded, for example a hold from before Merchello kept a record.
    /// </summary>
    Unknown,

    /// <summary>
    /// A member of staff used "Put on hold" on the order.
    /// </summary>
    Staff,

    /// <summary>
    /// A payment on the order is disputed.
    /// </summary>
    Dispute,

    /// <summary>
    /// The payment arrived after checkout had cancelled the order, or the same basket was paid twice.
    /// </summary>
    LatePayment,

    /// <summary>
    /// The order's fulfilment provider (3PL) reported a problem.
    /// </summary>
    FulfilmentProvider,

    /// <summary>
    /// The post-purchase offer window is open. The hold ends by itself.
    /// </summary>
    PostPurchase,

    /// <summary>
    /// An automation, a custom order status or other code. <see cref="OrderHold.Reason"/> says more when it was given.
    /// </summary>
    System
}
