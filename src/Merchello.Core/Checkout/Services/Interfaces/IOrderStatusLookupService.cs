using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Generates and validates persistent HMAC-signed guest order status URLs and serves
/// rate-limited Order # + Email guest order lookups.
/// </summary>
public interface IOrderStatusLookupService
{
    /// <summary>
    /// Creates a persistent URL-safe HMAC token bound to the invoice's ID, invoice number,
    /// billing email, and creation timestamp. Automatically invalidates if the invoice is GDPR-erased.
    /// </summary>
    Task<string> GenerateOrderStatusTokenAsync(
        Invoice invoice,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Builds the persistent signed order status URL (<c>/checkout/order-status/{token}</c>),
    /// honoring multi-store prefixes when <paramref name="storeWebsiteUrl"/> is supplied or resolved from store settings.
    /// </summary>
    Task<string> BuildOrderStatusUrlAsync(
        Invoice invoice,
        string? storeWebsiteUrl = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates a signed order status token in constant time and returns the live customer-safe
    /// order status view, or null if invalid, deleted, cross-store, or GDPR-anonymized.
    /// </summary>
    Task<OrderStatusViewDto?> GetOrderStatusByTokenAsync(
        string token,
        string? storeWebsiteUrl = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a store-scoped order by order/invoice number and matching email address.
    /// Returns null for both missing order numbers and mismatched emails (no existence oracle).
    /// </summary>
    Task<(OrderStatusViewDto? Order, string? Token, string? OrderStatusUrl)> LookupOrderAsync(
        string orderNumber,
        string email,
        string? storeWebsiteUrl = null,
        CancellationToken cancellationToken = default);
}
