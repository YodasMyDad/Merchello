using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Shipping.Providers.Shipmondo.Models;

namespace Merchello.Core.Shipping.Providers.Shipmondo;

/// <summary>
/// HTTP client for Shipmondo API v3 with HTTP Basic authentication.
/// </summary>
public class ShipmondoApiClient : IDisposable
{
    private const string ProductionBaseUrl = "https://app.shipmondo.com/api/public/v3";
    private const string SandboxBaseUrl = "https://sandbox.shipmondo.com/api/public/v3";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _basicAuthCredentials;
    private readonly bool _useSandbox;
    private bool _disposed;

    /// <summary>
    /// Creates a new Shipmondo API client with its own internally managed HttpClient.
    /// </summary>
    public ShipmondoApiClient(
        string apiUser,
        string apiKey,
        bool useSandbox = true)
    {
        _basicAuthCredentials = EncodeBasicCredentials(apiUser, apiKey);
        _useSandbox = useSandbox;

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _httpClient = new HttpClient(handler);
        _ownsHttpClient = true;
    }

    /// <summary>
    /// Creates a new Shipmondo API client with an externally managed HttpClient.
    /// </summary>
    public ShipmondoApiClient(
        HttpClient httpClient,
        string apiUser,
        string apiKey,
        bool useSandbox = true)
    {
        _httpClient = httpClient;
        _ownsHttpClient = false;
        _basicAuthCredentials = EncodeBasicCredentials(apiUser, apiKey);
        _useSandbox = useSandbox;
    }

    private string BaseUrl => _useSandbox ? SandboxBaseUrl : ProductionBaseUrl;

    /// <summary>
    /// Requests available shipping quotes from Shipmondo POST /quotes/list.
    /// </summary>
    public async Task<ShipmondoQuoteListResult> GetQuotesAsync(
        ShipmondoQuoteListRequest request,
        CancellationToken cancellationToken = default)
    {
        var url = $"{BaseUrl}/quotes/list";

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Basic", _basicAuthCredentials);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        httpRequest.Content = JsonContent.Create(request, options: JsonOptions);

        using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            return BuildErrorResult(response.StatusCode, content);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return new ShipmondoQuoteListResult
            {
                Errors = ["Shipmondo API returned an empty response."]
            };
        }

        try
        {
            var quotes = JsonSerializer.Deserialize<List<ShipmondoQuote>>(content, JsonOptions) ?? [];
            return new ShipmondoQuoteListResult { Quotes = quotes };
        }
        catch (JsonException ex)
        {
            return new ShipmondoQuoteListResult
            {
                Errors = [$"Failed to parse Shipmondo API response: {ex.Message}"]
            };
        }
    }

    private static ShipmondoQuoteListResult BuildErrorResult(HttpStatusCode statusCode, string content)
    {
        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                var errorResponse = JsonSerializer.Deserialize<ShipmondoErrorResponse>(content, JsonOptions);
                var message = !string.IsNullOrWhiteSpace(errorResponse?.Error)
                    ? errorResponse.Error
                    : errorResponse?.Message;

                if (!string.IsNullOrWhiteSpace(message))
                {
                    return new ShipmondoQuoteListResult
                    {
                        Errors = [$"Shipmondo API error ({(int)statusCode}): {message.Trim()}"]
                    };
                }
            }
            catch (JsonException)
            {
                // Fall through to generic status error below
            }
        }

        return new ShipmondoQuoteListResult
        {
            Errors = [$"Shipmondo API error: {statusCode} - {content}"]
        };
    }

    private static string EncodeBasicCredentials(string apiUser, string apiKey)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiUser}:{apiKey}"));

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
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
