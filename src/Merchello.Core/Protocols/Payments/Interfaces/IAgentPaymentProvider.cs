using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Protocols.Payments.Interfaces;

/// <summary>
/// Optional interface for a payment provider that takes payments from AI agents (UCP).
/// Without it, only methods with a plain form (direct form, no invoice needed before the payment) are offered to agents.
/// Every other method needs the shopper on a page of the shop or of the gateway.
/// </summary>
public interface IAgentPaymentProvider : IPaymentProvider
{
    /// <summary>
    /// True when <see cref="IPaymentProvider.ProcessPaymentAsync"/> can take the full payment from the credential that an
    /// agent sends when it completes the checkout: no payment session made before, no redirect, no extra step for the shopper.
    /// </summary>
    /// <param name="methodAlias">The payment method alias, e.g. "cards".</param>
    bool CanTakeAgentPayment(string methodAlias);
}
