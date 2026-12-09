using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Shared.Security;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Protocols.UCP.Services;

/// <summary>
/// Fetches, validates, and caches UCP v2026-08-25 platform profiles with SSRF protection,
/// >=60s cache TTL floor, short negative caching, namespace authority binding checks,
/// and rate-limited key-rotation cache refresh.
/// </summary>
public partial class UcpAgentProfileService(
    IHttpClientFactory httpClientFactory,
    ICacheService cacheService,
    ILogger<UcpAgentProfileService> logger) : IUcpAgentProfileService
{
    private const int MaxProfileResponseBytes = 256 * 1024;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MinCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxCacheTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ForceRefreshCooldown = TimeSpan.FromSeconds(60);
    private const int MaxNegativeCacheEntries = 2_000;
    internal const int MaxForceRefreshEntries = 2_000;

    private static readonly ConcurrentDictionary<string, (UcpAgentProfileFetchResult Result, DateTimeOffset ExpiresAt)> NegativeCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> LastForceRefreshByOrigin = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ForceRefreshLock = new();

    internal static void ClearCachesForTesting()
    {
        NegativeCache.Clear();
        lock (ForceRefreshLock)
        {
            LastForceRefreshByOrigin.Clear();
        }
    }

    internal static int ForceRefreshEntryCount => LastForceRefreshByOrigin.Count;

    internal static void SeedForceRefreshEntryForTesting(string originKey, DateTimeOffset timestampUtc)
    {
        lock (ForceRefreshLock)
        {
            LastForceRefreshByOrigin[originKey] = timestampUtc;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled)]
    private static partial Regex VersionDateRegex();

    public async Task<UcpAgentProfile?> GetProfileAsync(string profileUri, CancellationToken ct = default)
    {
        var result = await FetchProfileAsync(profileUri, forceRefresh: false, ct);
        return result.Profile;
    }

    public async Task<UcpAgentProfileFetchResult> FetchProfileAsync(
        string profileUri,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(profileUri))
        {
            return UcpAgentProfileFetchResult.InvalidUrl("Profile URI is required.");
        }

        if (!UrlSecurityValidator.TryValidatePublicHttpUrl(
                profileUri,
                requireHttps: true,
                out var uri,
                out var validationError) ||
            uri == null)
        {
            logger.LogWarning(
                "Rejected UCP agent profile URI {ProfileUri}. Reason: {Reason}",
                profileUri,
                validationError);
            return UcpAgentProfileFetchResult.InvalidUrl($"Invalid or disallowed profile URL: {validationError}");
        }

        var canonicalUri = CanonicalizeUri(uri);
        var cacheKey = CreateCacheKey(canonicalUri);
        var originKey = $"{uri.Scheme}://{uri.Authority}";

        if (forceRefresh)
        {
            var now = DateTimeOffset.UtcNow;
            if (LastForceRefreshByOrigin.TryGetValue(originKey, out var lastRefresh) &&
                now - lastRefresh < ForceRefreshCooldown)
            {
                logger.LogDebug(
                    "Throttled forced profile refresh for origin {Origin} (within {Cooldown}s cooldown).",
                    originKey,
                    ForceRefreshCooldown.TotalSeconds);
            }
            else
            {
                RecordForceRefresh(originKey, now);
                NegativeCache.TryRemove(cacheKey, out _);
                await cacheService.RemoveAsync(cacheKey, ct);
            }
        }
        else if (NegativeCache.TryGetValue(cacheKey, out var negativeEntry))
        {
            if (DateTimeOffset.UtcNow < negativeEntry.ExpiresAt)
            {
                return negativeEntry.Result;
            }

            NegativeCache.TryRemove(cacheKey, out _);
        }

        UcpAgentProfileFetchResult? freshResult = null;

        var cachedProfile = await cacheService.GetOrCreateAsync(
            cacheKey,
            async token =>
            {
                freshResult = await FetchAndValidateProfileAsync(uri, token);
                return freshResult.Profile;
            },
            ProtocolCacheDurations.AgentProfileCache,
            tags: null,
            ct);

        if (freshResult != null)
        {
            if (!freshResult.Success)
            {
                RecordNegativeCache(cacheKey, freshResult);
            }

            return freshResult;
        }

        if (cachedProfile != null)
        {
            return UcpAgentProfileFetchResult.Ok(cachedProfile);
        }

        return UcpAgentProfileFetchResult.Unreachable($"Unable to fetch agent profile from '{canonicalUri}'.");
    }

    public string? GetOrderWebhookUrl(UcpAgentProfile? profile)
    {
        if (profile?.Ucp?.Capabilities == null)
        {
            return null;
        }

        foreach (var (name, entries) in profile.Ucp.Capabilities)
        {
            if (string.Equals(name, UcpCapabilityNames.Order, StringComparison.OrdinalIgnoreCase) &&
                entries != null)
            {
                var webhookUrl = entries
                    .Select(e => e.Config?.WebhookUrl)
                    .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url));

                if (!string.IsNullOrWhiteSpace(webhookUrl))
                {
                    return webhookUrl;
                }
            }
        }

        return null;
    }

    private async Task<UcpAgentProfileFetchResult> FetchAndValidateProfileAsync(Uri profileUri, CancellationToken ct)
    {
        try
        {
            logger.LogDebug("Fetching UCP platform profile from {ProfileUri}", profileUri);

            var client = httpClientFactory.CreateClient("UcpAgentProfile");

            using var request = new HttpRequestMessage(HttpMethod.Get, profileUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("User-Agent", "Merchello-UCP/2026-08-25");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(FetchTimeout);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Failed to fetch UCP agent profile from {ProfileUri}. Status: {StatusCode}",
                    profileUri,
                    response.StatusCode);
                return UcpAgentProfileFetchResult.Unreachable(
                    $"Profile endpoint returned HTTP {(int)response.StatusCode}.");
            }

            if (response.Content.Headers.ContentLength is > MaxProfileResponseBytes)
            {
                logger.LogWarning(
                    "Rejected UCP agent profile from {ProfileUri} because Content-Length ({Length}) exceeds limit ({MaxBytes})",
                    profileUri,
                    response.Content.Headers.ContentLength,
                    MaxProfileResponseBytes);
                return UcpAgentProfileFetchResult.Malformed(
                    $"Profile document exceeds maximum allowed size of {MaxProfileResponseBytes} bytes.");
            }

            var content = await ReadBoundedResponseStringAsync(response.Content, MaxProfileResponseBytes, timeoutCts.Token);
            if (content == null)
            {
                logger.LogWarning(
                    "Rejected UCP agent profile from {ProfileUri} because body exceeded {MaxBytes} bytes",
                    profileUri,
                    MaxProfileResponseBytes);
                return UcpAgentProfileFetchResult.Malformed(
                    $"Profile document exceeds maximum allowed size of {MaxProfileResponseBytes} bytes.");
            }

            var validationResult = ParseAndValidateProfile(content, profileUri);
            if (validationResult.Success && validationResult.Profile != null)
            {
                logger.LogInformation(
                    "Fetched UCP platform profile from {ProfileUri}. Version={Version}, Capabilities={CapabilityCount}, Keys={KeyCount}",
                    profileUri,
                    validationResult.Profile.Ucp?.Version ?? "unspecified",
                    validationResult.Profile.Ucp?.Capabilities?.Count ?? 0,
                    validationResult.Profile.Keys?.Count ?? 0);
            }

            return validationResult;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Timeout fetching UCP agent profile from {ProfileUri}", profileUri);
            return UcpAgentProfileFetchResult.Unreachable("Timed out fetching agent profile.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "HTTP error fetching UCP agent profile from {ProfileUri}", profileUri);
            return UcpAgentProfileFetchResult.Unreachable("Network error fetching agent profile.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error fetching UCP agent profile from {ProfileUri}", profileUri);
            return UcpAgentProfileFetchResult.Unreachable("Unexpected error fetching agent profile.");
        }
    }

    private UcpAgentProfileFetchResult ParseAndValidateProfile(string content, Uri profileUri)
    {
        try
        {
            var profile = JsonSerializer.Deserialize<UcpAgentProfile>(content, JsonOptions);
            if (profile?.Ucp == null)
            {
                return UcpAgentProfileFetchResult.Malformed("Profile document is missing required 'ucp' object.");
            }

            if (string.IsNullOrWhiteSpace(profile.Ucp.Version) ||
                !VersionDateRegex().IsMatch(profile.Ucp.Version.Trim()))
            {
                return UcpAgentProfileFetchResult.Malformed("Profile 'ucp.version' must be a valid YYYY-MM-DD version string.");
            }

            // Per profile.json: private key material MUST NEVER appear in a published profile
            if (profile.ContainsPrivateKeyMaterial())
            {
                logger.LogWarning("Rejected UCP platform profile {ProfileUri} containing forbidden private JWK fields.", profileUri);
                return UcpAgentProfileFetchResult.Malformed("Profile 'keys[]' must contain public keys only.");
            }

            // Validate namespace authority binding on declared capability schemas (per UCP v2026-08-25 overview)
            if (profile.Ucp.Capabilities != null)
            {
                foreach (var (capName, entries) in profile.Ucp.Capabilities)
                {
                    if (entries == null)
                    {
                        continue;
                    }

                    foreach (var entry in entries)
                    {
                        if (!string.IsNullOrWhiteSpace(entry.Schema) &&
                            !UcpCapabilityNegotiator.ValidateNamespaceAuthorityBinding(capName, entry.Schema))
                        {
                            logger.LogWarning(
                                "Rejected UCP profile {ProfileUri}: capability '{CapName}' schema '{Schema}' violates namespace authority binding.",
                                profileUri,
                                capName,
                                entry.Schema);
                            return UcpAgentProfileFetchResult.Malformed(
                                $"Capability '{capName}' schema URL violates namespace authority binding.");
                        }
                    }
                }
            }

            return UcpAgentProfileFetchResult.Ok(profile);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to parse UCP agent profile JSON from {ProfileUri}", profileUri);
            return UcpAgentProfileFetchResult.Malformed("Profile document is not valid UCP JSON.");
        }
    }

    private static void RecordForceRefresh(string originKey, DateTimeOffset now)
    {
        lock (ForceRefreshLock)
        {
            foreach (var kvp in LastForceRefreshByOrigin)
            {
                if (now - kvp.Value >= ForceRefreshCooldown)
                {
                    LastForceRefreshByOrigin.TryRemove(kvp.Key, out _);
                }
            }

            if (LastForceRefreshByOrigin.Count >= MaxForceRefreshEntries &&
                !LastForceRefreshByOrigin.ContainsKey(originKey))
            {
                var toEvictCount = Math.Max(1, LastForceRefreshByOrigin.Count - (MaxForceRefreshEntries * 9 / 10));
                var oldestOrigins = LastForceRefreshByOrigin
                    .OrderBy(kvp => kvp.Value)
                    .Take(toEvictCount)
                    .Select(kvp => kvp.Key)
                    .ToList();

                foreach (var oldOrigin in oldestOrigins)
                {
                    LastForceRefreshByOrigin.TryRemove(oldOrigin, out _);
                }
            }

            LastForceRefreshByOrigin[originKey] = now;
        }
    }

    private static void RecordNegativeCache(string cacheKey, UcpAgentProfileFetchResult failure)
    {
        var now = DateTimeOffset.UtcNow;
        if (NegativeCache.Count >= MaxNegativeCacheEntries)
        {
            foreach (var kvp in NegativeCache)
            {
                if (kvp.Value.ExpiresAt <= now)
                {
                    NegativeCache.TryRemove(kvp.Key, out _);
                }
            }

            // Hard cap protection against DoS with distinct invalid URIs
            if (NegativeCache.Count >= MaxNegativeCacheEntries)
            {
                NegativeCache.Clear();
            }
        }

        NegativeCache[cacheKey] = (failure, now.Add(NegativeCacheTtl));
    }

    public static TimeSpan ComputeEffectiveCacheDuration(CacheControlHeaderValue? cacheControl)
    {
        if (cacheControl?.MaxAge is { } maxAge)
        {
            if (maxAge < MinCacheTtl)
            {
                return MinCacheTtl;
            }

            return maxAge > MaxCacheTtl ? MaxCacheTtl : maxAge;
        }

        return ProtocolCacheDurations.AgentProfileCache;
    }

    private static async Task<string?> ReadBoundedResponseStringAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        var totalRead = 0;

        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static string CanonicalizeUri(Uri uri)
    {
        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant()
        };
        if (uri.IsDefaultPort)
        {
            builder.Port = -1;
        }

        return builder.Uri.AbsoluteUri;
    }

    private static string CreateCacheKey(string canonicalUri)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalUri));
        var hashString = Convert.ToHexString(hash)[..32].ToLowerInvariant();
        return $"{ProtocolCacheKeys.AgentProfilePrefix}{hashString}";
    }
}
