using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Shared.Security;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Protocols.UCP.Services;

/// <summary>
/// Service for fetching and caching UCP agent profiles.
/// Agent profiles contain capability configurations including webhook URLs.
/// </summary>
public class UcpAgentProfileService : IUcpAgentProfileService
{
    private const int MaxProfileResponseBytes = 256 * 1024;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ICacheService _cacheService;
    private readonly ILogger<UcpAgentProfileService> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public UcpAgentProfileService(
        IHttpClientFactory httpClientFactory,
        ICacheService cacheService,
        ILogger<UcpAgentProfileService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cacheService = cacheService;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<UcpAgentProfile?> GetProfileAsync(string profileUri, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(profileUri))
        {
            return null;
        }

        // Validate URI format and block local/private targets
        if (!UrlSecurityValidator.TryValidatePublicHttpUrl(
                profileUri,
                requireHttps: true,
                out var uri,
                out var validationError) ||
            uri == null)
        {
            _logger.LogWarning(
                "Rejected UCP agent profile URI {ProfileUri}. Reason: {Reason}",
                profileUri,
                validationError);
            return null;
        }

        // Create cache key from hash of the profile URI.
        // Avoid tagging arbitrary external-URI keys in CacheService tag indices to prevent unbounded tag growth.
        var cacheKey = CreateCacheKey(profileUri);

        return await _cacheService.GetOrCreateAsync(
            cacheKey,
            async _ => await FetchProfileAsync(uri, ct),
            ProtocolCacheDurations.AgentProfileCache,
            tags: null,
            ct);
    }

    /// <inheritdoc />
    public string? GetOrderWebhookUrl(UcpAgentProfile? profile)
    {
        if (profile?.Ucp?.Capabilities == null)
        {
            return null;
        }

        // Find the Order capability and extract the webhook URL
        var orderCapability = profile.Ucp.Capabilities
            .FirstOrDefault(c => string.Equals(c.Name, UcpCapabilityNames.Order, StringComparison.OrdinalIgnoreCase));

        return orderCapability?.Config?.WebhookUrl;
    }

    private async Task<UcpAgentProfile?> FetchProfileAsync(Uri profileUri, CancellationToken ct)
    {
        try
        {
            _logger.LogDebug("Fetching agent profile from {ProfileUri}", profileUri);

            var client = _httpClientFactory.CreateClient("UcpAgentProfile");

            using var request = new HttpRequestMessage(HttpMethod.Get, profileUri);
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("User-Agent", "Merchello-UCP/1.0");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(FetchTimeout);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Failed to fetch agent profile from {ProfileUri}. Status: {StatusCode}",
                    profileUri,
                    response.StatusCode);
                return null;
            }

            if (response.Content.Headers.ContentLength is > MaxProfileResponseBytes)
            {
                _logger.LogWarning(
                    "Rejected UCP agent profile from {ProfileUri} because Content-Length ({Length} bytes) exceeds limit ({MaxBytes} bytes)",
                    profileUri,
                    response.Content.Headers.ContentLength,
                    MaxProfileResponseBytes);
                return null;
            }

            var content = await ReadBoundedResponseStringAsync(response.Content, MaxProfileResponseBytes, timeoutCts.Token);
            if (content == null)
            {
                _logger.LogWarning(
                    "Rejected UCP agent profile from {ProfileUri} because response body exceeded {MaxBytes} bytes",
                    profileUri,
                    MaxProfileResponseBytes);
                return null;
            }

            var profile = JsonSerializer.Deserialize<UcpAgentProfile>(content, JsonOptions);

            if (profile != null)
            {
                _logger.LogInformation(
                    "Successfully fetched agent profile from {ProfileUri}. Agent: {AgentName}, Capabilities: {CapabilityCount}",
                    profileUri,
                    profile.Name ?? "unknown",
                    profile.Ucp?.Capabilities?.Count ?? 0);
            }

            return profile;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Timeout fetching agent profile from {ProfileUri}", profileUri);
            return null;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "HTTP error fetching agent profile from {ProfileUri}", profileUri);
            return null;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse agent profile from {ProfileUri}", profileUri);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error fetching agent profile from {ProfileUri}", profileUri);
            return null;
        }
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

    private static string CreateCacheKey(string profileUri)
    {
        // Hash the URI for a consistent-length cache key
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(profileUri));
        var hashString = Convert.ToHexString(hash)[..16].ToLowerInvariant();
        return $"{ProtocolCacheKeys.AgentProfilePrefix}{hashString}";
    }
}
