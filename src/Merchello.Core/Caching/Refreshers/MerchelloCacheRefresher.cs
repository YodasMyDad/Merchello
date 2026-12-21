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
    /// Called on all servers (including the originating server via <see cref="IServerMessenger"/>)
    /// when a distributed cache refresh payload is processed.
    /// </summary>
    public override void Refresh(MerchelloCachePayload[] payloads)
    {
        ClearCacheByPayloads(payloads);
        base.Refresh(payloads);
    }

    /// <summary>
    /// Called directly on the originating server for local-only refreshes.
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
                ClearByTagPatterns(AppCaches.RuntimeCache, payload.Tag);
            }

            if (!string.IsNullOrEmpty(payload.Prefix))
            {
                var escapedPrefix = System.Text.RegularExpressions.Regex.Escape(payload.Prefix);
                AppCaches.RuntimeCache.ClearByRegex($"^merchello:{escapedPrefix}:");
                AppCaches.RuntimeCache.ClearByRegex($"^merchello:s:[0-9a-fA-F]{{32}}:{escapedPrefix}:");
            }

            if (!string.IsNullOrEmpty(payload.Key))
            {
                AppCaches.RuntimeCache.ClearByKey(payload.Key);
            }
        }
    }

    /// <summary>
    /// Clears both global (<c>merchello:{domain}:...</c>) and multi-store partitioned
    /// (<c>merchello:s:{storeId:N}:{domain}:...</c>) cache entries matching <paramref name="tag"/>.
    /// </summary>
    internal static void ClearByTagPatterns(IAppPolicyCache runtimeCache, string tag)
    {
        runtimeCache.ClearByRegex($"^{System.Text.RegularExpressions.Regex.Escape(tag)}");
        ClearStorePartitionedRegex(runtimeCache, tag);

        var mappedPrefix = ResolvePrefixForTag(tag);
        if (mappedPrefix != null)
        {
            runtimeCache.ClearByRegex($"^{System.Text.RegularExpressions.Regex.Escape(mappedPrefix)}");
            ClearStorePartitionedRegex(runtimeCache, mappedPrefix);
        }

        // StoreDirectory invalidation also clears per-store catalog/warehouse allow-lists, sitemaps, and subset locations
        if (string.Equals(tag, Constants.CacheTags.StoreDirectory, StringComparison.OrdinalIgnoreCase))
        {
            runtimeCache.ClearByRegex("^merchello:s:[0-9a-fA-F]{32}:catalog:allowed-products");
            runtimeCache.ClearByRegex("^merchello:s:[0-9a-fA-F]{32}:warehouses:allowed-warehouses");
            runtimeCache.ClearByRegex("^merchello:sitemap:");
            runtimeCache.ClearByRegex("^merchello:s:[0-9a-fA-F]{32}:sitemap:");
            runtimeCache.ClearByRegex("^merchello:AvailableCountries:subset:");
        }
        else if (string.Equals(tag, Constants.CacheTags.Translations, StringComparison.OrdinalIgnoreCase))
        {
            runtimeCache.ClearByRegex("^merchello:sitemap:");
            runtimeCache.ClearByRegex("^merchello:s:[0-9a-fA-F]{32}:sitemap:");
            runtimeCache.ClearByRegex("^merchello:catalog:");
            runtimeCache.ClearByRegex("^merchello:s:[0-9a-fA-F]{32}:catalog:");
        }
        else if (string.Equals(tag, Constants.CacheTags.StoreSettings, StringComparison.OrdinalIgnoreCase))
        {
            runtimeCache.ClearByRegex("^merchello:sitemap:");
            runtimeCache.ClearByRegex("^merchello:s:[0-9a-fA-F]{32}:sitemap:");
        }
        else if (string.Equals(tag, Constants.CacheTags.ShippingQuotes, StringComparison.OrdinalIgnoreCase))
        {
            runtimeCache.ClearByRegex("^merchello:s:[0-9a-fA-F]{32}:shipping-quote:");
        }
        else if (string.Equals(tag, Constants.CacheTags.Locations, StringComparison.OrdinalIgnoreCase))
        {
            runtimeCache.ClearByRegex("^merchello:s:[0-9a-fA-F]{32}:locations:");
        }
        else if (tag.StartsWith(StoreCacheKeyHelper.StorePrefixSegment, StringComparison.OrdinalIgnoreCase))
        {
            var remainder = tag[StoreCacheKeyHelper.StorePrefixSegment.Length..];
            var colonIdx = remainder.IndexOf(':');
            var storeIdSegment = colonIdx >= 0 ? remainder[..colonIdx] : remainder;
            if (storeIdSegment.Length == 32 && storeIdSegment.All(char.IsAsciiHexDigit))
            {
                runtimeCache.ClearByRegex(
                    $"^merchello:AvailableCountries:subset:.*{System.Text.RegularExpressions.Regex.Escape(storeIdSegment)}");
            }
        }
    }

    private static void ClearStorePartitionedRegex(IAppPolicyCache runtimeCache, string candidate)
    {
        if (candidate.StartsWith("merchello:", StringComparison.OrdinalIgnoreCase) &&
            !candidate.StartsWith(StoreCacheKeyHelper.StorePrefixSegment, StringComparison.OrdinalIgnoreCase))
        {
            var domainSegment = candidate["merchello:".Length..];
            if (!string.IsNullOrEmpty(domainSegment))
            {
                runtimeCache.ClearByRegex(
                    $"^merchello:s:[0-9a-fA-F]{{32}}:{System.Text.RegularExpressions.Regex.Escape(domainSegment)}");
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

        if (string.Equals(tag, Constants.CacheTags.Tax, StringComparison.OrdinalIgnoreCase))
        {
            return Constants.CacheKeys.TaxRatePrefix;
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

        if (string.Equals(tag, Constants.CacheTags.Locations, StringComparison.OrdinalIgnoreCase))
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

        if (string.Equals(tag, Constants.CacheTags.Reviews, StringComparison.OrdinalIgnoreCase))
        {
            return Constants.CacheKeys.ReviewsPrefix;
        }

        if (string.Equals(tag, Constants.CacheTags.Redirects, StringComparison.OrdinalIgnoreCase))
        {
            return Constants.CacheKeys.RedirectsPrefix;
        }

        if (string.Equals(tag, Constants.CacheTags.Sitemap, StringComparison.OrdinalIgnoreCase))
        {
            return Constants.CacheKeys.SitemapPrefix;
        }

        // Store-partitioned tags follow merchello:s:{storeId:N}:{domain} or merchello:s:{storeId:N}
        if (tag.StartsWith(StoreCacheKeyHelper.StorePrefixSegment, StringComparison.OrdinalIgnoreCase))
        {
            return tag.EndsWith(':') ? tag : $"{tag}:";
        }

        return null;
    }
}
