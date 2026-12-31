using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Fulfilment.Providers.ShipBob.Models;
using Merchello.Core.Shared.Security;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Fulfilment.Providers.ShipBob;

/// <summary>
/// HTTP client for ShipBob REST API (version configured via ShipBobSettings.ApiVersion).
/// Uses Personal Access Token (PAT) authentication.
/// </summary>
public sealed class ShipBobApiClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ShipBobSettings _settings;
    private readonly ILogger? _logger;
    private bool _disposed;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        // A field without a value is left out: on updates ShipBob only changes the fields it receives.
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Orders asked for in one call. ShipBob allows 250 per page; fewer keeps the URL short.
    /// </summary>
    private const int OrderBatchSize = 100;

    private const string RetryAfterHeader = "x-retry-after";

    /// <summary>
    /// Creates a new ShipBobApiClient with internal HttpClient.
    /// </summary>
    public ShipBobApiClient(ShipBobSettings settings, ILogger? logger = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        if (!ShipBobSettings.IsAllowedApiBaseUrl(settings.ApiBaseUrl))
        {
            throw new ArgumentException("ShipBob ApiBaseUrl must be an official ShipBob HTTPS endpoint.", nameof(settings));
        }

        _logger = logger;
        _httpClient = new HttpClient(UrlSecurityValidator.CreateSafeSocketsHttpHandler())
        {
            BaseAddress = new Uri(settings.ApiBaseUrl.TrimEnd('/')),
            Timeout = TimeSpan.FromSeconds(Math.Max(1, settings.TimeoutSeconds))
        };
        _ownsHttpClient = true;
    }

    /// <summary>
    /// Creates a new ShipBobApiClient with provided HttpClient.
    /// Per-request headers are applied on each HttpRequestMessage to avoid mutating shared/pooled HttpClients.
    /// </summary>
    public ShipBobApiClient(HttpClient httpClient, ShipBobSettings settings, ILogger? logger = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger;
        _ownsHttpClient = false;
    }

    #region Orders

    /// <summary>
    /// Creates an order in ShipBob.
    /// </summary>
    public async Task<ShipBobApiResult<ShipBobOrderResponse>> CreateOrderAsync(
        ShipBobOrderRequest request,
        CancellationToken cancellationToken = default)
    {
        var url = $"/{_settings.ApiVersion}/order";
        return await PostAsync<ShipBobOrderRequest, ShipBobOrderResponse>(url, request, cancellationToken);
    }

    /// <summary>
    /// Gets an order by ID.
    /// </summary>
    public async Task<ShipBobApiResult<ShipBobOrderResponse>> GetOrderAsync(
        int orderId,
        CancellationToken cancellationToken = default)
    {
        var url = $"/{_settings.ApiVersion}/order/{orderId}";
        return await GetAsync<ShipBobOrderResponse>(url, cancellationToken);
    }

    /// <summary>
    /// Gets orders by ID, many per call. ShipBob allows 150 calls a minute.
    /// </summary>
    public async Task<ShipBobApiResult<IReadOnlyList<ShipBobOrderResponse>>> GetOrdersByIdsAsync(
        IEnumerable<int> orderIds,
        CancellationToken cancellationToken = default)
    {
        return await GetOrdersAsync(
            "IDs",
            orderIds.Select(id => id.ToString(CultureInfo.InvariantCulture)),
            cancellationToken);
    }

    /// <summary>
    /// Gets orders by reference IDs.
    /// </summary>
    public async Task<ShipBobApiResult<IReadOnlyList<ShipBobOrderResponse>>> GetOrdersByReferenceIdsAsync(
        IEnumerable<string> referenceIds,
        CancellationToken cancellationToken = default)
    {
        return await GetOrdersAsync("ReferenceIds", referenceIds, cancellationToken);
    }

    private async Task<ShipBobApiResult<IReadOnlyList<ShipBobOrderResponse>>> GetOrdersAsync(
        string filter,
        IEnumerable<string> values,
        CancellationToken cancellationToken)
    {
        var orders = new List<ShipBobOrderResponse>();
        ShipBobApiError? error = null;

        foreach (var batch in values.Chunk(OrderBatchSize))
        {
            // Without a limit ShipBob returns 50 orders and leaves the rest out.
            var url = $"/{_settings.ApiVersion}/order?{filter}={Uri.EscapeDataString(string.Join(",", batch))}&Limit={OrderBatchSize}";
            var result = await GetAsync<IReadOnlyList<ShipBobOrderResponse>>(url, cancellationToken);
            if (!result.Success)
            {
                error = result.Error;
                break;
            }

            orders.AddRange(result.Data ?? []);
        }

        // Orders already read are kept when a later call fails.
        return new ShipBobApiResult<IReadOnlyList<ShipBobOrderResponse>>
        {
            Success = error == null,
            Data = orders,
            Error = error
        };
    }

    /// <summary>
    /// Gets one shipment (parcel) by ID.
    /// </summary>
    public async Task<ShipBobApiResult<ShipBobShipment>> GetShipmentAsync(
        int shipmentId,
        CancellationToken cancellationToken = default)
    {
        var url = $"/{_settings.ApiVersion}/shipment/{shipmentId}";
        return await GetAsync<ShipBobShipment>(url, cancellationToken);
    }

    /// <summary>
    /// Cancels a shipment.
    /// </summary>
    public async Task<ShipBobApiResult<bool>> CancelShipmentAsync(
        int shipmentId,
        CancellationToken cancellationToken = default)
    {
        var primaryUrl = $"/{_settings.ApiVersion}/shipment/{shipmentId}:cancel";
        var primary = await PostAsync<object, object>(primaryUrl, new { }, cancellationToken);
        if (primary.Success)
        {
            return new ShipBobApiResult<bool> { Success = true, Data = true };
        }

        if (primary.Error?.StatusCode is not (404 or 405))
        {
            return new ShipBobApiResult<bool>
            {
                Success = false,
                Data = false,
                Error = primary.Error
            };
        }

        var fallbackUrl = $"/{_settings.ApiVersion}/shipment/{shipmentId}/cancel";
        var fallback = await PostAsync<object, object>(fallbackUrl, new { }, cancellationToken);
        return new ShipBobApiResult<bool>
        {
            Success = fallback.Success,
            Data = fallback.Success,
            Error = fallback.Error
        };
    }

    #endregion

    #region Products

    /// <summary>
    /// Creates a product in ShipBob.
    /// </summary>
    public async Task<ShipBobApiResult<ShipBobProductResponse>> CreateProductAsync(
        ShipBobProductRequest request,
        CancellationToken cancellationToken = default)
    {
        var url = $"/{_settings.ApiVersion}/product";
        return await PostAsync<ShipBobProductRequest, ShipBobProductResponse>(url, request, cancellationToken);
    }

    /// <summary>
    /// Updates a product in ShipBob.
    /// </summary>
    public async Task<ShipBobApiResult<ShipBobProductResponse>> UpdateProductAsync(
        long productId,
        ShipBobProductRequest request,
        CancellationToken cancellationToken = default)
    {
        var url = $"/{_settings.ApiVersion}/product/{productId}";
        return await PatchAsync<ShipBobProductRequest, ShipBobProductResponse>(url, request, cancellationToken);
    }

    /// <summary>
    /// Gets a product by ID.
    /// </summary>
    public async Task<ShipBobApiResult<ShipBobProductResponse>> GetProductAsync(
        long productId,
        CancellationToken cancellationToken = default)
    {
        var url = $"/{_settings.ApiVersion}/product/{productId}";
        return await GetAsync<ShipBobProductResponse>(url, cancellationToken);
    }

    /// <summary>
    /// Gets products by SKUs.
    /// </summary>
    public async Task<ShipBobApiResult<IReadOnlyList<ShipBobProductResponse>>> GetProductsBySkusAsync(
        IEnumerable<string> skus,
        CancellationToken cancellationToken = default)
    {
        var products = new List<ShipBobProductResponse>();

        // ShipBob's filter takes one SKU per call.
        foreach (var sku in skus)
        {
            var result = await GetAllPagesAsync<ShipBobProductsResponse, ShipBobProductResponse>(
                $"/{_settings.ApiVersion}/product?SKU={Uri.EscapeDataString(sku)}",
                page => page.Products,
                page => page.NextPage,
                cancellationToken);
            if (!result.Success)
            {
                return result;
            }

            products.AddRange(result.Data ?? []);
        }

        return new ShipBobApiResult<IReadOnlyList<ShipBobProductResponse>> { Success = true, Data = products };
    }

    #endregion

    #region Inventory

    /// <summary>
    /// Gets inventory levels for all products, split by fulfillment center.
    /// </summary>
    public async Task<ShipBobApiResult<IReadOnlyList<ShipBobInventoryLevelResponse>>> GetInventoryLevelsAsync(
        int pageSize = 250,
        CancellationToken cancellationToken = default)
    {
        return await GetAllPagesAsync<ShipBobInventoryLevelsResponse, ShipBobInventoryLevelResponse>(
            $"/{_settings.ApiVersion}/inventory-level/locations?PageSize={pageSize}",
            page => page.Inventory,
            page => page.NextPage,
            cancellationToken);
    }

    #endregion

    #region Fulfillment Centers

    /// <summary>
    /// Gets all fulfillment centers.
    /// </summary>
    public async Task<ShipBobApiResult<IReadOnlyList<ShipBobFulfillmentCenter>>> GetFulfillmentCentersAsync(
        CancellationToken cancellationToken = default)
    {
        var url = $"/{_settings.ApiVersion}/fulfillment-center";
        return await GetAsync<IReadOnlyList<ShipBobFulfillmentCenter>>(url, cancellationToken);
    }

    #endregion

    #region Webhooks

    /// <summary>
    /// Creates a webhook subscription.
    /// </summary>
    public async Task<ShipBobApiResult<ShipBobWebhookSubscription>> CreateWebhookSubscriptionAsync(
        string topic,
        string subscriptionUrl,
        CancellationToken cancellationToken = default)
    {
        var url = $"/{_settings.ApiVersion}/webhook";
        var request = new ShipBobWebhookSubscriptionRequest
        {
            Topic = topic,
            SubscriptionUrl = subscriptionUrl
        };
        var result = await PostAsync<ShipBobWebhookSubscriptionRequest, ShipBobWebhookSubscription>(url, request, cancellationToken);
        return result with { Data = result.Data == null ? null : FillSingleValues(result.Data) };
    }

    /// <summary>
    /// Gets all webhook subscriptions.
    /// </summary>
    public async Task<ShipBobApiResult<IReadOnlyList<ShipBobWebhookSubscription>>> GetWebhookSubscriptionsAsync(
        CancellationToken cancellationToken = default)
    {
        var url = $"/{_settings.ApiVersion}/webhook";
        var result = await GetAllPagesAsync<ShipBobWebhookSubscriptionsResponse, ShipBobWebhookSubscription>(
            url,
            page => page.Webhooks,
            page => page.NextPage,
            cancellationToken);

        return result with { Data = (result.Data ?? []).Select(FillSingleValues).ToList() };
    }

    /// <summary>
    /// Deletes a webhook subscription.
    /// </summary>
    public async Task<ShipBobApiResult<bool>> DeleteWebhookSubscriptionAsync(
        int webhookId,
        CancellationToken cancellationToken = default)
    {
        return await DeleteWebhookSubscriptionAsync(
            webhookId.ToString(CultureInfo.InvariantCulture),
            cancellationToken);
    }

    /// <summary>
    /// Deletes a webhook subscription.
    /// </summary>
    public async Task<ShipBobApiResult<bool>> DeleteWebhookSubscriptionAsync(
        string subscriptionId,
        CancellationToken cancellationToken = default)
    {
        var url = $"/{_settings.ApiVersion}/webhook/{Uri.EscapeDataString(subscriptionId)}";
        return await DeleteAsync(url, cancellationToken);
    }

    private static ShipBobWebhookSubscription FillSingleValues(ShipBobWebhookSubscription subscription) =>
        subscription with
        {
            Id = int.TryParse(subscription.SubscriptionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0,
            Topic = subscription.Topics?.FirstOrDefault()
        };

    #endregion

    #region HTTP Methods

    /// <summary>
    /// Reads a list that ShipBob splits into pages, following its "next" links.
    /// </summary>
    private async Task<ShipBobApiResult<IReadOnlyList<TItem>>> GetAllPagesAsync<TPage, TItem>(
        string firstUrl,
        Func<TPage, IReadOnlyList<TItem>?> getItems,
        Func<TPage, string?> getNext,
        CancellationToken cancellationToken)
    {
        var items = new List<TItem>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? url = firstUrl;

        while (url != null && visited.Add(url))
        {
            var result = await GetAsync<TPage>(url, cancellationToken);
            if (!result.Success)
            {
                return new ShipBobApiResult<IReadOnlyList<TItem>> { Success = false, Error = result.Error };
            }

            if (result.Data == null)
            {
                break;
            }

            items.AddRange(getItems(result.Data) ?? []);

            var next = getNext(result.Data);
            url = ToRelativePageUrl(next);
            if (url == null && !string.IsNullOrWhiteSpace(next))
            {
                _logger?.LogWarning("ShipBob sent a next page link that cannot be followed; {Count} items were read", items.Count);
            }
        }

        return new ShipBobApiResult<IReadOnlyList<TItem>> { Success = true, Data = items };
    }

    /// <summary>
    /// Keeps only the path and query of a "next" link, so the access token is never sent to another host.
    /// </summary>
    private string? ToRelativePageUrl(string? next)
    {
        if (string.IsNullOrWhiteSpace(next))
        {
            return null;
        }

        var pathAndQuery = Uri.TryCreate(next, UriKind.Absolute, out var absolute) &&
                           absolute.Scheme is "http" or "https"
            ? absolute.PathAndQuery
            : next;

        if (!pathAndQuery.StartsWith('/') || pathAndQuery.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        return pathAndQuery.StartsWith($"/{_settings.ApiVersion}/", StringComparison.OrdinalIgnoreCase)
            ? pathAndQuery
            : $"/{_settings.ApiVersion}{pathAndQuery}";
    }

    private async Task<ShipBobApiResult<TResponse>> GetAsync<TResponse>(
        string url,
        CancellationToken cancellationToken)
    {
        return await SendAsync<TResponse>(HttpMethod.Get, url, null, cancellationToken);
    }

    private async Task<ShipBobApiResult<TResponse>> PostAsync<TRequest, TResponse>(
        string url,
        TRequest request,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(request, JsonOptions);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await SendAsync<TResponse>(HttpMethod.Post, url, content, cancellationToken);
    }

    private async Task<ShipBobApiResult<TResponse>> PatchAsync<TRequest, TResponse>(
        string url,
        TRequest request,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(request, JsonOptions);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await SendAsync<TResponse>(HttpMethod.Patch, url, content, cancellationToken);
    }

    private async Task<ShipBobApiResult<bool>> DeleteAsync(
        string url,
        CancellationToken cancellationToken)
    {
        var result = await SendAsync<object>(HttpMethod.Delete, url, null, cancellationToken);
        return new ShipBobApiResult<bool>
        {
            Success = result.Success,
            Data = result.Success,
            Error = result.Error
        };
    }

    private async Task<ShipBobApiResult<TResponse>> SendAsync<TResponse>(
        HttpMethod method,
        string url,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString("N")[..8];

        try
        {
            if (_httpClient.BaseAddress == null && !ShipBobSettings.IsAllowedApiBaseUrl(_settings.ApiBaseUrl))
            {
                return new ShipBobApiResult<TResponse>
                {
                    Success = false,
                    Error = new ShipBobApiError
                    {
                        StatusCode = 0,
                        Message = "ShipBob API base URL is not allowed.",
                        Type = "InvalidBaseUrl"
                    }
                };
            }

            var requestUri = _httpClient.BaseAddress != null
                ? new Uri(url, UriKind.Relative)
                : new Uri($"{_settings.ApiBaseUrl.TrimEnd('/')}{url}", UriKind.Absolute);

            using var request = new HttpRequestMessage(method, requestUri);
            request.Content = content;

            if (_settings.EnableDebugLogging)
            {
                _logger?.LogDebug("[ShipBob:{RequestId}] {Method} {Url}", requestId, method, url);
                if (content != null)
                {
                    var body = await content.ReadAsStringAsync(cancellationToken);
                    _logger?.LogDebug("[ShipBob:{RequestId}] Request body: {Body}", requestId, body);
                }
            }
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (!string.IsNullOrWhiteSpace(_settings.PersonalAccessToken))
            {
                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", _settings.PersonalAccessToken);
            }

            if (_settings.ChannelId.HasValue)
            {
                request.Headers.TryAddWithoutValidation(
                    "shipbob_channel_id",
                    _settings.ChannelId.Value.ToString(CultureInfo.InvariantCulture));
            }

            using var timeoutCts = !_ownsHttpClient && _settings.TimeoutSeconds > 0
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            timeoutCts?.CancelAfter(TimeSpan.FromSeconds(_settings.TimeoutSeconds));
            var effectiveToken = timeoutCts?.Token ?? cancellationToken;

            using var response = await _httpClient.SendAsync(request, effectiveToken);

            var responseBody = await response.Content.ReadAsStringAsync(effectiveToken);

            if (_settings.EnableDebugLogging)
            {
                _logger?.LogDebug("[ShipBob:{RequestId}] Response {StatusCode}: {Body}",
                    requestId, (int)response.StatusCode, responseBody);
            }

            if (response.IsSuccessStatusCode)
            {
                if (string.IsNullOrWhiteSpace(responseBody))
                {
                    return new ShipBobApiResult<TResponse> { Success = true };
                }

                var data = JsonSerializer.Deserialize<TResponse>(responseBody, JsonOptions);
                return new ShipBobApiResult<TResponse>
                {
                    Success = true,
                    Data = data
                };
            }

            // Parse error response
            var error = ParseError(response, responseBody);
            _logger?.LogWarning("[ShipBob:{RequestId}] API error: {Error}", requestId, error.GetDisplayMessage());

            return new ShipBobApiResult<TResponse>
            {
                Success = false,
                Error = error
            };
        }
        catch (HttpRequestException ex)
        {
            _logger?.LogError(ex, "[ShipBob:{RequestId}] HTTP error", requestId);
            return new ShipBobApiResult<TResponse>
            {
                Success = false,
                Error = new ShipBobApiError
                {
                    StatusCode = 0,
                    Message = ex.Message,
                    Type = "HttpRequestException"
                }
            };
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger?.LogError(ex, "[ShipBob:{RequestId}] Request timeout", requestId);
            return new ShipBobApiResult<TResponse>
            {
                Success = false,
                Error = new ShipBobApiError
                {
                    StatusCode = 0,
                    Message = "Request timed out",
                    Type = "Timeout"
                }
            };
        }
        catch (JsonException ex)
        {
            _logger?.LogError(ex, "[ShipBob:{RequestId}] JSON parsing error", requestId);
            return new ShipBobApiResult<TResponse>
            {
                Success = false,
                Error = new ShipBobApiError
                {
                    StatusCode = 0,
                    Message = $"Failed to parse response: {ex.Message}",
                    Type = "JsonException"
                }
            };
        }
    }

    private static ShipBobApiError ParseError(HttpResponseMessage response, string responseBody)
    {
        TimeSpan? retryAfter = null;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            retryAfter = response.Headers.TryGetValues(RetryAfterHeader, out var values) &&
                         double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                         seconds is >= 0 and <= 86400
                ? TimeSpan.FromSeconds(seconds)
                : response.Headers.RetryAfter?.Delta;
        }

        try
        {
            var errorResponse = JsonSerializer.Deserialize<ShipBobErrorResponse>(responseBody, JsonOptions);
            return new ShipBobApiError
            {
                StatusCode = (int)response.StatusCode,
                Message = errorResponse?.Message ??
                          (errorResponse?.Errors is { Count: > 0 } ? response.ReasonPhrase : GetErrorText(response, responseBody)),
                Type = errorResponse?.Type,
                ValidationErrors = errorResponse?.Errors ?? [],
                RetryAfter = retryAfter
            };
        }
        catch
        {
            return new ShipBobApiError
            {
                StatusCode = (int)response.StatusCode,
                Message = GetErrorText(response, responseBody),
                RetryAfter = retryAfter
            };
        }
    }

    /// <summary>
    /// ShipBob sends some errors as a list of messages per field; those are shown as they arrive.
    /// </summary>
    private static string? GetErrorText(HttpResponseMessage response, string responseBody)
    {
        const int maxLength = 500;
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return response.ReasonPhrase;
        }

        var text = responseBody.Trim();
        return text.Length <= maxLength ? text : text[..maxLength];
    }

    #endregion

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        _disposed = true;
    }
}
