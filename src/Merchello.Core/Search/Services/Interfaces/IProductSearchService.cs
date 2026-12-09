using Merchello.Core.Search.Models;

namespace Merchello.Core.Search.Services.Interfaces;

/// <summary>
/// High-level product search service delegating to the active <see cref="Providers.Interfaces.ISearchProvider"/> (P5.4).
/// </summary>
public interface IProductSearchService
{
    Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default);

    Task<IReadOnlyList<string>> SuggestAsync(
        string prefix,
        int maxResults = 8,
        string? culture = null,
        CancellationToken ct = default);

    Task IndexProductAsync(Guid productRootId, CancellationToken ct = default);

    Task RemoveProductAsync(Guid productRootId, CancellationToken ct = default);

    Task RebuildIndexAsync(CancellationToken ct = default);

    Task<SearchIndexStats> GetStatsAsync(CancellationToken ct = default);
}
