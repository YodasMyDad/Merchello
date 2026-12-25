using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// Parameters for charging a saved payment method.
/// </summary>
public class ChargeSavedMethodParameters
{
    /// <summary>
    /// The invoice ID this charge is for.
    /// </summary>
    public required Guid InvoiceId { get; init; }

    /// <summary>
    /// The saved payment method ID.
    /// </summary>
    public required Guid SavedPaymentMethodId { get; init; }

    /// <summary>
    /// The amount to charge. If null, uses the invoice balance due.
    /// </summary>
    public decimal? Amount { get; init; }

    /// <summary>
    /// Description for the charge.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// Idempotency key to prevent duplicate charges.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Whether the server made up <see cref="IdempotencyKey"/>. After a decline the shopper then pays again with the same key.
    /// </summary>
    internal bool IsServerKey { get; init; }

    /// <summary>
    /// When true, allows charging an invoice that is already marked as paid
    /// (for example, post-purchase upsell add-on charges before the invoice edit is persisted).
    /// </summary>
    public bool AllowAlreadyPaidInvoice { get; init; }

    /// <summary>
    /// When true, records the completed payment via <see cref="Interfaces.IPaymentService.RecordPaymentAsync"/>
    /// before releasing the per-invoice payment lock, closing any concurrency window between gateway charge
    /// and local payment persistence.
    /// </summary>
    public bool RecordPaymentInsideLock { get; init; }

    /// <summary>
    /// Optional fallback transaction ID to use when <see cref="RecordPaymentInsideLock"/> is true
    /// and the payment provider returns an empty transaction ID.
    /// </summary>
    public string? FallbackTransactionId { get; init; }

    /// <summary>
    /// Optional payment record description to use when <see cref="RecordPaymentInsideLock"/> is true.
    /// </summary>
    public string? PaymentRecordDescription { get; init; }

    /// <summary>
    /// Optional callback invoked when <see cref="RecordPaymentInsideLock"/> persists the payment inside
    /// the per-invoice lock, delivering the resulting <see cref="CrudResult{T}"/> to the caller.
    /// </summary>
    public Action<CrudResult<Payment>>? OnPaymentRecorded { get; init; }

    /// <summary>
    /// Optional provider payment intent/transaction ID confirmed on-session after a 3DS / SCA RequiresAction challenge.
    /// </summary>
    public string? ConfirmedPaymentIntentId { get; init; }
}
