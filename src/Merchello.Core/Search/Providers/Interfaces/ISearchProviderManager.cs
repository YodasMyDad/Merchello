using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Providers.Interfaces;

namespace Merchello.Core.Search.Providers.Interfaces;

/// <summary>
/// Discovers and manages single-active <see cref="ISearchProvider"/> implementations (P5.4).
/// </summary>
public interface ISearchProviderManager
{
    Task<IReadOnlyList<SearchProviderInfoDto>> GetProvidersAsync(CancellationToken ct = default);

    Task<ISearchProvider> GetActiveProviderAsync(CancellationToken ct = default);

    Task<bool> SetActiveProviderAsync(string providerKey, CancellationToken ct = default);

    Task<bool> SaveProviderSettingsAsync(string providerKey, Dictionary<string, string?> configuration, CancellationToken ct = default);

    void RefreshCache();
}
