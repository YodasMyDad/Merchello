---
description: Implement IExchangeRateProvider to supply custom or real-time currency exchange rates for Merchello storefronts and invoices.
---

# Creating Custom Exchange Rate Providers

Exchange rate providers supply currency quotes for Merchello's multi-currency storefront and invoicing. There is no base class — implement [`IExchangeRateProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/Interfaces/IExchangeRateProvider.cs) directly (`Metadata`, `GetConfigurationFieldsAsync()`, `ConfigureAsync()`, `GetRatesAsync()`, `GetRateAsync()`).

Only one exchange rate provider is active at a time, managed by `IExchangeRateProviderManager` (`GetProvidersAsync`, `GetActiveProviderAsync`, `SetActiveProviderAsync`, `SaveProviderSettingsAsync`) under **Merchello > Providers > Exchange Rates**.

## How Multi-Currency Uses Your Quotes

- **Basket amounts stay in store currency** — changing the storefront display currency never mutates stored basket totals.
- **Return honest directional quotes:**
  - `GetRatesAsync(baseCurrency)` returns `1 baseCurrency = X targetCurrency` (e.g., Base `USD` → `GBP: 0.79` means 1 USD = 0.79 GBP).
  - `GetRateAsync(fromCurrency, toCurrency)` returns `1 fromCurrency = X toCurrency` (return `1m` when equal).
- **Direction & rate locking are handled by Merchello:** `ExchangeRateCache` fetches `GetRatesAsync(storeCurrencyCode)` and derives both directions and cross-rates automatically:
  - **Display** (`StorefrontDisplayContext.ExchangeRate`, store-to-presentment, e.g., `0.80`): `storeAmount * displayRate`.
  - **Invoice creation** (`Invoice.PricingExchangeRate`, locked presentment-to-store, e.g., `1.25` for 1 GBP = 1.25 USD, with `PricingExchangeRateSource` and `PricingExchangeRateTimestampUtc`): `storeAmount / pricingRate` for presentment totals, `presentmentAmount * pricingRate` for `*InStoreCurrency` reporting fields.
- **Caching & refresh:** `ExchangeRateCache` caches snapshots under `merchello:exchange-rates:{STORE_CURRENCY}` (tag `merchello-exchange-rates`, `Merchello:ExchangeRates:CacheTtlMinutes`, default `60`), persists the last good snapshot in `ExchangeRateProviderSetting.LastRatesJson` as a fallback, and `ExchangeRateRefreshJob` refreshes on `Merchello:ExchangeRates:RefreshIntervalMinutes` (default `60`). Do not add in-process caching inside your provider — return fresh rates with an accurate `TimestampUtc`, and return a failed `ExchangeRateResult` instead of throwing so fallbacks work cleanly.

## Complete Example

```csharp
using System.Net.Http.Json;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Shared.Providers;
using Microsoft.Extensions.Logging;

public class AcmeExchangeRateProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<AcmeExchangeRateProvider> logger) : IExchangeRateProvider
{
    private readonly HttpClient _httpClient = httpClientFactory.CreateClient();
    private ExchangeRateProviderConfiguration? _configuration;

    public ExchangeRateProviderMetadata Metadata => new(
        Alias: "acme-rates", // Unique, immutable
        DisplayName: "Acme Exchange Rates",
        Icon: "icon-globe",
        Description: "Exchange rates from Acme Financial",
        SupportsHistoricalRates: false,
        SupportedCurrencies: []); // Empty = all currencies

    public ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken cancellationToken = default) => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
    [
        new()
        {
            Key = "apiKey",
            Label = "API Key",
            FieldType = ConfigurationFieldType.Password,
            IsRequired = true,
            IsSensitive = true,
            Placeholder = "your-api-key"
        }
    ]);

    public ValueTask ConfigureAsync(
        ExchangeRateProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        _configuration = configuration;
        return ValueTask.CompletedTask;
    }

    public async Task<ExchangeRateResult> GetRatesAsync(
        string baseCurrency,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseCurrency))
            return new ExchangeRateResult(false, "", new(), DateTime.UtcNow, "Base currency is required.");

        var normalizedBase = baseCurrency.ToUpperInvariant();
        try
        {
            var apiKey = _configuration?.GetValue("apiKey") ?? "";
            var response = await _httpClient.GetAsync(
                $"https://api.acme.com/rates?base={Uri.EscapeDataString(normalizedBase)}&apikey={Uri.EscapeDataString(apiKey)}",
                cancellationToken);

            if (!response.IsSuccessStatusCode)
                return new ExchangeRateResult(false, normalizedBase, new(), DateTime.UtcNow, $"API returned {response.StatusCode}");

            var data = await response.Content.ReadFromJsonAsync<AcmeRatesResponse>(cancellationToken);
            if (data?.Rates is null)
                return new ExchangeRateResult(false, normalizedBase, new(), DateTime.UtcNow, "Invalid response.");

            return new ExchangeRateResult(true, normalizedBase, data.Rates, DateTime.UtcNow, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Failed to fetch rates for {Base}", normalizedBase);
            return new ExchangeRateResult(false, normalizedBase, new(), DateTime.UtcNow, ex.Message);
        }
    }

    public async Task<decimal?> GetRateAsync(
        string fromCurrency,
        string toCurrency,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fromCurrency) || string.IsNullOrWhiteSpace(toCurrency))
            return null;

        if (string.Equals(fromCurrency, toCurrency, StringComparison.OrdinalIgnoreCase))
            return 1m;

        try
        {
            var apiKey = _configuration?.GetValue("apiKey") ?? "";
            var response = await _httpClient.GetAsync(
                $"https://api.acme.com/rate?from={Uri.EscapeDataString(fromCurrency.ToUpperInvariant())}&to={Uri.EscapeDataString(toCurrency.ToUpperInvariant())}&apikey={Uri.EscapeDataString(apiKey)}",
                cancellationToken);

            if (!response.IsSuccessStatusCode) return null;

            var data = await response.Content.ReadFromJsonAsync<AcmeSingleRateResponse>(cancellationToken);
            return data?.Rate;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Failed to fetch rate {From}->{To}", fromCurrency, toCurrency);
            return null;
        }
    }
}
```

## Key Contracts & DI

- **`ExchangeRateResult`:** `record ExchangeRateResult(bool Success, string BaseCurrency, Dictionary<string, decimal> Rates, DateTime TimestampUtc, string? ErrorMessage)`.
- **No configuration needed?** Return `ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>([])` from `GetConfigurationFieldsAsync()` and `ValueTask.CompletedTask` from `ConfigureAsync()`.
- **Constructor injection only:** `ExtensionManager` activates providers via `ActivatorUtilities.CreateInstance`; store `ExchangeRateProviderConfiguration` in a private field inside `ConfigureAsync()` (see [Extension Manager](extension-manager.md)).

## Built-in Provider for Reference

| Provider | Source | Notes |
|---|---|---|
| Frankfurter | [FrankfurterExchangeRateProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/FrankfurterExchangeRateProvider.cs) | Free ECB rates via `api.frankfurter.dev/v1`, no API key required |

Contracts: [IExchangeRateProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/Interfaces/IExchangeRateProvider.cs) · [ExchangeRateProviderMetadata.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Models/ExchangeRateProviderMetadata.cs)
