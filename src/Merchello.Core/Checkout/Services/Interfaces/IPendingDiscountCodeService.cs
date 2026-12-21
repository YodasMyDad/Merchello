using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Manages store-scoped pending shareable discount codes captured via <c>/discount/{code}</c>
/// or <c>?discount=</c> links so codes auto-apply even when the shopper's basket is initially empty.
/// </summary>
public interface IPendingDiscountCodeService
{
    /// <summary>
    /// Persists a normalized pending discount code in a signed, store-partitioned HttpOnly cookie
    /// and caches it for the current HTTP request.
    /// </summary>
    bool SetPendingCode(string? code);

    /// <summary>
    /// Returns the currently active pending discount code for the active store, or null if absent/expired.
    /// </summary>
    string? GetPendingCode();

    /// <summary>
    /// Clears any pending discount code cookie and request-scoped cache entry for the active store.
    /// </summary>
    void ClearPendingCode();

    /// <summary>
    /// Attempts to apply the current pending discount code (if any) to the provided non-empty basket.
    /// Persists the basket on success and clears the pending code when applied or permanently invalid,
    /// while preserving the pending code when the basket does not yet meet minimum/item requirements.
    /// </summary>
    Task<Basket?> TryApplyPendingCodeToBasketAsync(
        Basket basket,
        string? countryCode = null,
        CancellationToken cancellationToken = default);
}
