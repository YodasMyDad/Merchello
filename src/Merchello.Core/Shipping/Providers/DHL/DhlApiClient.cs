using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Shipping.Providers.DHL.Models;

namespace Merchello.Core.Shipping.Providers.DHL;

/// <summary>
/// HTTP client for DHL Express MyDHL API with HTTP Basic authentication.
/// </summary>
public class DhlApiClient : IDisposable
{
    private const string ProductionBaseUrl = "https://express.api.dhl.com/mydhlapi";
    private const string SandboxBaseUrl = "https://express.api.dhl.com/mydhlapi/test";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _basicAuthCredentials;
    private readonly string _accountNumber;
    private readonly bool _useSandbox;
    private readonly bool _isCustomsDeclarable;
    private readonly int _plannedShippingDaysOffset;
    private bool _disposed;

    /// <summary>
    /// Creates a new DHL Express API client with its own internally managed HttpClient.
    /// </summary>
    public DhlApiClient(
        string apiKey,
        string apiSecret,
        string accountNumber,
        bool useSandbox = true,
        bool isCustomsDeclarable = false,
        int plannedShippingDaysOffset = 1)
    {
        _basicAuthCredentials = EncodeBasicCredentials(apiKey, apiSecret);
        _accountNumber = accountNumber;
        _useSandbox = useSandbox;
        _isCustomsDeclarable = isCustomsDeclarable;
        _plannedShippingDaysOffset = Math.Clamp(plannedShippingDaysOffset, 0, 3);

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _httpClient = new HttpClient(handler);
        _ownsHttpClient = true;
    }

    /// <summary>
    /// Creates a new DHL Express API client with an externally managed HttpClient.
    /// </summary>
    public DhlApiClient(
        HttpClient httpClient,
        string apiKey,
        string apiSecret,
        string accountNumber,
        bool useSandbox = true,
        bool isCustomsDeclarable = false,
        int plannedShippingDaysOffset = 1)
    {
        _httpClient = httpClient;
        _ownsHttpClient = false;
        _basicAuthCredentials = EncodeBasicCredentials(apiKey, apiSecret);
        _accountNumber = accountNumber;
        _useSandbox = useSandbox;
        _isCustomsDeclarable = isCustomsDeclarable;
        _plannedShippingDaysOffset = Math.Clamp(plannedShippingDaysOffset, 0, 3);
    }

    private string BaseUrl => _useSandbox ? SandboxBaseUrl : ProductionBaseUrl;

    /// <summary>
    /// Builds a DHL Express MyDHL API POST /rates request payload.
    /// </summary>
    public DhlRateRequest BuildRateRequest(
        DhlCustomerAddress shipper,
        DhlCustomerAddress receiver,
        List<DhlPackage> packages,
        DateTime? utcNow = null)
    {
        var plannedShippingDate = (utcNow ?? DateTime.UtcNow)
            .AddDays(_plannedShippingDaysOffset)
            .ToString("yyyy-MM-dd'T'HH:mm:ss 'GMT+00:00'", CultureInfo.InvariantCulture);

        return new DhlRateRequest
        {
            CustomerDetails = new DhlCustomerDetails
            {
                ShipperDetails = shipper,
                ReceiverDetails = receiver
            },
            Accounts =
            [
                new DhlAccount
                {
                    TypeCode = "shipper",
                    Number = _accountNumber
                }
            ],
            PlannedShippingDateAndTime = plannedShippingDate,
            UnitOfMeasurement = "metric",
            IsCustomsDeclarable = _isCustomsDeclarable,
            Packages = packages
        };
    }

    /// <summary>
    /// Gets real-time shipping rate quotes from DHL Express MyDHL API.
    /// </summary>
    public async Task<DhlRateResponse> GetRatesAsync(
        DhlRateRequest request,
        CancellationToken cancellationToken = default)
    {
        var url = $"{BaseUrl}/rates";

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Basic", _basicAuthCredentials);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        httpRequest.Content = JsonContent.Create(request, options: JsonOptions);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            return BuildErrorResponse(response.StatusCode, content);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return new DhlRateResponse
            {
                Errors = ["DHL Express API returned an empty response."]
            };
        }

        try
        {
            return JsonSerializer.Deserialize<DhlRateResponse>(content, JsonOptions)
                ?? new DhlRateResponse();
        }
        catch (JsonException ex)
        {
            return new DhlRateResponse
            {
                Errors = [$"Failed to parse DHL Express API response: {ex.Message}"]
            };
        }
    }

    private static DhlRateResponse BuildErrorResponse(HttpStatusCode statusCode, string content)
    {
        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                var errorResponse = JsonSerializer.Deserialize<DhlErrorResponse>(content, JsonOptions);
                if (errorResponse != null)
                {
                    List<string> messages = [];
                    var primary = !string.IsNullOrWhiteSpace(errorResponse.Detail)
                        ? errorResponse.Detail
                        : !string.IsNullOrWhiteSpace(errorResponse.Message)
                            ? errorResponse.Message
                            : errorResponse.Title;

                    if (!string.IsNullOrWhiteSpace(primary))
                    {
                        var prefix = !string.IsNullOrWhiteSpace(errorResponse.Title) &&
                                     !string.Equals(errorResponse.Title, primary, StringComparison.OrdinalIgnoreCase)
                            ? $"{errorResponse.Title}: "
                            : string.Empty;
                        messages.Add($"DHL API error ({(int)statusCode}): {prefix}{primary}");
                    }

                    if (errorResponse.AdditionalDetails is { Count: > 0 })
                    {
                        foreach (var detail in errorResponse.AdditionalDetails.Where(d => !string.IsNullOrWhiteSpace(d)))
                        {
                            messages.Add(detail.Trim());
                        }
                    }

                    if (messages.Count > 0)
                    {
                        return new DhlRateResponse { Errors = messages };
                    }
                }
            }
            catch (JsonException)
            {
                // Fall through to generic status error below
            }
        }

        return new DhlRateResponse
        {
            Errors = [$"DHL API error: {statusCode} - {content}"]
        };
    }

    private static string EncodeBasicCredentials(string apiKey, string apiSecret)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:{apiSecret}"));

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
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
