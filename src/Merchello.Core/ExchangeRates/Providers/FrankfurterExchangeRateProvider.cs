using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Shared.Providers;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.ExchangeRates.Providers;

public class FrankfurterExchangeRateProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<FrankfurterExchangeRateProvider> logger) : IExchangeRateProvider
{
    private const string DefaultBaseUrl = "https://api.frankfurter.dev/v1";
    private const string BaseUrlKey = "baseUrl";
    private readonly HttpClient _httpClient = httpClientFactory.CreateClient();
    private string _baseUrl = DefaultBaseUrl;

    public ExchangeRateProviderMetadata Metadata => new(
        Alias: "frankfurter",
        DisplayName: "Frankfurter (ECB Rates)",
        Icon: "icon-globe",
        Description: "Free exchange rates from the European Central Bank via frankfurter.dev",
        SupportsHistoricalRates: true,
        SupportedCurrencies: []);

    public ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [
            new()
            {
                Key = BaseUrlKey,
                Label = "API Base URL",
                Description = "Optional. A self-hosted Frankfurter or another host with the same /latest response. Leave empty for api.frankfurter.dev.",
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

    public async Task<ExchangeRateResult> GetRatesAsync(
        string baseCurrency,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseCurrency))
        {
            return new ExchangeRateResult(false, "", new(), DateTime.UtcNow, "Base currency is required.");
        }

        try
        {
            using var response = await _httpClient.GetAsync(
                $"{_baseUrl}/latest?base={Uri.EscapeDataString(baseCurrency.ToUpperInvariant())}",
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return new ExchangeRateResult(
                    false,
                    baseCurrency.ToUpperInvariant(),
                    new(),
                    DateTime.UtcNow,
                    $"API returned {response.StatusCode}");
            }

            var data = await response.Content.ReadFromJsonAsync<FrankfurterResponse>(cancellationToken: cancellationToken);
            if (data?.Rates == null || string.IsNullOrWhiteSpace(data.Base))
            {
                return new ExchangeRateResult(false, baseCurrency.ToUpperInvariant(), new(), DateTime.UtcNow, "Invalid response.");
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

        if (string.Equals(fromCurrency, toCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        try
        {
            var from = Uri.EscapeDataString(fromCurrency.ToUpperInvariant());
            var to = Uri.EscapeDataString(toCurrency.ToUpperInvariant());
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
                if (string.Equals(kvp.Key, toCurrency, StringComparison.OrdinalIgnoreCase))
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
        if (string.IsNullOrWhiteSpace(configured))
        {
            return DefaultBaseUrl;
        }

        var baseUrl = configured.Trim().TrimEnd('/');
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            return baseUrl;
        }

        logger.LogWarning("Ignoring invalid Frankfurter API base URL {BaseUrl}", configured);
        return DefaultBaseUrl;
    }
}
