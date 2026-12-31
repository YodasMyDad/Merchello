using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Security;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.ExchangeRates.Providers;

public class FrankfurterExchangeRateProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<FrankfurterExchangeRateProvider> logger) : IExchangeRateProvider
{
    public const string HttpClientName = "Frankfurter";
    public const string DefaultBaseUrl = "https://api.frankfurter.dev/v1";
    public const string BaseUrlKey = "baseUrl";

    private readonly HttpClient _httpClient = httpClientFactory.CreateClient(HttpClientName);
    private volatile string _baseUrl = DefaultBaseUrl;

    private static readonly string[] EcbSupportedCurrencies =
    [
        "AUD", "BRL", "CAD", "CHF", "CNY", "CZK", "DKK", "EUR", "GBP", "HKD",
        "HUF", "IDR", "ILS", "INR", "ISK", "JPY", "KRW", "MXN", "MYR", "NOK",
        "NZD", "PHP", "PLN", "RON", "SEK", "SGD", "THB", "TRY", "USD", "ZAR"
    ];

    public ExchangeRateProviderMetadata Metadata => new(
        Alias: "frankfurter",
        DisplayName: "Frankfurter (ECB Rates)",
        Icon: "icon-globe",
        Description: "Free exchange rates from the European Central Bank via frankfurter.dev",
        SupportsHistoricalRates: true,
        SupportedCurrencies: EcbSupportedCurrencies);

    public ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = BaseUrlKey,
                Label = "API Base URL",
                Description = "Optional. Base URL for a self-hosted Frankfurter instance or compatible host (without /latest). Leave empty for api.frankfurter.dev.",
                FieldType = ConfigurationFieldType.Url,
                IsRequired = false,
                Placeholder = DefaultBaseUrl
            }
        ]);

    public ValueTask ConfigureAsync(
        ExchangeRateProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        _baseUrl = ResolveBaseUrl(configuration?.GetValue(BaseUrlKey));
        return ValueTask.CompletedTask;
    }

    public static bool TryValidateBaseUrl(
        string? configured,
        out string normalizedBaseUrl,
        out string error)
    {
        normalizedBaseUrl = DefaultBaseUrl;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(configured))
        {
            return true;
        }

        var trimmed = configured.Trim();
        if (trimmed.Contains('?') || trimmed.Contains('#'))
        {
            error = "API Base URL must not include a query string or fragment.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            error = "API Base URL must be an absolute HTTP or HTTPS URL.";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            error = "API Base URL must use HTTP or HTTPS.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "API Base URL must include a valid host.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || HasAuthorityUserInfoMarker(trimmed))
        {
            error = "API Base URL must not include embedded credentials.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            error = "API Base URL must not include a query string or fragment.";
            return false;
        }

        if (UrlSecurityValidator.IsCloudMetadataHostName(uri.DnsSafeHost))
        {
            error = "Cloud metadata hostnames are not allowed for API Base URL.";
            return false;
        }

        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            if (!IPAddress.TryParse(uri.DnsSafeHost, out var ip))
            {
                error = "API Base URL contains an invalid IP host.";
                return false;
            }

            if (UrlSecurityValidator.IsMetadataOrLinkLocalAddress(ip))
            {
                error = "Link-local, cloud metadata, and reserved IP ranges are not allowed for API Base URL.";
                return false;
            }
        }

        normalizedBaseUrl = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return true;
    }

    public async Task<ExchangeRateResult> GetRatesAsync(
        string baseCurrency,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseCurrency))
        {
            return new ExchangeRateResult(false, "", new(), DateTime.UtcNow, "Base currency is required.");
        }

        var normalizedBase = baseCurrency.Trim().ToUpperInvariant();
        try
        {
            using var response = await _httpClient.GetAsync(
                $"{_baseUrl}/latest?base={Uri.EscapeDataString(normalizedBase)}",
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return new ExchangeRateResult(
                    false,
                    normalizedBase,
                    new(),
                    DateTime.UtcNow,
                    $"API returned {response.StatusCode}");
            }

            var data = await response.Content.ReadFromJsonAsync<FrankfurterResponse>(cancellationToken: cancellationToken);
            if (data?.Rates == null || string.IsNullOrWhiteSpace(data.Base))
            {
                return new ExchangeRateResult(false, normalizedBase, new(), DateTime.UtcNow, "Invalid response.");
            }

            var timestampUtc = DateTime.UtcNow;
            if (DateTime.TryParse(
                data.Date,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsedDate))
            {
                timestampUtc = DateTime.SpecifyKind(parsedDate, DateTimeKind.Utc);
            }

            var normalizedRates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in data.Rates)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value > 0m)
                {
                    normalizedRates[kvp.Key.ToUpperInvariant()] = kvp.Value;
                }
            }

            return new ExchangeRateResult(
                true,
                data.Base.ToUpperInvariant(),
                normalizedRates,
                timestampUtc,
                null);
        }
        catch (Exception ex) when (
            ex is HttpRequestException or JsonException or InvalidOperationException ||
            (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Frankfurter GetRatesAsync failed for base {BaseCurrency}", baseCurrency);
            return new ExchangeRateResult(false, baseCurrency.ToUpperInvariant(), new(), DateTime.UtcNow, ex.Message);
        }
    }

    public async Task<decimal?> GetRateAsync(
        string fromCurrency,
        string toCurrency,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fromCurrency) || string.IsNullOrWhiteSpace(toCurrency))
        {
            return null;
        }

        var normalizedFrom = fromCurrency.Trim().ToUpperInvariant();
        var normalizedTo = toCurrency.Trim().ToUpperInvariant();
        if (string.Equals(normalizedFrom, normalizedTo, StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        try
        {
            var from = Uri.EscapeDataString(normalizedFrom);
            var to = Uri.EscapeDataString(normalizedTo);
            using var response = await _httpClient.GetAsync($"{_baseUrl}/latest?base={from}&symbols={to}", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var data = await response.Content.ReadFromJsonAsync<FrankfurterResponse>(cancellationToken: cancellationToken);
            if (data?.Rates == null)
            {
                return null;
            }

            foreach (var kvp in data.Rates)
            {
                if (string.Equals(kvp.Key, normalizedTo, StringComparison.OrdinalIgnoreCase))
                {
                    return kvp.Value > 0m ? kvp.Value : null;
                }
            }

            return null;
        }
        catch (Exception ex) when (
            ex is HttpRequestException or JsonException or InvalidOperationException ||
            (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Frankfurter GetRateAsync failed for {From}->{To}", fromCurrency, toCurrency);
            return null;
        }
    }

    private string ResolveBaseUrl(string? configured)
    {
        if (TryValidateBaseUrl(configured, out var normalizedBaseUrl, out var error))
        {
            return normalizedBaseUrl;
        }

        logger.LogWarning("Ignoring invalid Frankfurter API base URL: {Reason}", error);
        return DefaultBaseUrl;
    }

    private static bool HasAuthorityUserInfoMarker(string url)
    {
        var schemeDelimiter = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeDelimiter < 0)
        {
            return false;
        }

        var authorityStart = schemeDelimiter + 3;
        var authorityEnd = url.IndexOf('/', authorityStart);
        var authority = authorityEnd >= 0
            ? url.AsSpan(authorityStart, authorityEnd - authorityStart)
            : url.AsSpan(authorityStart);
        return authority.IndexOf('@') >= 0;
    }
}
