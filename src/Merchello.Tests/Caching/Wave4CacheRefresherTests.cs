using System.Text.RegularExpressions;
using Merchello.Core;
using Merchello.Core.Caching;
using Merchello.Core.Caching.Handlers;
using Merchello.Core.Caching.Models;
using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Caching.Services;
using Merchello.Core.Protocols;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Serialization;
using Umbraco.Cms.Core.Sync;
using Xunit;

namespace Merchello.Tests.Caching;

/// <summary>
/// Wave 4 regression tests for MEM-09:
/// - MerchelloCacheRefresher clears mismatched tag/key pairs ("locations", "upsells", "protocol:*")
///   when payload.Keys == null across load-balanced nodes.
/// - Contract test ensuring every registered cache key/tag pair matches either ^{tag}
///   or ^{ResolvePrefixForTag(tag)}.
/// </summary>
public class Wave4CacheRefresherTests
{
    [Fact]
    public void Refresh_ByTagWithNullKeys_ClearsLocationsUpsellsAndProtocolKeysWithoutTouchingUnrelatedKeys()
    {
        var runtimeCache = new ObjectCacheAppCache();
        var appCaches = new AppCaches(
            runtimeCache,
            NoAppCache.Instance,
            new IsolatedCaches(_ => new ObjectCacheAppCache()));

        var notificationFactory = new Mock<ICacheRefresherNotificationFactory>();
        notificationFactory
            .Setup(x => x.Create<MerchelloCacheRefresherNotification>(It.IsAny<object>(), It.IsAny<MessageType>()))
            .Returns((object msg, MessageType mt) => new MerchelloCacheRefresherNotification(msg, mt));

        var refresher = new MerchelloCacheRefresher(
            appCaches,
            Mock.Of<IJsonSerializer>(),
            Mock.Of<IEventAggregator>(),
            notificationFactory.Object);

        const string locationsKey = "merchello:AvailableCountries";
        const string upsellsKey = "merchello:upsells:active";
        const string protocolManifestKey = $"{ProtocolCacheKeys.ManifestPrefix}ucp";
        const string unrelatedKey = "merchello:unrelated:keep";

        runtimeCache.Insert(locationsKey, () => "countries");
        runtimeCache.Insert(upsellsKey, () => "upsells");
        runtimeCache.Insert(protocolManifestKey, () => "ucp-manifest");
        runtimeCache.Insert(unrelatedKey, () => "keep-me");

        // Act 1 - Invalidate "locations" with payload.Keys == null (multi-node broadcast scenario)
        refresher.Refresh([new MerchelloCachePayload { Tag = "locations", Keys = null }]);

        // Assert 1
        runtimeCache.Get(locationsKey).ShouldBeNull();
        runtimeCache.Get(upsellsKey).ShouldBe("upsells");
        runtimeCache.Get(protocolManifestKey).ShouldBe("ucp-manifest");
        runtimeCache.Get(unrelatedKey).ShouldBe("keep-me");

        // Act 2 - Invalidate "upsells" with payload.Keys == null
        refresher.Refresh([new MerchelloCachePayload { Tag = "upsells", Keys = null }]);

        // Assert 2
        runtimeCache.Get(upsellsKey).ShouldBeNull();
        runtimeCache.Get(protocolManifestKey).ShouldBe("ucp-manifest");
        runtimeCache.Get(unrelatedKey).ShouldBe("keep-me");

        // Act 3 - Invalidate "protocol:ucp" with payload.Keys == null
        refresher.Refresh([new MerchelloCachePayload { Tag = "protocol:ucp", Keys = null }]);

        // Assert 3
        runtimeCache.Get(protocolManifestKey).ShouldBeNull();
        runtimeCache.Get(unrelatedKey).ShouldBe("keep-me");
    }

    [Theory]
    [InlineData($"{Constants.CacheKeys.ExchangeRatesPrefix}USD", Constants.CacheTags.ExchangeRates)]
    [InlineData($"{Constants.CacheKeys.ShippingQuotePrefix}basket-1", Constants.CacheTags.ShippingQuotes)]
    [InlineData($"{Constants.CacheKeys.LocalityRegionsPrefix}US", Constants.CacheTags.Locality)]
    [InlineData($"{Constants.CacheKeys.TaxRatePrefix}group-1:US:CA", Constants.CacheTags.Tax)]
    [InlineData($"{Constants.CacheKeys.GoogleShoppingTaxonomyPrefix}US", Constants.CacheTags.GoogleShoppingTaxonomy)]
    [InlineData($"{Constants.CacheKeys.StoreSettingsPrefix}default", Constants.CacheTags.StoreSettings)]
    [InlineData("merchello:AvailableCountries", "locations")]
    [InlineData("merchello:upsells:active", "upsells")]
    [InlineData($"{ProtocolCacheKeys.ManifestPrefix}ucp", "protocols")]
    [InlineData($"{ProtocolCacheKeys.ManifestPrefix}ucp", "protocol:ucp")]
    [InlineData("merchello:product-feeds:00000000-0000-0000-0000-000000000001:products-file", "merchello:product-feeds:00000000-0000-0000-0000-000000000001")]
    [InlineData("merchello:product-feeds:auto-discount-merchant-ids", "merchello:product-feeds:auto-discount-merchant-ids")]
    [InlineData("merchello:google-auto-discount:public-keys", "merchello:google-auto-discount")]
    public void RegisteredCacheKeyAndTagPairs_MatchTagPrefixOrResolvedPrefix(string sampleCacheKey, string tag)
    {
        var matchesDirectTag = Regex.IsMatch(sampleCacheKey, $"^{Regex.Escape(tag)}");
        var resolvedPrefix = MerchelloCacheRefresher.ResolvePrefixForTag(tag);
        var matchesResolvedPrefix = resolvedPrefix != null &&
                                    Regex.IsMatch(sampleCacheKey, $"^{Regex.Escape(resolvedPrefix)}");

        (matchesDirectTag || matchesResolvedPrefix).ShouldBeTrue(
            $"Cache key '{sampleCacheKey}' is NOT invalidated on remote nodes by tag '{tag}' " +
            $"(resolved prefix: '{resolvedPrefix ?? "<null>"}'). Add a mapping in MerchelloCacheRefresher.ResolvePrefixForTag.");
    }

    [Fact]
    public async Task S01_03_Refresh_TranslationsAndStoreTags_ClearsCatalogTranslationsLocationSubsetsAndRemoteLocalTagIndex()
    {
        var runtimeCache = new ObjectCacheAppCache();
        var appCaches = new AppCaches(
            runtimeCache,
            NoAppCache.Instance,
            new IsolatedCaches(_ => new ObjectCacheAppCache()));

        var notificationFactory = new Mock<ICacheRefresherNotificationFactory>();
        notificationFactory
            .Setup(x => x.Create<MerchelloCacheRefresherNotification>(It.IsAny<object>(), It.IsAny<MessageType>()))
            .Returns((object msg, MessageType mt) => new MerchelloCacheRefresherNotification(msg, mt));

        var refresher = new MerchelloCacheRefresher(
            appCaches,
            Mock.Of<IJsonSerializer>(),
            Mock.Of<IEventAggregator>(),
            notificationFactory.Object);

        var storeA = Guid.NewGuid();
        var storeB = Guid.NewGuid();
        var storeC = Guid.NewGuid();

        var globalCollectionsKey = $"{Constants.CacheKeys.CatalogPrefix}collections:fr-fr";
        var storeCollectionsKey = StoreCacheKeyHelper.BuildKey(storeA, "catalog", "collections:fr-fr");
        var globalFiltersKey = $"{Constants.CacheKeys.CatalogPrefix}filters:fr-fr";
        var subsetWithStoreA = $"merchello:AvailableCountries:subset:{storeA:N},{storeB:N}";
        var subsetWithoutStoreA = $"merchello:AvailableCountries:subset:{storeB:N},{storeC:N}";
        const string unrelatedKey = "merchello:unrelated:keep";

        runtimeCache.Insert(globalCollectionsKey, () => "collections-fr");
        runtimeCache.Insert(storeCollectionsKey, () => "store-a-collections-fr");
        runtimeCache.Insert(globalFiltersKey, () => "filters-fr");
        runtimeCache.Insert(subsetWithStoreA, () => "countries-ab");
        runtimeCache.Insert(subsetWithoutStoreA, () => "countries-bc");
        runtimeCache.Insert(unrelatedKey, () => "keep");

        // 1. Translations tag clears global & store-scoped catalog translation keys
        refresher.Refresh([new MerchelloCachePayload { Tag = Constants.CacheTags.Translations, Keys = null }]);
        runtimeCache.Get(globalCollectionsKey).ShouldBeNull();
        runtimeCache.Get(storeCollectionsKey).ShouldBeNull();
        runtimeCache.Get(globalFiltersKey).ShouldBeNull();
        runtimeCache.Get(subsetWithStoreA).ShouldBe("countries-ab");
        runtimeCache.Get(unrelatedKey).ShouldBe("keep");

        // 2. Store tag clears LocationsService subset containing that store, leaving unrelated subsets intact
        refresher.Refresh([new MerchelloCachePayload { Tag = StoreCacheKeyHelper.BuildStoreTag(storeA), Keys = null }]);
        runtimeCache.Get(subsetWithStoreA).ShouldBeNull();
        runtimeCache.Get(subsetWithoutStoreA).ShouldBe("countries-bc");
        runtimeCache.Get(unrelatedKey).ShouldBe("keep");

        // 3. Remote-only custom tagged entry in subscriber node's CacheService is evicted via MerchelloProviderCacheInvalidationHandler
        var subscriberCache = new CacheService(appCaches, Options.Create(new CacheOptions { DefaultTtlSeconds = 300 }));
        var handler = new MerchelloProviderCacheInvalidationHandler(cacheService: subscriberCache);

        var v1 = await subscriberCache.GetOrCreateAsync(
            "plugin:custom-entry:1",
            _ => Task.FromResult("remote-v1"),
            TimeSpan.FromMinutes(10),
            ["plugin-custom-tag"]);
        v1.ShouldBe("remote-v1");

        handler.Handle(new MerchelloCacheRefresherNotification(
            new[] { new MerchelloCachePayload { Tag = "plugin-custom-tag", Keys = null } },
            MessageType.RefreshByPayload));

        var v2 = await subscriberCache.GetOrCreateAsync(
            "plugin:custom-entry:1",
            _ => Task.FromResult("remote-v2"),
            TimeSpan.FromMinutes(10),
            ["plugin-custom-tag"]);
        v2.ShouldBe("remote-v2");
    }
}
