using Merchello.Core.Checkout.Dtos;

namespace Merchello.Services;

/// <summary>
/// Assembles the canonical checkout state snapshot used by the checkout frontend and API.
/// </summary>
public interface ICheckoutStateService
{
    /// <summary>
    /// Builds a read-safe, versioned checkout state snapshot for the current storefront basket.
    /// </summary>
    Task<CheckoutStateDto> GetCheckoutStateAsync(
        GetCheckoutStateParameters parameters,
        CancellationToken ct = default);
}
