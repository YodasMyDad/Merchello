---
description: Build a custom Merchello shipping provider extending ShippingProviderBase, handle metric packages and currency conversion, map service categories, and avoid live-rate pitfalls.
---

# Creating Custom Shipping Providers

Shipping providers return customer-facing delivery rates during checkout. Extend [`ShippingProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/ShippingProviderBase.cs) (forwarding `ICurrencyService` to the base constructor) and implement `Metadata`, `IsAvailableFor()`, and `GetRatesAsync()`.

## Pipeline and Provider Flavors

```text
IShippingService.GetShippingOptionsForBasket()
  -> IOrderGroupingStrategy groups items by warehouse
  -> Per warehouse:
       Flat-rate (UsesLiveRates = false) -> ShippingCostResolver (State -> Country -> * -> FixedCost)
       Dynamic   (UsesLiveRates = true)  -> IShippingQuoteService (10-min "shipping-quote:" cache) -> provider
  -> Options returned with stable SelectionKey
```

!!! note "Shipping vs Fulfilment"
    Shipping providers quote checkout rates; [fulfilment providers](creating-fulfilment-providers.md) submit and track post-order 3PL shipments. Keep carrier quoting out of fulfilment services.

Merchello routes providers by `Metadata.ConfigCapabilities.UsesLiveRates` (`SupportsRealTimeRates` is UI metadata only):

| Flavor | `UsesLiveRates` | Selection Key | Rules |
| --- | --- | --- | --- |
| **Flat-rate** | `false` | `so:{guid}` | Uses configured `ShippingOption` / `ShippingCost` / weight-tier / postcode tables |
| **Dynamic / live-rate** | `true` | `dyn:{providerKey}:{serviceCode}` | Fetches live carrier rates; must not rely on fixed costs. Requires provider enablement + `WarehouseProviderConfig`; blocked when `ProductRoot.AllowExternalCarrierShipping == false` |

## Lifecycle & Registration Walkthrough

1. **Implement the provider:** Subclass `ShippingProviderBase(currencyService)` in your web project or class library.
2. **Register the assembly:** If the provider lives in a separate class library, pass `pluginAssemblies: [typeof(AcmeShippingProvider).Assembly]` to `AddMerchello()` (see [Extension Manager](extension-manager.md)).
3. **Configure global credentials:** In the backoffice, open **Merchello > Providers > Shipping**, install/configure your provider with credentials from `GetConfigurationFieldsAsync()`, and enable it.
4. **Enable per warehouse (`WarehouseProviderConfig`):** For live-rate providers, open each eligible warehouse (or **Shipping** in Simple Mode) and enable the provider's `WarehouseProviderConfig` (optionally setting markups, transit adjustments, or excluded service codes). Live-rate providers will not appear at checkout until enabled on the fulfilling warehouse.
5. **Test live quotes:** Use the backoffice **Test** modal on the provider to send sample origin/destination/package payloads and inspect returned `ServiceLevels` and `Errors`.

## Minimal Live-Rate Example

```csharp
using System.Text.Json;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;

public class AcmeShippingProvider(ICurrencyService currencyService)
    : ShippingProviderBase(currencyService)
{
    private string? _apiKey;

    public override ShippingProviderMetadata Metadata => new()
    {
        Key = "acme-carrier", // Unique, immutable
        DisplayName = "Acme Carrier",
        Description = "Real-time shipping rates from Acme",
        Icon = "icon-truck",
        SupportsRealTimeRates = true,
        SupportsInternational = true,
        ConfigCapabilities = new ProviderConfigCapabilities
        {
            UsesLiveRates = true,
            RequiresGlobalConfig = true
        }
    };

    public override async ValueTask ConfigureAsync(
        ShippingProviderConfiguration? configuration,
        CancellationToken cancellationToken = default)
    {
        await base.ConfigureAsync(configuration, cancellationToken);
        var settings = string.IsNullOrWhiteSpace(configuration?.SettingsJson)
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, string>>(configuration.SettingsJson);
        _apiKey = settings?.GetValueOrDefault("apiKey");
    }

    public override bool IsAvailableFor(ShippingQuoteRequest request) =>
        !string.IsNullOrEmpty(_apiKey) &&
        !string.IsNullOrEmpty(request.CountryCode) &&
        (Metadata.SupportedCountries == null || Metadata.SupportedCountries.Contains(request.CountryCode));

    public override async Task<ShippingRateQuote?> GetRatesAsync(
        ShippingQuoteRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var rates = await FetchRatesFromApiAsync(request, cancellationToken);

            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key,
                ProviderName = Metadata.DisplayName,
                Metadata = Metadata,
                ServiceLevels = rates.Select(r => new ShippingServiceLevel
                {
                    ServiceCode = r.Code,
                    ServiceName = r.Name,
                    TotalCost = r.Price,
                    CurrencyCode = r.Currency ?? request.CurrencyCode ?? "USD",
                    TransitTime = TimeSpan.FromDays(r.EstimatedDays),
                    EstimatedDeliveryDate = DateTime.UtcNow.AddDays(r.EstimatedDays),
                    ServiceType = new ShippingServiceType
                    {
                        Code = r.Code,
                        DisplayName = r.Name,
                        ProviderKey = Metadata.Key
                    }
                }).ToList()
            };
        }
        catch (Exception ex)
        {
            // Return errors on the quote rather than throwing
            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key,
                ProviderName = Metadata.DisplayName,
                Errors = [$"Failed to fetch rates: {ex.Message}"]
            };
        }
    }
}
```

## Currency Conversion & Package Units

- **Metric packages only:** Every `ShipmentPackage` in `request.Packages` is always expressed in metric units: `WeightKg` (`decimal`) and optional `LengthCm`, `WidthCm`, `HeightCm` (`decimal?`). If your carrier API expects imperial units (`lb` / `in`), convert explicitly inside your provider (`kg * 2.20462262m`, `cm / 2.54m`).
- **Fail-closed currency conversion:** Merchello expects `ShippingServiceLevel.TotalCost` in `request.CurrencyCode` (store currency). If your carrier returns quotes in a different currency (e.g., carrier bills in `USD` while the store is in `GBP`), inject `IExchangeRateCache`, look up the rate, and round with `CurrencyService.Round(convertedAmount, targetCurrency)`. If no exchange rate is available, **fail closed** by omitting the rate and recording an error on `ShippingRateQuote.Errors` rather than returning an unconverted number.

## Service Categories & Fulfilment Mapping

When populating `ShippingServiceLevel`, set `TransitTime` (and `EstimatedDeliveryDate`) whenever the carrier supplies them. Downstream fulfilment submission maps customer shipping choices to 3PL shipping methods in priority order:

1. **`ShippingServiceCategory` mapping:** Merchello infers speed tiers (`Standard`, `Economy`, `Express`, `Overnight`) from reported transit time so a carrier quote maps cleanly to a 3PL's service level without hardcoding carrier codes.
2. **Default provider method:** configured on the fulfilment provider.
3. **Raw `ShippingServiceCode`:** passed directly as a fallback.

## Metadata and Configuration

### `ShippingProviderMetadata`

| Property | Purpose |
| --- | --- |
| `Key` *(required)* / `DisplayName` *(required)* | Immutable provider key and backoffice label |
| `Icon` / `IconSvg` / `Description` / `SetupInstructions` | UI branding (`IconSvg` overrides `Icon`) and Markdown instructions |
| `SupportsRealTimeRates`, `SupportsTracking`, `SupportsLabelGeneration`, `SupportsDeliveryDateSelection`, `SupportsInternational` | UI capability flags |
| `RequiresFullAddress` | `false` allows estimate quotes with country/postal only (`request.IsEstimateMode`) |
| `SupportedCountries` | `null` = all countries, or ISO alpha-2 list (e.g., `["US", "CA", "GB"]`) |
| `RatesIncludeTax` | Default `false` (tax-exclusive). Set `true` only if carrier returns tax-inclusive gross rates |
| `ConfigCapabilities` | `UsesLiveRates`, `RequiresGlobalConfig`, `HasLocationBasedCosts`, `HasWeightTiers` |

### Configuration Fields & Reading Settings

- Override `GetConfigurationFieldsAsync()` for global credentials (**Merchello > Providers > Shipping**).
- Override `GetMethodConfigFieldsAsync()` for per-warehouse shipping method fields.
- `ShippingProviderConfiguration` inherits `ProviderConfiguration` and stores values in `SettingsJson`; deserialize `configuration.SettingsJson` in `ConfigureAsync()` (as shown above).

### Service Types

Declare supported services via `GetSupportedServiceTypesAsync()` (required fields on `ShippingServiceType`: `Code`, `DisplayName`, `ProviderKey`):

```csharp
public override ValueTask<IReadOnlyList<ShippingServiceType>> GetSupportedServiceTypesAsync(
    CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<ShippingServiceType>>(
[
    new() { Code = "GROUND", DisplayName = "Ground Shipping", ProviderKey = Metadata.Key },
    new() { Code = "EXPRESS", DisplayName = "Express (2-Day)", ProviderKey = Metadata.Key },
    new() { Code = "OVERNIGHT", DisplayName = "Overnight", ProviderKey = Metadata.Key }
]);
```

For carriers that discover services dynamically per route, override `GetAvailableServicesAsync(originCountryCode, originPostalCode, destinationCountryCode, destinationPostalCode, ct)`.

## `ShippingQuoteRequest` Key Properties

| Property | Description |
| --- | --- |
| `CountryCode`, `RegionCode`, `PostalCode`, `City` | Destination location fields |
| `DestinationAddress`, `OriginAddress`, `OriginWarehouseId` | Full destination and warehouse origin context |
| `IsEstimateMode` | `true` for early estimates with partial address info |
| `Packages` | Pre-built `ShipmentPackage` list (`WeightKg`, `LengthCm`, `WidthCm`, `HeightCm`) |
| `Items`, `ItemsSubtotal`, `CurrencyCode` | Line items, subtotal, and target currency |
| `ExtendedProperties` | Optional provider-specific dictionary |

## Optional Overrides

- **API-level service filtering:** `ShippingProviderBase` implements `GetRatesForServicesAsync()` (filters `GetRatesAsync()` by `serviceTypes`) and `GetRatesForAllServicesAsync()` (applies `WarehouseProviderConfig` service exclusions and calls `ApplyMarkup()` using `CurrencyService.Round()`). Override either if your carrier API supports filtering at request time.
- **Delivery date selection:** Set `SupportsDeliveryDateSelection = true` and override:

```csharp
public override Task<List<DateTime>> GetAvailableDeliveryDatesAsync(
    ShippingQuoteRequest request, ShippingServiceLevel serviceLevel, CancellationToken ct = default) =>
    Task.FromResult(Enumerable.Range(1, 14)
        .Select(d => DateTime.UtcNow.Date.AddDays(d))
        .Where(d => d.DayOfWeek != DayOfWeek.Sunday)
        .ToList());

public override Task<decimal> CalculateDeliveryDateSurchargeAsync(
    ShippingQuoteRequest request, ShippingServiceLevel serviceLevel, DateTime requestedDate, CancellationToken ct = default) =>
    Task.FromResult(requestedDate.DayOfWeek == DayOfWeek.Saturday ? 5.99m : 0m);

public override Task<bool> ValidateDeliveryDateAsync(
    ShippingQuoteRequest request, ShippingServiceLevel serviceLevel, DateTime requestedDate, CancellationToken ct = default) =>
    Task.FromResult(requestedDate.DayOfWeek != DayOfWeek.Sunday);
```

## Shipping Selection Key Contract

!!! warning "Keep Selection Keys and `ServiceCode` Stable"
    Checkout parses `so:{guid}` and `dyn:{providerKey}:{serviceCode}` into `Order.ShippingProviderKey`, `Order.ShippingServiceCode`, and `Order.ShippingServiceName`, and honors session-quoted rates. Keep `ServiceCode` stable across requests so selections survive refreshes.

Use **constructor injection only** and forward `ICurrencyService` to `ShippingProviderBase(currencyService)` (see [Extension Manager](extension-manager.md)).

## Common Mistakes to Avoid

- **Throwing exceptions from `GetRatesAsync()` instead of returning `ShippingRateQuote.Errors`:** Catch carrier/HTTP failures and return a `ShippingRateQuote` with `Errors` populated so other shipping providers for the warehouse still render cleanly.
- **Unstable `ServiceCode` values:** Returning timestamped, rate-ID, or quote-ID strings as `ServiceCode` breaks `dyn:{providerKey}:{serviceCode}` matching when the shopper refreshes checkout or submits an order.
- **Relying on fixed costs when `UsesLiveRates = true`:** Live-rate providers bypass flat-rate cost tables; always compute real rates in `GetRatesAsync()`.
- **Reading only `request.Items` and ignoring `request.Packages`:** Warehouse-scoped quote calls (`GetQuotesForWarehouseAsync` and the backoffice **Test** modal) populate `request.Packages` even when `request.Items` is empty. Always build carrier parcel requests from `request.Packages` first.
- **Forgetting the 10-minute `shipping-quote:` cache:** `IShippingQuoteService` caches quotes per warehouse/destination/packages/currency for 10 minutes (tagged `Constants.CacheTags.ShippingQuotes`). `ShippingProviderManager` automatically invalidates `shipping-quotes` across single-node and load-balanced deployments whenever a shipping provider is saved, toggled, or deleted; when editing warehouse markups or testing manually, save the provider or clear the cache so stale quotes aren't reused.

## Built-in Providers for Reference

| Provider | Source | Notes |
| --- | --- | --- |
| Flat Rate | [FlatRateShippingProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/BuiltIn/FlatRateShippingProvider.cs) | `UsesLiveRates = false`; configured cost tables, weight tiers, postcode rules |
| FedEx | [FedExShippingProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/FedEx/FedExShippingProvider.cs) | `UsesLiveRates = true`; FedEx REST API |
| UPS | [UpsShippingProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/UPS/UpsShippingProvider.cs) | `UsesLiveRates = true`; UPS REST API |
| DHL Express | [DhlShippingProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/DHL/DhlShippingProvider.cs) | `UsesLiveRates = true`; MyDHL Express REST API |
| EasyPost | [EasyPostShippingProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/EasyPost/EasyPostShippingProvider.cs) | `UsesLiveRates = true`; EasyPost API v2 multi-carrier rates (single & multi-parcel) |
| Shipmondo | [ShipmondoShippingProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Shipmondo/ShipmondoShippingProvider.cs) | `UsesLiveRates = true`; Shipmondo API v3 multi-carrier quotes |

Contracts: [IShippingProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Interfaces/IShippingProvider.cs) · [ShippingProviderBase.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/ShippingProviderBase.cs) · [ShippingProviderMetadata.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/ShippingProviderMetadata.cs) · [ProviderConfigCapabilities.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/ProviderConfigCapabilities.cs)

## Related Guides

- [Extension Manager](extension-manager.md)
- [Dynamic Shipping Providers](../shipping/dynamic-shipping-providers.md)
- [Custom Order Grouping](custom-order-grouping.md)
- [Custom Fulfilment Providers](creating-fulfilment-providers.md)
