using System.Text.Json;
using Merchello.Core.Caching.Models;
using Merchello.Core.Caching.Services;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.Security;
using Merchello.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>
/// Regression tests for security, caching, rate limiting, and serialization fixes from the v2 foundation audit.
/// </summary>
public class AuditSecurityRegressionTests
{
    [Fact]
    public void ConfirmationTokenHelper_ValidatesSignedTokenAndRejectsRawOrTamperedTokens()
    {
        var provider = new EphemeralDataProtectionProvider();
        var invoiceId = Guid.NewGuid();
        var otherInvoiceId = Guid.NewGuid();

        var token = ConfirmationTokenHelper.CreateToken(provider, invoiceId, TimeSpan.FromMinutes(30));

        token.ShouldStartWith("ct1:");
        ConfirmationTokenHelper.TryValidateToken(provider, token, invoiceId).ShouldBeTrue();
        ConfirmationTokenHelper.TryValidateToken(provider, token, otherInvoiceId).ShouldBeFalse();
        ConfirmationTokenHelper.TryValidateToken(provider, invoiceId.ToString(), invoiceId).ShouldBeFalse();
        ConfirmationTokenHelper.TryValidateToken(provider, token + "x", invoiceId).ShouldBeFalse();
        ConfirmationTokenHelper.TryValidateToken(provider, null, invoiceId).ShouldBeFalse();

        var expiredToken = ConfirmationTokenHelper.CreateToken(provider, invoiceId, TimeSpan.FromSeconds(-5));
        ConfirmationTokenHelper.TryValidateToken(provider, expiredToken, invoiceId).ShouldBeFalse();
    }

    [Theory]
    [InlineData("http://127.0.0.1/hook", false)]
    [InlineData("https://localhost/hook", true)]
    [InlineData("https://[::ffff:127.0.0.1]/hook", true)]
    [InlineData("https://[64:ff9b::127.0.0.1]/hook", true)]
    [InlineData("https://[2002:7f00:0001::1]/hook", true)]
    [InlineData("https://[2001::1]/hook", true)]
    [InlineData("https://169.254.169.254/latest/meta-data", true)]
    [InlineData("https://10.0.0.1/internal", true)]
    [InlineData("http://93.184.216.34/hook", true)]
    public void UrlSecurityValidator_RejectsUnsafeOrLoopbackOrNonHttpsUrls(string url, bool requireHttps)
    {
        UrlSecurityValidator.TryValidatePublicHttpUrl(url, requireHttps, out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void UrlSecurityValidator_AllowsPublicHttpsIpAndCreatesSafeHandler()
    {
        UrlSecurityValidator.TryValidatePublicHttpUrl("https://93.184.216.34/webhook", requireHttps: true, out var uri, out _)
            .ShouldBeTrue();
        uri.ShouldNotBeNull();

        using var handler = UrlSecurityValidator.CreateSafeSocketsHttpHandler();
        handler.AllowAutoRedirect.ShouldBeFalse();
        handler.ConnectCallback.ShouldNotBeNull();
    }

    [Fact]
    public void ProviderSettingsMaskingHelper_MasksCaseInsensitivelyAndPreservesSecretsOnMaskedUpdate()
    {
        var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(
        [
            new ProviderConfigurationField { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsSensitive = true },
            new ProviderConfigurationField { Key = "accountId", Label = "Account ID", FieldType = ConfigurationFieldType.Text, IsSensitive = false }
        ]);

        var stored = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ApiKey"] = "sk_live_secret_123",
            ["AccountId"] = "1001"
        };

        var masked = ProviderSettingsMaskingHelper.MaskSensitiveValues(stored, sensitiveKeys);
        masked["ApiKey"].ShouldBe(ProviderSettingsMaskingHelper.SensitiveMask);
        masked["AccountId"].ShouldBe("1001");

        var merged = ProviderSettingsMaskingHelper.MergeWithExistingSecrets(
            submitted: new Dictionary<string, string>
            {
                ["apiKey"] = ProviderSettingsMaskingHelper.SensitiveMask,
                ["accountId"] = "2002"
            },
            existing: stored,
            sensitiveKeys: sensitiveKeys);

        merged["apiKey"].ShouldBe("sk_live_secret_123");
        merged["accountId"].ShouldBe("2002");

        var rotated = ProviderSettingsMaskingHelper.MergeWithExistingSecrets(
            submitted: new Dictionary<string, string>
            {
                ["apiKey"] = "sk_live_new_456",
                ["accountId"] = "2002"
            },
            existing: stored,
            sensitiveKeys: sensitiveKeys);

        rotated["apiKey"].ShouldBe("sk_live_new_456");
    }

    [Fact]
    public void DictionaryExtensions_UnwrapsJsonElementsCorrectlyAfterRoundTrip()
    {
        var expectedGuid = Guid.NewGuid();
        var original = new Dictionary<string, object>
        {
            ["str"] = "hello",
            ["amount"] = 12.34m,
            ["count"] = 7,
            ["flag"] = true,
            ["id"] = expectedGuid.ToString()
        };

        var json = JsonSerializer.Serialize(original);
        var roundTripped = JsonSerializer.Deserialize<Dictionary<string, object>>(json)!;

        roundTripped.GetDictValue<string>("str").ShouldBe("hello");
        roundTripped.GetDictValue<decimal>("amount").ShouldBe(12.34m);
        roundTripped.GetDictValue<int>("count").ShouldBe(7);
        roundTripped.GetDictValue<bool>("flag").ShouldBeTrue();
        roundTripped.GetDictValue<Guid>("id").ShouldBe(expectedGuid);
        roundTripped.GetDictValue<string>("missing").ShouldBeNull();
    }

    [Fact]
    public void AtomicRateLimiter_EnforcesLimitAndResetsAfterWindow()
    {
        using var limiter = new AtomicRateLimiter();
        var window = TimeSpan.FromMilliseconds(100);

        limiter.TryAcquire("key-1", 2, window).IsAllowed.ShouldBeTrue();
        limiter.TryAcquire("key-1", 2, window).IsAllowed.ShouldBeTrue();
        limiter.TryAcquire("key-1", 2, window).IsAllowed.ShouldBeFalse();

        limiter.Reset("key-1");
        limiter.TryAcquire("key-1", 2, window).IsAllowed.ShouldBeTrue();
    }

    [Fact]
    public async Task CacheService_CoalescesConcurrentStampedeCallsAndInvalidatesByTag()
    {
        var appCaches = new AppCaches(
            new ObjectCacheAppCache(),
            NoAppCache.Instance,
            new IsolatedCaches(_ => new ObjectCacheAppCache()));
        var cacheService = new CacheService(appCaches, Options.Create(new CacheOptions { DefaultTtlSeconds = 60 }));

        var factoryCalls = 0;
        var tasks = Enumerable.Range(0, 10).Select(_ =>
            cacheService.GetOrCreateAsync(
                "stampede-key",
                async ct =>
                {
                    Interlocked.Increment(ref factoryCalls);
                    await Task.Delay(50, ct);
                    return "computed-value";
                },
                TimeSpan.FromMinutes(1),
                ["tag-a"]));

        var results = await Task.WhenAll(tasks);

        factoryCalls.ShouldBe(1);
        results.ShouldAllBe(r => r == "computed-value");

        await cacheService.RemoveByTagAsync("tag-a");

        var afterInvalidation = await cacheService.GetOrCreateAsync(
            "stampede-key",
            _ =>
            {
                Interlocked.Increment(ref factoryCalls);
                return Task.FromResult("fresh-value");
            },
            TimeSpan.FromMinutes(1),
            ["tag-a"]);

        factoryCalls.ShouldBe(2);
        afterInvalidation.ShouldBe("fresh-value");
    }
}
