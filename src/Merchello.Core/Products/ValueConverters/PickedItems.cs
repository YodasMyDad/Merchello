using Merchello.Core.Caching;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Merchello.Core.Products.ValueConverters;

/// <summary>
/// Loads the items of a picker. Umbraco asks for them at every read of the property, so they come from the catalog cache,
/// which is emptied when one of them changes.
/// </summary>
internal static class PickedItems
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The items in the order they were picked in. Items that are gone are left out.
    /// </summary>
    /// <param name="services">The services of this request.</param>
    /// <param name="kind">What is picked, for the cache key.</param>
    /// <param name="ids">The picked IDs.</param>
    /// <param name="getId">Gives the ID of an item.</param>
    /// <param name="loadAsync">Loads the items from the database.</param>
    public static List<T> Load<T>(
        IServiceProvider services,
        string kind,
        List<Guid> ids,
        Func<T, Guid> getId,
        Func<CancellationToken, Task<List<T>>> loadAsync)
    {
        var cache = services.GetService<ICacheService>();
        var storeContext = services.GetService<IStoreContext>();
        var storeId = storeContext?.CurrentStoreId ?? Guid.Empty;
        var storeKey = storeContext?.CurrentStoreKey;
        var isDefaultStore = storeContext?.IsDefaultStore ?? true;
        var isAllStores = storeContext?.IsAllStoresScope ?? false;
        var name = $"picker:{kind}:{(isAllStores ? "all-stores:" : null)}{string.Join(',', ids)}";
        var key = storeId == Guid.Empty
            ? $"{Constants.CacheKeys.CatalogPrefix}{name}"
            : StoreCacheKeyHelper.BuildKey(storeId, "catalog", name);
        string[] tags = storeId == Guid.Empty
            ? [Constants.CacheTags.Catalog]
            : [Constants.CacheTags.Catalog, StoreCacheKeyHelper.BuildStoreTag(storeId)];

        // Umbraco's converters are synchronous. Task.Run avoids a deadlock in ASP.NET contexts, but does not know the store.
        List<T> items;
        using (ExecutionContext.SuppressFlow())
        {
            items = Task.Run(async () =>
            {
                using var storeScope = isAllStores
                    ? storeContext?.BeginAllStoresScope()
                    : storeId != Guid.Empty ? storeContext?.BeginScope(storeId, storeKey, isDefaultStore) : null;
                return cache == null
                    ? await loadAsync(CancellationToken.None)
                    : await cache.GetOrCreateAsync(key, loadAsync, CacheTtl, tags);
            }).GetAwaiter().GetResult();
        }

        return [.. ids.Select(id => items.Find(item => getId(item) == id)).OfType<T>()];
    }
}
