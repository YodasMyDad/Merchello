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
    internal const string SearchDocIndexTagPrefix = "search-doc:index:";
    internal const string SearchDocRemoveTagPrefix = "search-doc:remove:";
    internal const string SearchDocRebuildTagPrefix = "search-doc:rebuild:";
    internal static readonly string CurrentNodeId = Guid.NewGuid().ToString("N");

    public async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default)
    {
        query.StoreId ??= storeContext?.CurrentStoreId;
        using var lease = await searchProviderManager.AcquireActiveProviderLeaseAsync(ct);
        return await lease.Provider.SearchAsync(query, ct);
    }

    public async Task<IReadOnlyList<string>> SuggestAsync(
        string prefix,
        int maxResults = 8,
        string? culture = null,
        CancellationToken ct = default)
    {
        using var lease = await searchProviderManager.AcquireActiveProviderLeaseAsync(ct);
        return await lease.Provider.SuggestAsync(prefix, maxResults, storeContext?.CurrentStoreId, culture, ct);
    }

    public async Task IndexProductAsync(Guid productRootId, CancellationToken ct = default)
    {
        bool supportsIncremental;
        using (var lease = await searchProviderManager.AcquireActiveProviderLeaseAsync(ct))
        {
            supportsIncremental = lease.Provider.Metadata.SupportsIncrementalIndexing;
            await lease.Provider.IndexProductAsync(productRootId, ct);
        }

        await InvalidateCachesAsync(ct);
        if (supportsIncremental && cacheService != null && productRootId != Guid.Empty)
        {
            await cacheService.RemoveByTagAsync($"{SearchDocIndexTagPrefix}{productRootId:N}:{CurrentNodeId}", ct);
        }
    }

    public async Task RemoveProductAsync(Guid productRootId, CancellationToken ct = default)
    {
        bool supportsIncremental;
        using (var lease = await searchProviderManager.AcquireActiveProviderLeaseAsync(ct))
        {
            supportsIncremental = lease.Provider.Metadata.SupportsIncrementalIndexing;
            await lease.Provider.RemoveProductAsync(productRootId, ct);
        }

        await InvalidateCachesAsync(ct);
        if (supportsIncremental && cacheService != null && productRootId != Guid.Empty)
        {
            await cacheService.RemoveByTagAsync($"{SearchDocRemoveTagPrefix}{productRootId:N}:{CurrentNodeId}", ct);
        }
    }

    public async Task RebuildIndexAsync(CancellationToken ct = default)
    {
        bool supportsIncremental;
        using (var lease = await searchProviderManager.AcquireActiveProviderLeaseAsync(ct))
        {
            supportsIncremental = lease.Provider.Metadata.SupportsIncrementalIndexing;
            await lease.Provider.RebuildIndexAsync(ct);
        }

        await InvalidateCachesAsync(ct);
        if (supportsIncremental && cacheService != null)
        {
            await cacheService.RemoveByTagAsync($"{SearchDocRebuildTagPrefix}{CurrentNodeId}", ct);
        }
    }

    public async Task<SearchIndexStats> GetStatsAsync(CancellationToken ct = default)
    {
        using var lease = await searchProviderManager.AcquireActiveProviderLeaseAsync(ct);
        return await lease.Provider.GetStatsAsync(ct);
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
