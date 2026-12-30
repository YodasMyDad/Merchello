using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shipping.Providers.FedEx.Models;

namespace Merchello.Core.Shipping.Providers.FedEx;

/// <summary>
/// HTTP client for FedEx Rates and Transit Times REST API v1 with OAuth2 authentication.
/// </summary>
public class FedExApiClient : IDisposable
{
    private const string ProductionBaseUrl = "https://apis.fedex.com";
    private const string SandboxBaseUrl = "https://apis-sandbox.fedex.com";

    private sealed record CachedToken(string AccessToken, DateTime RefreshAfterUtc);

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

        var handler = UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli);
        _httpClient = new HttpClient(handler);
        _ownsHttpClient = true;
    }

    /// <summary>
    /// Creates a new FedEx API client with a provided HttpClient.
    /// Note: The provided HttpClient should be configured to handle gzip/deflate decompression.
    /// </summary>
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
    /// Gets shipping rate quotes from FedEx Rate API v1 (<c>POST /rate/v1/rates/quotes</c>).
    /// Automatically retries once with a fresh OAuth token if FedEx responds with 401 Unauthorized.
    /// </summary>
    public async Task<FedExRateResponse> GetRatesAsync(
        FedExRateRequest request,
        CancellationToken cancellationToken = default)
    {
        var accessToken = await GetAccessTokenAsync(cancellationToken);
        var (statusCode, content) = await SendRateRequestAsync(request, accessToken, cancellationToken);

        if (statusCode == HttpStatusCode.Unauthorized)
        {
            InvalidateToken(accessToken);
            accessToken = await GetAccessTokenAsync(cancellationToken);
            (statusCode, content) = await SendRateRequestAsync(request, accessToken, cancellationToken);
        }

        if ((int)statusCode < 200 || (int)statusCode >= 300)
        {
            return BuildErrorResponse(statusCode, content);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return new FedExRateResponse
            {
                Errors =
                [
                    new FedExError
                    {
                        Code = "EMPTY_RESPONSE",
                        Message = "FedEx API returned an empty response."
                    }
                ]
            };
        }

        try
        {
            return JsonSerializer.Deserialize<FedExRateResponse>(content, JsonOptions)
                ?? new FedExRateResponse();
        }
        catch (JsonException ex)
        {
            return new FedExRateResponse
            {
                Errors =
                [
                    new FedExError
                    {
                        Code = "DESERIALIZATION_ERROR",
                        Message = $"Failed to parse FedEx API response: {ex.Message}"
                    }
                ]
            };
        }
    }

    private async Task<(HttpStatusCode StatusCode, string Content)> SendRateRequestAsync(
        FedExRateRequest request,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var url = $"{BaseUrl}/rate/v1/rates/quotes";

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        httpRequest.Headers.TryAddWithoutValidation("x-customer-transaction-id", Guid.NewGuid().ToString("D"));
        httpRequest.Headers.TryAddWithoutValidation("x-locale", "en_US");
        httpRequest.Content = JsonContent.Create(request, options: JsonOptions);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return (response.StatusCode, content);
    }

    private static FedExRateResponse BuildErrorResponse(HttpStatusCode statusCode, string content)
    {
        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                var errorResponse = JsonSerializer.Deserialize<FedExRateResponse>(content, JsonOptions);
                if (errorResponse?.Errors?.Count > 0)
                {
                    errorResponse.Outage = CarrierFailure.ReadOutage(statusCode);
                    return errorResponse;
                }
            }
            catch (JsonException)
            {
                // Fall through to generic status error below
            }
        }

        var message = statusCode == HttpStatusCode.TooManyRequests
            ? "FedEx API rate limit exceeded (HTTP 429). Please retry shortly."
            : $"FedEx API error: {statusCode} - {content}";

        return new FedExRateResponse
        {
            Outage = CarrierFailure.ReadOutage(statusCode),
            Errors =
            [
                new FedExError
                {
                    Code = statusCode.ToString(),
                    Message = message
                }
            ]
        };
    }

    /// <summary>
    /// Ensures we have a valid access token using thread-safe shared caching.
    /// </summary>
    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (SharedTokenCache.TryGetValue(_tokenCacheKey, out var cached) &&
            DateTime.UtcNow < cached.RefreshAfterUtc)
        {
            return cached.AccessToken;
        }

        var tokenLock = SharedTokenLocks.GetOrAdd(_tokenCacheKey, static _ => new SemaphoreSlim(1, 1));
        await tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (SharedTokenCache.TryGetValue(_tokenCacheKey, out cached) &&
                DateTime.UtcNow < cached.RefreshAfterUtc)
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

    private void InvalidateToken(string failedAccessToken)
    {
        if (SharedTokenCache.TryGetValue(_tokenCacheKey, out var current) &&
            string.Equals(current.AccessToken, failedAccessToken, StringComparison.Ordinal))
        {
            SharedTokenCache.TryRemove(new KeyValuePair<string, CachedToken>(_tokenCacheKey, current));
        }
    }

    /// <summary>
    /// Refreshes the OAuth access token via <c>POST /oauth/token</c>.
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
                $"FedEx authentication failed: {response.StatusCode} - {content}", inner: null, response.StatusCode);
        }

        var authResponse = JsonSerializer.Deserialize<FedExAuthResponse>(content, JsonOptions);
        if (string.IsNullOrWhiteSpace(authResponse?.AccessToken))
        {
            throw new HttpRequestException("FedEx authentication failed: No access token received", inner: null, response.StatusCode);
        }

        var expiresInSeconds = Math.Max(0, authResponse.ExpiresIn);
        var bufferSeconds = expiresInSeconds > 0
            ? Math.Clamp(expiresInSeconds / 5, 30, 300)
            : 0;
        var refreshAfterUtc = DateTime.UtcNow.AddSeconds(Math.Max(0, expiresInSeconds - bufferSeconds));
        return new CachedToken(authResponse.AccessToken, refreshAfterUtc);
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
    /// Builds a FedEx Rate API v1 request from shipping details.
    /// </summary>
    public FedExRateRequest BuildRateRequest(
        FedExAddress origin,
        FedExAddress destination,
        List<FedExPackageLineItem> packages,
        string? serviceType = null,
        string pickupType = "DROPOFF_AT_FEDEX_LOCATION",
        string? preferredCurrency = null,
        decimal declaredValue = 0m,
        DateTime? utcNow = null)
    {
        var effectivePickupType = string.IsNullOrWhiteSpace(pickupType)
            ? "DROPOFF_AT_FEDEX_LOCATION"
            : pickupType.Trim();
        var normalizedCurrency = string.IsNullOrWhiteSpace(preferredCurrency)
            ? null
            : preferredCurrency.Trim().ToUpperInvariant();
        var rateRequestTypes = normalizedCurrency != null
            ? new List<string> { "ACCOUNT", "LIST", "PREFERRED" }
            : new List<string> { "ACCOUNT", "LIST" };

        var isInternational = !string.IsNullOrWhiteSpace(origin.CountryCode) &&
            !string.IsNullOrWhiteSpace(destination.CountryCode) &&
            !string.Equals(origin.CountryCode, destination.CountryCode, StringComparison.OrdinalIgnoreCase);

        FedExCustomsClearanceDetail? customsDetail = null;
        if (isInternational)
        {
            var weightUnits = packages.FirstOrDefault()?.Weight?.Units ?? "KG";
            var totalWeight = Math.Max(0.1m, packages.Sum(p => p.Weight?.Value ?? 0m));
            var customsAmount = Math.Max(1m, Math.Round(declaredValue, 2, MidpointRounding.AwayFromZero));
            var customsCurrency = FedExCurrencyCodes.ToFedEx(normalizedCurrency ?? "USD");

            customsDetail = new FedExCustomsClearanceDetail
            {
                CommercialInvoice = new FedExCommercialInvoice
                {
                    ShipmentPurpose = "SOLD"
                },
                DutiesPayment = new FedExDutiesPayment
                {
                    PaymentType = "SENDER",
                    Payor = new FedExPayor
                    {
                        ResponsibleParty = new FedExResponsibleParty
                        {
                            AccountNumber = new FedExAccountNumber { Value = _accountNumber }
                        }
                    }
                },
                Commodities =
                [
                    new FedExCommodity
                    {
                        Description = "Merchandise",
                        Weight = new FedExWeight
                        {
                            Units = weightUnits,
                            Value = Math.Round(totalWeight, 2, MidpointRounding.AwayFromZero)
                        },
                        Quantity = 1,
                        QuantityUnits = "PCS",
                        NumberOfPieces = Math.Max(1, packages.Count),
                        CustomsValue = new FedExMoney
                        {
                            Amount = customsAmount,
                            Currency = customsCurrency
                        }
                    }
                ]
            };
        }

        return new FedExRateRequest
        {
            AccountNumber = new FedExAccountNumber { Value = _accountNumber },
            RateRequestControlParameters = new FedExRateRequestControlParameters
            {
                ReturnTransitTimes = true,
                ServicesNeededOnRateFailure = true
            },
            RequestedShipment = new FedExRequestedShipment
            {
                Shipper = new FedExParty { Address = origin },
                Recipient = new FedExParty { Address = destination },
                ShipDateStamp = (utcNow ?? DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                PickupType = effectivePickupType,
                ServiceType = serviceType,
                PackagingType = "YOUR_PACKAGING",
                PreferredCurrency = normalizedCurrency,
                RateRequestType = rateRequestTypes,
                TotalPackageCount = packages.Count,
                RequestedPackageLineItems = packages,
                CustomsClearanceDetail = customsDetail
            }
        };
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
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
