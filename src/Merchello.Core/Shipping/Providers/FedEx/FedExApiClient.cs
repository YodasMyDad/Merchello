using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Shipping.Providers.FedEx.Models;

namespace Merchello.Core.Shipping.Providers.FedEx;

/// <summary>
/// HTTP client for FedEx REST API with OAuth2 authentication.
/// </summary>
public class FedExApiClient : IDisposable
{
    private const string ProductionBaseUrl = "https://api.fedex.com";
    private const string SandboxBaseUrl = "https://apis-sandbox.fedex.com";

    private sealed record CachedToken(string AccessToken, DateTime ExpiryUtc);

    private static readonly ConcurrentDictionary<string, CachedToken> SharedTokenCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SharedTokenLocks = new(StringComparer.Ordinal);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly string _accountNumber;
    private readonly string _grantType;
    private readonly string? _childKey;
    private readonly string? _childSecret;
    private readonly bool _useSandbox;
    private readonly string _tokenCacheKey;

    /// <summary>
    /// Creates a new FedEx API client.
    /// </summary>
    /// <param name="clientId">FedEx API Key (Client ID).</param>
    /// <param name="clientSecret">FedEx Secret Key (Client Secret).</param>
    /// <param name="accountNumber">FedEx Account Number.</param>
    /// <param name="grantType">OAuth grant type (for example client_credentials or csp_credentials).</param>
    /// <param name="childKey">Optional child key for parent-child/CSP auth flows.</param>
    /// <param name="childSecret">Optional child secret for parent-child/CSP auth flows.</param>
    /// <param name="useSandbox">Whether to use sandbox environment.</param>
    public FedExApiClient(
        string clientId,
        string clientSecret,
        string accountNumber,
        string grantType = "client_credentials",
        string? childKey = null,
        string? childSecret = null,
        bool useSandbox = true)
    {
        _clientId = clientId;
        _clientSecret = clientSecret;
        _accountNumber = accountNumber;
        _grantType = grantType;
        _childKey = childKey;
        _childSecret = childSecret;
        _useSandbox = useSandbox;
        _tokenCacheKey = ComputeTokenCacheKey(BaseUrl, clientId, clientSecret, grantType, childKey, childSecret);

        // Create our own HttpClient with automatic decompression enabled
        // FedEx API returns gzip-compressed responses
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _httpClient = new HttpClient(handler);
        _ownsHttpClient = true;
    }

    /// <summary>
    /// Creates a new FedEx API client with a provided HttpClient.
    /// Note: The provided HttpClient must be configured to handle gzip decompression.
    /// </summary>
    /// <param name="httpClient">HTTP client instance (must handle gzip decompression).</param>
    /// <param name="clientId">FedEx API Key (Client ID).</param>
    /// <param name="clientSecret">FedEx Secret Key (Client Secret).</param>
    /// <param name="accountNumber">FedEx Account Number.</param>
    /// <param name="grantType">OAuth grant type (for example client_credentials or csp_credentials).</param>
    /// <param name="childKey">Optional child key for parent-child/CSP auth flows.</param>
    /// <param name="childSecret">Optional child secret for parent-child/CSP auth flows.</param>
    /// <param name="useSandbox">Whether to use sandbox environment.</param>
    public FedExApiClient(
        HttpClient httpClient,
        string clientId,
        string clientSecret,
        string accountNumber,
        string grantType = "client_credentials",
        string? childKey = null,
        string? childSecret = null,
        bool useSandbox = true)
    {
        _httpClient = httpClient;
        _ownsHttpClient = false;
        _clientId = clientId;
        _clientSecret = clientSecret;
        _accountNumber = accountNumber;
        _grantType = grantType;
        _childKey = childKey;
        _childSecret = childSecret;
        _useSandbox = useSandbox;
        _tokenCacheKey = ComputeTokenCacheKey(BaseUrl, clientId, clientSecret, grantType, childKey, childSecret);
    }

    private string BaseUrl => _useSandbox ? SandboxBaseUrl : ProductionBaseUrl;

    /// <summary>
    /// Gets shipping rate quotes from FedEx.
    /// </summary>
    /// <param name="request">Rate request details.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Rate response with available services and prices.</returns>
    public async Task<FedExRateResponse> GetRatesAsync(
        FedExRateRequest request,
        CancellationToken cancellationToken = default)
    {
        var accessToken = await GetAccessTokenAsync(cancellationToken);

        var url = $"{BaseUrl}/rate/v1/rates/quotes";

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        httpRequest.Content = JsonContent.Create(request, options: JsonOptions);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            // Try to parse error response
            try
            {
                var errorResponse = JsonSerializer.Deserialize<FedExRateResponse>(content, JsonOptions);
                if (errorResponse?.Errors?.Count > 0)
                {
                    return errorResponse;
                }
            }
            catch (JsonException)
            {
                // Response body is not valid JSON or doesn't match expected structure.
                // Fall through to generic error response below.
            }

            return new FedExRateResponse
            {
                Errors =
                [
                    new FedExError
                    {
                        Code = response.StatusCode.ToString(),
                        Message = $"FedEx API error: {response.StatusCode} - {content}"
                    }
                ]
            };
        }

        return JsonSerializer.Deserialize<FedExRateResponse>(content, JsonOptions)
            ?? new FedExRateResponse();
    }

    /// <summary>
    /// Ensures we have a valid access token using thread-safe shared caching.
    /// </summary>
    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        // Fast path: read immutable snapshot from thread-safe cache
        if (SharedTokenCache.TryGetValue(_tokenCacheKey, out var cached) &&
            DateTime.UtcNow.AddMinutes(5) < cached.ExpiryUtc)
        {
            return cached.AccessToken;
        }

        var tokenLock = SharedTokenLocks.GetOrAdd(_tokenCacheKey, static _ => new SemaphoreSlim(1, 1));
        await tokenLock.WaitAsync(cancellationToken);
        try
        {
            // Double-check after acquiring lock
            if (SharedTokenCache.TryGetValue(_tokenCacheKey, out cached) &&
                DateTime.UtcNow.AddMinutes(5) < cached.ExpiryUtc)
            {
                return cached.AccessToken;
            }

            var refreshed = await RefreshTokenAsync(cancellationToken);
            SharedTokenCache[_tokenCacheKey] = refreshed;
            return refreshed.AccessToken;
        }
        finally
        {
            tokenLock.Release();
        }
    }

    /// <summary>
    /// Refreshes the OAuth access token.
    /// </summary>
    private async Task<CachedToken> RefreshTokenAsync(CancellationToken cancellationToken)
    {
        var url = $"{BaseUrl}/oauth/token";

        var grantType = string.IsNullOrWhiteSpace(_grantType)
            ? "client_credentials"
            : _grantType;

        var formData = new Dictionary<string, string>
        {
            ["grant_type"] = grantType,
            ["client_id"] = _clientId,
            ["client_secret"] = _clientSecret
        };

        if (!string.IsNullOrWhiteSpace(_childKey))
        {
            formData["child_key"] = _childKey;
        }

        if (!string.IsNullOrWhiteSpace(_childSecret))
        {
            formData["child_secret"] = _childSecret;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new FormUrlEncodedContent(formData);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"FedEx authentication failed: {response.StatusCode} - {content}");
        }

        var authResponse = JsonSerializer.Deserialize<FedExAuthResponse>(content, JsonOptions);
        if (authResponse?.AccessToken == null)
        {
            throw new HttpRequestException("FedEx authentication failed: No access token received");
        }

        var expiryUtc = DateTime.UtcNow.AddSeconds(Math.Max(0, authResponse.ExpiresIn));
        return new CachedToken(authResponse.AccessToken, expiryUtc);
    }

    private static string ComputeTokenCacheKey(
        string baseUrl,
        string clientId,
        string clientSecret,
        string grantType,
        string? childKey,
        string? childSecret)
    {
        var raw = $"{baseUrl}|{clientId}|{clientSecret}|{grantType}|{childKey ?? string.Empty}|{childSecret ?? string.Empty}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    /// <summary>
    /// Builds a rate request from shipping details.
    /// </summary>
    public FedExRateRequest BuildRateRequest(
        FedExAddress origin,
        FedExAddress destination,
        List<FedExPackageLineItem> packages,
        string? serviceType = null)
    {
        return new FedExRateRequest
        {
            AccountNumber = new FedExAccountNumber { Value = _accountNumber },
            RequestedShipment = new FedExRequestedShipment
            {
                Shipper = new FedExParty { Address = origin },
                Recipient = new FedExParty { Address = destination },
                ServiceType = serviceType,
                RequestedPackageLineItems = packages
            }
        };
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private bool _disposed;

    /// <summary>
    /// Disposes resources used by the API client.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes resources.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;

        if (disposing)
        {
            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
        }

        _disposed = true;
    }
}
