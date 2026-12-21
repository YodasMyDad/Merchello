using Merchello.Core;
using Merchello.Core.Caching.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Search.Core.Models.Indexing;
using Umbraco.Cms.Search.Core.Services.ContentIndexing;

namespace Merchello.Search;

/// <summary>
/// <c>Umbraco.Cms.Search.Core</c> <see cref="IContentChangeStrategy"/> registered for the Merchello product index
/// so it appears in Umbraco's Settings &gt; Search dashboard and supports one-click rebuilds.
/// Incremental product updates are handled directly by Merchello's <c>SearchIndexNotificationHandler</c>,
/// so CMS content change notifications are safely ignored.
/// </summary>
public sealed class MerchelloProductContentChangeStrategy(
    IServiceScopeFactory serviceScopeFactory,
    ILogger<MerchelloProductContentChangeStrategy> logger) : IContentChangeStrategy
{
    public Task HandleAsync(
        IEnumerable<ContentIndexInfo> indexInfos,
        IEnumerable<ContentChange> changes,
        CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public async Task RebuildAsync(ContentIndexInfo indexInfo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(indexInfo);

        logger.LogInformation(
            "Rebuilding Merchello Umbraco Search index '{IndexAlias}' via Settings > Search dashboard.",
            indexInfo.IndexAlias);

        using var scope = serviceScopeFactory.CreateScope();
        var provider = ActivatorUtilities.CreateInstance<UmbracoSearchProvider>(scope.ServiceProvider);
        await provider.RebuildIndexWithIndexerAsync(indexInfo.Indexer, indexInfo.IndexAlias, cancellationToken);

        var cacheService = scope.ServiceProvider.GetService<ICacheService>();
        if (cacheService != null)
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Search, cancellationToken);
        }
    }
}
