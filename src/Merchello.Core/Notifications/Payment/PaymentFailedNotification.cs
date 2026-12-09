using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Payment;

/// <summary>
/// Published when an asynchronous payment failure or cancellation is reported by a payment provider webhook.
/// </summary>
public class PaymentFailedNotification(
    Guid? invoiceId,
    string providerAlias,
    string? transactionId,
    bool isCancelled,
    string? reason = null,
    decimal? amount = null,
    string? currencyCode = null,
    Accounting.Models.Invoice? invoice = null) : MerchelloNotification
{
    /// <summary>
    /// Gets the invoice ID if resolved.
    /// </summary>
    public Guid? InvoiceId { get; } = invoiceId;

    /// <summary>
    /// Gets the hydrated invoice, when available (for email templates and tokens).
    /// </summary>
    public Accounting.Models.Invoice? Invoice { get; } = invoice;

    /// <summary>
    /// Gets the payment provider alias.
    /// </summary>
    public string ProviderAlias { get; } = providerAlias;

    /// <summary>
    /// Gets the provider transaction ID.
    /// </summary>
    public string? TransactionId { get; } = transactionId;

    /// <summary>
    /// Gets whether the event was a cancellation rather than a failure/decline.
    /// </summary>
    public bool IsCancelled { get; } = isCancelled;

    /// <summary>
    /// Gets the optional failure or cancellation reason.
    /// </summary>
    public string? Reason { get; } = reason;

    /// <summary>
    /// Gets the optional amount associated with the failed payment.
    /// </summary>
    public decimal? Amount { get; } = amount;

    /// <summary>
    /// Gets the optional currency code.
    /// </summary>
    public string? CurrencyCode { get; } = currencyCode;
}
