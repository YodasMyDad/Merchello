# Dynamic Shipping Providers

Dynamic shipping providers fetch live rates from carrier APIs at checkout using package weights, dimensions, and full origin/destination addresses. Merchello includes built-in **FedEx** and **UPS** providers and discovers custom `IShippingProvider` implementations via `ExtensionManager`.

## Flat Rate vs Dynamic Providers

| Aspect | Flat Rate (`UsesLiveRates = false`) | Dynamic (`UsesLiveRates = true`) |
| ------ | ----------------------------------- | -------------------------------- |
| Rate source | Database (`ShippingCost` + tiers + postcode rules) | Live carrier API call |
| Package data | Weight used for tiers (dimensions optional) | Weight and dimensions sent to carrier |
| Credentials | None | Carrier API keys + global provider config |
| Warehouse control | Assigned `ShippingOption` records | `WarehouseProviderConfig` (enablement, exclusions, markup %, transit overrides) |

!!! important "Never attach fixed costs to a dynamic provider key"
    Dynamic providers (`ConfigCapabilities.UsesLiveRates = true`) must not rely on fixed-cost entries in the database. For a fixed-price carrier-named option (e.g., "FedEx Ground $8.99"), create it with `ProviderKey = "flat-rate"`.

## Built-in Dynamic Providers

### FedEx

**Provider Key:** `fedex` | **Source:** [`FedExShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/FedEx/FedExShippingProvider.cs)

**Configuration fields (`Constants.ShippingProviders.ConfigKeys`):**

| Key | Label | Required | Notes |
| --- | ----- | -------- | ----- |
| `clientId` | API Key (Client ID) | Yes | From [FedEx Developer Portal](https://developer.fedex.com) |
| `clientSecret` | Secret Key | Yes | Sensitive (encrypted) |
| `accountNumber` | Account Number | Yes | Sandbox test account: `740561073` (test meter: `118794267`) |
| `environment` | Environment | Yes | `sandbox` (default) or `production` |
| `grantType` | OAuth Grant Type | No | `client_credentials` (default), `csp_credentials`, or `client_pc_credentials` (auto-defaults to `csp_credentials` if child keys are set) |
| `childKey` / `childSecret` | Child Key / Secret | No | Optional for CSP / parent-child OAuth flows |

**Supported service types (8):** `FEDEX_GROUND` (FedEx Ground), `FEDEX_2_DAY` (FedEx 2Day), `FEDEX_2_DAY_AM` (FedEx 2Day A.M.), `STANDARD_OVERNIGHT` (FedEx Standard Overnight), `PRIORITY_OVERNIGHT` (FedEx Priority Overnight), `FIRST_OVERNIGHT` (FedEx First Overnight), `INTERNATIONAL_ECONOMY` (FedEx International Economy), `INTERNATIONAL_PRIORITY` (FedEx International Priority).

!!! note "Sandbox testing"
    Never use a production account number in `sandbox` mode — use your own sandbox API key/secret with FedEx's test account number `740561073`.

### UPS

**Provider Key:** `ups` | **Source:** [`UpsShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/UPS/UpsShippingProvider.cs)

**Configuration fields (`Constants.ShippingProviders.ConfigKeys`):**

| Key | Label | Required | Notes |
| --- | ----- | -------- | ----- |
| `clientId` | Client ID | Yes | Works for both sandbox and production |
| `clientSecret` | Client Secret | Yes | Sensitive (encrypted) |
| `accountNumber` | Account Number | Yes | 6-digit UPS shipper number |
| `environment` | Environment | Yes | `sandbox` (default) or `production` |
| `useNegotiatedRates` | Use Negotiated Rates | No | `true`/`false` (default `false`); requests contract pricing |

**Supported service types (13):**

- **Domestic US:** `03` (UPS Ground), `12` (UPS 3 Day Select), `02` (UPS 2nd Day Air), `59` (UPS 2nd Day Air A.M.), `13` (UPS Next Day Air Saver), `01` (UPS Next Day Air), `14` (UPS Next Day Air Early)
- **International:** `11` (UPS Standard), `65` (UPS Worldwide Saver), `08` (UPS Worldwide Expedited), `07` (UPS Worldwide Express), `54` (UPS Worldwide Express Plus), `96` (UPS Worldwide Express Freight)

## Rate Fetching, Caching & Currency

During order grouping, `DefaultOrderGroupingStrategy` calls `IShippingQuoteService.GetQuotesForWarehouseAsync()` for each warehouse group (sequentially across groups because `EFCoreScope` uses `AsyncLocal` ambient state):

```csharp
var quotes = await shippingQuoteService.GetQuotesForWarehouseAsync(
    new GetWarehouseQuotesParameters
    {
        WarehouseId = warehouseId,
        WarehouseAddress = warehouse.Address,
        Packages = packages,
        DestinationCountry = shippingAddress.CountryCode!,
        DestinationState = shippingAddress.CountyState?.RegionCode,
        DestinationPostal = shippingAddress.PostalCode,
        Currency = storeCurrencyCode
    },
    cancellationToken);
```

- **Quote caching:** `ShippingQuoteService` caches quotes for **10 minutes** using cache key prefix `shipping-quote:` and tag `shipping-quotes` (keyed by warehouse, destination, currency, and a SHA-256 hash of sorted packages).
- **Currency conversion:** If a carrier returns rates in a different currency from the requested currency, the provider looks up the rate via `IExchangeRateCache`, multiplies, and rounds with `ICurrencyService`.
- **Quoted rate preservation:** Dynamic selections use the key format `dyn:{provider}:{serviceCode}`. Pass `quotedCosts` in `SelectShippingRequestDto` (`POST /api/merchello/checkout/shipping`) so the checkout session locks the rate shown to the customer:

```json
{
  "selections": { "group-guid": "dyn:fedex:FEDEX_GROUND" },
  "quotedCosts": { "group-guid": 8.47 }
}
```

### Error & Fallback Handling

- If a dynamic provider throws or returns API errors, `ShippingQuoteService` / `DefaultOrderGroupingStrategy` logs the error and omits failed carrier options so flat-rate options remain selectable.
- Custom providers that return fallback estimates instead of failing can set `ShippingRateQuote.IsFallbackRate = true` and `FallbackReason`; these propagate onto `ShippingOptionInfo` and set `HasFallbackRates` on checkout shipping group DTOs.

### Blocking Dynamic Options per Product

Set `ProductRoot.AllowExternalCarrierShipping = false` to suppress all dynamic carrier options for any shipping group containing that product (flat-rate options only). `DefaultOrderGroupingStrategy` enforces this automatically; custom strategies must enforce it too.

## Creating a Custom Dynamic Provider

Extend [`ShippingProviderBase`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/ShippingProviderBase.cs) (passing `ICurrencyService` to the base constructor) and set `ConfigCapabilities.UsesLiveRates = true`. `ExtensionManager` discovers implementations automatically (pass external assemblies to `AddMerchello(pluginAssemblies)` if not loaded at startup):

```csharp
public class MyCarrierProvider(ICurrencyService currencyService) : ShippingProviderBase(currencyService)
{
    public override ShippingProviderMetadata Metadata => new()
    {
        Key = "mycarrier",
        DisplayName = "My Carrier",
        SupportsRealTimeRates = true,
        RequiresFullAddress = true,
        ConfigCapabilities = new ProviderConfigCapabilities
        {
            UsesLiveRates = true,
            RequiresGlobalConfig = true
        }
    };

    public override bool IsAvailableFor(ShippingQuoteRequest request) =>
        !request.IsEstimateMode && request.Packages.Any(p => p.WeightKg > 0);

    public override async Task<ShippingRateQuote?> GetRatesAsync(
        ShippingQuoteRequest request,
        CancellationToken ct = default)
    {
        // Call carrier API and return ShippingRateQuote with ServiceLevels
    }
}
```

## IShippingProvider Reference

Full contract: [`IShippingProvider.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Providers/Interfaces/IShippingProvider.cs).

| Group | Members | Purpose |
| ----- | ------- | ------- |
| Core (abstract) | `Metadata`, `IsAvailableFor(request)`, `GetRatesAsync(request, ct)` | Provider capabilities, fast pre-check, live rate fetch |
| Configuration | `GetConfigurationFieldsAsync(ct)`, `GetMethodConfigFieldsAsync(ct)`, `GetSupportedServiceTypesAsync(ct)`, `ConfigureAsync(config, ct)` | Global/method backoffice UI fields, service catalog, settings binding |
| Filtered & warehouse rates | `GetRatesForServicesAsync(request, serviceTypes, options, ct)`, `GetRatesForAllServicesAsync(request, warehouseConfig, ct)`, `GetAvailableServicesAsync(originCountry, originPostal, destCountry, destPostal, ct)` | Service filtering, per-warehouse markup/exclusions, route discovery |
| Delivery dates | `GetAvailableDeliveryDatesAsync(...)`, `CalculateDeliveryDateSurchargeAsync(...)`, `ValidateDeliveryDateAsync(...)` | Optional customer delivery-date selection and surcharges |

## Related Topics

- [Shipping Overview](shipping-overview.md)
- [Flat Rate Shipping](flat-rate-shipping.md)
- [Package Configuration](package-configuration.md)
- [Creating Shipping Providers](../extending/creating-shipping-providers.md)
