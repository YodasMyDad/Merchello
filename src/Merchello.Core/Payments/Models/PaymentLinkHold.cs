namespace Merchello.Core.Payments.Models;

/// <summary>
/// Why no payment link can be made: a payment for the order may still come through, or already has.
/// </summary>
public class PaymentLinkHold
{
    /// <summary>Identifies the payments behind this hold. It changes when anything about them changes.</summary>
    public required string HoldId { get; init; }

    /// <summary>What is wrong.</summary>
    public required PaymentLinkHoldReason Reason { get; init; }

    /// <summary>The payment provider of the payment.</summary>
    public string? ProviderAlias { get; init; }

    /// <summary>The invoice the payment belongs to. A basket can have several.</summary>
    public string? InvoiceNumber { get; init; }

    /// <summary>Explains it to staff, in English.</summary>
    public required string Message { get; init; }

    /// <summary>
    /// True when staff may allow another payment, after they have looked at the payment provider.
    /// </summary>
    public bool CanAllowAnotherPayment => Reason == PaymentLinkHoldReason.Unconfirmed;
}
