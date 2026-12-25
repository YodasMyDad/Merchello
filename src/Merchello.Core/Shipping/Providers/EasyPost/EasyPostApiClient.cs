using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shipping.Providers.EasyPost.Models;

namespace Merchello.Core.Shipping.Providers.EasyPost;

/// <summary>
/// HTTP client for EasyPost API v2 supporting single-parcel shipments and multi-parcel orders.
/// </summary>
public class EasyPostApiClient : IDisposable
{
    private const string BaseUrl = "https://api.easypost.com/v2";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _basicAuthCredentials;
    private readonly IReadOnlyList<string> _carrierAccountIds;
    private bool _disposed;

    /// <summary>
    /// Creates a new EasyPost API client with its own internally managed HttpClient.
    /// </summary>
    public EasyPostApiClient(
        string apiKey,
        IReadOnlyList<string>? carrierAccountIds = null)
    {
        _basicAuthCredentials = EncodeBasicCredentials(apiKey);
        _carrierAccountIds = carrierAccountIds ?? [];

        var handler = UrlSecurityValidator.CreateSafeSocketsHttpHandler(
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli);
        _httpClient = new HttpClient(handler);
        _ownsHttpClient = true;
    }

    /// <summary>
    /// Creates a new EasyPost API client with an externally managed HttpClient.
    /// </summary>
    public EasyPostApiClient(
        HttpClient httpClient,
        string apiKey,
        IReadOnlyList<string>? carrierAccountIds = null)
    {
        _httpClient = httpClient;
        _ownsHttpClient = false;
        _basicAuthCredentials = EncodeBasicCredentials(apiKey);
        _carrierAccountIds = carrierAccountIds ?? [];
    }

    /// <summary>
    /// Gets live rates for a single parcel via POST /v2/shipments.
    /// </summary>
    public Task<EasyPostRateResponse> GetShipmentRatesAsync(
        EasyPostAddress fromAddress,
        EasyPostAddress toAddress,
        EasyPostParcel parcel,
        CancellationToken cancellationToken = default,
        string? currencyCode = null)
    {
        var payload = new EasyPostShipmentRequest
        {
            Shipment = new EasyPostShipmentPayload
            {
                FromAddress = fromAddress,
                ToAddress = toAddress,
                Parcel = parcel,
                CarrierAccounts = _carrierAccountIds.Count > 0 ? [.. _carrierAccountIds] : null,
                Options = BuildShipmentOptions(currencyCode)
            }
        };

        return PostForRatesAsync($"{BaseUrl}/shipments", payload, cancellationToken);
    }

    /// <summary>
    /// Gets combined live rates for multiple parcels via POST /v2/orders.
    /// </summary>
    public Task<EasyPostRateResponse> GetOrderRatesAsync(
        EasyPostAddress fromAddress,
        EasyPostAddress toAddress,
        List<EasyPostParcel> parcels,
        CancellationToken cancellationToken = default,
        string? currencyCode = null)
    {
        var options = BuildShipmentOptions(currencyCode);
        var payload = new EasyPostOrderRequest
        {
            Order = new EasyPostOrderPayload
            {
                FromAddress = fromAddress,
                ToAddress = toAddress,
                Shipments = parcels
                    .Select(p => new EasyPostOrderShipmentPayload { Parcel = p, Options = options })
                    .ToList(),
                CarrierAccounts = BuildCarrierAccountReferences()
            }
        };

        return PostForRatesAsync($"{BaseUrl}/orders", payload, cancellationToken);
    }

    private static EasyPostShipmentOptions? BuildShipmentOptions(string? currencyCode)
        => string.IsNullOrWhiteSpace(currencyCode)
            ? null
            : new EasyPostShipmentOptions { Currency = currencyCode.Trim().ToUpperInvariant() };

    private async Task<EasyPostRateResponse> PostForRatesAsync<TRequest>(
        string url,
        TRequest payload,
        CancellationToken cancellationToken)
    {
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Basic", _basicAuthCredentials);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        httpRequest.Content = JsonContent.Create(payload, options: JsonOptions);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            return BuildErrorResponse(response.StatusCode, content);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return new EasyPostRateResponse
            {
                Errors = ["EasyPost API returned an empty response."]
            };
        }

        try
        {
            return JsonSerializer.Deserialize<EasyPostRateResponse>(content, JsonOptions)
                ?? new EasyPostRateResponse();
        }
        catch (JsonException ex)
        {
            return new EasyPostRateResponse
            {
                Errors = [$"Failed to parse EasyPost API response: {ex.Message}"]
            };
        }
    }

    private List<EasyPostCarrierAccountReference>? BuildCarrierAccountReferences()
    {
        if (_carrierAccountIds.Count == 0)
        {
            return null;
        }

        return _carrierAccountIds
            .Select(id => new EasyPostCarrierAccountReference { Id = id })
            .ToList();
    }

    private static EasyPostRateResponse BuildErrorResponse(HttpStatusCode statusCode, string content)
    {
        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                var errorResponse = JsonSerializer.Deserialize<EasyPostErrorResponse>(content, JsonOptions);
                var error = errorResponse?.Error;
                if (error != null)
                {
                    List<string> messages = [];
                    if (!string.IsNullOrWhiteSpace(error.Message))
                    {
                        var prefix = !string.IsNullOrWhiteSpace(error.Code)
                            ? $"{error.Code}: "
                            : string.Empty;
                        messages.Add($"EasyPost API error ({(int)statusCode}): {prefix}{error.Message}");
                    }

                    if (error.Errors is { Count: > 0 })
                    {
                        foreach (var item in error.Errors)
                        {
                            var detail = !string.IsNullOrWhiteSpace(item.Field)
                                ? $"{item.Field}: {item.Message}"
                                : item.Message;
                            if (!string.IsNullOrWhiteSpace(detail))
                            {
                                messages.Add(detail.Trim());
                            }
                        }
                    }

                    if (messages.Count > 0)
                    {
                        return new EasyPostRateResponse { Errors = messages, Outage = CarrierFailure.ReadOutage(statusCode) };
                    }
                }
            }
            catch (JsonException)
            {
                // Fall through to generic status error below
            }
        }

        var fallbackMessage = statusCode == HttpStatusCode.TooManyRequests
            ? "EasyPost API rate limit exceeded (HTTP 429). Please retry shortly."
            : $"EasyPost API error: {statusCode} - {content}";

        return new EasyPostRateResponse
        {
            Errors = [fallbackMessage],
            Outage = CarrierFailure.ReadOutage(statusCode)
        };
    }

    private static string EncodeBasicCredentials(string apiKey)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:"));

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Disposes resources used by the API client.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes managed resources.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing && _ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        _disposed = true;
    }
}
