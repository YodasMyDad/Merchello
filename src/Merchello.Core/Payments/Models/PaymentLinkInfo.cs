namespace Merchello.Core.Payments.Models;

/// <summary>
/// Information about a payment link for an invoice.
/// Used for API responses and UI display.
/// </summary>
public class PaymentLinkInfo
{
    /// <summary>
    /// The shareable payment URL.
    /// </summary>
    public string? PaymentUrl { get; init; }

    /// <summary>
    /// Provider's internal link ID (for deactivation).
    /// </summary>
    public string? ProviderLinkId { get; init; }

    /// <summary>
    /// The payment provider alias (e.g., "stripe", "paypal").
    /// </summary>
    public string? ProviderAlias { get; init; }

    /// <summary>
    /// Display name of the provider.
    /// </summary>
    public string? ProviderDisplayName { get; init; }

    /// <summary>
    /// When the payment link was created.
    /// </summary>
    public DateTime? CreatedAt { get; init; }

    /// <summary>
    /// Username of the staff member who created the link.
    /// </summary>
    public string? CreatedBy { get; init; }

    /// <summary>
    /// Amount the payment link was created for (in invoice currency).
    /// </summary>
    public decimal? Amount { get; init; }

    /// <summary>
    /// Currency code the payment link was created for.
    /// </summary>
    public string? CurrencyCode { get; init; }

    /// <summary>
    /// Whether the invoice has been paid.
    /// Derived from invoice payment status.
    /// </summary>
    public bool IsPaid { get; init; }

    /// <summary>
    /// Whether the invoice is cancelled.
    /// </summary>
    public bool IsCancelled { get; init; }

    /// <summary>
    /// Whether the invoice has been fully refunded.
    /// </summary>
    public bool IsRefunded { get; init; }

    /// <summary>
    /// The only money that was refunded is money that staff could not match to a payment and gave back, so the customer
    /// can still pay.
    /// </summary>
    public bool CanBePaidAgain { get; init; }

    /// <summary>
    /// Whether the invoice has a lost chargeback.
    /// </summary>
    public bool IsChargedBack { get; init; }

    /// <summary>
    /// Whether the current invoice balance differs from the amount locked into this payment link.
    /// </summary>
    public bool IsAmountStale { get; init; }

    /// <summary>
    /// Why no link can be made now, or null.
    /// </summary>
    public PaymentLinkHold? PaymentHold { get; init; }

    /// <summary>
    /// The links that Merchello could not close at the gateway. The customer can still pay with them.
    /// </summary>
    public IReadOnlyList<LivePaymentLink> StillLiveLinks { get; init; } = [];

    /// <summary>
    /// Whether there is an active payment link.
    /// </summary>
    public bool HasActiveLink => !string.IsNullOrEmpty(PaymentUrl) && !IsPaid && !IsCancelled && !IsRefunded && !IsChargedBack;
}
