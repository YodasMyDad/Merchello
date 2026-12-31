using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ProductFeeds.Services;

public class GoogleAutoDiscountService(
    IHttpClientFactory httpClientFactory,
    ICacheService cacheService,
    IOptions<ProductFeedSettings> settings,
    ILogger<GoogleAutoDiscountService> logger,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IGoogleAutoDiscountService
{
    private const string CacheKey = "merchello:google-auto-discount:public-keys";
    private const string CacheTag = "merchello:google-auto-discount";
    private static readonly TimeSpan KeyCacheTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan ForceRefreshCooldown = TimeSpan.FromMinutes(5);
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    private static readonly ConcurrentDictionary<string, long> LastForceRefreshTicksByUrl = new(StringComparer.OrdinalIgnoreCase);

    internal static void ResetRefreshCooldownForTesting()
    {
        LastForceRefreshTicksByUrl.Clear();
    }

    private sealed record CachedPublicKeySet(
        Dictionary<string, string> KeysByKid,
        List<string> AllKeys);

    public async Task<GoogleAutoDiscountResult?> ValidateAndParseAsync(
        string pv2Token,
        string expectedMerchantId,
        CancellationToken ct = default)
    {
        try
        {
            var parts = pv2Token.Split('.');
            if (parts.Length != 3)
            {
                logger.LogDebug("Google auto discount JWT has invalid structure (expected 3 parts, got {Count}).", parts.Length);
                return null;
            }

            var headerJson = Base64UrlDecode(parts[0]);
            var payloadJson = Base64UrlDecode(parts[1]);
            var signature = Base64UrlDecodeBytes(parts[2]);

            if (headerJson == null || payloadJson == null || signature == null)
            {
                logger.LogDebug("Google auto discount JWT base64url decoding failed.");
                return null;
            }

            string? kid;
            using (var headerDoc = JsonDocument.Parse(headerJson))
            {
                var header = headerDoc.RootElement;
                if (header.ValueKind != JsonValueKind.Object)
                {
                    logger.LogDebug("Google auto discount JWT header is not a JSON object.");
                    return null;
                }

                var alg = GetStringClaim(header, "alg");
                if (!string.Equals(alg, "ES256", StringComparison.Ordinal))
                {
                    logger.LogDebug("Google auto discount JWT has unsupported alg '{Alg}' (expected ES256).", alg);
                    return null;
                }

                kid = GetStringClaim(header, "kid");
            }

            using var payloadDoc = JsonDocument.Parse(payloadJson);
            var payload = payloadDoc.RootElement;
            if (payload.ValueKind != JsonValueKind.Object)
            {
                logger.LogDebug("Google auto discount JWT payload is not a JSON object.");
                return null;
            }

            // Verify merchant ID matches before doing expensive signature verification
            var merchantId = GetStringClaim(payload, "m");
            if (!string.Equals(merchantId, expectedMerchantId, StringComparison.Ordinal))
            {
                logger.LogDebug("Google auto discount merchant ID mismatch: expected {Expected}, got {Actual}.",
                    expectedMerchantId, merchantId);
                return null;
            }

            // Check expiration (supports both integer and floating-point JSON NumericDate)
            if (!TryGetUnixExpiration(payload, out var expUnix))
            {
                logger.LogDebug("Google auto discount JWT missing or invalid exp claim.");
                return null;
            }

            var expiresUtc = DateTimeOffset.FromUnixTimeSeconds(expUnix).UtcDateTime;
            if (expiresUtc <= DateTime.UtcNow)
            {
                logger.LogDebug("Google auto discount JWT has expired (exp: {Expiry}).", expiresUtc);
                return null;
            }

            // Verify signature with JWKS kid selection and single forced cache refresh retry on rotation
            var signedData = Encoding.UTF8.GetBytes($"{parts[0]}.{parts[1]}");
            var verified = await VerifyWithKeyRotationRetryAsync(kid, signedData, signature, ct);
            if (!verified)
            {
                logger.LogWarning("Google auto discount JWT signature verification failed.");
                return null;
            }

            // Parse remaining claims
            var discountedPrice = GetDecimalClaim(payload, "p");
            var discountPercentage = GetIntClaim(payload, "dp");
            var discountCode = GetStringClaim(payload, "dc");
            var currencyCode = GetStringClaim(payload, "c");
            var offerId = GetStringClaim(payload, "o");

            if (discountedPrice == null)
            {
                logger.LogDebug("Google auto discount JWT missing required price claim 'p'.");
                return null;
            }

            return new GoogleAutoDiscountResult
            {
                DiscountedPrice = discountedPrice.Value,
                DiscountPercentage = discountPercentage ?? 0,
                DiscountCode = discountCode ?? string.Empty,
                CurrencyCode = currencyCode ?? string.Empty,
                MerchantId = merchantId ?? string.Empty,
                OfferId = await ResolveVariantIdAsync(offerId, ct) ?? offerId ?? string.Empty,
                ExpiresUtc = expiresUtc
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unexpected error validating Google auto discount JWT.");
            return null;
        }
    }

    /// <summary>
    /// Finds the variant of a feed item ID: a variant ID, or a SKU when the feed uses SKUs as item IDs. Only products of
    /// the active store count. Null when no variant or more than one has this item ID, because the discounted price could
    /// then be for another product.
    /// </summary>
    private async Task<string?> ResolveVariantIdAsync(string? offerId, CancellationToken ct)
    {
        if (efCoreScopeProvider == null || string.IsNullOrWhiteSpace(offerId))
        {
            return null;
        }

        var allowedRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        var sku = NormalizeWhitespace(offerId);
        var hasSpace = sku.Contains(' ');
        var isId = Guid.TryParse(sku, out var id);

        using var scope = efCoreScopeProvider.CreateScope();
        var candidates = await scope.ExecuteWithContextAsync(async db =>
            await db.Products
                .AsNoTracking()
                .Where(p => (isId && p.Id == id) ||
                            (!p.RemoveFromFeed &&
                             p.ProductRoot.Status == ProductStatus.Active &&
                             p.Sku != null &&
                             (p.Sku.Trim() == sku || (hasSpace && p.Sku.Contains("  ")))))
                .Select(p => new { p.Id, p.ProductRootId, p.Sku })
                .ToListAsync(ct));
        scope.Complete();

        candidates.RemoveAll(p => allowedRootIds != null && !allowedRootIds.Contains(p.ProductRootId));
        if (isId && candidates.Exists(p => p.Id == id))
        {
            return id.ToString();
        }

        var matches = candidates.Where(p => string.Equals(NormalizeWhitespace(p.Sku!), sku, StringComparison.Ordinal)).ToList();
        if (matches.Count == 1)
        {
            return matches[0].Id.ToString();
        }

        logger.LogWarning(
            "Google auto discount is not applied: {Count} variants in this store have the item ID '{OfferId}'.",
            matches.Count,
            offerId);
        return null;
    }

    /// <summary>
    /// Google removes spaces at the ends of an item ID and keeps one of several spaces in a row.
    /// </summary>
    private static string NormalizeWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private async Task<bool> VerifyWithKeyRotationRetryAsync(
        string? kid,
        byte[] signedData,
        byte[] signature,
        CancellationToken ct)
    {
        var keySet = await GetPublicKeySetAsync(forceRefresh: false, ct);
        if (keySet == null)
        {
            logger.LogWarning("Failed to retrieve Google auto discount public keys.");
            return false;
        }

        var (verified, shouldRetryWithRefresh) = TryVerifyAgainstKeySet(keySet, kid, signedData, signature);
        if (verified)
        {
            return true;
        }

        if (!shouldRetryWithRefresh)
        {
            return false;
        }

        var refreshedKeySet = await GetPublicKeySetAsync(forceRefresh: true, ct, kid);
        if (refreshedKeySet == null)
        {
            return false;
        }

        return TryVerifyAgainstKeySet(refreshedKeySet, kid, signedData, signature).Verified;
    }

    private static (bool Verified, bool ShouldRetryWithRefresh) TryVerifyAgainstKeySet(
        CachedPublicKeySet keySet,
        string? kid,
        byte[] signedData,
        byte[] signature)
    {
        if (!string.IsNullOrWhiteSpace(kid))
        {
            if (keySet.KeysByKid.TryGetValue(kid, out var matchedKey))
            {
                return (VerifyEs256Signature(matchedKey, signedData, signature), false);
            }

            // If endpoint returned PEM-only without kids, try all keys before deciding to refresh
            if (keySet.KeysByKid.Count == 0 && keySet.AllKeys.Count > 0)
            {
                foreach (var candidateKey in keySet.AllKeys)
                {
                    if (VerifyEs256Signature(candidateKey, signedData, signature))
                    {
                        return (true, false);
                    }
                }
            }

            // Unknown kid -> force single JWKS cache refresh
            return (false, true);
        }

        foreach (var candidateKey in keySet.AllKeys)
        {
            if (VerifyEs256Signature(candidateKey, signedData, signature))
            {
                return (true, false);
            }
        }

        return (false, true);
    }

    private async Task<CachedPublicKeySet?> GetPublicKeySetAsync(bool forceRefresh, CancellationToken ct, string? triggerKid = null)
    {
        try
        {
            if (!forceRefresh)
            {
                return await cacheService.GetOrCreateAsync(
                    CacheKey,
                    FetchPublicKeySetAsync,
                    KeyCacheTtl,
                    [CacheTag],
                    ct);
            }

            var urlKey = settings.Value.GoogleAutoDiscountPublicKeyUrl ?? string.Empty;
            var beforeWaitTicks = DateTime.UtcNow.Ticks;

            if (IsWithinForceRefreshCooldown(urlKey, beforeWaitTicks, out _))
            {
                logger.LogDebug(
                    "Throttled forced Google auto discount JWKS refresh (within {CooldownSeconds}s cooldown).",
                    ForceRefreshCooldown.TotalSeconds);
                return null;
            }

            await RefreshGate.WaitAsync(ct);
            try
            {
                var nowTicks = DateTime.UtcNow.Ticks;
                if (IsWithinForceRefreshCooldown(urlKey, nowTicks, out var lastRefreshTicks))
                {
                    if (lastRefreshTicks >= beforeWaitTicks)
                    {
                        // Another caller just completed a refresh while we waited; reuse the freshly cached keyset.
                        return await cacheService.GetOrCreateAsync(
                            CacheKey,
                            FetchPublicKeySetAsync,
                            KeyCacheTtl,
                            [CacheTag],
                            ct);
                    }

                    logger.LogDebug(
                        "Throttled forced Google auto discount JWKS refresh after acquiring gate (within {CooldownSeconds}s cooldown).",
                        ForceRefreshCooldown.TotalSeconds);
                    return null;
                }

                if (LastForceRefreshTicksByUrl.Count >= 64)
                {
                    LastForceRefreshTicksByUrl.Clear();
                }

                // Stamp cooldown before outbound HTTP call so failed/slow fetches cannot amplify traffic.
                LastForceRefreshTicksByUrl[urlKey] = nowTicks;

                logger.LogInformation(
                    "Google auto discount JWT key '{Kid}' not found in cached JWKS; refreshing public keys once.",
                    triggerKid ?? "(none)");

                // Fetch replacement keyset FIRST without evicting the existing valid cache entry.
                var refreshed = await FetchPublicKeySetAsync(ct);
                if (refreshed == null || (refreshed.KeysByKid.Count == 0 && refreshed.AllKeys.Count == 0))
                {
                    logger.LogWarning(
                        "Forced Google auto discount JWKS refresh returned no valid keys; preserving existing cached keyset.");
                    return null;
                }

                // Swap cached keyset only after receiving a valid replacement response.
                await cacheService.RemoveAsync(CacheKey, ct);
                await cacheService.GetOrCreateAsync(
                    CacheKey,
                    _ => Task.FromResult<CachedPublicKeySet?>(refreshed),
                    KeyCacheTtl,
                    [CacheTag],
                    ct);

                return refreshed;
            }
            finally
            {
                RefreshGate.Release();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch Google auto discount public keys from {Url}.",
                settings.Value.GoogleAutoDiscountPublicKeyUrl);
            return null;
        }
    }

    private async Task<CachedPublicKeySet?> FetchPublicKeySetAsync(CancellationToken token)
    {
        var client = httpClientFactory.CreateClient("GoogleAutoDiscount");
        using var response = await client.GetAsync(settings.Value.GoogleAutoDiscountPublicKeyUrl, token);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(token);
        return ParsePublicKeySet(json);
    }

    private static bool IsWithinForceRefreshCooldown(string urlKey, long nowTicks, out long lastRefreshTicks)
    {
        if (LastForceRefreshTicksByUrl.TryGetValue(urlKey, out lastRefreshTicks))
        {
            return nowTicks - lastRefreshTicks < ForceRefreshCooldown.Ticks;
        }

        lastRefreshTicks = 0;
        return false;
    }

    private static CachedPublicKeySet? ParsePublicKeySet(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        var keysByKid = new Dictionary<string, string>(StringComparer.Ordinal);
        var allKeys = new List<string>();

        var trimmed = responseBody.TrimStart();
        if (!trimmed.StartsWith('{'))
        {
            allKeys.Add(responseBody);
            return new CachedPublicKeySet(keysByKid, allKeys);
        }

        using var doc = JsonDocument.Parse(responseBody);
        var root = doc.RootElement;

        if (root.TryGetProperty("keys", out var keysArray) &&
            keysArray.ValueKind == JsonValueKind.Array &&
            keysArray.GetArrayLength() > 0)
        {
            foreach (var keyElement in keysArray.EnumerateArray())
            {
                if (keyElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var rawKey = keyElement.GetRawText();
                allKeys.Add(rawKey);

                if (keyElement.TryGetProperty("kid", out var kidProp) &&
                    kidProp.ValueKind == JsonValueKind.String)
                {
                    var keyId = kidProp.GetString();
                    if (!string.IsNullOrWhiteSpace(keyId))
                    {
                        keysByKid[keyId] = rawKey;
                    }
                }
            }

            return allKeys.Count > 0 ? new CachedPublicKeySet(keysByKid, allKeys) : null;
        }

        if (root.TryGetProperty("key", out var keyProp) && keyProp.ValueKind == JsonValueKind.String)
        {
            var pem = keyProp.GetString();
            if (!string.IsNullOrWhiteSpace(pem))
            {
                allKeys.Add(pem);
                return new CachedPublicKeySet(keysByKid, allKeys);
            }
        }

        allKeys.Add(responseBody);
        return new CachedPublicKeySet(keysByKid, allKeys);
    }

    private static bool VerifyEs256Signature(string publicKeyData, byte[] data, byte[] signature)
    {
        try
        {
            using var ecdsa = ECDsa.Create();

            // Try JWK format first
            if (publicKeyData.TrimStart().StartsWith('{'))
            {
                using var jwkDoc = JsonDocument.Parse(publicKeyData);
                var jwk = jwkDoc.RootElement;
                if (jwk.TryGetProperty("x", out var xProp) &&
                    jwk.TryGetProperty("y", out var yProp) &&
                    xProp.ValueKind == JsonValueKind.String &&
                    yProp.ValueKind == JsonValueKind.String)
                {
                    var x = Base64UrlDecodeBytes(xProp.GetString()!);
                    var y = Base64UrlDecodeBytes(yProp.GetString()!);
                    if (x != null && y != null)
                    {
                        var parameters = new ECParameters
                        {
                            Curve = ECCurve.NamedCurves.nistP256,
                            Q = new ECPoint { X = x, Y = y }
                        };
                        ecdsa.ImportParameters(parameters);
                    }
                    else
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }
            }
            else
            {
                // PEM format
                ecdsa.ImportFromPem(publicKeyData);
            }

            // JWT ES256 uses IEEE P1363 format (r || s, 64 bytes)
            // If signature is in DER format, verify with DER format
            if (signature.Length != 64)
            {
                return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            }

            return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetUnixExpiration(JsonElement payload, out long expUnix)
    {
        expUnix = 0;
        if (!payload.TryGetProperty("exp", out var expElement) || expElement.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        if (expElement.TryGetInt64(out expUnix))
        {
            return true;
        }

        if (expElement.TryGetDouble(out var doubleExp) &&
            !double.IsNaN(doubleExp) &&
            !double.IsInfinity(doubleExp) &&
            doubleExp >= long.MinValue &&
            doubleExp <= long.MaxValue)
        {
            expUnix = (long)Math.Floor(doubleExp);
            return true;
        }

        return false;
    }

    private static string? Base64UrlDecode(string input)
    {
        var bytes = Base64UrlDecodeBytes(input);
        return bytes != null ? Encoding.UTF8.GetString(bytes) : null;
    }

    private static byte[]? Base64UrlDecodeBytes(string input)
    {
        try
        {
            var padded = input
                .Replace('-', '+')
                .Replace('_', '/');

            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
            }

            return Convert.FromBase64String(padded);
        }
        catch
        {
            return null;
        }
    }

    private static string? GetStringClaim(JsonElement payload, string name)
    {
        if (payload.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static decimal? GetDecimalClaim(JsonElement payload, string name)
    {
        if (payload.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number)
        {
            return prop.GetDecimal();
        }

        return null;
    }

    private static int? GetIntClaim(JsonElement payload, string name)
    {
        if (payload.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number)
        {
            if (prop.TryGetInt32(out var intVal))
            {
                return intVal;
            }

            if (prop.TryGetDecimal(out var decVal))
            {
                return (int)Math.Round(decVal, MidpointRounding.AwayFromZero);
            }
        }

        return null;
    }
}
