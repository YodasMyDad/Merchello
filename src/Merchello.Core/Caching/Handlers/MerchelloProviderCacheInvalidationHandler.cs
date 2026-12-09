using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Search.Providers;
using Merchello.Core.Search.Providers.Interfaces;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Caching.Handlers;

/// <summary>
/// Refreshes singleton provider managers across load-balanced nodes when distributed cache
/// invalidation payloads for provider configuration changes are received via <see cref="MerchelloCacheRefresher"/>.
/// Does NOT react to <see cref="Constants.CacheTags.Search"/> so product index updates never tear down active search providers.
/// </summary>
public sealed class MerchelloProviderCacheInvalidationHandler(
    ISearchProviderManager? searchProviderManager = null)
    : INotificationHandler<MerchelloCacheRefresherNotification>
{
    public void Handle(MerchelloCacheRefresherNotification notification)
    {
        if (searchProviderManager == null)
        {
            return;
        }

        if (notification.MessageObject is not MerchelloCachePayload[] payloads || payloads.Length == 0)
        {
            return;
        }

        var shouldRefreshSearch = payloads.Any(p =>
            p.ClearAll ||
            string.Equals(p.Tag, "providers", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Tag, SearchProviderManager.SearchProvidersCacheTag, StringComparison.OrdinalIgnoreCase));

        if (shouldRefreshSearch)
        {
            searchProviderManager.RefreshCache();
        }
    }
}
