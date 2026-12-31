namespace Merchello.Core.Payments.Models;

/// <summary>
/// Why an order must not be charged by a payment link.
/// </summary>
public enum PaymentLinkHoldReason
{
    /// <summary>A payment was started only just now.</summary>
    InProgress = 0,

    /// <summary>A payment has had no clear result for a while.</summary>
    Unconfirmed = 10,

    /// <summary>The gateway took money that does not fit the order.</summary>
    NeedsCheck = 20,

    /// <summary>A cancelled order of the same basket was paid.</summary>
    PaidElsewhere = 30
}
