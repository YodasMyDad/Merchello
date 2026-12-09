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
}
