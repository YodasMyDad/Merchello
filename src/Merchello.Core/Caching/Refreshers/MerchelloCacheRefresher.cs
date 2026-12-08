using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Serialization;
using Umbraco.Cms.Core.Sync;

namespace Merchello.Core.Caching.Refreshers;

/// <summary>
/// Single generic cache refresher for all Merchello cache invalidation.
/// Clears cache by key, tag, or prefix across all servers in a load-balanced environment.
/// </summary>
public sealed class MerchelloCacheRefresher(
    AppCaches appCaches,
    IJsonSerializer serializer,
    IEventAggregator eventAggregator,
    ICacheRefresherNotificationFactory factory)
    : PayloadCacheRefresherBase<MerchelloCacheRefresherNotification, MerchelloCachePayload>(
        appCaches, serializer, eventAggregator, factory)
{
    /// <summary>
    /// Unique identifier for this cache refresher.
    /// </summary>
    public static readonly Guid UniqueId = new("5E8A3B9C-7D2F-4E1A-BC6D-9F8E0A1B2C3D");

    /// <inheritdoc />
    public override Guid RefresherUniqueId => UniqueId;

    /// <inheritdoc />
    public override string Name => "Merchello Cache Refresher";

    /// <summary>
    /// Called when receiving from OTHER servers (via IServerMessenger).
    /// </summary>
    public override void Refresh(MerchelloCachePayload[] payloads)
    {
        ClearCacheByPayloads(payloads);
        base.Refresh(payloads);
    }

    /// <summary>
    /// Called on the ORIGINATING server (before sending to others).
    /// </summary>
    public override void RefreshInternal(MerchelloCachePayload[] payloads)
    {
        ClearCacheByPayloads(payloads);
        base.RefreshInternal(payloads);
    }

    private void ClearCacheByPayloads(MerchelloCachePayload[] payloads)
    {
        foreach (var payload in payloads)
        {
            if (payload.ClearAll)
            {
                AppCaches.RuntimeCache.ClearByRegex("^merchello:");
                AppCaches.RuntimeCache.ClearByRegex($"^{System.Text.RegularExpressions.Regex.Escape(Constants.CacheKeys.ShippingQuotePrefix)}");
                continue;
            }

            if (payload.Keys is { Length: > 0 })
            {
                foreach (var key in payload.Keys)
                {
                    if (!string.IsNullOrEmpty(key))
                    {
                        AppCaches.RuntimeCache.ClearByKey(key);
                    }
                }
            }

            if (!string.IsNullOrEmpty(payload.Tag))
            {
                AppCaches.RuntimeCache.ClearByRegex($"^{System.Text.RegularExpressions.Regex.Escape(payload.Tag)}");
                var mappedPrefix = ResolvePrefixForTag(payload.Tag);
                if (mappedPrefix != null)
                {
                    AppCaches.RuntimeCache.ClearByRegex($"^{System.Text.RegularExpressions.Regex.Escape(mappedPrefix)}");
                }
            }

            if (!string.IsNullOrEmpty(payload.Prefix))
            {
                AppCaches.RuntimeCache.ClearByRegex($"^merchello:{System.Text.RegularExpressions.Regex.Escape(payload.Prefix)}:");
            }

            if (!string.IsNullOrEmpty(payload.Key))
            {
                AppCaches.RuntimeCache.ClearByKey(payload.Key);
            }
        }
    }

    internal static string? ResolvePrefixForTag(string tag)
    {
        if (string.Equals(tag, Constants.CacheTags.ExchangeRates, StringComparison.OrdinalIgnoreCase))
        {
            return Constants.CacheKeys.ExchangeRatesPrefix;
        }

        if (string.Equals(tag, Constants.CacheTags.ShippingQuotes, StringComparison.OrdinalIgnoreCase))
        {
            return Constants.CacheKeys.ShippingQuotePrefix;
        }

        if (string.Equals(tag, "protocols", StringComparison.OrdinalIgnoreCase))
        {
            return "merchello:protocols:";
        }

        if (tag.StartsWith("protocol:", StringComparison.OrdinalIgnoreCase) && tag.Length > "protocol:".Length)
        {
            var alias = tag["protocol:".Length..].ToLowerInvariant();
            return $"merchello:protocols:manifest:{alias}";
        }

        if (string.Equals(tag, "locations", StringComparison.OrdinalIgnoreCase))
        {
            return "merchello:AvailableCountries";
        }

        if (string.Equals(tag, "upsells", StringComparison.OrdinalIgnoreCase))
        {
            return "merchello:upsells:";
        }

        if (string.Equals(tag, Constants.CacheTags.StoreDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return Constants.CacheKeys.StoreDirectoryPrefix;
        }

        if (string.Equals(tag, Constants.CacheTags.Markets, StringComparison.OrdinalIgnoreCase))
        {
            return Constants.CacheKeys.MarketsPrefix;
        }

        if (string.Equals(tag, Constants.CacheTags.PriceLists, StringComparison.OrdinalIgnoreCase))
        {
            return Constants.CacheKeys.PriceListsPrefix;
        }

        if (string.Equals(tag, Constants.CacheTags.Translations, StringComparison.OrdinalIgnoreCase))
        {
            return Constants.CacheKeys.TranslationsPrefix;
        }

        if (string.Equals(tag, Constants.CacheTags.Catalog, StringComparison.OrdinalIgnoreCase))
        {
            return Constants.CacheKeys.CatalogPrefix;
        }

        if (string.Equals(tag, Constants.CacheTags.Search, StringComparison.OrdinalIgnoreCase))
        {
            return Constants.CacheKeys.SearchPrefix;
        }

        // Store-partitioned tags follow merchello:s:{storeId:N}:{domain} or merchello:s:{storeId:N}
        if (tag.StartsWith(StoreCacheKeyHelper.StorePrefixSegment, StringComparison.OrdinalIgnoreCase))
        {
            return tag.EndsWith(':') ? tag : $"{tag}:";
        }

        return null;
    }
}
