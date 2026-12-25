---
description: Configure pluggable exchange rate providers (including the built-in Frankfurter ECB provider) and rate caching.
---

# Exchange Rate Providers

Merchello fetches exchange rates through a pluggable provider system, shipping with the free **Frankfurter** (European Central Bank) provider out of the box. For custom or real-time feeds, see [Creating Custom Exchange Rate Providers](../extending/creating-exchange-rate-providers.md).

## Provider Architecture

Providers implement [`IExchangeRateProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/Interfaces/IExchangeRateProvider.cs):

- **Discovery:** Auto-discovered at startup by `ExtensionManager` (one of 18 plugin interfaces scanned in `Startup.DiscoverProviderAssemblies()`). Pass external unloaded assemblies to `builder.AddMerchello(pluginAssemblies)`.
- **Configuration:** Dynamic backoffice fields via `GetConfigurationFieldsAsync()` and `ConfigureAsync()`.
- **Single active provider:** Only one provider can be active at a time (radio selection enforced by [`ExchangeRateProviderManager.SetActiveProviderAsync()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/ExchangeRateProviderManager.cs)). If none is active, [`GetActiveProviderAsync()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/ExchangeRateProviderManager.cs) defaults to `"frankfurter"` (or the first discovered provider) and persists activation.

## Built-in: Frankfurter (ECB Rates)

Source: [`FrankfurterExchangeRateProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Providers/FrankfurterExchangeRateProvider.cs)

| Property | Value |
|----------|-------|
| Alias | `frankfurter` |
| Display Name | `Frankfurter (ECB Rates)` |
| Endpoint | `GET https://api.frankfurter.dev/v1/latest?base={baseCurrency}` |
| Configuration | None required (free, no API key). Optional `baseUrl`, see below |
| `SupportsHistoricalRates` | `true` |
| `SupportedCurrencies` | `[]` (all ECB-supported currencies) |

Returns an [`ExchangeRateResult`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Models/ExchangeRateResult.cs) (`Success`, `BaseCurrency`, `Rates`, `TimestampUtc`, `ErrorMessage`).

**Limitations:** ECB updates once per business day (~16:00 CET), weekends use Friday's rate, and some exotic/pegged currencies are unavailable. Build a custom provider if you need intraday rates, broader currency coverage, SLAs, or custom FX markups.

### Using Another Host

Set **API Base URL** (`baseUrl`) in the provider settings to point Merchello at a [self-hosted Frankfurter](https://frankfurter.dev) instance (for example, `http://frankfurter:8080/v1` in Docker or an internal/reverse-proxied endpoint) or any host exposing the same `{baseUrl}/latest?base={currency}` JSON contract, for example when `api.frankfurter.dev` is unreachable. Leave it empty to use the default `https://api.frankfurter.dev/v1`.

- Must be an absolute `http://` or `https://` URL with no query string, fragment, or embedded credentials.
- Automatic HTTP redirects are disabled and link-local or cloud metadata targets (such as `169.254.169.254` and `metadata.google.internal`) are blocked.

## Exchange Rate Cache

[`IExchangeRateCache`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Services/Interfaces/IExchangeRateCache.cs) avoids per-request HTTP calls with a three-layer lookup:

```text
Request -> 1. ICacheService
              - Store-scoped: "merchello:s:{storeId:N}:exchange-rates:{currency}"
              - Global / default: "merchello:exchange-rates:{currency}"
              - Cache tag: "merchello-exchange-rates"
        -> 2. Database snapshot (ExchangeRateProviderSetting.LastRatesJson)
        -> 3. RefreshAsync() -> Active provider API -> Persist DB snapshot + invalidate cache
```

### Configuration (`Merchello:ExchangeRates`)

Bound to [`ExchangeRateOptions`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Models/ExchangeRateOptions.cs) (minimum 1 minute enforced at runtime):

```json
{
  "Merchello": {
    "ExchangeRates": {
      "CacheTtlMinutes": 60,
      "RefreshIntervalMinutes": 60
    }
  }
}
```

| Key | Default | Purpose |
|-----|---------|---------|
| `CacheTtlMinutes` | `60` | In-memory cache TTL before reloading from DB/provider |
| `RefreshIntervalMinutes` | `60` | Interval for `ExchangeRateRefreshJob` |

### Identity, Inverse, and Cross Rates

The cache stores one snapshot keyed to `StoreCurrencyCode` and computes any requested `(fromCurrency, toCurrency)` pair:

- **Identity (`from == to`):** Returns `1m` immediately (`ExchangeRateQuote(1m, DateTime.UtcNow, "identity")`) without cache or API calls.
- **Direct (`from == base`):** Returns `snapshot.Rates[to]`.
- **Inverse (`to == base`):** Returns `1m / snapshot.Rates[from]`.
- **Cross rate (`EUR -> JPY` when store is `GBP`):** Returns `snapshot.Rates["JPY"] / snapshot.Rates["EUR"]` (e.g. `189.50 / 1.17 = 161.97`).

## Background Refresh Job and Snapshots

[`ExchangeRateRefreshJob`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Services/ExchangeRateRefreshJob.cs) inherits `BackgroundService` (one of the hosted jobs registered by `AddMerchello()`) and uses `HostedServiceRuntimeGate` (waits for `RuntimeLevel.Run` and retries transient SQLite locks). On each tick it:

1. Calls `GetRatesAsync(storeCurrency)` on the active provider.
2. Persists an `ExchangeRateSnapshot` (`ProviderAlias`, `BaseCurrency`, `Rates`, `TimestampUtc`) into `ExchangeRateProviderSetting.LastRatesJson` (with `LastFetchedAt`) in `merchelloProviderConfigurations` and invalidates the cache tag.
3. Publishes `ExchangeRatesRefreshedNotification` on success, or `ExchangeRateFetchFailedNotification` (including `ConsecutiveFailureCount`) on failure while retaining the last stored snapshot as fallback.

## Rate Quotes

`IExchangeRateCache.GetRateQuoteAsync(fromCurrency, toCurrency, ct)` returns an [`ExchangeRateQuote`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/ExchangeRates/Models/ExchangeRateQuote.cs) in the requested `fromCurrency -> toCurrency` direction:

| Property | Description |
|----------|-------------|
| `Rate` | Exchange rate from `fromCurrency` to `toCurrency` |
| `TimestampUtc` | Snapshot UTC timestamp (or current UTC for `"identity"`) |
| `Source` | Provider alias (e.g. `"frankfurter"`) or `"identity"` |

At checkout, `InvoiceService` calls `GetRateQuoteAsync(presentmentCurrency, storeCurrency, ct)` and locks `Rate`, `Source`, and `TimestampUtc` onto `Invoice.PricingExchangeRate*` (see [Multi-Currency Overview](multi-currency-overview.md#rate-locking-at-invoice-creation)).

## Building a Custom Provider

Condensed skeleton (full walkthrough in [Creating Custom Exchange Rate Providers](../extending/creating-exchange-rate-providers.md)):

```csharp
public class OpenExchangeRatesProvider : IExchangeRateProvider
{
    public ExchangeRateProviderMetadata Metadata => new(
        Alias: "open-exchange-rates",
        DisplayName: "Open Exchange Rates",
        Icon: "icon-globe",
        Description: "Real-time rates from openexchangerates.org",
        SupportsHistoricalRates: true,
        SupportedCurrencies: []);

    public ValueTask<IEnumerable<ProviderConfigurationField>> GetConfigurationFieldsAsync(
        CancellationToken ct = default) => ValueTask.FromResult<IEnumerable<ProviderConfigurationField>>(
    [
        new()
        {
            Key = "appId",
            Label = "App ID",
            FieldType = ConfigurationFieldType.Password,
            IsRequired = true,
            IsSensitive = true,
            Description = "Your Open Exchange Rates App ID"
        }
    ]);

    public ValueTask ConfigureAsync(ExchangeRateProviderConfiguration? configuration, CancellationToken ct = default)
        => ValueTask.CompletedTask;

    public async Task<ExchangeRateResult> GetRatesAsync(string baseCurrency, CancellationToken ct = default)
    {
        var rates = new Dictionary<string, decimal> { ["EUR"] = 0.92m, ["GBP"] = 0.79m };
        return new ExchangeRateResult(true, baseCurrency.ToUpperInvariant(), rates, DateTime.UtcNow, null);
    }

    public async Task<decimal?> GetRateAsync(string fromCurrency, string toCurrency, CancellationToken ct = default)
    {
        if (string.Equals(fromCurrency, toCurrency, StringComparison.OrdinalIgnoreCase)) return 1m;
        var result = await GetRatesAsync(fromCurrency, ct);
        return result.Success ? result.Rates.GetValueOrDefault(toCurrency.ToUpperInvariant()) : null;
    }
}
```

Implementation notes:

- **Rate direction:** Return rates as `1 baseCurrency = X targetCurrency`; `ExchangeRateCache` handles inversion and cross-rates.
- **Error handling:** Return `ExchangeRateResult(false, ..., ErrorMessage: "...")` instead of throwing so the cache and refresh job fall back to the last DB snapshot.
- **Identity short-circuit:** Return `1m` immediately when `fromCurrency == toCurrency`.
- **Sensitive fields:** Set `FieldType = ConfigurationFieldType.Password` and `IsSensitive = true` so credentials are masked in the backoffice UI.
- **Supported currencies:** Leave `SupportedCurrencies` empty (`[]`) to advertise all currencies.

## Provider Manager and Admin API

`IExchangeRateProviderManager` manages provider discovery, activation, and settings:

| Method | Description |
|--------|-------------|
| `GetProvidersAsync(ct)` | List all discovered providers with saved configuration |
| `GetActiveProviderAsync(ct)` | Return active provider (auto-activates `"frankfurter"` or first available if none) |
| `SetActiveProviderAsync(alias, ct)` | Activate a provider and deactivate all others |
| `SaveProviderSettingsAsync(alias, settings, ct)` | Persist provider settings JSON and refresh provider cache |

Backoffice management endpoints are exposed under `/umbraco/api/v1/exchange-rate-providers` (`GET`, `GET /available`, `GET /{alias}/fields`, `PUT /{alias}/activate`, `PUT /{alias}/settings`, `POST /{alias}/test`, `POST /refresh`, `GET /snapshot`).
