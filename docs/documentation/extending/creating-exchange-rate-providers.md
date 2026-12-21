---
description: Implement IExchangeRateProvider to supply custom or real-time currency exchange rates for Merchello storefronts and invoices.
---

# Creating Custom Exchange Rate Providers

Exchange rate providers supply currency quotes for multi-currency storefronts and invoicing. There is no base class — implement [`IExchangeRateProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/Interfaces/IExchangeRateProvider.cs) (`Metadata`, `GetConfigurationFieldsAsync()`, `ConfigureAsync()`, `GetRatesAsync()`, `GetRateAsync()`). Only one provider is active at a time (`IExchangeRateProviderManager`: `GetProvidersAsync`, `GetActiveProviderAsync`, `SetActiveProviderAsync`, `SaveProviderSettingsAsync` under **Merchello > Providers > Exchange Rates**). Discovery, `pluginAssemblies`, and DI follow [Extension Manager](extension-manager.md).

## Multi-Currency & Caching Semantics

- **Basket amounts stay in store currency;** display conversion happens on the fly.
- **Return direct quotes:** `GetRatesAsync(baseCurrency)` returns `1 base = X target` (e.g., Base `USD` → `GBP: 0.79`); `GetRateAsync(from, to)` returns `1 from = X to` (`1m` when equal).
- **Direction & locking are handled by Merchello:** `ExchangeRateCache` fetches `GetRatesAsync(storeCurrencyCode)` and derives:
  - **Display** (`StorefrontDisplayContext.ExchangeRate`, store-to-presentment, e.g. `0.80`): `storeAmount * displayRate`.
  - **Invoice creation** (`Invoice.PricingExchangeRate`, locked presentment-to-store, e.g. `1.25` for `1 GBP = 1.25 USD`, plus `PricingExchangeRateSource` & `PricingExchangeRateTimestampUtc`): `storeAmount / pricingRate` for presentment totals and `presentmentAmount * pricingRate` for `*InStoreCurrency` reporting.
- **Caching & refresh:** `ExchangeRateCache` caches at `merchello:exchange-rates:{STORE_CURRENCY}` (tag `merchello-exchange-rates`, `Merchello:ExchangeRates:CacheTtlMinutes`, default `60`), persists `ExchangeRateProviderSetting.LastRatesJson` as fallback, and `ExchangeRateRefreshJob` refreshes every `RefreshIntervalMinutes` (`60`). **Never cache inside your provider** — return fresh rates with accurate `TimestampUtc` and return a failed `ExchangeRateResult` instead of throwing.

## Minimal Skeleton

```csharp
using System.Net.Http.Json;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Shared.Providers;
using Microsoft.Extensions.Logging;

public class AcmeExchangeRateProvider(IHttpClientFactory httpClientFactory, ILogger<AcmeExchangeRateProvider> logger)
    : IExchangeRateProvider
{
    private ExchangeRateProviderConfiguration? _config;

    public ExchangeRateProviderMetadata Metadata => new(
        Alias: "acme-rates", DisplayName: "Acme Exchange Rates", Icon: "icon-globe",
        Description: "Exchange rates from Acme Financial",
        SupportsHistoricalRates: false, SupportedCurrencies: []); // Empty = all currencies

    public ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(CancellationToken ct = default)
        => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
        [new() { Key = "apiKey", Label = "API Key", FieldType = ConfigurationFieldType.Password, IsRequired = true, IsSensitive = true }]);

    public ValueTask ConfigureAsync(ExchangeRateProviderConfiguration? configuration, CancellationToken ct = default)
    { _config = configuration; return ValueTask.CompletedTask; }

    public async Task<ExchangeRateResult> GetRatesAsync(string baseCurrency, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(baseCurrency)) return new(false, "", new(), DateTime.UtcNow, "Base currency is required.");
        var b = baseCurrency.ToUpperInvariant();
        try
        {
            using var res = await httpClientFactory.CreateClient("AcmeExchangeRates").GetAsync(
                $"https://api.acme.com/rates?base={Uri.EscapeDataString(b)}&apikey={Uri.EscapeDataString(_config?.GetValue("apiKey") ?? "")}", ct);
            if (!res.IsSuccessStatusCode) return new(false, b, new(), DateTime.UtcNow, $"API returned {res.StatusCode}");
            var data = await res.Content.ReadFromJsonAsync<AcmeRatesResponse>(ct);
            return data?.Rates is null ? new(false, b, new(), DateTime.UtcNow, "Invalid response.") : new(true, b, data.Rates, DateTime.UtcNow, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        { logger.LogWarning(ex, "Rates fetch failed for {Base}", b); return new(false, b, new(), DateTime.UtcNow, ex.Message); }
    }

    public async Task<decimal?> GetRateAsync(string fromCurrency, string toCurrency, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fromCurrency) || string.IsNullOrWhiteSpace(toCurrency)) return null;
        if (string.Equals(fromCurrency, toCurrency, StringComparison.OrdinalIgnoreCase)) return 1m;
        var rates = await GetRatesAsync(fromCurrency, ct);
        return rates.Success && rates.Rates.TryGetValue(toCurrency.ToUpperInvariant(), out var rate) ? rate : null;
    }
}
```

## Outbound `HttpClient` Hardening & Reference

- **Hardened named `HttpClient`:** Register a named client (e.g., `"AcmeExchangeRates"`) in your `IComposer` / `Program.cs` using `ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) })` so outbound rate calls prevent redirect-based SSRF, avoid unintended proxy leaks, and honor DNS rotation.
- **`ExchangeRateResult`:** `record ExchangeRateResult(bool Success, string BaseCurrency, Dictionary<string, decimal> Rates, DateTime TimestampUtc, string? ErrorMessage)`.
- **No settings needed?** Return `[]` from `GetConfigurationFieldsAsync()` and `ValueTask.CompletedTask` from `ConfigureAsync()`.
- **Built-in:** [FrankfurterExchangeRateProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/FrankfurterExchangeRateProvider.cs) (free ECB rates via `api.frankfurter.dev/v1`, no API key).
- **Contracts:** [IExchangeRateProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/Interfaces/IExchangeRateProvider.cs) · [ExchangeRateProviderMetadata.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Models/ExchangeRateProviderMetadata.cs) · [Extension Manager](extension-manager.md)
