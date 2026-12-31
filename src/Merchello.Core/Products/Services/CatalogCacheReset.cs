using Merchello.Core.Caching.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Empties the catalog cache at the end of a method that changes the catalog. Declare it before the database scope: it is
/// then disposed after it, when the change is saved and nobody can cache the old values again.
/// </summary>
internal sealed class CatalogCacheReset(ICacheService? cacheService, ILogger logger) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        if (cacheService == null)
        {
            return;
        }

        try
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Catalog, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to empty the catalog cache after a change.");
        }
    }
}
