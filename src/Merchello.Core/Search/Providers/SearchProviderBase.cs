using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.Interfaces;

namespace Merchello.Core.Search.Providers;

/// <summary>
/// Optional base class for <see cref="ISearchProvider"/> implementations (P5.4).
/// </summary>
public abstract class SearchProviderBase : ISearchProvider
{
    protected Dictionary<string, string?> Settings { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    public abstract SearchProviderMetadata Metadata { get; }

    public virtual IReadOnlyList<SearchProviderConfigFieldDto> GetConfigurationFields() => [];

    public virtual Task ConfigureAsync(Dictionary<string, string?>? settings, CancellationToken ct = default)
    {
        Settings = settings != null
            ? new Dictionary<string, string?>(settings, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        return Task.CompletedTask;
    }

    public abstract Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default);

    public virtual Task<IReadOnlyList<string>> SuggestAsync(
        string prefix,
        int maxResults = 8,
        Guid? storeId = null,
        string? culture = null,
        CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public virtual Task IndexProductAsync(Guid productRootId, CancellationToken ct = default) => Task.CompletedTask;

    public virtual Task RemoveProductAsync(Guid productRootId, CancellationToken ct = default) => Task.CompletedTask;

    public virtual Task RebuildIndexAsync(CancellationToken ct = default) => Task.CompletedTask;

    public virtual Task<SearchIndexStats> GetStatsAsync(CancellationToken ct = default) =>
        Task.FromResult(new SearchIndexStats
        {
            ProviderKey = Metadata.Key,
            IsHealthy = true,
            StatusMessage = "Ready"
        });
}
