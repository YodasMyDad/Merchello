using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Checkout-only invoice operations that protect payments which are still in flight. Companion to
/// <see cref="IInvoiceService"/>, implemented by the same service, so custom implementations keep compiling.
/// </summary>
public interface ICheckoutInvoiceService
{
    /// <summary>
    /// Explains why this basket must not be charged or checked out again yet: an earlier payment is still being
    /// confirmed, or the store holds money for an order that was cancelled. Returns null when checkout can continue.
    /// </summary>
    Task<PaymentHold?> GetPaymentHoldAsync(Guid basketId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether it is certain that nothing was charged for this basket and nothing can still be. Unlike
    /// <see cref="GetPaymentHoldAsync"/> it does not matter how long ago a payment without an answer was started.
    /// </summary>
    /// <param name="basketId">The basket.</param>
    /// <param name="noInvoiceSinceUtc">When set, an invoice that was made since then also makes it uncertain.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<bool> HasNoPaymentAsync(Guid basketId, DateTime? noInvoiceSinceUtc = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Lets a shopper pay again although an earlier payment was never confirmed, and leaves a staff note. Does nothing
    /// while <see cref="PaymentHold.CanPayAnotherWay"/> is false. Money that still arrives is recorded as usual.
    /// </summary>
    /// <returns>The hold that remains, or null when the basket can be paid.</returns>
    Task<PaymentHold?> ReleasePaymentHoldAsync(Guid basketId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same as <see cref="ReleasePaymentHoldAsync"/>, for an invoice that is paid by its own ID and may have no
    /// basket. The other invoices of its basket, if it has one, are included.
    /// </summary>
    Task<PaymentHold?> ReleaseInvoicePaymentHoldAsync(Guid invoiceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The idempotency keys of payments that may still be charged. Paying again must send the same key, so that the
    /// gateway is asked about that payment and does not charge a second one.
    /// </summary>
    Task<List<string>> GetOpenPaymentKeysAsync(Guid? basketId, Guid? invoiceId, CancellationToken cancellationToken = default) =>
        Task.FromResult<List<string>>([]);

    /// <summary>
    /// Records that a payment session was opened for the invoice, so a failure of an earlier session no longer applies.
    /// </summary>
    /// <param name="invoiceId">The invoice being paid.</param>
    /// <param name="providerAlias">The payment provider the session belongs to.</param>
    /// <param name="sessionId">The provider's session reference.</param>
    /// <param name="extendedData">Values to save on the invoice in the same write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task StartPaymentSessionAsync(
        Guid invoiceId,
        string? providerAlias,
        string? sessionId,
        IReadOnlyDictionary<string, string>? extendedData = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the shopper is about to pay with the session they already have, so an earlier failure of the same
    /// session no longer applies. The unpaid invoice also takes the addresses as they are now, so a corrected name,
    /// street or phone number is on the order. Call it only when the price and the delivery are unchanged.
    /// </summary>
    Task BeginPaymentAttemptAsync(
        Guid invoiceId,
        Address billingAddress,
        Address shippingAddress,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Settles a shopper's return from a gateway that gave no answer: the payment is marked as in flight, unless the
    /// gateway already reported that it failed. The check and the write are atomic, so it does not matter whether the
    /// shopper or the gateway's webhook arrives first.
    /// </summary>
    /// <returns>True when the payment may still arrive, false when it is known to have failed.</returns>
    Task<bool> ResolveReturnedPaymentAsync(Guid invoiceId, string? providerAlias, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the gateway called the payment failed when the shopper returned, so they can pay again at once. A
    /// failure of an older session says nothing about the payment that is in flight now, and leaves it alone.
    /// </summary>
    Task RecordFailedReturnAsync(
        Guid invoiceId,
        string? providerAlias,
        string? transactionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends the notifications of a paid order that were held back until it was paid, once.
    /// </summary>
    /// <returns>
    /// False when they could not be sent. Then the next call tries again. True also when there was nothing to send, or when
    /// the caller keeps the order locked: they are sent after that, and a failure is only logged.
    /// </returns>
    Task<bool> TryPublishDeferredInvoiceNotificationsAsync(Guid invoiceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears the in-flight payment because the shopper abandoned it, so they can check out again.
    /// </summary>
    Task AbandonPaymentAsync(Guid invoiceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels an abandoned checkout invoice, unless it has been paid or has a payment in flight. The check and the
    /// cancellation are atomic, so a payment confirmed at the same moment is never cancelled underneath.
    /// </summary>
    /// <returns>True when the invoice was cancelled, false when it was kept.</returns>
    Task<CrudResult<bool>> CancelUnpaidInvoiceAsync(Guid invoiceId, string reason, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a purchase order for this billing email needs a sign-in, because the address belongs to a customer with an
    /// account or with payment terms. Anybody can type an email address, so it does not prove who orders.
    /// </summary>
    Task<bool> NeedsSignInForPurchaseOrderAsync(string? billingEmail, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    /// <summary>
    /// Creates an invoice from a basket while holding a cross-node database credit lock for
    /// <paramref name="creditLimitCustomerId"/> and re-checking the live credit limit inside the commit transaction.
    /// </summary>
    Task<CrudResult<Invoice>> CreateOrderFromBasketWithCreditLimitAsync(
        Basket basket,
        CheckoutSession checkoutSession,
        Guid creditLimitCustomerId,
        InvoiceSource? source = null,
        CancellationToken cancellationToken = default,
        string? purchaseOrder = null,
        bool suppressNotifications = false) =>
        this is IInvoiceService invoiceService
            ? invoiceService.CreateOrderFromBasketAsync(
                basket,
                checkoutSession,
                source,
                cancellationToken,
                purchaseOrder,
                suppressNotifications)
            : Task.FromResult(new CrudResult<Invoice>());

    /// <summary>
    /// Sets the purchase order number on an existing unpaid invoice while holding a cross-node database credit lock
    /// for <paramref name="creditLimitCustomerId"/> and verifying the live credit limit inside the commit transaction.
    /// </summary>
    Task<CrudResult<string?>> SetPurchaseOrderWithCreditLimitAsync(
        Guid invoiceId,
        string purchaseOrder,
        Guid creditLimitCustomerId,
        Guid? basketId = null,
        CancellationToken cancellationToken = default) =>
        this is IInvoiceService invoiceService
            ? invoiceService.UpdatePurchaseOrderAsync(invoiceId, purchaseOrder, cancellationToken)
            : Task.FromResult(new CrudResult<string?>());
}
