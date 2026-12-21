using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Caching.Services;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Search.Providers;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Search.Services;
using Merchello.Core.Settings.Services;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Core.Caching.Handlers;

/// <summary>
/// Refreshes singleton provider managers across load-balanced nodes when distributed cache
/// invalidation payloads for provider configuration changes are received via <see cref="MerchelloCacheRefresher"/>,
/// and applies remote incremental search document sync messages without tearing down the active search provider.
/// Does NOT react to <see cref="Constants.CacheTags.Search"/> so product index updates never tear down active search providers.
/// </summary>
public sealed class MerchelloProviderCacheInvalidationHandler(
    ISearchProviderManager? searchProviderManager = null,
    ILogger<MerchelloProviderCacheInvalidationHandler>? logger = null,
    ISigningKeyStore? signingKeyStore = null,
    ICacheService? cacheService = null)
    : INotificationHandler<MerchelloCacheRefresherNotification>
{
    public void Handle(MerchelloCacheRefresherNotification notification)
    {
        if (notification.MessageObject is not MerchelloCachePayload[] payloads || payloads.Length == 0)
        {
            return;
        }

        // Synchronize process-local CacheService tag tracking and evict remote-only tagged keys on subscriber nodes (S01-03).
        if (cacheService is CacheService concreteCacheService)
        {
            concreteCacheService.ClearLocalTrackingForDistributedPayloads(payloads);
        }

        // Clear process-local store runtime settings snapshots on distributed invalidation across nodes (S01-08 / S02-10).
        var shouldClearStoreSettingsSnapshot = payloads.Any(p =>
            p.ClearAll ||
            string.Equals(p.Tag, Constants.CacheTags.StoreSettings, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Tag, Constants.CacheTags.StoreDirectory, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(p.Tag) &&
             p.Tag.StartsWith("merchello:s:", StringComparison.OrdinalIgnoreCase)));

        if (shouldClearStoreSettingsSnapshot)
        {
            MerchelloStoreSettingsService.ClearRuntimeSnapshotCache();
        }

        // Clear signing key cache when protocol settings or keys are invalidated across nodes.
        var shouldClearSigningKeys = payloads.Any(p =>
            p.ClearAll ||
            string.Equals(p.Tag, "protocols", StringComparison.OrdinalIgnoreCase));

        if (shouldClearSigningKeys)
        {
            signingKeyStore?.ClearCache();
        }

        if (searchProviderManager == null)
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
            return;
        }

        var searchDocPayloads = ExtractRemoteSearchSyncActions(payloads);
        if (searchDocPayloads.Count == 0)
        {
            return;
        }

        // Wrap Task.Run (never an async method directly) in ExecutionContext.SuppressFlow() for .NET 11 runtime-async safety
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() => ApplyRemoteSearchSyncActionsAsync(searchDocPayloads, CancellationToken.None));
        }
    }

    internal Task ProcessSearchSyncPayloadsAsync(MerchelloCachePayload[] payloads, CancellationToken ct = default)
    {
        if (searchProviderManager == null || payloads.Length == 0)
        {
            return Task.CompletedTask;
        }

        var actions = ExtractRemoteSearchSyncActions(payloads);
        return actions.Count == 0
            ? Task.CompletedTask
            : ApplyRemoteSearchSyncActionsAsync(actions, ct);
    }

    private static List<(SearchSyncKind Kind, Guid ProductRootId)> ExtractRemoteSearchSyncActions(
        MerchelloCachePayload[] payloads)
    {
        List<(SearchSyncKind Kind, Guid ProductRootId)> actions = [];
        foreach (var payload in payloads)
        {
            var tag = payload.Tag;
            if (string.IsNullOrWhiteSpace(tag))
            {
                continue;
            }

            if (tag.StartsWith(ProductSearchService.SearchDocRebuildTagPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var originNode = tag[ProductSearchService.SearchDocRebuildTagPrefix.Length..];
                if (!string.Equals(originNode, ProductSearchService.CurrentNodeId, StringComparison.OrdinalIgnoreCase))
                {
                    actions.Add((SearchSyncKind.Rebuild, Guid.Empty));
                }

                continue;
            }

            if (tag.StartsWith(ProductSearchService.SearchDocIndexTagPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseDocTag(tag[ProductSearchService.SearchDocIndexTagPrefix.Length..], out var rootId, out var originNode) &&
                    !string.Equals(originNode, ProductSearchService.CurrentNodeId, StringComparison.OrdinalIgnoreCase))
                {
                    actions.Add((SearchSyncKind.Index, rootId));
                }

                continue;
            }

            if (tag.StartsWith(ProductSearchService.SearchDocRemoveTagPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseDocTag(tag[ProductSearchService.SearchDocRemoveTagPrefix.Length..], out var rootId, out var originNode) &&
                    !string.Equals(originNode, ProductSearchService.CurrentNodeId, StringComparison.OrdinalIgnoreCase))
                {
                    actions.Add((SearchSyncKind.Remove, rootId));
                }
            }
        }

        return actions;
    }

    private static bool TryParseDocTag(string suffix, out Guid productRootId, out string originNodeId)
    {
        productRootId = Guid.Empty;
        originNodeId = string.Empty;
        var sep = suffix.IndexOf(':');
        if (sep <= 0 || sep >= suffix.Length - 1)
        {
            return false;
        }

        if (!Guid.TryParse(suffix[..sep], out productRootId) || productRootId == Guid.Empty)
        {
            return false;
        }

        originNodeId = suffix[(sep + 1)..];
        return !string.IsNullOrWhiteSpace(originNodeId);
    }

    private async Task ApplyRemoteSearchSyncActionsAsync(
        List<(SearchSyncKind Kind, Guid ProductRootId)> actions,
        CancellationToken ct)
    {
        if (searchProviderManager == null)
        {
            return;
        }

        try
        {
            using var lease = await searchProviderManager.AcquireActiveProviderLeaseAsync(ct);
            if (!lease.Provider.Metadata.SupportsIncrementalIndexing)
            {
                return;
            }

            if (actions.Any(a => a.Kind == SearchSyncKind.Rebuild))
            {
                await lease.Provider.RebuildIndexAsync(ct);
                return;
            }

            foreach (var (kind, rootId) in actions)
            {
                if (kind == SearchSyncKind.Index)
                {
                    await lease.Provider.IndexProductAsync(rootId, ct);
                }
                else if (kind == SearchSyncKind.Remove)
                {
                    await lease.Provider.RemoveProductAsync(rootId, ct);
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to apply distributed incremental search index sync payload.");
        }
    }

    private enum SearchSyncKind
    {
        Index,
        Remove,
        Rebuild
    }
}
