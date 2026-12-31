using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Payments that the shopper's browser confirms at the gateway without the server, such as Stripe's Payment Element and
/// its wallets. See "Payments confirmed in the browser" in docs/internal/subsystems/checkout-and-payments.md.
/// </summary>
internal sealed partial class PaymentAttemptLedger
{
    /// <summary>
    /// Lets one browser tab confirm a payment. A payment that another tab was allowed to confirm is cancelled at the gateway
    /// first. When that is too late, the other payment may be charged, and this one is refused.
    /// </summary>
    /// <param name="invoiceId">The invoice of the payment.</param>
    /// <param name="providerAlias">The gateway.</param>
    /// <param name="paymentId">The gateway's ID of the payment, with which it can be cancelled.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Why the browser must not confirm the payment, or null.</returns>
    internal async Task<PaymentResult?> AllowInBrowserAsync(
        Guid invoiceId,
        string providerAlias,
        string paymentId,
        CancellationToken cancellationToken) =>
        (await StartAsync(
            new PaymentAttemptRequest
            {
                InvoiceId = invoiceId,
                ProviderAlias = providerAlias,
                Key = GetBrowserKey(providerAlias, paymentId),
                References = [paymentId],
                IsConfirmedInBrowser = true
            },
            cancellationToken)).Refusal;

    /// <summary>
    /// Finds a payment that <see cref="AllowInBrowserAsync"/> allowed.
    /// </summary>
    internal static PaymentAttempt? FindInBrowser(Invoice invoice, string providerAlias, string paymentId) =>
        PaymentAttempts.Find(invoice, GetBrowserKey(providerAlias, paymentId));

    /// <summary>
    /// Saves what became of a payment that the gateway took for an order that could not be finished.
    /// </summary>
    /// <param name="invoiceId">The invoice of the payment.</param>
    /// <param name="providerAlias">The gateway.</param>
    /// <param name="paymentId">The gateway's ID of the payment.</param>
    /// <param name="isGivenBack">
    /// False when the gateway did not confirm that the shopper has the money back. The order then waits, and staff get a note.
    /// </param>
    internal async Task SettleUnfinishedAsync(Guid invoiceId, string providerAlias, string paymentId, bool isGivenBack)
    {
        if (!isGivenBack)
        {
            await UpdateAsync(invoiceId, providerAlias, invoice =>
            {
                var nowUtc = DateTime.UtcNow;
                var attempt = PaymentAttempts.FindNamed(invoice, [paymentId]) ?? new PaymentAttempt
                {
                    Key = GetBrowserKey(providerAlias, paymentId),
                    ProviderAlias = providerAlias,
                    GatewayInvoiceId = invoiceId,
                    State = PaymentAttemptState.Sent,
                    SentUtc = nowUtc,
                    IsServerKey = true
                };
                PaymentAttempts.Save(invoice, attempt with { State = PaymentAttemptState.Unknown, TransactionId = paymentId, IsReleased = false });
                InFlightPayment.Mark(invoice, providerAlias, paymentId, nowUtc);
                AddNote(
                    invoice,
                    $"{providerAlias} took payment {paymentId}, but the order could not be finished, and giving the money back failed. " +
                    $"Look the payment up in {providerAlias}: refund it there, or record it here if this order should go ahead.",
                    nowUtc);
            });
            return;
        }

        await UpdateAsync(invoiceId, providerAlias, invoice =>
        {
            if (PaymentAttempts.MarkFailed(invoice, null, paymentId) && !PaymentAttempts.HasOpen(invoice))
            {
                InFlightPayment.Clear(invoice);
            }

            AddNote(
                invoice,
                $"{providerAlias} took payment {paymentId}, but the order could not be finished. The customer got the money back.",
                DateTime.UtcNow);
        });
    }

    private static string GetBrowserKey(string providerAlias, string paymentId) =>
        PaymentAttempts.GetDerivedKey(providerAlias.Trim().ToLowerInvariant(), paymentId.Trim());
}
