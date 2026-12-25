namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// Why a paid order line has no subscription.
/// </summary>
public enum SubscriptionSetUpStatus
{
    /// <summary>
    /// Nothing is known about an attempt.
    /// </summary>
    NotStarted = 0,

    /// <summary>
    /// The payment provider refused, or the request was not complete.
    /// </summary>
    Failed = 1,

    /// <summary>
    /// The provider gave no clear answer, so it may have made the subscription.
    /// </summary>
    Unknown = 2,

    /// <summary>
    /// Part of the money was given back and staff decide whether that was for the subscription.
    /// </summary>
    Waiting = 3,

    /// <summary>
    /// The money for the subscription was given back, so it does not start.
    /// </summary>
    Refunded = 4
}
