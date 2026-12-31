namespace Merchello.Core.ExchangeRates.Providers.Interfaces;

public interface IExchangeRateProviderManager
{
    Task<IReadOnlyCollection<RegisteredExchangeRateProvider>> GetProvidersAsync(
        CancellationToken cancellationToken = default);

    Task<RegisteredExchangeRateProvider?> GetActiveProviderAsync(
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

    /// <summary>
    /// Clears cached provider instances so subsequent reads reload settings from the database.
    /// </summary>
    void RefreshCache() { }
}

