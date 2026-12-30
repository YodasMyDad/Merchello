using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Payments.Services.Interfaces;

/// <summary>
/// Service for handling payment operations.
/// </summary>
public interface IPaymentService
{
    /// <summary>
    /// Create a payment session for an invoice using a specific provider.
    /// Returns what the frontend needs to render the payment UI (redirect URL, client token, or form fields).
    /// </summary>
    /// <param name="parameters">The payment session parameters.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Session result containing what the frontend needs for the payment flow.</returns>
    Task<PaymentSessionResult> CreatePaymentSessionAsync(
        CreatePaymentSessionParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Process a payment after client-side interaction (redirect return, token submission, or form submission).
    /// </summary>
    /// <param name="request">The payment processing request with tokens/form data.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result of the payment processing.</returns>
    Task<CrudResult<Payment>> ProcessPaymentAsync(
        ProcessPaymentRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Record a successful payment (typically called from webhook or return URL handler).
    /// </summary>
    /// <param name="parameters">The payment recording parameters.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result containing the created payment record.</returns>
    Task<CrudResult<Payment>> RecordPaymentAsync(
        RecordPaymentParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Process a refund for an existing payment.
    /// </summary>
    /// <param name="parameters">Parameters for the refund.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result containing the refund payment record (negative amount).</returns>
    Task<CrudResult<Payment>> ProcessRefundAsync(
        ProcessRefundParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Preview a refund calculation without processing it.
    /// Returns the calculated refund amount and provider capabilities.
    /// </summary>
    /// <param name="parameters">Parameters for the refund preview.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result containing the refund preview details.</returns>
    Task<CrudResult<RefundPreviewDto>> PreviewRefundAsync(
        PreviewRefundParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get all payments for an invoice.
    /// </summary>
    /// <param name="invoiceId">The invoice ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>All payments including refunds for the invoice.</returns>
    Task<IEnumerable<Payment>> GetPaymentsForInvoiceAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a payment by ID.
    /// </summary>
    /// <param name="paymentId">The payment ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The payment, or null if not found.</returns>
    Task<Payment?> GetPaymentAsync(
        Guid paymentId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get the refund of a payment that was made with an idempotency key.
    /// </summary>
    /// <param name="paymentId">The original payment ID.</param>
    /// <param name="idempotencyKey">The key that was sent with the refund.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The refund, or null if no refund of this payment has the key.</returns>
    Task<Payment?> GetRefundByIdempotencyKeyAsync(
        Guid paymentId,
        string idempotencyKey,
        CancellationToken cancellationToken = default) => Task.FromResult<Payment?>(null);

    /// <summary>
    /// Get a payment by transaction ID.
    /// </summary>
    /// <param name="transactionId">The provider transaction ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The payment, or null if not found.</returns>
    Task<Payment?> GetPaymentByTransactionIdAsync(
        string transactionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Calculate the payment status for an invoice.
    /// </summary>
    /// <param name="invoiceId">The invoice ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The calculated payment status.</returns>
    Task<InvoicePaymentStatus> GetInvoicePaymentStatusAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Calculate payment status details from a list of payments.
    /// This is the single source of truth for payment status calculations.
    /// Use this when you already have payments loaded.
    /// Supports both single-currency and multi-currency scenarios via optional parameters.
    /// </summary>
    /// <param name="parameters">Parameters for calculating payment status.</param>
    /// <returns>Full payment status details including totals and balance.</returns>
    PaymentStatusDetails CalculatePaymentStatus(CalculatePaymentStatusParameters parameters);

    /// <summary>
    /// Record a manual/offline payment (for backoffice use).
    /// </summary>
    /// <param name="parameters">The manual payment parameters.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result containing the created payment record.</returns>
    Task<CrudResult<Payment>> RecordManualPaymentAsync(
        RecordManualPaymentParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Record a manual refund (for backoffice use when provider refund already processed externally).
    /// </summary>
    /// <param name="parameters">Parameters for the manual refund.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result containing the refund payment record.</returns>
    Task<CrudResult<Payment>> RecordManualRefundAsync(
        RecordManualRefundParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Mark multiple invoices as paid in a single batch operation.
    /// Creates one payment per invoice for its outstanding balance.
    /// Used for recording offline payments received (bank transfers, cheques, etc.).
    /// </summary>
    /// <param name="parameters">Batch payment parameters including invoice IDs and payment details.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Result containing list of created payments, or errors if any invoices failed.</returns>
    Task<CrudResult<List<Payment>>> BatchMarkAsPaidAsync(
        BatchMarkAsPaidParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Capture an authorized payment (full or partial) via its payment provider or locally as a manual capture.
    /// </summary>
    Task<CrudResult<Payment>> CapturePaymentAsync(
        CapturePaymentParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Void/release an authorized payment prior to capture via its payment provider or locally.
    /// </summary>
    Task<CrudResult<Payment>> VoidAuthorizationAsync(
        VoidPaymentParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reconcile an inbound refund webhook from a payment provider (idempotently records refunds initiated externally).
    /// </summary>
    Task<CrudResult<Payment?>> RecordWebhookRefundAsync(
        RecordWebhookRefundParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reconcile an inbound webhook reporting that a previously recorded refund failed, so the refund no longer
    /// counts against the invoice and can be reissued.
    /// </summary>
    Task<CrudResult<Payment?>> RecordWebhookRefundFailureAsync(
        RecordWebhookRefundFailureParameters parameters,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CrudResult<Payment?>());

    /// <summary>
    /// Reconcile an inbound dispute/chargeback opened or resolved webhook from a payment provider.
    /// </summary>
    Task<CrudResult<Payment?>> RecordPaymentDisputeAsync(
        RecordPaymentDisputeParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Manually resolves an open payment dispute (won or lost) or reverses a lost chargeback (won on appeal)
    /// from the Backoffice when a payment provider does not emit a closing webhook (e.g., Quickpay or WorldPay).
    /// </summary>
    Task<CrudResult<Payment?>> ResolvePaymentDisputeManuallyAsync(
        ResolvePaymentDisputeParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Payment?>();
        result.AddErrorMessage("Manual dispute resolution is not supported by this payment service implementation.");
        return Task.FromResult(result);
    }

    /// <summary>
    /// Reconcile an inbound payment failure or cancellation webhook from a payment provider.
    /// </summary>
    Task<CrudResult<Payment?>> RecordPaymentFailureAsync(
        RecordPaymentFailureParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records pending asynchronous payment metadata on an invoice so unpaid-invoice expiration
    /// defers cancellation while external funds (e.g., PayPal eCheck, SEPA, ACH) are in flight.
    /// </summary>
    Task MarkInvoicePendingPaymentAsync(
        Guid invoiceId,
        string providerAlias,
        string? transactionId,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// Records that a payment attempt ended without a verdict from the gateway, so the shopper may have been charged.
    /// Defers unpaid-invoice expiration like <see cref="MarkInvoicePendingPaymentAsync"/> and leaves a staff note.
    /// </summary>
    Task MarkInvoicePaymentUnconfirmedAsync(
        Guid invoiceId,
        string providerAlias,
        CancellationToken cancellationToken = default) =>
        MarkInvoicePendingPaymentAsync(invoiceId, providerAlias, transactionId: null, cancellationToken);

    /// <summary>
    /// As <see cref="MarkInvoicePaymentUnconfirmedAsync(Guid, string, CancellationToken)"/>, but does nothing when the
    /// gateway reported this attempt as failed while it was running.
    /// </summary>
    Task MarkInvoicePaymentUnconfirmedAsync(
        Guid invoiceId,
        string providerAlias,
        DateTime attemptStartedUtc,
        CancellationToken cancellationToken = default) =>
        MarkInvoicePaymentUnconfirmedAsync(invoiceId, providerAlias, cancellationToken);

    /// <summary>
    /// As <see cref="MarkInvoicePaymentUnconfirmedAsync(Guid, string, DateTime, CancellationToken)"/>, and tells staff
    /// which reference to look up. News from the gateway about another reference then leaves this payment in flight.
    /// </summary>
    Task MarkInvoicePaymentUnconfirmedAsync(
        Guid invoiceId,
        string providerAlias,
        DateTime attemptStartedUtc,
        string? gatewayReference,
        CancellationToken cancellationToken = default) =>
        MarkInvoicePaymentUnconfirmedAsync(invoiceId, providerAlias, attemptStartedUtc, cancellationToken);

    /// <summary>
    /// The open invoice of a basket on which the attempt with this idempotency key ended without a clear answer, or null.
    /// </summary>
    Task<Guid?> FindUnclearAttemptInvoiceAsync(
        Guid basketId,
        string? idempotencyKey,
        CancellationToken cancellationToken = default) => Task.FromResult<Guid?>(null);

    /// <summary>
    /// The invoice that has taken over a payment from the invoice the gateway names, because checkout replaced that
    /// invoice and the shopper then retried the same payment. Null when the gateway names the right one.
    /// </summary>
    Task<Guid?> FindCurrentInvoiceAsync(
        Guid gatewayInvoiceId,
        string gatewayReference,
        CancellationToken cancellationToken = default) => Task.FromResult<Guid?>(null);

    /// <summary>
    /// The payment that was recorded with this <see cref="RecordPaymentParameters.GatewayReference"/>, or null. Give the
    /// invoice when it is known.
    /// </summary>
    Task<Payment?> FindPaymentByGatewayReferenceAsync(
        string providerAlias,
        string gatewayReference,
        Guid? invoiceId = null,
        CancellationToken cancellationToken = default) => Task.FromResult<Payment?>(null);

    /// <summary>
    /// Saves the charge an earlier attempt with this idempotency key took but could not save, for example because the
    /// database was down. Call it before anything that can refuse a retry: the invoice may have been cancelled since.
    /// </summary>
    /// <returns>The result of saving it, or null when there is no such charge.</returns>
    Task<CrudResult<Payment>?> RecordUnrecordedChargeAsync(
        string? idempotencyKey,
        CancellationToken cancellationToken = default) => Task.FromResult<CrudResult<Payment>?>(null);

    /// <summary>
    /// Calculates the full <see cref="PaymentStatusDetails"/> (including <c>TotalAuthorized</c>
    /// and <c>BalanceDue</c>) for an invoice.
    /// </summary>
    Task<PaymentStatusDetails?> GetInvoicePaymentStatusDetailsAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default) => Task.FromResult<PaymentStatusDetails?>(null);

    /// <summary>
    /// Hydrates the invoice onto <paramref name="payment"/> and publishes <c>PaymentCreatedNotification</c>
    /// inside the invoice's resolved store scope. Used when <see cref="RecordPaymentParameters.DeferCreatedNotification"/>
    /// deferred notification publishing until after dependent invoice edits complete.
    /// </summary>
    Task PublishPaymentCreatedNotificationAsync(
        Payment payment,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
}
