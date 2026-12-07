namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Service responsible for purging expired anonymous baskets while preserving baskets referenced
/// by active abandoned checkout recovery windows or live unpaid checkout invoices.
/// </summary>
public interface IBasketCleanupService
{
    /// <summary>
    /// Deletes anonymous baskets older than <paramref name="maxAge"/> that are not referenced
    /// by active abandoned checkouts or live unpaid checkout invoices.
    /// </summary>
    /// <param name="maxAge">Maximum inactivity age since <c>DateUpdated</c> before deletion.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of anonymous baskets deleted.</returns>
    Task<int> CleanupExpiredAnonymousBasketsAsync(
        TimeSpan maxAge,
        CancellationToken cancellationToken = default);
}
