using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Providers.Interfaces;

/// <summary>
/// Companion capability interface for payment providers that can change the "save this payment method" choice on a
/// payment session that already exists, instead of needing a new session. The checkout uses it so ticking the box
/// after the card has been typed does not reload the provider's form (and wipe the card).
/// Keeps <see cref="IPaymentProvider"/> 100% non-breaking for third-party providers; providers without it keep the
/// existing behaviour (the checkout creates a fresh session). Implemented by Stripe.
/// </summary>
public interface IPaymentSessionVaultUpdateProvider
{
    /// <summary>
    /// Applies the save-payment-method choice to an existing, not yet confirmed payment session.
    /// Implementations MUST verify the session belongs to <see cref="PaymentSessionVaultUpdateRequest.InvoiceId"/>.
    /// </summary>
    Task<PaymentSessionVaultUpdateResult> UpdatePaymentSessionVaultAsync(
        PaymentSessionVaultUpdateRequest request,
        CancellationToken cancellationToken = default);
}
