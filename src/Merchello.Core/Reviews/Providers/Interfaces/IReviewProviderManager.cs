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

    void RefreshCache()
    {
    }
}
