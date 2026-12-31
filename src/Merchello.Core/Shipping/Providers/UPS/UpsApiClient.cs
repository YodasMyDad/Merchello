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
using Merchello.Core.Shipping.Providers.UPS.Models;

namespace Merchello.Core.Shipping.Providers.UPS;

/// <summary>
/// HTTP client for UPS Rating REST API (v2409) with OAuth2 client credentials authentication.
/// </summary>
public class UpsApiClient : IDisposable
{
    private const string ProductionBaseUrl = "https://onlinetools.ups.com";
    private const string SandboxBaseUrl = "https://wwwcie.ups.com";
    private const string ApiVersion = "v2409";

    private sealed record CachedToken(string AccessToken, DateTime RefreshAfterUtc);

    private static readonly ConcurrentDictionary<string, CachedToken> SharedTokenCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SharedTokenLocks = new(StringComparer.Ordinal);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly string _accountNumber;
    private readonly bool _useSandbox;
    private readonly bool _useNegotiatedRates;
    private readonly string _tokenCacheKey;

    /// <summary>
    /// Creates a new UPS API client.
    /// </summary>
    /// <param name="clientId">UPS Client ID from Developer Portal.</param>
    /// <param name="clientSecret">UPS Client Secret from Developer Portal.</param>
    /// <param name="accountNumber">UPS Account/Shipper Number.</param>
    /// <param name="useSandbox">Whether to use sandbox environment.</param>
    /// <param name="useNegotiatedRates">Whether to request negotiated/contract rates.</param>
    public UpsApiClient(
        string clientId,
        string clientSecret,
        string accountNumber,
        bool useSandbox = true,
        bool useNegotiatedRates = false)
    {
        _clientId = clientId;
        _clientSecret = clientSecret;
        _accountNumber = accountNumber;
        _useSandbox = useSandbox;
        _useNegotiatedRates = useNegotiatedRates;
        _tokenCacheKey = ComputeTokenCacheKey(BaseUrl, clientId, clientSecret, accountNumber);

        var handler = UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli);
        _httpClient = new HttpClient(handler);
        _ownsHttpClient = true;
    }

    /// <summary>
    /// Creates a new UPS API client with a provided HttpClient.
    /// </summary>
    /// <param name="httpClient">HTTP client instance (must handle gzip decompression).</param>
    /// <param name="clientId">UPS Client ID from Developer Portal.</param>
    /// <param name="clientSecret">UPS Client Secret from Developer Portal.</param>
    /// <param name="accountNumber">UPS Account/Shipper Number.</param>
    /// <param name="useSandbox">Whether to use sandbox environment.</param>
    /// <param name="useNegotiatedRates">Whether to request negotiated/contract rates.</param>
    public UpsApiClient(
        HttpClient httpClient,
        string clientId,
        string clientSecret,
        string accountNumber,
        bool useSandbox = true,
        bool useNegotiatedRates = false)
    {
        _httpClient = httpClient;
        _ownsHttpClient = false;
        _clientId = clientId;
        _clientSecret = clientSecret;
        _accountNumber = accountNumber;
        _useSandbox = useSandbox;
        _useNegotiatedRates = useNegotiatedRates;
        _tokenCacheKey = ComputeTokenCacheKey(BaseUrl, clientId, clientSecret, accountNumber);
    }

    private string BaseUrl => _useSandbox ? SandboxBaseUrl : ProductionBaseUrl;

    /// <summary>
    /// Gets shipping rate quotes from UPS Rating API v2409 using <c>Shoptimeintransit</c> (when transit times
    /// are requested) or <c>Shop</c>. Automatically retries once with a fresh OAuth token on HTTP 401.
    /// </summary>
    /// <param name="request">Rate request details.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Rate response with available services, prices, and transit times.</returns>
    public async Task<UpsRateResponseWrapper> GetRatesAsync(
        UpsRateRequestWrapper request,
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
            return new UpsRateResponseWrapper();
        }

        return JsonSerializer.Deserialize<UpsRateResponseWrapper>(content, JsonOptions)
            ?? new UpsRateResponseWrapper();
    }

    private async Task<(HttpStatusCode StatusCode, string Content)> SendRateRequestAsync(
        UpsRateRequestWrapper request,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var requestOption = request.RateRequest.Shipment.DeliveryTimeInformation != null
            || string.Equals(request.RateRequest.Request?.RequestOption, "Shoptimeintransit", StringComparison.OrdinalIgnoreCase)
            ? "Shoptimeintransit"
            : "Shop";

        var url = $"{BaseUrl}/api/rating/{ApiVersion}/{requestOption}";

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        httpRequest.Headers.Add("transId", Guid.NewGuid().ToString("N")[..32]);
        httpRequest.Headers.Add("transactionSrc", "Merchello");
        httpRequest.Content = JsonContent.Create(request, options: JsonOptions);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return (response.StatusCode, content);
    }

    private static UpsRateResponseWrapper BuildErrorResponse(HttpStatusCode statusCode, string content)
    {
        try
        {
            var errorResponse = JsonSerializer.Deserialize<UpsErrorResponse>(content, JsonOptions);
            if (errorResponse?.Response?.Errors?.Count > 0)
            {
                return new UpsRateResponseWrapper
                {
                    Outage = CarrierFailure.ReadOutage(statusCode),
                    RateResponse = new UpsRateResponse
                    {
                        Response = new UpsResponseInfo
                        {
                            ResponseStatus = new UpsResponseStatus
                            {
                                Code = "0",
                                Description = "Error"
                            },
                            Alert = errorResponse.Response.Errors.Select(e => new UpsAlert
                            {
                                Code = e.Code,
                                Description = e.Message
                            }).ToList()
                        }
                    }
                };
            }
        }
        catch (JsonException)
        {
            // Response body is not valid JSON
        }

        var message = statusCode == HttpStatusCode.TooManyRequests
            ? "UPS API rate limit exceeded (HTTP 429). Please retry shortly."
            : $"UPS API error: {statusCode} - {content}";

        return new UpsRateResponseWrapper
        {
            Outage = CarrierFailure.ReadOutage(statusCode),
            RateResponse = new UpsRateResponse
            {
                Response = new UpsResponseInfo
                {
                    ResponseStatus = new UpsResponseStatus
                    {
                        Code = "0",
                        Description = "Error"
                    },
                    Alert =
                    [
                        new UpsAlert
                        {
                            Code = statusCode.ToString(),
                            Description = message
                        }
                    ]
                }
            }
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
        if (SharedTokenCache.TryGetValue(_tokenCacheKey, out var cached) &&
            string.Equals(cached.AccessToken, failedAccessToken, StringComparison.Ordinal))
        {
            SharedTokenCache.TryRemove(new KeyValuePair<string, CachedToken>(_tokenCacheKey, cached));
        }
    }

    /// <summary>
    /// Refreshes the OAuth access token using HTTP Basic auth and optional <c>x-merchant-id</c> header.
    /// </summary>
    private async Task<CachedToken> RefreshTokenAsync(CancellationToken cancellationToken)
    {
        var url = $"{BaseUrl}/security/v1/oauth/token";

        using var request = new HttpRequestMessage(HttpMethod.Post, url);

        // UPS uses Basic auth for token endpoint: base64(clientId:clientSecret)
        var credentials = Convert.ToBase64String(
            Encoding.UTF8.GetBytes($"{_clientId}:{_clientSecret}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(_accountNumber))
        {
            request.Headers.Add("x-merchant-id", _accountNumber);
        }

        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials"
        });

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"UPS authentication failed: {response.StatusCode} - {content}", inner: null, response.StatusCode);
        }

        var authResponse = JsonSerializer.Deserialize<UpsAuthResponse>(content, JsonOptions);
        if (string.IsNullOrWhiteSpace(authResponse?.AccessToken))
        {
            throw new HttpRequestException("UPS authentication failed: No access token received", inner: null, response.StatusCode);
        }

        var expiresInSeconds = Math.Max(0, authResponse.ExpiresIn);
        var bufferSeconds = expiresInSeconds > 0
            ? Math.Clamp(expiresInSeconds / 5, 30, 300)
            : 0;
        var refreshAfterUtc = DateTime.UtcNow.AddSeconds(Math.Max(0, expiresInSeconds - bufferSeconds));
        return new CachedToken(authResponse.AccessToken, refreshAfterUtc);
    }

    private static string ComputeTokenCacheKey(string baseUrl, string clientId, string clientSecret, string accountNumber)
    {
        var raw = $"{baseUrl}|{clientId}|{clientSecret}|{accountNumber}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    /// <summary>
    /// Builds a rate request for the UPS Rating API v2409 <c>Shoptimeintransit</c> or <c>Shop</c> endpoint.
    /// </summary>
    /// <param name="origin">Origin (shipper / ship-from) address.</param>
    /// <param name="destination">Destination (ship-to) address.</param>
    /// <param name="packages">Package list.</param>
    /// <param name="includeTimeInTransit">Whether to request transit times via <c>Shoptimeintransit</c>.</param>
    /// <param name="pickupType">Optional UPS pickup type code (e.g., "01", "03", "06").</param>
    /// <param name="customerClassification">Optional UPS customer classification code (US origins only).</param>
    /// <param name="declaredValue">Optional shipment invoice value for international Time-in-Transit requests.</param>
    /// <param name="currencyCode">Optional currency code for <c>InvoiceLineTotal</c>.</param>
    /// <param name="shipperName">Optional shipper / warehouse name.</param>
    /// <param name="recipientName">Optional recipient name.</param>
    /// <returns>Complete rate request wrapper.</returns>
    public UpsRateRequestWrapper BuildRateRequest(
        UpsAddress origin,
        UpsAddress destination,
        List<UpsPackage> packages,
        bool includeTimeInTransit = true,
        string? pickupType = null,
        string? customerClassification = null,
        decimal declaredValue = 0m,
        string? currencyCode = null,
        string? shipperName = null,
        string? recipientName = null)
    {
        var requestOption = includeTimeInTransit ? "Shoptimeintransit" : "Shop";
        var isInternational = !string.Equals(
            origin.CountryCode,
            destination.CountryCode,
            StringComparison.OrdinalIgnoreCase);

        var request = new UpsRateRequestWrapper
        {
            RateRequest = new UpsRateRequest
            {
                Request = new UpsRequestInfo
                {
                    RequestOption = requestOption,
                    SubVersion = "2409",
                    TransactionReference = new UpsTransactionReference
                    {
                        CustomerContext = $"Merchello-{Guid.NewGuid():N}"
                    }
                },
                PickupType = !string.IsNullOrWhiteSpace(pickupType)
                    ? new UpsPickupType { Code = pickupType }
                    : null,
                // Per UPS Rating v2409 OpenAPI spec, CustomerClassification is valid only when ShipFrom country is US.
                CustomerClassification = !string.IsNullOrWhiteSpace(customerClassification)
                    && string.Equals(origin.CountryCode, "US", StringComparison.OrdinalIgnoreCase)
                    ? new UpsCustomerClassification { Code = customerClassification }
                    : null,
                Shipment = new UpsShipment
                {
                    Shipper = new UpsShipper
                    {
                        Name = shipperName,
                        ShipperNumber = _accountNumber,
                        Address = origin
                    },
                    ShipFrom = new UpsShipFrom
                    {
                        Name = shipperName,
                        Address = origin
                    },
                    ShipTo = new UpsShipTo
                    {
                        Name = recipientName,
                        Address = destination
                    },
                    PaymentDetails = new UpsPaymentDetails
                    {
                        ShipmentCharge =
                        [
                            new UpsShipmentCharge
                            {
                                Type = "01", // Transportation
                                BillShipper = new UpsBillShipper
                                {
                                    AccountNumber = _accountNumber
                                }
                            }
                        ]
                    },
                    Package = packages
                }
            }
        };

        // Add negotiated rates indicator if configured
        if (_useNegotiatedRates)
        {
            request.RateRequest.Shipment.ShipmentRatingOptions = new UpsShipmentRatingOptions
            {
                NegotiatedRatesIndicator = "Y"
            };
        }

        // Add time in transit info, total shipment weight, and international invoice value
        if (includeTimeInTransit)
        {
            request.RateRequest.Shipment.DeliveryTimeInformation = new UpsDeliveryTimeInformation
            {
                PackageBillType = "03", // Non-Document
                Pickup = new UpsPickup
                {
                    Date = DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                }
            };

            var weightUnit = packages.FirstOrDefault()?.PackageWeight?.UnitOfMeasurement
                ?? new UpsUnitOfMeasurement { Code = "KGS", Description = "Kilograms" };

            var totalWeight = 0m;
            foreach (var pkg in packages)
            {
                if (decimal.TryParse(pkg.PackageWeight?.Weight, NumberStyles.Number, CultureInfo.InvariantCulture, out var w) && w > 0m)
                {
                    totalWeight += w;
                }
            }

            if (totalWeight <= 0m)
            {
                totalWeight = 0.5m;
            }

            request.RateRequest.Shipment.ShipmentTotalWeight = new UpsShipmentTotalWeight
            {
                UnitOfMeasurement = new UpsUnitOfMeasurement
                {
                    Code = weightUnit.Code,
                    Description = weightUnit.Description ?? (string.Equals(weightUnit.Code, "LBS", StringComparison.OrdinalIgnoreCase) ? "Pounds" : "Kilograms")
                },
                Weight = totalWeight.ToString("F2", CultureInfo.InvariantCulture)
            };

            // UPS Rating v2409 requires InvoiceLineTotal for international Shoptimeintransit requests (valid values: 1 to 99999999)
            if (isInternational)
            {
                var invoiceValue = Math.Clamp(declaredValue > 0m ? declaredValue : 1m, 1m, 99999999m);
                request.RateRequest.Shipment.InvoiceLineTotal = new UpsInvoiceLineTotal
                {
                    CurrencyCode = !string.IsNullOrWhiteSpace(currencyCode) ? currencyCode.Trim().ToUpperInvariant() : "USD",
                    MonetaryValue = invoiceValue.ToString("F2", CultureInfo.InvariantCulture)
                };
            }
        }

        return request;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null, // UPS uses PascalCase
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // UPS OAuth returns numeric fields like expires_in as JSON strings (e.g. "14400")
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
