using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;

namespace Merchello.Core.Search.Providers.Interfaces;

/// <summary>
/// Pluggable product search provider discovered via <see cref="Shared.Reflection.ExtensionManager"/> (P5.4).
/// Ship with built-in <c>database</c> and <c>lucene</c> providers; third-party packages can implement Algolia, Meilisearch, Typesense, or Azure AI Search.
/// </summary>
public interface ISearchProvider
{
    SearchProviderMetadata Metadata { get; }

    IReadOnlyList<SearchProviderConfigFieldDto> GetConfigurationFields() => [];

    Task ConfigureAsync(Dictionary<string, string?>? settings, CancellationToken ct = default) => Task.CompletedTask;

    Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default);

    Task<IReadOnlyList<string>> SuggestAsync(
        string prefix,
        int maxResults = 8,
        Guid? storeId = null,
        string? culture = null,
        CancellationToken ct = default);

    Task IndexProductAsync(Guid productRootId, CancellationToken ct = default) => Task.CompletedTask;

    Task RemoveProductAsync(Guid productRootId, CancellationToken ct = default) => Task.CompletedTask;

    Task RebuildIndexAsync(CancellationToken ct = default) => Task.CompletedTask;

    Task<SearchIndexStats> GetStatsAsync(CancellationToken ct = default);
}
