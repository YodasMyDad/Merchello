using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Core.Search.Services;

/// <summary>
/// Coordinates active search provider execution, multi-store scoping, and search cache invalidation (P5.4).
/// </summary>
public class ProductSearchService(
    ISearchProviderManager searchProviderManager,
    ICacheService? cacheService = null,
    IStoreContext? storeContext = null) : IProductSearchService
{
    public async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        query.StoreId ??= storeContext?.CurrentStoreId;
        var provider = await searchProviderManager.GetActiveProviderAsync(ct);
        return await provider.SearchAsync(query, ct);
    }

    public async Task<IReadOnlyList<string>> SuggestAsync(
        string prefix,
        int maxResults = 8,
        string? culture = null,
        CancellationToken ct = default)
    {
        var provider = await searchProviderManager.GetActiveProviderAsync(ct);
        return await provider.SuggestAsync(prefix, maxResults, storeContext?.CurrentStoreId, culture, ct);
    }

    public async Task IndexProductAsync(Guid productRootId, CancellationToken ct = default)
    {
        var provider = await searchProviderManager.GetActiveProviderAsync(ct);
        await provider.IndexProductAsync(productRootId, ct);
        await InvalidateCachesAsync(ct);
    }

    public async Task RemoveProductAsync(Guid productRootId, CancellationToken ct = default)
    {
        var provider = await searchProviderManager.GetActiveProviderAsync(ct);
        await provider.RemoveProductAsync(productRootId, ct);
        await InvalidateCachesAsync(ct);
    }

    public async Task RebuildIndexAsync(CancellationToken ct = default)
    {
        var provider = await searchProviderManager.GetActiveProviderAsync(ct);
        await provider.RebuildIndexAsync(ct);
        await InvalidateCachesAsync(ct);
    }

    public async Task<SearchIndexStats> GetStatsAsync(CancellationToken ct = default)
    {
        var provider = await searchProviderManager.GetActiveProviderAsync(ct);
        return await provider.GetStatsAsync(ct);
    }

    private async Task InvalidateCachesAsync(CancellationToken ct)
    {
        if (cacheService == null)
        {
            return;
        }

        await cacheService.RemoveByTagAsync(Constants.CacheTags.Search, ct);
        await cacheService.RemoveByTagAsync(Constants.CacheTags.Catalog, ct);
    }
}
