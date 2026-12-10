using Merchello.Core.Locality.Models;

namespace Merchello.Core.Tax.Providers.Models;

/// <summary>
/// Request model for recording a full or partial refund/reversal against an existing tax transaction.
/// </summary>
public class TaxTransactionRefundRequest
{
    /// <summary>
    /// Merchello invoice identifier.
    /// </summary>
    public required Guid InvoiceId { get; init; }

    /// <summary>
    /// Unique invoice reference number.
    /// </summary>
    public required string InvoiceNumber { get; init; }

    /// <summary>
    /// Original provider transaction identifier to refund/reverse.
    /// </summary>
    public required string OriginalTransactionId { get; init; }

    /// <summary>
    /// Deterministic unique reference for this refund transaction (used for provider idempotency).
    /// </summary>
    public required string RefundReference { get; init; }

    /// <summary>
    /// UTC timestamp of the refund.
    /// </summary>
    public DateTime RefundDateUtc { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// ISO 4217 currency code of the refund.
    /// </summary>
    public required string CurrencyCode { get; init; }

    /// <summary>
    /// Total positive monetary amount being refunded (inclusive of tax).
    /// </summary>
    public required decimal RefundAmount { get; init; }

    /// <summary>
    /// Original invoice total (inclusive of tax) used to compute proportional refund ratio when partial.
    /// </summary>
    public decimal OriginalInvoiceTotal { get; init; }

    /// <summary>
    /// Optional provider-covered original transaction total (excluding gift cards, payment fees,
    /// and post-tax adjusters not sent to the tax provider). When set, partial reversals are capped
    /// and proportioned against this provider-covered amount instead of the full invoice total.
    /// </summary>
    public decimal? ProviderCoveredTotal { get; init; }

    /// <summary>
    /// True when one or more prior refunds have already been recorded against the original transaction.
    /// Prevents promoting subsequent partial reversals to full reversals on providers that disallow it.
    /// </summary>
    public bool HasPriorRefunds { get; init; }

    /// <summary>
    /// Proportional or explicit tax amount included in the refund (positive value).
    /// </summary>
    public decimal RefundTaxAmount { get; init; }

    /// <summary>
    /// Proportional or explicit shipping amount included in the refund (positive value).
    /// </summary>
    public decimal RefundShippingAmount { get; init; }

    /// <summary>
    /// True when the refund reverses the entire remaining invoice balance.
    /// </summary>
    public bool IsFullRefund { get; init; }

    /// <summary>
    /// Destination shipping address for providers that require address context on refund records.
    /// </summary>
    public Address? ShippingAddress { get; init; }

    /// <summary>
    /// Optional warehouse/store ship-from origin address.
    /// </summary>
    public Address? OriginAddress { get; init; }

    /// <summary>
    /// Optional customer identifier.
    /// </summary>
    public Guid? CustomerId { get; init; }

    /// <summary>
    /// Optional refund reason.
    /// </summary>
    public string? Reason { get; init; }
}
