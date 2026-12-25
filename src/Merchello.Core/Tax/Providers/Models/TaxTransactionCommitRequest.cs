using Merchello.Core.Locality.Models;

namespace Merchello.Core.Tax.Providers.Models;

/// <summary>
/// Request model for committing or recording a finalized tax transaction once an invoice is paid.
/// </summary>
public class TaxTransactionCommitRequest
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
    /// Provider transaction or calculation ID returned during authoritative calculation, if any.
    /// </summary>
    public string? TransactionId { get; init; }

    /// <summary>
    /// ISO 4217 currency code of the invoice.
    /// </summary>
    public required string CurrencyCode { get; init; }

    /// <summary>
    /// UTC timestamp when the invoice was created or settled.
    /// </summary>
    public DateTime TransactionDateUtc { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// Net product/item subtotal (excluding tax and shipping).
    /// </summary>
    public decimal SubTotal { get; init; }

    /// <summary>
    /// Net shipping amount (excluding shipping tax).
    /// </summary>
    public decimal ShippingAmount { get; init; }

    /// <summary>
    /// Total tax collected on the invoice (items + shipping).
    /// </summary>
    public decimal TotalTax { get; init; }

    /// <summary>
    /// Destination shipping address (falls back to billing address for digital orders).
    /// </summary>
    public required Address ShippingAddress { get; init; }

    /// <summary>
    /// Optional billing address.
    /// </summary>
    public Address? BillingAddress { get; init; }

    /// <summary>
    /// Optional warehouse/store ship-from origin address.
    /// </summary>
    public Address? OriginAddress { get; init; }

    /// <summary>
    /// Optional customer identifier.
    /// </summary>
    public Guid? CustomerId { get; init; }

    /// <summary>
    /// Optional customer email address.
    /// </summary>
    public string? CustomerEmail { get; init; }

    /// <summary>
    /// Whether the invoice is tax exempt.
    /// </summary>
    public bool IsTaxExempt { get; init; }

    /// <summary>
    /// Optional exemption certificate or VAT/GST business ID.
    /// </summary>
    public string? TaxExemptionNumber { get; init; }

    /// <summary>
    /// Line items included in the invoice.
    /// </summary>
    public List<TaxTransactionLifecycleLineItem> LineItems { get; init; } = [];

    /// <summary>
    /// True when Merchello charged the tax without asking the provider, as for a subscription renewal. The provider has no
    /// calculation of the sale then, so <see cref="TransactionId"/> can be empty. Record the sale with the amounts of this
    /// request, and return in <see cref="TaxTransactionLifecycleResult.ProviderTax"/> what the provider works out itself.
    /// </summary>
    public bool IsTaxCollectedWithoutProvider { get; init; }

    /// <summary>
    /// The address that decides the tax when that is not <see cref="ShippingAddress"/>: the store taxes by where goods are
    /// sent from. Only set when <see cref="IsTaxCollectedWithoutProvider"/> is true.
    /// </summary>
    public Address? TaxAddress { get; init; }

    /// <summary>
    /// Optional provider-specific extended data (for example <c>taxjar:exemption_type</c>).
    /// </summary>
    public Dictionary<string, string>? ExtendedData { get; init; }
}
