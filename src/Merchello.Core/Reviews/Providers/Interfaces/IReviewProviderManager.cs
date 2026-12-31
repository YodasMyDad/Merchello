using Merchello.Core.Reviews.Providers.Models;

namespace Merchello.Core.Reviews.Providers.Interfaces;

/// <summary>
/// Manages discovery, multi-store isolated configuration, activation, and caching of review providers.
/// </summary>
public interface IReviewProviderManager
{
    Task<IReadOnlyCollection<RegisteredReviewProvider>> GetProvidersAsync(
        CancellationToken cancellationToken = default);

    Task<RegisteredReviewProvider?> GetActiveProviderAsync(
        CancellationToken cancellationToken = default);

    Task<bool> SetActiveProviderAsync(
        string alias,
        CancellationToken cancellationToken = default);

    Task<bool> SaveProviderSettingsAsync(
        string alias,
        Dictionary<string, string> settings,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the current store's own settings for a provider, so that the store uses the global ones.
    /// </summary>
    Task<bool> UseGlobalSettingsAsync(string alias, CancellationToken cancellationToken = default) => Task.FromResult(false);

    void RefreshCache()
    {
    }
}
