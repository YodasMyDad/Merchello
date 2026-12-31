namespace Merchello.Core.Accounting.Models;

/// <summary>
/// Who placed the hold an order is on, and so who may end it. Staff may end any hold.
/// </summary>
internal enum OrderHoldOwner
{
    /// <summary>
    /// Staff, fraud review, a dispute, an automation or a late payment. Only staff end it.
    /// </summary>
    Staff,

    /// <summary>
    /// The post-purchase offer window.
    /// </summary>
    PostPurchase,

    /// <summary>
    /// The order's fulfilment provider (3PL).
    /// </summary>
    FulfilmentProvider
}
