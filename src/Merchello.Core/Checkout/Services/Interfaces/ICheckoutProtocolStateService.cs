using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Protocols.Models;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Projects checkout basket and session state into protocol-facing session snapshots (e.g. UCP).
/// </summary>
public interface ICheckoutProtocolStateService
{
    /// <summary>
    /// Builds the protocol-agnostic checkout session state for a basket.
    /// </summary>
    Task<CheckoutSessionState?> GetSessionStateAsync(
        GetSessionStateParameters parameters,
        CancellationToken cancellationToken = default);
}
