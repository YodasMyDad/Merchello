namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Payment link information returned from the API.
/// </summary>
public class PaymentLinkInfoDto
{
    /// <summary>
    /// The shareable payment URL.
    /// </summary>
    public string? PaymentUrl { get; init; }

    /// <summary>
    /// Provider alias that created this link.
    /// </summary>
    public string? ProviderAlias { get; init; }

    /// <summary>
    /// Display name of the provider.
    /// </summary>
    public string? ProviderDisplayName { get; init; }

    /// <summary>
    /// When the link was created.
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
    /// Whether the invoice has a lost chargeback.
    /// </summary>
    public bool IsChargedBack { get; init; }

    /// <summary>
    /// Whether the current invoice balance differs from the amount locked into this link.
    /// </summary>
    public bool IsAmountStale { get; init; }

    /// <summary>
    /// Whether there is an active (unpaid, non-cancelled) payment link.
    /// </summary>
    public bool HasActiveLink { get; init; }
}
