namespace Merchello.Core.Payments.Models;

/// <summary>
/// Types of webhook events that can be processed.
/// </summary>
public enum WebhookEventType
{
    /// <summary>
    /// Payment was completed successfully.
    /// </summary>
    PaymentCompleted,

    /// <summary>
    /// Payment failed.
    /// </summary>
    PaymentFailed,

    /// <summary>
    /// Payment was cancelled by the customer.
    /// </summary>
    PaymentCancelled,

    /// <summary>
    /// A refund was processed.
    /// </summary>
    RefundCompleted,

    /// <summary>
    /// A chargeback/dispute was opened.
    /// </summary>
    DisputeOpened,

    /// <summary>
    /// A chargeback/dispute was resolved.
    /// </summary>
    DisputeResolved,

    /// <summary>
    /// Unknown or unhandled event type.
    /// </summary>
    Unknown,

    /// <summary>
    /// A previously accepted refund failed or was returned by the bank, so the customer was not refunded.
    /// </summary>
    RefundFailed,

    /// <summary>
    /// A previously accepted refund ended without saying whether the money went back, for example after a communication
    /// error with the bank. It keeps counting as refunded, and staff are asked to check it.
    /// </summary>
    RefundUnclear,

    // Subscription lifecycle webhook events (Milestone P5.1 — explicit numbered values >= 100 preserve all legacy integers)
    SubscriptionCreated = 100,
    SubscriptionRenewed = 101,
    SubscriptionPaymentFailed = 102,
    SubscriptionCancelled = 103,
    SubscriptionPaused = 104,
    SubscriptionResumed = 105,
    SubscriptionEnded = 106,
    SubscriptionTrialEnding = 107
}
