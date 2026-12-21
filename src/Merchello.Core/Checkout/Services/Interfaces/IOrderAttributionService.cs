using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Captures, persists (via signed store-scoped cookie), and applies marketing attribution
/// (UTMs, click ID, external referrer, and landing page) onto storefront baskets.
/// </summary>
public interface IOrderAttributionService
{
    /// <summary>
    /// Gets the active attribution for the current HTTP request (from per-request cache or store-scoped cookie).
    /// Returns null when running outside an HTTP request or when no attribution has been captured.
    /// </summary>
    OrderAttributionData? GetCurrentAttribution();

    /// <summary>
    /// Inspects the current HTTP request's query string, Referer header, and landing path,
    /// updating the signed store-scoped attribution cookie using last-non-direct-touch semantics.
    /// Returns true if attribution was captured or updated.
    /// </summary>
    bool CaptureFromHttpContext();

    /// <summary>
    /// Explicitly stores attribution data in the current HTTP context and signed store-scoped cookie.
    /// Returns true if persisted.
    /// </summary>
    bool SetAttribution(OrderAttributionData attribution);

    /// <summary>
    /// Clears any attribution stored in the current HTTP context and cookie.
    /// </summary>
    void ClearAttribution();

    /// <summary>
    /// Applies the current HTTP request's attribution onto the supplied basket without clobbering
    /// existing campaign attribution with bare direct visits. Returns true if any field changed.
    /// </summary>
    bool ApplyToBasket(Basket basket);
}
