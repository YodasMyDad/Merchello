namespace Merchello.Core.BackInStock.Models;

/// <summary>
/// Lifecycle status of a Back-in-Stock Waitlist subscription.
/// </summary>
public enum BackInStockSubscriptionStatus
{
    /// <summary>
    /// Waiting for the product to return to stock.
    /// </summary>
    Active = 0,

    /// <summary>
    /// Restock notification email was sent to the subscriber.
    /// </summary>
    Notified = 10,

    /// <summary>
    /// Subscriber explicitly unsubscribed before notification.
    /// </summary>
    Unsubscribed = 20,

    /// <summary>
    /// Subscription expired after exceeding the store's retention window without restock.
    /// </summary>
    Expired = 30
}
