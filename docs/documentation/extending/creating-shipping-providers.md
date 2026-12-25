---
description: Build a custom Merchello shipping provider extending ShippingProviderBase, handle metric packages and fail-closed currency conversion, map service categories, and avoid live-rate pitfalls.
---

# Creating Custom Shipping Providers

Shipping providers return checkout delivery rates. Extend [`ShippingProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/ShippingProviderBase.cs) (passing `ICurrencyService` to `base(currencyService)`) and implement `Metadata`, `IsAvailableFor()`, and `GetRatesAsync()`. Discovery, `pluginAssemblies`, and DI follow [Extension Manager](extension-manager.md).

## Pipeline & Provider Flavors

```text
IShippingService.GetShippingOptionsForBasket()
  -> IOrderGroupingStrategy groups items by warehouse
  -> Flat-rate (UsesLiveRates = false) -> ShippingCostResolver (State -> Country -> * -> FixedCost)
  -> Dynamic   (UsesLiveRates = true)  -> IShippingQuoteService (10-min "shipping-quote:" cache) -> provider
  -> Returns options with stable SelectionKey
```

Routing uses `Metadata.ConfigCapabilities.UsesLiveRates` (`SupportsRealTimeRates` is UI metadata only). Keep checkout rate quoting out of [Fulfilment Providers](creating-fulfilment-providers.md).

!!! note "Click & Collect (Local Pickup)"
    Click & Collect pickup locations, pickup hours, and pickup lead times are configured directly on **Warehouses** (Advanced Mode) or **Merchello → Logistics → Shipping** (Simple Mode) and exposed on `OrderGroupingResult.AvailablePickupLocations` — you do not need to build a custom `IShippingProvider` for local store pickup.

| Flavor | `UsesLiveRates` | Selection Key | Rules |
| --- | --- | --- | --- |
| **Flat-rate** | `false` | `so:{guid}` | Uses configured `ShippingOption` / `ShippingCost` / weight-tier / postcode tables |
| **Dynamic / live-rate** | `true` | `dyn:{providerKey}:{serviceCode}` | Fetches live rates; requires global enablement + `WarehouseProviderConfig` on warehouse; blocked when `ProductRoot.AllowExternalCarrierShipping == false` |

**Setup flow:** Implement `ShippingProviderBase` → register assembly if external (`AddMerchello([typeof(AcmeShippingProvider).Assembly])`) → configure/enable in **Merchello > Providers > Shipping** → enable `WarehouseProviderConfig` per warehouse (markups, transit adjustments, excluded services) → verify in the Backoffice **Test** modal.

## Minimal Live-Rate Skeleton

```csharp
using System.Text.Json;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;

public class AcmeShippingProvider(ICurrencyService currencyService) : ShippingProviderBase(currencyService)
{
    private string? _apiKey;

    public override ShippingProviderMetadata Metadata => new()
    {
        Key = "acme-carrier", DisplayName = "Acme Carrier", Description = "Real-time Acme rates", Icon = "icon-truck",
        SupportsRealTimeRates = true, SupportsInternational = true,
        ConfigCapabilities = new() { UsesLiveRates = true, RequiresGlobalConfig = true }
    };

    public override async ValueTask ConfigureAsync(ShippingProviderConfiguration? configuration, CancellationToken ct = default)
    {
        await base.ConfigureAsync(configuration, ct);
        var settings = string.IsNullOrWhiteSpace(configuration?.SettingsJson)
            ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(configuration.SettingsJson);
        _apiKey = settings?.GetValueOrDefault("apiKey");
    }

    public override bool IsAvailableFor(ShippingQuoteRequest request) =>
        !string.IsNullOrEmpty(_apiKey) && !string.IsNullOrEmpty(request.CountryCode) &&
        (Metadata.SupportedCountries == null || Metadata.SupportedCountries.Contains(request.CountryCode));

    public override async Task<ShippingRateQuote?> GetRatesAsync(ShippingQuoteRequest request, CancellationToken ct = default)
    {
        try
        {
            var rates = await FetchRatesFromApiAsync(request, ct);
            return new ShippingRateQuote
            {
                ProviderKey = Metadata.Key, ProviderName = Metadata.DisplayName, Metadata = Metadata,
                ServiceLevels = rates.Select(r => new ShippingServiceLevel
                {
                    ServiceCode = r.Code, ServiceName = r.Name, TotalCost = r.Price,
                    CurrencyCode = r.Currency ?? request.CurrencyCode ?? "USD",
                    TransitTime = TimeSpan.FromDays(r.EstimatedDays),
                    EstimatedDeliveryDate = DateTime.UtcNow.AddDays(r.EstimatedDays),
                    ServiceType = new() { Code = r.Code, DisplayName = r.Name, ProviderKey = Metadata.Key }
                }).ToList()
            };
        }
        catch (Exception ex) // Return Errors on the quote; never throw
        {
            return new ShippingRateQuote { ProviderKey = Metadata.Key, ProviderName = Metadata.DisplayName, Errors = [$"Rate fetch failed: {ex.Message}"], Outage = ex is HttpRequestException { StatusCode: null } or OperationCanceledException ? CarrierOutageKind.Unavailable : null };
        }
    }
}
```

## Units, Currency Conversion & Fulfilment Mapping

- **Metric packages only:** `request.Packages` (`ShipmentPackage`) always uses `WeightKg` and optional `LengthCm`/`WidthCm`/`HeightCm`. Convert explicitly for imperial APIs (`kg * 2.20462262m`, `cm / 2.54m`).
- **Fail-closed currency conversion:** `ShippingServiceLevel.TotalCost` must be in `request.CurrencyCode` (store currency). If your carrier bills in another currency, inject `IExchangeRateCache`, convert, and round via `CurrencyService.Round(converted, targetCurrency)`. If no rate exists, **fail closed** (omit rate and append to `ShippingRateQuote.Errors`).
- **3PL fulfilment mapping priority:** Always populate `TransitTime` / `EstimatedDeliveryDate`. Downstream fulfilment maps customer choices via: (1) `ShippingServiceCategory` (`Standard`, `Economy`, `Express`, `Overnight` inferred from transit time) → (2) default provider method → (3) raw `ShippingServiceCode`.

## Metadata, Request & Optional Overrides

| `ShippingProviderMetadata` Property | Purpose |
| --- | --- |
| `Key` / `DisplayName` *(required)* | Immutable key and Backoffice label |
| `Icon` / `IconSvg` / `Description` / `SetupInstructions` | Branding (`IconSvg` overrides `Icon`) and Markdown guide |
| `SupportsRealTimeRates`, `SupportsTracking`, `SupportsLabelGeneration`, `SupportsDeliveryDateSelection`, `SupportsInternational` | UI capability flags |
| `RequiresFullAddress` | `false` allows partial-address quotes (`request.IsEstimateMode`) |
| `SupportedCountries` | `null` = all, or ISO alpha-2 list (e.g. `["US", "CA", "GB"]`) |
| `RatesIncludeTax` | Default `false` (tax-exclusive); `true` only for gross carrier rates |
| `ConfigCapabilities` | `UsesLiveRates`, `RequiresGlobalConfig`, `HasLocationBasedCosts`, `HasWeightTiers` |

**`ShippingQuoteRequest` properties:** `BasketId`, `CountryCode`, `RegionCode`, `PostalCode`, `City`, `DestinationAddress`, `OriginAddress`, `OriginWarehouseId`, `IsEstimateMode`, `Packages` (`WeightKg`, `LengthCm`/`WidthCm`/`HeightCm`), `Items`, `ItemsSubtotal`, `CurrencyCode`, `ExtendedProperties`.

**Optional overrides:**

- **Config fields:** `GetConfigurationFieldsAsync()` (global credentials) and `GetMethodConfigFieldsAsync()` (per-warehouse fields).
- **Service types:** `GetSupportedServiceTypesAsync(ct)` returning `ShippingServiceType` (`Code`, `DisplayName`, `ProviderKey`), or `GetAvailableServicesAsync(originCountry, originPostal, destCountry, destPostal, ct)` for dynamic per-route discovery.
- **Service filtering & markups:** `ShippingProviderBase` implements `GetRatesForServicesAsync()` and `GetRatesForAllServicesAsync()` (exclusions + `ApplyMarkup()` via `CurrencyService.Round()`); override if your carrier filters server-side.
- **Delivery date selection:** Set `SupportsDeliveryDateSelection = true` and override `GetAvailableDeliveryDatesAsync(req, level, ct)`, `CalculateDeliveryDateSurchargeAsync(req, level, date, ct)`, and `ValidateDeliveryDateAsync(req, level, date, ct)`. `req.CurrencyCode` and `level.CurrencyCode` are the store currency, so return the surcharge in that currency. Checkout asks when the shopper chooses the date and again when the order is placed. Throw when you cannot tell: Merchello then uses your earlier answer for the same date, option, basket and address (for up to 30 minutes), or asks the shopper to try again. Do not return `true` or `0` as a guess.
- **Time limit:** Pass `ct` on to every call you make. Merchello cancels it after `Merchello:CarrierQuoteTimeoutSeconds` (default `10`, at most `30`).

## Shipping Selection Key Contract & Common Mistakes

!!! warning "Keep Selection Keys and `ServiceCode` Stable"
    Checkout parses `so:{guid}` and `dyn:{providerKey}:{serviceCode}` into `Order.ShippingProviderKey`, `Order.ShippingServiceCode`, and `Order.ShippingServiceName`, and honors session-quoted rates. Never return volatile quote/timestamp IDs as `ServiceCode`.

- **Throwing from `GetRatesAsync()`:** Catch errors and return `ShippingRateQuote.Errors` so sibling warehouse providers still render.
- **Relying on fixed costs when `UsesLiveRates = true`:** Live providers bypass flat-rate tables.
- **Reading `request.Items` instead of `request.Packages`:** Warehouse-scoped quote calls and the Backoffice **Test** modal populate `Packages` even when `Items` is empty — always build parcel payloads from `Packages` first.
- **10-minute `shipping-quote:` cache:** Tagged `Constants.CacheTags.ShippingQuotes` and auto-invalidated by `ShippingProviderManager` on save/toggle/delete; save the provider or clear cache when testing manual markup edits.
- **Failed answers are kept for 30 seconds:** If your provider throws or returns only `Errors`, the same request does not call it again for 30 seconds. Saving the provider resets this.
- **Say when your carrier is down:** Set `ShippingRateQuote.Outage` on a failed answer when the carrier has a problem: `Unavailable` (connection error or HTTP 5xx), `TimedOut` or `RateLimited` (HTTP 429). After two outages in a row, Merchello skips the carrier for all shoppers of that store for 30 seconds. `Unavailable` only counts when it took 3 seconds or more. Leave `Outage` empty when the carrier refused one request, for example because of a wrong postcode. If `ct` runs out, or your provider throws one of the HTTP or time-out exceptions, Merchello sees that by itself.
- **Who sees `Errors`:** With `UsesLiveRates = true` they go to the log and shoppers see a neutral text, so you can put the carrier's own message there. With `UsesLiveRates = false` shoppers can see them as they are, like *"No shipping options available for all items to GB."* from Flat Rate. Write those for shoppers, and never put an exception message or an API response there. The Backoffice **Test** modal shows `Errors` to staff in both cases.

## Reference Implementations & Contracts

- **Built-in providers:** [Flat Rate](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/BuiltIn/FlatRateShippingProvider.cs) (`UsesLiveRates = false`) · [FedEx](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/FedEx/FedExShippingProvider.cs) · [UPS](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/UPS/UpsShippingProvider.cs) · [DHL Express](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/DHL/DhlShippingProvider.cs) · [EasyPost](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/EasyPost/EasyPostShippingProvider.cs) · [Shipmondo](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Shipmondo/ShipmondoShippingProvider.cs)
- **Contracts:** [IShippingProvider.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Interfaces/IShippingProvider.cs) · [ShippingProviderBase.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/ShippingProviderBase.cs) · [ShippingProviderMetadata.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/ShippingProviderMetadata.cs) · [ProviderConfigCapabilities.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/ProviderConfigCapabilities.cs)
- **Related:** [Extension Manager](extension-manager.md) · [Dynamic Shipping Providers](../shipping/dynamic-shipping-providers.md) · [Custom Order Grouping](custom-order-grouping.md) · [Fulfilment Providers](creating-fulfilment-providers.md)
