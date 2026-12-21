using Merchello.Core.Caching.Models;
using Merchello.Core.Caching.Services;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Xunit;

namespace Merchello.Tests.Caching.Services;

public class CacheServiceHotPathTests
{
    private static CacheService CreateCacheService()
    {
        var appCaches = new AppCaches(
            new ObjectCacheAppCache(),
            NoAppCache.Instance,
            new IsolatedCaches(_ => new ObjectCacheAppCache()));
        return new CacheService(appCaches, Options.Create(new CacheOptions { DefaultTtlSeconds = 300 }));
    }

    [Fact]
    public async Task GetOrCreateAsync_RepeatedTaggedHits_BypassTagLockWriteAndRemainInvalidatable()
    {
        var cacheService = CreateCacheService();
        var factoryCalls = 0;

        // First call: cache miss registers tags once
        var first = await cacheService.GetOrCreateAsync(
            "catalog:products:page1",
            _ =>
            {
                factoryCalls++;
                return Task.FromResult("payload-v1");
            },
            TimeSpan.FromMinutes(5),
            ["tag-a", "tag-b"]);

        first.ShouldBe("payload-v1");
        factoryCalls.ShouldBe(1);
        cacheService.TagRegistrationWriteCount.ShouldBe(1);

        // 500 repeated hits with same tags (including casing/whitespace differences) must NOT acquire tag write path
        for (var i = 0; i < 500; i++)
        {
            var hit = await cacheService.GetOrCreateAsync(
                "catalog:products:page1",
                _ =>
                {
                    factoryCalls++;
                    return Task.FromResult("should-not-run");
                },
                TimeSpan.FromMinutes(5),
                [" TAG-A ", "tag-b"]);

            hit.ShouldBe("payload-v1");
        }

        factoryCalls.ShouldBe(1);
        cacheService.TagRegistrationWriteCount.ShouldBe(1);

        // Tag invalidation still clears the key cleanly
        await cacheService.RemoveByTagAsync("tag-a");

        var afterInvalidation = await cacheService.GetOrCreateAsync(
            "catalog:products:page1",
            _ =>
            {
                factoryCalls++;
                return Task.FromResult("payload-v2");
            },
            TimeSpan.FromMinutes(5),
            ["tag-a", "tag-b"]);

        afterInvalidation.ShouldBe("payload-v2");
        factoryCalls.ShouldBe(2);
        cacheService.TagRegistrationWriteCount.ShouldBe(2);
    }

    [Fact]
    public async Task GetOrCreateAsync_HitWithNewAdditionalTag_RegistersExtraTagAndSupportsInvalidation()
    {
        var cacheService = CreateCacheService();
        var factoryCalls = 0;

        await cacheService.GetOrCreateAsync(
            "multi-tag-key",
            _ =>
            {
                factoryCalls++;
                return Task.FromResult("v1");
            },
            TimeSpan.FromMinutes(5),
            ["tag-initial"]);

        cacheService.TagRegistrationWriteCount.ShouldBe(1);

        // Hit adding a previously unregistered tag updates tag tracking once
        var hit1 = await cacheService.GetOrCreateAsync(
            "multi-tag-key",
            _ =>
            {
                factoryCalls++;
                return Task.FromResult("unexpected");
            },
            TimeSpan.FromMinutes(5),
            ["tag-initial", "tag-extra"]);

        hit1.ShouldBe("v1");
        factoryCalls.ShouldBe(1);
        cacheService.TagRegistrationWriteCount.ShouldBe(2);

        // Subsequent hit with both tags stays on lock-free fast path
        var hit2 = await cacheService.GetOrCreateAsync(
            "multi-tag-key",
            _ =>
            {
                factoryCalls++;
                return Task.FromResult("unexpected");
            },
            TimeSpan.FromMinutes(5),
            ["tag-initial", "tag-extra"]);

        hit2.ShouldBe("v1");
        cacheService.TagRegistrationWriteCount.ShouldBe(2);

        // Invalidate using the added tag
        await cacheService.RemoveByTagAsync("tag-extra");

        var refreshed = await cacheService.GetOrCreateAsync(
            "multi-tag-key",
            _ =>
            {
                factoryCalls++;
                return Task.FromResult("v2");
            },
            TimeSpan.FromMinutes(5),
            ["tag-extra"]);

        refreshed.ShouldBe("v2");
        factoryCalls.ShouldBe(2);
    }

    [Fact]
    public async Task GetOrCreateAsync_HighKeyCount_RepeatedTaggedHitsStayZeroWriteAndInvalidatable()
    {
        var cacheService = CreateCacheService();
        const int keyCount = 2_000;

        for (var i = 0; i < keyCount; i++)
        {
            var value = $"val-{i}";
            await cacheService.GetOrCreateAsync(
                $"high-key:{i}",
                _ => Task.FromResult(value),
                TimeSpan.FromMinutes(5),
                ["bulk-tag"]);
        }

        cacheService.TagRegistrationWriteCount.ShouldBe(keyCount);

        // Re-reading every key should produce zero additional tag-lock writes
        for (var i = 0; i < keyCount; i++)
        {
            var hit = await cacheService.GetOrCreateAsync(
                $"high-key:{i}",
                _ => Task.FromResult("miss"),
                TimeSpan.FromMinutes(5),
                ["bulk-tag"]);
            hit.ShouldBe($"val-{i}");
        }

        cacheService.TagRegistrationWriteCount.ShouldBe(keyCount);

        await cacheService.RemoveByTagAsync("bulk-tag");

        var recomputed = await cacheService.GetOrCreateAsync(
            "high-key:0",
            _ => Task.FromResult("fresh-0"),
            TimeSpan.FromMinutes(5),
            ["bulk-tag"]);

        recomputed.ShouldBe("fresh-0");
    }

    [Fact]
    public async Task S01_01_And_S03_03_EvictionClearsRuntimeCache_PreventsOrphanedTagEntriesAndHitThrash()
    {
        var runtimeCache = new ObjectCacheAppCache();
        var appCaches = new AppCaches(
            runtimeCache,
            NoAppCache.Instance,
            new IsolatedCaches(_ => new ObjectCacheAppCache()));

        var cacheService = new CacheService(
            appCaches,
            Options.Create(new CacheOptions { DefaultTtlSeconds = 300 }),
            distributedCache: null,
            maxTrackedKeys: 20);

        // Insert a short-TTL (5m) key under a custom non-prefix-matching tag
        var taxFactoryCalls = 0;
        var initial = await cacheService.GetOrCreateAsync(
            "nonprefix:tax:custom-rate",
            _ =>
            {
                taxFactoryCalls++;
                return Task.FromResult("rate-v1");
            },
            TimeSpan.FromMinutes(5),
            ["custom-financial-tag"]);
        initial.ShouldBe("rate-v1");

        // Flood with 25 long-TTL (24h) entries to trigger eviction past maxTrackedKeys = 20
        for (var i = 0; i < 25; i++)
        {
            var val = $"flood-{i}";
            await cacheService.GetOrCreateAsync(
                $"flood:key:{i}",
                _ => Task.FromResult(val),
                TimeSpan.FromHours(24),
                ["flood-tag"]);
        }

        // Evicted short-TTL key MUST also be evicted from RuntimeCache (never orphaned stale data!)
        runtimeCache.Get("nonprefix:tax:custom-rate").ShouldBeNull();

        await cacheService.RemoveByTagAsync("custom-financial-tag");

        var afterInvalidation = await cacheService.GetOrCreateAsync(
            "nonprefix:tax:custom-rate",
            _ =>
            {
                taxFactoryCalls++;
                return Task.FromResult("rate-v2");
            },
            TimeSpan.FromMinutes(5),
            ["custom-financial-tag"]);
        afterInvalidation.ShouldBe("rate-v2");
        taxFactoryCalls.ShouldBe(2);

        // Repeated reads of currently tracked keys MUST stay lock-free without cascading eviction thrash
        var writesBeforeReads = cacheService.TagRegistrationWriteCount;
        for (var i = 0; i < 50; i++)
        {
            var hit = await cacheService.GetOrCreateAsync(
                "nonprefix:tax:custom-rate",
                _ => Task.FromResult("should-not-run"),
                TimeSpan.FromMinutes(5),
                ["custom-financial-tag"]);
            hit.ShouldBe("rate-v2");
        }

        cacheService.TagRegistrationWriteCount.ShouldBe(writesBeforeReads);
    }
}
